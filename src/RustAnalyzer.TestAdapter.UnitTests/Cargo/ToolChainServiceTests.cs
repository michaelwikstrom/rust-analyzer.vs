using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ApprovalTests;
using ApprovalTests.Namers;
using ApprovalTests.Reporters;
using FluentAssertions;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using KS.RustAnalyzer.Tests.Common;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests.Cargo;

[Trait("type", "IntegrationTests")]
public sealed class ToolchainServiceTests
{
    private readonly IToolchainService _tcs =
        new ToolchainService(TestHelpers.Telemetry, TestHelpers.LoggerFactory);

    [Theory]
    [InlineData(@"hello_world")]
    [InlineData(@"hello_workspace")]
    [InlineData(@"workspace_mixed")]
    [UseReporter(typeof(RaVsDiffReporter))]
    public async Task GetMetadataTestsAsync(string workspaceRelRoot)
    {
        NamerFactory.AdditionalInformation = workspaceRelRoot.ReplaceInvalidChars();
        var manifestPath = TestHelpers.ThisTestRoot.Combine((PathEx)workspaceRelRoot, Constants.ManifestFileName2);

        var wmd = await _tcs.GetWorkspaceAsync(manifestPath, default);

        var normalizedStr = wmd.SerializeAndNormalizeObject();
        Approvals.Verify(normalizedStr);
    }

    [Theory]
    [InlineData(@"hello_world")]
    [InlineData(@"hello_library")]
    [InlineData(@"hello_workspace")]
    [InlineData(@"workspace_mixed")]
    public async Task CheckParentsTestsAsync(string workspaceRelRoot)
    {
        var manifestPath = TestHelpers.ThisTestRoot.Combine((PathEx)workspaceRelRoot, Constants.ManifestFileName2);

        var wmd = await _tcs.GetWorkspaceAsync(manifestPath, default);
        var targetParents = wmd.Packages.Select(p => (p, tp: p.Targets.Select(t => t.Parent)));

        wmd.Packages.Should().OnlyContain(p => p.Parent == wmd);
        targetParents.Should().OnlyContain(e => e.tp.All(p => p == e.p));
    }

    [Theory]
    [InlineData(@"hello_world")]
    [InlineData(@"hello_world/src/..")]
    [InlineData(@"hello_library")]
    [InlineData(@"workspace_mixed")]
    public async Task RootPackageIsNotAddedAsync(string workspaceRelRoot)
    {
        var manifestPath = TestHelpers.ThisTestRoot.Combine((PathEx)workspaceRelRoot, Constants.ManifestFileName2);

        var wmd = await _tcs.GetWorkspaceAsync(manifestPath, default);

        wmd.Packages.Should().NotContain(p => p.Name == Workspace.Package.RootPackageName || !p.IsPackage);
        wmd.Packages.Should().OnlyContain(p => p.IsPackage);
    }

    [Theory]
    [InlineData(@"hello_workspace")]
    [InlineData(@"hello_workspace/main/..")]
    public async Task RootPackageIsAddedAsync(string workspaceRelRoot)
    {
        var manifestPath = TestHelpers.ThisTestRoot.Combine((PathEx)workspaceRelRoot, Constants.ManifestFileName2);

        var wmd = await _tcs.GetWorkspaceAsync(manifestPath, default);

        wmd.Packages.Should().ContainSingle(p => p.Name == Workspace.Package.RootPackageName && !p.IsPackage);
    }

    [Theory]
    [InlineData(@"hello_world", "dev")]
    [InlineData(@"hello_library", "dev")]
    [InlineData(@"hello_workspace", "dev")]
    [InlineData(@"workspace_mixed", "dev")]
    [UseReporter(typeof(RaVsDiffReporter))]
    public async Task BuildTestsAsync(string workspaceRelRoot, string profile)
    {
        NamerFactory.AdditionalInformation = workspaceRelRoot.ReplaceInvalidChars();
        var workspacePath = TestHelpers.ThisTestRoot + (PathEx)workspaceRelRoot;
        var manifestPath = workspacePath + Constants.ManifestFileName2;
        var targetPath = (workspacePath + (PathEx)@"target").MakeProfilePath(profile);

        var success = await _tcs.DoBuildAsync(workspacePath, manifestPath, profile);

        success.Should().BeTrue();
        var tasks = Directory.EnumerateFiles(targetPath, Constants.TestContainersSearchPattern)
            .Select(async f => (path: (PathEx)f, container: JsonConvert.DeserializeObject<TestContainer>(await ((PathEx)f).ReadAllTextAsync(default))));
        var tcs = await Task.WhenAll(tasks);
        var normalizedStr = tcs.SerializeAndNormalizeObject();
        Approvals.Verify(normalizedStr);
    }

    [Theory]
    [InlineData(@"bin_with_example", "dev")]
    public async Task AdditionalBuildArgsTestsAsync(string workspaceRelRoot, string profile)
    {
        var workspacePath = TestHelpers.ThisTestRoot + (PathEx)workspaceRelRoot;
        var manifestPath = workspacePath + Constants.ManifestFileName2;

        var success = await _tcs.DoBuildAsync(workspacePath, manifestPath, profile, additionalBuildArgs: @"--config ""build.rustflags = '--cfg foo'""");

        success.Should().BeTrue();
    }

