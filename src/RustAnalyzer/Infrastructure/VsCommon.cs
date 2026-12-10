using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Community.VisualStudio.Toolkit;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Workspace;
using Microsoft.VisualStudio.Workspace.Debug;
using Microsoft.VisualStudio.Workspace.VSIntegration.Contracts;
using CommunityVS = Community.VisualStudio.Toolkit.VS;

namespace KS.RustAnalyzer.Infrastructure;

public static class VsCommon
{
    public static void ShowMessageBox(string line1)
    {
        ShowMessageBox(line1, string.Empty);
    }

    public static void ShowMessageBox(string line1, string line2)
    {
        CommunityVS.MessageBox.Show(
            line1.AddPrefixToMessage(),
            line2,
            OLEMSGICON.OLEMSGICON_CRITICAL,
            OLEMSGBUTTON.OLEMSGBUTTON_OK);
    }

    public static Task ShowMessageBoxAsync(string line1)
    {
        return ShowMessageBoxAsync(line1, string.Empty);
    }

    public static Task ShowMessageBoxAsync(string line1, string line2)
    {
        return CommunityVS.MessageBox.ShowAsync(
            line1.AddPrefixToMessage(),
            line2,
            OLEMSGICON.OLEMSGICON_CRITICAL,
            OLEMSGBUTTON.OLEMSGBUTTON_OK);
    }

    public static async Task ShowInfoBarAsync(bool success, string message)
    {
        var model = new InfoBarModel(
                textSpans: new[] { new InfoBarTextSpan($"{Vsix.Name}: {message}"), },
                Array.Empty<InfoBarHyperlink>(),
                image: success ? KnownMonikers.StatusInformation : KnownMonikers.StatusError,
                isCloseButtonVisible: true);
        var infoBar = await CommunityVS.InfoBar.CreateAsync(model);
        await infoBar.TryShowInfoBarUIAsync();
    }

    public static string GetFullName(this VSITEMSELECTION item)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (item.pHier != null && ErrorHandler.Succeeded(item.pHier.GetCanonicalName(item.itemid, out var name)))
        {
            return name;
        }

        return string.Empty;
    }

    // NOTE: Stolen + modifed from https://github.com/microsoft/nodejstools/blob/349dc94b55cc3a88a7c35d600c3ac6d954aa662e/Nodejs/Product/Nodejs/NodejsProject.cs#L197.
    public static IEnumerable<VSITEMSELECTION> GetSelectedItems()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var monitorSelection = CommunityVS.GetRequiredService<SVsShellMonitorSelection, IVsMonitorSelection>();

        var hierarchyPtr = IntPtr.Zero;
        var selectionContainer = IntPtr.Zero;
        try
        {
            ErrorHandler.ThrowOnFailure(monitorSelection.GetCurrentSelection(out hierarchyPtr, out var selectionItemId, out var multiItemSelect, out selectionContainer));

            if (selectionItemId != VSConstants.VSITEMID_NIL)
            {
                var hierarchy = hierarchyPtr == IntPtr.Zero ? null : Marshal.GetObjectForIUnknown(hierarchyPtr) as IVsHierarchy;

                if (selectionItemId != VSConstants.VSITEMID_SELECTION && hierarchy != null)
                {
                    yield return new VSITEMSELECTION() { itemid = selectionItemId, pHier = hierarchy };
                }
                else if (multiItemSelect != null)
                {
                    ErrorHandler.ThrowOnFailure(multiItemSelect.GetSelectionInfo(out var numberOfSelectedItems, out var isSingleHierarchyInt));

                    var vsItemSelections = new VSITEMSELECTION[numberOfSelectedItems];
                    ErrorHandler.ThrowOnFailure(multiItemSelect.GetSelectedItems(0, numberOfSelectedItems, vsItemSelections));

                    foreach (var vsItemSelection in vsItemSelections)
                    {
                        yield return new VSITEMSELECTION() { itemid = vsItemSelection.itemid, pHier = vsItemSelection.pHier ?? hierarchy };
                    }
                }
            }
        }
        finally
        {
            if (hierarchyPtr != IntPtr.Zero)
            {
                Marshal.Release(hierarchyPtr);
            }

            if (selectionContainer != IntPtr.Zero)
            {
                Marshal.Release(selectionContainer);
            }
        }
    }

    public static string GetProfile(this IComponentModel2 @this, PathEx manifestPath)
    {
        var w = @this.GetService<IVsFolderWorkspaceService>().CurrentWorkspace;
        return w.GetProfile(manifestPath);
    }

    public static string GetProfile(this IWorkspace @this, PathEx manifestPath)
    {
        var projCfgSvc = @this.GetService<IProjectConfigurationService>();
        var profile = projCfgSvc.GetActiveProjectBuildConfiguration(new ProjectTargetFileContext(manifestPath));
        return profile;
    }

    public static async Task<string[]> GetSolutionCargoRootsAsync(IVsSolution solution, CancellationToken ct)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync(ct);
        solution.GetSolutionInfo(out var directory, out _, out _);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, "Cargo.toml")))
        {
            roots.Add(directory);
        }

        var type = Guid.Empty;
        if (ErrorHandler.Succeeded(solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref type, out var projects)))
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

    public static string FindContainingCargoManifest(string path)
    {
        for (var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
             directory != null;
             directory = Path.GetDirectoryName(directory))
        {
            var manifest = Path.Combine(directory, "Cargo.toml");
            if (File.Exists(manifest))
            {
                return manifest;
            }
        }

        return null;
    }

    private static void AddContainingCargoRoot(string file, HashSet<string> roots)
    {
        var manifest = FindContainingCargoManifest(file);
        if (manifest != null)
        {
            roots.Add(Path.GetDirectoryName(manifest));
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

    private static string AddPrefixToMessage(this string @this) => $"[{Vsix.Name} v{Vsix.Version}]\n\n{@this}";
}