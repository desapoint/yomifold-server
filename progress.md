# Publication structure implementation progress

## Phase 0.1 — initial parsing and archive discovery relocation

- Date: 2026-12-08.
- Status: source relocation implemented and draft PR opened; runtime qualification pending.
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
- RF02–RF07: baseline hosted CI passed; post-move native, Docker, migration, frontend and release checks pending verification.
- RF08: SDK compile glob, Docker allowlist, workflow path filters and inspected explicit project links checked; comprehensive local source-path search unavailable.
- RF09: separate before/after fixture database semantic comparison not executed locally; existing checkpoint and rename smoke coverage retained.
- No subsequent slice started; do not mark Phase 0.1 complete or merge until remaining gates are verified.
