-- Schema version 20: an image pasted into the line.

-- One row per image written down with a step: its id, which names its file images/<id>.<png|jpg> beside the database, the
-- step, what its first bytes said it is, its size in bytes and when the daemon received it. The bytes never enter the
-- database. A row is never removed: deleting the image deletes its file and sets deleted_at, once. No foreign key
-- to step: step rows are rewritten at every save of their plan. received_ticks (UTC ticks) orders the images kept. A store
-- of an earlier version has no image.
CREATE TABLE step_image (
    owner_id       TEXT    NOT NULL,
    id             TEXT    NOT NULL,
    step_id        TEXT    NOT NULL,
    media_type     TEXT    NOT NULL, -- png | jpeg
    size           INTEGER NOT NULL,
    received_at    TEXT    NOT NULL,
    received_ticks INTEGER NOT NULL,
    deleted_at     TEXT,
    PRIMARY KEY (owner_id, id)
);

CREATE INDEX step_image_by_step ON step_image (owner_id, step_id);
