# Feature: Refresh Rust diagnostics in Visual Studio

**Branch:** vibe/005-diagnostic-refresh
**Status:** Complete

## Requirements

Keep squiggles current after edits and make Quick Fix complete in the user's Visual Studio 2026 installation.

## Design Options

- O1: Omit the known constant `rust-analyzer` result identifier from full diagnostic reports.
- O2: Generate and translate diagnostic identifiers; requires document state.
- O3: Disable pull diagnostics; changes delivery behavior.

**Selected: O1.** Narrow compatibility repair; valid identifiers and unchanged reports pass through.

## Slices

| Slice | Outcome | Depends on |
|-------|---------|------------|
| S1 | Current diagnostics and working Quick Fix | - |

## Tasks

| Task | Slice | Status |
|------|-------|--------|
| T1: Add diagnostic middleware and regression coverage | S1 | Complete |
| T2: Verify live updates, Quick Fix, completion and F5 | S1 | Complete with stress-test limit below |

## Risks and assumptions

- The captured server returns changed full reports with the same identifier. Host caching is the leading hypothesis until the live repro passes.
- The Fix hang may require a separate repair; no code-action transformation is justified yet.
- Preserve the 17.12 SDK floor and valid unchanged semantics.
- Preflight updated the packaged official server to 2026-12-07, matching the user's running server.
- User requests local repair only. No commit, push, PR or remote deployment is authorized.
- Release build passed without warnings; 450 unit tests passed, including 14 middleware cases.
- Local binary replacement required rebuilding the Visual Studio component cache; the original cache and extension were backed up.
- Independent Release build and full gate passed: 576 assembly tests and all 18 expected acceptance outcomes.
- Three live diagnostic cycles passed in both solution and folder modes. One actual Fix in each mode restored the exact source and cleared the error without a pending action.
- Repeated Fix stress testing was inconclusive: keyboard automation sometimes inserted a literal period instead of sending Ctrl+Period. No additional product changes were justified by those failed interactions.
- Automatic suggestions and Tab acceptance passed in a new installed-template project. Visual Studio build and F5 reached the Rust main breakpoint, continued to normal exit, and left the console open.
- Existing `hello_rust` passed three edit/undo diagnostic cycles without save or reopen; exact editor text and file hash were preserved.
- Existing `hello_rust` displayed automatic `push_str` suggestions and Tab accepted the completion. A COM cleanup failure was recovered through an independently guarded Undo; exact original source, Saved=True, and disk SHA-256 `89E31D786817628E4427B3C88B8AD819506E29B6BD6178DF5762209BF888153F` were verified.
- Only the user's original project remains open; isolated test hosts and debug consoles were closed. The installed extension DLL matches the tested candidate hash.
