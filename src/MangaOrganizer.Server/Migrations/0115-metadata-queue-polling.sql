CREATE TABLE metadata_queue_revision (
    id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
    generation INTEGER NOT NULL
);
INSERT INTO metadata_queue_revision(id, generation) VALUES (1, 0);
