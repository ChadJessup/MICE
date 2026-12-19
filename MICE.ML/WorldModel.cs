using TorchSharp;
using TorchSharp.Modules;
using static TorchSharp.torch;
using static TorchSharp.torch.nn;

namespace MICE.ML
{
    /// <summary>
    /// A world model: the recurrent state-space model (RSSM) of DreamerV3 (Hafner et al. 2023), sized for an NES game.
    /// From the newest 84x84 frame and the RAM features it keeps a state of two parts: a deterministic memory h (a GRU)
    /// and a stochastic part z (32 categorical variables of 32 classes each), and it learns to predict the next state
    /// from the current one and a button press (the prior), as well as to read it from what actually happened (the
    /// posterior). From the state it reconstructs the frame and the features and predicts the reward and whether the
    /// game goes on. It is trained on sequences of real play; it can then play forward in imagination.
    /// </summary>
    public sealed class WorldModel : Module
    {
        public const int Deterministic = 512;
        public const int Variables = 32;
        public const int Classes = 32;
        public const int Stochastic = Variables * Classes;
        public const int Hidden = 512;
        public const int EmbedSize = 1024;
        private const float UniformMix = 0.01f;
        private const float FreeNats = 1.0f;

        private readonly int actions;
        private readonly int featureCount;

        // Encoder: the frame (84 -> 42 -> 21 -> 11 -> 6) and the features, to one embedding.
        private readonly Sequential frameEncoder;
        private readonly Sequential featureEncoder;
        private readonly Sequential embed;

        // The recurrent model, the prior and the posterior.
        private readonly Sequential imageIn;
        private readonly GRUCell cell;
        private readonly Sequential prior;
        private readonly Sequential posterior;

        // Heads, from the full state (h and z).
        private readonly Sequential frameDecoderIn;
        private readonly Sequential frameDecoder;
        private readonly Sequential featureDecoder;
        private readonly Sequential rewardHead;
        private readonly Sequential continueHead;

        public WorldModel(int actions, int featureCount) : base(nameof(WorldModel))
        {
            this.actions = actions;
            this.featureCount = featureCount;

            this.frameEncoder = Sequential(
                Conv2d(1, 32, 4, stride: 2, padding: 1), SiLU(),
                Conv2d(32, 64, 4, stride: 2, padding: 1), SiLU(),
                Conv2d(64, 128, 3, stride: 2, padding: 1), SiLU(),
                Conv2d(128, 256, 3, stride: 2, padding: 1), SiLU(),
                Flatten());
            this.featureEncoder = Sequential(Linear(featureCount, 256), LayerNorm(256), SiLU());
            this.embed = Sequential(Linear(256 * 6 * 6 + 256, EmbedSize), LayerNorm(EmbedSize), SiLU());

            this.imageIn = Sequential(Linear(Stochastic + actions, Hidden), LayerNorm(Hidden), SiLU());
            this.cell = GRUCell(Hidden, Deterministic);
            this.prior = Sequential(Linear(Deterministic, Hidden), LayerNorm(Hidden), SiLU(), Linear(Hidden, Stochastic));
            this.posterior = Sequential(Linear(Deterministic + EmbedSize, Hidden), LayerNorm(Hidden), SiLU(), Linear(Hidden, Stochastic));

            const int state = Deterministic + Stochastic;
            this.frameDecoderIn = Sequential(Linear(state, 256 * 6 * 6), SiLU());
            this.frameDecoder = Sequential(
                ConvTranspose2d(256, 128, 3, stride: 2, padding: 1), SiLU(),
                ConvTranspose2d(128, 64, 3, stride: 2, padding: 1), SiLU(),
                ConvTranspose2d(64, 32, 4, stride: 2, padding: 1), SiLU(),
                ConvTranspose2d(32, 1, 4, stride: 2, padding: 1));
            this.featureDecoder = Sequential(Linear(state, Hidden), LayerNorm(Hidden), SiLU(), Linear(Hidden, featureCount));
            this.rewardHead = Sequential(Linear(state, Hidden), LayerNorm(Hidden), SiLU(), Linear(Hidden, 1));
            this.continueHead = Sequential(Linear(state, Hidden), LayerNorm(Hidden), SiLU(), Linear(Hidden, 1));
            this.RegisterComponents();
        }

        public int FeatureCount => this.featureCount;

        /// <summary>The losses of one training step, and the KL between posterior and prior.</summary>
        public readonly record struct Losses(double Total, double Frame, double Features, double Reward, double Continue, double KL);

        /// <summary>
        /// Embeds frames [N, 84, 84] (0..255 bytes, as floats 0..1) and features [N, F].
        /// </summary>
        private Tensor Embed(Tensor frames, Tensor features)
            => this.embed.forward(torch.cat([this.frameEncoder.forward(frames.unsqueeze(1)), this.featureEncoder.forward(features)], 1));

        /// <summary>
        /// Draws one sample of z from logits [N, 1024] with 1% uniform mixing, with straight-through gradients; returns the
        /// sample [N, 1024] and the mixed log-probabilities [N, 32, 32].
        /// </summary>
        private static (Tensor Sample, Tensor LogProbs) Sample(Tensor logits)
        {
            var probs = logits.view(-1, Variables, Classes).softmax(-1) * (1 - UniformMix) + UniformMix / Classes;
            var index = torch.multinomial(probs.view(-1, Classes), 1).view(-1, Variables);
            var onehot = torch.nn.functional.one_hot(index, Classes).to(probs.dtype);
            var sample = onehot + probs - probs.detach();
            return (sample.view(-1, Stochastic), probs.log());
        }

        /// <summary>
        /// One step of the recurrent model: the next memory from the last memory, stochastic state and action.
        /// </summary>
        private Tensor Step(Tensor h, Tensor z, Tensor actionOneHot)
            => this.cell.forward(this.imageIn.forward(torch.cat([z, actionOneHot], 1)), h);

