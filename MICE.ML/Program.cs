using System.Globalization;
using MICE.ML;

// MICE.ML: teaches an agent to play a NES game from the screen alone, rewarded only for finding things it hasn't seen.
//
//   MICE.ML train --rom <file.nes> [--profile <game.json>] [--goals] [--self-imitation] [--tiles] [--sprites] [--world-model] [--run <folder>] [--envs N] [--threads N] [--max-steps N] [--device cuda|cpu]
//   MICE.ML probe --rom <file.nes> --profile <game.json> [--machines N] [--steps N] [--out <folder>]
//   MICE.ML status [--run <folder>]
//   MICE.ML stop [--run <folder>]
//   MICE.ML record [--run <folder>] [--games N] [--seconds N] [--from-archive 0..1] [--out <file.mp4>] [--ffmpeg <path>]
//   MICE.ML rekey [--run <folder>]   (after a change to the cell definition; the run must be stopped)
//   MICE.ML robustify --from <goal run> --run <new run> [--target "Part=value,..."] [--envs N] [--threads N] [--max-steps N] [--no-train]
//   MICE.ML play [--run <robust run>] [--games N]
//   MICE.ML dream [--run <world-model run>] [--games N] [--steps N]
//
// A run folder defaults to runs\<ROM file name> under the current folder; status and stop default to the run updated last.
// Starting train on a folder that already has a run resumes it with the settings it was started with.

var command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
var options = ParseOptions(args.Skip(1).ToArray());

return command switch
{
    "train" => Train(options),
    "status" => Status(options),
    "stop" => Stop(options),
    "probe" => Probe(options),
    "record" => Record(options),
    "rekey" => Rekey(options),
    "robustify" => Robustify(options),
    "play" => Play(options),
    "dream" => Dream(options),
    _ => Help(),
};

static int Dream(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    int games = int.Parse(options.GetValueOrDefault("games", "6"), CultureInfo.InvariantCulture);
    int steps = int.Parse(options.GetValueOrDefault("steps", "48"), CultureInfo.InvariantCulture);
    Console.WriteLine(Dreamer.Dream(run, games, steps));
    return 0;
}

static int Robustify(Dictionary<string, string> options)
{
    if (!options.TryGetValue("from", out var from) || !options.TryGetValue("run", out var run))
    {
        Console.Error.WriteLine("robustify needs --from <goal run> and --run <new run folder>.");
        return 2;
    }

    from = Path.GetFullPath(from);
    run = Path.GetFullPath(run);
    if (File.Exists(Path.Combine(run, "config.json")))
    {
        Console.Error.WriteLine($"{run} already has a run; resume it with: MICE.ML train --run \"{run}\"");
        return 2;
    }

    var config = TrainingConfig.Load(Path.Combine(from, "config.json"));
    var profile = string.IsNullOrWhiteSpace(config.GameProfilePath) ? null : GameProfile.Load(config.GameProfilePath);
    if (!config.GoalConditioned || profile?.Cell == null || !NesEnvironment.UsesGoals(profile, config))
    {
        Console.Error.WriteLine($"{from} isn't a goal-conditioned run (train --goals); its policy can't follow a route.");
        return 2;
    }

    var checkpoint = Path.Combine(from, "checkpoint");
    var archive = new CellArchive(config.MaxArchiveCells);
    archive.Load(checkpoint);
    var target = RouteFile.PickTarget(archive, profile.Cell, options.GetValueOrDefault("target"));
    if (target == null)
    {
        Console.Error.WriteLine("No archived cell matches the target.");
        return 2;
    }

    var route = archive.Route(target.Key);
    if (route.Any(c => c.Ram.Length == 0))
    {
        Console.Error.WriteLine("The route has cells without RAM (an archive from before goal-conditioned runs); it can't be followed.");
        return 2;
    }

    // The new run: the goal run's settings, robustifying, no curiosity, a little less randomness.
    config.Mode = RunMode.Robustify;
    config.CuriosityCoefficient = 0;
    config.EntropyCoefficient = 0.005;
    config.MaxTotalSteps = 0;
    if (options.TryGetValue("envs", out var envs)) config.Environments = int.Parse(envs, CultureInfo.InvariantCulture);
    if (options.TryGetValue("threads", out var threads)) config.EmulatorThreads = int.Parse(threads, CultureInfo.InvariantCulture);

    Directory.CreateDirectory(run);
    RouteFile.Save(run, route, profile.Cell);
    File.Copy(Path.Combine(checkpoint, "policy.bin"), Path.Combine(run, Trainer.InitialPolicyFile));
    config.Save(Path.Combine(run, "config.json"));

    Console.WriteLine($"Robustifying a {route.Count}-cell route from {from} ({target.Steps:N0} steps in on the archive's route):");
    for (int i = 0; i < route.Count; i++)
    {
        Console.WriteLine($"  {i + 1,3}. {RouteFile.Describe(route[i], profile.Cell)}  ({route[i].Steps:N0} steps in)");
    }

    if (options.ContainsKey("no-train"))
    {
        Console.WriteLine($"Start it with: MICE.ML train --run \"{run}\"");
        return 0;
    }

    var trainOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["run"] = run };
    if (options.TryGetValue("max-steps", out var maxSteps)) trainOptions["max-steps"] = maxSteps;
    return Train(trainOptions);
}

