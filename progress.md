# Publication structure implementation progress

## Phase 0.1 — initial parsing and archive discovery relocation

- Date: 2026-12-08.
- Status: baseline verified; implementation in progress.
- Plan: owner-provided plan.md; T01/T01A first slice only.
- Main: c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218.
- Stacked base: PR #148, 87216f86e8d2d3863ce87f3ba8aa59658513b13b; chosen because it is green and touches the same architecture and Docker rules.
- Branch: `refactor/publication-structure-foundation`.
- Baseline CI: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48086568747), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48086568764), [release](https://github.com/desapoint/yomifold-server/actions/runs/48086569304), successful.
- Move manifest and checked consumers: [docs/PUBLICATION-STRUCTURE-IMPACT.md](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Local limitations: no network access for a Git clone, no .NET SDK or Docker CLI. Do not claim local execution or full behavioral qualification.
- Next task after the first slice is qualified: Phase 0.2, relocate scanning/indexing only (`LibraryScanner.cs`, `LibraryScanQueue.cs`, `LibraryFileHasher.cs`, `ScanProgress.cs`, `LibraryStore.Hashes.cs`, `LibraryStore.ScanCheckpoint.cs`). Revalidate actual paths and scope against the plan and repository HEAD. Do not begin it in this PR.
