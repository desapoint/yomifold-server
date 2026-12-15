UPDATE simple_chapter_mapping SET dirty = 1;
UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
