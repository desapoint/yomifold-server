# T02 independent audit remediation — expected outcomes

Base main `c660f2d1c1dda6712390c0b69213c8ebb0426db1` (merged #164). Scope F01–F07; owner additionally requested deliberate ambiguity/no-association cases. Test-only first commit intentionally retains the existing production parser and naming code. Run `dotnet run --project tests/publication_parser --configuration Release -- --audit-only` for each expected outcome, PASS/FAIL and a total; run without arguments for all original P01–P27/EA and workload assertions as well. The source `tests/publication_parser/AuditRegression.cs` is the complete machine-executable expectation ledger, including case IDs, exact input, expected results and assertion predicates. It deliberately uses synthetic inputs only. The existing `docs/T02-ACCEPTANCE.md` remains the earlier suite ledger.

## Interpretation rules for owner review

- F01: a recognized leading convention token followed by a creator/title is not a chapter; an explicit bracketed chapter or a regular C-number after a work title remains valid.
- F02: retain the original path if an unreviewed rich numbering expression cannot be preserved by the target template. A reviewed assignment or explicit whole-volume decision overrides scanned observations; single legacy numeric templates remain customizable. Do not rename media in the tests.
- F03: a chapter followed by a separately joined volume is an independent observation, not volume membership. Retain a unique chapter hint but withhold the volume hint and exact coverage. If multiple chapters exist, both hints are unknown. Keep valid preceding scopes, padded contextual suffix and explicit qualified multivolume groups.
- F04: clear narrative after a chapter/volume belongs to the title even if it contains chapter/volume words. A direct mixed-kind numeric expression remains ambiguous. Preserve explicit numeric subtitles, compound scopes and ranges.
- F05: malformed or over-limit adjacent explicit parts are unresolved, never silently truncated to a base chapter. A clearly separated subtitle or ordinary “Part of the Story” prose is not a part marker.
- F06: a bounded chapter range can carry a bundle title, separate from individual chapter titles and physical page boundaries.
- F07: named archive-folder extras are typed nonnumeric observations. Unknown categories and bare partitions remain unknown. No widening of legacy physical chapter eligibility.
- A01–A26: unknown hints are intentional where evidence is inadequate. Preserve richer intervals, sparse lists, edition/season identities, conflict and revision evidence without asserting canonical membership.

The naming source is linked to the parser test project with an inert ReleaseTags DTO matching the production signature. Foundation's real API tests remain required. No database migration, mass rename, catalog backfill, new physical page inference or Android/API change is authorized. All new runtime outcomes initially pending; inspect the test-only commit's CI before modifying production. T03 stays gated on owner review and candidate qualification.
