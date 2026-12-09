# Feature: Rust Tools for Visual Studio

**Branch:** vibe/006-rust-visual-studio-experience
**Status:** In Progress

## Requirements

Maintain a public fork with a Rust experience comparable to VS Code and stronger native Visual Studio workflows. The user selected the display name **Rust Tools for Visual Studio**. Preserve upstream attribution and existing diagnostic fixes.

The user approved **core Rust plus native Visual Studio polish** for the first release. Mobile/web deployment is outside this release. "Premium" describes the quality target, not a paid distribution model; preserve the upstream CC BY-NC-SA 4.0 license.

The user wants one installable VSIX containing the IDE integration, defaults, templates and commands. Manual External Tools entries and hand-edited launch files must not be required. Rust/MSVC/Windows SDK prerequisites and optional Copilot accounts remain separate and must be detected or explained.

Fork: https://github.com/michaelwikstrom/rust-analyzer.vs

## Design options

- O1: Extend the existing Visual Studio integration; retain rust-analyzer, Cargo, rustfmt and Clippy as the engines.
- O2: Build a separate language extension; duplicates substantial integration and maintenance.
- O3: Add generic save hooks; reviewed helper executes external commands synchronously on the IDE thread.

**Selected: O1.** Keep changes focused, testable and compatible with the 17.12 SDK floor. A distinct fork extension identity prevents original Marketplace updates replacing the custom build.

## Slices

| Slice | Outcome | Depends on |
|-------|---------|------------|
| S1 | Reliable native Rust save workflow | - |
| S2 | Maintainable fork packaging and feature audit | S1 |
| S3 | Verified Cargo, editor, test and debugger integration gaps | S2 |

## Tasks

| Task | Slice | Status |
|------|-------|--------|
| T1: Async before-save formatting and native Clippy diagnostics | S1 | Complete |
| T2: Distinct fork identity, installed template and build-only CI | S2 | Complete |
| T3: Stable Test Explorer, solution discovery and cancellation | S3 | Pending |
| T4: Native Cargo/format commands and core editor/debug acceptance | S3 | Pending |
| T5: Validate migration, publish fork changes and document the first-release matrix | S3 | Pending |

## T1 design

Use the stable 17.12 `IVsRunningDocTableEvents7.OnBeforeSaveAsync` participant. Format only the cookie's live Rust buffer through a bounded rustfmt stdin/stdout process; apply a single edit only while the captured snapshot remains current and writable. Let the original save persist once. Never await the supplied save task from the before-save participant and never issue a recursive save.

Resolve the document's toolchain and edition through Cargo metadata, and preserve formatter configuration, line endings, Unicode text, undo and caret. Timeout or failure leaves the user's buffer intact and allows saving. Use the existing automatic-work prerequisite gate and deterministic disposal.

Initialize rust-analyzer with `checkOnSave=true` and `check.command=clippy`; verify effective configuration and project discovery. Keep asynchronous Clippy scheduling and diagnostic publication in rust-analyzer rather than adding a second competing Cargo checker.

## Acceptance and risks

- Test single save, Save All, nonactive buffers, stale snapshots, read-only buffers, syntax errors, timeouts, rapid saves, CRLF and non-ASCII input.
- Verify formatted disk text equals the clean editor buffer, other dirty documents remain untouched, and newer checks clear older Clippy diagnostics.
- No blanket feature-parity claim before the matrix is verified. Record platform constraints explicitly.
- Preserve the uncommitted feature 005 baseline, existing manual Tools commands, Copilot configuration and F5 behavior.
- Root preflight passed. The fork is public; no changes have been pushed yet. Publishing to the user's fork is authorized; upstream PRs and Marketplace publication are not requested.

## T1 verification

- Clean independent Release build; 598 assembly tests and all 18 expected acceptance outcomes passed.
- Native Ctrl+S and File > Save All passed in solutions and Open Folder: buffer/disk equality, CRLF/Unicode, undo, unrelated dirty-file isolation, invalid-source fallback, parent configuration, Cargo edition, explicit Unix newlines, and Clippy appearance/clearing after rapid saves.
- C#-only solution smoke produced no Rust server or prerequisite/update prompt. Original user source was preserved.
- Legacy DTE `Document.Save` bypasses formatting; do not describe that automation API as supported. Native user-save commands are supported.
- Native editor gestures additionally verified: definition, references, cross-file rename plus undo, Quick Info, and signature help.

## T2 implementation and review

