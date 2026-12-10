using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using KS.RustAnalyzer.Tests.Common;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Moq;
using Xunit;

namespace KS.RustAnalyzer.TestAdapter.UnitTests.Cargo;

[Trait("type", "UnitTests")]
public sealed class TestTargetRoutingTests
{
    [Fact]
    public void SameNameTargetsHaveDistinctSourcesAndVSTestIdentities()
    {
        var workspace = WorkspaceAt(@"C:\routing-fixture");
        var package = workspace.Packages[0];
        var bin = AddTarget(package, Workspace.Kind.Bin, @"C:\routing-fixture\src\main.rs");
        var integration = AddTarget(package, Workspace.Kind.Test, @"C:\routing-fixture\tests\same.rs");
        var first = Case(bin.GetTestContainerPath("dev"), bin.GetTestTargetId());
        var second = Case(integration.GetTestContainerPath("dev"), integration.GetTestTargetId());
        first.Source.Should().NotBe(second.Source);
        first.Id.Should().NotBe(second.Id);
        TestExecutor.ResolveSelected(new[] { second, }, new[] { first, second, }).Should().ContainSingle().Which.Should().BeSameAs(second);
    }

    [Fact]
    public void LegacyAmbiguousOrStaleCasesRequireRediscovery()
    {
        var first = Case(@"C:\routing-fixture\old.rusttests", "bin");
        var second = Case(first.Source, "integration");
        var legacy = Case(first.Source, null);
        Action ambiguous = () => TestExecutor.ResolveSelected(new[] { legacy, }, new[] { first, second, });
        Action stale = () => TestExecutor.ResolveSelected(new[] { first, }, new[] { second, });
        ambiguous.Should().Throw<InvalidDataException>().WithMessage("*Rediscover*");
        stale.Should().Throw<InvalidDataException>().WithMessage("*Rediscover*");
    }

    [Fact]
    public async Task MetadataSeedingCreatesDistinctContainersWithoutABuildAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rust-target-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var workspace = WorkspaceAt(directory);
            var package = workspace.Packages[0];
            AddTarget(package, Workspace.Kind.Bin, Path.Combine(directory, "src", "main.rs"));
            AddTarget(package, Workspace.Kind.Test, Path.Combine(directory, "tests", "same.rs"));
            var cargo = new Mock<IToolchainService>(MockBehavior.Strict);
            cargo.Setup(service => service.GetWorkspaceAsync(package.ManifestPath, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
            var snapshot = new CargoTestContainerSnapshot(cargo.Object, TestHelpers.LoggerFactory.CreateLogger("snapshot"));
            var paths = await snapshot.CreateAsync(new[] { package.ManifestPath, }, _ => Task.FromResult(new BuildTargetInfo { Profile = "dev", AdditionalTestExecutionArguments = "--include-ignored", }), default);
            paths.Should().HaveCount(2).And.OnlyHaveUniqueItems();
            var containers = await Task.WhenAll(paths.Select(path => path.ReadTestContainerAsync(default)));
            containers.Select(container => container.TargetId).Should().OnlyHaveUniqueItems().And.NotContainNulls();
            containers.Should().OnlyContain(container => container.TestExes.Length == 0 && container.AdditionalTestExecutionArguments == "--include-ignored");
            cargo.Verify(service => service.GetWorkspaceAsync(package.ManifestPath, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task PublishingSettingsReplacesTheFileWhileAnOldReaderIsOpenAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rust-test-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = (PathEx)Path.Combine(directory, "fixture.rusttests");
            var manifest = (PathEx)Path.Combine(directory, "Cargo.toml");
            await path.WriteTestContainerAsync(manifest, (PathEx)directory, string.Empty, "old", string.Empty, "dev", Array.Empty<PathEx>(), default);
            var original = await path.ReadAllTextAsync(default);
            using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));

            await path.WriteTestContainerAsync(manifest, (PathEx)directory, string.Empty, "new", string.Empty, "dev", Array.Empty<PathEx>(), default);

            (await reader.ReadToEndAsync()).Should().Be(original);
            (await path.ReadTestContainerAsync(default)).AdditionalTestExecutionArguments.Should().Be("new");
            Directory.GetFiles(directory).Should().Equal((string)path);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static Workspace WorkspaceAt(string directory)
    {
        var workspace = new Workspace { WorkspaceRoot = (PathEx)directory, TargetDirectory = (PathEx)Path.Combine(directory, "target"), };
        workspace.Packages.Add(new Workspace.Package { Name = "fixture", Id = "path+file:///fixture#0.1.0", ManifestPath = (PathEx)Path.Combine(directory, "Cargo.toml"), });
        return workspace;
    }

    private static Workspace.Target AddTarget(Workspace.Package package, Workspace.Kind kind, string path)
    {
        var target = new Workspace.Target { Name = "same", Kinds = new[] { kind, }, CrateTypes = new[] { Workspace.CrateType.Bin, }, SourcePath = (PathEx)path, };
        package.Targets.Add(target);
        return target;
    }

    private static TestCase Case(string source, string target)
    {
        var test = new TestCase("same.nested.works", new Uri(Constants.ExecutorUriString), source);
        if (target != null)
        {
            test.SetPropertyValue(TestDiscovererCommon.TargetIdentityProperty, target);
        }

        test.SetPropertyValue(TestDiscovererCommon.RustNameProperty, "nested::works");
        return test;
    }
}
