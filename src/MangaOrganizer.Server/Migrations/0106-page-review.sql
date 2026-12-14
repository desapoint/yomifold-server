CREATE TABLE reader_page_review (
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    manifest TEXT NOT NULL,
    page_index INTEGER NOT NULL CHECK (page_index >= 0),
    volume TEXT NOT NULL,
    chapter TEXT,
    chapter_end INTEGER CHECK (chapter_end >= page_index),
    extras_end INTEGER CHECK (extras_end >= page_index),
    hidden INTEGER NOT NULL CHECK (hidden IN (0, 1)),
    PRIMARY KEY (content_id, page_index)
) WITHOUT ROWID;

CREATE VIEW active_reader_page_review AS
    SELECT review.* FROM reader_page_review review
    JOIN reader_page_manifest manifest ON manifest.content_id = review.content_id
        AND manifest.fingerprint = review.manifest
    WHERE manifest.page_revision = (SELECT MAX(current.page_revision) FROM reader_page_manifest current
        WHERE current.content_id = review.content_id);

CREATE VIEW reader_review_chapter_ranges AS
    WITH starts AS (
        SELECT review.*,
            LEAD(page_index) OVER (PARTITION BY content_id ORDER BY page_index) AS next_page,
            LEAD(chapter) OVER (PARTITION BY content_id ORDER BY page_index) AS next_chapter,
            LEAD(volume) OVER (PARTITION BY content_id ORDER BY page_index) AS next_volume
        FROM active_reader_page_review review WHERE chapter IS NOT NULL
    )
    SELECT starts.*, CASE
        WHEN chapter_end IS NOT NULL THEN MIN(chapter_end, COALESCE(next_page - 1, chapter_end))
        WHEN next_volume = volume AND chapter NOT GLOB '*[^0-9.]*' AND next_chapter NOT GLOB '*[^0-9.]*'
             AND CAST(next_chapter AS REAL) = CAST(chapter AS REAL) + 1 THEN next_page - 1
    END AS last_page
    FROM starts;

CREATE VIEW reader_review_excluded_ranges AS
    WITH ordered AS (
        SELECT content_id, page_index, COALESCE(extras_end, page_index) AS last_page,
            MAX(COALESCE(extras_end, page_index)) OVER (
                PARTITION BY content_id ORDER BY page_index ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING
            ) AS prior_end
        FROM active_reader_page_review WHERE hidden OR extras_end IS NOT NULL
    ), grouped AS (
        SELECT *, SUM(CASE WHEN prior_end IS NULL OR prior_end < page_index - 1 THEN 1 ELSE 0 END)
            OVER (PARTITION BY content_id ORDER BY page_index) AS section
        FROM ordered
    )
    SELECT content_id, MIN(page_index) AS first_page, MAX(last_page) AS last_page
    FROM grouped GROUP BY content_id, section;

CREATE TRIGGER yomi_catalog_epoch_page_review_insert AFTER INSERT ON reader_page_review
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
CREATE TRIGGER yomi_catalog_epoch_page_review_update AFTER UPDATE ON reader_page_review
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
CREATE TRIGGER yomi_catalog_epoch_page_review_delete AFTER DELETE ON reader_page_review
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
