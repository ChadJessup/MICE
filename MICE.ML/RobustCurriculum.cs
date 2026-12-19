namespace MICE.ML
{
    /// <summary>
    /// Robustification runs: the Backward Algorithm (Salimans &amp; Chen 2018) over a route. Games start at a cell s on the
    /// route (or a little after it) and walk to the target; when enough of them get there, s moves back towards power-on.
    /// Start indexes are route indexes: -1 is power-on, 0 the first cell after it, and the last start is the cell just
    /// before the target. Shared by all games; safe to call from the emulator threads.
    /// </summary>
    public sealed class RobustCurriculum
    {
        private const int Remembered = 64;

        private readonly object gate = new();
        private readonly TrainingConfig config;
        private readonly Dictionary<int, Queue<bool>> results = [];
        private long updateGames;
        private long updateSuccesses;

        public RobustCurriculum(TrainingConfig config, int routeCells)
        {
            this.config = config;
            this.RouteCells = routeCells;
            this.Start = this.LastStart;
            this.Failures = new long[routeCells];
            this.Deaths = new long[routeCells];
        }

        /// <summary>Cells on the route, the target last.</summary>
        public int RouteCells { get; }

        /// <summary>The last start: the cell just before the target (-1, power-on, for a one-cell route).</summary>
        public int LastStart => this.RouteCells - 2;

        /// <summary>s: where the curriculum's games start (-1 = power-on).</summary>
        public int Start { get; set; }

        /// <summary>Per bucket of hops to walk (see <see cref="ReturnCurriculum.Buckets"/>): games, and games that reached the target.</summary>
        public long[] Attempts { get; set; } = new long[ReturnCurriculum.Buckets.Length];

        public long[] Successes { get; set; } = new long[ReturnCurriculum.Buckets.Length];

        /// <summary>Per route cell: games that failed on the way to it, and how many of those died.</summary>
        public long[] Failures { get; set; }

        public long[] Deaths { get; set; }

        /// <summary>Games from power-on: count, those that reached the target, hops reached in all, and the furthest.</summary>
        public long PowerOnGames { get; set; }

        public long PowerOnSuccesses { get; set; }

        public long PowerOnHopsReached { get; set; }

        public int FurthestFromPowerOn { get; set; }

        /// <summary>Successful games from power-on: steps they took in all.</summary>
        public long PowerOnSuccessSteps { get; set; }

        /// <summary>
        /// Gets whether games from power-on reach the target in at least MoveBackAt of their last 64 tries.
        /// </summary>
        public bool Done
        {
            get
            {
                lock (this.gate)
                {
                    return this.Start == -1 && this.results.TryGetValue(-1, out var q) && q.Count >= Remembered &&
                           q.Count(r => r) / (double)q.Count >= this.config.MoveBackAt;
                }
            }
        }

        /// <summary>Hops a game starting at <paramref name="start"/> walks to the target.</summary>
        public int HopsFrom(int start) => this.RouteCells - 1 - start;

        /// <summary>
        /// Picks where a game starts: power-on with the configured chance, else a cell in [s, s + StartWindow].
        /// </summary>
        public int PickStart(Random random)
        {
            if (random.NextDouble() < this.config.PowerOnChance)
            {
                return -1;
            }

            int start = this.Start;
            int last = Math.Max(start, Math.Min(start + this.config.StartWindow, this.LastStart));
            return random.Next(start, last + 1);
        }

        /// <summary>
        /// Records a finished game: where it started, whether it reached the target, how many route cells it reached,
        /// its steps, and for a failure the route cell it was heading for and whether it died.
        /// </summary>
        public void Report(int start, bool reached, int cellsReached, long steps, int failedAt, bool died)
        {
            lock (this.gate)
            {
                if (!this.results.TryGetValue(start, out var queue))
                {
                    this.results[start] = queue = new Queue<bool>();
                }

                queue.Enqueue(reached);
                if (queue.Count > Remembered)
                {
                    queue.Dequeue();
                }

                int hops = this.HopsFrom(start);
                int bucket = Array.FindIndex(ReturnCurriculum.Buckets, b => hops >= b.From && hops <= b.To);
                if (bucket >= 0)
                {
                    this.Attempts[bucket]++;
                    if (reached)
                    {
                        this.Successes[bucket]++;
                    }
                }

                this.updateGames++;
                if (reached)
                {
                    this.updateSuccesses++;
                }
                else if (failedAt >= 0 && failedAt < this.RouteCells)
                {
                    this.Failures[failedAt]++;
                    if (died)
                    {
                        this.Deaths[failedAt]++;
                    }
                }

                if (start == -1)
                {
                    this.PowerOnGames++;
                    this.PowerOnHopsReached += cellsReached;
                    this.FurthestFromPowerOn = Math.Max(this.FurthestFromPowerOn, cellsReached);
                    if (reached)
                    {
                        this.PowerOnSuccesses++;
                        this.PowerOnSuccessSteps += steps;
                    }
                }
            }
        }

        /// <summary>
        /// Moves s once its last CurriculumGames games are in (call after each update): back when at least MoveBackAt
        /// reached the target (1 hop, 2 past 8 hops from the end, 4 past 32), forward one when fewer than MoveForwardAt
        /// did. Returns the success rate that was judged, or null when there weren't enough games yet.
        /// </summary>
        public double? Adjust()
        {
            lock (this.gate)
            {
                if (!this.results.TryGetValue(this.Start, out var queue) || queue.Count < this.config.CurriculumGames)
                {
                    return null;
                }

                var recent = queue.Skip(queue.Count - this.config.CurriculumGames).ToList();
                double rate = recent.Count(r => r) / (double)recent.Count;
                if (rate >= this.config.MoveBackAt && this.Start > -1)
                {
                    int hops = this.HopsFrom(this.Start);
                    int step = hops > 32 ? 4 : hops > 8 ? 2 : 1;
                    this.Start = Math.Max(-1, this.Start - step);
                }
                else if (rate < this.config.MoveForwardAt && this.Start < this.LastStart)
                {
                    this.Start++;
                }

                return rate;
            }
        }

        /// <summary>
        /// Returns and clears the games finished, and those that reached the target, since the last call.
        /// </summary>
        public (long Games, long Successes) TakeUpdateCounts()
        {
            lock (this.gate)
            {
                var counts = (this.updateGames, this.updateSuccesses);
                this.updateGames = 0;
                this.updateSuccesses = 0;
                return counts;
            }
        }

        /// <summary>
        /// Forgets every result (after the random play that measures screens at the start of a run).
        /// </summary>
        public void ResetCounts()
        {
            lock (this.gate)
            {
                this.results.Clear();
                Array.Clear(this.Attempts);
                Array.Clear(this.Successes);
                Array.Clear(this.Failures);
                Array.Clear(this.Deaths);
                this.PowerOnGames = this.PowerOnSuccesses = this.PowerOnHopsReached = this.PowerOnSuccessSteps = 0;
                this.FurthestFromPowerOn = 0;
                this.updateGames = this.updateSuccesses = 0;
            }
        }
    }

    /// <summary>
    /// The part of a <see cref="RobustCurriculum"/> kept in a checkpoint (state.json). The recent results per start
    /// aren't kept: after a resume s is judged on new games.
    /// </summary>
    public sealed class RobustCurriculumState
    {
        public int Start { get; set; }

        public long[] Attempts { get; set; } = [];

        public long[] Successes { get; set; } = [];

        public long[] Failures { get; set; } = [];

        public long[] Deaths { get; set; } = [];

        public long PowerOnGames { get; set; }

        public long PowerOnSuccesses { get; set; }

        public long PowerOnHopsReached { get; set; }

        public int FurthestFromPowerOn { get; set; }

        public long PowerOnSuccessSteps { get; set; }

        public static RobustCurriculumState From(RobustCurriculum c) => new()
        {
            Start = c.Start, Attempts = (long[])c.Attempts.Clone(), Successes = (long[])c.Successes.Clone(),
            Failures = (long[])c.Failures.Clone(), Deaths = (long[])c.Deaths.Clone(),
            PowerOnGames = c.PowerOnGames, PowerOnSuccesses = c.PowerOnSuccesses, PowerOnHopsReached = c.PowerOnHopsReached,
            FurthestFromPowerOn = c.FurthestFromPowerOn, PowerOnSuccessSteps = c.PowerOnSuccessSteps,
        };

        public void ApplyTo(RobustCurriculum c)
        {
            c.Start = Math.Clamp(this.Start, -1, c.LastStart);
            Array.Copy(this.Attempts, c.Attempts, Math.Min(this.Attempts.Length, c.Attempts.Length));
            Array.Copy(this.Successes, c.Successes, Math.Min(this.Successes.Length, c.Successes.Length));
            Array.Copy(this.Failures, c.Failures, Math.Min(this.Failures.Length, c.Failures.Length));
            Array.Copy(this.Deaths, c.Deaths, Math.Min(this.Deaths.Length, c.Deaths.Length));
            c.PowerOnGames = this.PowerOnGames;
            c.PowerOnSuccesses = this.PowerOnSuccesses;
            c.PowerOnHopsReached = this.PowerOnHopsReached;
            c.FurthestFromPowerOn = this.FurthestFromPowerOn;
            c.PowerOnSuccessSteps = this.PowerOnSuccessSteps;
        }
    }
}
