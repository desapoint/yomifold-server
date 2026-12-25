-- Match the catalog path sort, including its deterministic case and ID tie breaks.
CREATE INDEX library_file_path_order ON library_file(root_id, relative_path COLLATE NOCASE, relative_path, id);
