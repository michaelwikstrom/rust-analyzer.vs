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
| T3: Stable Test Explorer, solution discovery and cancellation | S3 | Done |
| T4: Native Cargo/format commands and core editor/debug acceptance | S3 | Done |
| T5: Validate migration, publish fork changes and document the first-release matrix | S3 | Local acceptance complete; publication pending |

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

## T3 design

- Discover standard libtest tests with stable pretty listings, including a separate ignored listing and an explicit empty-suite summary. Keep Cargo compiler-artifact discovery and preserve existing FQNs, display names and executor URI.
- Add raw Rust name and stable owning-target metadata. Resolve current executables from fresh Cargo artifacts; never broadcast a selected test across targets. Legacy ambiguous cases require rediscovery. Handle same-name targets and VSTest filters.
- Run one exact test per process. Require matching single-test result plus exit status; zero tests cannot pass. Skip ignored tests by default and prevent extra arguments overriding exact selection.
- Preserve default-ignored reasons by invoking the exact harness without include-ignored flags; the body remains unexecuted and the result is Skipped. Use the ordinary owned process path for this case even during Debug selection.
- Use a fresh run-scoped cancellation source, including compilation, queued work and silent child processes. Cancel only owned work and allow the next run to succeed.
- Preserve the ProcessRunner API with a private Windows launch seam: create suspended, assign a non-inheritable kill-on-close job, then resume. Restrict inherited standard handles, never resume an uncontained child, and observe root exit independently of pipe EOF. Verify immediate children, cancellation races, Unicode/environment, failure cleanup and an unrelated sentinel remaining alive.
- Add a solution-event owner using real manifest roots and existing core metadata services; seed metadata, expand workspaces, watch relevant files, cancel stale generations, replace snapshots and detach on close. Do not fabricate IWorkspace.
- Discover exact associated manifests before requesting shared Rust startup, then gate Cargo work on readiness. A Rust solution with no open Rust documents must discover tests; unrelated C# solutions must not request Rust startup. Recursive manifest search belongs only to explicitly selected Open Folder roots.
- Treat debugger launch as a PID. Prevalidate selected tests, monitor actual completion, and never convert successful launch into a passed test. Preserve reliable locations or fall back honestly to the target source.
- Debug standard tests with a unique libtest result logfile (supported but deprecated on stable 1.100.1). Require observed exit and exactly one matching completion record; missing/ambiguous evidence must not pass or trigger an automatic rerun.
- Keep cancellation guarantees distinct: ProcessRunner owns its root and descendants before launch; the external debugger API supplies an already-launched PID, so cancellation covers the acquired root without guaranteed descendant containment. Verify Cancel/Stop Debugging, honest interrupted results and a successful subsequent run.
- Verify two targets sharing a test name, selection/filtering, fail/ignore, silent cancellation then rerun, rediscovery and a test breakpoint in both solutions and Open Folder. Doctests/custom harnesses remain separate.

## T3 verification

- The final VS18 Release build passed without warnings or errors. The independent full gate passed 646 xUnit tests and matched all 18 standalone adapter outcomes, including expected failures and skips.
- Native installed candidate: `0BAC391C85516CED30DCA0FD2175011459AE75DB397E3939E57123D7403E354B`, isolated `RustToolsT3` profile. C#-only cold startup stayed inert; no-document Rust solution discovered seven tests across two targets without manual Build.
- Solution and Open Folder selection/filtering/run-all passed, including identical names in distinct targets; both modes rediscovered 7 to 8 to 7 tests after saves. Solution Debug reached a real breakpoint/local value and Continue produced the real pass. Stop Debugging aborted its test host without fabricating a pass; VS reports host-abort/crash wording for that action.
- Open Folder Cancel terminated the exact silent test and owned child within 3.04 seconds, then a subsequent selected run passed. The solution cancellation and rerun also passed.
- Both test-debug entry points disable Cargo incremental compilation for the Cargo build. Incremental rebuilds could retain old and current source checksums in the same PDB. In isolated VS18 Open Folder, successive edits to 315 and 316 stopped at `src/lib.rs:33`; the debugger read the current marker and Continue reported one passing test with source checksum enforcement enabled.
- Build and refresh publish test settings atomically. The adapter resolves executables from one in-memory settings snapshot, and a debugger process termination failure interrupts the run and frees its execution slot.
- A direct automated same-root folder-to-solution switch hit a closed VS test store. It is not established as a product defect; remaining checks use a fresh host and explicit close/idle/open transitions.

## T4 design

