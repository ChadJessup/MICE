using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;

namespace MICE.ML
{
    /// <summary>
    /// One NES game as the agent sees it: it presses one of a fixed set of button combinations, the console runs a few
    /// frames, and the agent gets back the last four screens, shrunk to 84x84 grey levels. Nothing about the game itself
    /// is known here unless a <see cref="GameProfile"/> is given, which turns RAM values into a progress reward. A game ends only when its time runs out.
    /// </summary>
    public sealed class NesEnvironment
    {
        public const int Size = 84;
        public const int StackedFrames = 4;
        public const int FramePixels = Size * Size;
        public const int ObservationLength = StackedFrames * FramePixels;

        /// <summary>
        /// The buttons the agent can hold: nothing, each single button, and each direction with A or with B.
        /// It is the same for every game.
        /// </summary>
        public static readonly NESInputs[] Actions =
        [
            0,
            NESInputs.Up, NESInputs.Down, NESInputs.Left, NESInputs.Right,
            NESInputs.A, NESInputs.B, NESInputs.Start, NESInputs.Select,
            NESInputs.Up | NESInputs.A, NESInputs.Down | NESInputs.A, NESInputs.Left | NESInputs.A, NESInputs.Right | NESInputs.A,
            NESInputs.Up | NESInputs.B, NESInputs.Down | NESInputs.B, NESInputs.Left | NESInputs.B, NESInputs.Right | NESInputs.B,
        ];

        private static readonly byte[] Luminance = BuildLuminance();
        private static readonly int[] RowStart = BuildEdges(NESMachine.ScreenHeight);
        private static readonly int[] ColumnStart = BuildEdges(NESMachine.ScreenWidth);

        private NESMachine machine = new();
        private readonly byte[] rom;
        private readonly TrainingConfig config;
        private readonly Random random;
        private readonly byte[] previousFrame = new byte[FramePixels];
        private readonly byte[] lastFrame = new byte[FramePixels];
        private readonly ProgressTracker? progress;
        private readonly GameProfile? profile;
        private readonly CellArchive? archive;
        private readonly HashSet<ulong> gameCells = [];
        private readonly int[] cellValues;
        private int lastAction;
        private int maxSteps;
        private double startScore;
        private long startSteps;
        private ulong? startCell;

        public NesEnvironment(byte[] rom, TrainingConfig config, int seed, GameProfile? profile = null, VisitCounts? visitCounts = null, CellArchive? archive = null)
        {
            this.rom = rom;
            this.config = config;
            this.random = new Random(seed);
            this.profile = profile;
            this.progress = profile == null ? null : new ProgressTracker(profile, visitCounts);
            this.archive = profile?.Cell == null ? null : archive;
            this.cellValues = new int[profile?.Cell?.Parts.Count ?? 0];
            this.Features = new float[profile?.StateFeatures.Count ?? 0];
            this.machine.LoadRom(this.rom);
            this.Reset();
        }

        /// <summary>
        /// Gets the profile's state features for the current moment (empty without a profile or features).
        /// </summary>
        public float[] Features { get; }

        /// <summary>
        /// Gets whether the current game started from an archived cell rather than from power-on.
        /// </summary>
        public bool StartedFromArchive => this.startCell != null;

        /// <summary>
        /// Gets the number of games that started from an archived cell.
        /// </summary>
        public long ArchiveStarts { get; private set; }

        /// <summary>
        /// Gets the progress reward of the last step (0 without a game profile). It survives the reset that ends a game.
        /// </summary>
        public double LastReward { get; private set; }

        /// <summary>
        /// Gets the progress reward so far in this game.
        /// </summary>
        public double EpisodeReturn { get; private set; }

        /// <summary>
        /// Gets the progress reward of the last game that ended, and its profile terms' values (see <see cref="ProgressTracker.Values"/>).
        /// </summary>
        public double LastEpisodeReturn { get; private set; }

        public int[] LastEpisodeValues { get; private set; } = [];

        /// <summary>
        /// Gets the profile terms' values in this game so far.
        /// </summary>
        public int[] CurrentValues => this.progress?.Values ?? [];

        /// <summary>
        /// Gets the console's RAM.
        /// </summary>
        public ReadOnlySpan<byte> RAM => this.machine.RAM;

        /// <summary>
        /// Gets the last four 84x84 screens, oldest first.
        /// </summary>
        public byte[] Observation { get; } = new byte[ObservationLength];

        /// <summary>
        /// Gets the newest 84x84 screen.
        /// </summary>
        public ReadOnlySpan<byte> LatestFrame => this.Observation.AsSpan((StackedFrames - 1) * FramePixels, FramePixels);

        /// <summary>
        /// Gets the full-size screen (palette indices) of the last frame run.
        /// </summary>
        public byte[] Screen => this.machine.Screen;

        public int EpisodeSteps { get; private set; }

        public long Episodes { get; private set; }

        public long FramesRun { get; private set; }