static int Play(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    int games = int.Parse(options.GetValueOrDefault("games", "16"), CultureInfo.InvariantCulture);
    Console.WriteLine(Player.Play(run, games));
    return 0;
}

static int Rekey(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    var status = TrainingStatus.Load(Path.Combine(run, "status.json"));
    if (status?.State == "running" && DateTime.UtcNow - status.UpdatedUtc < TimeSpan.FromMinutes(10))
    {
        Console.Error.WriteLine($"The run in {run} is still running; stop it first (MICE.ML stop --run \"{run}\").");
        return 2;
    }

    var config = TrainingConfig.Load(Path.Combine(run, "config.json"));
    var profile = string.IsNullOrWhiteSpace(config.GameProfilePath) ? null : GameProfile.Load(config.GameProfilePath);
    if (profile?.Cell == null)
    {
        Console.Error.WriteLine("The run's game profile has no cell definition.");
        return 2;
    }

    var checkpoint = Path.Combine(run, "checkpoint");
    var archive = new CellArchive(config.MaxArchiveCells);
    archive.Load(checkpoint);
    if (archive.Count == 0)
    {
        Console.Error.WriteLine($"{checkpoint} has no archive.");
        return 2;
    }

    if (archive.Fingerprint == profile.Cell.Fingerprint())
    {
        Console.WriteLine("The archive already matches the profile's cell definition; nothing to do.");
        return 0;
    }

    Console.WriteLine(archive.Rekey(profile.Cell, checkpoint));
    return 0;
}

static int Record(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    int games = int.Parse(options.GetValueOrDefault("games", "4"), CultureInfo.InvariantCulture);
    double seconds = double.Parse(options.GetValueOrDefault("seconds", "30"), CultureInfo.InvariantCulture);
    double fromArchive = double.Parse(options.GetValueOrDefault("from-archive", "1"), CultureInfo.InvariantCulture);
    var output = Path.GetFullPath(options.GetValueOrDefault("out", Path.Combine(run, "video.mp4")));
    var ffmpeg = options.GetValueOrDefault("ffmpeg", "ffmpeg");
    Console.WriteLine(Recorder.Record(run, output, games, seconds, ffmpeg, fromArchive));
    return 0;
}

