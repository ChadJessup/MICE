namespace MICE.ML
{
    /// <summary>
    /// The part of a <see cref="ReturnCurriculum"/> kept in a checkpoint (state.json).
    /// </summary>
    public sealed class ReturnCurriculumState
    {
        public int Hops { get; set; } = 1;

        public long[] Attempts { get; set; } = [];

        public long[] Successes { get; set; } = [];

        public long PowerOnAttempts { get; set; }

        public long PowerOnSuccesses { get; set; }

        public int BestPowerOnHops { get; set; }

        public long HopsWalked { get; set; }

        public long StepsWalking { get; set; }

        public long ArchiveStepsForHops { get; set; }

        public static ReturnCurriculumState From(ReturnCurriculum c) => new()
        {
            Hops = c.Hops, Attempts = (long[])c.Attempts.Clone(), Successes = (long[])c.Successes.Clone(),
            PowerOnAttempts = c.PowerOnAttempts, PowerOnSuccesses = c.PowerOnSuccesses, BestPowerOnHops = c.BestPowerOnHops,
            HopsWalked = c.HopsWalked, StepsWalking = c.StepsWalking, ArchiveStepsForHops = c.ArchiveStepsForHops,
        };

        public void ApplyTo(ReturnCurriculum c)
        {
            c.Hops = Math.Max(1, this.Hops);
            Array.Copy(this.Attempts, c.Attempts, Math.Min(this.Attempts.Length, c.Attempts.Length));
            Array.Copy(this.Successes, c.Successes, Math.Min(this.Successes.Length, c.Successes.Length));
            c.PowerOnAttempts = this.PowerOnAttempts;
            c.PowerOnSuccesses = this.PowerOnSuccesses;
            c.BestPowerOnHops = this.BestPowerOnHops;
            c.HopsWalked = this.HopsWalked;
            c.StepsWalking = this.StepsWalking;
            c.ArchiveStepsForHops = this.ArchiveStepsForHops;
        }
    }

    /// <summary>
    /// Goal-conditioned runs: how far back along a route games start (d, in hops before the target cell), and how
    /// returns have gone. d rises while most returns of the full d hops succeed and falls when most fail, so games
    /// mostly start just beyond what the agent can already walk. Shared by all games; safe to call from the emulator threads.
    /// </summary>
    public sealed class ReturnCurriculum
    {
        /// <summary>Distance buckets for the success counts, by hops attempted (1-5, 6-20, 21-50, 51+).</summary>
        public static readonly (int From, int To, string Name)[] Buckets = [(1, 5, "1-5"), (6, 20, "6-20"), (21, 50, "21-50"), (51, int.MaxValue, "51+")];

        private readonly object gate = new();
        private readonly TrainingConfig config;
        private int windowAttempts;
        private int windowSuccesses;

        public ReturnCurriculum(TrainingConfig config)
        {
            this.config = config;
        }

        /// <summary>Gets or sets the hops before the target that ancestor-start games begin at.</summary>
        public int Hops { get; set; } = 1;

        /// <summary>Per bucket over the whole run: returns tried and returns that reached the target.</summary>
        public long[] Attempts { get; set; } = new long[Buckets.Length];

        public long[] Successes { get; set; } = new long[Buckets.Length];

        /// <summary>Failed walks this session by how they failed, indexed by <see cref="WalkFailure"/>.</summary>
        public long[] Failures { get; } = new long[Enum.GetValues<WalkFailure>().Length];

        /// <summary>Walks that timed out between cells, by the values of the cell's condition addresses at the time.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, long> BetweenCellStates { get; } = new();

        public void CountBetweenCells(string state) => this.BetweenCellStates.AddOrUpdate(state, 1, (_, n) => n + 1);

        /// <summary>Returns from power-on over the whole run, and the most hops one of them walked.</summary>
        public long PowerOnAttempts { get; set; }

        public long PowerOnSuccesses { get; set; }

        public int BestPowerOnHops { get; set; }

        /// <summary>Over the whole run: hops walked by successful returns, and the steps they took.</summary>
        public long HopsWalked { get; set; }

        public long StepsWalking { get; set; }

        /// <summary>Over the whole run: the archive's own steps for the same hops (its shortest known routes).</summary>
        public long ArchiveStepsForHops { get; set; }

        /// <summary>Returns finished since the last <see cref="TakeUpdateCounts"/>, and how many succeeded.</summary>
        private long updateAttempts;
        private long updateSuccesses;

        /// <summary>
        /// Records one finished return: the hops it set out to walk, the hops it walked, whether it reached the target,
        /// whether it started from power-on, and for a success the steps it took and the archive's steps for the same hops.
        /// </summary>
        public void Report(int hopsAttempted, int hopsWalked, bool reached, bool fromPowerOn, long steps, long archiveSteps, WalkFailure failure = WalkFailure.None)
        {
            lock (this.gate)
            {
                if (failure != WalkFailure.None)
                {
                    this.Failures[(int)failure]++;
                }

                int bucket = Array.FindIndex(Buckets, b => hopsAttempted >= b.From && hopsAttempted <= b.To);
                if (bucket >= 0)
                {
                    this.Attempts[bucket]++;
                    if (reached)
                    {
                        this.Successes[bucket]++;
                    }
                }

                this.updateAttempts++;
                if (reached)
                {
                    this.updateSuccesses++;
                    this.HopsWalked += hopsAttempted;
                    this.StepsWalking += steps;
                    this.ArchiveStepsForHops += archiveSteps;
                }

                if (fromPowerOn)
                {
                    this.PowerOnAttempts++;
                    if (reached)
                    {
                        this.PowerOnSuccesses++;
                    }

                    this.BestPowerOnHops = Math.Max(this.BestPowerOnHops, hopsWalked);
                }
                else if (hopsAttempted >= this.Hops)
                {
                    // Only returns of the full current distance say whether that distance is mastered.
                    this.windowAttempts++;
                    if (reached)
                    {
                        this.windowSuccesses++;
                    }
                }
            }
        }

        /// <summary>
        /// Moves d once enough returns of the current distance have finished (call after each update). Returns the
        /// success rate that decided it, or null when there weren't enough returns yet.
        /// </summary>
        public double? Adjust()
        {
            lock (this.gate)
            {
                if (this.windowAttempts < this.config.CurriculumWindow)
                {
                    return null;
                }

                double rate = this.windowSuccesses / (double)this.windowAttempts;
                if (rate > this.config.CurriculumRaise)
                {
                    this.Hops = this.Hops < 8 ? this.Hops + 1 : (int)Math.Ceiling(this.Hops * 1.25);
                }
                else if (rate < this.config.CurriculumLower)
                {
                    this.Hops = Math.Max(1, this.Hops <= 8 ? this.Hops - 1 : (int)Math.Floor(this.Hops / 1.25));
                }

                this.windowAttempts = 0;
                this.windowSuccesses = 0;
                return rate;
            }
        }

        /// <summary>
        /// Returns and clears the returns finished, and those that succeeded, since the last call.
        /// </summary>
        public (long Attempts, long Successes) TakeUpdateCounts()
        {
            lock (this.gate)
            {
                var counts = (this.updateAttempts, this.updateSuccesses);
                this.updateAttempts = 0;
                this.updateSuccesses = 0;
                return counts;
            }
        }
    }
}

namespace MICE.ML
{
    /// <summary>How a walk to a target failed.</summary>
    public enum WalkFailure
    {
        None,

        /// <summary>Link died on the way.</summary>
        Died,

        /// <summary>Time ran out while still in the cell the next goal is reached from (never found the way out).</summary>
        NeverLeft,

        /// <summary>Time ran out in another cell (went the wrong way).</summary>
        WrongCell,

        /// <summary>Time ran out between cells (a screen scroll, a menu, paused).</summary>
        BetweenCells,
    }
}
