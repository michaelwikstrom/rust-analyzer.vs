# Feature: Cross-platform Rust project templates

**Branch:** vibe/007-cross-platform-project-templates
**Status:** Planned after feature 006 core release

## Requirements

The user explicitly requested continuing after the core release with mobile and browser support, including **project templates** in Visual Studio's New Project dialog. Templates and IDE integration belong in the same VSIX; platform toolchains, SDKs and accounts remain prerequisites.

The user explicitly selected **both egui/eframe and Iced project templates**. Include both alongside webview-based/shared UI choices. Distinguish Rust-authored UI, native rendering and operating-system-native widgets.

## Template families to evaluate

| Family | Intended purpose | Decision/evidence |
|--------|------------------|-------------------|
| Native Rust UI: egui/eframe | Interactive desktop tools and browser builds | Required by user; framework/backend targets require build evidence |
| Native Rust UI: Iced | Reactive Rust desktop applications | Required by user; validate supported targets individually |
| Shared Rust UI: Dioxus | Desktop, browser, Android and iOS from shared Rust UI | Recommended to user; default-framework preference still pending |
| Tauri | Desktop/mobile Rust application logic with a web frontend | Larger GitHub interest than Dioxus; user informed; evaluate template option |

## Delivery checks

- Create projects through File > New > Project, with native build/run/debug commands where supported.
- Separate scaffold validation, compilation, launch, debugging and device deployment in the support matrix.
- Pin and record framework/CLI versions, respect upstream template licenses and avoid claiming unsupported platform coverage.
- Validate Windows desktop and browser workflows locally; audit available Android SDK/emulator support before claiming mobile execution.
- Record macOS/Xcode/signing prerequisites for Apple targets and validate them on an appropriate host before claiming build/deploy support.
- Do not begin dependent framework implementation until its selection is resolved; core work continues independently.

## Native template implementation plan

- Add separate **Rust Desktop App - egui/eframe** and **Rust Desktop App - Iced** entries; both are selected and need no further framework decision.
- Reuse feature 006's crate-name wizard, portable Cargo wrapper and native debugger. Package templates locally; restore dependencies during explicit Build rather than project creation.
- Initial upstream pins: eframe 0.38.0 (declared Rust 1.95), Iced 0.14.0 (declared Rust 1.88). Validate each resolved dependency graph and lockfile before claiming its minimum compiler version.
- Use a small counter/text-input sample and require Windows Debug/Release builds, visible interaction, an event-handler breakpoint, stepping/locals, Stop Debugging, save formatting and Clippy.
- F5 launches Cargo's emitted application executable with PDBs. Respect existing project toolchains and preserve user arguments, environment and working directory.
- Treat browser launch as a separate profile. Start with eframe's Trunk scaffold and validate Iced's Wasm scaffold separately; build/serve/open does not imply Rust browser breakpoint debugging in Visual Studio.
- Android/iOS require separate scaffolds, SDKs and execution evidence. Neither desktop template implies mobile deployment support or operating-system-native controls.

Sources: [eframe manifest](https://raw.githubusercontent.com/emilk/egui/0.38.0/crates/eframe/Cargo.toml), [egui workspace](https://raw.githubusercontent.com/emilk/egui/0.38.0/Cargo.toml), [Iced manifest](https://raw.githubusercontent.com/iced-rs/iced/0.14.0/Cargo.toml), [eframe browser template](https://github.com/emilk/eframe_template).
