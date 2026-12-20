using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TorchSharp;
using TorchSharp.Modules;
using static TorchSharp.torch;

namespace MICE.ML
{
    /// <summary>
    /// Trains an agent to play a NES game with nothing but curiosity: proximal policy optimization (PPO) on the reward
    /// from random network distillation (RND), with the curiosity treated as never-ending (a game running out of time
    /// doesn't stop the agent from expecting more novelty later).
    ///
    /// A run lives in one folder: config.json (settings), status.json (live progress), metrics.csv (one row per update),
    /// snapshot.png (the first four games as they are now) and checkpoint/ (networks and statistics to resume from).
    /// Creating a file named "stop" in the folder (or Ctrl+C) makes it save and stop at the end of the current step.
    /// </summary>
    public sealed class Trainer : IDisposable
    {
        private const string CheckpointFolder = "checkpoint";

        private readonly TrainingConfig config;
        private readonly string runFolder;
        private readonly Device device;
        private readonly NesEnvironment[] environments;
        private readonly PolicyNetwork policy;
        private readonly CuriosityNetworks curiosity;
        private readonly Adam optimizer;
        private readonly List<Parameter> trainedParameters;

        private readonly RunningMeanStd observationStats = new(NesEnvironment.FramePixels);
        private readonly RunningMeanStd rewardStats = new(1);
        private readonly double[] discountedCuriosity;
        private readonly ConcurrentDictionary<ulong, byte> distinctScreens = new();
        private readonly TrainingStatus status;
        private readonly int stepsPerUpdate;

        private readonly GameProfile? profile;
        private readonly VisitCounts visitCounts = new();
        private readonly CellArchive? archive;
        private readonly ReturnCurriculum? curriculum;
        private readonly List<ArchiveCell>? robustRoute;
        private readonly RobustCurriculum? robust;
        private readonly byte[] rom;

        /// <summary>The policy a new run starts from, in the run folder (robustification runs).</summary>
        public const string InitialPolicyFile = "initial-policy.bin";
        private readonly int featureCount;

        // World model (stage 3a): the model, its optimizer, its replay buffer, and per game whether the next step starts a game.
        private const string WorldModelFile = "worldmodel.bin";
        private readonly WorldModel? worldModel;
        private readonly torch.optim.Optimizer? worldModelOptimizer;
        private readonly ReplayBuffer? replay;
        private readonly bool[] firstStep = [];
        private readonly Random worldModelRandom = new(4242);
        private long worldModelTrainingSteps;

        // Self-imitation (1b): the buffer of successful walks, and per game the walk it is on (reserved up front).
        private readonly SelfImitationBuffer? selfImitation;
        private readonly byte[][] walkObservations = [];
        private readonly float[][] walkFeatures = [];
        private readonly int[][] walkActions = [];
        private readonly float[][] walkRewards = [];
        private readonly int[] walkLength = [];
        private readonly bool[] walkTooLong = [];
        private readonly Random selfImitationRandom = new(5151);
        private readonly ConcurrentQueue<(double Return, int[] Values)> finishedGames = new();
        private readonly Queue<(long Update, double Return)> recentGameReturns = new();

        private volatile bool stopRequested;
        private double previousTrainingHours;
        private long totalFramesAtStart;

        public Trainer(TrainingConfig config, string runFolder)
        {
            this.config = config;
            this.runFolder = runFolder;
            Directory.CreateDirectory(runFolder);

            torch.manual_seed(config.Seed);
            if (config.Device == "cuda" && !torch.cuda.is_available())
            {
                Console.WriteLine("CUDA is not available, training on the CPU.");
                config.Device = "cpu";
            }

            this.device = torch.device(config.Device);

            if (!string.IsNullOrWhiteSpace(config.GameProfilePath))
            {
                this.profile = GameProfile.Load(config.GameProfilePath);
            }

            this.featureCount = NesEnvironment.FeatureCount(this.profile, config);
            bool robustify = config.Mode == RunMode.Robustify;
            if (this.profile?.Cell != null && config.ArchiveStartChance > 0 && !robustify)
            {
                this.archive = new CellArchive(config.MaxArchiveCells, this.profile.Cell.Fingerprint());
            }

            if (robustify)
            {
                // Robustification walks one route (route.bin, made by the robustify command); there is no archive.
                if (!NesEnvironment.UsesGoals(this.profile, config))
                {
                    throw new InvalidOperationException("A robustification run needs goals on (GoalConditioned) and a game profile with a cell definition and goal features.");
                }

                this.robustRoute = RouteFile.Load(runFolder);
                this.robust = new RobustCurriculum(config, this.robustRoute.Count);
            }
            else if (config.GoalConditioned)
            {
                if (!NesEnvironment.UsesGoals(this.profile, config) || this.archive == null)
                {
                    throw new InvalidOperationException("A goal-conditioned run needs a game profile with a cell definition and goal features, and an archive (ArchiveStartChance above 0).");
                }

                if (this.profile!.GoalSlotsUsed > config.GoalSlots)
                {
                    throw new InvalidOperationException($"The profile's goal features use {this.profile.GoalSlotsUsed} slots, but this run has {config.GoalSlots}; that needs a new run.");
                }

                this.curriculum = new ReturnCurriculum(config);
            }

            // Saved networks are loaded here, before the optimizer exists: loading swaps in new parameter tensors.
            // The archive, visit counts and return curriculum are loaded before the games are made, so the first games
            // can start from cells at the right distance.
            var checkpoint = Path.Combine(runFolder, CheckpointFolder);
            bool hasCheckpoint = File.Exists(Path.Combine(checkpoint, "state.json"));
            if (hasCheckpoint)
            {
                this.archive?.Load(checkpoint);
                this.archive?.RecomputePreference(this.profile!.Cell!);
                this.visitCounts.Load(Path.Combine(checkpoint, "visits.bin"));
                if (this.curriculum != null)
                {
                    if (this.archive!.Count > 0 && this.archive.Fingerprint != this.profile!.Cell!.Fingerprint())
                    {
                        throw new InvalidOperationException(
                            $"The archive's cells were made with another cell definition than the profile's now. Run: MICE.ML rekey --run \"{runFolder}\"");
                    }

                    var saved = JsonSerializer.Deserialize<CheckpointState>(File.ReadAllText(Path.Combine(checkpoint, "state.json")), TrainingConfig.JsonOptions)!;
                    saved.Returns?.ApplyTo(this.curriculum);
                }

                if (this.robust != null)
                {
                    var saved = JsonSerializer.Deserialize<CheckpointState>(File.ReadAllText(Path.Combine(checkpoint, "state.json")), TrainingConfig.JsonOptions)!;
                    saved.Robust?.ApplyTo(this.robust);
                }
            }

            // Robustification pays room visits in full every game (no rarity scaling): a steady target to learn.
            var visits = this.robust == null ? this.visitCounts : null;
            this.rom = File.ReadAllBytes(config.RomPath);
            this.environments = new NesEnvironment[config.Environments];
            Parallel.For(0, config.Environments, this.ParallelOptions, i => this.environments[i] = new NesEnvironment(this.rom, config, config.Seed * 1000 + i, this.profile, visits, this.archive, this.curriculum, this.robustRoute, this.robust));

            this.policy = PolicyNetwork.Create(this.featureCount, config);
            this.curiosity = new CuriosityNetworks();
            if (hasCheckpoint)
            {
                this.policy.load(Path.Combine(checkpoint, "policy.bin"));
                this.curiosity.load(Path.Combine(checkpoint, "curiosity.bin"));
                this.curiosity.FreezeTarget();
            }
            else if (File.Exists(Path.Combine(runFolder, InitialPolicyFile)))
            {
                // A new robustification run starts from the goal run's policy (copied in by the robustify command).
                this.policy.load(Path.Combine(runFolder, InitialPolicyFile));
            }

            this.policy.to(this.device);
            this.curiosity.to(this.device);

            this.trainedParameters = [.. this.policy.parameters(), .. this.curiosity.PredictorParameters];
            this.optimizer = torch.optim.Adam(this.trainedParameters, config.LearningRate);

            if (config.SelfImitation)
            {
                if (!NesEnvironment.UsesGoals(this.profile, config))
                {
                    throw new InvalidOperationException("Self-imitation learns from goal walks; it needs a goal-conditioned or robustification run.");
                }

                int n = config.Environments, max = config.SelfImitationMaxWalk;
                this.selfImitation = new SelfImitationBuffer(config.SelfImitationSteps, this.featureCount);
                this.walkObservations = Enumerable.Range(0, n).Select(_ => new byte[max * NesEnvironment.ObservationLength]).ToArray();
                this.walkFeatures = Enumerable.Range(0, n).Select(_ => new float[max * this.featureCount]).ToArray();
                this.walkActions = Enumerable.Range(0, n).Select(_ => new int[max]).ToArray();
                this.walkRewards = Enumerable.Range(0, n).Select(_ => new float[max]).ToArray();
                this.walkLength = new int[n];
                this.walkTooLong = new bool[n];
            }

            if (config.WorldModel)
            {
                // The world model learns beside the agent from a replay buffer of everything played; its optimizer is
                // its own, so PPO is unchanged. It reads the state features and, in goal runs, the "now" goal slots:
                // the leading part of the features only (ReplayBuffer.Add keeps that prefix), never the tile map, whose
                // tile numbers sit at the end and aren't quantities to regress.
                int modelFeatures = (this.profile?.StateFeatures.Count ?? 0) + (NesEnvironment.UsesGoals(this.profile, config) ? config.GoalSlots : 0);
                if (modelFeatures == 0)
                {
                    throw new InvalidOperationException("The world model needs a game profile with state features.");
                }

                this.worldModel = new WorldModel(NesEnvironment.Actions.Length, modelFeatures);
                var saved = Path.Combine(checkpoint, WorldModelFile);
                if (File.Exists(saved))
                {
                    this.worldModel.load(saved);
                }

                this.worldModel.to(this.device);
                this.worldModelOptimizer = torch.optim.Adam(this.worldModel.parameters(), config.WorldModelLearningRate);
                this.replay = new ReplayBuffer(config.Environments, config.ReplaySteps, modelFeatures);
                this.firstStep = Enumerable.Repeat(true, config.Environments).ToArray();
            }

            this.discountedCuriosity = new double[config.Environments];
            this.stepsPerUpdate = config.RolloutSteps * config.Environments;
            this.status = new TrainingStatus
            {
                RomPath = config.RomPath,
                Device = config.Device,
                StartedUtc = DateTime.UtcNow,
                GameProfile = this.profile?.Name,
            };
        }

