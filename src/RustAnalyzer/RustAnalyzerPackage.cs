using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Community.VisualStudio.Toolkit;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.LanguageService;
using KS.RustAnalyzer.Shell;
using KS.RustAnalyzer.TestAdapter.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.Settings;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using CommunityVS = Community.VisualStudio.Toolkit.VS;
using Constants = KS.RustAnalyzer.TestAdapter.Constants;
using MelLogger = Microsoft.Extensions.Logging.ILogger;
using MelLoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace KS.RustAnalyzer;

[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[InstalledProductRegistration(Vsix.Name, Vsix.Description, Vsix.Version)]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideOptionPage(
    pageType: typeof(OptionsProvider.GeneralOptions),
    categoryName: Vsix.Name,
    pageName: "General",
    categoryResourceID: 0,
    pageNameResourceID: 0,
    supportsAutomation: false,
    SupportsProfiles = true,
    ProvidesLocalizedCategoryName = false)]
[Guid(PackageGuids.guidRustAnalyzerPackageString)]
public sealed class RustAnalyzerPackage : ToolkitPackage, IPrerequisiteStartupOperations
{
    private MelLogger _logger;
    private MelLogger _releaseSummaryLogger;
    private IRegistrySettingsService _regSettings;
    private IPreReqsCheckService _preReqs;
    private IRlsInstallerService _raDownloader;
    private PrerequisiteAvailabilityPolicy _availabilityPolicy;
    private PrerequisiteStartupCoordinator _startupCoordinator;
    private FormatOnSaveService _formatOnSave;
    private static JoinableTaskFactory _jtf;

    public static JoinableTaskFactory JTF
    {
        get => _jtf ?? ThreadHelper.JoinableTaskFactory;
        private set => _jtf = value;
    }

    public CargoCommands CargoCommands { get; private set; }

