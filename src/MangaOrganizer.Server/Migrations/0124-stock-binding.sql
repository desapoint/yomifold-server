-- Review evidence only. Does not grant execution, network access or writes to media.
CREATE TABLE extension_stock_binding (
    package_name TEXT NOT NULL REFERENCES native_extension_installed(package_name) ON DELETE CASCADE,
    source_id TEXT NOT NULL,
    remote_id TEXT NOT NULL,
    owner_id TEXT NOT NULL,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    language TEXT NOT NULL CHECK(language IN ('en','fr')),
    linked_sha256 TEXT NOT NULL,
    installed_sha256 TEXT NOT NULL,
    fingerprint TEXT NOT NULL,
    decision TEXT NOT NULL UNIQUE,
    reviewed_at TEXT NOT NULL,
    PRIMARY KEY(package_name,source_id,remote_id,owner_id),
    FOREIGN KEY(package_name,source_id,remote_id)
        REFERENCES extension_work_link(package_name,source_id,remote_id) ON DELETE CASCADE
) WITHOUT ROWID;

CREATE TRIGGER stock_binding_install AFTER UPDATE ON native_extension_installed
BEGIN
    DELETE FROM extension_stock_binding WHERE package_name=OLD.package_name;
END;

CREATE TRIGGER stock_binding_link AFTER UPDATE ON extension_work_link
BEGIN
    DELETE FROM extension_stock_binding WHERE package_name=OLD.package_name
        AND source_id=OLD.source_id AND remote_id=OLD.remote_id;
END;
