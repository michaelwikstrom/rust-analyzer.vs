using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace KS.RustAnalyzer.TestAdapter.Cargo;

public static class LibtestProtocol
{
    public static string[] ParseListing(IEnumerable<string> lines)
    {
        var names = new List<string>();
        foreach (var line in lines.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (line.EndsWith(": test", StringComparison.Ordinal))
            {
                names.Add(line.Substring(0, line.Length - ": test".Length));
            }
            else if (!line.EndsWith(": benchmark", StringComparison.Ordinal) && !Regex.IsMatch(line, @"^\d+ tests?, \d+ benchmarks?$"))
            {
                throw new InvalidDataException("Unsupported test harness listing: " + line);
            }
        }

        if (names.Count == 0 && !lines.Any(line => Regex.IsMatch(line, @"^0 tests?, \d+ benchmarks?$")))
        {
            throw new InvalidDataException("The harness did not confirm an empty standard-libtest suite.");
        }

        return names.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    public static string GetSingleOutcome(IEnumerable<string> lines, string name, int exitCode)
    {
        var output = lines.ToArray();
        var prefix = "test " + name + " ... ";
        var panicPrefix = "test " + name + " - should panic ... ";
        var result = output.Where(line => line.StartsWith(prefix, StringComparison.Ordinal) || line.StartsWith(panicPrefix, StringComparison.Ordinal)).ToArray();
        if (result.Length != 1 || !output.Contains("running 1 test", StringComparer.Ordinal))
        {
            throw new InvalidDataException("The selected test did not produce exactly one matching result. Rediscover tests and retry.");
        }

        var outcome = result[0].Substring(result[0].StartsWith(panicPrefix, StringComparison.Ordinal) ? panicPrefix.Length : prefix.Length);
        if ((outcome == "ok" && exitCode == 0) || (outcome.StartsWith("ignored", StringComparison.Ordinal) && exitCode == 0) || (outcome == "FAILED" && exitCode != 0))
        {
            return outcome;
        }

        throw new InvalidDataException("Test result and process exit status disagree.");
    }

    public static string[] ValidateExecutionArguments(IEnumerable<string> arguments)
    {
        var result = arguments.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        for (var index = 0; index < result.Length; index++)
        {
            var value = result[index];
            if (value is "--ignored" or "--include-ignored" or "--show-output")
            {
                continue;
            }

            if (value.StartsWith("--test-threads=", StringComparison.Ordinal) && int.TryParse(value.Substring("--test-threads=".Length), out var count) && count > 0)
            {
                continue;
            }

            if (value == "--test-threads" && ++index < result.Length && int.TryParse(result[index], out count) && count > 0)
            {
                continue;
            }

            throw new InvalidOperationException("Unsupported test argument '" + value + "'. Test selection and output format are controlled by Test Explorer.");
        }

        return result;
    }

    public static string GetDebugOutcome(IEnumerable<string> lines, string name, int exitCode)
    {
        var records = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (records.Length == 1)
        {
            if (records[0] == "ok " + name && exitCode == 0)
            {
                return "ok";
            }

            if (records[0].StartsWith("failed", StringComparison.Ordinal) && records[0].EndsWith(" " + name, StringComparison.Ordinal) && exitCode != 0)
            {
                return "FAILED";
            }

            if (records[0].StartsWith("ignored", StringComparison.Ordinal) && records[0].EndsWith(" " + name, StringComparison.Ordinal) && exitCode == 0)
            {
                return "ignored";
            }
        }

        throw new InvalidDataException("The debugged test did not provide one matching libtest result and exit status. This harness may not support --logfile.");
    }
}