        private ParallelOptions ParallelOptions => new() { MaxDegreeOfParallelism = this.config.ResolvedEmulatorThreads };

        private string StatusPath => Path.Combine(this.runFolder, "status.json");

        public void RequestStop() => this.stopRequested = true;

        public void Run()
        {
            bool resumed = this.TryLoadCheckpoint();
            this.totalFramesAtStart = this.status.TotalFrames;
            this.status.State = "running";
            this.status.Error = null;

            if (!resumed)
            {
                this.status.State = "measuring screens";
                this.status.UpdatedUtc = DateTime.UtcNow;
                this.status.Save(this.StatusPath);
                this.InitializeObservationStats();
                this.robust?.ResetCounts();
                this.status.State = "running";
            }

            var clock = Stopwatch.StartNew();
            var updateClock = new Stopwatch();
            int n = this.config.Environments, steps = this.config.RolloutSteps;

            // Rollout storage: the observations of steps 0..T (T+1 is the one after the last action).
            var observations = new byte[steps + 1][];
            var features = new float[steps + 1][];
            for (int t = 0; t <= steps; t++)
            {
                observations[t] = new byte[n * NesEnvironment.ObservationLength];
                features[t] = new float[n * this.featureCount];
            }

            var actions = new long[steps * n];
            var logProbs = new float[steps * n];
            var curiosityValues = new float[(steps + 1) * n];
            var progressValues = new float[(steps + 1) * n];
            var progressRewards = new float[steps * n];
            var gameProgress = new float[steps * n];
            var gameEnded = new bool[steps * n];
            var returning = new bool[steps * n];

            while (!this.ShouldStop())
            {
                updateClock.Restart();
                long framesBefore = this.environments.Sum(e => e.FramesRun);
                long screensBefore = this.distinctScreens.Count;
                long archiveStartsBefore = this.environments.Sum(e => e.ArchiveStarts);
                var actionCounts = new long[NesEnvironment.Actions.Length];
                if (this.archive != null)
                {
                    this.archive.CurrentUpdate = this.status.Updates + 1;
                }

                // 1. Play: every game takes RolloutSteps steps with the current policy.
                for (int t = 0; t < steps && !this.ShouldStop(); t++)
                {
                    this.CopyObservations(observations[t], features[t]);
                    var chosen = this.Act(observations[t], features[t], curiosityValues.AsSpan(t * n, n), progressValues.AsSpan(t * n, n), logProbs.AsSpan(t * n, n));
                    chosen.CopyTo(actions, t * n);
                    foreach (var a in chosen)
                    {
                        actionCounts[a]++;
                    }

                    int row = t * n;
                    Parallel.For(0, n, this.ParallelOptions, i =>
                    {
                        var environment = this.environments[i];
                        returning[row + i] = environment.Returning;
                        long deathsBefore = environment.GamesEndedByRule;
                        bool ended = environment.Step((int)chosen[i]);
                        gameEnded[row + i] = ended;

                        progressRewards[row + i] = (float)environment.LastTrainingReward;
                        gameProgress[row + i] = (float)environment.LastReward;

                        // The world model's memory: the frame and features this step was taken from, and what followed.
                        if (this.replay != null)
                        {
                            this.replay.Add(i,
                                observations[t].AsSpan(i * NesEnvironment.ObservationLength + (NesEnvironment.StackedFrames - 1) * NesEnvironment.FramePixels, NesEnvironment.FramePixels),
                                features[t].AsSpan(i * this.featureCount, this.featureCount),
                                (int)chosen[i], (float)environment.LastReward, environment.GamesEndedByRule > deathsBefore, this.firstStep[i]);
                            this.firstStep[i] = ended;
                        }

                        if (this.selfImitation != null)
                        {
                            this.RecordWalkStep(i, returning[row + i], observations[t], features[t], (int)chosen[i], progressRewards[row + i], environment);
                        }

                        if (ended)
                        {
                            Interlocked.Increment(ref this.episodesFinishedThisUpdate);
                            this.finishedGames.Enqueue((environment.LastEpisodeReturn, environment.LastEpisodeValues));
                        }

                        this.distinctScreens.TryAdd(environment.CoarseKey(), 0);
                    });
                }

                if (this.ShouldStop())
                {
                    // A partial rollout isn't trained on; the last checkpoint stays as it was, with this session's time added.
                    break;
                }

                this.CopyObservations(observations[steps], features[steps]);
                this.Act(observations[steps], features[steps], curiosityValues.AsSpan(steps * n, n), progressValues.AsSpan(steps * n, n), new float[n]);

                // 2. Learn from it.
                var result = this.Learn(observations, features, actions, logProbs, curiosityValues, progressValues, progressRewards, gameEnded, returning);
                this.UpdateProgressStatus(gameProgress);
                this.UpdateArchiveStatus(this.environments.Sum(e => e.ArchiveStarts) - archiveStartsBefore);
                this.UpdateReturnStatus(returning);
                this.UpdateRobustStatus();
                this.TrainWorldModel();
                this.SelfImitate();

                // 3. Report.
                this.status.Updates++;
                this.status.TotalSteps += this.stepsPerUpdate;
                long frames = this.environments.Sum(e => e.FramesRun);
                this.status.TotalFrames += frames - framesBefore;
                this.status.PlayHours = this.status.TotalFrames / 60.0988 / 3600.0;
                this.status.FramesPerSecond = (frames - framesBefore) / updateClock.Elapsed.TotalSeconds;
                this.status.EpisodesFinished += Interlocked.Exchange(ref this.episodesFinishedThisUpdate, 0);
                this.status.GamesEndedByRuleThisSession = this.environments.Sum(e => e.GamesEndedByRule);
                this.status.DistinctScreens = this.distinctScreens.Count;
                this.status.NewScreensLastUpdate = this.distinctScreens.Count - screensBefore;
                this.status.MeanCuriosity = result.MeanCuriosity;
                this.status.PredictorLoss = result.PredictorLoss;
                this.status.PolicyLoss = result.PolicyLoss;
                this.status.ValueLoss = result.ValueLoss;
                this.status.Entropy = result.Entropy;
                this.status.ClipFraction = result.ClipFraction;
                this.status.ActionShare = Enumerable.Range(0, actionCounts.Length)
                    .ToDictionary(a => ActionName(a), a => Math.Round(actionCounts[a] / (double)this.stepsPerUpdate, 4));
                this.status.TrainingHours = this.previousTrainingHours + clock.Elapsed.TotalHours;

                // The pictures, status and metrics are for watching; a file another program holds open past the retries
                // costs that update's copy, never the run.
                if (this.status.Updates % this.config.SnapshotEvery == 0)
                {
                    KeepGoing("snapshot.png", this.WriteSnapshot);
                }

                if (this.status.Updates % this.config.CheckpointEvery == 0)
                {
                    this.SaveCheckpoint();
                }

                this.status.UpdatedUtc = DateTime.UtcNow;
                KeepGoing("status.json", () => this.status.Save(this.StatusPath));
                KeepGoing("metrics.csv", this.AppendMetrics);

                Console.WriteLine(
                    $"{DateTime.Now:HH:mm:ss} update {this.status.Updates}  steps {this.status.TotalSteps:N0}  " +
                    $"{this.status.FramesPerSecond:F0} fps  screens {this.status.DistinctScreens:N0} (+{this.status.NewScreensLastUpdate})  " +
                    $"curiosity {result.MeanCuriosity:G3}  predictor {result.PredictorLoss:G3}  entropy {result.Entropy:F2}" +
                    (this.profile == null ? "" : $"  progress {this.status.ProgressLastUpdate:F1} (best game {this.status.BestGameProgress:F1})") +
                    (this.archive == null ? "" : $"  cells {this.status.ArchiveCells:N0} (+{this.status.NewCellsLastUpdate})") +
                    (this.curriculum == null ? "" : $"  returns {this.status.ReturnSuccessesLastUpdate}/{this.status.ReturnsLastUpdate}  d {this.status.ReturnHops}") +
                    (this.robust == null ? "" : $"  reached {this.status.RobustSuccessesLastUpdate}/{this.status.RobustGamesLastUpdate}  start {(this.robust.Start < 0 ? "power-on" : $"cell {this.robust.Start + 1}")} of {this.robust.RouteCells}  power-on {this.status.PowerOnSuccesses}/{this.status.PowerOnGames}"));

                if (this.config.MaxTotalSteps > 0 && this.status.TotalSteps >= this.config.MaxTotalSteps)
                {
                    Console.WriteLine("Reached the step limit.");
                    break;
                }
            }

            this.status.TrainingHours = this.previousTrainingHours + clock.Elapsed.TotalHours;
            this.SaveCheckpoint();
            this.WriteSnapshot();
            this.status.State = "stopped";
            this.status.UpdatedUtc = DateTime.UtcNow;
            this.status.Save(this.StatusPath);

            var stopFile = Path.Combine(this.runFolder, "stop");
            if (File.Exists(stopFile))
            {
                File.Delete(stopFile);
            }

            Console.WriteLine($"Stopped after update {this.status.Updates}; checkpoint saved.");
        }

