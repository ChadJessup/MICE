using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace MICE.ML
{
    /// <summary>
    /// Checks a game profile against the real game: several games are played at random, and each time a profile term
    /// changes, the screen is saved with the RAM values next to it (events.json), so the addresses can be checked against
    /// what the screen shows (hearts on the HUD, the room, the rupee count).
    /// </summary>
    public static class ProgressProbe
    {
        private const int MaxPicturesPerTerm = 6;

        public sealed record ProbeEvent(int Machine, int Step, string Term, int OldValue, int NewValue, double Reward, int GameMode, Dictionary<string, string> Ram, string Picture);

        public static string Run(byte[] rom, GameProfile profile, int machines, int steps, string output)
        {
            var config = new TrainingConfig
            {
                StickyActionChance = 0,
                MaxEpisodeSteps = int.MaxValue,
            };

            var events = new ConcurrentQueue<ProbeEvent>();
            var picturesPerTerm = new ConcurrentDictionary<string, int>();
            var gameModes = new ConcurrentDictionary<int, long>();
            var rewardTotals = new double[machines];
            var watched = profile.Terms.SelectMany(t => t.ParsedAddresses.Concat(t.WhenAddress >= 0 ? [t.WhenAddress] : []))
                .Distinct().OrderBy(a => a).ToArray();

            Parallel.For(0, machines, m =>
            {
                var environment = new NesEnvironment(rom, config, 7000 + m, profile);
                var random = new Random(m);
                int action = 0, holdFor = 0;
                var before = new int[profile.Terms.Count];

                for (int step = 0; step < steps; step++)
                {
                    // Random play that holds each choice for a while, so it wanders further than button mashing.
                    if (holdFor-- <= 0)
                    {
                        action = random.Next(NesEnvironment.Actions.Length);
                        holdFor = random.Next(1, 12);
                    }

                    environment.CurrentValues.CopyTo(before, 0);
                    environment.Step(action);
                    rewardTotals[m] += environment.LastReward;

                    var ram = environment.RAM;
                    gameModes.AddOrUpdate(ram[0x0012], 1, (_, c) => c + 1);

                    var now = environment.CurrentValues;
                    for (int t = 0; t < now.Length; t++)
                    {
                        if (now[t] == before[t])
                        {
                            continue;
                        }

                        var term = profile.Terms[t];
                        string picture = "";
                        if (picturesPerTerm.AddOrUpdate(term.Name, 1, (_, c) => c + 1) <= MaxPicturesPerTerm)
                        {
                            picture = $"{SafeName(term.Name)}-m{m}-s{step}.png";
                            PngWriter.WriteScreens(Path.Combine(output, picture), [(byte[])environment.Screen.Clone()], 1);
                        }

                        var ramValues = new Dictionary<string, string>();
                        foreach (var address in watched)
                        {
                            ramValues[$"0x{address:X4}"] = $"0x{ram[address]:X2}";
                        }

                        events.Enqueue(new ProbeEvent(m, step, term.Name, before[t], now[t], environment.LastReward, ram[0x0012], ramValues, picture));
                    }
                }
            });

            var ordered = events.OrderBy(e => e.Machine).ThenBy(e => e.Step).ToList();
            File.WriteAllText(Path.Combine(output, "events.json"), JsonSerializer.Serialize(ordered, TrainingConfig.JsonOptions));

            var report = new StringBuilder();
            report.AppendLine($"{machines} games x {steps} steps of random play; {ordered.Count} changes, pictures and events.json in {output}");
            report.AppendLine($"Game mode ($0012) values seen (steps): {string.Join(", ", gameModes.OrderBy(g => g.Key).Select(g => $"0x{g.Key:X2}={g.Value}"))}");
            report.AppendLine($"Progress reward per game: {string.Join(", ", rewardTotals.Select(r => r.ToString("F2")))}");
            foreach (var term in profile.Terms)
            {
                var changes = ordered.Where(e => e.Term == term.Name).ToList();
                report.AppendLine($"  {term.Name,-38} {changes.Count,5} changes" +
                    (changes.Count > 0 ? $", values {string.Join(" ", changes.Select(c => c.NewValue).Distinct().Order().Take(12))}" : ""));
            }

            return report.ToString();
        }

        private static string SafeName(string name)
            => string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
    }
}
