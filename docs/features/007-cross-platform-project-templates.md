# Feature: Cross-platform Rust project templates

**Branch:** vibe/007-cross-platform-project-templates
**Status:** Planned after feature 006 core release

## Requirements

The user explicitly requested continuing after the core release with mobile and browser support, including **project templates** in Visual Studio's New Project dialog. Templates and IDE integration belong in the same VSIX; platform toolchains, SDKs and accounts remain prerequisites.

Retain a native-rendered Rust UI choice alongside webview-based/shared UI choices. Distinguish Rust-authored UI, native rendering and operating-system-native widgets.

## Template families to evaluate

| Family | Intended purpose | Decision/evidence |
|--------|------------------|-------------------|
| Native Rust UI: egui/eframe | Interactive desktop tools and browser builds | User asked to retain native Rust UI; framework/backend targets require build evidence |
| Native Rust UI: Iced | Reactive Rust desktop applications | Native option discussed; validate supported targets individually |
| Shared Rust UI: Dioxus | Desktop, browser, Android and iOS from shared Rust UI | Recommended to user; default-framework preference still pending |
| Tauri | Desktop/mobile Rust application logic with a web frontend | Larger GitHub interest than Dioxus; user informed; evaluate template option |

## Delivery checks

- Create projects through File > New > Project, with native build/run/debug commands where supported.
- Separate scaffold validation, compilation, launch, debugging and device deployment in the support matrix.
- Pin and record framework/CLI versions, respect upstream template licenses and avoid claiming unsupported platform coverage.
- Validate Windows desktop and browser workflows locally; audit available Android SDK/emulator support before claiming mobile execution.
- Record macOS/Xcode/signing prerequisites for Apple targets and validate them on an appropriate host before claiming build/deploy support.
- Do not begin dependent framework implementation until its selection is resolved; core work continues independently.
