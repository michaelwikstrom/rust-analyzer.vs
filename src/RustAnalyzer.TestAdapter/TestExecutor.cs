using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;

namespace KS.RustAnalyzer.TestAdapter;

[ExtensionUri(Constants.ExecutorUriString)]
public class TestExecutor : BaseTestExecutor, ITestExecutor
{
    private readonly IFeatureUsageTelemetry _telemetry;
    private readonly object _sync = new();
    private CancellationTokenSource _runCancellation;

    public TestExecutor()
        : this(FeatureUsageTelemetry.CreateForTestAdapter())
    {
    }

    public TestExecutor(IFeatureUsageTelemetry telemetry)
    {
        _telemetry = EnsureArg.IsNotNull(telemetry, nameof(telemetry));
    }

    public void RunTests(IEnumerable<TestCase> tests, IRunContext runContext, IFrameworkHandle frameworkHandle)
    {
        var selected = tests.ToArray();
        Run(selected.Select(test => (PathEx)test.Source).Distinct(), selected, runContext, frameworkHandle);
    }

    public override void RunTests(IEnumerable<PathEx> sources, IRunContext runContext, IFrameworkHandle frameworkHandle)
    {
        Run(sources, null, runContext, frameworkHandle);
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _runCancellation?.Cancel();
        }
    }

    public static TestCase[] ResolveSelected(IEnumerable<TestCase> selected, IEnumerable<TestCase> discovered)
    {
        var available = discovered.ToArray();
        return selected.Select(test =>
        {
            var target = test.GetPropertyValue(TestDiscovererCommon.TargetIdentityProperty, string.Empty);
            var name = test.GetPropertyValue(TestDiscovererCommon.RustNameProperty, string.Empty);
            var matches = available.Where(candidate => candidate.Source == test.Source && candidate.FullyQualifiedName == test.FullyQualifiedName && (string.IsNullOrEmpty(target) || candidate.GetPropertyValue(TestDiscovererCommon.TargetIdentityProperty, string.Empty) == target) && (string.IsNullOrEmpty(name) || candidate.GetPropertyValue(TestDiscovererCommon.RustNameProperty, string.Empty) == name)).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidDataException("The selected test is stale or has an ambiguous Cargo target. Rediscover tests and retry: " + test.FullyQualifiedName);
            }

            return matches[0];
        }).ToArray();
    }

    private void Run(IEnumerable<PathEx> sources, TestCase[] selected, IRunContext context, IFrameworkHandle handle)
    {
        using var cancellation = new CancellationTokenSource();
        lock (_sync)
        {
            if (_runCancellation != null)
            {
                throw new InvalidOperationException("A test run is already active.");
            }

            _runCancellation = cancellation;
        }

        var duration = Stopwatch.StartNew();
        try
        {
            ExecuteAsync(sources, selected, context, handle, cancellation.Token).GetAwaiter().GetResult();
            _telemetry.Track(UsageOperation.TestAdapterExecute, UsageOutcome.Succeeded, duration.Elapsed);
        }
        catch (Exception exception)
        {
            _telemetry.Track(UsageOperation.TestAdapterExecute, exception is OperationCanceledException ? UsageOutcome.Cancelled : UsageOutcome.Failed, duration.Elapsed);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                _runCancellation = null;
            }
        }
    }

    private async Task ExecuteAsync(IEnumerable<PathEx> sources, TestCase[] selected, IRunContext context, IFrameworkHandle handle, CancellationToken ct)
    {
        using var logging = new VSTestLoggingContext(handle, "Execution");
        var sourcePaths = sources.ToArray();
        if (selected == null)
        {
            logging.CreateLogger(typeof(TestExecutor)).LogInformation(new EventId(2, "SourceExecutionStarted"), "RunTests starting. Executing {SourceCount} sources.", sourcePaths.Length);
        }
        else
        {
            logging.CreateLogger(typeof(TestExecutor)).LogInformation(new EventId(1, "SelectedTestExecutionStarted"), "RunTests starting. Executing {TestCount} tests", selected.Length);
        }

        var processLogger = logging.CreateLogger(typeof(ProcessRunner));
        var forDebugging = context.IsBeingDebugged;
        var filter = context.GetTestCaseFilter(new[] { "FullyQualifiedName", "DisplayName" }, name => name == "FullyQualifiedName" ? TestCaseProperties.FullyQualifiedName : name == "DisplayName" ? TestCaseProperties.DisplayName : null);
        foreach (var source in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            var container = await source.ReadTestContainerAsync(ct);
            var suites = (await container.DiscoverTestCasesFromOneSourceAsync(_telemetry, logging.CreateLogger(typeof(TestDiscovererCommon)), logging.CreateLogger(typeof(ToolchainService)), processLogger, ct, forDebugging))
                .Select(suite => (suite.TSI, TCs: suite.TCs.ToArray())).ToArray();
            var discovered = suites.SelectMany(suite => suite.TCs).ToArray();
            var cases = selected == null ? discovered : ResolveSelected(selected.Where(test => test.Source == (string)source), discovered);
            var extra = LibtestProtocol.ValidateExecutionArguments(container.AdditionalTestExecutionArguments.FromNullSeparatedArray());
            foreach (var test in cases)
            {
                ct.ThrowIfCancellationRequested();
                if (filter != null && !filter.MatchTestCase(test, name => name == "FullyQualifiedName" ? test.FullyQualifiedName : name == "DisplayName" ? test.DisplayName : null))
                {
                    continue;
                }

                var target = test.GetPropertyValue(TestDiscovererCommon.TargetIdentityProperty, string.Empty);
                var suite = suites.Single(item => item.TSI.TargetId == target).TSI;
                var ignored = test.GetPropertyValue(TestDiscovererCommon.IgnoredProperty, false);
                var result = new TestResult(test) { DisplayName = test.FullyQualifiedName };
                var duration = Stopwatch.StartNew();
                handle.RecordStart(test);
                try
                {
                    if (!ignored && extra.Contains("--ignored"))
                    {
                        result.Outcome = TestOutcome.Skipped;
                    }
                    else
                    {
                        var name = test.GetPropertyValue(TestDiscovererCommon.RustNameProperty, string.Empty);
                        var arguments = new[] { "--exact", name, "--format", "pretty", "--color", "never" }.Concat(extra).ToArray();
                        var environment = container.TestExecutionEnvironment.OverrideProcessEnvironment();
                        string outcome;
                        var defaultIgnored = ignored && !extra.Contains("--ignored") && !extra.Contains("--include-ignored");
                        if (forDebugging && !defaultIgnored)
                        {
                            outcome = await DebugAsync(suite.Exe, container.Manifest.GetDirectoryName(), arguments, environment, name, handle, ct);
                        }
                        else
                        {
                            using var process = await ProcessRunner.RunWithLogging(suite.Exe, arguments, container.Manifest.GetDirectoryName(), environment, ct, processLogger, @throw: false);
                            ct.ThrowIfCancellationRequested();
                            var output = string.Join(Environment.NewLine, process.StandardOutputLines.Concat(process.StandardErrorLines));
                            result.Messages.Add(new TestResultMessage(TestResultMessage.StandardOutCategory, output));
                            outcome = LibtestProtocol.GetSingleOutcome(process.StandardOutputLines, name, process.ExitCode.Value);
                            if (outcome == "FAILED")
                            {
                                result.ErrorMessage = output;
                            }
                            else if (outcome.StartsWith("ignored, ", StringComparison.Ordinal))
                            {
                                result.ErrorMessage = outcome.Substring("ignored, ".Length);
                            }
                        }

                        result.Outcome = outcome == "ok" ? TestOutcome.Passed : outcome == "FAILED" ? TestOutcome.Failed : TestOutcome.Skipped;
                    }
                }
                catch (OperationCanceledException exception)
                {
                    result.Outcome = TestOutcome.Skipped;
                    result.ErrorMessage = exception.InnerException == null ? "Test execution was cancelled." : exception.Message;
                    throw;
                }
                catch (Exception exception)
                {
                    result.Outcome = TestOutcome.Failed;
                    result.ErrorMessage = exception.Message;
                }
                finally
                {
                    result.Duration = duration.Elapsed;
                    handle.RecordResult(result);
                    handle.RecordEnd(test, result.Outcome);
                }
            }
        }
    }

    private static async Task<string> DebugAsync(PathEx executable, PathEx directory, string[] arguments, IDictionary<string, string> environment, string name, IFrameworkHandle handle, CancellationToken ct)
    {
        var log = Path.Combine(Path.GetTempPath(), "rust-tools-test-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            ct.ThrowIfCancellationRequested();
            var pid = handle.LaunchProcessWithDebuggerAttached(executable, directory, ProcessRunner.GetArguments(arguments.Concat(new[] { "--logfile", log }), true), environment);
            if (pid <= 0)
            {
                throw new InvalidOperationException("The debugger did not return a test process ID.");
            }

            using var process = Process.GetProcessById(pid);
            _ = process.Handle;
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult(true);
            process.EnableRaisingEvents = true;
            await WaitForDebugExitAsync(exited.Task, Terminate, ct);
            return LibtestProtocol.GetDebugOutcome(File.Exists(log) ? File.ReadAllLines(log) : Array.Empty<string>(), name, process.ExitCode);

            void Terminate()
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (Exception exception) when ((exception is InvalidOperationException or Win32Exception) && process.HasExited)
                {
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(log);
            }
            catch (Exception exception) when (ct.IsCancellationRequested && (exception is IOException or UnauthorizedAccessException))
            {
            }
        }
    }

    private static async Task WaitForDebugExitAsync(Task exited, Action terminate, CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => cancelled.TrySetResult(true));
        if (await Task.WhenAny(exited, cancelled.Task) == cancelled.Task && !exited.IsCompleted)
        {
            try
            {
                terminate();
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                throw new OperationCanceledException("Test execution was interrupted because the debug process could not be terminated.", exception, ct);
            }
        }

        await exited;
        ct.ThrowIfCancellationRequested();
    }
}
