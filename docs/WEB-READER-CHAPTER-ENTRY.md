# Opening a chapter inside a volume

In the Library, open **Chapter and volume management → File associations → Set chapter starts** on the file. Enter each known start using the page numbers shown in the reader, including its cover page. Leave a field blank to use automatic evidence for that chapter. Two chapters cannot share a start page.

Manual starts take precedence when opening a chapter in that file. They are saved against its content and ordered page manifest. If the manifest changes, the reader uses the regular automatic or full-file entry behavior. Once every chapter has a saved start, a reading position between that chapter's start and the next start is kept when reopening it. Saving a start leaves the file and reading progress intact.

An explicit chapter link can use indexed archive structure to find its starting page. Match an explicit folder label or a run of chapter-labeled pages to one existing chapter in the release’s catalog coverage. Reuse the scanned content digest and the reader’s page-order revision. Check the evidence against the opened file’s manifest, including the promoted cover.

Keep the file’s saved page and scroll position when the position belongs to the requested chapter. Otherwise open at the verified start without writing a new position. Unlabeled pages stay in the file. An ambiguous label, conflicting span or missing evidence leaves the reader at the full file’s saved position. Bare folder numbers, ComicInfo counts, and provider totals do not establish an offset.

This entry path reuses the existing archive evidence and reading position storage. Chapter completion and mobile slice publication retain their existing verification requirements.

The packaged `tests/reader_chapter_entry.py` fixture covers manual starts, uneven chapters, cover and preface pages, page-name runs, saved reading positions, and fallback after a conflict or page-revision change. The development release workflow runs it on Windows and Linux x64.
