# T06 chapter numbering review

The chapter map can already verify an edition’s volume membership and link existing chapter references. It does not show whether the evidence from a particular release points to numbers restarting at each volume or continuing across the series. T06 adds that comparison to the file associations view for both Library and Import.

- Show observed chapter labels with their origin, including physical archive spans, file hints, ComicInfo, and reviewed coverage. Keep raw labels, volume membership, and the numbering scheme separate.
- For volume 2 and later, a physically observed chapter 1 can suggest volume-local numbering. A contiguous observed continuation can suggest absolute numbering when the preceding volume has comparable evidence from the same linked edition. Same-folder releases with matching release tags can supply a provisional comparison that asks the owner to confirm the edition. Incomplete, mixed, or contradictory evidence keeps the conclusion open. This comparison never calculates an offset or fills a missing range.
- A review records how the selected release is numbered in its current volume and edition context. Reuse the T03 proposal and review history. On confirmation, recompute the comparison in the same transaction and reject it if the source, the relevant sibling evidence, or another review changed. Rescans can show new evidence while retaining the last reviewed choice. Existing verified edition and canonical decisions remain authoritative. Canonical links, page ranges served to readers, and saved progress continue to use their existing editors and writers.

The review follows an unambiguous same-root rename with identical content and the same review scope. The dialog asks for another look when its evidence has changed. Unpublished files use the Import view’s scope. Library reviews consider published releases only.

## Verification

`python tests/t06_numbering_review.py --app <published executable>` exercises real scans, root and owner access, reset and continuation, partial evidence, conflicting ComicInfo, preserved raw labels, stale reviews after a sibling arrives, and review history after a rename. It also checks that recording a decision preserves chapter identities, reader position, and an existing verified edition. The native foundation workflow runs the fixture on Windows and Linux.