        /// <summary>
        /// Runs <paramref name="write"/>, and if it still fails after its retries, logs a warning and carries on.
        /// </summary>
        private static void KeepGoing(string what, Action write)
        {
            try
            {
                write();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} warning: couldn't write {what} this update ({exception.Message}); training goes on.");
            }
        }

        public void MarkFailed(Exception exception)
        {
            this.status.State = "failed";
            this.status.Error = exception.ToString();
            this.status.UpdatedUtc = DateTime.UtcNow;
            this.status.Save(this.StatusPath);
        }

        private long episodesFinishedThisUpdate;

        /// <summary>
        /// Folds the last update's progress into the status: totals, finished games, and the best values reached.
        /// </summary>
        private void UpdateProgressStatus(float[] progressRewards)
        {
            if (this.profile == null)
            {
                return;
            }

            this.status.ProgressLastUpdate = progressRewards.Sum();
            long update = this.status.Updates + 1;

            void Record(int[] values)
            {
                for (int t = 0; t < this.profile.Terms.Count && t < values.Length; t++)
                {
                    var term = this.profile.Terms[t];
                    if (term.Kind == ProgressKind.Decrease)
                    {
                        continue;
                    }

                    if (!this.status.BestProgress.TryGetValue(term.Name, out var best) || values[t] > best)
                    {
                        this.status.BestProgress[term.Name] = values[t];
                    }
                }
            }

            while (this.finishedGames.TryDequeue(out var game))
            {
                this.recentGameReturns.Enqueue((update, game.Return));
                this.status.BestGameProgress = Math.Max(this.status.BestGameProgress, game.Return);
                Record(game.Values);
            }

            while (this.recentGameReturns.Count > 0 && this.recentGameReturns.Peek().Update <= update - 10)
            {
                this.recentGameReturns.Dequeue();
            }

            this.status.MeanGameProgress = this.recentGameReturns.Count == 0 ? 0 : this.recentGameReturns.Average(g => g.Return);

            var current = new Dictionary<string, int>();
            foreach (var environment in this.environments)
            {
                this.status.BestGameProgress = Math.Max(this.status.BestGameProgress, environment.EpisodeReturn);
                var values = environment.CurrentValues;
                Record(values);
                for (int t = 0; t < this.profile.Terms.Count && t < values.Length; t++)
                {
                    var term = this.profile.Terms[t];
                    if (term.Kind != ProgressKind.Decrease && (!current.TryGetValue(term.Name, out var best) || values[t] > best))
                    {
                        current[term.Name] = values[t];
                    }
                }
            }

            this.status.CurrentBestProgress = current;
        }

