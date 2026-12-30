-- A saved review is not permission to transfer.
CREATE TABLE extension_transfer_review (
    decision_id TEXT PRIMARY KEY REFERENCES extension_episode_destination(decision_id) ON DELETE CASCADE,
    owner_id TEXT NOT NULL,
    ticket TEXT NOT NULL UNIQUE,
    fingerprint TEXT NOT NULL,
    queued_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
) WITHOUT ROWID;
CREATE INDEX extension_transfer_owner ON extension_transfer_review(owner_id, queued_at, ticket);
CREATE TRIGGER extension_transfer_replace BEFORE UPDATE ON extension_episode_destination
WHEN NEW.decision_id <> OLD.decision_id
BEGIN
    DELETE FROM extension_transfer_review WHERE decision_id=OLD.decision_id;
END;
