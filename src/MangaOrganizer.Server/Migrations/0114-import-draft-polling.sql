ALTER TABLE library_folder ADD COLUMN import_draft_revision TEXT NOT NULL DEFAULT '';

UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16)))
    WHERE root_id IN (SELECT root_id FROM import_series_draft);

CREATE TRIGGER import_draft_poll_insert AFTER INSERT ON import_series_draft
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id = NEW.root_id;
END;
CREATE TRIGGER import_draft_poll_update AFTER UPDATE ON import_series_draft
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id IN (OLD.root_id, NEW.root_id);
END;
CREATE TRIGGER import_draft_poll_delete AFTER DELETE ON import_series_draft
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id = OLD.root_id;
END;

-- Membership changes also affect whether a draft is listed and whether a carried review needs repair.
CREATE TRIGGER import_draft_poll_file_insert AFTER INSERT ON library_file
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id = NEW.root_id
        AND EXISTS (SELECT 1 FROM import_series_draft draft WHERE draft.root_id = library_folder.root_id);
END;
CREATE TRIGGER import_draft_poll_file_update AFTER UPDATE OF id, root_id, series_key, content_id ON library_file
WHEN OLD.id IS NOT NEW.id OR OLD.root_id IS NOT NEW.root_id OR OLD.series_key IS NOT NEW.series_key
    OR OLD.content_id IS NOT NEW.content_id
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id IN (OLD.root_id, NEW.root_id)
        AND EXISTS (SELECT 1 FROM import_series_draft draft WHERE draft.root_id = library_folder.root_id);
END;
CREATE TRIGGER import_draft_poll_file_delete AFTER DELETE ON library_file
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16))) WHERE root_id = OLD.root_id
        AND EXISTS (SELECT 1 FROM import_series_draft draft WHERE draft.root_id = library_folder.root_id);
END;

CREATE TRIGGER import_draft_poll_split_insert AFTER INSERT ON import_file_split
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16)))
        WHERE root_id IN (SELECT root_id FROM library_file WHERE id = NEW.file_id);
END;
CREATE TRIGGER import_draft_poll_split_update AFTER UPDATE ON import_file_split
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16)))
        WHERE root_id IN (SELECT root_id FROM library_file WHERE id IN (OLD.file_id, NEW.file_id));
END;
CREATE TRIGGER import_draft_poll_split_delete AFTER DELETE ON import_file_split
BEGIN
    UPDATE library_folder SET import_draft_revision = lower(hex(randomblob(16)))
        WHERE root_id IN (SELECT root_id FROM library_file WHERE id = OLD.file_id);
END;