static int Train(Dictionary<string, string> options)
{
    string? rom = options.GetValueOrDefault("rom");
    string? run = options.GetValueOrDefault("run");
    if (run == null && rom == null)
    {
        Console.Error.WriteLine("train needs --rom (and optionally --run).");
        return 2;
    }

    run ??= Path.Combine("runs", SafeName(Path.GetFileNameWithoutExtension(rom!)));
    run = Path.GetFullPath(run);
    var configPath = Path.Combine(run, "config.json");

    TrainingConfig config;
    if (File.Exists(configPath))
    {
        config = TrainingConfig.Load(configPath);
        Console.WriteLine($"Resuming the run in {run} with its saved settings.");
    }
    else
    {
        if (rom == null)
        {
            Console.Error.WriteLine($"{run} has no run yet; give --rom to start one.");
            return 2;
        }

        config = new TrainingConfig { RomPath = Path.GetFullPath(rom) };
        if (options.TryGetValue("envs", out var envs)) config.Environments = int.Parse(envs, CultureInfo.InvariantCulture);
        if (options.TryGetValue("threads", out var threads)) config.EmulatorThreads = int.Parse(threads, CultureInfo.InvariantCulture);
        if (options.TryGetValue("device", out var device)) config.Device = device;
        if (options.TryGetValue("seed", out var seed)) config.Seed = int.Parse(seed, CultureInfo.InvariantCulture);
        if (options.TryGetValue("profile", out var profile)) config.GameProfilePath = Path.GetFullPath(profile);
        if (options.ContainsKey("goals"))
        {
            config.GoalConditioned = true;
            config.EntryShaping = 0.5;
        }

        if (options.ContainsKey("tiles")) { config.TileMap = true; config.TilePalettes = true; }
        if (options.ContainsKey("sprites")) config.Sprites = true;
        if (options.ContainsKey("self-imitation")) config.SelfImitation = true;
        if (options.ContainsKey("world-model")) config.WorldModel = true;
        Directory.CreateDirectory(run);
        config.Save(configPath);
        Console.WriteLine($"Starting a new run in {run}.");
    }

    // The step limit may be changed on each start (it says when this session ends, not how the run learns).
    if (options.TryGetValue("max-steps", out var maxSteps)) config.MaxTotalSteps = long.Parse(maxSteps, CultureInfo.InvariantCulture);

    if (!File.Exists(config.RomPath))
    {
        Console.Error.WriteLine($"ROM not found: {config.RomPath}");
        return 2;
    }

    Console.WriteLine($"{config.Environments} games, {config.ResolvedEmulatorThreads} emulator threads, device {config.Device}. Create {Path.Combine(run, "stop")} or press Ctrl+C to save and stop.");

    using var trainer = new Trainer(config, run);
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        Console.WriteLine("Stopping after this step...");
        trainer.RequestStop();
    };

    try
    {
        trainer.Run();
        return 0;
    }
    catch (Exception exception)
    {
        trainer.MarkFailed(exception);
        Console.Error.WriteLine(exception);
        return 1;
    }
}

