ALTER TABLE yomi_catalog_epoch ADD COLUMN review_generation INTEGER NOT NULL DEFAULT 0;

-- Existing snapshots have no dependency list. Rebuild them on demand and keep their registered chapter IDs.
DELETE FROM yomi_catalog_projection;
CREATE TABLE yomi_catalog_projection_content (
    root_id TEXT NOT NULL,
    series_key TEXT NOT NULL,
    content_id TEXT NOT NULL,
    PRIMARY KEY (root_id, series_key, content_id),
    FOREIGN KEY (root_id, series_key) REFERENCES yomi_catalog_projection(root_id, series_key) ON DELETE CASCADE
) WITHOUT ROWID;
CREATE INDEX yomi_catalog_projection_by_content ON yomi_catalog_projection_content(content_id);

-- Cleanup also applies on maintenance connections without FK enforcement.
CREATE TRIGGER yomi_catalog_projection_delete AFTER DELETE ON yomi_catalog_projection
BEGIN
    DELETE FROM yomi_catalog_projection_content WHERE root_id = OLD.root_id AND series_key = OLD.series_key;
END;

-- Page review still advances the fence for concurrent builds and reader windows.
-- Cached catalogs subtract the review generation and invalidate by their recorded inputs instead.
DROP TRIGGER yomi_catalog_epoch_page_review_insert;
DROP TRIGGER yomi_catalog_epoch_page_review_update;
DROP TRIGGER yomi_catalog_epoch_page_review_delete;

CREATE TRIGGER yomi_catalog_epoch_page_review_insert AFTER INSERT ON reader_page_review
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1, review_generation = review_generation + 1 WHERE id = 1;
    DELETE FROM yomi_catalog_projection WHERE (root_id, series_key) IN (
        SELECT root_id, series_key FROM yomi_catalog_projection_content WHERE content_id = NEW.content_id);
END;

CREATE TRIGGER yomi_catalog_epoch_page_review_update AFTER UPDATE ON reader_page_review
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1, review_generation = review_generation + 1 WHERE id = 1;
    DELETE FROM yomi_catalog_projection WHERE (root_id, series_key) IN (
        SELECT root_id, series_key FROM yomi_catalog_projection_content WHERE content_id IN (OLD.content_id, NEW.content_id));
END;

CREATE TRIGGER yomi_catalog_epoch_page_review_delete AFTER DELETE ON reader_page_review
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1, review_generation = review_generation + 1 WHERE id = 1;
    DELETE FROM yomi_catalog_projection WHERE (root_id, series_key) IN (
        SELECT root_id, series_key FROM yomi_catalog_projection_content WHERE content_id = OLD.content_id);
END;
