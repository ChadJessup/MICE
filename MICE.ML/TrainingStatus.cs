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

        public double PolicyLoss { get; set; }

        public double ValueLoss { get; set; }

        /// <summary>How spread out the agent's choices are (2.83 = all 17 actions equally likely).</summary>
        public double Entropy { get; set; }

        public double ClipFraction { get; set; }

        /// <summary>How often each action was chosen in the last update, by name.</summary>
        public Dictionary<string, double> ActionShare { get; set; } = [];

        public string? LastCheckpoint { get; set; }

        public string? Snapshot { get; set; }

        public string? Error { get; set; }

        public void Save(string path)
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, TrainingConfig.JsonOptions));
            File.Move(temp, path, overwrite: true);
        }

        public static TrainingStatus? Load(string path)
            => File.Exists(path) ? JsonSerializer.Deserialize<TrainingStatus>(File.ReadAllText(path), TrainingConfig.JsonOptions) : null;
    }
}
