using System.Text.Json;

namespace MICE.ML
{
    /// <summary>
    /// What a run is doing, written to status.json in the run folder after every update so it can be read at any time
    /// (by the status command, or by hand). Numbers are for the last update unless they say otherwise.
    /// </summary>
    public sealed class TrainingStatus
    {
        public string State { get; set; } = "starting";

        public string RomPath { get; set; } = "";

        public string Device { get; set; } = "";

        public DateTime StartedUtc { get; set; }

        public DateTime UpdatedUtc { get; set; }

        /// <summary>Training time over all sessions of this run.</summary>
        public double TrainingHours { get; set; }

        public long Updates { get; set; }

        /// <summary>Agent steps over all games.</summary>
        public long TotalSteps { get; set; }

        /// <summary>Emulated frames over all games.</summary>
        public long TotalFrames { get; set; }

        /// <summary>Hours of play the frames add up to, at the NES's 60 frames a second.</summary>
        public double PlayHours { get; set; }

        public double FramesPerSecond { get; set; }

        public long EpisodesFinished { get; set; }

        /// <summary>Games ended by the profile's end conditions (e.g. the player died) since this training session started.</summary>
        public long GamesEndedByRuleThisSession { get; set; }

        /// <summary>Different rough screens (see NesEnvironment.CoarseKey) reached since the run started: the plainest measure of exploring.</summary>
        public long DistinctScreens { get; set; }

        /// <summary>New rough screens found during the last update.</summary>
        public long NewScreensLastUpdate { get; set; }

        /// <summary>Mean curiosity reward per step, before normalization; it falls as the agent gets used to what it sees.</summary>
        public double MeanCuriosity { get; set; }

        public double PredictorLoss { get; set; }

        /// <summary>The game profile in use, if any.</summary>
        public string? GameProfile { get; set; }

        /// <summary>Progress reward collected by all games during the last update.</summary>
        public double ProgressLastUpdate { get; set; }

        /// <summary>Mean progress reward per finished game, over the games that finished in the last 10 updates.</summary>
        public double MeanGameProgress { get; set; }

        /// <summary>Best progress reward of a single game so far in the run.</summary>
        public double BestGameProgress { get; set; }

        /// <summary>
        /// Per profile term, the best value one game has reached so far in the run (highest value, places visited, or
        /// for "lost" terms the count in that same game).
        /// </summary>
        public Dictionary<string, int> BestProgress { get; set; } = [];

        /// <summary>Per profile term, the best value among the games being played right now.</summary>
        public Dictionary<string, int> CurrentBestProgress { get; set; } = [];

        public double PolicyLoss { get; set; }

        public double ValueLoss { get; set; }

        /// <summary>How spread out the agent's choices are (2.83 = all 17 actions equally likely).</summary>
        public double Entropy { get; set; }

        public double ClipFraction { get; set; }

        /// <summary>How often each action was chosen in the last update, by name.</summary>
        public Dictionary<string, double> ActionShare { get; set; } = [];

        /// <summary>Cells in the archive of places to start games from (Go-Explore).</summary>
        public long ArchiveCells { get; set; }

        /// <summary>This session: cells whose start state was swapped for a preferred one (e.g. healthier), not a shorter route.</summary>
        public long PreferredSwaps { get; set; }

        public long NewCellsLastUpdate { get; set; }

        /// <summary>Games started from an archived cell during the last update.</summary>
        public long ArchiveStartsLastUpdate { get; set; }

        /// <summary>Archive cells per value of the cell's first part (the level, for Zelda).</summary>
        public Dictionary<string, int> CellsByFirstPart { get; set; } = [];

        /// <summary>The cells most likely to be chosen as starting points next.</summary>
        public List<string> FrontierCells { get; set; } = [];

        /// <summary>The cells with the most progress behind them.</summary>
        public List<string> BestCells { get; set; } = [];

        /// <summary>Whether games walk to their target cells (goal-conditioned run); the return fields below are only set then.</summary>
        public bool GoalConditioned { get; set; }

        /// <summary>d: how many hops before the target most returns start.</summary>
        public int ReturnHops { get; set; }

        /// <summary>The success rate of full-d returns that last moved d (or kept it).</summary>
        public double? LastCurriculumRate { get; set; }

        /// <summary>Returns that finished during the last update, and those that reached their target.</summary>
        public long ReturnsLastUpdate { get; set; }

        public long ReturnSuccessesLastUpdate { get; set; }

        /// <summary>Share of the last update's steps spent walking to a target.</summary>
        public double ReturningShare { get; set; }

        /// <summary>Over the run, per distance bucket (hops attempted): "successes of attempts (rate)".</summary>
        public Dictionary<string, string> ReturnsByDistance { get; set; } = [];

