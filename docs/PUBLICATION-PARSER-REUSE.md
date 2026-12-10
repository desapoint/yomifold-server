# Publication parser result reuse — behavior-preserving slice

Originally based on `b9a7316` after T03A1. Revalidated against `ef70f3b`, which includes the T05 scan evidence and T06 numbering review. Implements the owner-approved reuse-first gate in [T03A source/context](T03A-SOURCE-CONTEXT.md) alongside the existing T02 requirements. The optimization only shares parse results within scan naming and cover ordering.

## Scope and ownership

| Existing consumer | Redundant work | Reuse / invariant |
| --- | --- | --- |
| LibraryStore scan staging / SeriesSuggestions | CandidateTitle resolves the series folder, then SeriesContext resolves it again. | Return that same folder from the candidate-title operation; group title and known context retain distinct values. Move the existing pure naming projection out of the SQL staging callback so its exact outputs are testable. |
| Scan staging creator and folder-chapter suggestions | Both ask BlocksBareChapter for the same context-free path. | Compute the guard once. If the compatibility parse used no known title, project the guard from that same parsed result; otherwise retain a separate context-free parse. Never reuse a known-title result as a context-free interpretation. |
| BookNumbers / CoverOrder / ArchiveCoverOrder | Sorting hints and edition-unit ordering use the same known-title path parse. | Expose the already computed typed result to these consumers; keep reviewed coverage priority and all fallback behavior. |
| Other consumers and parse internals | Some similar-looking strings/contexts differ. | Retain existing facade signatures and grammar, ancestor provenance and raw observations. Defer any additional consolidation until proven redundant. |

Results are scoped to a single synchronous naming/cover operation. No shared cache, retained file state or new service; no path/context normalization to broaden reuse. Existing title and path guards, unknown/ambiguous outputs, exact decimal/part semantics, edition and season handling and inheritance stay intact. Loose images keep the existing synthetic .cbz naming path. SQL staging and all persisted values, hashing and reader behavior remain unchanged.

## Qualification

- Link the actual production grouping, number and doujin parsing code into the existing pure parser project. Compare the new scan naming projection to the pre-change sequence of public facade calls across a mixed synthetic path/root matrix (explicit numbering, contextual/bare creator and folder grouping, conflicting ancestors, Unicode, revision/season/edition, malformed/bounded input and loose-image naming paths). Compare all staged naming fields, including keys and fallback tuples; test cover projection parity against the previous call sequence.
- Measure repeated identical synthetic naming workloads in the same process after warmup, alternating order; report elapsed time and thread allocation for the former call sequence and reused projection. This isolates duplicate scan naming work, not disk/hash/reader performance; do not claim a whole-scan percentage. No environment-dependent timing SLA or fabricated benchmark.
- Run existing 98 audit cases, pure parser tests, all 44 generated real CBZ fixtures, client projections, current indexed upgrade/reuse, exact pre-T02A historical upgrade cases, Windows/Linux/Docker foundation, migrations and development release. Reuse the existing T02 consumer qualification workflow with this branch prefix rather than duplicate infrastructure. No existing assertions removed.
- Revalidation matched 228 scan naming projections, 1,140 cover-ordering projections, and all 98 parser audit cases. The local median across three runs of 10,870 generated names was 491.74 ms and 570,307,096 thread-allocated bytes for the former call sequence, versus 408.78 ms and 468,587,816 bytes with reuse. Those measurements cover the naming projection on one machine.
