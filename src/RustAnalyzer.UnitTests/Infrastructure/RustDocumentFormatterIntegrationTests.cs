using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.LanguageService;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "IntegrationTests")]
public sealed class RustDocumentFormatterIntegrationTests
{
    [Theory]
    [InlineData("", "\r\n")]
    [InlineData("newline_style = \"Unix\"\n", "\n")]
    public async Task RealRustfmtHonorsEditionConfigurationUnicodeAndCrLfWithoutWritingFilesAsync(string newlineConfiguration, string newline)
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "Cargo.toml"), "[package]\nname = \"format_fixture\"\nversion = \"0.1.0\"\nedition = \"2024\"\n");
        File.WriteAllText(Path.Combine(fixture.Root, "rustfmt.toml"), "tab_spaces = 2\n" + newlineConfiguration);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "src"));
        var path = Path.Combine(fixture.Root, "src", "main.rs");
        const string disk = "fn main() {}\r\n";
        File.WriteAllText(path, disk);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var result = await new RustDocumentFormatter().FormatAsync(
            path,
            "async fn main(){println!(\"räksmörgås\");}\r\n",
            deadline.Token);

        result.Should().Be("async fn main() {" + newline + "  println!(\"räksmörgås\");" + newline + "}" + newline);
        File.ReadAllText(path).Should().Be(disk);
    }

    [Fact]
    public async Task DeadlineTerminatesSilentOwnedProcessAsync()
    {
        using var fixture = new Fixture();
        var pidPath = Path.Combine(fixture.Root, "process.txt");
        var run = typeof(RustDocumentFormatter).GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static);
        run.Should().NotBeNull();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var arguments = "-NoProfile -NonInteractive -Command \"[IO.File]::WriteAllText('" + pidPath + "', [string]$PID); Start-Sleep -Seconds 30\"";
        var clock = Stopwatch.StartNew();
        var operation = (Task<string>)run.Invoke(null, new object[] { "powershell.exe", arguments, fixture.Root, string.Empty, deadline.Token, });
        Func<Task> wait = async () => await operation;

        await wait.Should().ThrowAsync<OperationCanceledException>();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        File.Exists(pidPath).Should().BeTrue();
        var pid = int.Parse(File.ReadAllText(pidPath), System.Globalization.CultureInfo.InvariantCulture);
        Action findProcess = () => Process.GetProcessById(pid);
        findProcess.Should().Throw<ArgumentException>();
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Directory.CreateDirectory(Root);
        }

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ravs-format-test-" + Guid.NewGuid().ToString("N"));

        public void Dispose() => Directory.Delete(Root, true);
    }
}
