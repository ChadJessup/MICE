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

        /// <summary>Steps allowed to reach the next route cell before the walk counts as failed and the game explores from there.</summary>
        public int SubgoalTimeoutSteps { get; set; } = 300;

        /// <summary>d goes up when more than this share of returns of the full d hops succeed.</summary>
        public double CurriculumRaise { get; set; } = 0.7;

        /// <summary>d goes down when fewer than this share succeed.</summary>
        public double CurriculumLower { get; set; } = 0.4;

        /// <summary>Returns of the full d hops needed before d is judged.</summary>
        public int CurriculumWindow { get; set; } = 64;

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
