using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.Shell;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Workspace;
using Microsoft.VisualStudio.Workspace.Debug;
using static Microsoft.VisualStudio.VSConstants;
using static Microsoft.VisualStudio.Workspace.Debug.LaunchConfigurationConstants;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.Debugger;

// TODO: Workaround for https://github.com/kitamstudios/rust-analyzer.vs/issues/24. Just implementing LaunchDebugTargetProviderOptions.IsRuntimeSupportContext should be enough but it does not work, for now setting priority to low.
[ExportLaunchDebugTarget(LaunchDebugTargetProviderOptions.IsRuntimeSupportContext, ProviderType, new[] { ".exe" }, ProviderPriority.Lowest)]
public sealed class DebugLaunchTargetProvider : ILaunchDebugTargetProvider
{
    private readonly Func<PathEx, CancellationToken, Task<(PathEx Bin, PathEx Lib)>>
        _getBinAndLibPathsAsync;

    private readonly Func<string, bool> _fileExists;

    private readonly Action<IServiceProvider, VsDebugTargetInfo> _launchDebugger;

    private readonly Func<string, string, Task> _showMessageBoxAsync;

    public DebugLaunchTargetProvider()
        : this(
            File.Exists,
            VsCommon.ShowMessageBoxAsync,
            ToolchainServiceExtensions.GetBinAndLibPathsAsync,
            VsShellUtilities.LaunchDebugger)
    {
    }

    private DebugLaunchTargetProvider(
        Func<string, bool> fileExists,
        Func<string, string, Task> showMessageBoxAsync,
        Func<PathEx, CancellationToken, Task<(PathEx Bin, PathEx Lib)>>
            getBinAndLibPathsAsync,
        Action<IServiceProvider, VsDebugTargetInfo> launchDebugger)
    {
        _fileExists = fileExists;
        _showMessageBoxAsync = showMessageBoxAsync;
        _getBinAndLibPathsAsync = getBinAndLibPathsAsync;
        _launchDebugger = launchDebugger;
    }

    public const string ProviderType = "{72D3FCEF-1111-4266-B8DD-D3ED06E35A2B}";
    public static readonly Guid ProviderTypeGuid = new(ProviderType);

    [Import]
    public ILoggerFactory LoggerFactory { get; set; }

    [Import]
    public IFeatureUsageTelemetry UsageTelemetry { get; set; }

    [Import]
    public PrerequisiteAvailabilityPolicy AvailabilityPolicy { get; set; }

    [Import]
    public Lazy<IToolchainService> CargoService { get; set; }

    [Import]
    public IBuildOutputSink BuildOutput { get; set; }

    public void LaunchDebugTarget(IWorkspace workspaceContext, IServiceProvider serviceProvider, DebugLaunchActionContext debugLaunchActionContext)
    {
        if (!AvailabilityPolicy.IsReady(AutomaticRustPath.DebugRunPreparation))
        {
            return;
        }

        workspaceContext.JTF.Run(() => LaunchDebugTargetAsync(workspaceContext, serviceProvider, debugLaunchActionContext, default));
    }

    public bool SupportsContext(IWorkspace workspaceContext, string targetFilePath)
    {
        if (!AvailabilityPolicy.IsReady(AutomaticRustPath.DebugRunPreparation))
        {
            return false;
        }

        var path = GetWorkspacePath(workspaceContext.Location, targetFilePath);
        return IsCargoContextPath(path) && workspaceContext.JTF.Run(async () =>
            await workspaceContext.GetService<IMetadataService>().GetContainingPackageAsync((PathEx)path, default) != null);
    }

    private async Task LaunchDebugTargetAsync(IWorkspace workspaceContext, IServiceProvider serviceProvider, DebugLaunchActionContext context, CancellationToken ct)
    {
        var configuration = context.LaunchConfiguration;
        if (!AvailabilityPolicy.IsReady(AutomaticRustPath.DebugRunPreparation))
        {
            return;
        }

        var fileContext = context.ProjectFileContext;
        Logger.LogInformation(
            new EventId(5, "LaunchContextReceived"),
            "Open Folder launch keys: {Keys}. Project context: {HasContext}. File path: {HasFilePath}. Target: {HasTarget}.",
            string.Join(", ", configuration?.Keys?.OrderBy(key => key, StringComparer.Ordinal) ?? Enumerable.Empty<string>()),
            fileContext != null,
            !string.IsNullOrWhiteSpace(fileContext?.FilePath),
            !string.IsNullOrWhiteSpace(fileContext?.Target));
        var program = GetString(configuration, ProgramKey);
        var project = GetString(configuration, ProjectKey);
        var root = workspaceContext.Location;
        var paths = IsGeneric(program) ? new[] { fileContext?.FilePath, IsWorkspaceRoot(root, project) ? null : project } : new[] { program };
        if (!IsNativeLaunch(configuration) ||
            paths.Any(path => !IsGeneric(path) && !IsCargoContextPath(GetWorkspacePath(root, path))))
        {
            return;
        }

        var operation = configuration?.ContainsKey(NoDebugKey) == true &&
            GetValue(configuration, NoDebugKey) is null or true or "true"
            ? UsageOperation.LaunchRun
            : UsageOperation.LaunchDebug;
        await TrackLaunchAsync(
            operation,
            () => LaunchDebugTargetCoreAsync(workspaceContext, serviceProvider, context, operation, ct));
    }

