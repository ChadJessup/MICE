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

            return profile;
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

        private static int ParseNumber(string text)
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

        public ProgressTracker(GameProfile profile)
        {
            this.profile = profile;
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

                        if (this.visited[t].Add(key) && this.seenOnce[t])
                        {
                            reward += term.Reward;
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
