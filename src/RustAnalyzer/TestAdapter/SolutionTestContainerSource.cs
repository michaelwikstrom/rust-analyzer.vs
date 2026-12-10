using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Community.VisualStudio.Toolkit;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Workspace;
using Microsoft.VisualStudio.Workspace.VSIntegration.Contracts;
using Task = System.Threading.Tasks.Task;

namespace KS.RustAnalyzer.TestAdapter;

public sealed class SolutionTestContainerSource : IVsSolutionEvents, IDisposable
{
    private readonly Action<PathEx[]> _publish;
    private readonly Action _notify;
    private readonly PrerequisiteAvailabilityPolicy _availability;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _sync = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly HashSet<string> _generatedRoots = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _generation;
    private IVsSolution _solution;
    private IVsFolderWorkspaceService _folders;
    private IToolchainService _cargo;
    private RustStartupService _startup;
    private uint _cookie;
    private bool _disposed;
    private bool _closing;

    public SolutionTestContainerSource(Action<PathEx[]> publish, Action notify, PrerequisiteAvailabilityPolicy availability, ILogger logger)
    {
        _publish = publish;
        _notify = notify;
        _availability = availability;
        _logger = logger;
    }

    public async Task InitializeAsync()
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(_lifetime.Token);
        var components = await VS.GetRequiredServiceAsync<SComponentModel, IComponentModel>();
        _folders = components.GetService<IVsFolderWorkspaceService>();
        _cargo = components.GetService<IToolchainService>();
        _startup = components.GetService<RustStartupService>();
        _solution = await VS.GetRequiredServiceAsync<SVsSolution, IVsSolution>();
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            ErrorHandler.ThrowOnFailure(_solution.AdviseSolutionEvents(this, out _cookie));
            _folders.OnActiveWorkspaceChanged += FolderChangedAsync;
        }

        QueueRefresh();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation?.Cancel();
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
        }

        _lifetime.Cancel();
        if (_folders != null)
        {
            _folders.OnActiveWorkspaceChanged -= FolderChangedAsync;
        }

        RustAnalyzerPackage.JTF.RunAsync(async () =>
        {
            await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync();
            if (_cookie != 0)
            {
                _solution.UnadviseSolutionEvents(_cookie);
                _cookie = 0;
            }

            _lifetime.Dispose();
        }).FileAndForget("RustTools/TestDiscoveryDispose");
    }

    public int OnAfterOpenProject(IVsHierarchy hierarchy, int added)
    {
        QueueRefresh();
        return VSConstants.S_OK;
    }

    public int OnAfterLoadProject(IVsHierarchy stub, IVsHierarchy real)
    {
        QueueRefresh();
        return VSConstants.S_OK;
    }

    public int OnBeforeUnloadProject(IVsHierarchy real, IVsHierarchy stub) => VSConstants.S_OK;

    public int OnAfterOpenSolution(object reserved, int newSolution)
    {
        QueueRefresh();
        return VSConstants.S_OK;
    }

    public int OnAfterCloseSolution(object reserved)
    {
        _closing = false;
        QueueRefresh();
        return VSConstants.S_OK;
    }

    public int OnBeforeCloseProject(IVsHierarchy hierarchy, int removed)
    {
        QueueRefresh();
        return VSConstants.S_OK;
    }

    public int OnBeforeCloseSolution(object reserved)
    {
        _closing = true;
        Clear();
        return VSConstants.S_OK;
    }

    public int OnQueryCloseProject(IVsHierarchy hierarchy, int removing, ref int cancel) => VSConstants.S_OK;

    public int OnQueryUnloadProject(IVsHierarchy hierarchy, ref int cancel) => VSConstants.S_OK;

    public int OnQueryCloseSolution(object reserved, ref int cancel) => VSConstants.S_OK;

    private Task FolderChangedAsync(object sender, EventArgs args)
    {
        QueueRefresh();
        return Task.CompletedTask;
    }

    private void Clear()
    {
        lock (_sync)
        {
            _generation?.Cancel();
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            if (!_disposed)
            {
                _publish(Array.Empty<PathEx>());
            }
        }

        _notify();
    }

    private void QueueRefresh()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _generation?.Cancel();
            var generation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _generation = generation;
            RustAnalyzerPackage.JTF.RunAsync(() => RefreshAsync(generation)).FileAndForget("RustTools/TestDiscoveryRefresh");
        }
    }

    private async Task RefreshAsync(CancellationTokenSource generation)
    {
        var ct = generation.Token;
        try
        {
            await Task.Delay(300, ct);
            await _refreshGate.WaitAsync(ct);
            try
            {
                await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
                var roots = await GetRootsAsync(ct);
                var workspace = _folders.CurrentWorkspace;
                await TaskScheduler.Default;
                lock (_sync)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var watcher in _watchers)
                    {
                        watcher.Dispose();
                    }

                    _watchers.Clear();
                    _generatedRoots.Clear();
                    foreach (var root in roots.Where(Directory.Exists))
                    {
                        WatchUnderLock(root);
                    }
                }

                var manifests = (workspace == null ? roots.Select(root => (PathEx)Path.Combine(root, "Cargo.toml")) : CargoTestContainerSnapshot.FindManifests(roots, ct)).ToArray();
                if (manifests.Length == 0)
                {
                    Publish(generation, Array.Empty<PathEx>());
                    return;
                }

                var options = await _startup.RequestAsync(ct);
                if (options == null || !await _availability.IsReadyAsync(AutomaticRustPath.RustTestDiscoveryExecutionHandoff, ct))
                {
                    Publish(generation, Array.Empty<PathEx>());
                    return;
                }

                await TaskScheduler.Default;
                var snapshot = new CargoTestContainerSnapshot(_cargo, _logger);
                var paths = await snapshot.CreateAsync(manifests, manifest => GetSettingsAsync(manifest, workspace, options, ct), ct, package =>
                {
                    lock (_sync)
                    {
                        ct.ThrowIfCancellationRequested();
                        _generatedRoots.Add(Path.GetFullPath(package.Parent.TargetDirectory));
                        WatchUnderLock(package.WorkspaceRoot);
                        WatchUnderLock(package.ManifestPath.GetDirectoryName());
                    }
                });
                Publish(generation, paths);
            }
            finally
            {
                _refreshGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unable to refresh Rust test containers.");
            Publish(generation, Array.Empty<PathEx>());
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_generation, generation))
                {
                    _generation = null;
                }
            }

            generation.Dispose();
        }
    }

    private async Task<string[]> GetRootsAsync(CancellationToken ct)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        if (_closing)
        {
            return Array.Empty<string>();
        }

        if (_folders.CurrentWorkspace != null)
        {
            return new[] { _folders.CurrentWorkspace.Location, };
        }

        _solution.GetSolutionInfo(out var directory, out _, out _);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, "Cargo.toml")))
        {
            roots.Add(directory);
        }

        var type = Guid.Empty;
        if (ErrorHandler.Succeeded(_solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref type, out var projects)))
        {
            var hierarchy = new IVsHierarchy[1];
            while (projects.Next(1, hierarchy, out var fetched) == VSConstants.S_OK && fetched == 1)
            {
                if (ErrorHandler.Succeeded(hierarchy[0].GetCanonicalName(VSConstants.VSITEMID_ROOT, out var project)) && File.Exists(project))
                {
                    AddContainingCargoRoot(project, roots);
                }

                var items = new Stack<uint>();
                var visited = new HashSet<uint>();
                items.Push(VSConstants.VSITEMID_ROOT);
                while (items.Count != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = items.Pop();
                    if (!visited.Add(item))
                    {
                        continue;
                    }

                    if (ErrorHandler.Succeeded(hierarchy[0].GetCanonicalName(item, out var file)) && !string.IsNullOrEmpty(file) &&
                        (Path.GetExtension(file).Equals(".rs", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)) && File.Exists(file))
                    {
                        AddContainingCargoRoot(file, roots);
                    }

                    AddItem(hierarchy[0], item, __VSHPROPID.VSHPROPID_FirstChild, items);
                    if (item != VSConstants.VSITEMID_ROOT)
                    {
                        AddItem(hierarchy[0], item, __VSHPROPID.VSHPROPID_NextSibling, items);
                    }

                    if (visited.Count % 256 == 0)
                    {
                        await Task.Yield();
                        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
                    }
                }
            }
        }

        return roots.ToArray();
    }

    private static void AddContainingCargoRoot(string file, HashSet<string> roots)
    {
        for (var directory = Path.GetDirectoryName(file); directory != null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Cargo.toml")))
            {
                roots.Add(directory);
                return;
            }
        }
    }

    private static void AddItem(IVsHierarchy hierarchy, uint item, __VSHPROPID property, Stack<uint> pending)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ErrorHandler.Succeeded(hierarchy.GetProperty(item, (int)property, out var value)) && value != null)
        {
            var child = unchecked((uint)Convert.ToInt64(value));
            if (child != VSConstants.VSITEMID_NIL)
            {
                pending.Push(child);
            }
        }
    }

    private static async Task<BuildTargetInfo> GetSettingsAsync(PathEx manifest, IWorkspace workspace, Options options, CancellationToken ct)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        var settings = workspace?.GetService<ISettingsService>();
        return new BuildTargetInfo
        {
            Profile = workspace?.GetProfile(manifest) ?? "dev",
            AdditionalTestDiscoveryArguments = settings == null ? options.AdditionalTestDiscoveryArguments.ToNullSeparatedArray() : await settings.GetAsync(SettingsInfo.TypeAdditionalTestDiscoveryArguments, manifest),
            AdditionalTestExecutionArguments = settings == null ? options.AdditionalTestExecutionArguments.ToNullSeparatedArray() : await settings.GetAsync(SettingsInfo.TypeAdditionalTestExecutionArguments, manifest),
            TestExecutionEnvironment = settings == null ? options.TestExecutionEnvironment.GetEnvironmentBlock() : await settings.GetAsync(SettingsInfo.TypeTestExecutionEnvironment, manifest),
        };
    }

    private void Changed(object sender, FileSystemEventArgs args)
    {
        if (Relevant(args.FullPath, args.ChangeType) || (args is RenamedEventArgs renamed && Relevant(renamed.OldFullPath, args.ChangeType)))
        {
            QueueRefresh();
        }
    }

    private bool Relevant(string path, WatcherChangeTypes change)
    {
        var ignored = new[] { "target", ".git", ".vs", "node_modules", };
        if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => ignored.Contains(segment, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        lock (_sync)
        {
            if (_generatedRoots.Any(root => IsUnder(path, root)))
            {
                return false;
            }
        }

        return change != WatcherChangeTypes.Changed || Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path).Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase);
    }

    private void Publish(CancellationTokenSource generation, PathEx[] paths)
    {
        var updated = false;
        lock (_sync)
        {
            if (!_disposed && !generation.IsCancellationRequested && ReferenceEquals(_generation, generation))
            {
                _publish(paths);
                updated = true;
            }
        }

        if (updated)
        {
            _notify();
        }
    }

    private void WatchUnderLock(string root)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root) || _watchers.Any(watcher => IsUnder(root, watcher.Path)))
        {
            return;
        }

        var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite, };
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Changed;
        watcher.Error += (_, _) => QueueRefresh();
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);
    }

    private static bool IsUnder(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
