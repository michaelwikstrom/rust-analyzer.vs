using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using KS.RustAnalyzer.TestAdapter.Cargo;

namespace KS.RustAnalyzer.Shell;

public static class CargoCommandArguments
{
    public static string[] Create(string verb, string manifest, string package, Workspace.Target target, string profile, string buildOptions, string verbOptions, string programArguments)
    {
        var build = Split(buildOptions).ToList();
        var extra = Split(verbOptions).ToList();
        var buildToolchain = TakeToolchain(build);
        var toolchain = TakeToolchain(extra) ?? buildToolchain;
        var options = verb switch
        {
            "fmt" => extra,
            "clean" => CleanOptions(build).ToList(),
            _ => MergeOptions(build, extra),
        };

        var cargoOptions = options.TakeWhile(arg => arg != "--").ToList();
        if (verb == "fmt" && package != null)
        {
            cargoOptions.RemoveAll(arg => arg == "--all");
        }

        if (cargoOptions.Any(arg => IsOption(arg, "--manifest-path", "--workspace", "--package", "-p") ||
            (verb != "fmt" && IsOption(arg, "--all")) ||
            (verb == "run" && IsOption(arg, "--bin", "--example")) ||
            (verb == "build" && target != null && IsOption(arg, "--bin", "--example", "--bins", "--examples", "--all-targets", "--lib", "--test", "--tests", "--bench", "--benches"))))
        {
            throw new InvalidOperationException("Cargo arguments cannot override the manifest, package, or executable selected for this command.");
        }

        var result = new List<string>();
        if (toolchain != null)
        {
            result.Add(toolchain);
        }

        result.AddRange(new[] { verb, "--manifest-path", manifest });
        if (package != null)
        {
            result.AddRange(new[] { "--package", package });
        }
        else if (package == null && verb is "build" or "check" or "clippy" or "test")
        {
            result.Add("--workspace");
        }

        if (verb == "fmt" && package == null && !cargoOptions.Contains("--all"))
        {
            result.Add("--all");
        }

        if (verb != "fmt" && !cargoOptions.Any(arg => IsOption(arg, "--profile", "--release", "-r")))
        {
            result.AddRange(new[] { "--profile", NormalizeProfile(profile) });
        }

        if (target != null && verb is "run" or "build")
        {
            result.AddRange(new[] { target.Kinds[0] == Workspace.Kind.Example ? "--example" : "--bin", target.Name });
        }

        result.AddRange(cargoOptions);
        result.AddRange(options.SkipWhile(arg => arg != "--"));
        if (verb == "run" && !string.IsNullOrWhiteSpace(programArguments))
        {
            if (options.Contains("--"))
            {
                throw new InvalidOperationException("Specify program arguments in Command Line Arguments or after -- in Cargo arguments.");
            }

            result.Add("--");
            result.AddRange(Split(programArguments));
        }

        return result.ToArray();
    }

    public static string GetToolchain(string buildOptions, string verbOptions)
        => ReadToolchain(Split(verbOptions).FirstOrDefault()) ?? ReadToolchain(Split(buildOptions).FirstOrDefault());

    public static string[] FormatProbe(string[] arguments)
    {
        var args = arguments.ToList();
        var separator = args.IndexOf("--");
        if (separator < 0)
        {
            separator = args.Count;
            args.Add("--");
        }

        if (args.Skip(separator + 1).Any(arg => IsOption(arg, "--emit", "--print-config")))
        {
            throw new InvalidOperationException("Cannot verify the files affected by these Cargo fmt options while Rust documents are dirty.");
        }

        if (!args.Contains("--check"))
        {
            args.Insert(separator, "--check");
        }

        args.Add("--verbose");
        return args.ToArray();
    }

    public static string NormalizeProfile(string profile) => profile?.ToLowerInvariant() switch
    {
        null or "" or "debug" => "dev",
        "release" => "release",
        _ => profile,
    };

    private static string TakeToolchain(List<string> arguments)
    {
        var toolchain = ReadToolchain(arguments.FirstOrDefault());
        if (toolchain != null)
        {
            arguments.RemoveAt(0);
        }

        return toolchain;
    }

    private static string ReadToolchain(string argument)
        => argument?.StartsWith("+", StringComparison.Ordinal) == true ? argument : null;

    private static List<string> MergeOptions(List<string> build, List<string> extra)
    {
        var options = build.TakeWhile(arg => arg != "--").Concat(extra.TakeWhile(arg => arg != "--")).ToList();
        if (build.Contains("--") || extra.Contains("--"))
        {
            options.Add("--");
            options.AddRange(build.SkipWhile(arg => arg != "--").Skip(1));
            options.AddRange(extra.SkipWhile(arg => arg != "--").Skip(1));
        }

        return options;
    }

    private static IEnumerable<string> CleanOptions(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count && arguments[i] != "--"; i++)
        {
            var arg = arguments[i];
            if (IsOption(arg, "--profile", "--target", "--target-dir", "--config"))
            {
                yield return arg;
                if (!arg.Contains('=') && i + 1 < arguments.Count)
                {
                    yield return arguments[++i];
                }
            }
            else if (IsOption(arg, "--release", "-r", "--locked", "--offline", "--frozen"))
            {
                yield return arg;
            }
        }
    }

    private static bool IsOption(string argument, params string[] names)
        => names.Any(name => argument.Equals(name, StringComparison.Ordinal) ||
            argument.StartsWith(name + "=", StringComparison.Ordinal) ||
            (name == "-p" && argument.StartsWith(name, StringComparison.Ordinal)));

    private static IEnumerable<string> Split(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return Array.Empty<string>();
        }

        var argv = CommandLineToArgvW("cargo " + arguments, out var count);
        if (argv == IntPtr.Zero)
        {
            throw new InvalidOperationException("Unable to read the configured Cargo arguments.");
        }

        try
        {
            return Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))).ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