        /// <summary>
        /// Reads a batch of real sequences with the posterior. Returns the states [B, T, 1536] and the per-step
        /// posterior and prior log-probabilities [B, T, 32, 32].
        /// </summary>
        public (Tensor States, Tensor PostLogProbs, Tensor PriorLogProbs) Observe(Tensor frames, Tensor features, Tensor actionsTaken, Tensor firsts, int size, int length)
        {
            var device = frames.device;
            var embedded = this.Embed(frames.reshape(-1, NesEnvironment.Size, NesEnvironment.Size), features.reshape(-1, this.featureCount))
                .view(size, length, EmbedSize);
            var h = torch.zeros(size, Deterministic, device: device);
            var z = torch.zeros(size, Stochastic, device: device);
            var lastAction = torch.zeros(size, this.actions, device: device);
            var states = new List<Tensor>(length);
            var posts = new List<Tensor>(length);
            var priors = new List<Tensor>(length);
            var onehots = torch.nn.functional.one_hot(actionsTaken, this.actions).to(torch.float32);
            for (int t = 0; t < length; t++)
            {
                // A new game starts from an empty memory.
                var keep = (1 - firsts.select(1, t)).unsqueeze(1);
                h = this.Step(h * keep, z * keep, lastAction * keep);
                var (_, priorLog) = Sample(this.prior.forward(h));
                var (zPost, postLog) = Sample(this.posterior.forward(torch.cat([h, embedded.select(1, t)], 1)));
                z = zPost;
                states.Add(torch.cat([h, z], 1));
                posts.Add(postLog);
                priors.Add(priorLog);
                lastAction = onehots.select(1, t);
            }

            return (torch.stack(states, 1), torch.stack(posts, 1), torch.stack(priors, 1));
        }

        /// <summary>
        /// The training loss on a batch: frame and feature reconstruction, reward (in symlog), continue, and the two KL
        /// terms with free bits (dynamics 0.5, representation 0.1).
        /// </summary>
        public (Tensor Loss, Losses Parts) Loss(ReplayBuffer.Batch batch, Device device)
        {
            int size = batch.Size, length = batch.Length;
            var frames = torch.tensor(batch.Frames, [size, length, NesEnvironment.Size, NesEnvironment.Size], device: device).to(torch.float32).div_(255f);
            var features = torch.tensor(batch.Features, [size, length, this.featureCount], device: device);
            var actionsTaken = torch.tensor(batch.Actions, [size, length], device: device);
            var firsts = torch.tensor(batch.Firsts, [size, length], device: device);
            var rewards = torch.tensor(batch.Rewards, [size, length], device: device);
            var continues = torch.tensor(batch.Continues, [size, length], device: device);

            var (states, postLog, priorLog) = this.Observe(frames, features, actionsTaken, firsts, size, length);
            var flat = states.view(size * length, -1);

            var frameOut = this.DecodeFrames(flat).view(size, length, NesEnvironment.Size, NesEnvironment.Size);
            var frameLoss = (frameOut - frames).pow(2).sum([2, 3]).mean();
            var featureLoss = (this.featureDecoder.forward(flat).view(size, length, -1) - features).pow(2).sum(2).mean();
            var rewardLoss = (this.rewardHead.forward(flat).view(size, length) - Symlog(rewards)).pow(2).mean();
            var continueLoss = torch.nn.functional.binary_cross_entropy_with_logits(this.continueHead.forward(flat).view(size, length), continues);

            var post = postLog.exp();
            var dynamics = (post.detach() * (postLog.detach() - priorLog)).sum([2, 3]);
            var representation = (post * (postLog - priorLog.detach())).sum([2, 3]);
            var klLoss = 0.5 * dynamics.clamp_min(FreeNats).mean() + 0.1 * representation.clamp_min(FreeNats).mean();

            var loss = frameLoss + featureLoss + rewardLoss + continueLoss + klLoss;
            return (loss, new Losses(loss.item<float>(), frameLoss.item<float>(), featureLoss.item<float>(), rewardLoss.item<float>(), continueLoss.item<float>(), dynamics.mean().item<float>()));
        }

        /// <summary>Decodes states [N, 1536] into frames [N, 84, 84] (0..1, not clamped).</summary>
        public Tensor DecodeFrames(Tensor states)
            => this.frameDecoder.forward(this.frameDecoderIn.forward(states).view(-1, 256, 6, 6)).view(-1, NesEnvironment.Size, NesEnvironment.Size);

        /// <summary>Decodes states [N, 1536] into features [N, F].</summary>
        public Tensor DecodeFeatures(Tensor states) => this.featureDecoder.forward(states);

        /// <summary>
        /// Plays forward in imagination from the last observed state of each sequence: <paramref name="steps"/> steps with
        /// the given actions [B, steps] (the first is the action taken at the last observed step), the prior only.
        /// Returns the imagined states [B, steps, 1536].
        /// </summary>
        public Tensor Imagine(Tensor lastState, Tensor actionsToTake, int steps)
        {
            var h = lastState.narrow(1, 0, Deterministic);
            var z = lastState.narrow(1, Deterministic, Stochastic);
            var onehots = torch.nn.functional.one_hot(actionsToTake, this.actions).to(torch.float32);
            var states = new List<Tensor>(steps);
            for (int t = 0; t < steps; t++)
            {
                h = this.Step(h, z, onehots.select(1, t));
                (z, _) = Sample(this.prior.forward(h));
                states.Add(torch.cat([h, z], 1));
            }

            return torch.stack(states, 1);
        }

        private static Tensor Symlog(Tensor x) => x.sign() * (x.abs() + 1).log();
    }
}
