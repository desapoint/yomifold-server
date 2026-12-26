-- Retain reviewed identity across repository removal, upgrades and uninstall.
CREATE TABLE extension_work_link (
    package_name TEXT NOT NULL CHECK(length(package_name) BETWEEN 1 AND 255),
    source_id TEXT NOT NULL CHECK(source_id <> '0' AND CAST(CAST(source_id AS INTEGER) AS TEXT) = source_id),
    remote_id TEXT NOT NULL CHECK(length(remote_id) BETWEEN 1 AND 2048),
    signer TEXT NOT NULL CHECK(length(signer) = 64 AND signer NOT GLOB '*[^a-f0-9]*'),
    package_sha256 TEXT NOT NULL CHECK(length(package_sha256) = 64 AND package_sha256 NOT GLOB '*[^a-f0-9]*'),
    work_id TEXT NOT NULL REFERENCES catalog_work(id),
    linked_at TEXT NOT NULL,
    PRIMARY KEY(package_name, source_id, remote_id)
) WITHOUT ROWID;
CREATE INDEX extension_work_link_by_work ON extension_work_link(work_id);
