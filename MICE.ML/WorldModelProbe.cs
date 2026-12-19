using TorchSharp;
using static TorchSharp.torch;

namespace MICE.ML
{
    /// <summary>
    /// Measures a world model and shows what it imagines. Both read a few real steps of each sequence with the posterior
    /// and then play the rest forward in imagination with the real actions, never seeing the real frames again.
    /// </summary>
    public static class WorldModelProbe
    {
        /// <summary>Real steps read before imagining.</summary>
        public const int ObserveSteps = 8;

        /// <summary>Steps ahead the accuracy is measured at.</summary>
        public static readonly int[] Horizons = [1, 5, 15, 50];

        /// <summary>
        /// The share of imagined steps whose cell is right (every non-entry goal feature: level, room, cave, sword,
        /// items) k steps ahead, for each horizon; also among the steps where the real cell had changed since the last
        /// observed step (the part that shows the model knows how places connect). Measured on <paramref name="samples"/>
        /// sequences from recent play. Returns text per horizon, e.g. "k=15": "93% (cell changed: 81% of 120)".
        /// </summary>
        public static Dictionary<string, string> Accuracy(WorldModel model, ReplayBuffer buffer, GameProfile profile, int stateFeatureCount, Device device, Random random, int samples = 96)
        {
            int ahead = Horizons.Max(), length = ObserveSteps + ahead;
            var result = new Dictionary<string, string>();
            var goals = profile.GoalFeatures.Where(f => !f.Entry).ToList();
            if (goals.Count == 0 || buffer.FeatureCount < stateFeatureCount + goals.Max(g => g.Slot) + 1)
            {
                return result;
            }

            var batch = buffer.Sample(random, samples, length, recentOnly: true);
            int f = buffer.FeatureCount;
            float[] predicted;
            model.eval();
            using (var scope = torch.NewDisposeScope())
            using (torch.no_grad())
            {
                var (states, _) = ObserveThenImagine(model, batch, device, ahead);
                predicted = model.DecodeFeatures(states.view(samples * ahead, -1)).cpu().data<float>().ToArray();
            }

            model.train();

            int Raw(float value, RamValue goal) => (int)Math.Round(value * goal.Scale);
            bool SameCell(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
            {
                foreach (var g in goals)
                {
                    if (Raw(a[stateFeatureCount + g.Slot], g) != Raw(b[stateFeatureCount + g.Slot], g))
                    {
                        return false;
                    }
                }

                return true;
            }

            foreach (var k in Horizons)
            {
                int right = 0, counted = 0, changed = 0, changedRight = 0;
                for (int b = 0; b < samples; b++)
                {
                    // A game that restarted inside the imagined stretch isn't something the actions alone can predict.
                    bool restarted = false;
                    for (int t = ObserveSteps; t < ObserveSteps + k; t++)
                    {
                        restarted |= batch.Firsts[b * length + t] > 0;
                    }

                    if (restarted)
                    {
                        continue;
                    }

                    var truth = batch.Features.AsSpan((b * length + ObserveSteps + k - 1) * f, f);
                    var start = batch.Features.AsSpan((b * length + ObserveSteps - 1) * f, f);
                    var guess = predicted.AsSpan((b * ahead + k - 1) * f, f);
                    bool ok = SameCell(guess, truth);
                    counted++;
                    right += ok ? 1 : 0;
                    if (!SameCell(start, truth))
                    {
                        changed++;
                        changedRight += ok ? 1 : 0;
                    }
                }

                result[$"k={k}"] = counted == 0 ? "no sequences"
                    : $"{right / (double)counted:P0}" + (changed == 0 ? " (no cell changes)" : $" (cell changed: {changedRight / (double)changed:P0} of {changed})");
            }

            return result;
        }

        /// <summary>
        /// Reads the first <see cref="ObserveSteps"/> steps of each sequence, then imagines <paramref name="ahead"/> steps
        /// with the sequences' real actions. Returns the imagined states [B, ahead, 1536] and the last observed ones.
        /// </summary>
        public static (Tensor Imagined, Tensor LastObserved) ObserveThenImagine(WorldModel model, ReplayBuffer.Batch batch, Device device, int ahead)
        {
            int size = batch.Size, length = batch.Length, f = model.FeatureCount;
            var frames = torch.tensor(batch.Frames, [size, length, NesEnvironment.Size, NesEnvironment.Size], device: device).to(torch.float32).div_(255f);
            var features = torch.tensor(batch.Features, [size, length, f], device: device);
            var actions = torch.tensor(batch.Actions, [size, length], device: device);
            var firsts = torch.tensor(batch.Firsts, [size, length], device: device);
            var (states, _, _) = model.Observe(
                frames.narrow(1, 0, ObserveSteps), features.narrow(1, 0, ObserveSteps), actions.narrow(1, 0, ObserveSteps), firsts.narrow(1, 0, ObserveSteps),
                size, ObserveSteps);
            var last = states.select(1, ObserveSteps - 1);
            var imagined = model.Imagine(last, actions.narrow(1, ObserveSteps - 1, ahead), ahead);
            return (imagined, last);
        }
    }
}
