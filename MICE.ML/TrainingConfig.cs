using System.Text.Json;
using System.Text.Json.Serialization;

namespace MICE.ML
{
    /// <summary>
    /// Everything a training run is set up with. It is written to config.json in the run folder when a run starts, and
    /// read back from there when the run is resumed, so a run always continues with the settings it started with.
    /// The defaults follow the random network distillation paper (Burda et al. 2018) where the emulator allows it.
    /// </summary>
    public sealed class TrainingConfig
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Converters = { new JsonStringEnumConverter() },
        };

        /// <summary>The ROM the agent plays.</summary>
        public string RomPath { get; set; } = "";

        /// <summary>
        /// A game profile (see Games\) that turns RAM values into a progress reward on top of curiosity; empty = curiosity only.
        /// </summary>
        public string GameProfilePath { get; set; } = "";

        /// <summary>Weight of the progress advantage when it is added to the curiosity advantage (the RND paper uses 2).</summary>
        public double ProgressCoefficient { get; set; } = 2.0;

        /// <summary>Weight of the curiosity advantage (the RND paper uses 1).</summary>
        public double CuriosityCoefficient { get; set; } = 1.0;

        /// <summary>Discount for progress rewards; progress is counted per game (a game's end stops it).</summary>
        public double ProgressGamma { get; set; } = 0.999;

        // Environment

        /// <summary>Games played side by side; each one is a separate emulated NES.</summary>
        public int Environments { get; set; } = 32;

        /// <summary>Threads stepping the emulators (0 = processor count - 2, to leave the PC usable).</summary>
        public int EmulatorThreads { get; set; } = 0;

        /// <summary>Frames each chosen action is held for; the agent decides 15 times a second.</summary>
        public int FrameSkip { get; set; } = 4;

        /// <summary>Chance the previous action is repeated instead of the new one (sticky actions add randomness to a deterministic console).</summary>
        public double StickyActionChance { get; set; } = 0.25;

        /// <summary>Agent steps before a game is powered off and started again (4500 steps x 4 frames = 5 minutes of play).</summary>
        public int MaxEpisodeSteps { get; set; } = 4500;

        /// <summary>Most frames of nothing pressed after power-on, chosen at random per game, so games don't start in lock-step.</summary>
        public int MaxStartNoopFrames { get; set; } = 30;

        // Archive of places to start from (Go-Explore); needs a game profile with a cell definition.

        /// <summary>Chance a new game starts from an archived cell instead of power-on (0 = never; no archive is kept).</summary>
        public double ArchiveStartChance { get; set; } = 0.75;

        /// <summary>Agent steps a game started from an archived cell lasts: a short hop onward from there.</summary>
        public int ArchiveEpisodeSteps { get; set; } = 2000;

        /// <summary>Most cells the archive holds (each keeps a save state of about 85 KB).</summary>
        public int MaxArchiveCells { get; set; } = 5000;

        // Goal-conditioned play (policy-based Go-Explore, Ecoffet et al. 2021): games walk to archived cells along their
        // routes before exploring. Needs an archive and a profile with goal features. See Docs\GoalConditionedReturn.md.

        /// <summary>Games walk to their target cell instead of loading its save state (set when a run starts; can't change).</summary>
        public bool GoalConditioned { get; set; }

        /// <summary>Width of each goal block in the network's input. Fixed for the life of a run; unused slots are 0.</summary>
        public int GoalSlots { get; set; } = 32;

        /// <summary>Chance a game loads its target cell's save state and only explores (today's Go-Explore start).</summary>
        public double ExploreOnlyChance { get; set; } = 0.3;

        /// <summary>Chance a game walks the whole route from power-on (the rest start from the cell d hops before the target).</summary>
        public double PowerOnReturnChance { get; set; } = 0.1;

        /// <summary>Reward for each route cell reached, and once more on reaching the target.</summary>
        public double GoalReward { get; set; } = 1.0;

        /// <summary>How many route cells ahead count when reached (skipping past one is fine).</summary>
        public int PathWindow { get; set; } = 3;

        /// <summary>The shortest time limit for reaching the next route cell; past it the walk counts as failed (step 1 games then explore from there).</summary>
        public int SubgoalTimeoutSteps { get; set; } = 300;

        /// <summary>
        /// Each route cell's time limit is this many times the archive's own steps for that hop (clamped between
        /// SubgoalTimeoutSteps and MaxSubgoalTimeoutSteps), so hops the archive found slowly get enough time.
        /// </summary>
        public double HopTimeoutFactor { get; set; } = 2.0;

        /// <summary>The longest time limit one route cell can get.</summary>
        public int MaxSubgoalTimeoutSteps { get; set; } = 3000;

        /// <summary>
        /// Walks are paid this much per unit of distance closed towards the next cell's entry spot (the profile's entry
        /// goal features, e.g. where Link stood before entering); 0 = off. New goal runs (train --goals) use 0.5.
        /// </summary>
        public double EntryShaping { get; set; }

        /// <summary>
        /// Walks also pay for damage (the profile's negative progress terms, e.g. hearts lost) times this, and this much
        /// more for dying on the way; 0 = off (walks then pay only for route cells and shaping).
        /// </summary>
        public double WalkSafety { get; set; }

        /// <summary>d goes up when more than this share of returns of the full d hops succeed.</summary>
        public double CurriculumRaise { get; set; } = 0.7;

        /// <summary>d goes down when fewer than this share succeed.</summary>
        public double CurriculumLower { get; set; } = 0.4;

        /// <summary>Returns of the full d hops needed before d is judged.</summary>
        public int CurriculumWindow { get; set; } = 64;

        // Robustification (the Backward Algorithm of Salimans & Chen 2018 over an archive route): see Docs\Robustification.md.

        /// <summary>Explore: the usual run. Robustify: learn to play route.bin's route from power-on (made by the robustify command).</summary>
        public RunMode Mode { get; set; } = RunMode.Explore;

        /// <summary>Games start at a route cell in [s, s + StartWindow], so the later hops stay in practice.</summary>
        public int StartWindow { get; set; } = 3;

        /// <summary>s moves back when at least this share of the last CurriculumGames games from s reached the target.</summary>
        public double MoveBackAt { get; set; } = 0.5;

        /// <summary>s moves forward one hop when fewer than this share did.</summary>
        public double MoveForwardAt { get; set; } = 0.2;

        /// <summary>Games from s needed before s is judged.</summary>
        public int CurriculumGames { get; set; } = 32;

        /// <summary>Chance a game starts from power-on whatever s is (the honest test).</summary>
        public double PowerOnChance { get; set; } = 0.1;

        // Self-imitation learning (Oh et al. 2018) for goal walks (train --self-imitation): walks that reached their
        // target are replayed, and the policy learns to repeat their actions where they did better than it expects.

        /// <summary>Trains the policy on successful walks too (goal-conditioned and robustification runs).</summary>
        public bool SelfImitation { get; set; }

        /// <summary>Steps of successful walks kept (each about 28 KB with its four frames).</summary>
        public int SelfImitationSteps { get; set; } = 30_000;

        /// <summary>Steps per self-imitation minibatch.</summary>
        public int SelfImitationBatch { get; set; } = 256;

        /// <summary>Self-imitation minibatches after each PPO update.</summary>
        public int SelfImitationUpdates { get; set; } = 4;

        /// <summary>Weight of the self-imitation loss (its value part is weighted 0.01 of that, as in the paper).</summary>
        public double SelfImitationWeight { get; set; } = 1.0;

        /// <summary>Walks longer than this many steps aren't kept (their memory per game is reserved up front).</summary>
        public int SelfImitationMaxWalk { get; set; } = 1000;

        // Perception: the background tile map (train --tiles). See Docs\WorldModel.md and the tile notes in the step docs.

        /// <summary>Gives the network the 32 x 30 background tile numbers of each frame (unlabelled; it learns what they mean).</summary>
        public bool TileMap { get; set; }

        /// <summary>
        /// With the tile map: each square is its tile number and its background palette together (1,024 kinds, not 256),
        /// so the same tile in another palette can mean something else. Train --tiles turns it on for new runs; runs made
        /// before it keep plain tile numbers, so their checkpoints still load.
        /// </summary>
        public bool TilePalettes { get; set; }

        /// <summary>
        /// Gives the network the frame's 64 sprites (enemies, people, items, the player): each one's tile number and
        /// palette (unlabelled, learned like the tile map's squares), position and flips, as a set whose order doesn't
        /// matter (train --sprites).
        /// </summary>
        public bool Sprites { get; set; }

        // World model, stage 3a (train --world-model): learns how the game works beside PPO; changes nothing the agent
        // does. See Docs\WorldModel.md.

        /// <summary>Trains a world model (DreamerV3's RSSM) on everything played; the agent's learning is unchanged.</summary>
        public bool WorldModel { get; set; }

        /// <summary>Steps the replay buffer holds over all games (each about 7 KB plus its features).</summary>
        public int ReplaySteps { get; set; } = 600_000;

        /// <summary>Length of each training sequence, in agent steps.</summary>
        public int WorldModelSequence { get; set; } = 64;

        /// <summary>Sequences per world-model training step.</summary>
        public int WorldModelBatch { get; set; } = 16;

        /// <summary>World-model training steps after each PPO update.</summary>
        public int WorldModelSteps { get; set; } = 8;

        public double WorldModelLearningRate { get; set; } = 1e-4;

        /// <summary>Steps in the replay buffer before the world model starts training.</summary>
        public int WorldModelStart { get; set; } = 50_000;

        // Rollouts and PPO

        /// <summary>Steps each game takes between updates of the networks.</summary>
        public int RolloutSteps { get; set; } = 128;

        public int Epochs { get; set; } = 4;

        public int Minibatches { get; set; } = 4;

        public double LearningRate { get; set; } = 1e-4;

        /// <summary>Discount for curiosity rewards.</summary>
        public double Gamma { get; set; } = 0.99;

        public double GaeLambda { get; set; } = 0.95;

        public double ClipRange { get; set; } = 0.1;

        public double EntropyCoefficient { get; set; } = 0.01;

        public double ValueCoefficient { get; set; } = 0.5;

        public double MaxGradientNorm { get; set; } = 0.5;

        /// <summary>Share of each rollout the curiosity predictor trains on (the paper uses 32 / environments).</summary>
        public double PredictorUpdateProportion { get; set; } = 1.0;

        /// <summary>Steps per game of random play before training, to measure what screens look like for normalization.</summary>
        public int ObservationNormalizationSteps { get; set; } = 128;

        // Bookkeeping

        /// <summary>Updates between checkpoints.</summary>
        public int CheckpointEvery { get; set; } = 10;

        /// <summary>Updates between screenshots of the games in progress.</summary>
        public int SnapshotEvery { get; set; } = 1;

        /// <summary>Total agent steps (over all games) to train for; 0 = until stopped.</summary>
        public long MaxTotalSteps { get; set; } = 0;

        public int Seed { get; set; } = 1;

        /// <summary>"cuda" or "cpu".</summary>
        public string Device { get; set; } = "cuda";

        [JsonIgnore]
        public int ResolvedEmulatorThreads => this.EmulatorThreads > 0 ? this.EmulatorThreads : Math.Max(1, Environment.ProcessorCount - 2);

        public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));

        public static TrainingConfig Load(string path)
            => JsonSerializer.Deserialize<TrainingConfig>(File.ReadAllText(path), JsonOptions)
               ?? throw new InvalidDataException($"{path} holds no training settings.");
    }
}

namespace MICE.ML
{
    /// <summary>What a run does: explore the game (with or without goals), or robustify one route.</summary>
    public enum RunMode
    {
        Explore,
        Robustify,
    }
}
