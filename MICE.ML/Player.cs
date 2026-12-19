using System.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace MICE.ML
{
    /// <summary>
    /// Tests a robustification run's agent without training it: every game starts from power-on (no save states, sticky
    /// actions on) and walks the run's route with the latest policy, once. Reports how far each game got.
    /// </summary>
    public static class Player
    {
        public static string Play(string runFolder, int games)
        {
            var config = TrainingConfig.Load(Path.Combine(runFolder, "config.json"));
            if (config.Mode != RunMode.Robustify)
            {
                throw new InvalidOperationException($"{runFolder} isn't a robustification run.");
            }

            config.PowerOnChance = 1;
            var profile = GameProfile.Load(config.GameProfilePath);
            var route = RouteFile.Load(runFolder);
            var evaluation = new RobustCurriculum(config, route.Count);

            // A copy of the policy, so the run can replace its checkpoint while this one plays.
            var source = Path.Combine(runFolder, "checkpoint", "policy.bin");
            if (!File.Exists(source))
            {
                source = Path.Combine(runFolder, Trainer.InitialPolicyFile);
            }

            var policyFile = Path.Combine(Path.GetTempPath(), "mice-ml-play-" + Guid.NewGuid().ToString("N") + ".bin");
            File.Copy(source, policyFile);
            try
            {
                var device = torch.device(torch.cuda.is_available() ? "cuda" : "cpu");
                int featureCount = NesEnvironment.FeatureCount(profile, config);
                using var policy = new PolicyNetwork(NesEnvironment.Actions.Length, featureCount - NesEnvironment.TileCount(config), NesEnvironment.TileCount(config));
                policy.load(policyFile);
                policy.to(device);
                policy.eval();

                var rom = File.ReadAllBytes(config.RomPath);
                var environments = Enumerable.Range(0, games)
                    .Select(i => new NesEnvironment(rom, config, 9100 + i, profile, null, null, null, route, evaluation))
                    .ToArray();
                var results = new (bool Reached, int Cells, long Steps, bool Died)?[games];
                var observations = new byte[games * NesEnvironment.ObservationLength];
                var features = new float[games * featureCount];

                while (results.Any(r => r == null))
                {
                    for (int i = 0; i < games; i++)
                    {
                        environments[i].Observation.CopyTo(observations, i * NesEnvironment.ObservationLength);
                        environments[i].Features.CopyTo(features, i * featureCount);
                    }

                    long[] chosen;
                    using (var scope = torch.NewDisposeScope())
                    using (torch.no_grad())
                    {
                        var input = torch.tensor(observations, [games, NesEnvironment.StackedFrames, NesEnvironment.Size, NesEnvironment.Size], device: device)
                            .to(torch.float32).div_(255.0f);
                        var state = torch.tensor(features, [games, featureCount], device: device);
                        var (logits, _, _) = policy.forward(input, state);
                        chosen = torch.multinomial(logits.softmax(-1), 1).squeeze(-1).cpu().data<long>().ToArray();
                    }

                    Parallel.For(0, games, i =>
                    {
                        if (results[i] == null && environments[i].Step((int)chosen[i]))
                        {
                            results[i] = environments[i].LastRouteGame;
                        }
                    });
                }

                var report = new StringBuilder();
                report.AppendLine($"Route: {route.Count} cells, the target is {RouteFile.Describe(route[^1], profile.Cell!)} ({route[^1].Steps:N0} steps in on the archive's route).");
                for (int i = 0; i < games; i++)
                {
                    var r = results[i]!.Value;
                    report.AppendLine(r.Reached
                        ? $"  game {i + 1,2}: reached the target in {r.Steps:N0} steps"
                        : $"  game {i + 1,2}: reached {r.Cells} of {route.Count} cells, then {(r.Died ? "died" : "got stuck")} after {r.Steps:N0} steps");
                }

                var done = results.Select(r => r!.Value).ToList();
                int reached = done.Count(r => r.Reached);
                report.AppendLine($"Reached the target from power-on: {reached} of {games} ({reached / (double)games:P0}); mean cells reached {done.Average(r => r.Cells):F1} of {route.Count}" +
                    (reached == 0 ? "." : $"; mean steps to the target {done.Where(r => r.Reached).Average(r => r.Steps):N0}."));
                return report.ToString();
            }
            finally
            {
                File.Delete(policyFile);
            }
        }
    }
}