        /// <summary>
        /// Starts a new game: from an archived cell (with the configured chance, once the archive has cells), or else
        /// from power-on with a fresh cartridge (so no saves carry over between games).
        /// </summary>
        public void Reset()
        {
            this.lastAction = 0;
            this.EpisodeSteps = 0;
            this.EpisodeReturn = 0;
            this.progress?.Reset();
            this.gameCells.Clear();

            var cell = this.archive != null && this.random.NextDouble() < this.config.ArchiveStartChance ? this.archive.Choose(this.random) : null;
            if (cell != null)
            {
                this.machine.LoadState(cell.State);
                this.machine.SetButtons(0);
                this.machine.RunFrame();
                this.FramesRun++;
                this.startCell = cell.Key;
                this.startScore = cell.Score;
                this.startSteps = cell.Steps;
                this.maxSteps = this.config.ArchiveEpisodeSteps;
                this.gameCells.Add(cell.Key);
                this.ArchiveStarts++;
            }
            else
            {
                // A new console: powering on the same one keeps its RAM, and the game's first frames would then still
                // read like the last game's play (and could be archived as a cell).
                this.machine = new NESMachine();
                this.machine.LoadRom(this.rom);
                this.machine.PowerOn();
                this.machine.SetButtons(0);
                this.startCell = null;
                this.startScore = 0;
                this.startSteps = 0;
                this.maxSteps = this.config.MaxEpisodeSteps;

                var noops = this.random.Next(this.config.MaxStartNoopFrames + 1);
                for (int i = 0; i < noops + 1; i++)
                {
                    this.machine.RunFrame();
                    this.FramesRun++;
                }
            }

            // The first reading only sets each term's starting point: a game from a cell is paid for what it adds.
            this.progress?.Update(this.machine.RAM);
            this.profile?.ReadFeatures(this.machine.RAM, this.Features);

            Downsample(this.machine.Screen, this.lastFrame);
            for (int f = 0; f < StackedFrames; f++)
            {
                this.lastFrame.CopyTo(this.Observation, f * FramePixels);
            }
        }

        /// <summary>
        /// Holds the buttons of <paramref name="action"/> for the frame skip, and returns true when the game ran out of
        /// time and was started again (the observation is then the new game's first one).
        /// </summary>
        public bool Step(int action)
        {
            if (this.random.NextDouble() < this.config.StickyActionChance)
            {
                action = this.lastAction;
            }

            this.lastAction = action;
            var buttons = Actions[action];
            if (this.profile != null)
            {
                buttons = this.profile.AllowedButtons(this.machine.RAM, buttons);
            }

            this.machine.SetButtons(buttons);

            var skip = Math.Max(1, this.config.FrameSkip);
            for (int f = 0; f < skip; f++)
            {
                this.machine.RunFrame();
                this.FramesRun++;

                if (f == skip - 2)
                {
                    Downsample(this.machine.Screen, this.previousFrame);
                }
            }

            Downsample(this.machine.Screen, this.lastFrame);
            if (skip > 1)
            {
                // The brightest of the last two frames, so sprites that flicker on alternate frames are still seen.
                for (int i = 0; i < FramePixels; i++)
                {
                    this.lastFrame[i] = Math.Max(this.lastFrame[i], this.previousFrame[i]);
                }
            }

            Buffer.BlockCopy(this.Observation, FramePixels, this.Observation, 0, (StackedFrames - 1) * FramePixels);
            this.lastFrame.CopyTo(this.Observation, (StackedFrames - 1) * FramePixels);

            var ram = this.machine.RAM;
            this.LastReward = this.progress?.Update(ram) ?? 0;
            this.EpisodeReturn += this.LastReward;
            this.profile?.ReadFeatures(ram, this.Features);

            this.EpisodeSteps++;

            // Archive the cell the first time this game is in it (the archive keeps the shortest way there).
            if (this.archive != null && this.profile!.Cell!.TryRead(ram, this.cellValues, out var key) && this.gameCells.Add(key))
            {
                this.archive.Report(key, this.cellValues, this.machine.SaveState, this.startScore + this.EpisodeReturn, this.startSteps + this.EpisodeSteps, this.startCell);
            }

            if (this.EpisodeSteps >= this.maxSteps)
            {
                this.Episodes++;
                this.LastEpisodeReturn = this.EpisodeReturn;
                this.LastEpisodeValues = (int[])this.CurrentValues.Clone();
                this.Reset();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Gets a rough fingerprint of the newest screen (7x7 blocks of 8 grey levels), to count how many different
        /// screens the agent has reached. Small movements don't change it; a new room or menu does.
        /// </summary>
        public ulong CoarseKey()
        {
            const int block = Size / 7;
            var frame = this.LatestFrame;
            ulong hash = 14695981039346656037;
            for (int by = 0; by < 7; by++)
            {
                for (int bx = 0; bx < 7; bx++)
                {
                    int sum = 0;
                    for (int y = by * block; y < (by + 1) * block; y++)
                    {
                        for (int x = bx * block; x < (bx + 1) * block; x++)
                        {
                            sum += frame[y * Size + x];
                        }
                    }

                    hash ^= (ulong)(sum / (block * block) >> 5);
                    hash *= 1099511628211;
                }
            }

            return hash;
        }

        /// <summary>
        /// Shrinks a 256x240 frame of palette indices to 84x84 grey levels, averaging the pixels each one covers.
        /// </summary>
        private static void Downsample(byte[] screen, byte[] frame)
        {
            for (int oy = 0; oy < Size; oy++)
            {
                int y0 = RowStart[oy], y1 = RowStart[oy + 1];
                for (int ox = 0; ox < Size; ox++)
                {
                    int x0 = ColumnStart[ox], x1 = ColumnStart[ox + 1];
                    int sum = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * NESMachine.ScreenWidth;
                        for (int x = x0; x < x1; x++)
                        {
                            sum += Luminance[screen[row + x] & 0x3F];
                        }
                    }

                    frame[oy * Size + ox] = (byte)(sum / ((y1 - y0) * (x1 - x0)));
                }
            }
        }

        private static int[] BuildEdges(int length)
        {
            var edges = new int[Size + 1];
            for (int i = 0; i <= Size; i++)
            {
                edges[i] = i * length / Size;
            }

            return edges;
        }

        private static byte[] BuildLuminance()
        {
            var table = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                var c = NESPalette.Argb[i];
                table[i] = (byte)Math.Round(0.299 * ((c >> 16) & 0xFF) + 0.587 * ((c >> 8) & 0xFF) + 0.114 * (c & 0xFF));
            }

            return table;
        }
    }
}
