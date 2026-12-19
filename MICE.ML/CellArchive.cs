using System.Text.Json;

namespace MICE.ML
{
    /// <summary>
    /// One archived cell: a kind of moment in the game (see <see cref="CellDefinition"/>), with a save state of the
    /// first or shortest way any game found to reach it.
    /// </summary>
    public sealed class ArchiveCell
    {
        public ulong Key { get; set; }

        /// <summary>The cell's part values, in the order of the profile's cell parts.</summary>
        public int[] Values { get; set; } = [];

        /// <summary>The emulator state to start a game from (not written to archive.json).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[] State { get; set; } = [];

        /// <summary>Progress reward collected from power-on to the saved state (over the chain of games that led here).</summary>
        public double Score { get; set; }

        /// <summary>Agent steps from power-on to the saved state.</summary>
        public long Steps { get; set; }

        /// <summary>Games that reached this cell.</summary>
        public long GamesVisited { get; set; }

        /// <summary>Games started from this cell.</summary>
        public long TimesChosen { get; set; }

        /// <summary>Games started from this cell since one of them last found a new cell.</summary>
        public long ChosenSinceNew { get; set; }

        /// <summary>New cells found by games started from this cell.</summary>
        public long CellsFound { get; set; }

        public long FoundAtUpdate { get; set; }
    }

    /// <summary>
    /// The archive of Go-Explore (Ecoffet et al. 2019/2021): every cell any game has reached, with a save state to start
    /// new games from. Games start mostly from cells that have been chosen or visited little, or whose games keep finding
    /// new cells, so play keeps going from the edge of what has been explored instead of from power-on each time.
    /// Shared by all games; every method is safe to call from the emulator threads.
    /// </summary>
    public sealed class CellArchive
    {
        private readonly object gate = new();
        private readonly Dictionary<ulong, ArchiveCell> cells = [];
        private readonly int maxCells;
        private long newCells;

        public CellArchive(int maxCells)
        {
            this.maxCells = maxCells;
        }

        /// <summary>
        /// Gets or sets the update number new cells are stamped with.
        /// </summary>
        public long CurrentUpdate { get; set; }

        public int Count
        {
            get
            {
                lock (this.gate)
                {
                    return this.cells.Count;
                }
            }
        }

        /// <summary>
        /// Returns and clears the number of cells added since the last call.
        /// </summary>
        public long TakeNewCellCount() => Interlocked.Exchange(ref this.newCells, 0);

        /// <summary>
        /// Records that a game reached a cell (call once per cell per game). Keeps its state when the cell is new or the
        /// game got there in fewer steps from power-on. Returns true when the cell is new.
        /// </summary>
        public bool Report(ulong key, ReadOnlySpan<int> values, Func<byte[]> saveState, double score, long steps, ulong? startCell)
        {
            lock (this.gate)
            {
                if (this.cells.TryGetValue(key, out var cell))
                {
                    cell.GamesVisited++;
                    if (steps < cell.Steps)
                    {
                        cell.State = saveState();
                        cell.Steps = steps;
                        cell.Score = score;
                    }

                    return false;
                }

                if (this.cells.Count >= this.maxCells)
                {
                    return false;
                }

                this.cells[key] = new ArchiveCell
                {
                    Key = key,
                    Values = values.ToArray(),
                    State = saveState(),
                    Score = score,
                    Steps = steps,
                    GamesVisited = 1,
                    FoundAtUpdate = this.CurrentUpdate,
                };
                this.newCells++;

                if (startCell is ulong start && this.cells.TryGetValue(start, out var from))
                {
                    from.ChosenSinceNew = 0;
                    from.CellsFound++;
                }

                return true;
            }
        }

