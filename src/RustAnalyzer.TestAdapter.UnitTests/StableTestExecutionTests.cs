using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using KS.RustAnalyzer.Tests.Common;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Moq;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests;

[Trait("type", "IntegrationTests")]
public sealed class StableTestExecutionTests
{
    [Fact]
    public async Task StableDiscoverySelectionFilteringCancellationAndRerunAsync()
    {
        using var fixture = new Fixture();
        var tests = await fixture.DiscoverAsync();
        tests.Should().HaveCount(4);
        var executor = new TestExecutor(TestHelpers.Telemetry);
        var results = new ConcurrentQueue<TestResult>();
        var started = new ConcurrentQueue<TestCase>();
        var ended = new ConcurrentQueue<TestCase>();
        var handle = Handle(results, started, ended);
        executor.RunTests(tests.Where(test => !test.FullyQualifiedName.EndsWith("wait_forever")), Mock.Of<IRunContext>(), handle.Object);
        fixture.CargoIncrementalMode.Should().Be(Environment.GetEnvironmentVariable("CARGO_INCREMENTAL") ?? string.Empty);
        results.Select(result => result.Outcome).Should().BeEquivalentTo(new[] { TestOutcome.Passed, TestOutcome.Failed, TestOutcome.Skipped, });
        results.Single(result => result.Outcome == TestOutcome.Skipped).ErrorMessage.Should().Be("sentinel must not execute");
        started.Count.Should().Be(ended.Count);
        while (results.TryDequeue(out _))
        {
        }

        var filter = new Mock<ITestCaseFilterExpression>();
        filter.Setup(value => value.MatchTestCase(It.IsAny<TestCase>(), It.IsAny<Func<string, object>>())).Returns<TestCase, Func<string, object>>((_, get) => ((string)get("FullyQualifiedName")).EndsWith("passes"));
        var context = new Mock<IRunContext>();
        context.Setup(value => value.GetTestCaseFilter(It.IsAny<IEnumerable<string>>(), It.IsAny<Func<string, TestProperty>>())).Returns(filter.Object);
        executor.RunTests(tests.Select(test => test.Source).Distinct(), context.Object, handle.Object);
        results.Should().ContainSingle().Which.Outcome.Should().Be(TestOutcome.Passed);
        while (results.TryDequeue(out _))
        {
        }

        var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handle.Setup(value => value.SendMessage(It.IsAny<TestMessageLevel>(), It.IsAny<string>())).Callback<TestMessageLevel, string>((_, message) =>
        {
            if (message.Contains("--exact wait_forever"))
            {
                running.TrySetResult(true);
            }
        });
        var run = Task.Run(() => executor.RunTests(tests.Where(test => test.FullyQualifiedName.EndsWith("wait_forever")), Mock.Of<IRunContext>(), handle.Object));
        (await Task.WhenAny(running.Task, Task.Delay(15000))).Should().BeSameAs(running.Task);
        executor.Cancel();
        (await Task.WhenAny(run, Task.Delay(10000))).Should().BeSameAs(run);
        Func<Task> cancelled = () => run;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        results.Should().ContainSingle().Which.Outcome.Should().Be(TestOutcome.Skipped);
        while (results.TryDequeue(out _))
        {
        }

        executor.RunTests(tests.Where(test => test.FullyQualifiedName.EndsWith("passes")), Mock.Of<IRunContext>(), handle.Object);
        results.Should().ContainSingle().Which.Outcome.Should().Be(TestOutcome.Passed);
        started.Count.Should().Be(ended.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DebugLauncherPidMustProduceARealResultAndExitAsync(bool runFromSources)
    {
        using var fixture = new Fixture();
        var inheritedIncrementalMode = Environment.GetEnvironmentVariable("CARGO_INCREMENTAL");
        var tests = await fixture.DiscoverAsync();
        fixture.CargoIncrementalMode.Should().Be(inheritedIncrementalMode ?? string.Empty);
        var results = new ConcurrentQueue<TestResult>();
        var handle = Handle(results, new ConcurrentQueue<TestCase>(), new ConcurrentQueue<TestCase>());
        var launched = new List<Process>();
        handle.Setup(value => value.LaunchProcessWithDebuggerAttached(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, string>>()))
            .Returns<string, string, string, IDictionary<string, string>>((file, directory, arguments, environment) =>
            {
                arguments.Should().Contain("--logfile").And.NotContain("-Z");
                fixture.CargoIncrementalMode.Should().Be("0");
                environment.TryGetValue("CARGO_INCREMENTAL", out var incrementalMode);
                incrementalMode.Should().Be(inheritedIncrementalMode);
                var info = new ProcessStartInfo(file, arguments) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, };
                foreach (var item in environment)
                {
                    info.EnvironmentVariables[item.Key] = item.Value;
                }

                var process = Process.Start(info);
                launched.Add(process);
                return process.Id;
            });
        try
        {
            var context = new Mock<IRunContext>();
            context.SetupGet(value => value.IsBeingDebugged).Returns(true);
            var executor = new TestExecutor(TestHelpers.Telemetry);
            if (runFromSources)
            {
                var filter = new Mock<ITestCaseFilterExpression>();
                filter.Setup(value => value.MatchTestCase(It.IsAny<TestCase>(), It.IsAny<Func<string, object>>())).Returns<TestCase, Func<string, object>>((test, _) => !test.FullyQualifiedName.EndsWith("wait_forever"));
                context.Setup(value => value.GetTestCaseFilter(It.IsAny<IEnumerable<string>>(), It.IsAny<Func<string, TestProperty>>())).Returns(filter.Object);
                executor.RunTests(tests.Select(test => test.Source).Distinct(), context.Object, handle.Object);
            }
            else
            {
                executor.RunTests(tests.Where(test => !test.FullyQualifiedName.EndsWith("wait_forever")), context.Object, handle.Object);
            }

            Environment.GetEnvironmentVariable("CARGO_INCREMENTAL").Should().Be(inheritedIncrementalMode);
            results.Select(result => result.Outcome).Should().BeEquivalentTo(new[] { TestOutcome.Passed, TestOutcome.Failed, TestOutcome.Skipped, });
            results.Single(result => result.Outcome == TestOutcome.Skipped).ErrorMessage.Should().Be("sentinel must not execute");
            launched.Should().HaveCount(2);
            launched.Should().OnlyContain(process => process.HasExited);
        }
        finally
        {
            foreach (var process in launched)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }

                process.Dispose();
            }
        }
    }

    private static Mock<IFrameworkHandle> Handle(ConcurrentQueue<TestResult> results, ConcurrentQueue<TestCase> started, ConcurrentQueue<TestCase> ended)
    {
        var handle = new Mock<IFrameworkHandle>();
        handle.Setup(value => value.RecordResult(It.IsAny<TestResult>())).Callback<TestResult>(results.Enqueue);
        handle.Setup(value => value.RecordStart(It.IsAny<TestCase>())).Callback<TestCase>(started.Enqueue);
        handle.Setup(value => value.RecordEnd(It.IsAny<TestCase>(), It.IsAny<TestOutcome>())).Callback<TestCase, TestOutcome>((test, _) => ended.Enqueue(test));
        return handle;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "rust-stable-tests-" + Guid.NewGuid().ToString("N"));

        public Fixture()
        {
            Directory.CreateDirectory(Path.Combine(_directory, "src"));
            Directory.CreateDirectory(Path.Combine(_directory, ".cargo"));
            File.WriteAllText(Path.Combine(_directory, ".cargo", "config.toml"), "[build]\ntarget-dir = \"build-out\"\n");
            File.WriteAllText(Path.Combine(_directory, "Cargo.toml"), "[package]\nname = \"stable_tests\"\nversion = \"0.1.0\"\nedition = \"2021\"\n");
            File.WriteAllText(Path.Combine(_directory, "build.rs"), "fn main() { println!(\"cargo:rerun-if-env-changed=CARGO_INCREMENTAL\"); std::fs::write(\"cargo-incremental.txt\", std::env::var(\"CARGO_INCREMENTAL\").unwrap_or_default()).unwrap(); }");
            File.WriteAllText(Path.Combine(_directory, "src", "lib.rs"), "#[test] fn passes() { std::thread::sleep(std::time::Duration::from_millis(100)); }\n#[test] fn fails() { std::thread::sleep(std::time::Duration::from_millis(100)); panic!(\"intentional\"); }\n#[test] #[ignore = \"sentinel must not execute\"] fn ignored() { panic!(\"ignored body executed\"); }\n#[test] fn wait_forever() { loop { std::thread::sleep(std::time::Duration::from_secs(60)); } }\n");
        }

        public string CargoIncrementalMode => File.ReadAllText(Path.Combine(_directory, "cargo-incremental.txt"));

        public async Task<TestCase[]> DiscoverAsync()
        {
            var manifest = (PathEx)Path.Combine(_directory, "Cargo.toml");
            var snapshot = new CargoTestContainerSnapshot(new ToolchainService(TestHelpers.Telemetry, TestHelpers.LoggerFactory), TestHelpers.Logger);
            var paths = await snapshot.CreateAsync(new[] { manifest, }, _ => Task.FromResult(new BuildTargetInfo { Profile = "dev", TestExecutionEnvironment = string.Empty, }), default);
            paths.Should().OnlyContain(path => ((string)path).Contains("build-out"));
            var sink = new SpyTestCaseDiscoverySink();
            new TestDiscoverer().DiscoverTests(paths.Select(path => (string)path), Mock.Of<IDiscoveryContext>(), Mock.Of<IMessageLogger>(), sink);
            return sink.TestCases.ToArray();
        }

        public void Dispose() => Directory.Delete(_directory, true);
    }
}
