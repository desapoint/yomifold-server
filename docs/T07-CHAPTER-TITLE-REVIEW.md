# T07 chapter title review

From a published series’ chapter list, open a chapter’s details to compare the saved title with suggestions from its associated releases. Each suggestion shows its filename, archive member or ComicInfo origin and the release language when available. A single distinct suggestion is recommended when the title is empty. Saving a suggestion records where it came from. The title can also be edited or cleared manually.

- Use only files attached to an unambiguous chapter in the current series. Use a numbered filename or ComicInfo title only for a single-chapter release and require its chapter label to agree. Use numbered folders in volumes when their observed chapter and volume agree with indexed coverage. Individual page names help check numbering and can contain page-specific captions. Whole-volume titles, unnumbered folders and conflicting physical spans are excluded.
- Read published scan evidence without opening archives. Revalidate the review against the current evidence and saved details before writing. A subsequent scan may change the suggestions while preserving the saved title. Chapter titles are display metadata. Indexed coverage and verified editions establish chapter identities, including for a chapter that exists only in one edition.
- Save a resolved chapter's title and provenance by chapter ID. Switching to a distinct edition chapter gives it its own title, and reattaching the original edition restores its saved choice. Existing manual titles remain available as a fallback. A draft-schema suggestion without a recorded chapter identity remains in the database and can be reviewed again from its source releases.
- The details editor submits only edited fields and checks their previous values. A summary-only save preserves a title saved by another tab. Concurrent edits to the same field or a changed chapter identity ask the owner to reopen the editor.

## Verification

`python tests/t07_chapter_titles.py --app <published executable>` exercises suggestions, source tracking, edition switches, concurrent edits, rejected stale reviews, and reader and catalog preservation against scanned CBZ files.
