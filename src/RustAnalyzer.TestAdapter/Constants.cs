using System;
using KS.RustAnalyzer.TestAdapter.Common;

namespace KS.RustAnalyzer.TestAdapter;

public static class Constants
{
    public const string ReleaseSummary = "Native Rust save formatting, Clippy diagnostics and bundled Cargo project templates.";
    public const string ReleaseNotesUrl = "https://github.com/michaelwikstrom/rust-analyzer.vs/releases";
    public const string DiscordUrl = "https://github.com/michaelwikstrom/rust-analyzer.vs/issues";
    public const string TestExperienceDemoUrl = "https://youtu.be/pE1Vr2zVCbg?t=170";
    public const string PrerequisitesUrl = "https://github.com/michaelwikstrom/rust-analyzer.vs/blob/master/PREREQUISITES.md";
    public const string RateExtensionUrl = "https://github.com/michaelwikstrom/rust-analyzer.vs/issues";

    public const string RustLanguageContentType = "rust";
    public const string RustFileExtension = ".rs";
    public const string ManifestFileName = "Cargo.toml"; // NOTE: cargo.exe requires caps 'C'.
    public const string ManifestFileExtension = ".toml";
    public const string RustupSettingsFileName = "settings.toml";

    public const string RustUpExe = "rustup.exe";
    public const string RAExeNameNoExtension = "rust-analyzer";
    public const string CargoExe = "cargo.exe";

    public const string ConfigurationSectionName = "rust-analyzer.vs";
    public const string RAVsVersion = "RAVsVersion";

    public const string ExecutorUriString = "executor://RustTestExecutor/v1";

    public const string ManifestExtension = ".toml";
    public const string TestsContainerExtension = ".rusttests";
    public const string TestContainersSearchPattern = $"*{TestsContainerExtension}";

    public const string RlsLatestInPackageVersion = "2026-12-07";
    public static readonly Version MinimumRequiredVsVersion = new(17, 12);

    public static readonly PathEx TestsContainerExtension2 = (PathEx)TestsContainerExtension;
    public static readonly PathEx ManifestFileName2 = (PathEx)ManifestFileName;
    public static readonly PathEx RustFileExtension2 = (PathEx)".rs";

    public static readonly PathEx CargoExe2 = (PathEx)CargoExe;
}
