using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;

namespace MICE.ML
{
    /// <summary>
    /// One NES game as the agent sees it: it presses one of a fixed set of button combinations, the console runs a few
    /// frames, and the agent gets back the last four screens, shrunk to 84x84 grey levels. Nothing about the game itself
    /// is known here unless a <see cref="GameProfile"/> is given, which turns RAM values into a progress reward.
    ///
    /// In goal-conditioned runs (<see cref="TrainingConfig.GoalConditioned"/>) most games first walk to an archived cell
    /// along its route, one cell at a time with the next cells as the goal input (the return phase, rewarded per cell
    /// reached), and then explore from there as other games do (the explore phase).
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

        // The cell this game was in most recently (the parent of the next new cell it reaches).
        private ulong? previousCell;

        // Goal-conditioned runs: the route still to walk, as (cell, goal features), and how the walk is going.
        private readonly bool goalConditioned;
        private readonly ReturnCurriculum? curriculum;
        private readonly int stateFeatureCount;
        private readonly List<(ulong Key, float[] Goal)> route = [];
        private int routeIndex;
        private int subgoalSteps;
        private int hopsAttempted;
        private bool returnFromPowerOn;
        private ulong targetKey;
        private long archiveStepsForRoute;

        public NesEnvironment(byte[] rom, TrainingConfig config, int seed, GameProfile? profile = null, VisitCounts? visitCounts = null, CellArchive? archive = null, ReturnCurriculum? curriculum = null)
        {
            this.rom = rom;
            this.config = config;
            this.random = new Random(seed);
            this.profile = profile;
            this.progress = profile == null ? null : new ProgressTracker(profile, visitCounts);
            this.archive = profile?.Cell == null ? null : archive;
            this.cellValues = new int[profile?.Cell?.Parts.Count ?? 0];
            this.stateFeatureCount = profile?.StateFeatures.Count ?? 0;
            this.goalConditioned = UsesGoals(profile, config) && this.archive != null;
            this.curriculum = this.goalConditioned ? curriculum ?? new ReturnCurriculum(config) : null;
            this.Features = new float[FeatureCount(profile, config)];
            this.machine.LoadRom(this.rom);
            this.Reset();
        }

        /// <summary>
        /// Gets whether a run with these settings is goal-conditioned (it also needs a cell definition and goal features).
        /// </summary>
        public static bool UsesGoals(GameProfile? profile, TrainingConfig config)
            => config.GoalConditioned && profile?.Cell != null && profile.GoalFeatures.Count > 0;

        /// <summary>
        /// Gets the number of features the network is given next to the screens: the profile's state features, and in
        /// goal-conditioned runs three blocks of <see cref="TrainingConfig.GoalSlots"/> goal slots (now, the next goal
        /// cell, the one after it) and the returning flag.
        /// </summary>
        public static int FeatureCount(GameProfile? profile, TrainingConfig config)
            => (profile?.StateFeatures.Count ?? 0) + (UsesGoals(profile, config) ? 3 * config.GoalSlots + 1 : 0);

        /// <summary>
        /// Gets the network's features for the current moment (see <see cref="FeatureCount"/>; empty without a profile).
        /// </summary>
        public float[] Features { get; }

        /// <summary>
        /// Gets whether the game is walking to a target cell (the return phase of a goal-conditioned run).
        /// </summary>
        public bool Returning { get; private set; }

        /// <summary>
        /// Gets whether the current game started from an archived cell rather than from power-on.
        /// </summary>
        public bool StartedFromArchive => this.startCell != null;

        /// <summary>
        /// Gets the number of games that started from an archived cell.
        /// </summary>
        public long ArchiveStarts { get; private set; }

        /// <summary>
        /// Gets the number of games ended by the profile's end conditions (e.g. the player died) rather than by time.
        /// </summary>
        public long GamesEndedByRule { get; private set; }

        /// <summary>
        /// Gets the progress reward of the last step (0 without a game profile). It survives the reset that ends a game.
        /// </summary>
        public double LastReward { get; private set; }