- Resolve explicit context-menu selections separately from Tools/toolbar commands, which prefer the active Rust editor. A stale Explorer selection must not override that editor. Query status cheaply; resolve settings per invocation and choose explicitly when multiple packages/targets remain.
- Provide native Cargo build/clean/check/Clippy/test/run in solutions and Open Folder using asynchronous owned execution, without External Tools setup.
- First probe standard Format Document on a genuine Cargo source. Add a handler only for a demonstrated gap; reuse snapshot-safe buffer formatting independently of Format on Save, preserving undo/caret and leaving the buffer dirty.
- Project formatting must refuse affected dirty Rust buffers, including workspace/linked-source scope, and never save unrelated documents.
- Verify debugger args/environment/cwd, stepping, locals and String/Vec display in both modes. Audit actual symbol/navigation/rename/reference/inlay gestures; advertised capabilities are insufficient evidence.
- Correct the per-node execution-arguments description that still mentions obsolete JSON/nightly flags.

## T4 implementation

- Tools > Rust Tools and its toolbar menu expose Cargo Build, Clean, Check, Clippy, Test, Run and Format Project.
  Explorer commands use the selected item. Global commands use the active Rust source when present.
  Cargo metadata supplies package and executable choices. Selecting a package scopes project formatting to that package.
- Each command uses a cancellable Task Status Center entry and the existing owned process runner.
  Cargo output appears in Output > Build. Project formatting uses a read-only rustfmt scope probe when Rust buffers are dirty.
  It refuses affected workspace or linked files and never saves documents.
- The independent VS18 Format Document probe formatted an unsaved Cargo buffer and left the buffer dirty and disk unchanged.
  The standard command and Format on Save paths require no changes.
- Installed VS18 solution commands ran all six Cargo verbs. Open Folder verified target choice, active-buffer and Explorer routing, and cancellation followed by a successful rerun. A library-only subtree could not launch a binary outside it. Project Format refused an affected unsaved buffer and ran after that buffer was saved while an unrelated buffer remained dirty.
- Native editor probes confirmed automatic completion, signature help, Go to Definition, Find All References, and cross-file Rename. Inlay hints remain unverified.
- Solution debugging reached Rust `main`, stepped, showed the quoted argument and environment value, and displayed `String` and `Vec`. Open Folder F5 rebuilt edited code and broke at the current marker with the correct working directory. Selecting a different crate's manifest as startup also stopped in the selected crate. A compiler type error blocked an old executable from launching.
- Final independent VS18 Release and full verification passed 690 xUnit tests and matched all 18 standalone adapter outcomes.

## Publication

T1 through T4 are committed locally. The initial public-fork branch push was rejected because the saved OAuth login lacks GitHub's workflow scope. The local VSIX and guide are ready. Publishing the branch requires GitHub reauthorization with that scope.

## T5 migration and rollback

- Installed VSIX `1832E3B7F741C4F2027CBB054A317688473E9AD92AF2D7D44E218CB867057B16` into the default VS18 profile. Both enabled extensions initially yielded one upstream server. After disabling the original through Extension Manager, Visual Studio reported an out-of-date component cache. Renaming the affected `ComponentModelCache` with Visual Studio closed allowed a clean rebuild and one fork server on restart.
- `hello_rust` built and ran under F5 with exit code 0. The source, manifest, project and debugger settings file matched baseline hashes. New Project listed Rust Console, Rust Library and Rust Workspace from the fork.
- Rollback disabled the fork and re-enabled upstream. One upstream server started after restart. The fork was re-enabled and upstream disabled again, restoring one fork server. Copilot remained visible and signed out. Signed-in AI behavior was outside the local check.

## First-release acceptance matrix

| Area | Target | Current evidence |
|------|--------|------------------|
| Edit/save | Single-save formatting, stable Clippy diagnostics, undo, cancellation | T1 verified for native Ctrl+S and Save All; legacy DTE Document.Save bypasses formatting |
| Core editor | Completion/imports, hover, signatures, definitions/references, rename, symbols, highlighting and hints | Automatic completion, signatures, definitions/references, rename and diagnostics verified in VS18; inlay hints remain unverified |
| Cargo | Open existing packages/workspaces, native build/clean/run/check/test commands, profiles/features/targets/toolchains | Verified native solution commands, folder routing and target selection, cancellation/rerun and formatting scope |
| Project creation | Packaged console, library and workspace templates | All three created from installed VSIX; console/workspace first and edited F5 passed; library/workspace tests passed |
| Tests | Stable standard-libtest discovery/run/filter/ignored/failure/cancel in Test Explorer | Verified in VS18 solution and Open Folder, including edited-source test debugging and cancel/rerun |
| Debugging | F5, breakpoints, stepping, locals/watches, args/env/cwd | Solution and Open Folder F5 and Rust locals verified; solution args/env and Open Folder working directory verified. Full option parity across modes remains unverified |
| Fork quality | Separate identity, preserved settings, one active client, rollback, build-only CI | Default-profile migration and rollback verified with one client, preserved project files and Copilot sign-in state; build-only CI committed locally |

Doctests, custom test harnesses, Hot Reload/Edit-and-Continue, live unit testing, profilers, remote deployment and mobile/web SDK workflows require separate evidence and are not implied by this release.
