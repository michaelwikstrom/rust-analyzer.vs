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
| T2: Distinct fork identity, installed template and build-only CI | S2 | Pending |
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

## First-release acceptance matrix

| Area | Target | Current evidence |
|------|--------|------------------|
| Edit/save | Single-save formatting, stable Clippy diagnostics, undo, cancellation | T1 in progress |
| Core editor | Completion/imports, hover, signatures, definitions/references, rename, symbols, highlighting and hints | Completion and diagnostics previously verified; remaining gestures require audit |
| Cargo | Open existing packages/workspaces, native build/clean/run/check/test commands, profiles/features/targets/toolchains | Existing implementation; verify actual solution and folder workflows without the manual External Tools configuration |
| Project creation | Packaged console template with Cargo build and F5 | User template works; not yet a VSIX asset |
| Tests | Stable standard-libtest discovery/run/filter/ignored/failure/cancel in Test Explorer | Nightly JSON dependency and ineffective cancellation identified; solution discovery absent |
| Debugging | F5, breakpoints, stepping, locals/watches, args/env/cwd | Console breakpoint/continue previously verified; remaining native debug evidence pending |
| Fork quality | Separate identity, preserved settings, one active client, rollback, build-only CI | Public fork created; identity and migration pending |

Doctests, custom test harnesses, Hot Reload/Edit-and-Continue, live unit testing, profilers, remote deployment and mobile/web SDK workflows require separate evidence and are not implied by this release.