        /// <summary>
        /// Gets the reward the agent learns from for the last step: the progress reward, or while returning the reward
        /// for goal cells reached (progress isn't paid then, so the walk isn't spent picking things up).
        /// </summary>
        public double LastTrainingReward { get; private set; }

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

        /// <summary>
        /// Called with the full-size screen (palette indices) after every emulated frame, for filming games. Null in training.
        /// </summary>
        public Action<byte[]>? FrameRun { get; set; }

        public int EpisodeSteps { get; private set; }

        public long Episodes { get; private set; }

        public long FramesRun { get; private set; }

        /// <summary>
        /// Starts a new game. Without goals: from an archived cell (with the configured chance, once the archive has
        /// cells), or else from power-on with a fresh cartridge (so no saves carry over between games). With goals: the
        /// archive picks a target cell, and the game either starts at it and explores, or starts from power-on or from
        /// the cell d hops before it on its route, and walks there first.
        /// </summary>
        public void Reset()
        {
            this.lastAction = 0;
            this.EpisodeSteps = 0;
            this.EpisodeReturn = 0;
            this.progress?.Reset();
            this.gameCells.Clear();
            this.previousCell = null;
            this.Returning = false;
            this.route.Clear();

            if (this.goalConditioned)
            {
                this.StartWithGoal();
            }
            else
            {
                var cell = this.archive != null && this.random.NextDouble() < this.config.ArchiveStartChance ? this.archive.Choose(this.random) : null;
                if (cell != null)
                {
                    this.LoadCell(cell);
                }
                else
                {
                    this.PowerOn();
                }
            }

            // The first reading only sets each term's starting point: a game from a cell is paid for what it adds.
            this.progress?.Update(this.machine.RAM);
            this.profile?.ReadFeatures(this.machine.RAM, this.Features);
            this.WriteGoalInputs(this.machine.RAM);

            Downsample(this.machine.Screen, this.lastFrame);
            for (int f = 0; f < StackedFrames; f++)
            {
                this.lastFrame.CopyTo(this.Observation, f * FramePixels);
            }
        }

        private void StartWithGoal()
        {
            var target = this.archive!.Choose(this.random);
            if (target == null)
            {
                this.PowerOn();
                return;
            }

            double pick = this.random.NextDouble();
            if (pick < this.config.ExploreOnlyChance)
            {
                this.LoadCell(target);
                return;
            }

            var full = this.archive.Route(target.Key);
            bool fromPowerOn = pick < this.config.ExploreOnlyChance + this.config.PowerOnReturnChance;
            int first;
            long startCellSteps = 0;
            if (fromPowerOn)
            {
                this.PowerOn();
                first = 0;
            }
            else
            {
                int startIndex = Math.Max(0, full.Count - 1 - this.curriculum!.Hops);
                this.LoadCell(full[startIndex]);
                startCellSteps = full[startIndex].Steps;
                first = startIndex + 1;
            }

            for (int i = first; i < full.Count; i++)
            {
                var goal = new float[this.config.GoalSlots];
                if (full[i].Ram.Length > 0)
                {
                    this.profile!.ReadGoalFeatures(full[i].Ram, goal);
                }

                this.route.Add((full[i].Key, goal));
            }

            if (this.route.Count == 0)
            {
                // The target is where the game already is (a first cell): just explore.
                return;
            }

            this.Returning = true;
            this.routeIndex = 0;
            this.subgoalSteps = 0;
            this.hopsAttempted = this.route.Count;
            this.returnFromPowerOn = fromPowerOn;
            this.targetKey = target.Key;
            this.archiveStepsForRoute = target.Steps - startCellSteps;
            this.maxSteps = this.config.MaxEpisodeSteps;

            // New cells found on the way and after are credited to the target, the cell this game was sent to explore.
            this.startCell = target.Key;
        }

