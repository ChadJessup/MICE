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

        // The cell this game was in most recently (the parent of the next new cell it reaches), and the RAM of the last
        // step spent in a cell (where the player stood just before reaching the next one: the next cell's entry RAM).
        private ulong? previousCell;
        private readonly byte[] lastCellRam = new byte[0x800];
        private bool hasLastCellRam;

        private readonly bool goalConditioned;
        private readonly ReturnCurriculum? curriculum;
        private readonly int stateFeatureCount;
        private readonly int[] entrySlots;
        private readonly float[] nowGoal;

        // Goal-conditioned runs: the route still to walk, as (cell, goal features, steps allowed to reach it, the cell it
        // is reached from, whether its entry spot is known), and how the walk is going.
        private readonly List<(ulong Key, float[] Goal, int Limit, ulong? From, bool HasEntry)> route = [];
        private double lastPotential;
        private int routeIndex;
        private int subgoalSteps;
        private int hopsAttempted;
        private bool returnFromPowerOn;
        private ulong targetKey;
        private long archiveStepsForRoute;

        // Robustification runs: the route (its demonstration) and where this game started on it (-1 = power-on).
        private readonly List<ArchiveCell>? robustRoute;
        private readonly RobustCurriculum? robust;
        private int robustStart;

        public NesEnvironment(byte[] rom, TrainingConfig config, int seed, GameProfile? profile = null, VisitCounts? visitCounts = null, CellArchive? archive = null, ReturnCurriculum? curriculum = null,
            List<ArchiveCell>? robustRoute = null, RobustCurriculum? robust = null)
        {
            this.robustRoute = robust == null ? null : robustRoute;
            this.robust = this.robustRoute == null ? null : robust;
            this.rom = rom;
            this.config = config;
            this.random = new Random(seed);
            this.profile = profile;
            this.progress = profile == null ? null : new ProgressTracker(profile, visitCounts);
            this.archive = profile?.Cell == null ? null : archive;
            this.cellValues = new int[profile?.Cell?.Parts.Count ?? 0];
            this.stateFeatureCount = profile?.StateFeatures.Count ?? 0;
            this.entrySlots = profile?.EntrySlots ?? [];
            this.nowGoal = new float[config.GoalSlots];
            this.goalConditioned = UsesGoals(profile, config) && (this.archive != null || this.robust != null);
            this.curriculum = this.goalConditioned && this.robust == null ? curriculum ?? new ReturnCurriculum(config) : null;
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
            => (profile?.StateFeatures.Count ?? 0) + (UsesGoals(profile, config) ? 3 * config.GoalSlots + 1 : 0) + PerceptionCount(config);

        /// <summary>
        /// Gets the number of perception features at the end of the features: the tile map, then the sprites.
        /// </summary>
        public static int PerceptionCount(TrainingConfig config) => TileCount(config) + SpriteFeatureCount(config);

        /// <summary>The number of sprites the PPU holds (OAM), each given to the network with <see cref="TrainingConfig.Sprites"/> on.</summary>
        public const int SpriteSlots = 64;

        /// <summary>
        /// Numbers per sprite in the features: shown (0 or 1), kind (tile number + 256 x palette), x and y (0..1), and
        /// flipped across and down (0 or 1).
        /// </summary>
        public const int SpriteValues = 6;

        /// <summary>Gets the number of sprite features (after the tile map): all 64 sprites with sprites on, else 0.</summary>
        public static int SpriteFeatureCount(TrainingConfig config) => config.Sprites ? SpriteSlots * SpriteValues : 0;

        /// <summary>The background tile map's size: 32 tiles across, 30 down (see <see cref="NESMachine.BackgroundTiles"/>).</summary>
        public const int TileColumns = 32;

        public const int TileRows = 30;

        /// <summary>
        /// Gets the number of tile numbers at the end of the features: the whole tile map with <see cref="TrainingConfig.TileMap"/> on, else 0.
        /// </summary>
        public static int TileCount(TrainingConfig config) => config.TileMap ? TileColumns * TileRows : 0;

        /// <summary>
        /// Gets how many kinds of square the tile map tells apart: 256 tile numbers, or 4 x 256 with
        /// <see cref="TrainingConfig.TilePalettes"/> (tile number + 256 x background palette).
        /// </summary>
        public static int TileKinds(TrainingConfig config) => config.TilePalettes ? 4 * 256 : 256;

        /// <summary>
        /// Copies the last frame's background tile numbers (with their palettes, if <see cref="TrainingConfig.TilePalettes"/>)
        /// to the end of the features (with the tile map on), then the sprites (with sprites on).
        /// </summary>
        private void WriteTiles()
        {
            int start = this.Features.Length - PerceptionCount(this.config);
            if (this.config.TileMap)
            {
                var tiles = this.machine.BackgroundTiles;
                var palettes = this.machine.BackgroundPalettes;
                bool withPalettes = this.config.TilePalettes;
                for (int i = 0; i < tiles.Length; i++)
                {
                    this.Features[start + i] = tiles[i] + (withPalettes ? 256 * palettes[i] : 0);
                }

                start += tiles.Length;
            }

            if (this.config.Sprites)
            {
                WriteSprites(this.machine.Sprites, this.machine.SpritesShown, this.Features.AsSpan(start, SpriteFeatureCount(this.config)));
            }
        }

        /// <summary>
        /// Writes the 64 OAM sprites as <see cref="SpriteValues"/> numbers each (see there). A sprite is shown if sprites
        /// are on and its y is on screen (OAM y below 0xEF); unshown ones are all zeros.
        /// </summary>
        public static void WriteSprites(ReadOnlySpan<byte> oam, bool spritesShown, Span<float> output)
        {
            output.Clear();
            if (!spritesShown)
            {
                return;
            }

            for (int s = 0; s < SpriteSlots; s++)
            {
                byte y = oam[s * 4], tile = oam[s * 4 + 1], attributes = oam[s * 4 + 2], x = oam[s * 4 + 3];
                if (y >= 0xEF)
                {
                    continue;
                }

                var values = output.Slice(s * SpriteValues, SpriteValues);
                values[0] = 1;
                values[1] = tile + 256 * (attributes & 0x03);
                values[2] = x / 255f;
                values[3] = (y + 1) / 239f;
                values[4] = (attributes & 0x40) != 0 ? 1 : 0;
                values[5] = (attributes & 0x80) != 0 ? 1 : 0;
            }
        }

        /// <summary>
        /// Gets the network's features for the current moment (see <see cref="FeatureCount"/>; empty without a profile).
        /// </summary>
        public float[] Features { get; }

        /// <summary>
        /// Gets whether the game is walking to a target cell (the return phase of a goal-conditioned run).
        /// </summary>
        public bool Returning { get; private set; }

        /// <summary>
        /// Gets whether a walk to a target ended during the last step, and whether it reached the target (for
        /// self-imitation, which keeps the walks that did).
        /// </summary>
        public bool WalkEndedThisStep { get; private set; }

        public bool WalkReached { get; private set; }

        /// <summary>
        /// Robustification: how the last finished game went (reached the target, route cells reached, steps, died).
        /// </summary>
        public (bool Reached, int Cells, long Steps, bool Died)? LastRouteGame { get; private set; }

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
            this.hasLastCellRam = false;
            this.Returning = false;
            this.route.Clear();

            if (this.robust != null)
            {
                this.StartOnRoute();
            }
            else if (this.goalConditioned)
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
            this.WriteTiles();

            // The walk's shaping starts from the potential where the game starts.
            this.lastPotential = 0;
            if (this.Returning && this.profile?.Cell != null)
            {
                bool inCell = this.profile.Cell.TryRead(this.machine.RAM, this.cellValues, out var startKey);
                this.lastPotential = this.EntryPotential(inCell, startKey, this.machine.RAM);
            }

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
                    this.profile!.ReadGoalFeatures(full[i].Ram, full[i].EntryRam, goal);
                }

                this.route.Add((full[i].Key, goal, this.HopLimit(full[i].Steps - (i > 0 ? full[i - 1].Steps : 0)), i > 0 ? full[i - 1].Key : null, full[i].EntryRam.Length > 0));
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

        /// <summary>
        /// Robustification: starts at the cell the curriculum picks on the route (or powers on) and sets the rest of the
        /// route, up to the target, as the cells to walk. The game ends at the target or when the walk fails.
        /// </summary>
        private void StartOnRoute()
        {
            var routeCells = this.robustRoute!;
            this.robustStart = this.robust!.PickStart(this.random);
            if (this.robustStart < 0)
            {
                this.PowerOn();
            }
            else
            {
                this.LoadCell(routeCells[this.robustStart]);
            }

            for (int i = this.robustStart + 1; i < routeCells.Count; i++)
            {
                var goal = new float[this.config.GoalSlots];
                if (routeCells[i].Ram.Length > 0)
                {
                    this.profile!.ReadGoalFeatures(routeCells[i].Ram, routeCells[i].EntryRam, goal);
                }

                this.route.Add((routeCells[i].Key, goal, this.HopLimit(routeCells[i].Steps - (i > 0 ? routeCells[i - 1].Steps : 0)), i > 0 ? routeCells[i - 1].Key : null, routeCells[i].EntryRam.Length > 0));
            }

            this.Returning = true;
            this.routeIndex = 0;
            this.subgoalSteps = 0;
            this.hopsAttempted = this.route.Count;
            this.maxSteps = int.MaxValue;
        }

        /// <summary>
        /// The steps a game gets to reach a route cell from the one before it: HopTimeoutFactor times what the archive's
        /// own game took for that hop, but at least SubgoalTimeoutSteps and at most MaxSubgoalTimeoutSteps. A hop the
        /// archive found only after a long search gets a long time; a quick one fails fast when the walk goes wrong.
        /// </summary>
        private int HopLimit(long archiveSteps)
            => (int)Math.Clamp(archiveSteps * this.config.HopTimeoutFactor, this.config.SubgoalTimeoutSteps, Math.Max(this.config.SubgoalTimeoutSteps, this.config.MaxSubgoalTimeoutSteps));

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
            cell.Ram.AsSpan().CopyTo(this.lastCellRam);
            this.hasLastCellRam = cell.Ram.Length == this.lastCellRam.Length;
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
            this.WalkEndedThisStep = false;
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
            bool inCell = this.profile?.Cell != null && this.profile.Cell.TryRead(ram, this.cellValues, out key);
            if (inCell)
            {
                if (this.archive != null && this.gameCells.Add(key))
                {
                    this.archive!.Report(key, this.cellValues, this.machine.SaveState, ram, this.hasLastCellRam ? this.lastCellRam : Array.Empty<byte>(), this.startScore + this.EpisodeReturn, this.startSteps + this.EpisodeSteps, this.startCell, this.previousCell, this.profile!.Cell!.Preference(ram));
                }

                this.previousCell = key;
                ram.CopyTo(this.lastCellRam);
                this.hasLastCellRam = true;
            }

            // Walking to a goal pays for the route cells reached only; robustification also pays the game's progress, so
            // the agent can learn to do better than the route on the way.
            // With walk safety on, a walk also pays for damage (the negative part of the progress reward: hearts lost) and
            // pays WalkSafety more for dying on the way, so getting killed is worse than just not arriving.
            bool endedByRule = this.profile?.EndsGame(ram) == true;
            double safety = 0;
            if (this.Returning && this.config.WalkSafety > 0)
            {
                safety = this.config.WalkSafety * (Math.Min(0, this.LastReward) - (endedByRule ? 1 : 0));
            }

            this.LastTrainingReward = !this.Returning ? this.LastReward
                : this.robust != null ? this.WalkRoute(inCell, key, ram) + this.LastReward
                : this.WalkRoute(inCell, key, ram) + safety;
            this.WriteGoalInputs(ram);
            this.WriteTiles();

            if (endedByRule || this.EpisodeSteps >= this.maxSteps)
            {
                if (endedByRule)
                {
                    this.GamesEndedByRule++;
                }

                if (this.Returning)
                {
                    this.FinishReturn(reached: false, died: endedByRule);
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
        /// and for getting closer to the next cell's entry spot (see <see cref="EntryPotential"/>); ends the walk at the
        /// target (with one more reward) or when the next cell takes too long, and returns the reward.
        /// </summary>
        private double WalkRoute(bool inCell, ulong key, ReadOnlySpan<byte> ram)
        {
            double reward = 0;
            bool advanced = false;
            // The time limit counts only steps spent in a cell: a screen scroll or an open menu doesn't use it up, so a
            // walk that reaches an exit just as time runs out gets to see where the scroll leads.
            if (inCell)
            {
                this.subgoalSteps++;
            }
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
                        advanced = true;
                        break;
                    }
                }

                if (this.routeIndex == this.route.Count)
                {
                    this.FinishReturn(reached: true);
                    return reward + this.config.GoalReward;
                }
            }

            // Shaping by potential (Ng et al. 1999): the change in closeness to the entry spot is paid, which can't change
            // which walk is best. A new goal starts its own potential without a payment for the switch.
            double potential = this.EntryPotential(inCell, key, ram);
            if (!advanced)
            {
                reward += potential - this.lastPotential;
            }

            this.lastPotential = potential;

            if (this.subgoalSteps >= this.route[this.routeIndex].Limit)
            {
                this.FinishReturn(reached: false);
            }

            return reward;
        }

        /// <summary>
        /// The shaping potential while walking: minus EntryShaping times the distance (in goal-slot units, 0..1 per axis)
        /// from where the player is to the next cell's entry spot, while in the cell the next one is reached from; the
        /// worst value (minus EntryShaping x 1.5) anywhere else, so wandering off the route costs and coming back pays.
        /// 0 when shaping is off or the spot isn't known.
        /// </summary>
        private double EntryPotential(bool inCell, ulong key, ReadOnlySpan<byte> ram)
        {
            if (this.config.EntryShaping <= 0 || this.entrySlots.Length == 0 || this.routeIndex >= this.route.Count)
            {
                return 0;
            }

            var next = this.route[this.routeIndex];
            if (!next.HasEntry || next.From == null)
            {
                return 0;
            }

            if (!inCell || key != next.From)
            {
                return -this.config.EntryShaping * 1.5;
            }

            this.profile!.ReadGoalFeatures(ram, ram, this.nowGoal);
            double squared = 0;
            foreach (var slot in this.entrySlots)
            {
                double d = this.nowGoal[slot] - next.Goal[slot];
                squared += d * d;
            }

            return -this.config.EntryShaping * Math.Sqrt(squared);
        }

        /// <summary>
        /// Ends the return phase: the outcome goes to the curriculum and the archive, and the game explores from where it
        /// is for the usual time of a game started from a cell. In robustification the game ends here instead, and the
        /// outcome goes to the backward curriculum.
        /// </summary>
        private void FinishReturn(bool reached, bool died = false)
        {
            this.WalkEndedThisStep = true;
            this.WalkReached = reached;
            if (this.robust != null)
            {
                this.Returning = false;
                this.LastRouteGame = (reached, this.routeIndex, this.EpisodeSteps, died);
                this.robust.Report(this.robustStart, reached, this.routeIndex, this.EpisodeSteps, this.robustStart + 1 + this.routeIndex, died);
                this.maxSteps = this.EpisodeSteps;
                return;
            }

            // How a failed walk failed: Link died, never left the cell the next goal is reached from, is in another cell
            // (went the wrong way), or is between cells (a screen scroll, a menu).
            var failure = WalkFailure.None;
            if (!reached)
            {
                bool inCell = this.profile!.Cell!.TryRead(this.machine.RAM, this.cellValues, out var key);
                var next = this.route[Math.Min(this.routeIndex, this.route.Count - 1)];
                failure = died ? WalkFailure.Died
                    : !inCell ? WalkFailure.BetweenCells
                    : next.From == null || key == next.From ? WalkFailure.NeverLeft
                    : WalkFailure.WrongCell;
                if (failure == WalkFailure.BetweenCells)
                {
                    // Which of the cell's conditions didn't hold (e.g. the game mode during a scroll, or a menu open).
                    this.curriculum!.CountBetweenCells(this.profile.Cell.DescribeConditions(this.machine.RAM));
                }
            }

            this.Returning = false;
            this.curriculum!.Report(this.hopsAttempted, this.routeIndex, reached, this.returnFromPowerOn, this.EpisodeSteps, this.archiveStepsForRoute, failure);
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
            this.profile!.ReadGoalFeatures(ram, ram, inputs[..slots]);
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