static int Status(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    var status = TrainingStatus.Load(Path.Combine(run, "status.json"));
    if (status == null)
    {
        Console.Error.WriteLine($"{run} has no status yet.");
        return 2;
    }

    var age = DateTime.UtcNow - status.UpdatedUtc;
    Console.WriteLine($"Run:              {run}");
    Console.WriteLine($"State:            {status.State} (last update {age.TotalMinutes:F1} min ago)");
    Console.WriteLine($"Game:             {Path.GetFileName(status.RomPath)}");
    Console.WriteLine($"Training time:    {status.TrainingHours:F2} h  ({status.Updates:N0} updates, {status.TotalSteps:N0} steps)");
    Console.WriteLine($"Play time:        {status.PlayHours:F1} h of NES play ({status.TotalFrames:N0} frames, {status.FramesPerSecond:F0} fps now)");
    Console.WriteLine($"Games finished:   {status.EpisodesFinished:N0} ({status.GamesEndedByRuleThisSession:N0} ended early by the profile, e.g. deaths, since this session started)");
    Console.WriteLine($"Distinct screens: {status.DistinctScreens:N0} (+{status.NewScreensLastUpdate} last update)");
    Console.WriteLine($"Curiosity:        {status.MeanCuriosity:G4}  predictor loss {status.PredictorLoss:G4}");
    Console.WriteLine($"Policy:           entropy {status.Entropy:F3}  policy loss {status.PolicyLoss:G4}  value loss {status.ValueLoss:G4}  clipped {status.ClipFraction:P1}");
    Console.WriteLine($"Top actions:      {string.Join(", ", status.ActionShare.OrderByDescending(a => a.Value).Take(5).Select(a => $"{a.Key} {a.Value:P0}"))}");
    if (status.GameProfile != null)
    {
        Console.WriteLine($"Game progress:    {status.GameProfile}: {status.ProgressLastUpdate:F1} last update, {status.MeanGameProgress:F2} per finished game, best game {status.BestGameProgress:F2}");
        foreach (var (name, best) in status.BestProgress)
        {
            var now = status.CurrentBestProgress.GetValueOrDefault(name);
            Console.WriteLine($"  {name,-38} best {best,4}   now {now,4}");
        }
    }
    if (status.ArchiveCells > 0)
    {
        Console.WriteLine($"Archive:          {status.ArchiveCells:N0} cells (+{status.NewCellsLastUpdate} last update), {status.ArchiveStartsLastUpdate} games started from cells last update, {status.PreferredSwaps:N0} start states swapped for healthier ones this session");
        Console.WriteLine($"  per part:       {string.Join(", ", status.CellsByFirstPart.Select(c => $"{c.Key}: {c.Value}"))}");
        Console.WriteLine("  next to explore from:");
        foreach (var cell in status.FrontierCells)
        {
            Console.WriteLine($"    {cell}");
        }

        Console.WriteLine("  most progress:");
        foreach (var cell in status.BestCells)
        {
            Console.WriteLine($"    {cell}");
        }

        Console.WriteLine($"Frontier:         {status.Frontier}");
    }

    if (status.SelfImitation)
    {
        Console.WriteLine($"Self-imitation:   {status.SelfImitationWalks:N0} successful walks kept ({status.SelfImitationSteps:N0} steps held), loss {status.SelfImitationLoss:G4}, {status.SelfImitationUseful:P0} of sampled steps still beat the value");
    }

    if (status.WorldModel)
    {
        Console.WriteLine($"World model:      {status.ReplaySteps:N0} steps remembered, {status.WorldModelTrainingSteps:N0} training steps this session" +
            (status.WorldModelLosses == null ? " (training starts once enough play is remembered)" : $", loss {status.WorldModelLoss:G4} ({status.WorldModelLosses})"));
        if (status.WorldModelAccuracy.Count > 0)
        {
            Console.WriteLine($"  cell right:     {string.Join(", ", status.WorldModelAccuracy.Select(a => $"{a.Key}: {a.Value}"))}");
        }
    }

    if (status.Robustify)
    {
        var start = status.RobustStart < 0 ? "power-on" : $"cell {status.RobustStart + 1}";
        Console.WriteLine($"Robustify:        start {start} of {status.RouteCells} route cells ({(status.RobustLastRate is double rate ? $"last judged at {rate:P0} reaching the target" : "not judged yet")}){(status.RobustDone ? ", DONE: power-on games reach the target" : "")}");
        Console.WriteLine($"  last update:    {status.RobustSuccessesLastUpdate} of {status.RobustGamesLastUpdate} finished games reached the target");
        Console.WriteLine($"  by hops to go:  {string.Join(", ", status.RobustByDistance.Select(r => $"{r.Key}: {r.Value}"))}");
        Console.WriteLine($"  from power-on:  {status.PowerOnSuccesses:N0} of {status.PowerOnGames:N0} reached the target, {status.MeanPowerOnCells:F1} cells on average, furthest {status.FurthestFromPowerOn}");
        Console.WriteLine($"  steps:          {status.PowerOnStepsToTarget:N0} from power-on to the target (successful games), {status.RouteStepsToTarget:N0} on the archive's route");
        if (status.HardHops.Count > 0)
        {
            Console.WriteLine("  hard hops:");
            foreach (var hop in status.HardHops)
            {
                Console.WriteLine($"    {hop}");
            }

            Console.WriteLine($"  hard-hop screens: {status.HardHopsPicture}");
        }
    }

    if (status.GoalConditioned)
    {
        Console.WriteLine($"Returns:          d = {status.ReturnHops} hops ({(status.LastCurriculumRate is double rate ? $"last judged at {rate:P0} success" : "not judged yet")}), {status.ReturnSuccessesLastUpdate} of {status.ReturnsLastUpdate} reached their target last update, {status.ReturningShare:P0} of steps spent walking");
        Console.WriteLine($"  by distance:    {string.Join(", ", status.ReturnsByDistance.Select(r => $"{r.Key} hops: {r.Value}"))}");
        if (status.WalkFailures.Values.Sum() > 0)
        {
            long all = status.WalkFailures.Values.Sum();
            Console.WriteLine($"  failures:       {string.Join(", ", status.WalkFailures.Select(f => $"{f.Key} {f.Value:N0} ({f.Value / (double)all:P0})"))}  (this session)");
            if (status.BetweenCellStates.Count > 0)
            {
                Console.WriteLine($"  between cells:  {string.Join(", ", status.BetweenCellStates.Select(s => $"[{s.Key}] {s.Value:N0}"))}");
            }
        }

        Console.WriteLine($"  from power-on:  {status.PowerOnReturnSuccesses:N0} of {status.PowerOnReturns:N0} reached their target, most hops walked {status.BestPowerOnHops}");
        Console.WriteLine($"  steps per hop:  {status.StepsPerHop:F1} walking, {status.ArchiveStepsPerHop:F1} on the archive's routes");
    }

    Console.WriteLine($"Snapshot:         {status.Snapshot}");
    Console.WriteLine($"Checkpoint:       {status.LastCheckpoint}");
    if (status.Error != null)
    {
        Console.WriteLine($"Error:            {status.Error}");
    }

    return 0;
}

