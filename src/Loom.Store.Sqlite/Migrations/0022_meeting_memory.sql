-- Schema version 22: meeting memory.

-- One row per meeting: its subject, its start and end as round-trip text with the offset they were given with, the start
-- also as UTC ticks to list the latest first, the people invited as a JSON array of names, where its transcript came from
-- (pasted; later teams or file), the calendar event's id when there is one, and when loom received it. Kept until the user
-- deletes it, with its passages and decisions; the excerpt the extraction read stays, its text emptied.
-- "start" and "end" are not column names, since END is a keyword of SQLite. A store of an earlier version has no meeting.
CREATE TABLE meeting (
    owner_id    TEXT    NOT NULL,
    id          TEXT    NOT NULL,
    subject     TEXT    NOT NULL,
    start_at    TEXT    NOT NULL,
    start_ticks INTEGER NOT NULL,
    end_at      TEXT,
    attendees   TEXT    NOT NULL, -- JSON array of names
    origin      TEXT    NOT NULL, -- pasted
    event_id    TEXT,
    added_at    TEXT    NOT NULL,
    PRIMARY KEY (owner_id, id)
);

CREATE INDEX meeting_by_start ON meeting (owner_id, start_ticks);

-- A meeting's passages: consecutive turns of one speaker, numbered from 1 in the meeting, with the speaker's name, how far
-- into the meeting the first turn started (in ticks; NULL for plain lines, which carry no time) and what was said. seq is
-- the rowid the full-text index points to; it is an INTEGER PRIMARY KEY so that no VACUUM can renumber it.
CREATE TABLE meeting_passage (
    seq          INTEGER PRIMARY KEY,
    owner_id     TEXT    NOT NULL,
    meeting_id   TEXT    NOT NULL,
    number       INTEGER NOT NULL,
    speaker      TEXT    NOT NULL,
    offset_ticks INTEGER,
    text         TEXT    NOT NULL,
    UNIQUE (owner_id, meeting_id, number),
    FOREIGN KEY (owner_id, meeting_id) REFERENCES meeting (owner_id, id)
);

-- The index recall queries: external content over meeting_passage by seq, the owner kept
-- with each entry but not indexed, the tokenizer the engine test checks on Linux and Windows (diacritics ignored). The
-- triggers keep it in step with every insert, update and delete of a passage.
CREATE VIRTUAL TABLE meeting_passage_fts USING fts5(
    text,
    owner_id UNINDEXED,
    content = 'meeting_passage',
    content_rowid = 'seq',
    tokenize = 'unicode61 remove_diacritics 2'
);

CREATE TRIGGER meeting_passage_fts_insert AFTER INSERT ON meeting_passage BEGIN
    INSERT INTO meeting_passage_fts (rowid, text, owner_id) VALUES (new.seq, new.text, new.owner_id);
END;

CREATE TRIGGER meeting_passage_fts_delete AFTER DELETE ON meeting_passage BEGIN
    INSERT INTO meeting_passage_fts (meeting_passage_fts, rowid, text, owner_id) VALUES ('delete', old.seq, old.text, old.owner_id);
END;

CREATE TRIGGER meeting_passage_fts_update AFTER UPDATE ON meeting_passage BEGIN
    INSERT INTO meeting_passage_fts (meeting_passage_fts, rowid, text, owner_id) VALUES ('delete', old.seq, old.text, old.owner_id);
    INSERT INTO meeting_passage_fts (rowid, text, owner_id) VALUES (new.seq, new.text, new.owner_id);
END;

-- The decisions a meeting took whose quote was found in one of its passages: the decision in
-- the extraction's words, the quote as the passage writes it, and the passage's number. seq keeps the order they were added
-- in; the decision is identified by (owner_id, id).
CREATE TABLE meeting_decision (
    seq        INTEGER PRIMARY KEY,
    owner_id   TEXT    NOT NULL,
    meeting_id TEXT    NOT NULL,
    id         TEXT    NOT NULL,
    text       TEXT    NOT NULL,
    quote      TEXT    NOT NULL,
    passage    INTEGER NOT NULL,
    UNIQUE (owner_id, id),
    FOREIGN KEY (owner_id, meeting_id) REFERENCES meeting (owner_id, id),
    FOREIGN KEY (owner_id, meeting_id, passage) REFERENCES meeting_passage (owner_id, meeting_id, number)
);

CREATE INDEX meeting_decision_by_meeting ON meeting_decision (owner_id, meeting_id, seq);
