namespace MICE.ML
{
    /// <summary>
    /// The world model's memory of play: for every game console a ring of its recent steps, each with the newest 84x84
    /// frame, the model's features (state features and the "now" goal slots), the action taken, the progress reward it
    /// earned, whether it ended the game by an end condition (death), and whether it was the first step of a game.
    /// Sequences are sampled from one console's contiguous play, so they may cross into a new game (marked first).
    /// Each console's ring is written only by the thread stepping that console; sampling happens between rollouts.
    /// </summary>
    public sealed class ReplayBuffer
    {
        private readonly int consoles;
        private readonly int capacity;
        private readonly int featureCount;
        private readonly byte[][] frames;
        private readonly float[][] features;
        private readonly byte[][] actions;
        private readonly float[][] rewards;
        private readonly bool[][] died;
        private readonly bool[][] firsts;
        private readonly int[] next;
        private readonly int[] filled;

        public ReplayBuffer(int consoles, int totalSteps, int featureCount)
        {
            this.consoles = consoles;
            this.capacity = Math.Max(1024, totalSteps / consoles);
            this.featureCount = featureCount;
            this.frames = new byte[consoles][];
            this.features = new float[consoles][];
            this.actions = new byte[consoles][];
            this.rewards = new float[consoles][];
            this.died = new bool[consoles][];
            this.firsts = new bool[consoles][];
            for (int c = 0; c < consoles; c++)
            {
                this.frames[c] = new byte[this.capacity * NesEnvironment.FramePixels];
                this.features[c] = new float[this.capacity * featureCount];
                this.actions[c] = new byte[this.capacity];
                this.rewards[c] = new float[this.capacity];
                this.died[c] = new bool[this.capacity];
                this.firsts[c] = new bool[this.capacity];
            }

            this.next = new int[consoles];
            this.filled = new int[consoles];
        }

        public int FeatureCount => this.featureCount;

        /// <summary>Gets the steps held over all consoles.</summary>
        public long Count => this.filled.Sum(f => (long)f);

        /// <summary>
        /// Adds one step of console <paramref name="console"/>: the frame and features it was taken from, the action, the
        /// reward and death that followed, and whether the frame was the first of a game.
        /// </summary>
        public void Add(int console, ReadOnlySpan<byte> frame, ReadOnlySpan<float> stepFeatures, int action, float reward, bool diedHere, bool first)
        {
            int i = this.next[console];
            frame.CopyTo(this.frames[console].AsSpan(i * NesEnvironment.FramePixels, NesEnvironment.FramePixels));
            stepFeatures[..this.featureCount].CopyTo(this.features[console].AsSpan(i * this.featureCount, this.featureCount));
            this.actions[console][i] = (byte)action;
            this.rewards[console][i] = reward;
            this.died[console][i] = diedHere;
            this.firsts[console][i] = first;
            this.next[console] = (i + 1) % this.capacity;
            this.filled[console] = Math.Min(this.capacity, this.filled[console] + 1);
        }

        /// <summary>
        /// A batch of sequences, step-major within each sequence: [batch, length] laid out as batch * length + step.
        /// </summary>
        public sealed record Batch(int Size, int Length, byte[] Frames, float[] Features, long[] Actions, float[] Rewards, float[] Continues, float[] Firsts);

        /// <summary>
        /// Gets each console's newest <paramref name="length"/> steps as one sequence (for the dream command).
        /// </summary>
        public Batch Latest(int length)
        {
            var batch = new Batch(this.consoles, length,
                new byte[this.consoles * length * NesEnvironment.FramePixels], new float[this.consoles * length * this.featureCount],
                new long[this.consoles * length], new float[this.consoles * length], new float[this.consoles * length], new float[this.consoles * length]);
            for (int c = 0; c < this.consoles; c++)
            {
                if (this.filled[c] < length)
                {
                    throw new InvalidOperationException("A console holds fewer steps than the sequence length.");
                }

                for (int t = 0; t < length; t++)
                {
                    int i = ((this.next[c] - length + t) % this.capacity + this.capacity) % this.capacity;
                    int k = c * length + t;
                    Buffer.BlockCopy(this.frames[c], i * NesEnvironment.FramePixels, batch.Frames, k * NesEnvironment.FramePixels, NesEnvironment.FramePixels);
                    Array.Copy(this.features[c], i * this.featureCount, batch.Features, k * this.featureCount, this.featureCount);
                    batch.Actions[k] = this.actions[c][i];
                    batch.Rewards[k] = this.rewards[c][i];
                    batch.Continues[k] = this.died[c][i] ? 0f : 1f;
                    batch.Firsts[k] = t == 0 || this.firsts[c][i] ? 1f : 0f;
                }
            }

            return batch;
        }

        /// <summary>
        /// Samples <paramref name="size"/> sequences of <paramref name="length"/> contiguous steps, each from a random
        /// console with enough play (the newest steps are as likely as the oldest). With <paramref name="recentOnly"/>,
        /// sequences come from each console's last 10% of play (for measuring on play the model has seen least).
        /// The first step of every sequence is marked first, so the model starts it from an empty memory.
        /// </summary>
        public Batch Sample(Random random, int size, int length, bool recentOnly = false)
        {
            var usable = Enumerable.Range(0, this.consoles).Where(c => this.filled[c] > length).ToArray();
            if (usable.Length == 0)
            {
                throw new InvalidOperationException("The replay buffer holds no sequence that long yet.");
            }

            var batch = new Batch(size, length,
                new byte[size * length * NesEnvironment.FramePixels], new float[size * length * this.featureCount],
                new long[size * length], new float[size * length], new float[size * length], new float[size * length]);
            for (int b = 0; b < size; b++)
            {
                int c = usable[random.Next(usable.Length)];
                int filledHere = this.filled[c];
                int oldest = filledHere < this.capacity ? 0 : this.next[c];
                int window = recentOnly ? Math.Max(length + 1, filledHere / 10) : filledHere;
                int offset = filledHere - window + random.Next(window - length + 1);
                for (int t = 0; t < length; t++)
                {
                    int i = (oldest + offset + t) % this.capacity;
                    int k = b * length + t;
                    Buffer.BlockCopy(this.frames[c], i * NesEnvironment.FramePixels, batch.Frames, k * NesEnvironment.FramePixels, NesEnvironment.FramePixels);
                    Array.Copy(this.features[c], i * this.featureCount, batch.Features, k * this.featureCount, this.featureCount);
                    batch.Actions[k] = this.actions[c][i];
                    batch.Rewards[k] = this.rewards[c][i];
                    batch.Continues[k] = this.died[c][i] ? 0f : 1f;
                    batch.Firsts[k] = t == 0 || this.firsts[c][i] ? 1f : 0f;
                }
            }

            return batch;
        }
    }
}