static int Stop(Dictionary<string, string> options)
{
    var run = FindRun(options);
    if (run == null)
    {
        Console.Error.WriteLine("No run found.");
        return 2;
    }

    File.WriteAllText(Path.Combine(run, "stop"), "");
    Console.WriteLine($"Asked the run in {run} to save and stop.");
    return 0;
}

static int Probe(Dictionary<string, string> options)
{
    if (!options.TryGetValue("rom", out var rom) || !options.TryGetValue("profile", out var profilePath))
    {
        Console.Error.WriteLine("probe needs --rom and --profile.");
        return 2;
    }

    int machines = int.Parse(options.GetValueOrDefault("machines", "12"), CultureInfo.InvariantCulture);
    int steps = int.Parse(options.GetValueOrDefault("steps", "5000"), CultureInfo.InvariantCulture);
    var output = Path.GetFullPath(options.GetValueOrDefault("out", Path.Combine("runs", "probe")));
    Directory.CreateDirectory(output);

    var profile = GameProfile.Load(profilePath);
    var report = ProgressProbe.Run(File.ReadAllBytes(rom), profile, machines, steps, output);
    Console.WriteLine(report);
    return 0;
}

static int Help()
{
    Console.WriteLine("MICE.ML train --rom <file.nes> [--profile <game.json>] [--goals] [--self-imitation] [--tiles] [--sprites] [--world-model] [--run <folder>] [--envs N] [--threads N] [--max-steps N] [--device cuda|cpu] [--seed N]");
    Console.WriteLine("MICE.ML probe --rom <file.nes> --profile <game.json> [--machines N] [--steps N] [--out <folder>]");
    Console.WriteLine("MICE.ML status [--run <folder>]");
    Console.WriteLine("MICE.ML stop [--run <folder>]");
    Console.WriteLine("MICE.ML record [--run <folder>] [--games N] [--seconds N] [--from-archive 0..1] [--out <file.mp4>] [--ffmpeg <path>]");
    Console.WriteLine("MICE.ML rekey [--run <folder>]");
    Console.WriteLine("MICE.ML robustify --from <goal run> --run <new run> [--target \"Part=value,...\"] [--envs N] [--threads N] [--max-steps N] [--no-train]");
    Console.WriteLine("MICE.ML play [--run <robust run>] [--games N]");
    Console.WriteLine("MICE.ML dream [--run <world-model run>] [--games N] [--steps N]");
    return 2;
}

static string? FindRun(Dictionary<string, string> options)
{
    if (options.TryGetValue("run", out var run))
    {
        return Path.GetFullPath(run);
    }

    if (!Directory.Exists("runs"))
    {
        return null;
    }

    return Directory.GetDirectories("runs")
        .Where(d => File.Exists(Path.Combine(d, "status.json")))
        .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "status.json")))
        .Select(Path.GetFullPath)
        .FirstOrDefault();
}

static Dictionary<string, string> ParseOptions(string[] arguments)
{
    var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < arguments.Length; i++)
    {
        if (arguments[i].StartsWith("--", StringComparison.Ordinal))
        {
            var name = arguments[i][2..];
            options[name] = i + 1 < arguments.Length && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal) ? arguments[++i] : "true";
        }
    }

    return options;
}

static string SafeName(string name)
    => string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-').Replace("--", "-");
