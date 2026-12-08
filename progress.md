# Publication structure implementation progress

## Phase 0.1 — initial parsing and archive discovery relocation

- Date: 2026-12-08.
- Status: source relocation and regular hosted CI passed; explicit cross-revision parity gate pending.
- Plan: owner-provided plan.md; T01/T01A first slice only.
- Main: c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218.
- Stacked base: PR #148, 87216f86e8d2d3863ce87f3ba8aa59658513b13b; chosen because it is green and touches the same architecture and Docker rules.
- Branch: `refactor/publication-structure-foundation`.
- Baseline CI: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48086568747), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48086568764), [release](https://github.com/desapoint/yomifold-server/actions/runs/48086569304), successful.
- Move manifest and checked consumers: [docs/PUBLICATION-STRUCTURE-IMPACT.md](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Local limitations: no network access for a Git clone, no .NET SDK or Docker CLI. Do not claim local execution or full behavioral qualification.
- Next task after the first slice is qualified: Phase 0.2, relocate scanning/indexing only (`LibraryScanner.cs`, `LibraryScanQueue.cs`, `LibraryFileHasher.cs`, `ScanProgress.cs`, `LibraryStore.Hashes.cs`, `LibraryStore.ScanCheckpoint.cs`). Revalidate actual paths and scope against the plan and repository HEAD. Do not begin it in this PR.

### Implementation evidence

- Documentation and Docker allowlist commit: `9d639aaaba8560f90a388b60c38bae41815782f6`.
- Exact three-file move commit: `4e40b5a0455a6fd86ec29b18c846e5f47dde7468`.
- PR: [#149](https://github.com/desapoint/yomifold-server/pull/149), stacked on #148; draft, not merged.
- RF01: Git tree comparison verified exactly six changed paths in the move commit (three deletions, three additions), original and destination blob IDs identical, old paths absent and each filename present exactly once.
- RF02–RF07: baseline and post-move hosted CI passed on `adab996293b2cba00bc22a552de498affba46b40`; see the verified runs below.
- RF08: SDK compile glob, Docker allowlist, workflow path filters and inspected explicit project links checked; full tracked-path search and Git whitespace check included in the new parity workflow.
- RF09: added an explicit same-database baseline-to-candidate parity test and cross-revision checkpoint resume; execution pending.
- No subsequent slice started; do not mark Phase 0.1 complete or merge until remaining gates are verified.

### CI revalidation

Both the move commit `4e40b5a` and progress commit `adab996` completed all three workflows successfully. Verified individual jobs on `adab996`:

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48120044406): Windows 2025, Ubuntu 24.04, non-root Docker AMD64 smoke; frontend build and three JS test files, metadata architecture and provider scheduling all passed.
- [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48120044381): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48120044554): planner, WebUI, Windows ZIP/installer, Linux x64/ARM64 and Docker AMD64/ARM64 passed; publishing intentionally skipped for PRs.
- Twelve jobs passed, none failed. PR #149 was open, draft and mergeable. No merges performed.

### Remaining qualification

Added `tests/publication_structure_parity.py` and a dedicated PR workflow. The new gate builds the exact PR base and candidate, checks Git rename/blob identity, old-path references and whitespace, starts with an indexed synthetic library on the base binary, compares the same database and media across the candidate restart/rescan/rename, and resumes the existing paused checkpoint fixture with the candidate. The ordinary single-binary smoke path is unchanged. The additional workflow must pass before Phase 0.2. Local git clone, .NET and Docker remain unavailable, so no local runtime result is claimed.
