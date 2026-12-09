using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using KS.RustAnalyzer.Templates;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public class RustProjectTemplateTests
{
    [Theory]
    [InlineData("HelloWorld", "hello_world")]
    [InlineData("HTTPServer", "http_server")]
    [InlineData("My Project-2", "my_project_2")]
    [InlineData("42App", "rust_42_app")]
    [InlineData("Core", "rust_core")]
    [InlineData("Type", "rust_type")]
    [InlineData("___", "rust_app")]
    public void ProjectNamesBecomeSnakeCaseCargoNames(string projectName, string expected)
    {
        RustProjectWizard.CargoName(projectName).Should().Be(expected);
    }

    [Theory]
    [InlineData("Console")]
    [InlineData("Library")]
    [InlineData("Workspace")]
    public void ShippedTemplatesHaveUniqueIdentityMatchingWizardAndUnicodeSource(string kind)
    {
        var path = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "RustAnalyzer", "RustAnalyzer.vsix"));
        using var archive = ZipFile.OpenRead(path);
        var prefix = $"ProjectTemplates/Rust{kind}/";
        using var templateStream = archive.GetEntry($"{prefix}Rust{kind}.vstemplate").Open();
        var template = XDocument.Load(templateStream);
        var ns = template.Root.Name.Namespace;
        template.Root.Element(ns + "TemplateData").Element(ns + "TemplateID").Value
            .Should().Be($"michaelwikstrom.RustTools.{kind}");
        template.Root.Element(ns + "WizardExtension").Element(ns + "Assembly").Value
            .Should().Be(typeof(RustProjectWizard).Assembly.FullName);

        var sources = archive.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal) && entry.FullName.EndsWith(".rs", StringComparison.Ordinal)).ToArray();
        sources.Should().NotBeEmpty();
        foreach (var source in sources)
        {
            using var stream = source.Open();
            var preamble = new byte[3];
            stream.Read(preamble, 0, preamble.Length).Should().Be(3);
            preamble.Should().Equal(Encoding.UTF8.GetPreamble());
        }

        using var projectStream = archive.GetEntry(prefix + "RustProject.vcxproj").Open();
        var project = XDocument.Load(projectStream);
        var projectNs = project.Root.Name.Namespace;
        project.Descendants(projectNs + "PlatformToolset").Single().Value.Should().Be("$(DefaultPlatformToolset)");
        project.Descendants(projectNs + "DisableFastUpToDateCheck").Single().Value.Should().Be("true");
        project.Descendants(projectNs + "CargoExe").Select(element => element.Value).Should().Contain("$(CARGO_HOME)\\bin\\cargo.exe");
        project.Descendants(projectNs + "NMakeBuildCommandLine").Single().Value.Should().Contain("$(CargoExe)").And.Contain("--target-dir");
    }

    [Fact]
    public void CompiledPackageRegistrationUsesForkIdentity()
    {
        typeof(RustAnalyzerPackage).GUID.Should().Be(new Guid("65707791-0942-416d-9e19-3fa588d9e8d0"));
    }

    [Fact]
    public void ShippedWizardAssemblyAssetRegistersItsCompiledIdentity()
    {
        var path = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "RustAnalyzer", "RustAnalyzer.vsix"));
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("extension.vsixmanifest").Open();
        var manifest = XDocument.Load(stream);
        var ns = manifest.Root.Name.Namespace;
        var asset = manifest.Root.Element(ns + "Assets").Elements(ns + "Asset")
            .Single(element => element.Attribute("Type").Value == "Microsoft.VisualStudio.Assembly");
        asset.Attribute("AssemblyName").Value.Should().Be(typeof(RustProjectWizard).Assembly.FullName);
        archive.GetEntry(asset.Attribute("Path").Value).Should().NotBeNull();
    }
}