- First packaging checkpoint: distinct fork identity, extension-owned GUIDs, validated 0.1.0 build version, read-only build/test CI, and no Marketplace/tag/release publishing steps. Independent source review confirmed version consistency and the adapter artifact path.
- Console, Library and Workspace templates are packaged locally, sharing Cargo-name normalization, portable Cargo lookup, host-selected toolset and native debug configuration. Installed creation and successive F5 builds still require verification.
- Settings migration is limited to an explicit whitelist; block fork startup when the exact original extension remains enabled. Validate one active client after migration before replacing the user's working setup.
- Anders approved a deterministic repository-owned VSCT-to-C# writer because the IDE custom tool does not run in command-line MSBuild. Regenerate before rebuilding; the first successful build with stale constants was not installation evidence.
- Required CI host: Windows 2022 / VS17. Optional compatibility host: Windows 2025 / VS18. Local VS18 integration gates remain required; hosted VS17.14 is not proof of actual VS17.12 execution.
- Final independent canonical Release and full gate passed: 614 assembly tests, all 18 expected standalone outcomes, and telemetry/provenance/package script checks. Architecture review approved native validation without a new product decision.
- Canonical VSIX 0.1.0.0 SHA-256: `802140A357A997D2EF33F6C4BDB2096C592AB2479A5A0862EDE8F43DD74DFE05`. Installed successfully into the isolated `RustToolsT2` profile; user profile remains unchanged. Native template acceptance is in progress on installed VS 18.14.
- A first unit run hit a fixture cleanup IOException on a unique text-stub executable; subsequent gates passed without recurrence. Preserve the initial failure evidence; the locking process was not established.
- Native acceptance found a blocker after all three templates appeared: creating Console failed to load the WizardExtension assembly. Do not treat package/unit success or template listing as proof of project creation or F5; fix and retest installed wizard activation.
- Resolved wizard creation with the required AssemblyName asset metadata, derived from the compiled assembly. A prior ProvideCodeBase-only probe did not resolve it and was reverted. Refresh the isolated component cache and configuration after replacing a same-version build.
- Native installed templates passed on VS 18.14 in the isolated profile: all three created in a Unicode path, PascalCase defaults became snake-case crates, and UTF-8/Unicode survived saves. Console and Workspace first F5 stopped in Rust main; subsequent F5 after source edits produced changed executable hashes and correct debugger marker values. Library built through Visual Studio; generated Library and Workspace tests passed.
- Resolved the clean-profile startup guard's RuntimeBinderException with a shared exact-ID adapter invoking public host interfaces, without adding runtime assemblies. Native visible-first startup passed without the false migration prompt and started one fork server. Native save formatting passed; final Clippy/full-gate checks are in progress.
- A hidden/reopened test sequence produced no server, but the unchanged build passed when the visible shell was ready before opening the fixture. Do not claim an updater hang from that inconclusive harness result; no speculative startup lifecycle change was made.
- Final accepted-source Release/full gate passed: 617/617 assembly tests, all 18 expected standalone outcomes, and script regressions. Architecture review approved. Final canonical VSIX SHA-256: `87663E1520858403739CD03AF2CC4FB014F8B98B259B30D821CF8EDA875B83E1`.
- Final native save/Clippy checks passed: buffer equals saved Unicode disk text, needless_return appears and clears, one fork server starts, and the Debug Console visibly retains output after exit code 0. Only the user's original VS session remains; its source hash is unchanged.
- Actual user-profile migration, upstream-enabled coexistence, settings/Copilot preservation and rollback remain T5 acceptance work. Native runtime evidence is VS 18.14; no real VS17 host was available locally.

## First-release acceptance matrix

| Area | Target | Current evidence |
|------|--------|------------------|
| Edit/save | Single-save formatting, stable Clippy diagnostics, undo, cancellation | T1 verified for native Ctrl+S and Save All; legacy DTE Document.Save bypasses formatting |
| Core editor | Completion/imports, hover, signatures, definitions/references, rename, symbols, highlighting and hints | Completion and diagnostics previously verified; remaining gestures require audit |
| Cargo | Open existing packages/workspaces, native build/clean/run/check/test commands, profiles/features/targets/toolchains | Existing implementation; verify actual solution and folder workflows without the manual External Tools configuration |
| Project creation | Packaged console, library and workspace templates | All three created from installed VSIX; console/workspace first and edited F5 passed; library/workspace tests passed |
| Tests | Stable standard-libtest discovery/run/filter/ignored/failure/cancel in Test Explorer | Nightly JSON dependency and ineffective cancellation identified; solution discovery absent |
| Debugging | F5, breakpoints, stepping, locals/watches, args/env/cwd | Console breakpoint/continue previously verified; remaining native debug evidence pending |
| Fork quality | Separate identity, preserved settings, one active client, rollback, build-only CI | Separate identity/settings and build-only CI implemented; isolated single-client native pass; actual user migration remains T5 |

Doctests, custom test harnesses, Hot Reload/Edit-and-Continue, live unit testing, profilers, remote deployment and mobile/web SDK workflows require separate evidence and are not implied by this release.
