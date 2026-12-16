-- Provider links can change whether completed one-shot metadata supplies chapter 1.
CREATE TRIGGER yomi_catalog_epoch_reader_provider_insert AFTER INSERT ON series_metadata_provider
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
CREATE TRIGGER yomi_catalog_epoch_reader_provider_delete AFTER DELETE ON series_metadata_provider
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
CREATE TRIGGER yomi_catalog_epoch_reader_provider_update AFTER UPDATE OF series_id ON series_metadata_provider
WHEN OLD.series_id IS NOT NEW.series_id
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;

-- Series keys are part of the published source scope.
CREATE TRIGGER yomi_catalog_epoch_reader_series_key AFTER UPDATE OF series_key ON series_metadata
WHEN OLD.series_key IS NOT NEW.series_key
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;

-- A deleted plan can start its local revision counter again if it is rebuilt.
CREATE TRIGGER yomi_catalog_epoch_reader_plan_delete AFTER DELETE ON simple_chapter_mapping
BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;
