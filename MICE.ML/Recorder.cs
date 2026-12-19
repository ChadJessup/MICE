using System.Diagnostics;
using MICE.Nintendo.Components;
using MICE.Nintendo.Hosting;
using TorchSharp;
using static TorchSharp.torch;

namespace MICE.ML
{
    /// <summary>
    /// Films a run's current agent: loads its latest checkpoint (policy and archive) into separate consoles, lets a few
    /// games play side by side, and pipes every frame to ffmpeg as an MP4. The training run itself is not touched.
    /// </summary>
    public static class Recorder
    {
        public static string Record(string runFolder, string output, int games, double seconds, string ffmpeg, double archiveStartChance)
        {
            var config = TrainingConfig.Load(Path.Combine(runFolder, "config.json"));
            config.ArchiveStartChance = archiveStartChance;
            var profile = string.IsNullOrWhiteSpace(config.GameProfilePath) ? null : GameProfile.Load(config.GameProfilePath);

            // A copy of the checkpoint, so the run can replace its own while this one is read.
            var checkpoint = Path.Combine(Path.GetTempPath(), "mice-ml-record-" + Guid.NewGuid().ToString("N"));
            CopyFolder(Path.Combine(runFolder, "checkpoint"), checkpoint);
            try
            {
                // Robustification runs: every game walks the route from power-on, as the play command tests it.
                List<ArchiveCell>? route = null;
                RobustCurriculum? robust = null;
                if (config.Mode == RunMode.Robustify)
                {
                    config.PowerOnChance = 1;
                    route = RouteFile.Load(runFolder);
                    robust = new RobustCurriculum(config, route.Count);
                }

                CellArchive? archive = null;
                if (profile?.Cell != null && route == null)
                {
                    archive = new CellArchive(config.MaxArchiveCells);
                    archive.Load(checkpoint);
                }

                var device = torch.device(torch.cuda.is_available() ? "cuda" : "cpu");
                int featureCount = NesEnvironment.FeatureCount(profile, config);
                using var policy = new PolicyNetwork(NesEnvironment.Actions.Length, featureCount - NesEnvironment.TileCount(config), NesEnvironment.TileCount(config));
                policy.load(Path.Combine(checkpoint, "policy.bin"));
                policy.to(device);
                policy.eval();

                // Goal-conditioned runs: walk routes as far back as the run has got to (d from the checkpoint).
                ReturnCurriculum? curriculum = null;
                if (NesEnvironment.UsesGoals(profile, config) && route == null)
                {
                    curriculum = new ReturnCurriculum(config);
                    using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(checkpoint, "state.json")));
                    if (state.RootElement.TryGetProperty("returns", out var returns) && returns.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        returns.TryGetProperty("hops", out var hops))
                    {
                        curriculum.Hops = Math.Max(1, hops.GetInt32());
                    }
                }

                var rom = File.ReadAllBytes(config.RomPath);
                var visits = new VisitCounts();
                var environments = Enumerable.Range(0, games)
                    .Select(i => new NesEnvironment(rom, config, 4242 + i, profile, route == null ? visits : null, archive, curriculum, route, robust))
                    .ToArray();

                // Every frame of each game in this step, collected through the frame hook.
                var stepFrames = environments.Select(_ => new List<byte[]>()).ToArray();
                for (int i = 0; i < games; i++)
                {
                    int game = i;
                    environments[i].FrameRun = screen => stepFrames[game].Add((byte[])screen.Clone());
                }

                int columns = games <= 1 ? 1 : 2, rows = (games + columns - 1) / columns;
                int width = NESMachine.ScreenWidth * columns, height = NESMachine.ScreenHeight * rows;

                using var encoder = Process.Start(new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = $"-y -loglevel error -f rawvideo -pix_fmt rgb24 -s {width}x{height} -r 60 -i - " +
                                $"-vf scale=iw*2:ih*2:flags=neighbor -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p \"{output}\"",
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                })!;
                var video = encoder.StandardInput.BaseStream;
                var picture = new byte[width * height * 3];
                var lastScreens = environments.Select(e => (byte[])e.Screen.Clone()).ToArray();

                int steps = (int)(seconds * 60 / Math.Max(1, config.FrameSkip));
                var observations = new byte[games * NesEnvironment.ObservationLength];
                var features = new float[games * featureCount];
                for (int step = 0; step < steps; step++)
                {
                    for (int i = 0; i < games; i++)
                    {
                        environments[i].Observation.CopyTo(observations, i * NesEnvironment.ObservationLength);
                        environments[i].Features.CopyTo(features, i * featureCount);
                        stepFrames[i].Clear();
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

                    Parallel.For(0, games, i => environments[i].Step((int)chosen[i]));

                    int frames = stepFrames.Max(f => f.Count);
                    for (int f = 0; f < frames; f++)
                    {
                        for (int i = 0; i < games; i++)
                        {
                            if (f < stepFrames[i].Count)
                            {
                                lastScreens[i] = stepFrames[i][f];
                            }

                            Blit(lastScreens[i], picture, width, (i % columns) * NESMachine.ScreenWidth, (i / columns) * NESMachine.ScreenHeight);
                        }

                        video.Write(picture);
                    }
                }

                video.Close();
                encoder.WaitForExit();
                if (encoder.ExitCode != 0)
                {
                    throw new InvalidOperationException($"ffmpeg failed with exit code {encoder.ExitCode}.");
                }

                return $"Wrote {output}: {games} games, {seconds:F0} s, {(archive == null ? 0 : archive.Count)} archive cells to start from.";
            }
            finally
            {
                Directory.Delete(checkpoint, true);
            }
        }

        private static void Blit(byte[] screen, byte[] picture, int pictureWidth, int left, int top)
        {
            for (int y = 0; y < NESMachine.ScreenHeight; y++)
            {
                int row = ((top + y) * pictureWidth + left) * 3;
                for (int x = 0; x < NESMachine.ScreenWidth; x++)
                {
                    uint c = (uint)NESPalette.Argb[screen[y * NESMachine.ScreenWidth + x] & 0x3F];
                    picture[row + x * 3] = (byte)(c >> 16);
                    picture[row + x * 3 + 1] = (byte)(c >> 8);
                    picture[row + x * 3 + 2] = (byte)c;
                }
            }
        }

        private static void CopyFolder(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            }
        }
    }
}
