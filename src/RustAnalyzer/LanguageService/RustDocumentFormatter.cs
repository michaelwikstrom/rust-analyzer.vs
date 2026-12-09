using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using KS.RustAnalyzer.TestAdapter.Common;
using Newtonsoft.Json.Linq;

namespace KS.RustAnalyzer.LanguageService;

public sealed class RustDocumentFormatter
{
    private readonly Func<string, string, string, string, CancellationToken, Task<string>> _run;

    public RustDocumentFormatter()
        : this(RunAsync)
    {
    }

    public RustDocumentFormatter(Func<string, string, string, string, CancellationToken, Task<string>> run)
    {
        _run = EnsureArg.IsNotNull(run);
    }

    public async Task<string> FormatAsync(string path, string source, CancellationToken cancellationToken)
    {
        return await Task.Run(
            async () =>
            {
                var directory = Path.GetDirectoryName(path);
                var manifestDirectory = new DirectoryInfo(directory);
                while (manifestDirectory != null && !File.Exists(Path.Combine(manifestDirectory.FullName, "Cargo.toml")))
                {
                    manifestDirectory = manifestDirectory.Parent;
                }

                var editionArgument = string.Empty;
                if (manifestDirectory != null)
                {
                    var cargo = await _run("rustup.exe", "which cargo", directory, string.Empty, cancellationToken).ConfigureAwait(false);
                    var metadataArguments = "metadata --format-version 1 --no-deps --offline --manifest-path " +
                        ProcessRunner.QuoteSingleArgument(Path.Combine(manifestDirectory.FullName, "Cargo.toml"));
                    var metadata = await _run(cargo.Trim(), metadataArguments, directory, string.Empty, cancellationToken).ConfigureAwait(false);
                    var edition = GetEdition(JObject.Parse(metadata), path);
                    if (edition == null)
                    {
                        return source;
                    }

                    editionArgument = " --edition " + edition;
                }

                var rustfmt = await _run("rustup.exe", "which rustfmt", directory, string.Empty, cancellationToken).ConfigureAwait(false);
                var config = FindConfiguration(directory);
                var configArgument = config == null ? string.Empty : " --config-path " + ProcessRunner.QuoteSingleArgument(config);
                var formatted = await _run(
                    rustfmt.Trim(),
                    "--emit stdout" + editionArgument + configArgument,
                    directory,
                    source,
                    cancellationToken).ConfigureAwait(false);
                var explicitNewline = config != null && Regex.IsMatch(
                    File.ReadAllText(config),
                    @"(?m)^\s*(?:newline_style|""newline_style""|'newline_style')\s*=");
                return explicitNewline || !source.Contains("\r\n")
                    ? formatted
                    : formatted.Replace("\r\n", "\n").Replace("\n", "\r\n");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public static string GetEdition(JObject metadata, string path)
    {
        var package = metadata["packages"]?.OfType<JObject>()
            .Where(item => path.StartsWith(
                Path.GetDirectoryName((string)item["manifest_path"]) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => ((string)item["manifest_path"]).Length)
            .FirstOrDefault();
        return (string)package?["edition"];
    }

    private static string FindConfiguration(string directory)
    {
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            foreach (var name in new[] { ".rustfmt.toml", "rustfmt.toml", })
            {
                var path = Path.Combine(current.FullName, name);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    private static async Task<string> RunAsync(
        string executable,
        string arguments,
        string directory,
        string input,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
            EnableRaisingEvents = true,
        };
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult(process.ExitCode);
        process.Start();
        using var registration = cancellationToken.Register(() => process.KillSafe());
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using (var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
        {
            await writer.WriteAsync(input).ConfigureAwait(false);
        }

        var exitCode = await exited.Task.ConfigureAwait(false);
        var result = await output.ConfigureAwait(false);
        var errors = await error.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (exitCode != 0)
        {
            throw new InvalidOperationException(executable + " failed: " + errors);
        }

        return result;
    }
}
