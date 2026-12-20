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
        private readonly Embedding? tileEmbedding;
        private readonly Sequential? tileBody;
        private readonly Linear policy;
        private readonly Linear curiosityValue;
        private readonly Linear progressValue;
        private readonly Embedding? spriteEmbedding;
        private readonly Sequential? spriteBody;
        private readonly int stateFeatures;
        private readonly int tileCells;
        private readonly int spriteSlots;

        /// <summary>Size of what the network makes of all the sprites together.</summary>
        private const int SpriteSetSize = 128;

        /// <summary>
        /// Makes the policy network for a run: <paramref name="featureCount"/> features, of which the tile map and the
        /// sprites (if the config turns them on) are at the end.
        /// </summary>
        public static PolicyNetwork Create(int featureCount, TrainingConfig config)
            => new(NesEnvironment.Actions.Length, featureCount - NesEnvironment.PerceptionCount(config), NesEnvironment.TileCount(config),
                NesEnvironment.TileKinds(config), config.Sprites ? NesEnvironment.SpriteSlots : 0);

        /// <summary>Size of each tile number's learned vector: what the network makes of a kind of tile, unlabelled.</summary>
        private const int TileEmbeddingSize = 16;

        /// <param name="stateFeatures">Number of RAM state features given next to the screens (0 = screens only).</param>
        /// <param name="tileCells">Number of background tile numbers that follow the state features in the same input
        /// (the 32 x 30 tile map, see <see cref="NesEnvironment.TileColumns"/>), or 0 for none.</param>
        /// <param name="tileKinds">How many kinds of square the tile map tells apart (see <see cref="NesEnvironment.TileKinds"/>).</param>
        /// <param name="spriteSlots">Number of sprites that follow the tile map (each <see cref="NesEnvironment.SpriteValues"/>
        /// numbers), or 0 for none.</param>
        public PolicyNetwork(int actions, int stateFeatures = 0, int tileCells = 0, int tileKinds = 256, int spriteSlots = 0) : base(nameof(PolicyNetwork))
        {
            this.stateFeatures = stateFeatures;
            this.tileCells = tileCells;
            this.spriteSlots = spriteSlots;
            this.body = Sequential(
                Conv2d(NesEnvironment.StackedFrames, 32, 8, stride: 4), ReLU(),
                Conv2d(32, 64, 4, stride: 2), ReLU(),
                Conv2d(64, 64, 3, stride: 1), ReLU(),
                Flatten(),
                Linear(64 * 7 * 7, 512), ReLU());
            if (stateFeatures > 0 || tileCells > 0 || spriteSlots > 0)
            {
                // What the player owns and where they are, joined with what the screens show. The layer names and sizes
                // are the same as before tile maps when there are none, so older checkpoints still load.
                int joined = 512;
                if (stateFeatures > 0)
                {
                    this.stateBody = Sequential(Linear(stateFeatures, 64), ReLU());
                    joined += 64;
                }

                if (tileCells > 0)
                {
                    // The room as the game built it: each kind of square (tile number, and its palette when given) gets
                    // a learned vector (no labels: the network learns what each kind is for), then two small
                    // convolutions over the 30 x 32 grid.
                    this.tileEmbedding = Embedding(tileKinds, TileEmbeddingSize);
                    this.tileBody = Sequential(
                        Conv2d(TileEmbeddingSize, 32, 4, stride: 2), ReLU(),
                        Conv2d(32, 64, 3, stride: 2), ReLU(),
                        Flatten(),
                        Linear(64 * 6 * 7, 256), ReLU());
                    joined += 256;
                }

                if (spriteSlots > 0)
                {
                    // The things in the room (enemies, people, items, the player): each sprite's kind (tile number and
                    // palette, unlabelled) gets a learned vector, joined with its position and flips, and goes through the
                    // same two layers; the largest of each output over the shown sprites stands for the whole set, so
                    // their order in OAM (which games rotate to share flicker) doesn't matter.
                    this.spriteEmbedding = Embedding(4 * 256, TileEmbeddingSize);
                    this.spriteBody = Sequential(
                        Linear(TileEmbeddingSize + 4, 64), ReLU(),
                        Linear(64, SpriteSetSize), ReLU());
                    joined += SpriteSetSize;
                }

                this.combined = Sequential(Linear(joined, 512), ReLU());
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
            if (this.combined != null)
            {
                var parts = new List<Tensor> { features };
                if (this.stateBody != null)
                {
                    parts.Add(this.stateBody.forward(this.tileCells > 0 || this.spriteSlots > 0 ? state.narrow(1, 0, this.stateFeatures) : state));
                }

                if (this.tileEmbedding != null && this.tileBody != null)
                {
                    var tiles = state.narrow(1, this.stateFeatures, this.tileCells).to(torch.int64)
                        .view(-1, NesEnvironment.TileRows, NesEnvironment.TileColumns);
                    var embedded = this.tileEmbedding.forward(tiles).permute(0, 3, 1, 2);
                    parts.Add(this.tileBody.forward(embedded));
                }

                if (this.spriteEmbedding != null && this.spriteBody != null)
                {
                    // [batch, sprites, values]: shown, kind, x, y, flipped across, flipped down.
                    var sprites = state.narrow(1, this.stateFeatures + this.tileCells, this.spriteSlots * NesEnvironment.SpriteValues)
                        .view(-1, this.spriteSlots, NesEnvironment.SpriteValues);
                    var shown = sprites.narrow(2, 0, 1);
                    var kinds = this.spriteEmbedding.forward(sprites.select(2, 1).to(torch.int64));
                    var each = this.spriteBody.forward(torch.cat([kinds, sprites.narrow(2, 2, 4)], 2));

                    // The outputs are 0 or more (ReLU), so zeroing unshown sprites keeps them out of the largest; with
                    // none shown the set is all zeros.
                    parts.Add((each * shown).amax(1));
                }

                features = this.combined.forward(torch.cat(parts, 1));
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
