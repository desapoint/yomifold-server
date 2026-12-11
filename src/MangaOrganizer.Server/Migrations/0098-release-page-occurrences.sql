ALTER TABLE publication_release_page ADD COLUMN occurrence_id TEXT;

-- The previous layout format allowed each physical page once within a release.
-- Look up its original occurrence once, even when it also appears in ancestor views.
CREATE TEMP TABLE release_occurrence_backfill (
    release_id TEXT NOT NULL,
    content_id TEXT NOT NULL,
    manifest TEXT NOT NULL,
    page_index INTEGER NOT NULL,
    occurrence_id TEXT NOT NULL,
    PRIMARY KEY (release_id, content_id, manifest, page_index)
) WITHOUT ROWID;
INSERT INTO release_occurrence_backfill(release_id, content_id, manifest, page_index, occurrence_id)
SELECT release.id, item.value ->> '$.Page.ContentId', item.value ->> '$.Page.Manifest',
    item.value ->> '$.Page.Index', item.value ->> 'Id'
FROM publication_release release JOIN publication_release_revision revision
    ON revision.release_id = release.id AND revision.revision = release.revision
JOIN json_each(revision.layout, '$.Items') item
WHERE item.value ->> 'Kind' = 'page';

UPDATE publication_release_page AS page
SET occurrence_id = (
    SELECT occurrence.occurrence_id FROM release_occurrence_backfill occurrence
    WHERE occurrence.release_id = page.release_id AND occurrence.content_id = page.content_id
        AND occurrence.manifest = page.manifest AND occurrence.page_index = page.page_index
)
WHERE page.node <> 'cover';
DROP TABLE release_occurrence_backfill;

CREATE UNIQUE INDEX publication_release_page_occurrence ON publication_release_page(release_id, node, extra, occurrence_id)
WHERE occurrence_id IS NOT NULL;
