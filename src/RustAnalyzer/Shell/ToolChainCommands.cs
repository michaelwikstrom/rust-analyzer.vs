using System;
using System.Threading.Tasks;
using Community.VisualStudio.Toolkit;
using EnsureThat;
using KS.RustAnalyzer.Infrastructure;
using Microsoft.VisualStudio.Shell;

namespace KS.RustAnalyzer.Shell;

public abstract class BaseToolchainCommand<T> : BaseCommand<T>
    where T : class, new()
{
    private readonly PrerequisiteProcessState _prerequisiteState;

    protected BaseToolchainCommand()
        : this(PrerequisiteProcessState.Current)
    {
    }

    protected BaseToolchainCommand(PrerequisiteProcessState prerequisiteState)
    {
        _prerequisiteState = EnsureArg.IsNotNull(prerequisiteState);
    }

    protected abstract string Verb { get; }

    protected virtual bool ContextMenu => false;

    protected sealed override void BeforeQueryStatus(EventArgs e)
    {
        if (!_prerequisiteState.IsAvailable)
        {
            Command.Visible = Command.Enabled = Command.Supported = false;
            return;
        }

        Command.Supported = true;
#pragma warning disable VSTHRD010
        BeforeQueryStatusReady(e);
#pragma warning restore VSTHRD010
    }

    protected virtual void BeforeQueryStatusReady(EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var cargo = ((RustAnalyzerPackage)Package).CargoCommands;
        Command.Visible = cargo?.HasContext(ContextMenu) == true;
        Command.Enabled = Command.Visible && cargo.CanExecute;
    }

    protected sealed override Task ExecuteAsync(OleMenuCmdEventArgs e)
        => _prerequisiteState.IsAvailable ? ExecuteReadyAsync(e) : Task.CompletedTask;

    protected virtual async Task ExecuteReadyAsync(OleMenuCmdEventArgs e)
    {
        await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync();
        if (_prerequisiteState.IsAvailable && ((RustAnalyzerPackage)Package).CargoCommands is { } cargo)
        {
            await cargo.ExecuteAsync(Verb, ContextMenu);
        }
    }
}

public abstract class CargoContextCommand<T> : BaseToolchainCommand<T>
    where T : class, new()
{
    protected sealed override bool ContextMenu => true;
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoClippy)]
public sealed class CargoClippyCommand : CargoContextCommand<CargoClippyCommand>
{
    protected override string Verb => "clippy";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoFmt)]
public sealed class CargoFmtCommand : CargoContextCommand<CargoFmtCommand>
{
    protected override string Verb => "fmt";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdBuildAll)]
public sealed class BuildAllCommand : BaseToolchainCommand<BuildAllCommand>
{
    protected override string Verb => "build";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCleanAll)]
public sealed class CleanAllCommand : BaseToolchainCommand<CleanAllCommand>
{
    protected override string Verb => "clean";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdClippyAll)]
public sealed class ClippyAll : BaseToolchainCommand<ClippyAll>
{
    protected override string Verb => "clippy";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdFmtAll)]
public sealed class FmtAllCommand : BaseToolchainCommand<FmtAllCommand>
{
    protected override string Verb => "fmt";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoCheckGlobal)]
public sealed class CargoCheckGlobalCommand : BaseToolchainCommand<CargoCheckGlobalCommand>
{
    protected override string Verb => "check";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoTestGlobal)]
public sealed class CargoTestGlobalCommand : BaseToolchainCommand<CargoTestGlobalCommand>
{
    protected override string Verb => "test";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoRunGlobal)]
public sealed class CargoRunGlobalCommand : BaseToolchainCommand<CargoRunGlobalCommand>
{
    protected override string Verb => "run";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoBuild)]
public sealed class CargoBuildCommand : CargoContextCommand<CargoBuildCommand>
{
    protected override string Verb => "build";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoClean)]
public sealed class CargoCleanCommand : CargoContextCommand<CargoCleanCommand>
{
    protected override string Verb => "clean";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoCheck)]
public sealed class CargoCheckCommand : CargoContextCommand<CargoCheckCommand>
{
    protected override string Verb => "check";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoTest)]
public sealed class CargoTestCommand : CargoContextCommand<CargoTestCommand>
{
    protected override string Verb => "test";
}

[Command(PackageGuids.guidRustAnalyzerPackageString, PackageIds.IdCargoRun)]
public sealed class CargoRunCommand : CargoContextCommand<CargoRunCommand>
{
    protected override string Verb => "run";
}
