CREATE TABLE extension_catalogue_consent (
    package_name TEXT PRIMARY KEY REFERENCES native_extension_installed(package_name) ON DELETE CASCADE,
    owner_id TEXT NOT NULL,
    binding TEXT NOT NULL,
    decision TEXT NOT NULL,
    schema_text TEXT CHECK(length(schema_text) BETWEEN 1 AND 3072)
) WITHOUT ROWID;

CREATE TRIGGER catalogue_consent_replace AFTER UPDATE ON native_extension_installed
BEGIN
    DELETE FROM extension_catalogue_consent WHERE package_name = OLD.package_name;
END;
