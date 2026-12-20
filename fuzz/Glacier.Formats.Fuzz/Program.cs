namespace Glacier.Formats.Fuzz;

using System;
using System.IO;
using Glacier.Formats.Arrow;
using Glacier.Formats.Parquet;
using SharpFuzz;

internal static class Program
{
    private static readonly string[] s_targets = ["parquet", "arrow"];

    private static int Main(string[] args)
    {
        string? target = Environment.GetEnvironmentVariable("GLACIER_FUZZ_TARGET");
        string? smokeDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--target" && i + 1 < args.Length)
            {
                target = args[++i];
            }
            else if (arg == "--smoke" && i + 1 < args.Length)
            {
                smokeDir = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown argument: {arg}");
                Console.Error.WriteLine($"Usage: Glacier.Formats.Fuzz [--target <{string.Join('|', s_targets)}>] [--smoke <seedDir>]");
                return 2;
            }
        }

        target ??= null;
        if (string.IsNullOrEmpty(target) || Array.IndexOf(s_targets, target) < 0)
        {
            Console.Error.WriteLine($"Missing or unknown fuzz target '{target ?? "<null>"}'. Valid targets: {string.Join(", ", s_targets)}");
            return 2;
        }

        if (smokeDir is not null)
        {
            if (!Directory.Exists(smokeDir))
            {
                Console.Error.WriteLine($"Seed directory not found: {smokeDir}");
                return 2;
            }

            string[] seedFiles = Directory.GetFiles(smokeDir);
            Array.Sort(seedFiles, StringComparer.Ordinal);
            foreach (string seedFile in seedFiles)
            {
                byte[] bytes = File.ReadAllBytes(seedFile);
                RunTarget(target, bytes);
            }

            Console.WriteLine($"Smoke OK: {seedFiles.Length} seeds ({target})");
            return 0;
        }

        Fuzzer.LibFuzzer.Run(span => RunTarget(target, span));
        return 0;
    }

    private static void RunTarget(string target, ReadOnlySpan<byte> data)
    {
        switch (target)
        {
            case "parquet":
                try
                {
                    _ = ParquetReader.ReadBytes(data.ToArray());
                }
                catch (InvalidDataException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            case "arrow":
                try
                {
                    _ = ArrowStreamReader.ReadSchema(data, out _);
                }
                catch (InvalidDataException) { }
                catch (EndOfStreamException) { }
                catch (NotSupportedException) { }
                break;

            default:
                throw new ArgumentException($"Unsupported fuzz target: {target}", nameof(target));
        }
    }
}
