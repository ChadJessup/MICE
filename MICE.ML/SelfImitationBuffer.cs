namespace MICE.ML
{
    /// <summary>
    /// Self-imitation learning (Oh et al. 2018) for goal walks: the steps of walks that reached their target, each with
    /// the observation, the network's features (including the goals it was walking to), the action taken and the
    /// discounted return that followed. The policy is also trained to repeat these actions where they did better than
    /// it now expects. A ring: the oldest walks are dropped first. Safe to add to from the emulator threads.
    /// </summary>
    public sealed class SelfImitationBuffer
    {
        private readonly object gate = new();
        private readonly int capacity;
        private readonly int featureCount;
        private readonly byte[] observations;
        private readonly float[] features;
        private readonly long[] actions;
        private readonly float[] returns;
        private int next;
        private int filled;

        public SelfImitationBuffer(int capacity, int featureCount)
        {
            this.capacity = capacity;
            this.featureCount = featureCount;
            this.observations = new byte[(long)capacity * NesEnvironment.ObservationLength];
            this.features = new float[(long)capacity * featureCount];
            this.actions = new long[capacity];
            this.returns = new float[capacity];
        }

        /// <summary>Gets the steps held.</summary>
        public int Count
        {
            get
            {
                lock (this.gate)
                {
                    return this.filled;
                }
            }
        }

        /// <summary>Gets the successful walks added so far.</summary>
        public long WalksAdded { get; private set; }

        /// <summary>
        /// Adds a successful walk of <paramref name="length"/> steps (observations, features, actions and rewards laid out
        /// one step after another), with returns discounted by <paramref name="gamma"/> from the walk's end.
        /// </summary>
        public void AddWalk(byte[] walkObservations, float[] walkFeatures, int[] walkActions, float[] walkRewards, int length, double gamma)
        {
            var walkReturns = new float[length];
            double g = 0;
            for (int t = length - 1; t >= 0; t--)
            {
                g = walkRewards[t] + gamma * g;
                walkReturns[t] = (float)g;
            }

            lock (this.gate)
            {
                for (int t = 0; t < length; t++)
                {
                    int i = this.next;
                    Buffer.BlockCopy(walkObservations, t * NesEnvironment.ObservationLength, this.observations, i * NesEnvironment.ObservationLength, NesEnvironment.ObservationLength);
                    Array.Copy(walkFeatures, t * this.featureCount, this.features, (long)i * this.featureCount, this.featureCount);
                    this.actions[i] = walkActions[t];
                    this.returns[i] = walkReturns[t];
                    this.next = (i + 1) % this.capacity;
                    this.filled = Math.Min(this.capacity, this.filled + 1);
                }

                this.WalksAdded++;
            }
        }

        /// <summary>
        /// Samples <paramref name="size"/> steps at random: observations, features, actions and returns.
        /// </summary>
        public (byte[] Observations, float[] Features, long[] Actions, float[] Returns) Sample(Random random, int size)
        {
            var obs = new byte[size * NesEnvironment.ObservationLength];
            var feats = new float[size * this.featureCount];
            var acts = new long[size];
            var rets = new float[size];
            lock (this.gate)
            {
                for (int b = 0; b < size; b++)
                {
                    int i = random.Next(this.filled);
                    Buffer.BlockCopy(this.observations, i * NesEnvironment.ObservationLength, obs, b * NesEnvironment.ObservationLength, NesEnvironment.ObservationLength);
                    Array.Copy(this.features, (long)i * this.featureCount, feats, b * this.featureCount, this.featureCount);
                    acts[b] = this.actions[i];
                    rets[b] = this.returns[i];
                }
            }

            return (obs, feats, acts, rets);
        }
    }
}
