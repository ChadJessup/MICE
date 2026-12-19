using TorchSharp;
using TorchSharp.Modules;
using static TorchSharp.torch;
using static TorchSharp.torch.nn;

namespace MICE.ML
{
    /// <summary>
    /// The agent: from the last four screens, the chance of pressing each button combination (policy), how much novelty
    /// it expects to find from here on (curiosity value), and how much game progress it expects in this game (progress
    /// value). The convolution stack is the one from DeepMind's Atari work.
    /// </summary>
    public sealed class PolicyNetwork : Module<Tensor, Tensor, (Tensor Logits, Tensor CuriosityValue, Tensor ProgressValue)>
    {
        private readonly Sequential body;
        private readonly Sequential? stateBody;
        private readonly Sequential? combined;
        private readonly Linear policy;
        private readonly Linear curiosityValue;
        private readonly Linear progressValue;

        /// <param name="stateFeatures">Number of RAM state features given next to the screens (0 = screens only).</param>
        public PolicyNetwork(int actions, int stateFeatures = 0) : base(nameof(PolicyNetwork))
        {
            this.body = Sequential(
                Conv2d(NesEnvironment.StackedFrames, 32, 8, stride: 4), ReLU(),
                Conv2d(32, 64, 4, stride: 2), ReLU(),
                Conv2d(64, 64, 3, stride: 1), ReLU(),
                Flatten(),
                Linear(64 * 7 * 7, 512), ReLU());
            if (stateFeatures > 0)
            {
                // What the player owns and where they are, joined with what the screens show.
                this.stateBody = Sequential(Linear(stateFeatures, 64), ReLU());
                this.combined = Sequential(Linear(512 + 64, 512), ReLU());
            }

            this.policy = Linear(512, actions);
            this.curiosityValue = Linear(512, 1);
            this.progressValue = Linear(512, 1);
            this.RegisterComponents();

            foreach (var module in this.modules())
            {
                if (module is Conv2d conv)
                {
                    init.orthogonal_(conv.weight, Math.Sqrt(2));
                    init.zeros_(conv.bias);
                }
                else if (module is Linear linear)
                {
                    init.orthogonal_(linear.weight, Math.Sqrt(2));
                    init.zeros_(linear.bias);
                }
            }

            // Small first moves: a near-uniform policy and a near-zero value guess.
            init.orthogonal_(this.policy.weight, 0.01);
            init.orthogonal_(this.curiosityValue.weight, 1.0);
            init.orthogonal_(this.progressValue.weight, 1.0);
        }

        /// <summary>
        /// <paramref name="observations"/>: [batch, 4, 84, 84] grey levels scaled to 0..1; <paramref name="state"/>:
        /// [batch, state features] scaled to 0..1 (ignored when the network has no state features).
        /// </summary>
        public override (Tensor Logits, Tensor CuriosityValue, Tensor ProgressValue) forward(Tensor observations, Tensor state)
        {
            var features = this.body.forward(observations);
            if (this.stateBody != null && this.combined != null)
            {
                features = this.combined.forward(torch.cat([features, this.stateBody.forward(state)], 1));
            }

            return (this.policy.forward(features), this.curiosityValue.forward(features).squeeze(-1), this.progressValue.forward(features).squeeze(-1));
        }
    }

    /// <summary>
    /// Random network distillation: a fixed, randomly made network (target) turns a screen into 512 numbers, and a second
    /// network (predictor) learns to guess them. On screens it has seen often the guess is good; on new ones it is poor,
    /// and that error is the curiosity reward.
    /// </summary>
    public sealed class CuriosityNetworks : Module<Tensor, Tensor>
    {
        private readonly Sequential target;
        private readonly Sequential predictor;

        public CuriosityNetworks() : base(nameof(CuriosityNetworks))
        {
            this.target = Sequential(
                Conv2d(1, 32, 8, stride: 4), LeakyReLU(),
                Conv2d(32, 64, 4, stride: 2), LeakyReLU(),
                Conv2d(64, 64, 3, stride: 1), LeakyReLU(),
                Flatten(),
                Linear(64 * 7 * 7, 512));

            this.predictor = Sequential(
                Conv2d(1, 32, 8, stride: 4), LeakyReLU(),
                Conv2d(32, 64, 4, stride: 2), LeakyReLU(),
                Conv2d(64, 64, 3, stride: 1), LeakyReLU(),
                Flatten(),
                Linear(64 * 7 * 7, 512), ReLU(),
                Linear(512, 512), ReLU(),
                Linear(512, 512));

            this.RegisterComponents();

            foreach (var module in this.modules())
            {
                if (module is Conv2d conv)
                {
                    init.orthogonal_(conv.weight, Math.Sqrt(2));
                    init.zeros_(conv.bias);
                }
                else if (module is Linear linear)
                {
                    init.orthogonal_(linear.weight, Math.Sqrt(2));
                    init.zeros_(linear.bias);
                }
            }

            this.FreezeTarget();
        }

        /// <summary>
        /// Keeps the target network from learning (also needed after loading saved weights, which replaces its parameters).
        /// </summary>
        public void FreezeTarget()
        {
            foreach (var parameter in this.target.parameters())
            {
                parameter.requires_grad = false;
            }
        }

        /// <summary>
        /// Gets the parameters that learn (the predictor's; the target never changes).
        /// </summary>
        public IEnumerable<Parameter> PredictorParameters => this.predictor.parameters();

        /// <summary>
        /// <paramref name="frames"/>: [batch, 1, 84, 84], already normalized. Returns the predictor's squared error per
        /// screen, averaged over the 512 outputs: [batch].
        /// </summary>
        public override Tensor forward(Tensor frames)
        {
            using var targetFeatures = this.target.forward(frames).detach();
            using var predicted = this.predictor.forward(frames);
            return (predicted - targetFeatures).pow(2).mean([1]);
        }
    }
}