        /// <summary>
        /// Folds the archive into the status: its size, new cells, cells per first cell part (the level, for Zelda),
        /// and the cells most likely to be chosen next.
        /// </summary>
        private void UpdateArchiveStatus(long archiveStarts)
        {
            if (this.archive == null)
            {
                return;
            }

            var cells = this.archive.Snapshot();
            this.status.ArchiveCells = cells.Count;
            this.status.PreferredSwaps = this.archive.PreferredSwaps;
            this.status.NewCellsLastUpdate = this.archive.TakeNewCellCount();
            this.status.ArchiveStartsLastUpdate = archiveStarts;
            var parts = this.profile!.Cell!.Parts;
            this.status.CellsByFirstPart = cells
                .GroupBy(c => $"{parts[0].Name} {c.Values[0]}")
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count());
            this.status.FrontierCells = cells.Take(8).Select(c => DescribeCell(c, parts)).ToList();
            this.status.BestCells = cells.OrderByDescending(c => c.Score).Take(5).Select(c => DescribeCell(c, parts)).ToList();
        }

        /// <summary>
        /// Goal-conditioned runs: moves the return distance d if enough returns of it finished, and folds the returns
        /// into the status.
        /// </summary>
        private void UpdateReturnStatus(bool[] returning)
        {
            if (this.curriculum == null)
            {
                return;
            }

            var rate = this.curriculum.Adjust();
            if (rate != null)
            {
                this.status.LastCurriculumRate = rate;
            }

            var c = this.curriculum;
            var (attempts, successes) = c.TakeUpdateCounts();
            this.status.GoalConditioned = true;
            this.status.ReturnHops = c.Hops;
            this.status.ReturnsLastUpdate = attempts;
            this.status.ReturnSuccessesLastUpdate = successes;
            this.status.ReturningShare = returning.Count(r => r) / (double)returning.Length;
            this.status.ReturnsByDistance = ReturnCurriculum.Buckets
                .Select((b, i) => (b.Name, Text: c.Attempts[i] == 0 ? "none yet" : $"{c.Successes[i]:N0} of {c.Attempts[i]:N0} ({c.Successes[i] / (double)c.Attempts[i]:P0})"))
                .ToDictionary(x => x.Name, x => x.Text);
            this.status.BetweenCellStates = c.BetweenCellStates.OrderByDescending(s => s.Value).Take(5).ToDictionary(s => s.Key, s => s.Value);
            this.status.WalkFailures = Enum.GetValues<WalkFailure>().Where(f => f != WalkFailure.None).ToDictionary(f => f.ToString(), f => c.Failures[(int)f]);
            this.status.PowerOnReturns = c.PowerOnAttempts;
            this.status.PowerOnReturnSuccesses = c.PowerOnSuccesses;
            this.status.BestPowerOnHops = c.BestPowerOnHops;
            this.status.StepsPerHop = c.HopsWalked == 0 ? 0 : c.StepsWalking / (double)c.HopsWalked;
            this.status.ArchiveStepsPerHop = c.HopsWalked == 0 ? 0 : c.ArchiveStepsForHops / (double)c.HopsWalked;
        }

        /// <summary>
        /// World model (stage 3a): once the replay buffer holds enough play, takes WorldModelSteps training steps on
        /// sequences sampled from it, and folds the losses into the status.
        /// </summary>
        private void TrainWorldModel()
        {
            if (this.worldModel == null || this.replay == null || this.worldModelOptimizer == null)
            {
                return;
            }

            this.status.WorldModel = true;
            this.status.ReplaySteps = this.replay.Count;
            if (this.replay.Count < this.config.WorldModelStart)
            {
                return;
            }

            double total = 0, frame = 0, features = 0, reward = 0, cont = 0, kl = 0;
            int steps = Math.Max(1, this.config.WorldModelSteps);
            this.worldModel.train();
            for (int s = 0; s < steps; s++)
            {
                var batch = this.replay.Sample(this.worldModelRandom, this.config.WorldModelBatch, this.config.WorldModelSequence);
                using var scope = torch.NewDisposeScope();
                var (loss, parts) = this.worldModel.Loss(batch, this.device);
                this.worldModelOptimizer.zero_grad();
                loss.backward();
                torch.nn.utils.clip_grad_norm_(this.worldModel.parameters(), 1000);
                this.worldModelOptimizer.step();
                total += parts.Total;
                frame += parts.Frame;
                features += parts.Features;
                reward += parts.Reward;
                cont += parts.Continue;
                kl += parts.KL;
            }

            this.worldModelTrainingSteps += steps;
            this.status.WorldModelTrainingSteps = this.worldModelTrainingSteps;
            this.status.WorldModelLoss = total / steps;
            this.status.WorldModelLosses = $"frame {frame / steps:G4}, features {features / steps:G4}, reward {reward / steps:G3}, continue {cont / steps:G3}, KL {kl / steps:G3}";
        }

        /// <summary>
        /// Self-imitation: adds game <paramref name="i"/>'s step to the walk it is on (if it was walking), and when the
        /// walk ends, keeps it if it reached its target (and wasn't longer than SelfImitationMaxWalk).
        /// </summary>
        private void RecordWalkStep(int i, bool wasWalking, byte[] stepObservations, float[] stepFeatures, int action, float reward, NesEnvironment environment)
        {
            if (wasWalking)
            {
                int t = this.walkLength[i];
                if (t < this.config.SelfImitationMaxWalk)
                {
                    Buffer.BlockCopy(stepObservations, i * NesEnvironment.ObservationLength, this.walkObservations[i], t * NesEnvironment.ObservationLength, NesEnvironment.ObservationLength);
                    Array.Copy(stepFeatures, i * this.featureCount, this.walkFeatures[i], t * this.featureCount, this.featureCount);
                    this.walkActions[i][t] = action;
                    this.walkRewards[i][t] = reward;
                    this.walkLength[i] = t + 1;
                }
                else
                {
                    this.walkTooLong[i] = true;
                }
            }

            if (environment.WalkEndedThisStep)
            {
                if (environment.WalkReached && !this.walkTooLong[i] && this.walkLength[i] > 0)
                {
                    this.selfImitation!.AddWalk(this.walkObservations[i], this.walkFeatures[i], this.walkActions[i], this.walkRewards[i], this.walkLength[i], this.config.ProgressGamma);
                }

                this.walkLength[i] = 0;
                this.walkTooLong[i] = false;
            }
        }

        /// <summary>
        /// Self-imitation (Oh et al. 2018): a few minibatches of steps from successful walks; the policy is pushed towards
        /// their actions, and the progress value up to their returns, only where the return beat the value it expected.
        /// </summary>
        private void SelfImitate()
        {
            if (this.selfImitation == null)
            {
                return;
            }

            this.status.SelfImitation = true;
            this.status.SelfImitationSteps = this.selfImitation.Count;
            this.status.SelfImitationWalks = this.selfImitation.WalksAdded;
            int size = this.config.SelfImitationBatch;
            if (this.selfImitation.Count < size)
            {
                return;
            }

            double lossSum = 0, usefulSum = 0;
            this.policy.train();
            for (int u = 0; u < this.config.SelfImitationUpdates; u++)
            {
                var (obs, feats, acts, rets) = this.selfImitation.Sample(this.selfImitationRandom, size);
                using var scope = torch.NewDisposeScope();
                var (logits, _, value) = this.policy.forward(this.ToInput(obs, size), this.ToFeatures(feats, size));
                var logProbs = logits.log_softmax(-1).gather(1, torch.tensor(acts, device: this.device).unsqueeze(-1)).squeeze(-1);
                var advantage = (torch.tensor(rets, device: this.device) - value).clamp_min(0);
                var policyLoss = -(logProbs * advantage.detach()).mean();
                var valueLoss = 0.5 * advantage.pow(2).mean();
                var loss = this.config.SelfImitationWeight * (policyLoss + 0.01 * valueLoss);
                this.optimizer.zero_grad();
                loss.backward();
                torch.nn.utils.clip_grad_norm_(this.trainedParameters, this.config.MaxGradientNorm);
                this.optimizer.step();
                lossSum += loss.item<float>();
                usefulSum += advantage.gt(0).to(torch.float32).mean().item<float>();
            }

            this.status.SelfImitationLoss = lossSum / this.config.SelfImitationUpdates;
            this.status.SelfImitationUseful = usefulSum / this.config.SelfImitationUpdates;
        }

        /// <summary>
        /// World model: measures how far ahead it predicts the cell right (at checkpoints).
        /// </summary>
        private void MeasureWorldModel()
        {
            if (this.worldModel == null || this.replay == null || this.profile == null || this.replay.Count < this.config.WorldModelStart)
            {
                return;
            }

            this.status.WorldModelAccuracy = WorldModelProbe.Accuracy(this.worldModel, this.replay, this.profile, this.profile.StateFeatures.Count, this.device, this.worldModelRandom);
        }

        /// <summary>
        /// Robustification runs: moves s if enough games from it finished, and folds the games into the status.
        /// </summary>
        private void UpdateRobustStatus()
        {
            if (this.robust == null)
            {
                return;
            }

            var r = this.robust;
            var rate = r.Adjust();
            if (rate != null)
            {
                this.status.RobustLastRate = rate;
            }

            var (games, successes) = r.TakeUpdateCounts();
            var route = this.robustRoute!;
            this.status.Robustify = true;
            this.status.RobustStart = r.Start;
            this.status.RouteCells = r.RouteCells;
            this.status.RobustDone = r.Done;
            this.status.RobustGamesLastUpdate = games;
            this.status.RobustSuccessesLastUpdate = successes;
            this.status.RobustByDistance = ReturnCurriculum.Buckets
                .Select((b, i) => (b.Name, Text: r.Attempts[i] == 0 ? "none yet" : $"{r.Successes[i]:N0} of {r.Attempts[i]:N0} ({r.Successes[i] / (double)r.Attempts[i]:P0})"))
                .ToDictionary(x => x.Name, x => x.Text);
            this.status.PowerOnGames = r.PowerOnGames;
            this.status.PowerOnSuccesses = r.PowerOnSuccesses;
            this.status.MeanPowerOnCells = r.PowerOnGames == 0 ? 0 : r.PowerOnHopsReached / (double)r.PowerOnGames;
            this.status.FurthestFromPowerOn = r.FurthestFromPowerOn;
            this.status.PowerOnStepsToTarget = r.PowerOnSuccesses == 0 ? 0 : r.PowerOnSuccessSteps / (double)r.PowerOnSuccesses;
            this.status.RouteStepsToTarget = route[^1].Steps;
            var parts = this.profile!.Cell!.Parts;
            this.status.HardHops = Enumerable.Range(0, r.RouteCells)
                .Where(i => r.Failures[i] > 0)
                .OrderByDescending(i => r.Failures[i])
                .Take(5)
                .Select(i => $"hop {i + 1}: {RouteFile.Describe(route[i], this.profile.Cell)}  | {r.Failures[i]:N0} failed on the way here ({r.Deaths[i]:N0} died)")
                .ToList();
        }

        /// <summary>
        /// The first two cell parts always (level and room, for Zelda), the others only when not 0 (what is owned).
        /// </summary>
        private static string DescribeCell(ArchiveCell cell, List<RamValue> parts)
            => string.Join(", ", parts.Select((p, i) => (p, i)).Where(x => x.i < cell.Values.Length && (x.i < 2 || cell.Values[x.i] != 0)).Select(x => $"{x.p.Name} {cell.Values[x.i]}")) +
               $"  | score {cell.Score:F1}, {cell.Steps:N0} steps in, chosen {cell.TimesChosen}, visited {cell.GamesVisited}, found {cell.CellsFound} new";

        private bool ShouldStop() => this.stopRequested || File.Exists(Path.Combine(this.runFolder, "stop"));

        private void CopyObservations(byte[] destination, float[] features)
        {
            for (int i = 0; i < this.environments.Length; i++)
            {
                this.environments[i].Observation.CopyTo(destination, i * NesEnvironment.ObservationLength);
                this.environments[i].Features.CopyTo(features, i * this.featureCount);
            }
        }

        private Tensor ToFeatures(float[] features, int count)
            => torch.tensor(features, [count, this.featureCount], device: this.device);

        /// <summary>
        /// Picks an action for each game from the policy, filling in the value guesses and the chosen actions' log-probabilities.
        /// </summary>
        private long[] Act(byte[] observations, float[] features, Span<float> curiosityValues, Span<float> progressValues, Span<float> logProbs)
        {
            using var scope = torch.NewDisposeScope();
            using var noGrad = torch.no_grad();

            int n = this.environments.Length;
            var input = this.ToInput(observations, n);
            var (logits, curiosityValue, progressValue) = this.policy.forward(input, this.ToFeatures(features, n));
            var logSoftmax = logits.log_softmax(-1);
            var chosen = torch.multinomial(logSoftmax.exp(), 1);
            var chosenLogProbs = logSoftmax.gather(1, chosen).squeeze(-1);

            curiosityValue.cpu().data<float>().CopyTo(curiosityValues);
            progressValue.cpu().data<float>().CopyTo(progressValues);
            chosenLogProbs.cpu().data<float>().CopyTo(logProbs);
            return chosen.squeeze(-1).cpu().data<long>().ToArray();
        }

        private Tensor ToInput(byte[] observations, int count)
            => torch.tensor(observations, [count, NesEnvironment.StackedFrames, NesEnvironment.Size, NesEnvironment.Size], device: this.device)
                .to(torch.float32).div_(255.0f);

        private readonly record struct LearnResult(double MeanCuriosity, double PredictorLoss, double PolicyLoss, double ValueLoss, double Entropy, double ClipFraction);

        private LearnResult Learn(byte[][] observations, float[][] features, long[] actions, float[] oldLogProbs, float[] values, float[] progressValues, float[] progressRewards, bool[] gameEnded, bool[] returning)
        {
            int n = this.environments.Length, steps = this.config.RolloutSteps, total = steps * n;
            using var scope = torch.NewDisposeScope();

            // The screens each action led to (newest frame of the next observation), normalized by what screens usually look like.
            var nextFrames = new byte[total * NesEnvironment.FramePixels];
            for (int t = 0; t < steps; t++)
            {
                for (int i = 0; i < n; i++)
                {
                    Buffer.BlockCopy(
                        observations[t + 1], i * NesEnvironment.ObservationLength + (NesEnvironment.StackedFrames - 1) * NesEnvironment.FramePixels,
                        nextFrames, (t * n + i) * NesEnvironment.FramePixels,
                        NesEnvironment.FramePixels);
                }
            }

            var mean = torch.tensor(this.observationStats.Mean.Select(m => (float)m).ToArray(), [1, 1, NesEnvironment.Size, NesEnvironment.Size], device: this.device);
            var std = torch.tensor(this.observationStats.Variance.Select(v => (float)Math.Sqrt(v + 1e-8)).ToArray(), [1, 1, NesEnvironment.Size, NesEnvironment.Size], device: this.device);
            var normalizedNext = torch.tensor(nextFrames, [total, 1, NesEnvironment.Size, NesEnvironment.Size], device: this.device)
                .to(torch.float32).sub_(mean).div_(std).clamp_(-5, 5);

            // Curiosity: how badly the predictor guesses the target's output for each new screen.
            var curiosityRewards = new float[total];
            using (torch.no_grad())
            {
                const int chunk = 2048;
                for (int start = 0; start < total; start += chunk)
                {
                    int length = Math.Min(chunk, total - start);
                    using var error = this.curiosity.forward(normalizedNext.narrow(0, start, length));
                    error.cpu().data<float>().CopyTo(curiosityRewards.AsSpan(start, length));
                }
            }

            double meanCuriosity = curiosityRewards.Average();

            // Walking to a goal earns no curiosity: the walk is rewarded by the goals alone, so it isn't drawn off the route.
            for (int k = 0; k < total; k++)
            {
                if (returning[k])
                {
                    curiosityRewards[k] = 0;
                }
            }

            // Scale curiosity by the spread of its discounted sum, so its size stays steady as the agent gets used to things.
            var discounted = new float[total];
            for (int t = 0; t < steps; t++)
            {
                for (int i = 0; i < n; i++)
                {
                    this.discountedCuriosity[i] = this.discountedCuriosity[i] * this.config.Gamma + curiosityRewards[t * n + i];
                    discounted[t * n + i] = (float)this.discountedCuriosity[i];
                }
            }

            this.rewardStats.Update(discounted, total);
            var rewardScale = (float)Math.Sqrt(this.rewardStats.Variance[0] + 1e-8);

            // Advantages (generalized advantage estimation), never cut off at the end of a game.
            var advantages = new float[total];
            var returns = new float[total];
            var lastAdvantage = new float[n];
            for (int t = steps - 1; t >= 0; t--)
            {
                for (int i = 0; i < n; i++)
                {
                    int k = t * n + i;
                    float reward = curiosityRewards[k] / rewardScale;
                    float delta = reward + (float)this.config.Gamma * values[(t + 1) * n + i] - values[k];
                    lastAdvantage[i] = delta + (float)(this.config.Gamma * this.config.GaeLambda) * lastAdvantage[i];
                    advantages[k] = lastAdvantage[i];
                    returns[k] = advantages[k] + values[k];
                }
            }

            // Progress advantages: counted per game, so a game's end cuts them off. Added to curiosity's, weighted.
            var progressReturns = new float[total];
            if (this.profile != null)
            {
                Array.Clear(lastAdvantage);
                float gamma = (float)this.config.ProgressGamma, lambda = (float)this.config.GaeLambda;
                for (int t = steps - 1; t >= 0; t--)
                {
                    for (int i = 0; i < n; i++)
                    {
                        int k = t * n + i;
                        float continues = gameEnded[k] ? 0f : 1f;
                        float delta = progressRewards[k] + gamma * progressValues[(t + 1) * n + i] * continues - progressValues[k];
                        lastAdvantage[i] = delta + gamma * lambda * continues * lastAdvantage[i];
                        progressReturns[k] = lastAdvantage[i] + progressValues[k];
                        advantages[k] = (float)(this.config.CuriosityCoefficient * advantages[k] + this.config.ProgressCoefficient * lastAdvantage[i]);
                    }
                }
            }

            float advantageMean = advantages.Average();
            float advantageStd = (float)Math.Sqrt(advantages.Select(a => (a - advantageMean) * (a - advantageMean)).Average() + 1e-8);
            for (int k = 0; k < total; k++)
            {
                advantages[k] = (advantages[k] - advantageMean) / advantageStd;
            }

            // Everything the update needs, on the GPU.
            var allObservations = new byte[total * NesEnvironment.ObservationLength];
            for (int t = 0; t < steps; t++)
            {
                Buffer.BlockCopy(observations[t], 0, allObservations, t * n * NesEnvironment.ObservationLength, n * NesEnvironment.ObservationLength);
            }

            var allFeatures = new float[total * this.featureCount];
            for (int t = 0; t < steps; t++)
            {
                features[t].CopyTo(allFeatures, t * n * this.featureCount);
            }

            var featureTensor = this.ToFeatures(allFeatures, total);
            var observationTensor = torch.tensor(allObservations, [total, NesEnvironment.StackedFrames, NesEnvironment.Size, NesEnvironment.Size], device: this.device);
            var actionTensor = torch.tensor(actions, device: this.device);
            var oldLogProbTensor = torch.tensor(oldLogProbs, device: this.device);
            var advantageTensor = torch.tensor(advantages, device: this.device);
            var returnTensor = torch.tensor(returns, device: this.device);
            var progressReturnTensor = torch.tensor(progressReturns, device: this.device);

            int minibatch = total / this.config.Minibatches;
            double policyLossSum = 0, valueLossSum = 0, entropySum = 0, predictorLossSum = 0, clipSum = 0;
            int batches = 0;

            this.policy.train();
            this.curiosity.train();
            for (int epoch = 0; epoch < this.config.Epochs; epoch++)
            {
                var order = torch.randperm(total, device: this.device);
                for (int start = 0; start + minibatch <= total; start += minibatch)
                {
                    using var batchScope = torch.NewDisposeScope();
                    var index = order.narrow(0, start, minibatch);

                    var input = observationTensor.index_select(0, index).to(torch.float32).div_(255.0f);
                    var (logits, value, progressValue) = this.policy.forward(input, featureTensor.index_select(0, index));
                    var logSoftmax = logits.log_softmax(-1);
                    var newLogProbs = logSoftmax.gather(1, actionTensor.index_select(0, index).unsqueeze(-1)).squeeze(-1);
                    var entropy = -(logSoftmax.exp() * logSoftmax).sum(-1).mean();

                    var ratio = (newLogProbs - oldLogProbTensor.index_select(0, index)).exp();
                    var advantage = advantageTensor.index_select(0, index);
                    var clipped = ratio.clamp(1 - this.config.ClipRange, 1 + this.config.ClipRange);
                    var policyLoss = -torch.minimum(ratio * advantage, clipped * advantage).mean();
                    var valueLoss = (value - returnTensor.index_select(0, index)).pow(2).mean();
                    if (this.profile != null)
                    {
                        valueLoss = valueLoss + (progressValue - progressReturnTensor.index_select(0, index)).pow(2).mean();
                    }

                    // The predictor learns from a share of the screens only, so it doesn't get used to them too fast.
                    var predictorError = this.curiosity.forward(normalizedNext.index_select(0, index));
                    var mask = (torch.rand(minibatch, device: this.device) < this.config.PredictorUpdateProportion).to(torch.float32);
                    var predictorLoss = (predictorError * mask).sum() / mask.sum().clamp_min(1.0);

                    var loss = policyLoss + this.config.ValueCoefficient * valueLoss - this.config.EntropyCoefficient * entropy + predictorLoss;

                    this.optimizer.zero_grad();
                    loss.backward();
                    torch.nn.utils.clip_grad_norm_(this.trainedParameters, this.config.MaxGradientNorm);
                    this.optimizer.step();

                    policyLossSum += policyLoss.item<float>();
                    valueLossSum += valueLoss.item<float>();
                    entropySum += entropy.item<float>();
                    predictorLossSum += predictorLoss.item<float>();
                    clipSum += ((ratio - 1).abs() > this.config.ClipRange).to(torch.float32).mean().item<float>();
                    batches++;
                }
            }

            // Learn what screens look like from this rollout, for the next one's normalization.
            this.observationStats.Update(ToFloats(nextFrames), total);

            return new LearnResult(meanCuriosity, predictorLossSum / batches, policyLossSum / batches, valueLossSum / batches, entropySum / batches, clipSum / batches);
        }

        /// <summary>
        /// Plays at random for a while to learn what screens usually look like, so the curiosity networks see normalized input from the start.
        /// </summary>
        private void InitializeObservationStats()
        {
            int n = this.environments.Length;
            var random = new Random(this.config.Seed);
            var frames = new byte[n * NesEnvironment.FramePixels];
            Console.WriteLine($"Playing {this.config.ObservationNormalizationSteps} random steps per game to measure screens...");

            for (int step = 0; step < this.config.ObservationNormalizationSteps && !this.ShouldStop(); step++)
            {
                var chosen = Enumerable.Range(0, n).Select(_ => random.Next(NesEnvironment.Actions.Length)).ToArray();
                Parallel.For(0, n, this.ParallelOptions, i =>
                {
                    this.environments[i].Step(chosen[i]);
                    this.environments[i].LatestFrame.CopyTo(frames.AsSpan(i * NesEnvironment.FramePixels));
                    this.distinctScreens.TryAdd(this.environments[i].CoarseKey(), 0);
                });

                this.observationStats.Update(ToFloats(frames), n);
            }

            this.status.TotalFrames += this.environments.Sum(e => e.FramesRun);
        }

        private static float[] ToFloats(byte[] bytes)
        {
            var floats = new float[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                floats[i] = bytes[i];
            }

            return floats;
        }

        private void WriteSnapshot()
        {
            var path = Path.Combine(this.runFolder, "snapshot.png");
            var screens = this.environments.Take(4).Select(e => (byte[])e.Screen.Clone()).ToList();
            PngWriter.WriteScreens(path, screens, 2);
            this.status.Snapshot = path;
        }

        /// <summary>
        /// Writes frontier.png: the screens of the eight cells most likely to be chosen next, made by loading each one's
        /// state into a spare console and running a frame.
        /// </summary>
        private void WriteFrontier()
        {
            if (this.archive == null || this.archive.Count == 0)
            {
                return;
            }

            var machine = new MICE.Nintendo.Hosting.NESMachine();
            machine.LoadRom(this.rom);
            var screens = new List<byte[]>();
            foreach (var cell in this.archive.Snapshot().Take(8))
            {
                machine.LoadState(cell.State);
                machine.RunFrame();
                screens.Add((byte[])machine.Screen.Clone());
            }

            var path = Path.Combine(this.runFolder, "frontier.png");
            PngWriter.WriteScreens(path, screens, 4);
            this.status.Frontier = path;
        }

        /// <summary>
        /// Robustification runs: writes hard-hops.png, the screens of the route cells most games fail to reach (up to
        /// eight, most failures first), each from the cell's save state.
        /// </summary>
        private void WriteHardHops()
        {
            if (this.robust == null)
            {
                return;
            }

            var hard = Enumerable.Range(0, this.robust.RouteCells).Where(i => this.robust.Failures[i] > 0)
                .OrderByDescending(i => this.robust.Failures[i]).Take(8).ToList();
            if (hard.Count == 0)
            {
                return;
            }

            var machine = new MICE.Nintendo.Hosting.NESMachine();
            machine.LoadRom(this.rom);
            var screens = new List<byte[]>();
            foreach (var i in hard)
            {
                machine.LoadState(this.robustRoute![i].State);
                machine.RunFrame();
                screens.Add((byte[])machine.Screen.Clone());
            }

            var path = Path.Combine(this.runFolder, "hard-hops.png");
            PngWriter.WriteScreens(path, screens, 4);
            this.status.HardHopsPicture = path;
        }

        private void AppendMetrics()
        {
            var path = Path.Combine(this.runFolder, "metrics.csv");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, "utc,update,total_steps,total_frames,fps,distinct_screens,new_screens,mean_curiosity,predictor_loss,policy_loss,value_loss,entropy,clip_fraction" +
                    (this.curriculum == null ? "" : ",archive_cells,return_hops,returns,return_successes,returning_share,power_on_returns,power_on_successes,best_power_on_hops") +
                    (this.robust == null ? "" : ",robust_start,route_cells,games,games_reached_target,power_on_games,power_on_successes,furthest_from_power_on") + Environment.NewLine);
            }

            var s = this.status;
            var line = string.Join(",",
                s.UpdatedUtc.ToString("o", CultureInfo.InvariantCulture), s.Updates, s.TotalSteps, s.TotalFrames,
                s.FramesPerSecond.ToString("F1", CultureInfo.InvariantCulture), s.DistinctScreens, s.NewScreensLastUpdate,
                s.MeanCuriosity.ToString("G6", CultureInfo.InvariantCulture), s.PredictorLoss.ToString("G6", CultureInfo.InvariantCulture),
                s.PolicyLoss.ToString("G6", CultureInfo.InvariantCulture), s.ValueLoss.ToString("G6", CultureInfo.InvariantCulture),
                s.Entropy.ToString("F4", CultureInfo.InvariantCulture), s.ClipFraction.ToString("F4", CultureInfo.InvariantCulture));
            if (this.curriculum != null)
            {
                line += "," + string.Join(",",
                    s.ArchiveCells, s.ReturnHops, s.ReturnsLastUpdate, s.ReturnSuccessesLastUpdate,
                    s.ReturningShare.ToString("F4", CultureInfo.InvariantCulture), s.PowerOnReturns, s.PowerOnReturnSuccesses, s.BestPowerOnHops);
            }

            if (this.robust != null)
            {
                line += "," + string.Join(",",
                    s.RobustStart, s.RouteCells, s.RobustGamesLastUpdate, s.RobustSuccessesLastUpdate, s.PowerOnGames, s.PowerOnSuccesses, s.FurthestFromPowerOn);
            }

            File.AppendAllText(path, line + Environment.NewLine);
        }

        private sealed class CheckpointState
        {
            public long Updates { get; set; }

            public long TotalSteps { get; set; }

            public long TotalFrames { get; set; }

            public long EpisodesFinished { get; set; }

            public double TrainingHours { get; set; }

            public DateTime StartedUtc { get; set; }

            public double[] ObservationMean { get; set; } = [];

            public double[] ObservationVariance { get; set; } = [];

            public double ObservationCount { get; set; }

            public double RewardMean { get; set; }

            public double RewardVariance { get; set; }

            public double RewardCount { get; set; }

            public double[] DiscountedCuriosity { get; set; } = [];

            public double BestGameProgress { get; set; }

            public Dictionary<string, int> BestProgress { get; set; } = [];

            /// <summary>Goal-conditioned runs: the return distance and counts (null in other runs).</summary>
            public ReturnCurriculumState? Returns { get; set; }

            /// <summary>Robustification runs: the backward curriculum's s and counts (null in other runs).</summary>
            public RobustCurriculumState? Robust { get; set; }
        }

        /// <summary>
        /// Saves into checkpoint.tmp and then swaps it in, so a crash mid-save leaves the previous checkpoint whole.
        /// The games themselves aren't saved: a resumed run starts them again from power-on.
        /// </summary>
        private void SaveCheckpoint()
        {
            var final = Path.Combine(this.runFolder, CheckpointFolder);
            var temp = final + ".tmp";
            var previous = final + ".previous";
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, true);
            }

            Directory.CreateDirectory(temp);
            this.policy.save(Path.Combine(temp, "policy.bin"));
            this.curiosity.save(Path.Combine(temp, "curiosity.bin"));
            this.optimizer.save_state_dict(Path.Combine(temp, "optimizer.bin"));

            var state = new CheckpointState
            {
                Updates = this.status.Updates,
                TotalSteps = this.status.TotalSteps,
                TotalFrames = this.status.TotalFrames,
                EpisodesFinished = this.status.EpisodesFinished,
                TrainingHours = this.status.TrainingHours,
                StartedUtc = this.status.StartedUtc,
                ObservationMean = this.observationStats.Mean,
                ObservationVariance = this.observationStats.Variance,
                ObservationCount = this.observationStats.Count,
                RewardMean = this.rewardStats.Mean[0],
                RewardVariance = this.rewardStats.Variance[0],
                RewardCount = this.rewardStats.Count,
                DiscountedCuriosity = this.discountedCuriosity,
                BestGameProgress = this.status.BestGameProgress,
                BestProgress = this.status.BestProgress,
                Returns = this.curriculum == null ? null : ReturnCurriculumState.From(this.curriculum),
                Robust = this.robust == null ? null : RobustCurriculumState.From(this.robust),
            };
            File.WriteAllText(Path.Combine(temp, "state.json"), JsonSerializer.Serialize(state, TrainingConfig.JsonOptions));

            using (var writer = new BinaryWriter(File.Create(Path.Combine(temp, "screens.bin"))))
            {
                foreach (var key in this.distinctScreens.Keys)
                {
                    writer.Write(key);
                }
            }

            this.archive?.Save(temp);
            this.visitCounts.Save(Path.Combine(temp, "visits.bin"));
            this.WriteFrontier();
            this.WriteHardHops();
            this.worldModel?.save(Path.Combine(temp, WorldModelFile));
            this.MeasureWorldModel();

            if (Directory.Exists(previous))
            {
                Directory.Delete(previous, true);
            }

            if (Directory.Exists(final))
            {
                Retry.FileOperation(() => Directory.Move(final, previous));
            }

            Retry.FileOperation(() => Directory.Move(temp, final));
            this.status.LastCheckpoint = final;
        }

        private bool TryLoadCheckpoint()
        {
            var folder = Path.Combine(this.runFolder, CheckpointFolder);
            if (!File.Exists(Path.Combine(folder, "state.json")))
            {
                return false;
            }

            // TorchSharp's Adam makes its per-parameter state on the first step, and can't load into a state it hasn't
            // made yet. A step with all-zero gradients makes it without moving any weight; the load then replaces it.
            using (var scope = torch.NewDisposeScope())
            {
                this.optimizer.zero_grad();
                var zero = this.trainedParameters.Select(p => p.sum()).Aggregate((a, b) => a + b) * 0;
                zero.backward();
                this.optimizer.step();
            }

            this.optimizer.load_state_dict(Path.Combine(folder, "optimizer.bin"));

            var state = JsonSerializer.Deserialize<CheckpointState>(File.ReadAllText(Path.Combine(folder, "state.json")), TrainingConfig.JsonOptions)!;
            this.status.Updates = state.Updates;
            this.status.TotalSteps = state.TotalSteps;
            this.status.TotalFrames = state.TotalFrames;
            this.status.EpisodesFinished = state.EpisodesFinished;
            this.status.StartedUtc = state.StartedUtc;
            this.status.BestGameProgress = state.BestGameProgress;
            this.status.BestProgress = state.BestProgress ?? [];
            this.previousTrainingHours = state.TrainingHours;
            this.observationStats.Mean = state.ObservationMean;
            this.observationStats.Variance = state.ObservationVariance;
            this.observationStats.Count = state.ObservationCount;
            this.rewardStats.Mean[0] = state.RewardMean;
            this.rewardStats.Variance[0] = state.RewardVariance;
            this.rewardStats.Count = state.RewardCount;
            Array.Copy(state.DiscountedCuriosity, this.discountedCuriosity, Math.Min(state.DiscountedCuriosity.Length, this.discountedCuriosity.Length));

            using (var reader = new BinaryReader(File.OpenRead(Path.Combine(folder, "screens.bin"))))
            {
                while (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    this.distinctScreens.TryAdd(reader.ReadUInt64(), 0);
                }
            }

            this.status.LastCheckpoint = folder;
            Console.WriteLine($"Resumed from update {state.Updates} ({state.TotalSteps:N0} steps).");
            return true;
        }

        private static string ActionName(int action)
        {
            var buttons = NesEnvironment.Actions[action];
            return buttons == 0 ? "None" : buttons.ToString().Replace(", ", "+");
        }

        public void Dispose()
        {
            this.optimizer.Dispose();
            this.policy.Dispose();
            this.curiosity.Dispose();
            this.worldModelOptimizer?.Dispose();
            this.worldModel?.Dispose();
        }
    }
}
