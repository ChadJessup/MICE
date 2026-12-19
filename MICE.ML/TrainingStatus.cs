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

        public long NewCellsLastUpdate { get; set; }

        /// <summary>Games started from an archived cell during the last update.</summary>
        public long ArchiveStartsLastUpdate { get; set; }

        /// <summary>Archive cells per value of the cell's first part (the level, for Zelda).</summary>
        public Dictionary<string, int> CellsByFirstPart { get; set; } = [];

        /// <summary>The cells most likely to be chosen as starting points next.</summary>
        public List<string> FrontierCells { get; set; } = [];

        /// <summary>The cells with the most progress behind them.</summary>
        public List<string> BestCells { get; set; } = [];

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

            File.Move(temp, path, overwrite: true);
        }

        public static TrainingStatus? Load(string path)
            => File.Exists(path) ? JsonSerializer.Deserialize<TrainingStatus>(File.ReadAllText(path), TrainingConfig.JsonOptions) : null;
    }
}
