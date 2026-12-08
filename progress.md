# Publication structure implementation progress

## Phase 0.1 — initial parsing and archive discovery relocation

- Date: 2026-12-08.
- Status: Phase 0.1 complete and qualified by hosted CI at 77b1cb34257f724a1307e6f0eb0de2fb5be2caf6; PR #149 remains unmerged.
- Plan: owner-provided plan.md; T01/T01A first slice only.
- Main: c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218.
- Stacked base: PR #148, 87216f86e8d2d3863ce87f3ba8aa59658513b13b; chosen because it is green and touches the same architecture and Docker rules.
- Branch: `refactor/publication-structure-foundation`.
- Baseline CI: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48086568747), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48086568764), [release](https://github.com/desapoint/yomifold-server/actions/runs/48086569304), successful.
- Move manifest and checked consumers: [docs/PUBLICATION-STRUCTURE-IMPACT.md](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Local limitations: no network access for a Git clone, no .NET SDK or Docker CLI. All reported runtime results are hosted CI results; no local execution or real-library/Unraid platform qualification is claimed.
- Next task after the first slice is qualified: Phase 0.2, relocate scanning/indexing only (`LibraryScanner.cs`, `LibraryScanQueue.cs`, `LibraryFileHasher.cs`, `ScanProgress.cs`, `LibraryStore.Hashes.cs`, `LibraryStore.ScanCheckpoint.cs`). Revalidate actual paths and scope against the plan and repository HEAD. Do not begin it in this PR.

### Implementation evidence

- Documentation and Docker allowlist commit: `9d639aaaba8560f90a388b60c38bae41815782f6`.
- Exact three-file move commit: `4e40b5a0455a6fd86ec29b18c846e5f47dde7468`.
- PR: [#149](https://github.com/desapoint/yomifold-server/pull/149), stacked on #148; draft, not merged.
- RF01: Git tree comparison verified exactly six changed paths in the move commit (three deletions, three additions), original and destination blob IDs identical, old paths absent and each filename present exactly once.
- RF02–RF07: baseline and post-move hosted CI passed on `adab996293b2cba00bc22a552de498affba46b40`; see the verified runs below.
- RF08: SDK compile glob, Docker allowlist, workflow path filters and inspected explicit project links checked; tracked-path search and Git whitespace check passed in the new parity workflow.
- RF09: explicit same-database baseline-to-candidate parity test and cross-revision checkpoint resume passed.
- RF01–RF09 qualified for this structural slice; no subsequent slice started and no merge authorized.

### CI revalidation

Both the move commit `4e40b5a` and progress commit `adab996` completed all three workflows successfully. Verified individual jobs on `adab996`:

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48120044406): Windows 2025, Ubuntu 24.04, non-root Docker AMD64 smoke; frontend build and three JS test files, metadata architecture and provider scheduling all passed.
- [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48120044381): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48120044554): planner, WebUI, Windows ZIP/installer, Linux x64/ARM64 and Docker AMD64/ARM64 passed; publishing intentionally skipped for PRs.
- Twelve jobs passed, none failed. PR #149 was open, draft and mergeable. No merges performed.

### Cross-revision qualification

Added `tests/publication_structure_parity.py` and a dedicated PR workflow. The new gate builds the exact PR base and candidate, checks Git rename/blob identity, old-path references and whitespace, starts with an indexed synthetic library on the base binary, compares the same database and media across the candidate restart/rescan/rename, and resumes the existing paused checkpoint fixture with the candidate. The ordinary single-binary smoke path is unchanged. The additional workflow passed, closing the remaining Phase 0.1 gate. Local git clone, .NET and Docker remain unavailable, so no local runtime result is claimed.

### Final Phase 0.1 qualification (2026-12-08)

Validated commit: `77b1cb34257f724a1307e6f0eb0de2fb5be2caf6`; base: `87216f86e8d2d3863ce87f3ba8aa59658513b13b`.

- [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48123787918) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48123787918/job/147681193165)): success. Both binaries published; logs explicitly confirm RF01/RF08 Git diff, blob equality, uniqueness and old-path checks; RF09 same-database restart and rescan, coverage, IDs, preferences, progress, page bytes and reuse; rename preservation; and candidate resume of the paused baseline checkpoint with existing queued-review assertions.
- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48123787752): native Windows/Linux build, frontend tests, architecture checks, provider scheduling and smoke; non-root Docker smoke all passed.
- [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48123787920): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48123787869): all seven applicable jobs passed; publication skipped as expected.

Thirteen jobs succeeded, zero failed; one publication job skipped. RF01–RF09 are satisfied for Phase 0.1 using the baseline/after CI suites and dedicated parity job. The final documentation-only record does not alter the validated code or tests. PR #149 remains draft/unmerged pending owner review; no personal media or live library data was used. Next: independently review and implement Phase 0.2 on the qualified stack after confirming current refs and the plan; do not mix later functional work into it.

## Phase 0.2 — scanning and indexing organization

