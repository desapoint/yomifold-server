# Series detail page redesign

The interactive mockup illustrates the library detail page. Open the HTML locally to try its filters and volume map. Its sample data and actions are illustrative. Adapt the layout to the information a reader needs at each screen size. [Interactive mockup](mockups/manga-series-v3.html)

## Page layout and reading

- [ ] Keep the dedicated Library series URL and a clear way back to Library. Keep Import intake's expandable lists and inspector for association and file operations.
- [ ] Lead with the cached cover, series title, short synopsis and reading action when available. Show useful metadata near the title, such as publication type or status. Keep the page usable without artwork or metadata.
- [x] Give **More info** a keyboard-accessible dialog for the full synopsis, alternate title, available creator credits, publication facts, genres, tags, metadata source and library location. Keep metadata lookup and editing available on the series page. [Metadata roadmap](ROADMAP.md#metadata-enhancements)
- [x] Show **Continue reading** when the primary server has an unfinished position for this series. Use the real file and page position, and show **Start reading** when the series has a readable starting point and no saved progress.
- [ ] Use the shared Tailwind theme, Lucide icons, buttons, styled selects and responsive navigation. Keep the cover and primary action easy to reach on phones. Wrap filters and action groups, keep 44px touch targets, and test long Unicode titles and paths at narrow widths in both themes.

## Collection and reading progress

- [ ] Show chapters available versus released and chapters read versus owned with separately labeled totals. When available, also show chapters read versus released and storage for the indexed files. State which locations count toward the storage figure.
- [ ] Show owned volumes identified by local files or coverage links. Add complete, partial and missing volume counts and a selectable volume map when a reliable release manifest specifies the expected chapters for each volume. A volume selection should expose its coverage and open the related chapter list.
- [ ] Keep unknown release totals, unresolved associations and confirmed gaps distinct. An aggregate chapter or volume total cannot establish which issues are missing. Treat filename-derived hints as suggestions until confirmed by the catalog, and count verified chapter coverage once across release variants.

## Chapters, volumes and files

- [x] Open and resume an indexed volume archive even when chapter assignments are unresolved. **View files** applies the selected volume filter before pagination. Keep known release counts visible when no corresponding chapters or volumes have been indexed, with reading controls only for supported local releases. [Volume navigation](TOOLS-AND-INTAKE.md#volume-navigation)

- [x] Group Chapters, Volumes and Files in tabs with playback, metadata editing, reading status and a link to the Tools file workbench.
- [x] Support paginated chapter search and volume, availability, and read-state filters. Use exact chapter sorting and retain named extras and verified edition order in chapter mappings.
- [ ] Add a chapter-type filter for series with mapped extras and parts.
- [x] Show releases by canonical chapter ID and retain explicit chapter completion and preferred content.
- [ ] Add strict and flexible preference rules and explain the selected fallback. [Release selection](READING-CONTINUITY.md#release-selection)
- [ ] Keep Files useful for inspection and reading. Show per-file thumbnails and identities, variants, unresolved coverage and real scan state. Route file management to Tools. Use verified catalog data for collection-health figures.

## Data and verification

The expanded series work includes canonical chapter counts, independent volume membership, release evidence and durable duplicate decisions. Group these changes by the dependencies in the backlog. [Implementation backlog](EXPANDED-BACKLOG.md)

- [ ] Reuse the existing cover, inventory, catalog, progress and managed-operation contracts. Add versioned migrations for any new metadata fields, release ordering or chapter-level progress records.
- [ ] Verify layouts and dialog keyboard behavior, missing metadata and covers, unknown release totals, file variants, reading handoff, and that reviewed file actions still revalidate and preserve recovery. Scope any release-manifest source or expanded metadata ingestion separately.

### Series-first chapter and volume management

The chapter and volume dialog opens on a publication-first overview. Reported volume totals provide explicitly labelled, unverified numbered slots; provider and reviewed chapter labels, decimal volumes, and local coverage remain distinct evidence. Files can be inspected under each volume, including volumes with no files or unknown composition. Count distinct explicit chapter labels (including zero, fractional labels and named extras), not the highest label or a sequence manufactured from the reported chapter count. Conflicting provider assignments stay unresolved unless reviewed. File associations, edition management and metadata source details are separate tabs. Confirm the provider map independently of file edits; bulk file matching preserves existing drafts. Physical page ranges and published edition page counts are not established by this overview.

Qualification: focused structure model tests in `tests/series_chapter_map.test.mjs`; WebUI build and runtime/browser verification remain required.
