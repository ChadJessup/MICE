using MICE.Nintendo.Components;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MICE.ML
{
    /// <summary>
    /// What counts as progress in one game, read from the console's RAM. It is the only game-specific part of a run,
    /// and it is optional: without one the agent learns from curiosity alone. Loaded from a JSON file (see Games\).
    /// </summary>
    public sealed class GameProfile
    {
        public string Name { get; set; } = "";

        public string Notes { get; set; } = "";

        public List<ProgressTerm> Terms { get; set; } = [];

        /// <summary>
        /// Buttons the agent can't press while given RAM conditions hold, e.g. a pause button during play (pausing is
        /// a safe place to hide from damage). The rest of a blocked combination is still pressed.
        /// </summary>
        public List<ButtonBlock> BlockedButtons { get; set; } = [];

        /// <summary>
        /// What makes two moments of play the same "cell" for the archive of places to start games from (Go-Explore):
        /// usually the room and what the player owns. Optional; without it games always start from power-on.
        /// </summary>
        public CellDefinition? Cell { get; set; }

        /// <summary>
        /// RAM values given to the network next to the screen (what the player owns, where they are), each scaled to
        /// about 0..1. Optional.
        /// </summary>
        public List<RamValue> StateFeatures { get; set; } = [];

        /// <summary>
        /// What a goal cell is to the network in goal-conditioned runs: RAM values that say where the player is and what
        /// they own, each in its own numbered slot (see <see cref="RamValue.Slot"/>). The network gets them three times:
        /// for the current moment, the next goal cell and the one after it. Optional; goal-conditioned runs need it.
        /// </summary>
        public List<RamValue> GoalFeatures { get; set; } = [];

        /// <summary>
        /// Conditions like "0x0012=0x11" that end the game as soon as all hold (e.g. the player died), so no time is
        /// spent on game-over screens and dying costs whatever the rest of the game would have earned. Optional.
        /// </summary>
        public List<string> EndWhen { get; set; } = [];

        private List<(int Address, HashSet<int> Values)> endConditions = [];

        /// <summary>
        /// Gets whether <paramref name="ram"/> shows a moment that ends the game (see <see cref="EndWhen"/>).
        /// </summary>
        public bool EndsGame(ReadOnlySpan<byte> ram)
        {
            if (this.endConditions.Count == 0)
            {
                return false;
            }

            foreach (var (address, values) in this.endConditions)
            {
                if (!values.Contains(ram[address]))
                {
                    return false;
                }
            }

            return true;
        }

        public static GameProfile Load(string path)
        {
            var profile = JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(path), TrainingConfig.JsonOptions)
                ?? throw new InvalidDataException($"{path} holds no game profile.");
            foreach (var term in profile.Terms)
            {
                term.Validate(path);
            }

            foreach (var block in profile.BlockedButtons)
            {
                block.Validate(path);
            }

            profile.Cell?.Validate(path);
            profile.endConditions = profile.EndWhen.Select(ProgressTerm.ParseCondition).ToList();
            foreach (var feature in profile.StateFeatures)
            {
                feature.Validate(path);
            }

            var slots = new HashSet<int>();
            foreach (var feature in profile.GoalFeatures)
            {
                feature.Validate(path);
                if (feature.Slot < 0 || !slots.Add(feature.Slot))
                {
                    throw new InvalidDataException($"{path}: goal feature '{feature.Name}' needs its own slot (0 or more, not used by another).");
                }
            }

            return profile;
        }

        /// <summary>
        /// Gets the number of slots the goal features need (the highest slot + 1).
        /// </summary>
        public int GoalSlotsUsed => this.GoalFeatures.Count == 0 ? 0 : this.GoalFeatures.Max(f => f.Slot) + 1;

        /// <summary>
        /// Writes the goal features read from <paramref name="ram"/> into their slots of <paramref name="slots"/>; slots
        /// no feature uses are 0.
        /// </summary>
        public void ReadGoalFeatures(ReadOnlySpan<byte> ram, Span<float> slots) => this.ReadGoalFeatures(ram, ram, slots);

        /// <summary>
        /// Writes a cell's goal features into their slots: entry features (<see cref="RamValue.Entry"/>, where the player
        /// stood just before reaching the cell) from <paramref name="entryRam"/>, the others from <paramref name="ram"/>.
        /// Entry features stay 0 when <paramref name="entryRam"/> is empty (the spot isn't known).
        /// </summary>
        public void ReadGoalFeatures(ReadOnlySpan<byte> ram, ReadOnlySpan<byte> entryRam, Span<float> slots)
        {
            slots.Clear();
            foreach (var feature in this.GoalFeatures)
            {
                var source = feature.Entry ? entryRam : ram;
                if (source.Length > 0)
                {
                    slots[feature.Slot] = Math.Clamp(feature.Read(source) / (float)feature.Scale, 0f, 1f);
                }
            }
        }

        /// <summary>
        /// Gets the slots of the entry goal features (see <see cref="RamValue.Entry"/>).
        /// </summary>
        public int[] EntrySlots => this.GoalFeatures.Where(f => f.Entry).Select(f => f.Slot).ToArray();

        /// <summary>
        /// Writes the state features read from <paramref name="ram"/> into <paramref name="features"/>.
        /// </summary>
        public void ReadFeatures(ReadOnlySpan<byte> ram, Span<float> features)
        {
            for (int i = 0; i < this.StateFeatures.Count; i++)
            {
                var feature = this.StateFeatures[i];
                features[i] = Math.Clamp(feature.Read(ram) / (float)feature.Scale, 0f, 1f);
            }
        }

        /// <summary>
        /// Takes out of <paramref name="buttons"/> whatever is blocked in the state <paramref name="ram"/> shows.
        /// </summary>
        public NESInputs AllowedButtons(ReadOnlySpan<byte> ram, NESInputs buttons)
        {
            foreach (var block in this.BlockedButtons)
            {
                if (block.Applies(ram))
                {
                    buttons &= ~block.Mask;
                }
            }

            return buttons;
        }
    }

    /// <summary>
    /// Buttons blocked while every condition holds. A condition is "address=values", e.g. "0x0012=5" or "0x0674=0".
    /// </summary>
    public sealed class ButtonBlock
    {
        public List<NESInputs> Buttons { get; set; } = [];

        public List<string> When { get; set; } = [];

        [JsonIgnore]
        internal NESInputs Mask { get; private set; }

        [JsonIgnore]
        private List<(int Address, HashSet<int> Values)> conditions = [];

        internal void Validate(string path)
        {
            if (this.Buttons.Count == 0 || this.When.Count == 0)
            {
                throw new InvalidDataException($"{path}: each blocked-buttons entry needs buttons and conditions.");
            }

            this.Mask = this.Buttons.Aggregate((NESInputs)0, (m, b) => m | b);
            this.conditions = this.When.Select(ProgressTerm.ParseCondition).ToList();
        }

        internal bool Applies(ReadOnlySpan<byte> ram)
        {
            foreach (var (address, values) in this.conditions)
            {
                if (!values.Contains(ram[address]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// One value read from RAM: an address, the bits that hold it, and how to read them.
    /// </summary>
    public sealed class RamValue
    {
        public string Name { get; set; } = "";

        /// <summary>RAM address ($0000-$07FF), written as "0x066F".</summary>
        public string Address { get; set; } = "";

        /// <summary>Bits that hold the value, e.g. "0xF0"; the value is shifted down to bit 0.</summary>
        public string Mask { get; set; } = "0xFF";

        /// <summary>Read the number of set bits instead of the value (collections kept as bit flags).</summary>
        public bool Bits { get; set; }

        /// <summary>Read 1 for any non-zero value (owning an item, whatever its count).</summary>
        public bool Owned { get; set; }

        /// <summary>
        /// For state features, the value that maps to 1 (larger values are clamped). For cell parts, values are divided
        /// by it (rounded down), so e.g. 0-9 keys with a scale of 3 make four cells, not ten.
        /// </summary>
        public int Scale { get; set; } = 1;

        /// <summary>
        /// Goal features only: the input slot this value goes in. A slot is never moved or reused, so a run's network keeps
        /// meaning the same thing by it when goal features are added later (a new one takes a free slot).
        /// </summary>
        public int Slot { get; set; } = -1;

        /// <summary>
        /// Goal features only: for a goal cell, read this value from the moment just before the cell was first reached
        /// (where the player stood: the doorway, the cave mouth, the room edge) rather than from the cell itself; for the
        /// current moment, read it as it is now. Walks can then be paid for getting closer to that spot.
        /// </summary>
        public bool Entry { get; set; }

        /// <summary>
        /// Gets a text that changes whenever the way this value is read changes (for cell definition fingerprints).
        /// </summary>
        internal string Describe() => $"{this.Address}/{this.Mask}/{this.Bits}/{this.Owned}/{this.Scale}";

        private int address;
        private int mask;
        private int shift;

        internal void Validate(string path)
        {
            this.address = ProgressTerm.ParseNumber(this.Address);
            if (this.address < 0 || this.address > 0x07FF)
            {
                throw new InvalidDataException($"{path}: '{this.Name}' reads outside the 2 KB of RAM ($0000-$07FF).");
            }

            this.mask = ProgressTerm.ParseNumber(this.Mask);
            this.shift = this.mask == 0 ? 0 : BitOperations.TrailingZeroCount(this.mask);
            if (this.Scale < 1)
            {
                throw new InvalidDataException($"{path}: '{this.Name}' needs a scale of 1 or more.");
            }
        }

        internal int Read(ReadOnlySpan<byte> ram)
        {
            int value = (ram[this.address] & this.mask) >> this.shift;
            if (this.Bits)
            {
                value = BitOperations.PopCount((uint)value);
            }

            if (this.Owned)
            {
                value = value != 0 ? 1 : 0;
            }

            return value;
        }
    }

    /// <summary>
    /// How to tell archive cells apart: the values of some RAM parts, read only at moments when every condition holds
    /// (e.g. normal play, not a menu or a screen transition), since only then is a state a good place to start from.
    /// </summary>
    public sealed class CellDefinition
    {
        public List<RamValue> Parts { get; set; } = [];

        /// <summary>
        /// Values that make one saved moment of a cell better to start from than another (e.g. health): their sum is the
        /// moment's preference, and the archive swaps in a game's state when it reaches the cell with a higher one (see
        /// <see cref="CellArchive.Report"/>). Optional; not part of the cell's key.
        /// </summary>
        public List<RamValue> Prefer { get; set; } = [];

        /// <summary>Gets the preference of the moment <paramref name="ram"/> shows (the sum of the <see cref="Prefer"/> values).</summary>
        public int Preference(ReadOnlySpan<byte> ram)
        {
            int sum = 0;
            foreach (var value in this.Prefer)
            {
                sum += value.Read(ram);
            }

            return sum;
        }

        /// <summary>Conditions like "0x0012=5" that must all hold for the moment to count (and be saved).</summary>
        public List<string> When { get; set; } = [];

        private List<(int Address, HashSet<int> Values)> conditions = [];

        internal void Validate(string path)
        {
            if (this.Parts.Count == 0)
            {
                throw new InvalidDataException($"{path}: the cell needs at least one part.");
            }

            foreach (var part in this.Parts.Concat(this.Prefer))
            {
                part.Validate(path);
            }

            this.conditions = this.When.Select(ProgressTerm.ParseCondition).ToList();
        }

        /// <summary>
        /// Gets the current values of the condition addresses, e.g. "$0012=07 $00E0=00 $00E1=00" (to see why a moment
        /// isn't a cell).
        /// </summary>
        public string DescribeConditions(ReadOnlySpan<byte> ram)
        {
            var parts = new List<string>();
            foreach (var (address, _) in this.conditions)
            {
                parts.Add($"${address:X4}={ram[address]:X2}");
            }

            return string.Join(" ", parts);
        }

        /// <summary>
        /// Gets a short fingerprint of the definition (parts in order, how each is read, and the conditions): two
        /// definitions with the same fingerprint give every moment the same key. Names don't count.
        /// </summary>
        public string Fingerprint()
        {
            var text = string.Join(";", this.Parts.Select(p => p.Describe())) + "|" + string.Join(";", this.When);
            ulong hash = 14695981039346656037;
            foreach (var c in text)
            {
                hash = (hash ^ c) * 1099511628211;
            }

            return hash.ToString("X16", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Reads the cell <paramref name="ram"/> is in into <paramref name="values"/> (one per part) and returns its key,
        /// or returns false when the moment doesn't count.
        /// </summary>
        public bool TryRead(ReadOnlySpan<byte> ram, Span<int> values, out ulong key)
        {
            key = 0;
            foreach (var (address, allowed) in this.conditions)
            {
                if (!allowed.Contains(ram[address]))
                {
                    return false;
                }
            }

            ulong hash = 14695981039346656037;
            for (int i = 0; i < this.Parts.Count; i++)
            {
                values[i] = this.Parts[i].Read(ram) / this.Parts[i].Scale;
                hash = (hash ^ (uint)values[i]) * 1099511628211;
                hash = (hash ^ (uint)i) * 1099511628211;
            }

            key = hash;
            return true;
        }
    }

    /// <summary>
    /// How many games have visited each place, over the whole run and all games: rarity-scaled Visit terms pay
    /// reward / sqrt(count), so the first game to find a room gets it all and the thousandth almost nothing.
    /// </summary>
    public sealed class VisitCounts
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Term, long Key), int> counts = new();

        /// <summary>Counts one more game visiting the place and returns the new count.</summary>
        public int Add(int term, long key) => this.counts.AddOrUpdate((term, key), 1, (_, c) => c + 1);

        public int Count => this.counts.Count;

        public void Save(string path)
        {
            using var writer = new BinaryWriter(File.Create(path));
            foreach (var ((term, key), count) in this.counts)
            {
                writer.Write(term);
                writer.Write(key);
                writer.Write(count);
            }
        }

        public void Load(string path)
        {
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new BinaryReader(File.OpenRead(path));
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                this.counts[(reader.ReadInt32(), reader.ReadInt64())] = reader.ReadInt32();
            }
        }
    }

    public enum ProgressKind
    {
        /// <summary>Rewards each new highest value this game (reward x the amount above the old highest). Spending and re-collecting pays nothing.</summary>
        NewMax,

        /// <summary>Rewards (a negative reward: penalizes) each drop in value (reward x the size of the drop).</summary>
        Decrease,

        /// <summary>Like NewMax, on the number of set bits (collections kept as bit flags).</summary>
        NewMaxBits,

        /// <summary>Rewards the first time this game that the combination of the addresses' values is seen (rooms, screens).</summary>
        Visit,
    }

    /// <summary>
    /// One thing to watch: one or more RAM addresses, how to read them, and what reaching a new value is worth.
    /// </summary>
    public sealed class ProgressTerm
    {
        public string Name { get; set; } = "";

        public ProgressKind Kind { get; set; }

        /// <summary>RAM addresses ($0000-$07FF), written as "0x066F". Visit terms combine several; the others use the first.</summary>
        public List<string> Addresses { get; set; } = [];

        /// <summary>Bits of the (first) address that hold the value, e.g. "0xF0" for the high nibble; the value is shifted down to bit 0.</summary>
        public string Mask { get; set; } = "0xFF";

        public double Reward { get; set; }

        /// <summary>
        /// Only score this term while these conditions hold, written "0x0012=5" or "0x0012=5,7" (address = allowed values);
        /// several are separated by ';' and must all hold. Keeps title screens and menus from counting as progress.
        /// </summary>
        public string? When { get; set; }

        /// <summary>
        /// Visit terms only: pay reward / sqrt(number of games that have visited the place in the whole run), so places
        /// every game reaches stop paying and newly found ones pay in full.
        /// </summary>
        public bool RarityScaled { get; set; }

        [JsonIgnore]
        internal int[] ParsedAddresses { get; private set; } = [];

        [JsonIgnore]
        internal int ParsedMask { get; private set; }

        [JsonIgnore]
        internal int Shift { get; private set; }

        [JsonIgnore]
        internal List<(int Address, HashSet<int> Values)> Conditions { get; private set; } = [];

        internal void Validate(string path)
        {
            if (this.Addresses.Count == 0)
            {
                throw new InvalidDataException($"{path}: term '{this.Name}' has no addresses.");
            }

            this.ParsedAddresses = this.Addresses.Select(ParseNumber).ToArray();
            if (this.ParsedAddresses.Any(a => a < 0 || a > 0x07FF))
            {
                throw new InvalidDataException($"{path}: term '{this.Name}' reads outside the 2 KB of RAM ($0000-$07FF).");
            }

            this.ParsedMask = ParseNumber(this.Mask);
            this.Shift = this.ParsedMask == 0 ? 0 : BitOperations.TrailingZeroCount(this.ParsedMask);

            if (!string.IsNullOrWhiteSpace(this.When))
            {
                this.Conditions = this.When.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseCondition).ToList();
            }
        }

        /// <summary>
        /// Parses "address=value,value" into the address and the allowed values.
        /// </summary>
        internal static (int Address, HashSet<int> Values) ParseCondition(string condition)
        {
            var parts = condition.Split('=', 2);
            if (parts.Length != 2)
            {
                throw new InvalidDataException($"'{condition}' isn't a condition like 0x0012=5.");
            }

            return (ParseNumber(parts[0]), parts[1].Split(',').Select(v => ParseNumber(v.Trim())).ToHashSet());
        }

        internal int Read(ReadOnlySpan<byte> ram) => (ram[this.ParsedAddresses[0]] & this.ParsedMask) >> this.Shift;

        internal bool Applies(ReadOnlySpan<byte> ram)
        {
            foreach (var (address, values) in this.Conditions)
            {
                if (!values.Contains(ram[address]))
                {
                    return false;
                }
            }

            return true;
        }

        internal static int ParseNumber(string text)
        {
            text = text.Trim();
            return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : text.StartsWith('$')
                    ? int.Parse(text[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : int.Parse(text, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// A game profile applied to one game in progress: remembers this game's highest values and visited places, and
    /// turns each step's RAM into a progress reward. Started again with every new game.
    /// </summary>
    public sealed class ProgressTracker
    {
        private readonly GameProfile profile;
        private readonly int[] highest;
        private readonly int[] previous;
        private readonly bool[] seenOnce;
        private readonly HashSet<long>[] visited;
        private readonly VisitCounts? visitCounts;

        public ProgressTracker(GameProfile profile, VisitCounts? visitCounts = null)
        {
            this.profile = profile;
            this.visitCounts = visitCounts;
            int n = profile.Terms.Count;
            this.highest = new int[n];
            this.previous = new int[n];
            this.seenOnce = new bool[n];
            this.visited = Enumerable.Range(0, n).Select(_ => new HashSet<long>()).ToArray();
            this.Values = new int[n];
        }

        /// <summary>
        /// Gets each term's value for this game: the highest value (NewMax, NewMaxBits), the number of places visited
        /// (Visit), or the number of drops (Decrease).
        /// </summary>
        public int[] Values { get; }

        public void Reset()
        {
            Array.Clear(this.highest);
            Array.Clear(this.previous);
            Array.Clear(this.seenOnce);
            Array.Clear(this.Values);
            foreach (var set in this.visited)
            {
                set.Clear();
            }
        }

        /// <summary>
        /// Reads the terms from <paramref name="ram"/> and returns the reward for what changed since the last call.
        /// The first reading of a term in a game only sets its starting point.
        /// </summary>
        public double Update(ReadOnlySpan<byte> ram)
        {
            double reward = 0;
            for (int t = 0; t < this.profile.Terms.Count; t++)
            {
                var term = this.profile.Terms[t];
                if (!term.Applies(ram))
                {
                    continue;
                }

                switch (term.Kind)
                {
                    case ProgressKind.NewMax:
                    case ProgressKind.NewMaxBits:
                    {
                        int value = term.Read(ram);
                        if (term.Kind == ProgressKind.NewMaxBits)
                        {
                            value = BitOperations.PopCount((uint)value);
                        }

                        if (!this.seenOnce[t])
                        {
                            this.seenOnce[t] = true;
                            this.highest[t] = value;
                        }
                        else if (value > this.highest[t])
                        {
                            reward += term.Reward * (value - this.highest[t]);
                            this.highest[t] = value;
                        }

                        this.Values[t] = this.highest[t];
                        break;
                    }

                    case ProgressKind.Decrease:
                    {
                        int value = term.Read(ram);
                        if (this.seenOnce[t] && value < this.previous[t])
                        {
                            reward += term.Reward * (this.previous[t] - value);
                            this.Values[t]++;
                        }

                        this.seenOnce[t] = true;
                        this.previous[t] = value;
                        break;
                    }

                    case ProgressKind.Visit:
                    {
                        long key = 0;
                        foreach (var address in term.ParsedAddresses)
                        {
                            key = (key << 8) | ram[address];
                        }

                        if (this.visited[t].Add(key))
                        {
                            // The place a game starts in counts as visited but pays nothing.
                            double scale = 1.0;
                            if (term.RarityScaled && this.visitCounts != null)
                            {
                                scale = 1.0 / Math.Sqrt(this.visitCounts.Add(t, key));
                            }

                            if (this.seenOnce[t])
                            {
                                reward += term.Reward * scale;
                            }
                        }

                        this.seenOnce[t] = true;
                        this.Values[t] = this.visited[t].Count;
                        break;
                    }
                }
            }

            return reward;
        }
    }
}
