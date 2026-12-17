-- Schema version 1: shadow intake.
-- Every table carries owner_id and keys on (owner_id, id).
-- Instants are stored as round-trip ISO 8601 text, keeping the offset they were written with;
-- the event table also stores UTC ticks, because its windows are queried by time.

CREATE TABLE excerpt (
    owner_id     TEXT    NOT NULL,
    id           TEXT    NOT NULL,
    source_key   TEXT    NOT NULL,
    kind         TEXT    NOT NULL,
    timestamp    TEXT    NOT NULL,
    context      TEXT    NOT NULL,
    text         TEXT    NOT NULL,
    content_hash TEXT    NOT NULL,
    status       TEXT    NOT NULL,
    detail       TEXT,
    added_at     TEXT    NOT NULL,
    candidate_id TEXT,
    PRIMARY KEY (owner_id, id),
    UNIQUE (owner_id, source_key, content_hash)
);

CREATE TABLE plan (
    owner_id               TEXT    NOT NULL,
    id                     TEXT    NOT NULL,
    status                 TEXT    NOT NULL,
    excerpt_id             TEXT    NOT NULL,
    source_key             TEXT    NOT NULL,
    source_timestamp       TEXT    NOT NULL,
    created_at             TEXT    NOT NULL,
    commitments_by_others  TEXT    NOT NULL, -- JSON array of {person, text}
    prompt_version         TEXT    NOT NULL,
    edited                 INTEGER NOT NULL,
    presented_at           TEXT,
    PRIMARY KEY (owner_id, id),
    FOREIGN KEY (owner_id, excerpt_id) REFERENCES excerpt (owner_id, id)
);

CREATE INDEX plan_by_status ON plan (owner_id, status);

CREATE TABLE step (
    owner_id    TEXT    NOT NULL,
    id          TEXT    NOT NULL,
    plan_id     TEXT    NOT NULL,
    ordinal     INTEGER NOT NULL,
    action      TEXT    NOT NULL,
    description TEXT    NOT NULL,
    refs        TEXT    NOT NULL, -- JSON array of strings, as written in the source
    state       TEXT    NOT NULL,
    PRIMARY KEY (owner_id, id),
    FOREIGN KEY (owner_id, plan_id) REFERENCES plan (owner_id, id)
);

CREATE INDEX step_by_plan ON step (owner_id, plan_id, ordinal);

CREATE TABLE step_trigger (
    owner_id      TEXT    NOT NULL,
    step_id       TEXT    NOT NULL,
    ordinal       INTEGER NOT NULL,
    kind          TEXT    NOT NULL, -- after_step | time | user_asserted
    after_step_id TEXT,
    at            TEXT,
    text          TEXT,
    PRIMARY KEY (owner_id, step_id, ordinal),
    FOREIGN KEY (owner_id, step_id) REFERENCES step (owner_id, id) ON DELETE CASCADE
);

CREATE TABLE suggestion (
    owner_id   TEXT NOT NULL,
    id         TEXT NOT NULL,
    excerpt_id TEXT NOT NULL,
    text       TEXT NOT NULL,
    created_at TEXT NOT NULL,
    PRIMARY KEY (owner_id, id),
    FOREIGN KEY (owner_id, excerpt_id) REFERENCES excerpt (owner_id, id)
);

-- Append-only, two streams: 'plan' holds state transitions, 'noise' what loom put in front of the user.
CREATE TABLE event (
    seq      INTEGER PRIMARY KEY,
    owner_id TEXT    NOT NULL,
    stream   TEXT    NOT NULL CHECK (stream IN ('plan', 'noise')),
    at       TEXT    NOT NULL,
    at_ticks INTEGER NOT NULL, -- UTC ticks of 'at'
    kind     TEXT    NOT NULL,
    subject  TEXT    NOT NULL, -- the plan id for the plan stream
    reason   TEXT,
    note     TEXT
);

CREATE INDEX event_by_time ON event (owner_id, stream, at_ticks);
CREATE INDEX event_by_subject ON event (owner_id, stream, subject);
