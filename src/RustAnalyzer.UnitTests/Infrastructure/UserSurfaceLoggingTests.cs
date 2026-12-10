using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.Debugger;
using KS.RustAnalyzer.Editor;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.NodeEnhancements;
using KS.RustAnalyzer.Shell;
using KS.RustAnalyzer.TestAdapter;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using KS.RustAnalyzer.Tests.Common;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Workspace;
using Microsoft.VisualStudio.Workspace.Debug;
using Microsoft.VisualStudio.Workspace.VSIntegration.UI;
using Moq;
using Xunit;
using WorkspaceModel = KS.RustAnalyzer.TestAdapter.Cargo.Workspace;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class UserSurfaceLoggingTests
{
    [Fact]
    public async Task PackageCompositionPropagatesOwnerCategoriesAsync()
    {
        using var context = new JoinableTaskContext();
        var jtf = typeof(RustAnalyzerPackage).GetField(
            "_jtf",
            BindingFlags.Static | BindingFlags.NonPublic);
        jtf.Should().NotBeNull();
        var originalJtf = jtf.GetValue(null);
        jtf.SetValue(null, context.Factory);
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        try
        {
            var package = CreatePackage(context);
            SetProperty(
                package,
                typeof(AsyncPackage),
                "JoinableTaskFactory",
                context.Factory);
            var registry = new Mock<IRegistrySettingsService>();
            registry.SetupGet(value => value.InfoBarDismissedByUser)
                .Returns(true);
            var componentModel = new Mock<IComponentModel>();
            componentModel.Setup(value => value.GetService<IVsEditorAdaptersFactoryService>())
                .Returns(Mock.Of<IVsEditorAdaptersFactoryService>());
            componentModel.Setup(value => value.GetService<ITextUndoHistoryRegistry>())
                .Returns(Mock.Of<ITextUndoHistoryRegistry>());
            componentModel.Setup(value => value.GetService<ILoggerFactory>())
                .Returns(factory);
            componentModel
                .Setup(value => value.GetService<IRegistrySettingsService>())
                .Returns(registry.Object);
            componentModel
                .Setup(value =>
                    value.GetService<PrerequisiteAvailabilityPolicy>())
                .Returns(
                    new PrerequisiteAvailabilityPolicy(
                        new PrerequisiteProcessState(context.Factory),
                        Mock.Of<Microsoft.Extensions.Logging.ILogger>()));
            AddPackageService(
                package,
                typeof(SComponentModel),
                componentModel.Object);
            AddPackageService(
                package,
                typeof(IMenuCommandService),
                Mock.Of<IMenuCommandService>());
            AddPackageService(
                package,
                typeof(SVsRunningDocumentTable),
                Mock.Of<IVsRunningDocumentTable>());
            var initialize = typeof(RustAnalyzerPackage).GetMethod(
                "InitializeAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            initialize.Should().NotBeNull();

            await (Task)initialize.Invoke(
                package,
                new object[] { CancellationToken.None, null, });

            var startup = (IPrerequisiteStartupOperations)package;
            await startup.HandleIncompatibleExtensionsAsync();
            await startup.ShowReleaseSummaryAsync();

            var entries = provider.Entries.ToArray();
            entries.Should().HaveCount(4);
            AssertEntry(
                entries[0],
                typeof(RustAnalyzerPackage),
                LogLevel.Information,
                new EventId(1, "IncompatibleExtensionsSearchStarted"),
                "Searching and disabling incompatible extensions.");
            AssertEntry(
                entries[1],
                typeof(RustAnalyzerPackage),
                LogLevel.Information,
                new EventId(2, "IncompatibleExtensionsSearchFailed"),
                "Failed in searching and disabling incompatible extensions.");
            entries[1].Exception.Should().NotBeNull();
            AssertEntry(
                entries[2],
                typeof(RustAnalyzerPackage.ReleaseSummaryNotification),
                LogLevel.Information,
                new EventId(1, "ReleaseNotesShowAttempted"),
                "Attempting to show release notes...");
            AssertEntry(
                entries[3],
                typeof(RustAnalyzerPackage.ReleaseSummaryNotification),
                LogLevel.Information,
                new EventId(2, "ReleaseNotesAlreadyDismissed"),
                "... Not showing release notes as it has already been dismissed by the user.");
            entries.Where(entry => entry != entries[1])
                .Should()
                .OnlyContain(entry => entry.Exception == null);
            registry.VerifyGet(
                value => value.InfoBarDismissedByUser,
                Times.Once);
        }
        finally
        {
            jtf.SetValue(null, originalJtf);
        }
    }

    [Fact]
    public async Task EditorFactoriesLogTheirActualOwnerCategoriesAsync()
    {
        using var readiness = await ReadyFixture.CreateAsync();
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var workspace = Mock.Of<IWorkspace>();
        var contextFactory = new FileContextProviderFactory
        {
            AvailabilityPolicy = readiness.Policy,
            LazyCargoService = new Lazy<IToolchainService>(
                () => Mock.Of<IToolchainService>()),
            LoggerFactory = factory,
            OutputPane = Mock.Of<IBuildOutputSink>(),
        };
        var scannerFactory = new FileScannerFactory
        {
            AvailabilityPolicy = readiness.Policy,
            LoggerFactory = factory,
        };

        contextFactory.CreateProvider(workspace);
        scannerFactory.CreateProvider(workspace);

        var entries = provider.Entries.ToArray();
        entries.Should().HaveCount(2);
        AssertEntry(
            entries[0],
            typeof(FileContextProviderFactory),
            LogLevel.Information,
            new EventId(1, "ProviderCreated"),
            "Creating {ProviderType}.");
        entries[0].Properties["ProviderType"].Should().Be(
            nameof(FileContextProviderFactory));
        AssertEntry(
            entries[1],
            typeof(FileScannerFactory),
            LogLevel.Information,
            new EventId(1, "ProviderCreated"),
            "Creating {ProviderType}.");
        entries[1].Properties["ProviderType"].Should().Be(
            nameof(FileScannerFactory));
        entries.Should().OnlyContain(entry => entry.Exception == null);
    }

    [Fact]
    public async Task NodeLogsRequestAndAsyncUpdateFailureAsync()
    {
        using var readiness = await ReadyFixture.CreateAsync();
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var nodeProvider = new NodeBrowseObjectProvider(
            factory,
            readiness.Policy);
        var container = new Mock<INodeContainer>();
        container.SetupGet(value => value.JTF)
            .Returns(readiness.Context.Factory);
        container.SetupGet(value => value.NodeExtenders)
            .Returns(Array.Empty<INodeExtender>());
        container.SetupGet(value => value.WorkspaceClosing)
            .Returns(new CancellationTokenSource());
        var node = new Mock<WorkspaceVisualNodeBase>(
            MockBehavior.Loose,
            container.Object);
        typeof(WorkspaceVisualNodeBase).GetField(
                "fullMoniker",
                BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(node.Object, @"C:\workspace\src\main.rs");

        nodeProvider.ProvideBrowseObject(node.Object).Should().BeNull();
        var browseObjectField = typeof(NodeBrowseObjectProvider).GetField(
            "_browseObject",
            BindingFlags.Instance | BindingFlags.NonPublic);
        browseObjectField.Should().NotBeNull();
        var browseObject = browseObjectField.GetValue(nodeProvider)
            as NodeBrowseObjectPropertyFilter<NodeBrowseObject>;
        browseObject.Should().NotBeNull();
        var jtf = typeof(RustAnalyzerPackage).GetField(
            "_jtf",
            BindingFlags.Static | BindingFlags.NonPublic);
        jtf.Should().NotBeNull();
        var originalJtf = jtf.GetValue(null);
        var cancelled = new CancellationToken(true);
        var settings = new Mock<ISettingsService>();
        settings.Setup(value => value.SetAsync(
                SettingsInfo.TypeDebuggerEnvironment,
                It.IsAny<PathEx>(),
                "cancelled"))
            .Returns(Task.FromCanceled(cancelled));
        try
        {
            jtf.SetValue(null, readiness.Context.Factory);
            browseObject.Object.CommandLineArguments = "fault";
            browseObject.Object.SS = settings.Object;
            browseObject.Object.DebuggerEnvironment = "cancelled";
        }
        finally
        {
            jtf.SetValue(null, originalJtf);
        }

        var entries = provider.Entries.ToArray();
        entries.Should().HaveCount(2);
        AssertEntry(
            entries[0],
            typeof(NodeBrowseObjectProvider),
            LogLevel.Information,
            new EventId(1, "BrowseObjectRequested"),
            "Getting browse object for {NodeMoniker}.");
        entries[0].Properties["NodeMoniker"].Should().Be(
            @"C:\workspace\src\main.rs");
        entries[0].Exception.Should().BeNull();
        var failure = entries.Single(entry =>
            entry.Category == typeof(NodeBrowseObjectProvider).FullName
            && entry.EventId == new EventId(
                2,
                "BrowseObjectUpdateFailed"));
        AssertEntry(
            failure,
            typeof(NodeBrowseObjectProvider),
            LogLevel.Error,
            new EventId(2, "BrowseObjectUpdateFailed"),
            "Operation '{Operation}' failed unexpectedly.");
        failure.Properties["Operation"].Should().Be(
            "NodeBrowseObjectProvider.BrowseObject_PropertyChanged");
        failure.Exception.Should().BeOfType<NullReferenceException>();
        settings.Verify(
            value => value.SetAsync(
                SettingsInfo.TypeDebuggerEnvironment,
                It.IsAny<PathEx>(),
                "cancelled"),
            Times.Once);
        provider.Entries.Count(entry =>
                entry.Category == typeof(NodeBrowseObjectProvider).FullName
                && entry.EventId == new EventId(
                    2,
                    "BrowseObjectUpdateFailed"))
            .Should()
            .Be(1);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("startup")]
    [InlineData("vs-startup-absolute")]
    [InlineData("vs-startup-relative")]
    [InlineData("vs-startup-placeholder")]
    [InlineData("vs-startup-named")]
    [InlineData("vs-startup-ambiguous")]
    [InlineData("vs-startup-peer-conflict")]
    [InlineData("vs-startup-root-conflict")]
    [InlineData("vs-startup-alias-conflict")]
    [InlineData("vs-startup-unknown-path")]
    [InlineData("typed-target")]
    [InlineData("project-keys")]
    [InlineData("explicit")]
    [InlineData("ambiguous")]
    [InlineData("virtual-root")]
    [InlineData("conflicting")]
    [InlineData("unknown-target")]
    [InlineData("active")]
    [InlineData("outside")]
    [InlineData("managed")]
    [InlineData("native-exe")]
    [InlineData("native-source")]
    [InlineData("failed-build")]
    public async Task DebuggerResolvesNativeOpenFolderContextAsync(string scenario)
    {
        using var readiness = await ReadyFixture.CreateAsync();
        using var log = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { log, });
        var vsStartup = scenario.StartsWith("vs-startup-", StringComparison.Ordinal);
        var unresolved = scenario is "ambiguous" or "virtual-root" or "conflicting" or "unknown-target" or "outside"
            or "vs-startup-ambiguous" or "vs-startup-peer-conflict" or "vs-startup-root-conflict"
            or "vs-startup-alias-conflict" or "vs-startup-unknown-path";
        const string root = @"C:\workspace";
        var model = new WorkspaceModel { TargetDirectory = (PathEx)@"C:\workspace\target", WorkspaceRoot = (PathEx)root, };
        var first = AddPackage("first");
        var second = AddPackage("second");
        var virtualRoot = new WorkspaceModel.Package
        {
            Name = scenario == "vs-startup-root-conflict" ? "root" : WorkspaceModel.Package.RootPackageName,
            ManifestPath = (PathEx)@"C:\workspace\Cargo.toml",
        };
        model.Packages.Add(virtualRoot);
        var other = new WorkspaceModel.Target
        {
            CrateTypes = new[] { WorkspaceModel.CrateType.Bin, },
            Kinds = new[] { WorkspaceModel.Kind.Bin, },
            Name = "other",
            SourcePath = (PathEx)@"C:\workspace\second\src\bin\other.rs",
        };
        if (scenario is "current" or "typed-target" or "project-keys" or "ambiguous" or "unknown-target" or "vs-startup-named" or "vs-startup-ambiguous")
        {
            second.Parent.Targets.Add(other);
        }

        var settings = new Mock<ISettingsService>();
        settings.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<PathEx>())).ReturnsAsync(string.Empty);
        settings.Setup(value => value.GetAsync(SettingsInfo.TypeAdditionalBuildArguments, second.Parent.ManifestPath))
            .ReturnsAsync("--features local");
        settings.Setup(value => value.GetAsync(SettingsInfo.TypeDebuggerEnvironment, second.Parent.ManifestPath))
            .ReturnsAsync("FROM_SETTINGS=local\0\0");
        var metadata = new Mock<IMetadataService>(MockBehavior.Strict);
        foreach (var target in new[] { first, second, })
        {
            foreach (var path in new[] { target.Parent.ManifestPath, target.SourcePath, })
            {
                metadata.Setup(value => value.GetContainingPackageAsync(path, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(target.Parent);
            }
        }

        metadata.Setup(value => value.GetContainingPackageAsync(virtualRoot.ManifestPath, It.IsAny<CancellationToken>()))
            .ReturnsAsync(virtualRoot);
        var projectConfiguration = new Mock<IProjectConfigurationService>();
        projectConfiguration.Setup(value => value.GetActiveProjectBuildConfiguration(It.IsAny<ProjectTargetFileContext>())).Returns("Release");
        var workspace = new Mock<IWorkspace>();
        workspace.SetupGet(value => value.Location).Returns(root);
        workspace.SetupGet(value => value.JTF).Returns(readiness.Context.Factory);
        workspace.Setup(value => value.GetService(typeof(IMetadataService))).Returns(metadata.Object);
        workspace.Setup(value => value.GetService(typeof(IProjectConfigurationService))).Returns(projectConfiguration.Object);
        workspace.Setup(value => value.GetService(typeof(ISettingsService))).Returns(settings.Object);

        var cargo = new Mock<IToolchainService>(MockBehavior.Strict);
        var output = Mock.Of<IBuildOutputSink>();
        var artifact = (PathEx)@"C:\other-artifacts\x86_64-pc-windows-msvc\release\second.exe";
        string[] buildArguments = null;
        cargo.Setup(value => value.BuildExecutableAsync(second, It.IsAny<string[]>(), output, It.IsAny<CancellationToken>()))
            .Callback<WorkspaceModel.Target, string[], IBuildOutputSink, CancellationToken>((_, args, _, _) => buildArguments = args)
            .ReturnsAsync(scenario == "failed-build" ? (PathEx?)null : artifact);
        var notifications = new List<string>();
        var launches = new List<VsDebugTargetInfo>();
        var debugger = CreateDebugProvider(
            path => path == (string)artifact || path == (string)second.GetPath("release") ||
                (scenario == "vs-startup-root-conflict" && path == (string)virtualRoot.ManifestPath),
            (message, diagnostic) =>
            {
                notifications.Add(message + " " + diagnostic);
                return Task.CompletedTask;
            },
            (_, _) => Task.FromResult(((PathEx)@"C:\bin", (PathEx)@"C:\lib")),
            (_, info) => launches.Add(info));
        debugger.LoggerFactory = factory;
        debugger.UsageTelemetry = new RecordingFeatureUsageTelemetry();
        debugger.AvailabilityPolicy = readiness.Policy;
        debugger.CargoService = new Lazy<IToolchainService>(() => cargo.Object);
        debugger.BuildOutput = output;

        var properties = vsStartup
            ? new PropertySettings
            {
                [LaunchConfigurationConstants.NameKey] = "sensitive display name",
                [LaunchConfigurationConstants.ProjectKey] = scenario switch
                {
                    "vs-startup-absolute" => (string)root,
                    "vs-startup-relative" => (string)virtualRoot.ManifestPath,
                    "vs-startup-placeholder" or "vs-startup-root-conflict" => "Cargo.toml",
                    "vs-startup-peer-conflict" => (string)first.Parent.ManifestPath,
                    _ => @"second\Cargo.toml",
                },
                [LaunchConfigurationConstants.ProjectTargetKey] = scenario switch
                {
                    "vs-startup-relative" => "second/Cargo.toml",
                    "vs-startup-placeholder" => "$" + "{debugInfo.fullTargetPath}",
                    "vs-startup-named" => second.QualifiedTargetFileName,
                    "vs-startup-unknown-path" => @"sensitive selector\Cargo.toml",
                    _ => "Cargo.toml",
                },
                [LaunchConfigurationConstants.TargetKey] = scenario switch
                {
                    "vs-startup-absolute" => (string)second.Parent.ManifestPath,
                    "vs-startup-alias-conflict" => (string)first.Parent.ManifestPath,
                    _ => @".\second\Cargo.toml",
                },
            }
            : new PropertySettings
            {
                [LaunchConfigurationConstants.TypeKey] = "default",
                [LaunchConfigurationConstants.ArgsKey] = new[] { "sensitive launch value", "--flag", },
                [LaunchConfigurationConstants.EnvKey] = new PropertySettings { ["F5_REGRESSION"] = "sensitive environment value" },
                [LaunchConfigurationConstants.NoDebugKey] = false,
            };
        ProjectTargetFileContext fileContext = scenario switch
        {
            "current" => new ProjectTargetFileContext(@"second\src\main.rs"),
            "typed-target" => new ProjectTargetFileContext(second.Parent.ManifestPath, second.GetPath("release")),
            "vs-startup-relative" => new ProjectTargetFileContext(@".\second\Cargo.toml"),
            "virtual-root" => new ProjectTargetFileContext(virtualRoot.ManifestPath),
            "project-keys" or "active" or "outside" => null,
            "conflicting" => new ProjectTargetFileContext(first.SourcePath),
            "native-source" => new ProjectTargetFileContext(@"C:\workspace\native.cpp"),
            _ => new ProjectTargetFileContext(second.Parent.ManifestPath),
        };
        switch (scenario)
        {
            case "current":
                properties[LaunchConfigurationConstants.NameKey] = "Current Document";
                properties[LaunchConfigurationConstants.ProgramKey] = "$" + "{debugInfo.fullTargetPath}";
                break;
            case "project-keys":
                properties[LaunchConfigurationConstants.ProjectKey] = @"second\Cargo.toml";
                properties[LaunchConfigurationConstants.ProjectTargetKey] = second.QualifiedTargetFileName;
                properties[LaunchConfigurationConstants.CurrentDirKey] = @"C:\custom-cwd";
                break;
            case "explicit":
                properties[LaunchConfigurationConstants.ProgramKey] = (string)second.Parent.ManifestPath;
                properties[LaunchConfigurationConstants.NameKey] = second.QualifiedTargetFileName;
                fileContext = new ProjectTargetFileContext(first.SourcePath);
                break;
            case "conflicting":
                properties[LaunchConfigurationConstants.ProjectKey] = (string)second.Parent.ManifestPath;
                break;
            case "unknown-target":
                properties[LaunchConfigurationConstants.ProjectTargetKey] = "missing";
                break;
            case "managed":
                properties[LaunchConfigurationConstants.DebugTypeKey] = LaunchConfigurationConstants.ManagedOptionKey;
                break;
            case "native-exe":
                properties[LaunchConfigurationConstants.ProgramKey] = @"C:\workspace\unrelated.exe";
                break;
        }

        var document = new Mock<EnvDTE.Document>();
        document.SetupGet(value => value.FullName).Returns(scenario switch
        {
            "active" => second.SourcePath,
            "outside" => (PathEx)@"C:\workspace-other\src\main.rs",
            _ => first.SourcePath,
        });
        var dte = new Mock<EnvDTE.DTE>();
        dte.SetupGet(value => value.ActiveDocument).Returns(document.Object);
        var services = new Mock<IServiceProvider>();
        services.Setup(value => value.GetService(typeof(SDTE))).Returns(dte.Object);

        debugger.LaunchDebugTarget(workspace.Object, services.Object, new DebugLaunchActionContext(properties, debugger, fileContext, null));

        var received = GetEntry(log.Entries.ToArray(), typeof(DebugLaunchTargetProvider), new EventId(5, "LaunchContextReceived"));
        received.Properties["Keys"].Should().Be(string.Join(", ", properties.Keys.OrderBy(key => key, StringComparer.Ordinal)));
        received.Properties["HasContext"].Should().Be(fileContext != null);
        received.Properties["HasFilePath"].Should().Be(fileContext != null);
        received.Properties["HasTarget"].Should().Be(scenario == "typed-target");
        foreach (var entry in log.Entries)
        {
            entry.Properties.Values.OfType<string>().Should().NotContain(value => value.Contains("sensitive") || value.Contains(root));
        }

        if (scenario is "managed" or "native-exe" or "native-source")
        {
            metadata.VerifyNoOtherCalls();
            notifications.Should().BeEmpty();
        }
        else if (unresolved)
        {
            notifications.Should().ContainSingle().Which.Should().Contain("named Rust launch target");
            var unresolvedEntry = GetEntry(log.Entries.ToArray(), typeof(DebugLaunchTargetProvider), new EventId(1, "LaunchTargetNotFound"));
            var classifications = (string)unresolvedEntry.Properties["Classifications"];
            if (scenario is "vs-startup-ambiguous" or "vs-startup-unknown-path")
            {
                unresolvedEntry.Properties["Reason"].Should().Be(scenario == "vs-startup-ambiguous" ? "ambiguous" : "no-match");
                classifications.Should().Contain("contextFilePath=manifest-owner").And.Contain("target=manifest-owner")
                    .And.Contain(scenario == "vs-startup-ambiguous" ? "projectTarget=manifest-name" : "projectTarget=toml")
                    .And.Contain("program=generic").And.Contain("name=unknown");
            }
            else if (scenario == "conflicting")
            {
                classifications.Should().Contain("contextFilePath=rust-source");
            }
        }
        else if (scenario == "failed-build")
        {
            notifications.Should().ContainSingle().Which.Should().Contain("Output > Build");
        }
        else
        {
            var launch = launches.Should().ContainSingle().Which;
            launch.bstrExe.Should().Be(scenario == "explicit" ? second.GetPath("release") : artifact);
            launch.bstrCurDir.Should().Be(scenario switch
            {
                "explicit" => second.GetPath("release").GetDirectoryName(),
                "project-keys" => @"C:\custom-cwd",
                _ => second.Parent.ManifestPath.GetDirectoryName(),
            });
            if (vsStartup)
            {
                launch.bstrArg.Should().BeEmpty();
            }
            else
            {
                launch.bstrArg.Should().Be("\"sensitive launch value\" --flag");
                launch.bstrEnv.Should().Contain("F5_REGRESSION=sensitive environment value\0");
            }

            launch.bstrEnv.Should().Contain("FROM_SETTINGS=local\0");
            launch.clsidCustom.Should().Be(Microsoft.VisualStudio.VSConstants.DebugEnginesGuids.NativeOnly_guid);
            (launch.grfLaunch & (uint)__VSDBGLAUNCHFLAGS.DBGLAUNCH_NoDebug).Should().Be(0);
            notifications.Should().BeEmpty();
        }

        if ((vsStartup && !unresolved) || scenario is "current" or "startup" or "typed-target" or "project-keys" or "active" or "failed-build")
        {
            buildArguments.Should().Equal("build", "--manifest-path", second.Parent.ManifestPath, "--package", "second", "--profile", "release", "--bin", "second", "--features", "local");
            cargo.Verify(value => value.BuildExecutableAsync(second, It.IsAny<string[]>(), output, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            cargo.VerifyNoOtherCalls();
        }

        if (unresolved || scenario is "managed" or "native-exe" or "native-source" or "failed-build")
        {
            launches.Should().BeEmpty();
        }

        WorkspaceModel.Target AddPackage(string packageName)
        {
            var package = new WorkspaceModel.Package { Name = packageName, ManifestPath = (PathEx)$@"{root}\{packageName}\Cargo.toml", };
            var target = new WorkspaceModel.Target
            {
                Name = packageName,
                SourcePath = (PathEx)$@"{root}\{packageName}\src\main.rs",
                CrateTypes = new[] { WorkspaceModel.CrateType.Bin, },
                Kinds = new[] { WorkspaceModel.Kind.Bin, },
            };
            model.Packages.Add(package);
            package.Targets.Add(target);
            return target;
        }
    }

    [Fact]
    public async Task CommandObserversUseOwnerCategoriesWithoutDuplicatesAsync()
    {
        using var readiness = await ReadyFixture.CreateAsync();
        using var provider = new RecordingLoggerProvider();
        var propagationFailure =
            new InvalidOperationException("propagation failed");
        using var failureProvider = new CategoryFaultingLoggerProvider(
            typeof(ToolchainServiceExtensions).FullName,
            propagationFailure);
        using var factory = new LoggerFactory(
            new ILoggerProvider[] { provider, failureProvider, });
        var installFailure =
            new InvalidOperationException("install failed");
        var installLogger = factory.CreateLogger(
            typeof(InstallToolchainCommand).FullName);
        ObserveBackgroundOperation(
            typeof(InstallToolchainCommand),
            installLogger,
            "InstallToolchainCommand.ExecuteCoreAsync",
            Task.FromException(installFailure));
        ObserveBackgroundOperation(
            typeof(InstallToolchainCommand),
            installLogger,
            "InstallToolchainCommand.ExecuteCoreAsync",
            Task.FromCanceled(new CancellationToken(true)));
        var toolchainSwitch = CreateSwitchCommand(
            readiness.State,
            readiness.Policy);
        SetBaseField(toolchainSwitch, "_loggerFactory", factory);
        SetBaseField(
            toolchainSwitch,
            "_usageTelemetry",
            new RecordingFeatureUsageTelemetry());
        var solution = new Mock<IVsSolution>();
        string workspaceRoot = @"C:\workspace";
        string solutionFile = null;
        string userOptionsFile = null;
        solution.Setup(value => value.GetSolutionInfo(
                out workspaceRoot,
                out solutionFile,
                out userOptionsFile))
            .Returns(Microsoft.VisualStudio.VSConstants.S_OK);
        SetBaseField(toolchainSwitch, "_solution", solution.Object);
        toolchainSwitch.Command.Properties["name"] = "stable";
        var jtf = typeof(RustAnalyzerPackage).GetField(
            "_jtf",
            BindingFlags.Static | BindingFlags.NonPublic);
        jtf.Should().NotBeNull();
        var originalJtf = jtf.GetValue(null);
        try
        {
            jtf.SetValue(null, readiness.Context.Factory);
            InvokeCommand(toolchainSwitch, toolchainSwitch.Command);
            var switchLogger = GetCommandLogger(toolchainSwitch);
            ObserveBackgroundOperation(
                typeof(SwitchToolchainCommand),
                switchLogger,
                "SwitchToolchainCommand.ExecuteCore",
                Task.FromCanceled(new CancellationToken(true)));

            ((Action)(() => InvokeCommand(
                    toolchainSwitch,
                    new object())))
                .Should()
                .Throw<TargetInvocationException>()
                .Which.InnerException.Should().BeOfType<InvalidCastException>();
        }
        finally
        {
            jtf.SetValue(null, originalJtf);
        }

        var entries = provider.Entries.ToArray();
        entries.Should().HaveCount(4);
        var installObserverFailure = GetEntry(
            entries,
            typeof(InstallToolchainCommand),
            new EventId(2, "BackgroundOperationFailed"));
        installObserverFailure.Level.Should().Be(LogLevel.Error);
        installObserverFailure.Template.Should().Be(
            "Operation '{Operation}' failed unexpectedly.");
        installObserverFailure.Properties["Operation"].Should().Be(
            "InstallToolchainCommand.ExecuteCoreAsync");
        installObserverFailure.Exception.Should().BeSameAs(installFailure);
        var switchCommandFailure = GetEntry(
            entries,
            typeof(SwitchToolchainCommand),
            new EventId(1, "CommandExecutionFailed"));
        switchCommandFailure.Level.Should().Be(LogLevel.Error);
        switchCommandFailure.Template.Should().Be(
            "Operation '{Operation}' failed unexpectedly.");
        switchCommandFailure.Properties["Operation"].Should().Be(
            "BaseRustAnalyzerCommand.Execute");
        switchCommandFailure.Exception.Should()
            .BeOfType<InvalidCastException>();
        var switchFailure = GetEntry(
            entries,
            typeof(SwitchToolchainCommand),
            new EventId(2, "BackgroundOperationFailed"));
        switchFailure.Template.Should().Be(
            "Operation '{Operation}' failed unexpectedly.");
        switchFailure.Level.Should().Be(LogLevel.Error);
        switchFailure.Properties["Operation"].Should().Be(
            "SwitchToolchainCommand.ExecuteCore");
        switchFailure.Exception.Should().BeSameAs(propagationFailure);
        var propagated = GetEntry(
            entries,
            typeof(ToolchainServiceExtensions),
            new EventId(1, "ToolchainOverrideCommandStarted"));
        propagated.Properties["ExecutableName"].Should().Be("rustup");
        propagated.Properties["Arguments"].Should().Be(
            "override set stable");
        entries.Where(entry =>
                entry.Category == typeof(SwitchToolchainCommand).FullName)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(entry =>
                entry.EventId == new EventId(
                    1,
                    "CommandExecutionFailed")
                || entry.EventId == new EventId(
                    2,
                    "BackgroundOperationFailed"));
        entries.Where(entry =>
                entry.Category == typeof(SwitchToolchainCommand).FullName)
            .Select(entry => entry.EventId.Id)
            .Should()
            .OnlyHaveUniqueItems();
    }

    private static RustAnalyzerPackage CreatePackage(
        JoinableTaskContext context)
    {
        var contextField = typeof(ThreadHelper).GetField(
            "_joinableTaskContextCache",
            BindingFlags.Static | BindingFlags.NonPublic);
        contextField.Should().NotBeNull();
        lock (contextField)
        {
            var original = contextField.GetValue(null);
            try
            {
                contextField.SetValue(null, context);
                return new RustAnalyzerPackage();
            }
            finally
            {
                contextField.SetValue(null, original);
            }
        }
    }

    private static void AddPackageService(
        AsyncPackage package,
        Type serviceType,
        object service)
    {
        var servicesField = typeof(AsyncPackage).GetField(
            "asyncServices",
            BindingFlags.Instance | BindingFlags.NonPublic);
        servicesField.Should().NotBeNull();
        var services = servicesField.GetValue(package)
            as IDictionary<Guid, object>;
        services.Should().NotBeNull();
        services[serviceType.GUID] = new AsyncLazy<object>(
            () => Task.FromResult(service),
            package.JoinableTaskFactory);
    }

    private static DebugLaunchTargetProvider CreateDebugProvider(
        Func<string, bool> fileExists,
        Func<string, string, Task> showMessageBoxAsync,
        Func<PathEx, CancellationToken, Task<(PathEx Bin, PathEx Lib)>>
            getBinAndLibPathsAsync,
        Action<IServiceProvider, VsDebugTargetInfo> launchDebugger)
    {
        var constructor = typeof(DebugLaunchTargetProvider)
            .GetConstructors(
                BindingFlags.Instance | BindingFlags.NonPublic)
            .Single();
        return (DebugLaunchTargetProvider)constructor.Invoke(
            new object[]
            {
                fileExists,
                showMessageBoxAsync,
                getBinAndLibPathsAsync,
                launchDebugger,
            });
    }

    private static SwitchToolchainCommand CreateSwitchCommand(
        PrerequisiteProcessState state,
        PrerequisiteAvailabilityPolicy policy)
    {
        var constructor = typeof(SwitchToolchainCommand).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            new[]
            {
                typeof(PrerequisiteProcessState),
                typeof(PrerequisiteAvailabilityPolicy),
                typeof(Action),
            },
            null);
        constructor.Should().NotBeNull();
        return (SwitchToolchainCommand)constructor.Invoke(
            new object[] { state, policy, (Action)(() => { }), });
    }

    private static Microsoft.Extensions.Logging.ILogger GetCommandLogger<T>(
        BaseRustAnalyzerCommand<T> command)
        where T : class, new()
    {
        var property = typeof(BaseRustAnalyzerCommand<T>).GetProperty(
            "MelLogger",
            BindingFlags.Instance | BindingFlags.NonPublic);
        property.Should().NotBeNull();
        return (Microsoft.Extensions.Logging.ILogger)property.GetValue(
            command);
    }

    private static void InvokeCommand<T>(
        BaseRustAnalyzerCommand<T> command,
        object sender)
        where T : class, new()
    {
        var execute = typeof(BaseRustAnalyzerCommand<T>).GetMethod(
            "Execute",
            BindingFlags.Instance | BindingFlags.NonPublic);
        execute.Should().NotBeNull();
        execute.Invoke(
            command,
            new object[] { sender, EventArgs.Empty, });
    }

    private static void ObserveBackgroundOperation(
        Type commandType,
        Microsoft.Extensions.Logging.ILogger logger,
        string operation,
        Task task)
    {
        var observe = commandType.GetMethod(
            "ObserveBackgroundOperation",
            BindingFlags.Static | BindingFlags.NonPublic);
        observe.Should().NotBeNull();
        observe.Invoke(
            null,
            new object[] { task, logger, operation, });
    }

    private static RecordingLogEntry GetEntry(
        RecordingLogEntry[] entries,
        Type category,
        EventId eventId)
    {
        return entries.Single(entry =>
            entry.Category == category.FullName
            && entry.EventId == eventId);
    }

    private static void AssertEntry(
        RecordingLogEntry entry,
        Type category,
        LogLevel level,
        EventId eventId,
        string template)
    {
        entry.Category.Should().Be(category.FullName);
        entry.Level.Should().Be(level);
        entry.EventId.Should().Be(eventId);
        entry.EventId.Id.Should().BePositive();
        entry.Template.Should().Be(template);
    }

    private static void SetBaseField<T>(
        BaseRustAnalyzerCommand<T> command,
        string name,
        object value)
        where T : class, new()
    {
        typeof(BaseRustAnalyzerCommand<T>)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(command, value);
    }

    private static void SetField(
        object instance,
        Type declaringType,
        string name,
        object value)
    {
        var field = declaringType.GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull();
        field.SetValue(instance, value);
    }

    private static void SetProperty(
        object instance,
        Type declaringType,
        string name,
        object value)
    {
        const BindingFlags Flags = BindingFlags.Instance
            | BindingFlags.Public
            | BindingFlags.NonPublic;
        var property = declaringType.GetProperty(
            name,
            Flags);
        property.Should().NotBeNull();
        property.SetValue(instance, value);
    }

    private sealed class CategoryFaultingLoggerProvider : ILoggerProvider
    {
        private readonly string _category;
        private readonly Exception _exception;

        public CategoryFaultingLoggerProvider(
            string category,
            Exception exception)
        {
            _category = category;
            _exception = exception;
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(
            string categoryName)
        {
            return new CategoryFaultingLogger(
                categoryName,
                _category,
                _exception);
        }

        public void Dispose()
        {
        }

        private sealed class CategoryFaultingLogger
            : Microsoft.Extensions.Logging.ILogger
        {
            private readonly string _category;
            private readonly string _faultingCategory;
            private readonly Exception _exception;

            public CategoryFaultingLogger(
                string category,
                string faultingCategory,
                Exception exception)
            {
                _category = category;
                _faultingCategory = faultingCategory;
                _exception = exception;
            }

            public IDisposable BeginScope<TState>(TState state)
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel != LogLevel.None;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (_category == _faultingCategory)
                {
                    throw _exception;
                }
            }
        }
    }

    private sealed class FaultingCommand
        : BaseRustAnalyzerCommand<FaultingCommand>
    {
        private readonly Exception _exception;

        public FaultingCommand()
            : this(PrerequisiteProcessState.Current, new InvalidOperationException())
        {
        }

        public FaultingCommand(
            PrerequisiteProcessState state,
            Exception exception)
            : base(state)
        {
            _exception = exception;
        }

        public void Invoke()
        {
            Execute(this, EventArgs.Empty);
        }

        protected override void ExecuteCore(
            object sender,
            OleMenuCmdEventArgs eventArgs)
        {
            throw _exception;
        }
    }

    private sealed class ReadyFixture : IDisposable
    {
        private ReadyFixture(
            JoinableTaskContext context,
            PrerequisiteProcessState state,
            PrerequisiteAvailabilityPolicy policy)
        {
            Context = context;
            State = state;
            Policy = policy;
        }

        public JoinableTaskContext Context { get; }

        public PrerequisiteAvailabilityPolicy Policy { get; }

        public PrerequisiteProcessState State { get; }

        public static async Task<ReadyFixture> CreateAsync()
        {
            var context = new JoinableTaskContext();
            var state = new PrerequisiteProcessState(context.Factory);
            await state.GetOrEvaluateAsync(
                _ => Task.FromResult(PrerequisiteResult.Success),
                default);
            return new ReadyFixture(
                context,
                state,
                new PrerequisiteAvailabilityPolicy(
                    state,
                    Mock.Of<Microsoft.Extensions.Logging.ILogger>()));
        }

        public void Dispose()
        {
            Context.Dispose();
        }
    }
}
