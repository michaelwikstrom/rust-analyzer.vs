using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using KS.RustAnalyzer.LanguageService;
using Newtonsoft.Json.Linq;
using Xunit;

namespace KS.RustAnalyzer.UnitTests.Infrastructure;

[Trait("type", "UnitTests")]
public sealed class RustDocumentFormatterTests
{
    [Fact]
    public void UsesOwningPackageEditionInNestedWorkspace()
    {
        var metadata = JObject.Parse(@"{ 'packages': [
            { 'manifest_path': 'C:/project/Cargo.toml', 'edition': '2021' },
            { 'manifest_path': 'C:/project/nested/Cargo.toml', 'edition': '2024' }
        ] }");
        foreach (var package in metadata["packages"])
        {
            package["manifest_path"] = ((string)package["manifest_path"]).Replace('/', Path.DirectorySeparatorChar);
        }

        RustDocumentFormatter.GetEdition(metadata, @"C:\project\nested\src\lib.rs").Should().Be("2024");
        RustDocumentFormatter.GetEdition(metadata, @"C:\project\src\main.rs").Should().Be("2021");
        RustDocumentFormatter.GetEdition(metadata, @"C:\project-other\main.rs").Should().BeNull();
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public async Task StandaloneFormattingUsesDocumentToolchainConfigurationAndPreservesTextAsync(string newline)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ravs-formatter-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "main.rs");
        var source = "fn main(){println!(\"räksmörgås\");}" + newline;
        var calls = 0;
        var formatter = new RustDocumentFormatter((executable, arguments, workingDirectory, input, _) =>
        {
            workingDirectory.Should().Be(directory);
            calls++;
            if (calls == 1)
            {
                executable.Should().Be("rustup.exe");
                arguments.Should().Be("which rustfmt");
                return Task.FromResult(@"C:\toolchain\rustfmt.exe" + "\r\n");
            }

            executable.Should().Be(@"C:\toolchain\rustfmt.exe");
            arguments.Should().Be("--emit stdout");
            input.Should().Be(source);
            return Task.FromResult("fn main() {" + newline + newline + "    println!(\"räksmörgås\");" + newline + "}" + newline);
        });

        var result = await formatter.FormatAsync(path, source, CancellationToken.None);

        result.Should().Be("fn main() {" + newline + newline + "    println!(\"räksmörgås\");" + newline + "}" + newline);
        calls.Should().Be(2);
        File.Exists(path).Should().BeFalse();
    }
}
