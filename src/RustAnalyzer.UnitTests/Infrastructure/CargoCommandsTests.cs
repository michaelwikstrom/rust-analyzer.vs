using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.Infrastructure;
using KS.RustAnalyzer.Shell;
using KS.RustAnalyzer.TestAdapter.Cargo;
using KS.RustAnalyzer.TestAdapter.Common;
using Moq;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class CargoCommandsTests
{
    private const string Root = @"C:\Cargo Workspace";
    private const string Manifest = Root + @"\Cargo.toml";
    private const string AppManifest = Root + @"\app\Cargo.toml";
    private const string Main = Root + @"\app\src\main.rs";
    private const string Example = Root + @"\app\examples\example.rs";

    [Theory]
    [InlineData("+beta --features example", "+stable", "+nightly", null, "+beta --features example", "+beta")]
    [InlineData(" ", "+stable", "+nightly", null, "+stable", "+stable")]
    [InlineData(null, "", "+nightly", null, "+nightly", "+nightly")]
    [InlineData("--locked", "+stable", "+nightly", null, "--locked", null)]
    [InlineData("+beta", "+stable", "+nightly", "+nightly --all-targets", "+beta", "+nightly")]
    public void ResolvesTargetThenManifestThenGlobalSettings(
        string target, string manifest, string defaults, string verbArgs, string expectedBuild, string expectedToolchain)
    {
        var settings = new Mock<ISettingsService>();
        settings.Setup(service => service.GetRaw(SettingsInfo.TypeAdditionalBuildArguments, (PathEx)Example)).Returns(target);
        settings.Setup(service => service.GetRaw(SettingsInfo.TypeAdditionalBuildArguments, (PathEx)AppManifest)).Returns(manifest);
        var method = typeof(CargoCommands).GetMethod("GetBuildArguments", BindingFlags.NonPublic | BindingFlags.Static);
        var build = (string)method.Invoke(null, new object[] { settings.Object, (PathEx)Example, (PathEx)AppManifest, defaults, });
        var arguments = CargoCommandArguments.Create("clippy", AppManifest, "app", null, null, build, verbArgs, null);

        build.Should().Be(expectedBuild);
        CargoCommandArguments.GetToolchain(build, verbArgs).Should().Be(expectedToolchain);
        arguments[0].Should().Be(expectedToolchain ?? "clippy");
    }

    [Fact]
    public async Task DiscoveryRetriesMetadataAfterThePreferredToolchainFailsAsync()
    {
        var attempts = new List<string>();
        var workspace = MakeWorkspace();
        var method = typeof(CargoCommands).GetMethod("ResolveMetadataAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Func<string, Task<Workspace>> readMetadata = toolchain =>
        {
            attempts.Add(toolchain);
            return toolchain == "+stable" ? Task.FromResult(workspace)
                : Task.FromException<Workspace>(new InvalidOperationException("unusable toolchain").AddExitCode(1));
        };
        var read = (Task<(Workspace Workspace, string Toolchain)>)method.Invoke(null, new object[]
        {
            readMetadata, new[] { "+unavailable", "+stable", null, }, CancellationToken.None,
        });

        var result = await read;

        result.Workspace.Should().BeSameAs(workspace);
        result.Toolchain.Should().Be("+stable");
        attempts.Should().Equal("+unavailable", "+stable");
    }

    [Fact]
    public void RunKeepsToolchainManifestProfileTargetAndProgramArgumentsDistinct()
    {
        var target = MakeTarget("example", Example, Workspace.Kind.Example);
        var arguments = CargoCommandArguments.Create(
            "run",
            AppManifest,
            "app",
            target,
            "Debug",
            @"+stable --profile fast --target-dir ""C:\Build Output"" --features cool",
            null,
            @"""hello world"" --flag");

        arguments.Should().Equal(
            new[]
            {
                "+stable", "run", "--manifest-path", AppManifest, "--package", "app",
                "--example", "example", "--profile", "fast", "--target-dir", @"C:\Build Output", "--features", "cool", "--", "hello world", "--flag",
            });
    }

    [Fact]
    public void CleanKeepsProfileAndTargetDirectoryButDropsCompileOnlyOptions()
    {
        var arguments = CargoCommandArguments.Create("clean", Manifest, null, null, "Release", @"+stable --features test --target-dir ""C:\Build Output"" --locked", null, null);

        arguments.Should().Equal(
            "+stable", "clean", "--manifest-path", Manifest, "--profile", "release", "--target-dir", @"C:\Build Output", "--locked");
    }

    [Fact]
    public void ClippyKeepsCargoOptionsBeforeLintArguments()
    {
        var arguments = CargoCommandArguments.Create("clippy", Manifest, null, null, "Debug", "--features cool -- -W unused", "--all-targets -- -D warnings", null);

        arguments.Should().Equal(
            new[]
            {
                "clippy", "--manifest-path", Manifest, "--workspace", "--profile", "dev", "--features", "cool",
                "--all-targets", "--", "-W", "unused", "-D", "warnings",
            });
    }

    [Theory]
    [InlineData("--manifest-path elsewhere")]
    [InlineData("--bin wrong")]
    [InlineData("-pwrong")]
    public void ArgumentsCannotOverrideTheChosenRunTarget(string buildOptions)
    {
        Action plan = () => CargoCommandArguments.Create("run", AppManifest, "app", MakeTarget("app", Main), "dev", buildOptions, null, null);

        plan.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void AWorkspaceManifestPresentsAnExplicitScopeChoice()
    {
        var workspace = MakeWorkspace();
        var choices = Choices("test", Manifest, Manifest, workspace);

        choices.Should().BeEquivalentTo(
            $"Entire workspace ({Manifest})", $"app ({AppManifest})", $@"library ({Root}\library\Cargo.toml)");
    }

    [Fact]
    public void ExplorerDirectoryScopesRunAndFormatToTheSelectedPackages()
    {
        const string group = Root + @"\crates\group";
        const string libraryManifest = group + @"\lib\Cargo.toml";
        const string toolManifest = Root + @"\tools\app\Cargo.toml";
        var workspace = new Workspace { WorkspaceRoot = (PathEx)Root, };
        var library = new Workspace.Package { Name = "library", ManifestPath = (PathEx)libraryManifest, };
        var app = new Workspace.Package { Name = "app", ManifestPath = (PathEx)toolManifest, };
        app.Targets.Add(MakeTarget("app", group + @"\linked.rs"));
        workspace.Packages.Add(library);
        workspace.Packages.Add(app);

        Choices("run", group, Manifest, workspace, isDirectory: true).Should().BeEmpty();
        Choices("fmt", group, Manifest, workspace, isDirectory: true).Should().Equal($"library ({libraryManifest})");
        Choices("fmt", Root, Manifest, workspace, isDirectory: true).Should().BeEquivalentTo(
            $"Entire workspace ({Manifest})", $"library ({libraryManifest})", $"app ({toolManifest})");
        Choices("run", Root, Manifest, workspace, isDirectory: true).Should().Equal($"app / app [Bin] ({toolManifest})");
        Choices("run", Root + @"\tools\app\src", toolManifest, workspace, isDirectory: true)
            .Should().Equal($"app / app [Bin] ({toolManifest})");
        Choices("fmt", group + @"\lib\src", libraryManifest, workspace, isDirectory: true).Should().Equal($"library ({libraryManifest})");
        Choices("run", group + @"\linked.rs", Manifest, workspace).Should().Equal($"app / app [Bin] ({toolManifest})");
    }

    [Fact]
    public void RunUsesAnExactSourceAndRequiresAChoiceForOtherFiles()
    {
        var workspace = MakeWorkspace();

        Choices("run", Example, AppManifest, workspace).Should().Equal($"app / example [Example] ({AppManifest})");
        Choices("run", Root + @"\app\src\module.rs", AppManifest, workspace).Should().BeEquivalentTo(
            $"app / app [Bin] ({AppManifest})", $"app / example [Example] ({AppManifest})");
        Choices("run", @"C:\Unrelated\other.rs", null, workspace).Should().BeEmpty();
    }

    [Fact]
    public void FormatProbeChecksTheSameWorkspaceWithoutWriting()
    {
        var arguments = CargoCommandArguments.Create(
            "fmt", Manifest, null, null, "Release", "+stable", "-- --edition 2024", null);

        CargoCommandArguments.FormatProbe(arguments).Should().Equal(
            "+stable", "fmt", "--manifest-path", Manifest, "--all", "--check", "--", "--edition", "2024", "--verbose");
        arguments.Should().NotContain("--check");
    }

    [Fact]
    public void FormatPackageCannotExpandToAllMembersThroughDefaults()
    {
        var arguments = CargoCommandArguments.Create("fmt", AppManifest, "app", null, "Release", "+stable", "--all -- --edition 2024", null);

        arguments.Should().Equal("+stable", "fmt", "--manifest-path", AppManifest, "--package", "app", "--", "--edition", "2024");
    }

    [Fact]
    public void FormatScopeIncludesCleanLinkedFilesAndNormalizesWindowsMonikers()
    {
        var output = new[]
        {
            @"Formatting \\?\C:\Cargo Workspace\app\src\main.rs",
            @"Formatting \\?\C:\Shared Sources\module.rs",
            @"Formatting \\?\UNC\server\share\linked.rs",
            @"Diff in C:\Unrelated\other.rs:4:",
        };
        var method = typeof(CargoCommands).GetMethod("GetFormatPaths", BindingFlags.NonPublic | BindingFlags.Static);
        var files = (HashSet<string>)method.Invoke(null, new object[] { output, });

        files.Should().BeEquivalentTo(Main, @"C:\Shared Sources\module.rs", @"\\server\share\linked.rs");
        files.Contains(@"c:\shared sources\module.rs").Should().BeTrue();
    }

    private static string[] Choices(string verb, string path, string manifest, Workspace workspace, bool isDirectory = false)
    {
        var method = typeof(CargoCommands).GetMethod("GetChoices", BindingFlags.NonPublic | BindingFlags.Static);
        var choices = (IEnumerable)method.Invoke(null, new object[] { verb, path, manifest, isDirectory, new[] { workspace, }, });
        return choices.Cast<object>().Select(choice => (string)choice.GetType().GetProperty("Label").GetValue(choice)).ToArray();
    }

    private static Workspace MakeWorkspace()
    {
        var workspace = new Workspace { WorkspaceRoot = (PathEx)Root, };
        var app = new Workspace.Package { Name = "app", ManifestPath = (PathEx)AppManifest, };
        app.Targets.Add(MakeTarget("app", Main));
        app.Targets.Add(MakeTarget("example", Example, Workspace.Kind.Example));
        workspace.Packages.Add(app);
        workspace.Packages.Add(new Workspace.Package { Name = "library", ManifestPath = (PathEx)(Root + @"\library\Cargo.toml"), });
        return workspace;
    }

    private static Workspace.Target MakeTarget(string name, string source, Workspace.Kind kind = Workspace.Kind.Bin)
        => new()
        {
            Name = name,
            SourcePath = (PathEx)source,
            Kinds = new[] { kind, },
            CrateTypes = new[] { Workspace.CrateType.Bin, },
        };
}