    [Theory]
    [InlineData(@"hello_world", "hello_world_hello_world.rusttests", "release", new string[] { "hello_world-*.exe" })] // No tests.
    [InlineData(@"hello_library", "hello_lib_libhello_lib.rusttests", "release", new[] { "hello_lib-*.exe" })] // Has tests.
    [UseReporter(typeof(RaVsDiffReporter))]
    public async Task GetTestSuiteTestsAsync(string workspaceRelRoot, string containerName, string profile, string[] testExes)
    {
        NamerFactory.AdditionalInformation = workspaceRelRoot.ReplaceInvalidChars();
        var workspacePath = TestHelpers.ThisTestRoot + (PathEx)workspaceRelRoot;
        var manifestPath = workspacePath + Constants.ManifestFileName2;
        var targetPath = (workspacePath + (PathEx)@"target").MakeProfilePath(profile);
        var tcPath = targetPath + (PathEx)containerName;

        await _tcs.DoBuildAsync(workspacePath, manifestPath, profile);
        var testSuites = await (await _tcs.GetTestSuiteInfoAsync(tcPath, profile, default)).ToTaskEnumerableAsync();
        var tc = JsonConvert.DeserializeObject<TestContainer>(await tcPath.ReadAllTextAsync(default));

        tc.TestExes.Should().BeEmpty();
        testSuites.Select(suite => suite.Exe).Should().OnlyContain(exe => exe.FileExists());
        testSuites.Select(suite => Regex.Replace(suite.Exe.GetFileName(), @"\-[\da-f]{16}\.", "-*.", RegexOptions.IgnoreCase)).Should().BeEquivalentTo(testExes);
        tc.Profile.Should().Be(profile);
        tc.ThisPath.Should().Be(tcPath);
        testSuites.Should().HaveCount(testExes.Length);
        testSuites.Select(x => x.Container.ThisPath).Should().OnlyContain(x => x == tcPath);
        var normalizedStr = testSuites.OrderBy(x => (string)x.Exe.GetFileName(), StringComparer.OrdinalIgnoreCase).SerializeAndNormalizeObject();
        Approvals.Verify(normalizedStr);
    }

