using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Community.VisualStudio.Toolkit;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Workspace;
using MelLogger = Microsoft.Extensions.Logging.ILogger;

namespace KS.RustAnalyzer.Shell;

public sealed class CargoCommands : IDisposable
{
    private readonly RustAnalyzerPackage _package;
    private readonly CmdServices _services;
    private readonly IVsRunningDocumentTable _documents;
    private readonly MelLogger _logger;
    private readonly CancellationToken _packageLifetime;
    private CancellationTokenSource _operation;

    public CargoCommands(RustAnalyzerPackage package, IVsRunningDocumentTable documents, MelLogger logger, CancellationToken packageLifetime)
    {
        _package = package;
        _services = new CmdServices(() => package);
        _documents = documents;
        _logger = logger;
        _packageLifetime = packageLifetime;
    }

    public bool CanExecute
    {
        get
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return _operation == null && !_packageLifetime.IsCancellationRequested &&
                PrerequisiteProcessState.Current.IsAvailable && _services.IsIdeInDesignMode();
        }
    }

    public bool HasContext(bool contextMenu)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return contextMenu ? GetSelectedPath() != null
            : GetActiveRustPath() != null || _services.FolderWorkspaceService.CurrentWorkspace != null ||
                (ErrorHandler.Succeeded(_services.Solution.GetSolutionInfo(out _, out var solutionPath, out _)) && !string.IsNullOrEmpty(solutionPath));
    }

    public async Task ExecuteAsync(string verb, bool contextMenu)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(_packageLifetime);
        if (!CanExecute)
        {
            return;
        }

        var path = contextMenu ? GetSelectedPath() : GetActiveRustPath();
        if (contextMenu && path == null)
        {
            return;
        }

        var workspace = _services.FolderWorkspaceService.CurrentWorkspace;
        var taskCenter = _package.GetService<SVsTaskStatusCenterService, IVsTaskStatusCenterService>();
        var handler = taskCenter.PreRegister(
            new TaskHandlerOptions { Title = $"Cargo {verb}", },
            new TaskProgressData { CanBeCanceled = true, });
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_packageLifetime, handler.UserCancellation);
        _operation = operation;
        var events = VS.Events.SolutionEvents;
        events.OnBeforeCloseSolution += Cancel;
        events.OnBeforeCloseFolder += CancelFolder;
        try
        {
            var task = RustAnalyzerPackage.JTF.RunAsync(() => ExecuteCoreAsync(verb, path, workspace, operation.Token));
            handler.RegisterTask(task.Task);
            await task;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Cargo {Verb} could not complete.", verb);
            await VsCommon.ShowInfoBarAsync(false, exception.Message);
        }
        finally
        {
            await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync();
            events.OnBeforeCloseSolution -= Cancel;
            events.OnBeforeCloseFolder -= CancelFolder;
            _operation = null;
        }
    }

    public void Dispose()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Cancel();
    }

    private void Cancel()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _operation?.Cancel();
    }

    private void CancelFolder(string folder)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Cancel();
    }

    private string GetSelectedPath()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var selected = VsCommon.GetSelectedItems().Take(2).ToArray();
        if (selected.Length != 1)
        {
            return null;
        }

        var path = selected[0].GetFullName();
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
        {
            return null;
        }

        var extension = Path.GetExtension(path);
        return Directory.Exists(path) || extension.Equals(".rs", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase) ||
            (extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) ? path : null;
    }

    private string GetActiveRustPath()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var path = _package.GetService<SDTE, EnvDTE.DTE>()?.ActiveDocument?.FullName;
        return Path.IsPathRooted(path) && Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private async Task ExecuteCoreAsync(string verb, string path, IWorkspace workspace, CancellationToken ct)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        var folder = workspace?.Location;
        var cargo = _services.ToolchainService;
        var output = _services.BuildOutputSink;
        var containingManifest = path == null ? null : VsCommon.FindContainingCargoManifest(path);
        var isRustFile = string.Equals(Path.GetExtension(path), ".rs", StringComparison.OrdinalIgnoreCase);
        var isDirectory = Directory.Exists(path);
        string[] solutionRoots = Array.Empty<string>();
        if (containingManifest == null && path != null && !isRustFile && !isDirectory)
        {
            await VsCommon.ShowInfoBarAsync(false, "The selected item does not have an associated Cargo manifest.");
            return;
        }

        if (containingManifest == null && folder == null)
        {
            solutionRoots = await VsCommon.GetSolutionCargoRootsAsync(_services.Solution, ct);
            if (isDirectory)
            {
                var prefix = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                solutionRoots = solutionRoots.Where(root => Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
        }

        var options = await Options.GetLiveInstanceAsync();
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        var settings = workspace?.GetService<ISettingsService>();
        var verbArgs = verb switch
        {
            "fmt" => options.DefaultCargoFmtArgs,
            "clippy" => options.DefaultCargoClippyArgs,
            _ => null,
        };
        await TaskScheduler.Default;
        var manifests = containingManifest != null ? new[] { (PathEx)containingManifest, }
            : folder == null ? solutionRoots.Select(root => (PathEx)Path.Combine(root, "Cargo.toml")).ToArray()
            : CargoTestContainerSnapshot.FindManifests(new[] { isDirectory ? path : folder, }, ct).ToArray();
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        var globalBuildArgs = options.AdditionalBuildArguments;
        var preferredToolchains = manifests.Distinct().Select(manifest => (Manifest: manifest, Toolchain:
            CargoCommandArguments.GetToolchain(GetBuildArguments(settings, (PathEx?)path, manifest, globalBuildArgs), verbArgs))).ToArray();
        var fallbackToolchains = settings?.GetBuildArgumentOverrides()
            .Append(globalBuildArgs)
            .Select(args => CargoCommandArguments.GetToolchain(args, verbArgs))
            .Append(null)
            .Distinct()
            .ToArray() ?? Array.Empty<string>();
        var metadata = new Dictionary<(PathEx Manifest, string Toolchain), Workspace>();

        await TaskScheduler.Default;
        var workspaces = await GetWorkspacesAsync(cargo, preferredToolchains, fallbackToolchains, metadata, ct);
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);

        var choices = GetChoices(verb, path, containingManifest, isDirectory, workspaces);
        if (choices.Length == 0)
        {
            await VsCommon.ShowInfoBarAsync(false, verb == "run" ? "No runnable Cargo target matches this selection." : "No Cargo project matches this selection.");
            return;
        }

        var choice = Choose(verb, choices);
        if (choice == null)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();
        var configuration = workspace == null
            ? _package.GetService<SDTE, EnvDTE.DTE>()?.Solution?.SolutionBuild?.ActiveConfiguration?.Name
            : workspace.GetProfile(choice.Manifest);
        var selectedSource = isRustFile && choice.Package?.Targets.Any(target => target.SourcePath == (PathEx?)path) == true
            ? (PathEx?)path : null;
        var settingsPath = choice.Target?.SourcePath ?? selectedSource ?? choice.Manifest;
        var buildArgs = GetBuildArguments(settings, settingsPath, choice.Manifest, globalBuildArgs);
        var commandArgs = verb != "run" ? null : settings == null ? options.CommandLineArguments
            : await settings.GetAsync(SettingsInfo.TypeCommandLineArguments, settingsPath);
        var arguments = CargoCommandArguments.Create(verb, choice.Manifest, choice.Package?.Name, choice.Target, configuration, buildArgs, verbArgs, commandArgs);
        var toolchain = CargoCommandArguments.GetToolchain(buildArgs, verbArgs);

        // A discovery fallback only supplies choices. Validate the selected manifest and toolchain
        // together, since even implicit rustup selection can change with the working directory.
        if (!metadata.ContainsKey((choice.Manifest, toolchain)))
        {
            await TaskScheduler.Default;
            if (!PrerequisiteProcessState.Current.IsAvailable)
            {
                return;
            }

            var confirmed = await cargo.GetWorkspaceAsync(choice.Manifest, toolchain, ct);
            if (!GetChoices(verb, path, containingManifest, isDirectory, new[] { confirmed, }).Any(choice.Matches))
            {
                throw new InvalidOperationException("The selected Cargo target is unavailable with its configured toolchain.");
            }
        }

        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        if (verb == "fmt" && (!PrerequisiteProcessState.Current.IsAvailable || !_services.IsIdeInDesignMode() ||
            !await CanFormatAsync(cargo, choice.Manifest, arguments, ct)))
        {
            return;
        }

        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        if (!PrerequisiteProcessState.Current.IsAvailable || !_services.IsIdeInDesignMode())
        {
            return;
        }

        if (!await cargo.RunCargoCommandAsync(verb, choice.Manifest, arguments, output, ct))
        {
            throw new InvalidOperationException($"Cargo {verb} failed. See Output > Build for details.");
        }
    }

    private static string GetBuildArguments(ISettingsService settings, PathEx? source, PathEx manifest, string defaults)
    {
        var value = source.HasValue ? settings?.GetRaw(SettingsInfo.TypeAdditionalBuildArguments, source.Value) : null;
        if (string.IsNullOrWhiteSpace(value) && source != manifest)
        {
            value = settings?.GetRaw(SettingsInfo.TypeAdditionalBuildArguments, manifest);
        }

        return string.IsNullOrWhiteSpace(value) ? defaults : value;
    }

    private static async Task<Workspace[]> GetWorkspacesAsync(
        IToolchainService cargo,
        IEnumerable<(PathEx Manifest, string Toolchain)> preferredToolchains,
        string[] fallbackToolchains,
        IDictionary<(PathEx Manifest, string Toolchain), Workspace> metadata,
        CancellationToken ct)
    {
        var seen = new HashSet<PathEx>();
        InvalidOperationException firstFailure = null;
        foreach (var (manifest, preferredToolchain) in preferredToolchains)
        {
            if (seen.Contains(manifest))
            {
                continue;
            }

            try
            {
                var (workspace, toolchain) = await ResolveMetadataAsync(
                    async candidate =>
                    {
                        if (!PrerequisiteProcessState.Current.IsAvailable)
                        {
                            return null;
                        }

                        return await cargo.GetWorkspaceAsync(manifest, candidate, ct);
                    },
                    new[] { preferredToolchain, }.Concat(fallbackToolchains).Distinct().ToArray(),
                    ct);
                if (workspace == null)
                {
                    return Array.Empty<Workspace>();
                }

                if (seen.Add(workspace.WorkspaceRoot + "Cargo.toml"))
                {
                    metadata.Add((manifest, toolchain), workspace);
                }

                seen.Add(manifest);
                seen.UnionWith(workspace.Packages.Select(package => package.ManifestPath));
            }
            catch (InvalidOperationException exception) when (exception.HasExitCode())
            {
                firstFailure ??= exception;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (metadata.Count == 0 && firstFailure != null)
        {
            throw new InvalidOperationException("Cargo could not read metadata with the available toolchain settings. " + firstFailure.Message, firstFailure);
        }

        return metadata.Values.ToArray();
    }

    private static async Task<(Workspace Workspace, string Toolchain)> ResolveMetadataAsync(
        Func<string, Task<Workspace>> readMetadata, string[] toolchains, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            var toolchain = toolchains[i];
            try
            {
                return (await readMetadata(toolchain), toolchain);
            }
            catch (InvalidOperationException exception) when (i + 1 < toolchains.Length && exception.HasExitCode())
            {
            }
        }
    }

    private static Choice[] GetChoices(string verb, string path, string containingManifest, bool isDirectory, IEnumerable<Workspace> workspaces)
    {
        var choices = new List<Choice>();
        var rustFile = !isDirectory && string.Equals(Path.GetExtension(path), ".rs", StringComparison.OrdinalIgnoreCase);
        var directoryPrefix = isDirectory ? GetDirectoryPrefix(path) : null;
        foreach (var workspace in workspaces)
        {
            var root = workspace.WorkspaceRoot + "Cargo.toml";
            var members = workspace.Packages.Where(package => package.IsPackage).ToArray();
            var matched = members.Where(package => package.Targets.Any(target => target.SourcePath == (PathEx?)path)).ToArray();
            var exact = members.Where(package => package.ManifestPath == (PathEx?)containingManifest).ToArray();
            var selectWorkspace = isDirectory
                ? string.Equals(directoryPrefix, GetDirectoryPrefix(workspace.WorkspaceRoot.ToString()), StringComparison.OrdinalIgnoreCase)
                : !rustFile && (containingManifest == null || root == (PathEx?)containingManifest);
            var packages = rustFile && matched.Length > 0 ? matched
                : selectWorkspace ? members
                : isDirectory && exact.Length == 0
                    ? members.Where(package => NormalizePath(package.ManifestPath.ToString()).StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                    : exact;

            if (selectWorkspace && verb != "run" && (members.Length > 1 ||
                (verb == "fmt" && !members.Any(package => package.ManifestPath == root))))
            {
                choices.Add(new Choice(root, null, null));
            }

            foreach (var package in packages)
            {
                if (verb == "run")
                {
                    choices.AddRange(package.Targets.Where(target => target.IsRunnable)
                        .Select(target => new Choice(package.ManifestPath, package, target)));
                }
                else
                {
                    choices.Add(new Choice(package.ManifestPath, package, null));
                }
            }
        }

        var targetMatches = choices.Where(choice => !isDirectory && choice.Target != null && choice.Target.SourcePath == (PathEx?)path).ToArray();
        return (targetMatches.Length > 0 ? targetMatches : choices.ToArray())
            .OrderBy(choice => choice.Manifest.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(choice => choice.Target?.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string GetDirectoryPrefix(string path)
        => NormalizePath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private Choice Choose(string verb, Choice[] choices)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (choices.Length == 1)
        {
            return choices[0];
        }

        using var dialog = new Form
        {
            Text = $"Choose a target for Cargo {verb}",
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            Width = 760,
            Height = 290,
        };
        using var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, };
        using var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, };
        using var ok = new Button { Text = "Continue", DialogResult = DialogResult.OK, Enabled = false, AutoSize = true, };
        using var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, };
        list.Items.AddRange(choices.Select(choice => choice.Label).Cast<object>().ToArray());
        list.SelectedIndexChanged += (_, _) => ok.Enabled = list.SelectedIndex >= 0;
        buttons.Controls.AddRange(new Control[] { cancel, ok, });
        dialog.Controls.Add(list);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        _services.VsUIShell.GetDialogOwnerHwnd(out var owner);
        _services.VsUIShell.EnableModeless(0);
        try
        {
            return dialog.ShowDialog(new NativeHwndWrapper(owner)) == DialogResult.OK && list.SelectedIndex >= 0
                ? choices[list.SelectedIndex] : null;
        }
        finally
        {
            _services.VsUIShell.EnableModeless(1);
        }
    }

    private async Task<bool> CanFormatAsync(IToolchainService cargo, PathEx manifest, string[] arguments, CancellationToken ct)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        if (GetDirtyRustPaths().Length == 0)
        {
            return true;
        }

        var probe = CargoCommandArguments.FormatProbe(arguments);
        await TaskScheduler.Default;
        if (!PrerequisiteProcessState.Current.IsAvailable)
        {
            return false;
        }

        using var process = ProcessRunner.Run(cargo.GetCargoExePath(), probe, manifest.GetDirectoryName(), null, ct);
        var exitCode = await process;
        var formatted = GetFormatPaths(process.StandardOutputLines);
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        var dirty = GetDirtyRustPaths();
        if (dirty.Length == 0)
        {
            return true;
        }

        if (formatted.Count == 0 || exitCode is not (0 or 1) ||
            process.StandardErrorLines.Any(line => line.StartsWith("error", StringComparison.OrdinalIgnoreCase)))
        {
            await VsCommon.ShowInfoBarAsync(false, "Cargo fmt could not confirm which files it would format. Save or discard dirty Rust buffers and retry.");
            return false;
        }

        var affected = dirty.FirstOrDefault(formatted.Contains);
        if (affected != null)
        {
            await VsCommon.ShowInfoBarAsync(false, $"Cargo fmt would format an unsaved Rust document. Save or discard your edits before retrying. {affected}");
            return false;
        }

        return true;
    }

    private static HashSet<string> GetFormatPaths(IEnumerable<string> lines)
    {
        const string prefix = "Formatting ";
        return new HashSet<string>(
            lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
                .Select(line => line.Substring(prefix.Length)).Where(Path.IsPathRooted).Select(NormalizePath),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            path = @"\\" + path.Substring(8);
        }
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path.Substring(4);
        }

        return Path.GetFullPath(path);
    }

    private string[] GetDirtyRustPaths()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dirty = new List<string>();
        var table = (IVsRunningDocumentTable4)_documents;
        ErrorHandler.ThrowOnFailure(_documents.GetRunningDocumentsEnum(out var enumeration));
        var cookie = new uint[1];
        while (enumeration.Next(1, cookie, out var actual) == VSConstants.S_OK && actual == 1)
        {
            var path = table.GetDocumentMoniker(cookie[0]);
            if (Path.IsPathRooted(path) && Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) &&
                table.GetDocumentData(cookie[0]) is IVsPersistDocData document)
            {
                ErrorHandler.ThrowOnFailure(document.IsDocDataDirty(out var isDirty));
                if (isDirty != 0)
                {
                    dirty.Add(NormalizePath(path));
                }
            }
        }

        return dirty.ToArray();
    }

    private sealed class Choice
    {
        public Choice(PathEx manifest, Workspace.Package package, Workspace.Target target)
        {
            Manifest = manifest;
            Package = package;
            Target = target;
        }

        public PathEx Manifest { get; }

        public Workspace.Package Package { get; }

        public Workspace.Target Target { get; }

        public bool Matches(Choice other) => Manifest == other.Manifest && Package?.Name == other.Package?.Name &&
            Target?.Name == other.Target?.Name && Target?.Kinds[0] == other.Target?.Kinds[0] &&
            Target?.SourcePath == other.Target?.SourcePath;

        public string Label => Package == null ? $"Entire workspace ({Manifest})"
            : Target == null ? $"{Package.Name} ({Manifest})"
            : $"{Package.Name} / {Target.Name} [{Target.Kinds[0]}] ({Manifest})";
    }
}
