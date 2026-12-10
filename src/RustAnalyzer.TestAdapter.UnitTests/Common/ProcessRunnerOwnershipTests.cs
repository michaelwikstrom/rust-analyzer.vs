using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.TestAdapter.Common;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests.Common;

[Trait("type", "IntegrationTests")]
public sealed class ProcessRunnerOwnershipTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChildReceivesExactArgumentsAsync(bool quoteArgs)
    {
        var script = "foreach ($arg in ([Environment]::GetCommandLineArgs() | Select-Object -Skip 5)) { [Console]::WriteLine('arg:' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($arg))) }";
        var scriptPath = Path.Combine(Path.GetTempPath(), "rust-argv-" + Guid.NewGuid().ToString("N") + ".ps1");
        var prefix = new[] { "-NoProfile", "-NonInteractive", "-File", scriptPath, };
        var expected = new[]
        {
            "+stable", "--manifest-path", @"C:\Cargo Workspace\Cargo.toml", "--",
            string.Empty, "\"two words\"", "one\ttwo", " \t ", @"C:\Build Output\\",
            "slashes\\\\\"quote", @"C:\plain\\", "last",
        };
        var raw = "+stable --manifest-path \"C:\\Cargo Workspace\\Cargo.toml\" -- \"\" \"\\\"two words\\\"\" \"one\ttwo\" \" \t \" " +
            "\"C:\\Build Output\\\\\\\\\" \"slashes\\\\\\\\\\\"quote\" C:\\plain\\\\ last";
        var arguments = quoteArgs ? prefix.Concat(expected)
            : new[] { ProcessRunner.GetArguments(prefix, quoteArgs: true), raw, };
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        File.WriteAllText(scriptPath, script);
        try
        {
            using var process = ProcessRunner.Run(shell, arguments, Environment.CurrentDirectory, null, false, null, quoteArgs, cancellationToken: cancellation.Token);
            var exitCode = await process;

            exitCode.Should().Be(0, "the argument probe must run. Stderr was {0}", string.Join(Environment.NewLine, process.StandardErrorLines));
            process.StandardOutputLines.Should().Equal(expected.Select(arg => "arg:" + Convert.ToBase64String(Encoding.Unicode.GetBytes(arg))));
        }
        finally
        {
            File.Delete(scriptPath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SilentDescendantIsContainedBeforeRootRunsAsync(bool cancel)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rust-process-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "child.txt");
        var script = "$p = [Diagnostics.Process]::Start([Diagnostics.ProcessStartInfo]@{ FileName = (Join-Path $PSHOME 'powershell.exe'); Arguments = '-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\"'; UseShellExecute = $false; CreateNoWindow = $true }); [IO.File]::WriteAllText('" + marker + "', [string]$p.Id); " + (cancel ? "Start-Sleep -Seconds 60" : "exit 0");
        using var cancellation = new CancellationTokenSource();
        using var process = ProcessRunner.Run("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), }, directory, null, cancellation.Token);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(marker) && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(25);
            }

            File.Exists(marker).Should().BeTrue();
            var childId = int.Parse(File.ReadAllText(marker));
            if (cancel)
            {
                cancellation.Cancel();
            }

            var completion = AwaitAsync(process);
            (await Task.WhenAny(completion, Task.Delay(10000))).Should().BeSameAs(completion);
            if (cancel)
            {
                Func<Task> wait = () => completion;
                await wait.Should().ThrowAsync<OperationCanceledException>();
            }
            else
            {
                (await completion).Should().Be(0);
            }

            IsAlive(childId).Should().BeFalse("the child must not outlive its owned root, even while retaining stdout");
        }
        finally
        {
            cancellation.Cancel();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task UnicodeOutputEnvironmentAndTrailingOutputArePreservedAsync()
    {
        var script = "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); [Console]::WriteLine($env:RUST_TOOLS_PROCESS_TEST); [Console]::Error.WriteLine('last-error'); exit 7";
        using var process = ProcessRunner.Run("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), }, Environment.CurrentDirectory, new System.Collections.Generic.Dictionary<string, string> { ["RUST_TOOLS_PROCESS_TEST"] = "héllo 世界", }, CancellationToken.None);
        (await process).Should().Be(7);
        process.StandardOutputLines.Should().Contain("héllo 世界");
        process.StandardErrorLines.Last().Should().Be("last-error");
    }

    [Fact]
    public async Task FaultedOutputConsumerTerminatesItsStillRunningProcessAsync()
    {
        var script = "while ($true) { [Console]::WriteLine('output'); Start-Sleep -Milliseconds 10 }";
        using var process = ProcessRunner.Run("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), }, Environment.CurrentDirectory, null, false, new ThrowingRedirector());
        var completion = AwaitAsync(process);
        (await Task.WhenAny(completion, Task.Delay(10000))).Should().BeSameAs(completion);
        Func<Task> wait = () => completion;
        await wait.Should().ThrowAsync<InvalidOperationException>().WithMessage("test output consumer failed");
        process.Process.HasExited.Should().BeTrue();
    }

    private static async Task<int> AwaitAsync(ProcessRunner process) => await process;

    private static bool IsAlive(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class ThrowingRedirector : ProcessOutputRedirector
    {
        public override void WriteLine(string line) => throw new InvalidOperationException("test output consumer failed");

        public override void WriteLineWithoutProcessing(string line) => WriteLine(line);

        public override void WriteErrorLine(string line)
        {
        }

        public override void WriteErrorLineWithoutProcessing(string line)
        {
        }
    }
}