    void IPrerequisiteStartupOperations.ShowPrerequisiteFailurePrompt()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        PrerequisiteFailurePromptController.ShowForFailedState(PrerequisiteProcessState.Current);
    }

    Task<bool> IPrerequisiteStartupOperations.ShowPrerequisiteSuspensionNotificationAsync()
    {
        return PrerequisiteSuspensionNotification.Current.ShowIfSuspendedAsync(PrerequisiteProcessState.Current);
    }

    Task IPrerequisiteStartupOperations.ShowReleaseSummaryAsync()
    {
        return ReleaseSummaryNotification.ShowAsync(
            _regSettings,
            _releaseSummaryLogger);
    }

    Task IPrerequisiteStartupOperations.HandleIncompatibleExtensionsAsync()
    {
        return SearchAndDisableIncompatibleExtensionsAsync();
    }

    Task IPrerequisiteStartupOperations.InstallLatestAsync()
    {
        return _raDownloader.InstallLatestAsync();
    }

    Task IPrerequisiteStartupOperations.ShowUpdateNotificationAsync()
    {
        return RlsUpdatedNotification.ShowAsync();
    }

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        JTF = JoinableTaskFactory;

        await this.RegisterCommandsAsync();

        await JTF.SwitchToMainThreadAsync(cancellationToken);

        var cmServiceProvider = (IComponentModel)await GetServiceAsync(typeof(SComponentModel));
        var loggerFactory = cmServiceProvider?.GetService<MelLoggerFactory>();
        _logger = loggerFactory.CreateLogger(typeof(RustAnalyzerPackage).FullName);
        _releaseSummaryLogger = loggerFactory.CreateLogger(
            typeof(ReleaseSummaryNotification).FullName);
        _regSettings = cmServiceProvider?.GetService<IRegistrySettingsService>();
        _preReqs = cmServiceProvider?.GetService<IPreReqsCheckService>();
        _raDownloader = cmServiceProvider?.GetService<IRlsInstallerService>();
        _availabilityPolicy = cmServiceProvider?.GetService<PrerequisiteAvailabilityPolicy>();
        var documents = (IVsRunningDocumentTable)await GetServiceAsync(typeof(SVsRunningDocumentTable));
        CargoCommands = new CargoCommands(this, documents, loggerFactory.CreateLogger(typeof(CargoCommands).FullName), DisposalToken);
        _formatOnSave = new FormatOnSaveService(
            documents,
            cmServiceProvider?.GetService<IVsEditorAdaptersFactoryService>(),
            cmServiceProvider?.GetService<ITextUndoHistoryRegistry>(),
            _availabilityPolicy,
            JTF,
            loggerFactory.CreateLogger(typeof(FormatOnSaveService).FullName),
            new RustDocumentFormatter().FormatAsync,
            async () => (await Options.GetLiveInstanceAsync()).FormatOnSave);
        await _formatOnSave.StartAsync();
        _startupCoordinator = new PrerequisiteStartupCoordinator(
            PrerequisiteProcessState.Current,
            _availabilityPolicy,
            JTF,
            RunOnMainThreadAsync,
            this);
        cmServiceProvider?.GetService<RustStartupService>()?.Configure(StartRustAsync, JTF);
    }

    protected override void Dispose(bool disposing)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposing)
        {
            CargoCommands?.Dispose();
            _formatOnSave?.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<Options> StartRustAsync()
    {
        if (!await CheckOriginalExtensionAsync())
        {
            return null;
        }

        await JTF.SwitchToMainThreadAsync(DisposalToken);
        ForkMigration.MigrateOptions(new ShellSettingsManager(this)
            .GetWritableSettingsStore(Microsoft.VisualStudio.Settings.SettingsScope.UserSettings));
        var prerequisiteResult = await PrerequisiteProcessState.Current.GetOrEvaluateAsync(
            _preReqs.EvaluateAsync,
            DisposalToken);
        await _startupCoordinator.RunAsync(prerequisiteResult, DisposalToken);
        return prerequisiteResult.IsSuccess ? await Options.GetLiveInstanceAsync() : new Options();
    }

    private async Task<bool> CheckOriginalExtensionAsync()
    {
        await JTF.SwitchToMainThreadAsync(DisposalToken);
        try
        {
            var manager = GetExtensionManager();
            var original = manager.FindInstalled(ForkMigration.OriginalExtensionId);
            if (!manager.IsEnabled(original))
            {
                return true;
            }

            var answer = await CommunityVS.MessageBox.ShowAsync(
                Vsix.Name,
                "The original rust-analyzer.vs extension is enabled. Disable it now? Restart Visual Studio afterwards to activate Rust Tools for Visual Studio safely.",
                OLEMSGICON.OLEMSGICON_WARNING,
                OLEMSGBUTTON.OLEMSGBUTTON_YESNO,
                OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);
            if (answer == VSConstants.MessageBoxResult.IDYES)
            {
                manager.Disable(original);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Cannot verify that the original Rust extension is disabled. Fork startup is blocked.");
            await CommunityVS.MessageBox.ShowWarningAsync(Vsix.Name, "Disable the original rust-analyzer.vs extension and restart Visual Studio. Rust Tools startup could not verify a safe migration.");
        }

        return false;
    }

    private static async Task RunOnMainThreadAsync(
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        await JTF.SwitchToMainThreadAsync(cancellationToken);
        await action();
    }

    #region Handling incompatible extensions

    private static ExtensionManagerAccess GetExtensionManager()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var assembly = Assembly.Load("Microsoft.VisualStudio.ExtensionManager");
        var serviceType = assembly.GetType("Microsoft.VisualStudio.ExtensionManager.SVsExtensionManager", true);
        var contract = assembly.GetType("Microsoft.VisualStudio.ExtensionManager.IVsExtensionManager", true);
        return new ExtensionManagerAccess(GetGlobalService(serviceType), contract);
    }

    private async Task SearchAndDisableIncompatibleExtensionsAsync()
    {
        _logger.LogInformation(
            new Microsoft.Extensions.Logging.EventId(
                1,
                "IncompatibleExtensionsSearchStarted"),
            "Searching and disabling incompatible extensions.");

        try
        {
            await JTF.SwitchToMainThreadAsync(DisposalToken);
            var manager = GetExtensionManager();
            var incompatibleExtensions = new[]
            {
                "SourceGear.Rust.0c9f177a-b25e-4f25-9a35-b9049b4f9c9c",
                "VS_RustAnalyzer.c5a2b628-2a68-4643-808e-0838e3fb240b",
            }.Select(id => (Id: id, Extension: manager.FindInstalled(id)))
                .Where(extension => manager.IsEnabled(extension.Extension))
                .ToArray();
            if (incompatibleExtensions.Length != 0)
            {
                var mbRet = await CommunityVS.MessageBox
                    .ShowAsync(
                        $"{Vsix.Name} has detected the followiing incompatible extensions:\r\n\r\n{string.Join("\r\n", incompatibleExtensions.Select(x => x.Id))}",
                        $"- OK: Disable the above and restart VS. (You can enable them back later from Extensions > Manage Extensions.)\r\n- Cancel: Disable {Vsix.Name} and restart VS.");
                if (mbRet == VSConstants.MessageBoxResult.IDOK)
                {
                    foreach (var e in incompatibleExtensions)
                    {
                        manager.Disable(e.Extension);
                    }
                }
                else
                {
                    manager.Disable(manager.FindInstalled(Vsix.Id));
                }

                await CommunityVS.Shell.RestartAsync();
            }
        }
        catch (Exception e)
        {
            _logger.LogInformation(
                new Microsoft.Extensions.Logging.EventId(
                    2,
                    "IncompatibleExtensionsSearchFailed"),
                e,
                "Failed in searching and disabling incompatible extensions.");
        }
    }

    #endregion

    #region Release summary

    public static class ReleaseSummaryNotification
    {
        private const string ActionContextReleaseNotes = "release_notes";
        private const string ActionContextDismiss = "dismiss";
        private const string ActionContextGetHelp = "get_help";
        private const string ActionContextRateExtension = "rate_extension";
        private const string ActionContextTestExperienceDemo = "test_experience_demo";

        public static async Task ShowAsync(
            IRegistrySettingsService regSettings,
            MelLogger logger)
        {
            await RustAnalyzerPackage.JTF.SwitchToMainThreadAsync();

            logger.LogInformation(
                new Microsoft.Extensions.Logging.EventId(
                    1,
                    "ReleaseNotesShowAttempted"),
                "Attempting to show release notes...");
            if (regSettings.InfoBarDismissedByUser)
            {
                logger.LogInformation(
                    new Microsoft.Extensions.Logging.EventId(
                        2,
                        "ReleaseNotesAlreadyDismissed"),
                    "... Not showing release notes as it has already been dismissed by the user.");
                return;
            }

            var actionItems = new[]
            {
                new InfoBarHyperlink("Report an issue", ActionContextRateExtension),
                new InfoBarHyperlink("Release notes", ActionContextTestExperienceDemo),
                new InfoBarHyperlink("Dismiss", ActionContextDismiss),
            };
            var model = new InfoBarModel(
                textSpans: new[] { new InfoBarTextSpan($"{Vsix.Name} updated: {Constants.ReleaseSummary}"), },
                actionItems,
                image: KnownMonikers.StatusInformation,
                isCloseButtonVisible: true);
            var infoBar = await CommunityVS.InfoBar.CreateAsync(model);
            infoBar.ActionItemClicked += (s, ea) => InfoBar_ActionItemClicked(s, ea, regSettings);
            await infoBar.TryShowInfoBarUIAsync();
        }

        private static void InfoBar_ActionItemClicked(object sender, InfoBarActionItemEventArgs e, IRegistrySettingsService regSettings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (!PrerequisiteProcessState.Current.IsAvailable)
            {
                return;
            }

            if (e.ActionItem.ActionContext is not string actionContext)
            {
                return;
            }

            switch (actionContext)
            {
                case ActionContextRateExtension:
                    VsShellUtilities.OpenSystemBrowser(Constants.RateExtensionUrl);
                    break;

                case ActionContextTestExperienceDemo:
                    VsShellUtilities.OpenSystemBrowser(Constants.ReleaseNotesUrl);
                    break;

                case ActionContextDismiss:
                    regSettings.InfoBarDismissedByUser = true;
                    (sender as InfoBar)?.Close();
                    break;

                default:
                    break;
            }
        }
    }

    #endregion
}
