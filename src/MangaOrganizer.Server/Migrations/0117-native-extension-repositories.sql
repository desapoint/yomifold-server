CREATE TABLE native_extension_repository (
    id TEXT PRIMARY KEY,
    url TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    signer TEXT NOT NULL,
    refreshed_at TEXT NOT NULL,
    status TEXT NOT NULL
);
CREATE TABLE native_extension_catalog (
    repository_id TEXT NOT NULL REFERENCES native_extension_repository(id) ON DELETE CASCADE,
    package_name TEXT NOT NULL,
    name TEXT NOT NULL,
    version_code INTEGER NOT NULL,
    version_name TEXT NOT NULL,
    library_version TEXT NOT NULL,
    apk_url TEXT NOT NULL,
    sources_json TEXT NOT NULL,
    PRIMARY KEY(repository_id, package_name)
);
-- No foreign key to repository: removing a store cannot silently uninstall an artifact.
CREATE TABLE native_extension_installed (
    package_name TEXT PRIMARY KEY,
    repository_id TEXT NOT NULL,
    repository_url TEXT NOT NULL,
    name TEXT NOT NULL,
    version_code INTEGER NOT NULL,
    version_name TEXT NOT NULL,
    library_version TEXT NOT NULL,
    signer TEXT NOT NULL,
    sha256 TEXT NOT NULL,
    sources_json TEXT NOT NULL,
    installed_at TEXT NOT NULL,
    state TEXT NOT NULL
);
CREATE TABLE native_extension_history (
    id INTEGER PRIMARY KEY,
    package_name TEXT NOT NULL,
    repository_id TEXT NOT NULL,
    repository_url TEXT NOT NULL,
    signer TEXT NOT NULL,
    version_code INTEGER NOT NULL,
    version_name TEXT NOT NULL,
    sha256 TEXT NOT NULL,
    sources_json TEXT NOT NULL,
    event TEXT NOT NULL,
    occurred_at TEXT NOT NULL
);
CREATE INDEX native_extension_history_package ON native_extension_history(package_name, id DESC);
