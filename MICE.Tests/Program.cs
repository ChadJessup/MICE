using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MICE.Tests
{
    /// <summary>
    /// Runs MICE's tests and prints one line per test as it finishes (time, current/total, PASS/FAIL/SKIP).
    /// </summary>
    /// <remarks>
    /// Usage: dotnet run -c Release --project MICE.Tests -- [name filter...] [--roms folder]
    /// ROM tests look for ROMs under --roms, the MICE_ROMS environment variable, or C:\Emulators\NES\Games; a test whose
    /// ROM isn't there is skipped, not failed.
    /// </remarks>
    public static class Program
    {
        public static int Main(string[] args)
        {
            var filters = new List<string>();
            var romFolder = Environment.GetEnvironmentVariable("MICE_ROMS") ?? @"C:\Emulators\NES\Games";

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--roms" && i + 1 < args.Length)
                {
                    romFolder = args[++i];
                }
                else
                {
                    filters.Add(args[i]);
                }
            }

            var tests = SaveStateTests.GetTests(romFolder)
                .Where(test => filters.Count == 0 || filters.Any(filter => test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            Console.WriteLine($"{tests.Count} tests, ROMs from {romFolder}");

            int passed = 0, failed = 0, skipped = 0;
            for (int i = 0; i < tests.Count; i++)
            {
                var test = tests[i];
                var stopwatch = Stopwatch.StartNew();
                string result;
                string details;

                try
                {
                    details = test.Run();
                    result = "PASS";
                    passed++;
                }
                catch (SkipException ex)
                {
                    details = ex.Message;
                    result = "SKIP";
                    skipped++;
                }
                catch (Exception ex)
                {
                    details = ex.ToString();
                    result = "FAIL";
                    failed++;
                }

                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {i + 1}/{tests.Count} {result} {test.Name} ({stopwatch.Elapsed.TotalSeconds:0.0} s)");
                if (!string.IsNullOrEmpty(details))
                {
                    Console.WriteLine("    " + details.Replace(Environment.NewLine, Environment.NewLine + "    "));
                }
            }

            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
    }

    /// <summary>
    /// A test: <see cref="Run"/> throws to fail, throws <see cref="SkipException"/> to skip, and may return details to print.
    /// </summary>
    public sealed record TestCase(string Name, Func<string> Run);

    public sealed class SkipException : Exception
    {
        public SkipException(string message)
            : base(message)
        {
        }
    }

    public sealed class AssertionException : Exception
    {
        public AssertionException(string message)
            : base(message)
        {
        }
    }

    public static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition)
            {
                throw new AssertionException(message);
            }
        }

        public static void Throws<TException>(Action action, string message)
            where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }

            throw new AssertionException(message);
        }

        public static void FileExists(string path)
        {
            if (!File.Exists(path))
            {
                throw new SkipException($"ROM not found: {path}");
            }
        }
    }
}
