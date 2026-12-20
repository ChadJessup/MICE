using System.Text;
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

        /// <summary>
        /// The 2 KB of RAM at the saved moment (not written to archive.json): goal features are read from it, and the
        /// cell can be given a new key when the cell definition changes (see <see cref="CellArchive.Rekey"/>).
        /// Empty for cells saved before archives kept RAM.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[] Ram { get; set; } = [];

        /// <summary>
        /// The 2 KB of RAM from the moment just before the cell was reached on its route (not written to archive.json):
        /// where the player stood, for entry goal features. Empty when it was reached straight after a start.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[] EntryRam { get; set; } = [];

        /// <summary>
        /// Whether <see cref="Parent"/> names a cell: the one the game was in just before reaching this one, on the
        /// route that set <see cref="Steps"/>. Cells reached first after power-on have none.
        /// </summary>
        public bool HasParent { get; set; }

        public ulong Parent { get; set; }

        /// <summary>How good the saved moment is to start from (the profile's cell preference, e.g. health); recomputed from the RAM on load.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public int Preference { get; set; }

        /// <summary>Progress reward collected from power-on to the saved state (over the chain of games that led here).</summary>
        public double Score { get; set; }

        /// <summary>Agent steps from power-on to the saved state.</summary>
        public long Steps { get; set; }

        /// <summary>Games that reached this cell.</summary>
        public long GamesVisited { get; set; }

        /// <summary>Games started from this cell (or, in goal-conditioned runs, sent to it).</summary>
        public long TimesChosen { get; set; }

        /// <summary>Games started from this cell since one of them last found a new cell.</summary>
        public long ChosenSinceNew { get; set; }

        /// <summary>New cells found by games started from this cell.</summary>
        public long CellsFound { get; set; }

        public long FoundAtUpdate { get; set; }

        /// <summary>Goal-conditioned runs: games that tried to walk to this cell, and those that got there.</summary>
        public long ReturnAttempts { get; set; }

        public long ReturnSuccesses { get; set; }

        internal ArchiveCell Copy(bool withState) => new()
        {
            Key = this.Key, Values = this.Values, State = withState ? this.State : [], Ram = withState ? this.Ram : [], EntryRam = withState ? this.EntryRam : [],
            HasParent = this.HasParent, Parent = this.Parent, Preference = this.Preference, Score = this.Score, Steps = this.Steps,
            GamesVisited = this.GamesVisited, TimesChosen = this.TimesChosen, ChosenSinceNew = this.ChosenSinceNew,
            CellsFound = this.CellsFound, FoundAtUpdate = this.FoundAtUpdate,
            ReturnAttempts = this.ReturnAttempts, ReturnSuccesses = this.ReturnSuccesses,
        };
    }

    /// <summary>
    /// The archive of Go-Explore (Ecoffet et al. 2019/2021): every cell any game has reached, with a save state to start
    /// new games from. Games start mostly from cells that have been chosen or visited little, or whose games keep finding
    /// new cells, so play keeps going from the edge of what has been explored instead of from power-on each time.
    /// Each cell also links to the cell before it on its shortest known route, so the route from power-on to any cell
    /// can be followed (goal-conditioned runs walk it). Shared by all games; every method is safe to call from the
    /// emulator threads.
    /// </summary>
    public sealed class CellArchive
    {
        private const int FormatVersion = 3;

        private readonly object gate = new();
        private readonly Dictionary<ulong, ArchiveCell> cells = [];
        private readonly int maxCells;
        private long newCells;

        public CellArchive(int maxCells, string fingerprint = "")
        {
            this.maxCells = maxCells;
            this.Fingerprint = fingerprint;
        }

        /// <summary>
        /// Gets the fingerprint of the cell definition the keys were made with (see <see cref="CellDefinition.Fingerprint"/>);
        /// empty for archives saved before fingerprints were kept.
        /// </summary>
        public string Fingerprint { get; private set; }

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

        /// <summary>Gets how many times a cell's start state was swapped for a preferred one (not a shorter route).</summary>
        public long PreferredSwaps { get; private set; }

        /// <summary>
        /// Recomputes every cell's preference from its stored RAM (after loading, or when the profile's preference changes).
        /// </summary>
        public void RecomputePreference(CellDefinition definition)
        {
            lock (this.gate)
            {
                foreach (var cell in this.cells.Values)
                {
                    cell.Preference = cell.Ram.Length > 0 ? definition.Preference(cell.Ram) : 0;
                }
            }
        }

        /// <summary>
        /// Records that a game reached a cell (call once per cell per game). Keeps its state, RAM, entry RAM and parent when the cell
        /// is new or the game got there in fewer steps from power-on. <paramref name="previousCell"/> is the cell the game
        /// was in just before (null right after power-on). Returns true when the cell is new.
        /// </summary>
        public bool Report(ulong key, ReadOnlySpan<int> values, Func<byte[]> saveState, ReadOnlySpan<byte> ram, ReadOnlySpan<byte> entryRam, double score, long steps, ulong? startCell, ulong? previousCell, int preference = 0)
        {
            lock (this.gate)
            {
                // A parent always has fewer steps than its child (it was reached earlier on the same route, and steps only
                // ever go down), so following parents never loops. One that isn't archived (the archive was full) is no parent.
                bool hasParent = previousCell is ulong p && p != key && this.cells.ContainsKey(p);
                if (this.cells.TryGetValue(key, out var cell))
                {
                    cell.GamesVisited++;
                    if (steps < cell.Steps)
                    {
                        // A shorter route: it becomes the cell's route. Its moment becomes the start state unless the
                        // kept one is preferred (healthier, with the profile's preference).
                        if (preference >= cell.Preference)
                        {
                            cell.State = saveState();
                            cell.Ram = ram.ToArray();
                            cell.Preference = preference;
                        }

                        cell.EntryRam = entryRam.ToArray();
                        cell.Steps = steps;
                        cell.Score = score;
                        cell.HasParent = hasParent;
                        cell.Parent = hasParent ? previousCell!.Value : 0;
                    }
                    else if (preference > cell.Preference && steps <= 2 * cell.Steps)
                    {
                        // Not shorter, but a better moment to start from (e.g. more health): only the start state changes;
                        // the route, entry spot and steps stay the shortest known.
                        cell.State = saveState();
                        cell.Ram = ram.ToArray();
                        cell.Preference = preference;
                        this.PreferredSwaps++;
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
                    Ram = ram.ToArray(),
                    Preference = preference,
                    EntryRam = entryRam.ToArray(),
                    HasParent = hasParent,
                    Parent = hasParent ? previousCell!.Value : 0,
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
        /// Picks a cell to start a game from (or to send a game to), at random weighted toward the cells least tried and
        /// the ones furthest into the game, and counts it as chosen. Returns null when the archive is empty.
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
        /// Gets the route to <paramref name="key"/>: its chain of parents back to the first cell after power-on, first cell
        /// first and <paramref name="key"/> last. The cells are copies with their states and RAM. Empty when the cell isn't archived.
        /// </summary>
        public List<ArchiveCell> Route(ulong key)
        {
            lock (this.gate)
            {
                var route = new List<ArchiveCell>();
                var seen = new HashSet<ulong>();
                while (this.cells.TryGetValue(key, out var cell) && seen.Add(key))
                {
                    route.Add(cell.Copy(withState: true));
                    if (!cell.HasParent)
                    {
                        break;
                    }

                    key = cell.Parent;
                }

                route.Reverse();
                return route;
            }
        }

        /// <summary>
        /// Records the outcome of a game's walk to a cell (goal-conditioned runs).
        /// </summary>
        public void ReportReturn(ulong key, bool reached)
        {
            lock (this.gate)
            {
                if (this.cells.TryGetValue(key, out var cell))
                {
                    cell.ReturnAttempts++;
                    if (reached)
                    {
                        cell.ReturnSuccesses++;
                    }
                }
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
        /// Gets copies of the cells (with their states, for saving and screenshots), most likely to be chosen first.
        /// </summary>
        public List<ArchiveCell> Snapshot()
        {
            lock (this.gate)
            {
                double maxScore = Math.Max(1e-6, this.cells.Values.DefaultIfEmpty().Max(c => c?.Score ?? 0));
                return this.cells.Values
                    .OrderByDescending(c => Weight(c, maxScore))
                    .Select(c => c.Copy(withState: true))
                    .ToList();
            }
        }

        /// <summary>
        /// Gets the number of parent links from <paramref name="key"/> back to its first cell (0 for a first cell).
        /// </summary>
        public int Depth(ulong key)
        {
            lock (this.gate)
            {
                int depth = 0;
                var seen = new HashSet<ulong>();
                while (this.cells.TryGetValue(key, out var cell) && cell.HasParent && seen.Add(key))
                {
                    depth++;
                    key = cell.Parent;
                }

                return depth;
            }
        }

        /// <summary>
        /// Saves the cells with their states and RAM to archive.bin, and a readable list without them to archive.json.
        /// </summary>
        public void Save(string folder) => this.SaveAs(folder, "archive.bin");

        private void SaveAs(string folder, string fileName)
        {
            var cells = this.Snapshot();
            using (var writer = new BinaryWriter(File.Create(Path.Combine(folder, fileName))))
            {
                writer.Write(FormatVersion);
                writer.Write(this.Fingerprint);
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
                    writer.Write(cell.HasParent);
                    writer.Write(cell.Parent);
                    writer.Write(cell.ReturnAttempts);
                    writer.Write(cell.ReturnSuccesses);
                    writer.Write(cell.Ram.Length);
                    writer.Write(cell.Ram);
                    writer.Write(cell.EntryRam.Length);
                    writer.Write(cell.EntryRam);
                }
            }

            if (fileName == "archive.bin")
            {
                File.WriteAllText(Path.Combine(folder, "archive.json"), JsonSerializer.Serialize(cells, TrainingConfig.JsonOptions));
            }
        }

        /// <summary>
        /// Loads archive.bin from <paramref name="folder"/>: format 3, 2 (no entry RAM) or 1 (no RAM, parents or fingerprint).
        /// </summary>
        public void Load(string folder)
        {
            var path = Path.Combine(folder, "archive.bin");
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new BinaryReader(File.OpenRead(path));
            int version = reader.ReadInt32();
            if (version < 1 || version > FormatVersion)
            {
                throw new InvalidDataException($"{path} is from another archive format.");
            }

            var fingerprint = version >= 2 ? reader.ReadString() : "";
            int count = reader.ReadInt32();
            lock (this.gate)
            {
                this.Fingerprint = fingerprint;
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
                    if (version >= 2)
                    {
                        cell.HasParent = reader.ReadBoolean();
                        cell.Parent = reader.ReadUInt64();
                        cell.ReturnAttempts = reader.ReadInt64();
                        cell.ReturnSuccesses = reader.ReadInt64();
                        cell.Ram = reader.ReadBytes(reader.ReadInt32());
                        if (version >= 3)
                        {
                            cell.EntryRam = reader.ReadBytes(reader.ReadInt32());
                        }
                    }

                    this.cells[cell.Key] = cell;
                }
            }
        }

        /// <summary>
        /// Gives every cell its key under <paramref name="definition"/>, read from the cell's stored RAM, and keeps the
        /// routes connected. Cells whose RAM no longer counts as a cell (or that have no RAM) are dropped, and their
        /// children take the dropped cell's own parent. Cells that now share a key are merged: the one with the fewest
        /// steps keeps its state, RAM and parent, and the counts are added up. A finer definition can't make cells that
        /// were never saved: each old cell becomes one new cell, and the finer ones are found by play. Saves the old
        /// archive as archive.before-rekey.bin in <paramref name="folder"/> first, then the new one as archive.bin.
        /// Returns a report of what changed.
        /// </summary>
        public string Rekey(CellDefinition definition, string folder)
        {
            lock (this.gate)
            {
                this.SaveAs(folder, "archive.before-rekey.bin");

                var old = this.cells;
                var newKey = new Dictionary<ulong, ulong>();
                var newValues = new Dictionary<ulong, int[]>();
                int noRam = 0, notACell = 0;
                foreach (var cell in old.Values)
                {
                    var values = new int[definition.Parts.Count];
                    if (cell.Ram.Length == 0)
                    {
                        noRam++;
                    }
                    else if (definition.TryRead(cell.Ram, values, out var key))
                    {
                        newKey[cell.Key] = key;
                        newValues[cell.Key] = values;
                    }
                    else
                    {
                        notACell++;
                    }
                }

                // The new key of the nearest kept ancestor of an old cell that is not merged into the same new cell.
                ulong? NewParent(ArchiveCell cell, ulong ownNewKey)
                {
                    var seen = new HashSet<ulong>();
                    var current = cell;
                    while (current.HasParent && seen.Add(current.Key) && old.TryGetValue(current.Parent, out var parent))
                    {
                        if (newKey.TryGetValue(parent.Key, out var parentKey) && parentKey != ownNewKey)
                        {
                            return parentKey;
                        }

                        current = parent;
                    }

                    return null;
                }

                var merged = new Dictionary<ulong, ArchiveCell>();
                int mergedAway = 0, reparented = 0;
                foreach (var group in old.Values.Where(c => newKey.ContainsKey(c.Key)).GroupBy(c => newKey[c.Key]))
                {
                    var keep = group.OrderBy(c => c.Steps).First();
                    var parent = NewParent(keep, group.Key);
                    if (keep.HasParent && (!newKey.TryGetValue(keep.Parent, out var direct) || direct != parent))
                    {
                        reparented++;
                    }

                    mergedAway += group.Count() - 1;
                    merged[group.Key] = new ArchiveCell
                    {
                        Key = group.Key,
                        Values = newValues[keep.Key],
                        State = keep.State,
                        Ram = keep.Ram,
                        EntryRam = keep.EntryRam,
                        HasParent = parent != null,
                        Parent = parent ?? 0,
                        Score = keep.Score,
                        Steps = keep.Steps,
                        GamesVisited = group.Sum(c => c.GamesVisited),
                        TimesChosen = group.Sum(c => c.TimesChosen),
                        ChosenSinceNew = keep.ChosenSinceNew,
                        CellsFound = group.Sum(c => c.CellsFound),
                        FoundAtUpdate = group.Min(c => c.FoundAtUpdate),
                        ReturnAttempts = group.Sum(c => c.ReturnAttempts),
                        ReturnSuccesses = group.Sum(c => c.ReturnSuccesses),
                    };
                }

                // Every route must still end at a first cell, with steps falling along it.
                int broken = 0, deepest = 0;
                foreach (var cell in merged.Values)
                {
                    int depth = 0;
                    var current = cell;
                    var seen = new HashSet<ulong> { cell.Key };
                    while (current.HasParent)
                    {
                        if (!merged.TryGetValue(current.Parent, out var parent) || !seen.Add(parent.Key) || parent.Steps >= current.Steps)
                        {
                            broken++;
                            cell.HasParent = false;
                            cell.Parent = 0;
                            break;
                        }

                        depth++;
                        current = parent;
                    }

                    deepest = Math.Max(deepest, depth);
                }

                int before = old.Count;
                this.cells.Clear();
                foreach (var (key, cell) in merged)
                {
                    this.cells[key] = cell;
                }

                this.Fingerprint = definition.Fingerprint();
                this.Save(folder);

                var report = new StringBuilder();
                report.AppendLine($"Cells before:          {before:N0}");
                report.AppendLine($"Cells after:           {this.cells.Count:N0}");
                report.AppendLine($"Merged into others:    {mergedAway:N0}");
                report.AppendLine($"Dropped, no RAM:       {noRam:N0}");
                report.AppendLine($"Dropped, not a cell:   {notACell:N0}");
                report.AppendLine($"Routes re-parented:    {reparented:N0}");
                report.AppendLine($"Routes cut (loops):    {broken:N0}");
                report.AppendLine($"Deepest route:         {deepest:N0} hops");
                report.AppendLine($"Old archive kept as:   {Path.Combine(folder, "archive.before-rekey.bin")}");
                return report.ToString();
            }
        }
    }
}
