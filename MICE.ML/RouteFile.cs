using System.Text.Json;

namespace MICE.ML
{
    /// <summary>
    /// A robustification run's route (its demonstration): the chain of cells from the first cell after power-on to the
    /// target, copied out of a goal run's archive, each with its save state and RAM. Kept in the run folder as route.bin,
    /// with a readable route.json next to it.
    /// </summary>
    public static class RouteFile
    {
        public const string FileName = "route.bin";
        private const int FormatVersion = 2;

        public static void Save(string folder, List<ArchiveCell> route, CellDefinition cell)
        {
            using (var writer = new BinaryWriter(File.Create(Path.Combine(folder, FileName))))
            {
                writer.Write(FormatVersion);
                writer.Write(route.Count);
                foreach (var c in route)
                {
                    writer.Write(c.Key);
                    writer.Write(c.Values.Length);
                    foreach (var value in c.Values)
                    {
                        writer.Write(value);
                    }

                    writer.Write(c.Steps);
                    writer.Write(c.Score);
                    writer.Write(c.State.Length);
                    writer.Write(c.State);
                    writer.Write(c.Ram.Length);
                    writer.Write(c.Ram);
                    writer.Write(c.EntryRam.Length);
                    writer.Write(c.EntryRam);
                }
            }

            var readable = route.Select((c, i) => new { Hop = i + 1, Cell = Describe(c, cell), c.Steps, c.Score, Key = c.Key.ToString("X16") }).ToList();
            File.WriteAllText(Path.Combine(folder, "route.json"), JsonSerializer.Serialize(readable, TrainingConfig.JsonOptions));
        }

        public static List<ArchiveCell> Load(string folder)
        {
            var path = Path.Combine(folder, FileName);
            using var reader = new BinaryReader(File.OpenRead(path));
            int version = reader.ReadInt32();
            if (version < 1 || version > FormatVersion)
            {
                throw new InvalidDataException($"{path} is from another route format.");
            }

            int count = reader.ReadInt32();
            var route = new List<ArchiveCell>(count);
            for (int i = 0; i < count; i++)
            {
                var c = new ArchiveCell { Key = reader.ReadUInt64() };
                c.Values = new int[reader.ReadInt32()];
                for (int v = 0; v < c.Values.Length; v++)
                {
                    c.Values[v] = reader.ReadInt32();
                }

                c.Steps = reader.ReadInt64();
                c.Score = reader.ReadDouble();
                c.State = reader.ReadBytes(reader.ReadInt32());
                c.Ram = reader.ReadBytes(reader.ReadInt32());
                if (version >= 2)
                {
                    c.EntryRam = reader.ReadBytes(reader.ReadInt32());
                }

                route.Add(c);
            }

            return route;
        }

        /// <summary>
        /// Picks the target cell: with no <paramref name="filter"/>, the cell with the most progress behind it (the
        /// deeper one on a tie); with a filter like "Level=1,Triforce=1" (cell part names and values), the deepest cell
        /// that matches every part given (the one with more progress on a tie). Returns null when none matches.
        /// </summary>
        public static ArchiveCell? PickTarget(CellArchive archive, CellDefinition cell, string? filter)
        {
            var cells = archive.Snapshot();
            if (string.IsNullOrWhiteSpace(filter))
            {
                return cells.OrderByDescending(c => c.Score).ThenByDescending(c => archive.Depth(c.Key)).FirstOrDefault();
            }

            var wanted = new List<(int Part, int Value)>();
            foreach (var item in filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = item.Split('=', 2, StringSplitOptions.TrimEntries);
                int part = cell.Parts.FindIndex(p => string.Equals(p.Name, pair[0], StringComparison.OrdinalIgnoreCase));
                if (pair.Length != 2 || part < 0)
                {
                    throw new ArgumentException($"'{item}' isn't a cell part and value; the parts are: {string.Join(", ", cell.Parts.Select(p => p.Name))}.");
                }

                wanted.Add((part, ProgressTerm.ParseNumber(pair[1])));
            }

            return cells
                .Where(c => wanted.All(w => w.Part < c.Values.Length && c.Values[w.Part] == w.Value))
                .OrderByDescending(c => archive.Depth(c.Key)).ThenByDescending(c => c.Score)
                .FirstOrDefault();
        }

        /// <summary>
        /// The first two cell parts always (level and room, for Zelda), the others only when not 0 (what is owned).
        /// </summary>
        public static string Describe(ArchiveCell c, CellDefinition cell)
            => string.Join(", ", cell.Parts.Select((p, i) => (p, i)).Where(x => x.i < c.Values.Length && (x.i < 2 || c.Values[x.i] != 0)).Select(x => $"{x.p.Name} {c.Values[x.i]}"));
    }
}