    private async Task<bool> LaunchDebugTargetCoreAsync(
        IWorkspace workspaceContext,
        IServiceProvider serviceProvider,
        DebugLaunchActionContext context,
        UsageOperation operation,
        CancellationToken ct)
    {
        const string chooseTarget = "Open the executable's Rust entry file and select Current Document, set its Cargo.toml as the startup item, or select a named Rust launch target for a package with multiple executables.";
        var configuration = context.LaunchConfiguration;
        try
        {
            var (target, explicitConfiguration, settingsPath) = await ResolveTargetAsync(workspaceContext, serviceProvider, context, ct);
            if (target == null)
            {
                await _showMessageBoxAsync("Visual Studio could not identify one Cargo executable for this launch.", chooseTarget);
                return false;
            }

            var package = target.Parent;
            var profile = GetProfile(workspaceContext, package.ManifestPath);
            var settings = workspaceContext.GetService<ISettingsService>();
            var buildDirectory = package.ManifestPath.GetDirectoryName();
            var artifact = explicitConfiguration ? target.GetPath(profile) : (PathEx?)null;
            string toolchain = null;
            if (!explicitConfiguration)
            {
                if (await HasUnsavedCargoSourcesAsync(workspaceContext, serviceProvider, buildDirectory, ct))
                {
                    await _showMessageBoxAsync("The selected Cargo package has unsaved edits.", "Save the edited Rust files and Cargo.toml, then retry the launch.");
                    return false;
                }

                var buildOptions = await GetSettingsAsync(SettingsInfo.TypeAdditionalBuildArguments, settings, settingsPath, package.ManifestPath);
                toolchain = CargoCommandArguments.GetToolchain(buildOptions, null);
                string[] arguments;
                try
                {
                    arguments = CargoCommandArguments.Create("build", package.ManifestPath, package.Name, target, profile, buildOptions, null, null);
                }
                catch (InvalidOperationException)
                {
                    await _showMessageBoxAsync("Additional Build Arguments conflict with the selected Cargo executable.", "Check Additional Build Arguments and retry the launch.");
                    return false;
                }

                if (arguments.Any(arg => arg == "--" || arg == "--message-format" || arg.StartsWith("--message-format=", StringComparison.Ordinal)))
                {
                    await _showMessageBoxAsync("The Cargo build arguments override the debugger's build output.", "Remove --message-format and arguments after -- from Additional Build Arguments and retry.");
                    return false;
                }

                artifact = await CargoService.Value.BuildExecutableAsync(target, arguments, BuildOutput, ct);
            }

            if (!artifact.HasValue || !_fileExists(artifact.Value))
            {
                Logger.LogInformation(new EventId(2, "LaunchExecutableNotFound"), "The selected Cargo build did not supply a launchable executable.");
                await _showMessageBoxAsync("The selected Cargo executable is unavailable.", "See Output > Build, fix any build errors, and check the selected Cargo target and profile.");
                return false;
            }

            var launchArgs = GetValue(configuration, ArgsKey) switch
            {
                string commandLine => commandLine,
                IEnumerable<object> values => string.Join(" ", values.OfType<string>().Select(ProcessRunner.EncodeChildArgument)),
                _ => null,
            };
            var args = string.IsNullOrWhiteSpace(launchArgs) ? await ReadDebuggerSettingAsync(SettingsInfo.TypeCommandLineArguments) : launchArgs;
            var env = (await ReadDebuggerSettingAsync(SettingsInfo.TypeDebuggerEnvironment)).OverrideProcessEnvironment();
            ApplyLaunchEnvironment(env, GetValue(configuration, EnvKey));
            var workingDirectory = GetString(configuration, CurrentDirKey)
                ?? await ReadDebuggerSettingAsync(SettingsInfo.TypeDebuggerWorkingDirectory);
            var artifactDirectory = artifact.Value.GetDirectoryName();
            var profileDirectory = target.IsExample() ? artifactDirectory.GetDirectoryName() : artifactDirectory;
            var noDebugFlag = operation == UsageOperation.LaunchRun ? __VSDBGLAUNCHFLAGS.DBGLAUNCH_NoDebug : 0;

            Logger.LogInformation(
                new EventId(3, "LaunchTargetPrepared"),
                "Prepared native Cargo launch. Built by launch provider: {BuiltForLaunch}.",
                !explicitConfiguration);

            var binLibPaths = toolchain == null
                ? await _getBinAndLibPathsAsync(explicitConfiguration ? package.WorkspaceRoot : buildDirectory, ct)
                : await ToolchainServiceExtensions.GetBinAndLibPathsAsync(buildDirectory, toolchain, ct);
            var info = new VsDebugTargetInfo
            {
                dlo = DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
                bstrExe = artifact.Value,
                bstrCurDir = string.IsNullOrWhiteSpace(workingDirectory)
                    ? explicitConfiguration ? artifactDirectory : buildDirectory
                    : workingDirectory,
                bstrArg = args,
                bstrEnv = env.PrependToPathInEnviroment(
                        profileDirectory + "deps",
                        profileDirectory,
                        binLibPaths.Lib,
                        binLibPaths.Bin).ToEnvironmentBlock(),
                bstrOptions = null,
                bstrPortName = null,
                bstrMdmRegisteredName = null,
                bstrRemoteMachine = null,
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<VsDebugTargetInfo>(),
                grfLaunch = (uint)(noDebugFlag | __VSDBGLAUNCHFLAGS.DBGLAUNCH_Silent | __VSDBGLAUNCHFLAGS.DBGLAUNCH_StopDebuggingOnEnd),
                fSendStdoutToOutputWindow = 0,
                clsidCustom = DebugEnginesGuids.NativeOnly_guid,
            };

            _launchDebugger(serviceProvider, info);
            return true;

            Task<string> ReadDebuggerSettingAsync(string type) => explicitConfiguration
                ? settings.GetAsync(type, settingsPath)
                : GetSettingsAsync(type, settings, settingsPath, package.ManifestPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException e) when (e.HasExitCode())
        {
            await _showMessageBoxAsync("Cargo could not read the selected project.", "Check the selected Cargo.toml and toolchain, then try Cargo Build before launching again.");
            return false;
        }
        catch (Exception)
        {
            Logger.LogError(
                new EventId(4, "LaunchFailed"),
                "Operation '{Operation}' failed unexpectedly.",
                "DebugLaunchTargetProvider.LaunchDebugTargetAsync");
            throw;
        }
    }

    private async Task TrackLaunchAsync(
        UsageOperation operation,
        Func<Task<bool>> launch)
    {
        var duration = Stopwatch.StartNew();
        try
        {
            var succeeded = await launch();
            UsageTelemetry.Track(
                operation,
                succeeded ? UsageOutcome.Succeeded : UsageOutcome.Failed,
                duration.Elapsed);
        }
        catch (OperationCanceledException)
        {
            UsageTelemetry.Track(operation, UsageOutcome.Cancelled, duration.Elapsed);
            throw;
        }
        catch (Exception)
        {
            UsageTelemetry.Track(operation, UsageOutcome.Failed, duration.Elapsed);
            throw;
        }
    }

    private async Task<(Workspace.Target Target, bool ExplicitConfiguration, PathEx SettingsPath)> ResolveTargetAsync(
        IWorkspace workspace, IServiceProvider services, DebugLaunchActionContext context, CancellationToken ct)
    {
        var configuration = context.LaunchConfiguration;
        var fileContext = context.ProjectFileContext;
        var metadata = workspace.GetService<IMetadataService>();
        var root = workspace.Location;
        var program = GetString(configuration, ProgramKey);
        var project = GetString(configuration, ProjectKey);
        var name = GetString(configuration, NameKey);
        var programPath = GetWorkspacePath(root, program);
        var projectPath = GetWorkspacePath(root, project);
        var typedPath = GetWorkspacePath(root, fileContext?.FilePath);
        var knownTargets = new List<Workspace.Target>();
        var launchSelectors = new[]
        {
            (ProjectTargetKey, GetString(configuration, ProjectTargetKey)),
            ("contextTarget", fileContext?.Target),
            (TargetKey, GetString(configuration, TargetKey)),
            (NameKey, name),
        };
        if (programPath != null && ((PathEx)programPath).IsManifest() && IsQualifiedName(name))
        {
            var package = await metadata.GetContainingPackageAsync((PathEx)programPath, ct);
            var target = package?.Targets.SingleOrDefault(t => t.IsRunnable && t.QualifiedTargetFileName == name);
            if (target != null)
            {
                return (target, true, (PathEx?)projectPath == target.SourcePath ? target.SourcePath : package.ManifestPath);
            }

            if (package != null)
            {
                knownTargets.AddRange(package.Targets);
            }

            return Unresolved("explicit-target");
        }

        var selectors = launchSelectors.Where(selector => selector.Item1 != NameKey || IsQualifiedName(name)).Select(selector => selector.Item2)
            .Where(value => !IsGeneric(value)).Distinct(StringComparer.Ordinal).ToArray();
        var workspaceProject = IsWorkspaceRoot(root, project);
        var bareProjectAlias = IsManifestName(project) && typedPath != null && ((PathEx)typedPath).IsManifest() &&
            (PathEx?)typedPath != (PathEx?)projectPath && !_fileExists(projectPath);
        var paths = new[] { fileContext?.FilePath, workspaceProject || bareProjectAlias ? null : project, program }
            .Where(value => !IsGeneric(value)).Select(value => GetWorkspacePath(root, value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0 && selectors.Length == 0 && !workspaceProject)
        {
            await workspace.JTF.SwitchToMainThreadAsync(ct);
            var active = (services?.GetService(typeof(SDTE)) as EnvDTE.DTE)?.ActiveDocument?.FullName;
            if (Path.IsPathRooted(active) && string.Equals(Path.GetExtension(active), ".rs", StringComparison.OrdinalIgnoreCase))
            {
                paths = new[] { GetWorkspacePath(root, active) };
            }
        }

        if (paths.Length == 0 || paths.Any(path => !IsCargoContextPath(path)))
        {
            return Unresolved("path");
        }

        IEnumerable<Workspace.Target> candidates = null;
        var hasPackageContext = false;
        foreach (var path in paths)
        {
            var cargoPath = (PathEx)path;
            var package = await metadata.GetContainingPackageAsync(cargoPath, ct);
            if (package == null)
            {
                return Unresolved("package");
            }

            hasPackageContext |= package.IsPackage;
            var packages = package.IsPackage ? new[] { package } : package.Parent.Packages.Where(member => member.IsPackage);
            var matches = packages.SelectMany(member => member.Targets)
                .Where(t => t.IsRunnable && GetWorkspacePath(root, t.Parent.ManifestPath) != null &&
                    (cargoPath.IsManifest() || t.SourcePath == cargoPath)).ToArray();
            knownTargets.AddRange(matches);
            candidates = candidates == null ? matches : candidates.Where(t => matches.Any(other =>
                t.Parent.ManifestPath == other.Parent.ManifestPath && t.Name == other.Name &&
                t.Kinds[0] == other.Kinds[0] && t.SourcePath == other.SourcePath));
        }

        var selected = candidates.Where(t => selectors.All(selector => MatchesTarget(workspace, t, selector, hasPackageContext))).Take(2).ToArray();
        if (selected.Length != 1)
        {
            return Unresolved(selected.Length > 1 ? "ambiguous" : "no-match");
        }

        var result = selected[0];
        var resultManifest = result.Parent.ManifestPath;
        return (result, false, (PathEx?)projectPath == resultManifest ? resultManifest : result.SourcePath);

        (Workspace.Target, bool, PathEx) Unresolved(string reason)
        {
            var inputs = launchSelectors.Concat(new[] { (ProjectKey, project), ("contextFilePath", fileContext?.FilePath), (ProgramKey, program), });
            Logger.LogInformation(
                new EventId(1, "LaunchTargetNotFound"),
                "No unique Cargo executable matched the Open Folder launch context ({Reason}). Input classifications: {Classifications}.",
                reason,
                string.Join(", ", inputs.Select(input => $"{input.Item1}={ClassifyInput(root, input.Item2, knownTargets)}")));
            return default;
        }
    }

    private static bool MatchesTarget(IWorkspace workspace, Workspace.Target target, string selector, bool hasPackageContext)
    {
        if (selector == target.QualifiedTargetFileName || selector == target.Name ||
            string.Equals(selector, target.TargetFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var path = (PathEx?)GetFullPath(workspace.Location, selector);
        if (!path.HasValue)
        {
            return false;
        }

        return path == target.Parent.ManifestPath || (hasPackageContext && IsManifestName(selector)) ||
            path == target.SourcePath || path == target.GetPath(GetProfile(workspace, target.Parent.ManifestPath));
    }

    private static string ClassifyInput(string root, string value, List<Workspace.Target> knownTargets)
    {
        if (IsGeneric(value) || IsWorkspaceRoot(root, value))
        {
            return "generic";
        }

        var path = (PathEx?)GetFullPath(root, value);
        if (knownTargets.Any(target => path == target.Parent.ManifestPath))
        {
            return "manifest-owner";
        }

        if (knownTargets.Any(target => path == target.SourcePath))
        {
            return "rust-source";
        }

        return Path.GetExtension((string)(path ?? default))?.ToLowerInvariant() switch
        {
            ".toml" => IsManifestName(value) ? "manifest-name" : "toml",
            ".rs" => "rs",
            ".exe" => "exe",
            _ => "unknown",
        };
    }

    private static bool IsManifestName(string value) => string.Equals(value, "Cargo.toml", StringComparison.OrdinalIgnoreCase);

    private static bool IsWorkspaceRoot(string root, string value) =>
        GetFullPath(root, value) is string path && string.Equals(
            path.TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static string GetProfile(IWorkspace workspace, PathEx manifest)
        => CargoCommandArguments.NormalizeProfile(workspace.GetProfile(manifest));

    private static bool IsQualifiedName(string value) => value?.StartsWith("[", StringComparison.Ordinal) == true;

    private static bool IsGeneric(string value) => string.IsNullOrWhiteSpace(value) ||
        value.Equals("Current Document", StringComparison.OrdinalIgnoreCase) ||
        value is "${file}" or "${debugInfo.fullTargetPath}";

    private static string GetWorkspacePath(string root, string value)
    {
        var path = GetFullPath(root, value);
        if (path == null)
        {
            return null;
        }

        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static string GetFullPath(string root, string value)
    {
        if (string.IsNullOrWhiteSpace(root) || IsGeneric(value))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(Path.GetFullPath(root), value));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsCargoContextPath(string path) => path != null && (((PathEx)path).IsManifest() || ((PathEx)path).IsRustFile());

    private static async Task<bool> HasUnsavedCargoSourcesAsync(IWorkspace workspace, IServiceProvider services, PathEx packageDirectory, CancellationToken ct)
    {
        await workspace.JTF.SwitchToMainThreadAsync(ct);
        var documents = (services?.GetService(typeof(SDTE)) as EnvDTE.DTE)?.Documents;
        if (documents != null)
        {
            foreach (EnvDTE.Document document in documents)
            {
                if (!document.Saved && IsCargoContextPath(GetWorkspacePath(packageDirectory, document.FullName)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNativeLaunch(IPropertySettings configuration)
    {
        var debugType = GetString(configuration, DebugTypeKey);
        var type = GetString(configuration, TypeKey);
        return (debugType == null || debugType.Equals(NativeOptionKey, StringComparison.OrdinalIgnoreCase)) &&
            (type == null || type.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("cppvsdbg", StringComparison.OrdinalIgnoreCase) ||
                type.Equals(NativeOptionKey, StringComparison.OrdinalIgnoreCase) ||
                (Guid.TryParse(type, out var provider) && provider == ProviderTypeGuid)) &&
            GetString(configuration, RemoteMachineKey) == null;
    }

    private static object GetValue(IPropertySettings configuration, string key)
    {
        return configuration != null && configuration.TryGetValue(key, out var value) ? value : null;
    }

    private static string GetString(IPropertySettings configuration, string key) =>
        GetValue(configuration, key) is string value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static Task<string> GetSettingsAsync(string type, ISettingsService settings, PathEx path, PathEx manifest)
    {
        if (path != manifest && string.IsNullOrWhiteSpace(settings.GetRaw(type, path)))
        {
            path = manifest;
        }

        return settings.GetAsync(type, path);
    }

    private static void ApplyLaunchEnvironment(IDictionary<string, string> environment, object overrides)
    {
        var values = overrides switch
        {
            string block => block.Contains('\0') ? block.ToNullSeparatedDictionary() : block.GetEnvironmentBlock().ToNullSeparatedDictionary(),
            IDictionary<string, string> map => map,
            IDictionary<string, object> map => map.ToDictionary(pair => pair.Key, pair => pair.Value as string),
            _ => null,
        };
        if (values != null)
        {
            foreach (var pair in values)
            {
                environment[pair.Key] = pair.Value ?? string.Empty;
            }
        }
    }

    private MelLogger Logger =>
        LoggerFactory.CreateLogger(typeof(DebugLaunchTargetProvider).FullName);
}