- Date: 2026-12-08.
- Status: Phase 0.2 complete and qualified by hosted CI at f33dfa521558d8dfa7f00f4fe27f7de0f9509068; PR #150 remains unmerged.
- Main: `93c1b0319c804c853b7b74efd99f9be4a91ff8d2`; PR #148 merged.
- Base: PR #149, `ca61396cc7f47707dacfe4ceeac6cae3531622b2`, retargeted to main, open/draft and mergeable. All four workflows are green on this head.
- Branch: `refactor/publication-structure-scanning`. Independent stacked PR; no merge authorization.
- Scope: exactly four files into `Scanning/` and two partials into `Storage/Scanning/`, per plan sections 2.3.1–2.3.4. See [impact and exact move manifest](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Baseline runs: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48126288761), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48126289217), [release](https://github.com/desapoint/yomifold-server/actions/runs/48126288717), [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48126288850). Thirteen applicable jobs succeeded; release publishing skipped.
- No new schema or behavior, no split of LibraryStore.cs, no API/client changes. Retain the original scan tests and parity workflow.
- Local limitations: no local clone, .NET or Docker; hosted checks supply runtime evidence. No real-library/platform qualification claimed.
- Next recommended task, only after Phase 0.2 RF01–RF09 are green: Phase 0.3 publication persistence. Recheck paths and ownership, particularly release metadata already organized under Library/Metadata/Publication by #148. No subsequent slice included.

### Phase 0.2 implementation evidence

- Documentation and Docker allowlist commit: `82ee70e158abb66a43a6a606a98068afd46247f7`.
- Exact six-file move commit: `6d35f07008fb225284a8d42fccfab614d3232dc6`.
- PR: [#150](https://github.com/desapoint/yomifold-server/pull/150), base `refactor/publication-structure-foundation` (PR #149). Draft; no merge.
- RF01: inspected original and destination Git trees; exactly twelve changed paths in the move commit (six old removed, six new added). Each original blob ID matches its destination and each filename appears exactly once. GitHub compare against the stacked base reports six renames with zero added/deleted C# lines; remaining five changed paths are docs/progress and the two-line Docker allowlist.
- RF02–RF07: baseline and candidate hosted builds, tests and package checks passed.
- RF08: inspected SDK compile globs, explicit test links, Docker recursive copy and CI path filters. Candidate hosted old-path/whitespace audit passed.
- RF09: unchanged same-database rescan/rename/checkpoint test passed.
- All RF01–RF09 gates qualified. Next: Phase 0.3 in a separate stacked PR; no merge authorized.

### Final Phase 0.2 qualification (2026-12-08)

Validated head: `f33dfa521558d8dfa7f00f4fe27f7de0f9509068`; base: `ca61396cc7f47707dacfe4ceeac6cae3531622b2`.

- [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48130099229/job/147703646329)): passed. Logs explicitly confirm six byte-identical moves, RF01/RF08 path/whitespace/uniqueness checks, and RF09 preserved same-database identities, reviewed coverage, preferences, progress, page bytes, reuse and rename behavior; a paused baseline checkpoint resumed with the candidate and queued-review assertions passed.
- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234): Windows/Linux native publication and smoke, Node frontend tests, metadata architecture, scheduling tests and non-root Docker smoke passed.
- [Migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227): both platforms passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220): seven applicable jobs passed, publish skipped as expected.

Thirteen jobs passed, zero failed. Final qualification record changes documentation only; production and test blobs remain identical to the validated revision. No local .NET/Docker execution or live-library qualification claimed. Proceed with Phase 0.3 only in its own PR.

## Phase 0.3 — publication persistence organization

- Date: 2026-12-08.
- Status: eight source relocations implemented and draft PR opened; post-move RF01–RF09 qualification pending.
- Base: PR #150, `ab18e36b4f14a19b8c2c1bc52d9527e374eb9faf` (documentation-only qualification record following green `f33dfa5`).
- Branch: `refactor/publication-structure-persistence`. Separate stacked PR; no merge authorization.
- Scope: relocate eight existing LibraryStore partials into `Storage/PublicationStructure/` per plan section 2.3.2. Preserve the current metadata location of `LibraryStore.ReleaseMetadata.cs` as an explicitly documented current-HEAD exception; do not duplicate or move provider/metadata infrastructure.
- Baseline: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227), [release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229); 13 jobs passed, zero failed.
- Exact manifest and consumer impact: [impact document](docs/PUBLICATION-STRUCTURE-IMPACT.md). Same namespace, SQL, schema, API, state and reading behavior; no new test expectations.
- Local clone/.NET/Docker and real-library qualification unavailable. Reuse hosted RF01–RF09 before declaring completion.
- Next task after qualified Phase 0.3: Phase 0.4 reader and continuity relocation; validate actual paths and retain all reader/mobile API contracts. Do not implement it here.

### Phase 0.3 implementation evidence

- Documentation and Docker allowlist commit: `384076a7a9b9b933fb6e6c4a3f06fb3d0f7defae`.
- Exact eight-file move commit: `2e56fb29591fd82914394178b679ba11ed58e34f`.
- PR: [#151](https://github.com/desapoint/yomifold-server/pull/151), stacked on PR #150, draft/unmerged.
- RF01: Git trees show exactly 16 changed paths in the move commit (eight removed and eight added); every destination blob matches its original, with no duplicate filenames. GitHub compare shows eight zero-line renames. The existing release-metadata partial remains byte-identical at its established path.
- RF02–RF07: baseline passed; candidate CI pending.
- RF08: SDK compile globs, test links, Docker allowlist and workflow guard checked; hosted path/whitespace audit pending.
- RF09: reuse unchanged cross-revision indexed-library and checkpoint fixture; candidate execution pending.
- Phase 0.4 has not started. Qualify candidate before proceeding.
