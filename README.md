# Rust Tools for Visual Studio

An independent fork of [kitamstudios/rust-analyzer.vs](https://github.com/kitamstudios/rust-analyzer.vs),
maintained by [michaelwikstrom](https://github.com/michaelwikstrom/rust-analyzer.vs).
One Windows amd64 VSIX targets Visual Studio 2022 17.12+ and Visual Studio 2026 18.x.

## Install and migrate

See the [user guide](docs/user-guide.md) for local installation in Visual Studio 2026 Insiders,
creating and running Rust projects, and switching between extensions.

Build the repository with `.github/scripts/Invoke-Build.ps1` and install the canonical
`_built/projects/RustAnalyzer/RustAnalyzer.vsix`, or download that artifact from a successful
[fork build](https://github.com/michaelwikstrom/rust-analyzer.vs/actions/workflows/cdp.yml).
CI builds and tests artifacts; it does not publish releases or upload to a marketplace.

Close Visual Studio before installation. If the original **rust-analyzer.vs** extension is installed,
back up its settings and disable it in **Extensions > Manage Extensions**, then restart Visual Studio.
The fork has a distinct extension identity. If the original is still enabled, fork language services
and save formatting remain inactive; the startup prompt can disable the original and asks for a restart.
Only formatting/Clippy preferences and Cargo command arguments migrate once. Downloaded server paths
and other upstream settings are not copied; existing fork preferences are preserved.

Install **Desktop development with C++** for the bundled native project/debugger integration, and
Rust through `rustup`, with a default MSVC toolchain, `rustfmt`, and `clippy`. Rustup must be on the
Visual Studio process `PATH`. Test Explorer supports stable Rust tests. See
[Prerequisites](PREREQUISITES.md) for setup and verification.

## Rust projects and editing

**File > New > Project** includes **Rust Console**, **Rust Library**, and **Rust Workspace**, all marked
**Rust Tools**. Their Cargo names are derived from the project name in lowercase snake case. Templates
include UTF-8 Rust sources and use the installed host's default C++ toolset. Cargo resolves through
`CARGO_HOME`, the standard user installation, or `PATH`; projects contain no extension installation path.
Console and workspace projects use native Visual Studio build/debug settings for F5. Existing Cargo
projects can also be opened with **File > Open > Folder**.

Rust language services provide completion, navigation, diagnostics, and Quick Fixes. Native Save and
Save All format changed Rust buffers with rustfmt before saving; Clippy checks run after saves.
Formatting honors the nearest rustfmt configuration and package edition. Formatter errors, timeouts,
read-only buffers, and concurrent edits leave the original save available. The process is bounded to
five seconds. No manual External Tools setup is required.

**Tools > Options > Rust Tools for Visual Studio** contains **Format on save** and **Clippy on save**,
both enabled by default. Formatting changes apply on the next save; restart Visual Studio after changing
Clippy so its language server configuration is refreshed. Feature status and remaining work are tracked
in [the design](docs/design.md) and [the backlog](docs/backlog.md); broader C# feature parity is not claimed.

Report bugs in the [fork issue tracker](https://github.com/michaelwikstrom/rust-analyzer.vs/issues).
This project is not affiliated with Microsoft or the rust-analyzer project. Unconfigured builds send
no feature telemetry; see [Privacy](PRIVACY.md).

## License and attribution

This fork retains the upstream authors' copyright and **CC BY-NC-SA 4.0** license. See [LICENSE](LICENSE.txt).
The fork changes include Visual Studio diagnostic compatibility, automatic formatting and Clippy,
separate identity/settings, bundled project templates, and build-only CI.

## Acknowledgements

- [VS-RustAnalyzer](https://github.com/cchharris/VS-RustAnalyzer) for the inspiration and show how to write an 'Open Folder' extension.
- [nodejstools](https://github.com/microsoft/nodejstools/) for demonstrating good practices and utilities for writing extensions.
- [madskristensen](https://github.com/madskristensen) for being an immense store of extensions authoring tips, tricks & techniques.
- [develop-vsextension-with-github-actions](https://cezarypiatek.github.io/post/develop-vsextension-with-github-actions/) for the workflow scripts.
- [vsixcookbook](https://www.vsixcookbook.com/publish/checklist.html) for the guidance and best practices.