        /// <summary>This session: failed walks by how they failed (Died, NeverLeft, WrongCell, BetweenCells).</summary>
        public Dictionary<string, long> WalkFailures { get; set; } = [];

        /// <summary>This session: walks that timed out between cells, by the cell condition addresses' values then (top 5).</summary>
        public Dictionary<string, long> BetweenCellStates { get; set; } = [];

        /// <summary>Over the run: returns from power-on, those that reached the target, and the most hops one walked.</summary>
        public long PowerOnReturns { get; set; }

        public long PowerOnReturnSuccesses { get; set; }

        public int BestPowerOnHops { get; set; }

        /// <summary>Over the run's successful returns: agent steps per hop, and the archive's own steps per hop on the same routes.</summary>
        public double StepsPerHop { get; set; }

        public double ArchiveStepsPerHop { get; set; }

        /// <summary>Whether this is a robustification run; the robust fields below are only set then.</summary>
        public bool Robustify { get; set; }

        /// <summary>s, as a route index: -1 = power-on, 0 = the first cell after it.</summary>
        public int RobustStart { get; set; }

        /// <summary>Cells on the route, the target last.</summary>
        public int RouteCells { get; set; }

        /// <summary>Whether games from power-on reach the target at least MoveBackAt of the time (the goal).</summary>
        public bool RobustDone { get; set; }

        /// <summary>The success rate from s that last moved s (or kept it); null until s is first judged.</summary>
        public double? RobustLastRate { get; set; }

        /// <summary>Games that finished in the last update, and those that reached the target.</summary>
        public long RobustGamesLastUpdate { get; set; }

        public long RobustSuccessesLastUpdate { get; set; }

        /// <summary>Over the run, by hops from the start to the target: "reached of games (rate)".</summary>
        public Dictionary<string, string> RobustByDistance { get; set; } = [];

        /// <summary>Over the run: games from power-on, those that reached the target, mean and most route cells reached.</summary>
        public long PowerOnGames { get; set; }

        public long PowerOnSuccesses { get; set; }

        public double MeanPowerOnCells { get; set; }

        public int FurthestFromPowerOn { get; set; }

        /// <summary>Steps from power-on to the target: successful games' mean, and the archive route's.</summary>
        public double PowerOnStepsToTarget { get; set; }

        public long RouteStepsToTarget { get; set; }

        /// <summary>The route cells most games fail to reach, most failures first.</summary>
        public List<string> HardHops { get; set; } = [];

        /// <summary>Screens of the hard hops, written with each checkpoint.</summary>
        public string? HardHopsPicture { get; set; }

        /// <summary>Whether self-imitation is on; the self-imitation fields below are only set then.</summary>
        public bool SelfImitation { get; set; }

        /// <summary>Steps of successful walks held, and successful walks kept over this session.</summary>
        public long SelfImitationSteps { get; set; }

        public long SelfImitationWalks { get; set; }

        /// <summary>The last update's self-imitation loss, and the share of sampled steps that still beat the value (still teach something).</summary>
        public double SelfImitationLoss { get; set; }

        public double SelfImitationUseful { get; set; }

        /// <summary>Whether a world model trains in this run; the world-model fields below are only set then.</summary>
        public bool WorldModel { get; set; }

        /// <summary>Steps in the world model's replay buffer.</summary>
        public long ReplaySteps { get; set; }

        /// <summary>World-model training steps over this session.</summary>
        public long WorldModelTrainingSteps { get; set; }

        /// <summary>The world model's total loss and its parts, over the last update's training steps.</summary>
        public double WorldModelLoss { get; set; }

        public string? WorldModelLosses { get; set; }

        /// <summary>How often the imagined cell is right k steps ahead (measured at checkpoints).</summary>
        public Dictionary<string, string> WorldModelAccuracy { get; set; } = [];

        public string? LastCheckpoint { get; set; }

        public string? Snapshot { get; set; }

        /// <summary>Screens of the frontier cells, written with each checkpoint.</summary>
        public string? Frontier { get; set; }

        public string? Error { get; set; }

        public void Save(string path)
        {
            // Flushed to the disk before the swap, so a crash or power cut leaves the old file or the new one, never zeros.
            var temp = path + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                file.Write(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, TrainingConfig.JsonOptions)));
                file.Flush(flushToDisk: true);
            }

            Retry.FileOperation(() => File.Move(temp, path, overwrite: true));
        }

        public static TrainingStatus? Load(string path)
            => File.Exists(path) ? JsonSerializer.Deserialize<TrainingStatus>(File.ReadAllText(path), TrainingConfig.JsonOptions) : null;
    }
}
