CREATE INDEX library_file_mobile_source ON library_file(content_id, root_id) WHERE content_id IS NOT NULL;
CREATE INDEX yomi_virtual_chapter_active_source ON yomi_virtual_chapter(content_id, root_id) WHERE active;

UPDATE yomi_virtual_chapter AS entry SET active = 0 WHERE active AND (
    NOT EXISTS (SELECT 1 FROM library_folder folder WHERE folder.root_id = entry.root_id AND folder.kind IN ('library', 'both'))
    OR NOT EXISTS (SELECT 1 FROM library_file file WHERE file.root_id = entry.root_id AND file.content_id = entry.content_id)
);

CREATE TRIGGER yomi_catalog_epoch_prune_file_delete AFTER DELETE ON library_file
WHEN OLD.content_id IS NOT NULL
BEGIN
    UPDATE yomi_virtual_chapter SET active = 0
    WHERE content_id = OLD.content_id AND root_id = OLD.root_id AND active AND NOT EXISTS (
        SELECT 1 FROM library_file WHERE content_id = OLD.content_id AND root_id = OLD.root_id
    );
END;

CREATE TRIGGER yomi_catalog_epoch_prune_file_update AFTER UPDATE OF content_id, root_id ON library_file
WHEN OLD.content_id IS NOT NULL AND (NEW.content_id IS NOT OLD.content_id OR NEW.root_id IS NOT OLD.root_id)
BEGIN
    UPDATE yomi_virtual_chapter SET active = 0
    WHERE content_id = OLD.content_id AND root_id = OLD.root_id AND active AND NOT EXISTS (
        SELECT 1 FROM library_file WHERE content_id = OLD.content_id AND root_id = OLD.root_id
    );
END;

CREATE TRIGGER yomi_catalog_epoch_prune_association AFTER DELETE ON content_metadata
BEGIN
    UPDATE yomi_virtual_chapter SET active = 0 WHERE content_id = OLD.content_id AND active;
END;

CREATE TRIGGER yomi_catalog_epoch_prune_folder_delete AFTER DELETE ON library_folder
BEGIN
    DELETE FROM yomi_catalog_projection WHERE root_id = OLD.root_id;
    UPDATE yomi_virtual_chapter SET active = 0 WHERE root_id = OLD.root_id AND active;
END;

CREATE TRIGGER yomi_catalog_epoch_prune_folder_update AFTER UPDATE OF root_id, kind ON library_folder
WHEN NEW.root_id IS NOT OLD.root_id OR (OLD.kind <> 'import' AND NEW.kind = 'import')
BEGIN
    DELETE FROM yomi_catalog_projection WHERE root_id = OLD.root_id;
    UPDATE yomi_virtual_chapter SET active = 0 WHERE root_id = OLD.root_id AND active;
END;
