using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.TestAdapter.Cargo;

[Export(typeof(IToolchainService))]
[PartCreationPolicy(CreationPolicy.Shared)]
public sealed class ToolchainService : IToolchainService
{
    private readonly IFeatureUsageTelemetry _telemetry;
    private readonly MelLogger _logger;
    private readonly MelLogger _processLogger;
    private readonly MelLogger _buildJsonOutputParserLogger;

    [ImportingConstructor]
    public ToolchainService(
        [Import] IFeatureUsageTelemetry telemetry,
        [Import] ILoggerFactory loggerFactory)
    {
        _telemetry = EnsureArg.IsNotNull(telemetry, nameof(telemetry));
        loggerFactory = EnsureArg.IsNotNull(loggerFactory, nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger(typeof(ToolchainService).FullName);
        _processLogger = loggerFactory.CreateLogger(typeof(ProcessRunner).FullName);
        _buildJsonOutputParserLogger =
            loggerFactory.CreateLogger(typeof(BuildJsonOutputParser).FullName);
    }

    internal ToolchainService(
        IFeatureUsageTelemetry telemetry,
        MelLogger logger,
        MelLogger processLogger)
        : this(telemetry, logger, processLogger, logger)
    {
    }

    private ToolchainService(
        IFeatureUsageTelemetry telemetry,
        MelLogger logger,
        MelLogger processLogger,
        MelLogger buildJsonOutputParserLogger)
    {
        _telemetry = EnsureArg.IsNotNull(telemetry, nameof(telemetry));
        _logger = EnsureArg.IsNotNull(logger, nameof(logger));
        _processLogger =
            EnsureArg.IsNotNull(processLogger, nameof(processLogger));
        _buildJsonOutputParserLogger = EnsureArg.IsNotNull(
            buildJsonOutputParserLogger,
            nameof(buildJsonOutputParserLogger));
    }

    /// <summary>
    /// Not finding cargo.exe is a catastrophic error. Hence in prereq checks.
    /// </summary>
    public PathEx GetCargoExePath()
    {
        var cargoExePath = (PathEx)Constants.CargoExe.FindInPath();

        _logger.LogInformation(
            new EventId(1, "CargoExecutableResolved"),
            "... using {ExecutableName} from '{ExecutablePath}'.",
            Constants.CargoExe,
            cargoExePath);
        return cargoExePath;
    }

    public async Task<bool> BuildAsync(BuildTargetInfo bti, BuildOutputSinks bos, CancellationToken ct)
    {
        var success = await ExecuteOperationAsync(
            UsageOperation.CargoBuild,
            "build",
            bti.ManifestPath,
            arguments: $"build --manifest-path \"{bti.ManifestPath}\" --profile {bti.Profile} --message-format json {bti.AdditionalBuildArgs}",
            outputPane: bos.OutputSink,
            buildMessageReporter: bos.BuildActionProgressReporter,
            outputPreprocessor: x => BuildJsonOutputParser.Parse(
                bti.WorkspaceRoot,
                x,
                _buildJsonOutputParserLogger),
            ct: ct);

        if (success)
        {
            var w = await GetWorkspaceAsync(bti.ManifestPath, ct);
            var testContainers = w.Packages.SelectMany(p => p.GetTestContainers(bti.Profile));
            w.TargetDirectory.MakeProfilePath(bti.Profile).CleanTestContainers(testContainers.Select(x => x.Container));
            var tasks = testContainers
                .Select(x => x.Container.WriteTestContainerAsync(x.Target.Parent.ManifestPath, w.TargetDirectory, bti.AdditionalTestDiscoveryArguments, bti.AdditionalTestExecutionArguments, bti.TestExecutionEnvironment, bti.Profile, Array.Empty<PathEx>(), ct, x.Target.GetTestTargetId()));
            await Task.WhenAll(tasks);
        }

        return success;
    }

    public Task<bool> CleanAsync(BuildTargetInfo bti, BuildOutputSinks bos, CancellationToken ct)
    {
        return ExecuteOperationAsync(
            UsageOperation.CargoClean,
            "clean",
            bti.ManifestPath,
            arguments: $"clean --manifest-path \"{bti.ManifestPath}\" --profile {bti.Profile}",
            outputPane: bos.OutputSink,
            buildMessageReporter: bos.BuildActionProgressReporter,
            outputPreprocessor: OutputPreprocessorForCargoToolsWithoutJsonOutput,
            ct: ct);
    }

    public async Task<PathEx?> BuildExecutableAsync(Workspace.Target target, string[] arguments, IBuildOutputSink outputPane, CancellationToken ct)
    {
        PathEx? executable = null;
        await TrackOperationAsync(
            UsageOperation.CargoBuild,
            ct,
            async () =>
            {
                var manifest = target.Parent.ManifestPath;
                var redirector = new BuildOutputRedirector(
                    outputPane,
                    manifest.GetDirectoryName(),
                    null,
                    line => line.TrimStart().StartsWith("{", StringComparison.Ordinal)
                        ? Array.Empty<BuildMessage>() : OutputPreprocessorForCargoToolsWithoutJsonOutput(line));
                outputPane.Clear();
                redirector.WriteLineWithoutProcessing($"Cargo build for debugging ({manifest})");

                // Incremental PDBs can retain checksums from earlier source revisions.
                using var process = ProcessRunner.Run(
                    GetCargoExePath(),
                    arguments.Concat(new[] { "--message-format=json-render-diagnostics" }),
                    manifest.GetDirectoryName(),
                    new Dictionary<string, string> { ["CARGO_INCREMENTAL"] = "0" },
                    false,
                    redirector,
                    cancellationToken: ct);
                var exitCode = await process;
                if (exitCode == 0)
                {
                    executable = BuildJsonOutputParser.FindExecutable(process.StandardOutputLines, target);
                }

                redirector.WriteLineWithoutProcessing($"Cargo exited with code {exitCode}.");
                return executable.HasValue;
            });
        return executable;
    }

    public Task<bool> RunClippyAsync(BuildTargetInfo bti, BuildOutputSinks bos, CancellationToken ct)
    {
        return ExecuteOperationAsync(
            UsageOperation.CargoClippy,
            "Clippy",
            bti.ManifestPath,
            arguments: $"clippy --manifest-path \"{bti.ManifestPath}\" --profile {bti.Profile} {bti.AdditionalBuildArgs}",
            outputPane: bos.OutputSink,
            buildMessageReporter: bos.BuildActionProgressReporter,
            outputPreprocessor: OutputPreprocessorForCargoToolsWithoutJsonOutput,
            ct: ct);
    }

    public Task<bool> RunFmtAsync(BuildTargetInfo bti, BuildOutputSinks bos, CancellationToken ct)
    {
        return ExecuteOperationAsync(
            UsageOperation.CargoFormat,
            "Fmt",
            bti.ManifestPath,
            arguments: $"fmt --manifest-path \"{bti.ManifestPath}\" {bti.AdditionalBuildArgs}",
            outputPane: bos.OutputSink,
            buildMessageReporter: bos.BuildActionProgressReporter,
            outputPreprocessor: OutputPreprocessorForCargoToolsWithoutJsonOutput,
            ct: ct);
    }

    public Task<bool> RunCargoCommandAsync(string verb, PathEx manifestPath, string[] arguments, IBuildOutputSink outputPane, CancellationToken ct)
    {
        UsageOperation? operation = verb switch
        {
            "build" => UsageOperation.CargoBuild,
            "clean" => UsageOperation.CargoClean,
            "clippy" => UsageOperation.CargoClippy,
            "fmt" => UsageOperation.CargoFormat,
            _ => null,
        };
        return operation.HasValue
            ? TrackOperationAsync(operation.Value, ct, () => RunCargoCommandCoreAsync(verb, manifestPath, arguments, outputPane, ct))
            : RunCargoCommandCoreAsync(verb, manifestPath, arguments, outputPane, ct);
    }

    public Task<Workspace> GetWorkspaceAsync(PathEx manifestPath, CancellationToken ct)
        => GetWorkspaceAsync(manifestPath, null, ct);

    public async Task<Workspace> GetWorkspaceAsync(PathEx manifestPath, string toolchain, CancellationToken ct)
    {
        var cargoFullPath = GetCargoExePath();

        try
        {
            using var proc = await ProcessRunner.RunWithLogging(
                cargoFullPath,
                new[] { toolchain, "metadata", "--no-deps", "--format-version", "1", "--manifest-path", manifestPath, "--offline" },
                manifestPath.GetDirectoryName(),
                ImmutableDictionary<string, string>.Empty,
                ct,
                _processLogger);
            var w = JsonConvert.DeserializeObject<Workspace>(string.Join(string.Empty, proc.StandardOutputLines));
            return AddRootPackageIfNecessary(w, manifestPath);
        }
        catch (Exception e)
        {
            _logger.LogError(
                new EventId(2, "WorkspaceMetadataFailed"),
                e,
                "Unable to obtain metadata for file {ManifestPath}.",
                manifestPath);
            throw;
        }
    }

    public Task<IEnumerable<Task<TestSuiteInfo>>> GetTestSuiteInfoAsync(PathEx testContainerPath, string profile, CancellationToken ct)
        => GetTestSuiteInfoAsync(testContainerPath, profile, ct, forDebugging: false);

    public async Task<IEnumerable<Task<TestSuiteInfo>>> GetTestSuiteInfoAsync(PathEx testContainerPath, string profile, CancellationToken ct, bool forDebugging)
    {
        var container = await testContainerPath.ReadTestContainerAsync(ct);
        return await GetTestSuiteInfoAsync(container, profile, ct, forDebugging);
    }

    public async Task<IEnumerable<Task<TestSuiteInfo>>> GetTestSuiteInfoAsync(TestContainer tc, string profile, CancellationToken ct, bool forDebugging)
    {
        var cargoFullPath = GetCargoExePath();
        _logger.LogInformation(
            new EventId(3, "TestSuiteDiscoveryStarted"),
            "GetTestSuiteInfoAsync: Finding tests for {TestContainerPath}",
            tc.ThisPath);

        try
        {
            var workingDir = tc.Manifest.GetDirectoryName();
            var cargoVersion = await ToolchainServiceExtensions.GetCommandOutputSingleLine("cargo", "--version", workingDir, ct);
            _logger.LogInformation(
                new EventId(4, "CargoVersionResolved"),
                "Using: {CargoVersion}",
                cargoVersion);
            var rustcVersion = await ToolchainServiceExtensions.GetCommandOutputSingleLine("test", "--version", workingDir, ct);
            _logger.LogInformation(
                new EventId(5, "RustCompilerVersionResolved"),
                "Using: {RustCompilerVersion}",
                rustcVersion);

            var args = new[] { "test", "--no-run", "--message-format=json", "--manifest-path", tc.Manifest, "--profile", profile }
                .Concat(tc.AdditionalTestDiscoveryArguments.FromNullSeparatedArray())
                .ToArray();

            // Incremental PDBs can retain source checksums from earlier revisions.
            var buildEnvironment = forDebugging
                ? ImmutableDictionary<string, string>.Empty.Add("CARGO_INCREMENTAL", "0")
                : ImmutableDictionary<string, string>.Empty;
            using var proc = await ProcessRunner.RunWithLogging(
                cargoFullPath,
                args,
                workingDir,
                buildEnvironment,
                ct,
                _processLogger);

            var artifacts = TestExecutableArtifact.Parse(proc.StandardOutputLines)
                .Where(artifact => tc.TargetId == null || artifact.TargetId == tc.TargetId)
                .GroupBy(artifact => artifact.TargetId)
                .Select(group => group.Single())
                .OrderBy(artifact => (string)artifact.Executable.GetFileName(), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (artifacts.Length == 0)
            {
                var e = new InvalidOperationException(string.Format("Cargo produced no structured test executable artifacts. Command line '{0}'. Exit code: {1}", proc.Arguments, proc.ExitCode));
                _logger.LogError(
                    new EventId(6, "TestArtifactsMissing"),
                    e,
                    "Cargo produced no structured test executable artifacts. Command line '{Arguments}'. Exit code: {ExitCode}",
                    proc.Arguments,
                    proc.ExitCode);
                throw e;
            }

            tc.TestExes = artifacts.Select(artifact => artifact.Executable).ToArray();
            return artifacts.Select(async artifact => await GetTestSuiteInfoFromOneTestExeAsync(tc, artifact, ct));
        }
        catch (Exception e)
        {
            _logger.LogError(
                new EventId(8, "TestSuiteMetadataFailed"),
                e,
                "Unable to obtain metadata for file {ManifestPath}.",
                tc.Manifest);
            throw;
        }
    }

    private BuildMessage[] OutputPreprocessorForCargoToolsWithoutJsonOutput(string msg) => new[] { new StringBuildMessage { Message = msg } };

    private async Task<TestSuiteInfo> GetTestSuiteInfoFromOneTestExeAsync(TestContainer container, TestExecutableArtifact artifact, CancellationToken ct)
    {
        var workspaceRoot = container.Manifest.GetDirectoryName();
        using var proc = await ProcessRunner.RunWithLogging(
            artifact.Executable,
            new[] { "--list", "--format", "pretty", "--color", "never" },
            workspaceRoot,
            ImmutableDictionary<string, string>.Empty,
            ct,
            _processLogger);

        var names = LibtestProtocol.ParseListing(proc.StandardOutputLines);
        using var ignored = await ProcessRunner.RunWithLogging(
            artifact.Executable,
            new[] { "--list", "--ignored", "--format", "pretty", "--color", "never" },
            workspaceRoot,
            ImmutableDictionary<string, string>.Empty,
            ct,
            _processLogger);
        var ignoredNames = new HashSet<string>(LibtestProtocol.ParseListing(ignored.StandardOutputLines), StringComparer.Ordinal);
        var tests = names.Select(name => new TestSuiteInfo.TestInfo
        {
            FQN = name,
            Type = TestType.Test,
            Skipped = ignoredNames.Contains(name),
            SourcePath = artifact.Source,
        });

        return new TestSuiteInfo
        {
            Container = container,
            Exe = artifact.Executable,
            TargetId = artifact.TargetId,
            Tests = new Collection<TestSuiteInfo.TestInfo>(tests.ToList()),
        };
    }

    private static Workspace AddRootPackageIfNecessary(Workspace w, PathEx manifestPath)
    {
        var p = w.Packages.FirstOrDefault(p => p.ManifestPath.GetFullPath() == manifestPath.GetFullPath());
        if (p == null)
        {
            // NOTE: Means this is the root Workspace Cargo.toml that is not a package.
            var p1 =
                new Workspace.Package
                {
                    ManifestPath = manifestPath,
                    Name = Workspace.Package.RootPackageName,
                };
            w.Packages.Add(p1);
        }

        return w;
    }

    private async Task<bool> RunCargoCommandCoreAsync(string verb, PathEx manifestPath, string[] arguments, IBuildOutputSink outputPane, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = manifestPath.GetDirectoryName();
        var raw = verb is not ("clippy" or "fmt");
        var redirector = new BuildOutputRedirector(outputPane, directory, null, OutputPreprocessorForCargoToolsWithoutJsonOutput, raw);
        outputPane.Clear();
        redirector.WriteLineWithoutProcessing($"Cargo {verb} ({manifestPath})");
        using var process = ProcessRunner.Run(GetCargoExePath(), arguments, directory, null, false, redirector, cancellationToken: ct);
        try
        {
            var exitCode = await process;
            redirector.WriteLineWithoutProcessing($"Cargo exited with code {exitCode}.");
            return exitCode == 0;
        }
        catch (OperationCanceledException)
        {
            redirector.WriteLineWithoutProcessing("Cargo command canceled.");
            throw;
        }
    }

    private async Task<bool> ExecuteOperationAsync(
        UsageOperation operation,
        string opName,
        PathEx filePath,
        string arguments,
        IBuildOutputSink outputPane,
        Func<BuildMessage, Task> buildMessageReporter,
        Func<string, BuildMessage[]> outputPreprocessor,
        CancellationToken ct)
    {
        return await TrackOperationAsync(
            operation,
            ct,
            async () =>
            {
                outputPane.Clear();
                var cargoFullPath = GetCargoExePath();
                return await RunAsync(
                    cargoFullPath,
                    opName,
                    arguments,
                    filePath.GetDirectoryName(),
                    redirector: new BuildOutputRedirector(outputPane, (PathEx)Path.GetDirectoryName(filePath), buildMessageReporter, outputPreprocessor),
                    ct: ct);
            });
    }

    private async Task<bool> TrackOperationAsync(
        UsageOperation operation,
        CancellationToken ct,
        Func<Task<bool>> execute)
    {
        var duration = Stopwatch.StartNew();
        try
        {
            var succeeded = await execute();
            var outcome = ct.IsCancellationRequested
                ? UsageOutcome.Cancelled
                : succeeded ? UsageOutcome.Succeeded : UsageOutcome.Failed;
            _telemetry.Track(operation, outcome, duration.Elapsed);
            return succeeded;
        }
        catch (OperationCanceledException)
        {
            _telemetry.Track(operation, UsageOutcome.Cancelled, duration.Elapsed);
            throw;
        }
        catch (Exception)
        {
            _telemetry.Track(operation, UsageOutcome.Failed, duration.Elapsed);
            throw;
        }
    }

    private static async Task<bool> RunAsync(PathEx exeFullPath, string opName, string arguments, PathEx workingDir, ProcessOutputRedirector redirector, CancellationToken ct)
    {
        EnsureArg.IsNotEmptyOrWhiteSpace(arguments, nameof(arguments));

        var cargoVersion = await ToolchainServiceExtensions.GetCommandOutputSingleLine("cargo", "--version", workingDir, ct);
        var toolVersion = await ToolchainServiceExtensions.GetCommandOutputSingleLine(opName, "--version", workingDir, ct);

        redirector?.WriteLineWithoutProcessing($"");
        redirector?.WriteLineWithoutProcessing($"==== Build step: Started ====");
        redirector?.WriteLineWithoutProcessing($"        Using : {cargoVersion}");
        redirector?.WriteLineWithoutProcessing($"        Using : {toolVersion}");
        redirector?.WriteLineWithoutProcessing($"         Path : {exeFullPath}");
        redirector?.WriteLineWithoutProcessing($"    Arguments : {arguments}");
        redirector?.WriteLineWithoutProcessing($"   WorkingDir : {workingDir}");
        redirector?.WriteLineWithoutProcessing($"");

        return await exeFullPath.RunAsync(
            arguments,
            workingDir,
            redirector,
            finishedMsg: "==== Build step: Finished ====\n",
            cancelledMsg: "====  Build step canceled ====\n",
            ct);
    }
}

public sealed class BuildOutputRedirector : ProcessOutputRedirector
{
    private readonly IBuildOutputSink _outputPane;
    private readonly PathEx _rootPath;
    private readonly Func<BuildMessage, Task> _buildMessageReporter;
    private readonly Func<string, BuildMessage[]> _jsonProcessor;
    private readonly bool _raw;

    public BuildOutputRedirector(IBuildOutputSink outputPane, PathEx rootPath, Func<BuildMessage, Task> buildMessageReporter, Func<string, BuildMessage[]> jsonProcessor, bool raw = false)
    {
        _outputPane = outputPane;
        _rootPath = rootPath;
        _buildMessageReporter = buildMessageReporter;
        _jsonProcessor = jsonProcessor;
        _raw = raw;
    }

    public override void WriteErrorLine(string line)
    {
        WriteErrorLineWithoutProcessing(line);
    }

    public override void WriteErrorLineWithoutProcessing(string line)
    {
        WriteLineWithoutProcessing(line);
    }

    public override void WriteLine(string line)
    {
        if (_raw)
        {
            WriteLineWithoutProcessing(line);
        }
        else
        {
            WriteLineCore(line, _jsonProcessor);
        }
    }

    public override void WriteLineWithoutProcessing(string line)
    {
        StringBuildMessage message = _raw ? new RawBuildMessage() : new StringBuildMessage();
        message.Message = line;
        _outputPane.WriteLine(_rootPath, _buildMessageReporter, message);
    }

    private void WriteLineCore(string jsonLine, Func<string, BuildMessage[]> jsonProcessor, bool raw = false)
    {
        var lines = jsonProcessor(jsonLine);
        Array.ForEach(
            lines,
            l =>
            {
                _outputPane.WriteLine(_rootPath, _buildMessageReporter, l);
            });
    }
}