    [Fact]
    public async Task MetadataFailureUsesToolchainAndProcessCategoriesAsync()
    {
        var telemetry = new RecordingFeatureUsageTelemetry();
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var service = new ToolchainService(telemetry, factory);
        var manifestPath = TestHelpers.ThisTestRoot.Combine(
            (PathEx)"not_a_project",
            Constants.ManifestFileName2);

        Func<Task> getWorkspace = async () =>
            await service.GetWorkspaceAsync(manifestPath, default);

        var exception = (await getWorkspace.Should()
            .ThrowAsync<InvalidOperationException>()).Which;
        provider.Entries.Should().Contain(
            entry => entry.Category == typeof(ProcessRunner).FullName
                && entry.EventId == new EventId(1, "ProcessStarted")
                && entry.Level == LogLevel.Information);
        provider.Entries.Should().Contain(
            entry => entry.Category == typeof(ProcessRunner).FullName
                && entry.EventId == new EventId(2, "ProcessFinished")
                && entry.Level == LogLevel.Information);
        var failure = provider.Entries.Single(
            entry => entry.EventId.Id == 2
                && entry.Category == typeof(ToolchainService).FullName);
        failure.EventId.Name.Should().Be("WorkspaceMetadataFailed");
        failure.Level.Should().Be(LogLevel.Error);
        failure.Template.Should().Be(
            "Unable to obtain metadata for file {ManifestPath}.");
        failure.Properties["ManifestPath"].Should().Be(manifestPath);
        failure.Exception.Should().BeSameAs(exception);
        telemetry.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingTestArtifactsUseStructuredToolchainContractsAsync()
    {
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var service = new ToolchainService(TestHelpers.Telemetry, factory);
        var paths = "hello_world".GetTestPaths("release");
        var testContainerPath = paths.TargetPath
            + (PathEx)"hello_world_hello_world.rusttests";
        await service.DoBuildAsync(
            paths.WorkspacePath,
            paths.ManifestPath,
            "release",
            additionalTestDiscoveryArguments: "--examples");

        Func<Task> discover = async () =>
            await service.GetTestSuiteInfoAsync(
                testContainerPath,
                "release",
                default);

        var exception = (await discover.Should()
            .ThrowAsync<InvalidOperationException>()).Which;
        var discovery = GetToolchainEntry(
            provider,
            new EventId(3, "TestSuiteDiscoveryStarted"),
            LogLevel.Information,
            "GetTestSuiteInfoAsync: Finding tests for {TestContainerPath}");
        discovery.Properties["TestContainerPath"]
            .Should().Be(testContainerPath);
        discovery.Exception.Should().BeNull();

        var cargoVersion = GetToolchainEntry(
            provider,
            new EventId(4, "CargoVersionResolved"),
            LogLevel.Information,
            "Using: {CargoVersion}");
        cargoVersion.Properties["CargoVersion"].Should().BeOfType<string>()
            .Which.Should().NotBeNullOrWhiteSpace();
        cargoVersion.Exception.Should().BeNull();

        var rustCompilerVersion = GetToolchainEntry(
            provider,
            new EventId(5, "RustCompilerVersionResolved"),
            LogLevel.Information,
            "Using: {RustCompilerVersion}");
        rustCompilerVersion.Properties["RustCompilerVersion"]
            .Should().BeOfType<string>()
            .Which.Should().NotBeNullOrWhiteSpace();
        rustCompilerVersion.Exception.Should().BeNull();

        var missingArtifacts = GetToolchainEntry(
            provider,
            new EventId(6, "TestArtifactsMissing"),
            LogLevel.Error,
            "Cargo produced no structured test executable artifacts. Command line '{Arguments}'. Exit code: {ExitCode}");
        missingArtifacts.Properties["Arguments"].Should().BeOfType<string>()
            .Which.Should().Contain("--examples");
        missingArtifacts.Properties["ExitCode"].Should().Be(0);
        missingArtifacts.Exception.Should().BeSameAs(exception);

        var metadataFailure = GetToolchainEntry(
            provider,
            new EventId(8, "TestSuiteMetadataFailed"),
            LogLevel.Error,
            "Unable to obtain metadata for file {ManifestPath}.");
        metadataFailure.Properties["ManifestPath"]
            .Should().Be(paths.ManifestPath);
        metadataFailure.Exception.Should().BeSameAs(exception);
    }

    [Fact]
    public async Task LegacyContainerResolutionLeavesNewerSettingsIntactAsync()
    {
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var service = new ToolchainService(TestHelpers.Telemetry, factory);
        var paths = "hello_world".GetTestPaths("release");
        var testContainerPath = paths.TargetPath
            + (PathEx)"hello_world_hello_world.rusttests";
        await service.DoBuildAsync(
            paths.WorkspacePath,
            paths.ManifestPath,
            "release");
        var staleExecutable = paths.TargetPath.Combine((PathEx)"stale.exe");
        await testContainerPath.WriteTestContainerAsync(paths.ManifestPath, paths.TargetPath, string.Empty, string.Empty, string.Empty, "release", new[] { staleExecutable, }, default);
        var legacy = await testContainerPath.ReadTestContainerAsync(default);
        legacy.TargetId.Should().BeNull();
        await testContainerPath.WriteTestContainerAsync(paths.ManifestPath, paths.TargetPath, "--examples", "--include-ignored", string.Empty, "release", Array.Empty<PathEx>(), default, "new-target");
        var published = await testContainerPath.ReadAllTextAsync(default);

        var suites = await service.GetTestSuiteInfoAsync(legacy, legacy.Profile, default, forDebugging: false);
        var suite = await suites.Single();

        suite.Exe.Should().NotBe(staleExecutable);
        suite.Exe.FileExists().Should().BeTrue();
        suite.Tests.Should().BeEmpty();
        (await testContainerPath.ReadAllTextAsync(default)).Should().Be(published);
    }

    [Fact]
    public async Task UnsupportedHarnessFailsDiscoveryWithoutANightlyRecommendationAsync()
    {
        using var provider = new RecordingLoggerProvider();
        using var factory = new LoggerFactory(new[] { provider, });
        var service = new ToolchainService(TestHelpers.Telemetry, factory);
        var paths = "hello_world".GetTestPaths("release");
        var testContainerPath = paths.TargetPath
            + (PathEx)"hello_world_hello_world.rusttests";
        await service.DoBuildAsync(
            paths.WorkspacePath,
            paths.ManifestPath,
            "release");
        var testSuites = await service.GetTestSuiteInfoAsync(
            testContainerPath,
            "release",
            default);
        var testExecutable = (await testSuites.Single()).Exe;
        var backupPath = (string)testExecutable + ".t10-backup";
        File.Move(testExecutable, backupPath);

        try
        {
            File.Copy(
                Environment.GetEnvironmentVariable("ComSpec"),
                testExecutable);
            Func<Task> discover = async () => await testSuites.Single();
            await discover.Should().ThrowAsync<InvalidDataException>();
        }
        finally
        {
            File.Delete(testExecutable);
            File.Move(backupPath, testExecutable);
        }

        provider.Entries.Should().NotContain(entry => entry.EventId.Name == "NightlyToolchainRequired");
    }

    private static RecordingLogEntry GetToolchainEntry(
        RecordingLoggerProvider provider,
        EventId eventId,
        LogLevel level,
        string template)
    {
        var entry = provider.Entries.Single(
            candidate => candidate.Category == typeof(ToolchainService).FullName
                && candidate.EventId == eventId);
        entry.Level.Should().Be(level);
        entry.Template.Should().Be(template);
        return entry;
    }
}