        private void LoadCell(ArchiveCell cell)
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
            this.previousCell = cell.Key;
            this.ArchiveStarts++;
        }

        private void PowerOn()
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

        /// <summary>
        /// Holds the buttons of <paramref name="action"/> for the frame skip, and returns true when the game ended (time
        /// ran out or an end condition held) and was started again (the observation is then the new game's first one).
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
                this.FrameRun?.Invoke(this.machine.Screen);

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

            // Archive the cell the first time this game is in it (the archive keeps the shortest way there, and the cell
            // the game was in just before as its parent).
            ulong key = 0;
            bool inCell = this.archive != null && this.profile!.Cell!.TryRead(ram, this.cellValues, out key);
            if (inCell)
            {
                if (this.gameCells.Add(key))
                {
                    this.archive!.Report(key, this.cellValues, this.machine.SaveState, ram, this.startScore + this.EpisodeReturn, this.startSteps + this.EpisodeSteps, this.startCell, this.previousCell);
                }

                this.previousCell = key;
            }

            this.LastTrainingReward = this.Returning ? this.WalkRoute(inCell, key) : this.LastReward;
            this.WriteGoalInputs(ram);

            bool endedByRule = this.profile?.EndsGame(ram) == true;
            if (endedByRule || this.EpisodeSteps >= this.maxSteps)
            {
                if (endedByRule)
                {
                    this.GamesEndedByRule++;
                }

                if (this.Returning)
                {
                    this.FinishReturn(reached: false);
                }

                this.Episodes++;
                this.LastEpisodeReturn = this.EpisodeReturn;
                this.LastEpisodeValues = (int[])this.CurrentValues.Clone();
                this.Reset();
                return true;
            }

            return false;
        }

        /// <summary>
        /// One step of the return phase: pays for each route cell reached (skipping ahead up to PathWindow cells counts),
        /// ends the walk at the target (with one more reward) or when the next cell takes too long, and returns the reward.
        /// </summary>
        private double WalkRoute(bool inCell, ulong key)
        {
            double reward = 0;
            this.subgoalSteps++;
            if (inCell)
            {
                int end = Math.Min(this.route.Count, this.routeIndex + Math.Max(1, this.config.PathWindow));
                for (int j = this.routeIndex; j < end; j++)
                {
                    if (this.route[j].Key == key)
                    {
                        reward += this.config.GoalReward * (j - this.routeIndex + 1);
                        this.routeIndex = j + 1;
                        this.subgoalSteps = 0;
                        break;
                    }
                }

                if (this.routeIndex == this.route.Count)
                {
                    this.FinishReturn(reached: true);
                    return reward + this.config.GoalReward;
                }
            }

            if (this.subgoalSteps >= this.config.SubgoalTimeoutSteps)
            {
                this.FinishReturn(reached: false);
            }

            return reward;
        }

        /// <summary>
        /// Ends the return phase: the outcome goes to the curriculum and the archive, and the game explores from where it
        /// is for the usual time of a game started from a cell.
        /// </summary>
        private void FinishReturn(bool reached)
        {
            this.Returning = false;
            this.curriculum!.Report(this.hopsAttempted, this.routeIndex, reached, this.returnFromPowerOn, this.EpisodeSteps, this.archiveStepsForRoute);
            this.archive!.ReportReturn(this.targetKey, reached);
            this.maxSteps = this.EpisodeSteps + this.config.ArchiveEpisodeSteps;
        }

        /// <summary>
        /// Goal-conditioned runs: writes the goal slots for the current moment, the next goal cell and the one after it
        /// (zero when there is none, and while exploring), and the returning flag, after the state features.
        /// </summary>
        private void WriteGoalInputs(ReadOnlySpan<byte> ram)
        {
            if (!this.goalConditioned)
            {
                return;
            }

            int slots = this.config.GoalSlots;
            var inputs = this.Features.AsSpan(this.stateFeatureCount);
            this.profile!.ReadGoalFeatures(ram, inputs[..slots]);
            inputs[slots..].Clear();
            if (this.Returning)
            {
                this.route[this.routeIndex].Goal.CopyTo(inputs.Slice(slots, slots));
                if (this.routeIndex + 1 < this.route.Count)
                {
                    this.route[this.routeIndex + 1].Goal.CopyTo(inputs.Slice(2 * slots, slots));
                }

                inputs[3 * slots] = 1;
            }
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