        /// <summary>
        /// Picks a cell to start a game from, at random weighted toward the cells least tried and the ones furthest into
        /// the game, and counts it as chosen. Returns null when the archive is empty.
        /// </summary>
        public ArchiveCell? Choose(Random random)
        {
            lock (this.gate)
            {
                if (this.cells.Count == 0)
                {
                    return null;
                }

                double maxScore = Math.Max(1e-6, this.cells.Values.Max(c => c.Score));
                double total = 0;
                var weights = new double[this.cells.Count];
                var list = new ArchiveCell[this.cells.Count];
                int i = 0;
                foreach (var cell in this.cells.Values)
                {
                    list[i] = cell;
                    weights[i] = Weight(cell, maxScore);
                    total += weights[i];
                    i++;
                }

                double pick = random.NextDouble() * total;
                var chosen = list[^1];
                for (i = 0; i < list.Length; i++)
                {
                    pick -= weights[i];
                    if (pick <= 0)
                    {
                        chosen = list[i];
                        break;
                    }
                }

                chosen.TimesChosen++;
                chosen.ChosenSinceNew++;
                return chosen;
            }
        }

        /// <summary>
        /// The count-based weights of Go-Explore (each 1/sqrt(count + 1)), scaled up to double for the cells with the
        /// most progress behind them.
        /// </summary>
        private static double Weight(ArchiveCell cell, double maxScore)
            => (1 / Math.Sqrt(cell.TimesChosen + 1) + 1 / Math.Sqrt(cell.GamesVisited + 1) + 1 / Math.Sqrt(cell.ChosenSinceNew + 1))
               * (1 + Math.Max(0, cell.Score) / maxScore);

        /// <summary>
        /// Gets copies of the cells (without their states), most likely to be chosen first.
        /// </summary>
        public List<ArchiveCell> Snapshot()
        {
            lock (this.gate)
            {
                double maxScore = Math.Max(1e-6, this.cells.Values.DefaultIfEmpty().Max(c => c?.Score ?? 0));
                return this.cells.Values
                    .OrderByDescending(c => Weight(c, maxScore))
                    .Select(c => new ArchiveCell
                    {
                        Key = c.Key, Values = c.Values, State = c.State, Score = c.Score, Steps = c.Steps, GamesVisited = c.GamesVisited,
                        TimesChosen = c.TimesChosen, ChosenSinceNew = c.ChosenSinceNew, CellsFound = c.CellsFound, FoundAtUpdate = c.FoundAtUpdate,
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// Saves the cells with their states to archive.bin, and a readable list without states to archive.json.
        /// </summary>
        public void Save(string folder)
        {
            var cells = this.Snapshot();
            using (var writer = new BinaryWriter(File.Create(Path.Combine(folder, "archive.bin"))))
            {
                writer.Write(1); // format version
                writer.Write(cells.Count);
                foreach (var cell in cells)
                {
                    writer.Write(cell.Key);
                    writer.Write(cell.Values.Length);
                    foreach (var value in cell.Values)
                    {
                        writer.Write(value);
                    }

                    writer.Write(cell.Score);
                    writer.Write(cell.Steps);
                    writer.Write(cell.GamesVisited);
                    writer.Write(cell.TimesChosen);
                    writer.Write(cell.ChosenSinceNew);
                    writer.Write(cell.CellsFound);
                    writer.Write(cell.FoundAtUpdate);
                    writer.Write(cell.State.Length);
                    writer.Write(cell.State);
                }
            }

            File.WriteAllText(Path.Combine(folder, "archive.json"), JsonSerializer.Serialize(cells, TrainingConfig.JsonOptions));
        }

        public void Load(string folder)
        {
            var path = Path.Combine(folder, "archive.bin");
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadInt32() != 1)
            {
                throw new InvalidDataException($"{path} is from another archive format.");
            }

            int count = reader.ReadInt32();
            lock (this.gate)
            {
                this.cells.Clear();
                for (int c = 0; c < count; c++)
                {
                    var cell = new ArchiveCell { Key = reader.ReadUInt64() };
                    cell.Values = new int[reader.ReadInt32()];
                    for (int v = 0; v < cell.Values.Length; v++)
                    {
                        cell.Values[v] = reader.ReadInt32();
                    }

                    cell.Score = reader.ReadDouble();
                    cell.Steps = reader.ReadInt64();
                    cell.GamesVisited = reader.ReadInt64();
                    cell.TimesChosen = reader.ReadInt64();
                    cell.ChosenSinceNew = reader.ReadInt64();
                    cell.CellsFound = reader.ReadInt64();
                    cell.FoundAtUpdate = reader.ReadInt64();
                    cell.State = reader.ReadBytes(reader.ReadInt32());
                    this.cells[cell.Key] = cell;
                }
            }
        }
    }
}
