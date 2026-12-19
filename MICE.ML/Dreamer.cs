using TorchSharp;
using static TorchSharp.torch;

namespace MICE.ML
{
    /// <summary>
    /// The dream command: plays a few games with a run's latest policy, then lets the run's world model read the first
    /// steps of each and imagine the rest from the same button presses. Writes dream.png: for each game a row of real
    /// screens and under it the imagined ones, at the same steps.
    /// </summary>
    public static class Dreamer
    {
        public static string Dream(string runFolder, int games, int steps)
        {
            var config = TrainingConfig.Load(Path.Combine(runFolder, "config.json"));
            if (!config.WorldModel)
            {
                throw new InvalidOperationException($"{runFolder} doesn't train a world model (train --world-model).");
            }

            var profile = GameProfile.Load(config.GameProfilePath);
            var checkpoint = Path.Combine(runFolder, "checkpoint");
            var temp = Path.Combine(Path.GetTempPath(), "mice-ml-dream-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                // Copies, so the run can replace its checkpoint meanwhile.
                foreach (var file in new[] { "policy.bin", "worldmodel.bin", "archive.bin", "state.json" })
                {
                    if (File.Exists(Path.Combine(checkpoint, file)))
                    {
                        File.Copy(Path.Combine(checkpoint, file), Path.Combine(temp, file));
                    }
                }

                var device = torch.device(torch.cuda.is_available() ? "cuda" : "cpu");
                int featureCount = NesEnvironment.FeatureCount(profile, config);
                int tiles = NesEnvironment.TileCount(config);
                using var policy = new PolicyNetwork(NesEnvironment.Actions.Length, featureCount - tiles, tiles);
                policy.load(Path.Combine(temp, "policy.bin"));
                policy.to(device);
                policy.eval();

                int modelFeatures = profile.StateFeatures.Count + (NesEnvironment.UsesGoals(profile, config) ? config.GoalSlots : 0);
                using var model = new WorldModel(NesEnvironment.Actions.Length, modelFeatures);
                model.load(Path.Combine(temp, "worldmodel.bin"));
                model.to(device);
                model.eval();

                // Games start from archived cells, so the dreams cover different places.
                CellArchive? archive = null;
                if (profile.Cell != null && config.Mode == RunMode.Explore)
                {
                    archive = new CellArchive(config.MaxArchiveCells);
                    archive.Load(temp);
                    config.ArchiveStartChance = 1;
                    config.ExploreOnlyChance = 1;
                }

                var rom = File.ReadAllBytes(config.RomPath);
                var environments = Enumerable.Range(0, games)
                    .Select(i => new NesEnvironment(rom, config, 7700 + i, profile, null, archive))
                    .ToArray();
                int length = WorldModelProbe.ObserveSteps + steps;
                var buffer = new ReplayBuffer(games, games * Math.Max(1024, length), modelFeatures);
                var first = Enumerable.Repeat(true, games).ToArray();
                var observations = new byte[games * NesEnvironment.ObservationLength];
                var features = new float[games * featureCount];
                for (int step = 0; step < length; step++)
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
                        var (logits, _, _) = policy.forward(input, torch.tensor(features, [games, featureCount], device: device));
                        chosen = torch.multinomial(logits.softmax(-1), 1).squeeze(-1).cpu().data<long>().ToArray();
                    }

                    Parallel.For(0, games, i =>
                    {
                        long deaths = environments[i].GamesEndedByRule;
                        bool ended = environments[i].Step((int)chosen[i]);
                        buffer.Add(i,
                            observations.AsSpan(i * NesEnvironment.ObservationLength + (NesEnvironment.StackedFrames - 1) * NesEnvironment.FramePixels, NesEnvironment.FramePixels),
                            features.AsSpan(i * featureCount, featureCount),
                            (int)chosen[i], (float)environments[i].LastReward, environments[i].GamesEndedByRule > deaths, first[i]);
                        first[i] = ended;
                    });
                }

                var batch = buffer.Latest(length);
                byte[] imagined;
                using (var scope = torch.NewDisposeScope())
                using (torch.no_grad())
                {
                    var (states, _) = WorldModelProbe.ObserveThenImagine(model, batch, device, steps);
                    imagined = model.DecodeFrames(states.view(games * steps, -1)).clamp(0, 1).mul(255).to(torch.uint8).cpu().data<byte>().ToArray();
                }

                // Per game: the real row, then the imagined row, at the last observed step and 8 steps after it.
                const int columns = 9;
                int stride = Math.Max(1, steps / (columns - 1));
                var pictures = new List<byte[]>();
                for (int g = 0; g < games; g++)
                {
                    byte[] Real(int t) => batch.Frames.AsSpan((g * length + t) * NesEnvironment.FramePixels, NesEnvironment.FramePixels).ToArray();
                    byte[] Dreamed(int k) => imagined.AsSpan((g * steps + k) * NesEnvironment.FramePixels, NesEnvironment.FramePixels).ToArray();
                    var realRow = new List<byte[]> { Real(WorldModelProbe.ObserveSteps - 1) };
                    var dreamRow = new List<byte[]> { Real(WorldModelProbe.ObserveSteps - 1) };
                    for (int c = 1; c < columns; c++)
                    {
                        int k = Math.Min(steps, c * stride);
                        realRow.Add(Real(WorldModelProbe.ObserveSteps + k - 1));
                        dreamRow.Add(Dreamed(k - 1));
                    }

                    pictures.AddRange(realRow);
                    pictures.AddRange(dreamRow);
                }

                var path = Path.Combine(runFolder, "dream.png");
                PngWriter.WriteGrey(path, pictures, NesEnvironment.Size, columns, 2);
                return $"Wrote {path}: {games} games, each a row of real screens and under it what the model imagined from the same buttons, " +
                       $"from the last of {WorldModelProbe.ObserveSteps} observed steps to {stride * (columns - 1)} steps ahead (every {stride}).";
            }
            finally
            {
                Directory.Delete(temp, true);
            }
        }
    }
}
