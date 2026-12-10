# Rust Tools for Visual Studio user guide

## Install the local VSIX

1. In Visual Studio Installer, modify your Windows x64 **Visual Studio 2026 Insiders** installation.
   Install **Desktop development with C++** with the MSVC x64/x86 build tools and a Windows SDK.
2. Install Rust through `rustup` with a default Windows MSVC toolchain. Make sure `rustup` and
   `cargo` are on the Visual Studio process PATH. Run `rustup component add rustfmt clippy` for
   save tooling. See [Prerequisites](../PREREQUISITES.md) for Rust setup and verification.
3. If the original **rust-analyzer.vs** is installed, back up its preferences and disable it in
   **Extensions > Manage Extensions**. Close all Visual Studio windows.
4. Open the supplied Rust Tools VSIX, or `_built/projects/RustAnalyzer/RustAnalyzer.vsix` from a
   local build. Select the Insiders instance
   in VSIX Installer, and complete installation. Start Visual Studio and check that **Rust Tools
   for Visual Studio** is enabled in **Extensions > Manage Extensions**.

## Create, run, and debug

Use **File > New > Project** and select **Rust Console (Rust Tools)**, **Rust Library (Rust Tools)**,
or **Rust Workspace (Rust Tools)**. To open an existing Cargo project, use **File > Open > Folder**.

Select a runnable Cargo target as the startup target. For a console project or a workspace binary,
**F5** starts debugging and **Ctrl+F5** starts without debugging. Set a breakpoint in Rust `main`
before pressing F5 to inspect the running program. For a library, use Test Explorer to run or debug
a test.

For debugger sessions, Visual Studio provides **Tools > Options > Debugging > General >
Automatically close the console when debugging stops**. Clear it to keep the debugger console open
after the session. [Microsoft debugger settings](https://learn.microsoft.com/visualstudio/debugger/debugger-settings-and-preparation?view=visualstudio)

## Test, run Cargo commands, and format

- Open **Test > Test Explorer** to discover, run, or debug standard Rust tests in a solution or
  Open Folder. The adapter uses the workspace toolchain and supports stable libtest.
- Use **Tools > Rust Tools** for Cargo Build, Clean, Check, Clippy, Test, Run, and Format Project.
  Explorer commands use the selected item. The Tools menu uses the active Rust file when present.
  See **Output > Build** for Cargo output. From a terminal at the manifest directory, you can also
  run `cargo build`, `cargo clean`, `cargo check`, `cargo clippy`, `cargo test`, `cargo run`,
  and `cargo fmt`.
- Native **Save** and **Save All** run rustfmt before writing changed Rust buffers and schedule
  Clippy checks after saving. **Tools > Options > Rust Tools for Visual Studio** has
  **Format on save** and **Clippy on save**, both enabled by default. Restart Visual Studio
  after changing **Clippy on save**. Save edits in files targeted by **Format Project** before
  running it.

## Switch extensions or roll back

The fork has its own extension identity. While the original extension is enabled, the fork
holds back its language services and save tooling. Use **Extensions > Manage Extensions** to
disable the original and restart Visual Studio. The fork copies format and Clippy preferences
and default Cargo fmt and Clippy arguments once, preserving any existing fork preferences.
It uses its own language-server configuration and binary path.

If Visual Studio reports that the component cache is out of date after switching, close
Visual Studio and rename only the affected instance or profile's `ComponentModelCache` folder
under `%LOCALAPPDATA%\Microsoft\VisualStudio` to a backup name. Restart that instance to let
Visual Studio rebuild the cache. Keep the backup so the rename can be reversed with Visual Studio
closed.

To roll back, disable **Rust Tools for Visual Studio** and re-enable the original extension in
**Extensions > Manage Extensions**, then restart Visual Studio. Check that the original extension
is active before resuming work.

## Local verification

The final native VSIX tested on Visual Studio 18.14 had a SHA-256 beginning `1832E3`. The gate passed
690 tests and matched all 18 standalone adapter outcomes. Isolated F5 checks passed in solution
and Open Folder. In the default profile, both extensions initially being enabled produced one
upstream rust-analyzer process. After the upstream extension was disabled and the stale component
cache was rebuilt, one fork rust-analyzer process started. `hello_rust.exe` exited with code 0 and
the original sources and project files were byte-identical. All three templates appeared in New
Project. Rollback started one upstream language server, and switching back started one fork server.

Copilot was signed out before and after the check. AI behavior, full debugger option parity,
inlay hints, and native execution on a VS17 host remain unverified. Web, mobile, egui/eframe,
and Iced are planned in a later phase. [Cross-platform template plans](features/007-cross-platform-project-templates.md)
