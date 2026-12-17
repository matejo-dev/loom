-- Schema version 23: Teams transcripts on meeting end.

-- One row per calendar event whose transcript loom watches for: the event's id, its subject, start and end as round-trip
-- text (the start also as UTC ticks to list the latest first), its organizer and attendees as a JSON array of
-- {name, address}, where the watch is (waiting, found, not_online, missing, skipped, pasted, cancelled), how many reads were
-- made, the last read's time and what it found (found, not_yet, not_online, failed), the meeting of meeting memory once
-- found or pasted, and when the watch was opened and closed. The user's data, isolated by owner: two owners may
-- watch the same event. A store of an earlier version has no watch.
CREATE TABLE transcript_watch (
    owner_id      TEXT    NOT NULL,
    event_id      TEXT    NOT NULL,
    subject       TEXT    NOT NULL,
    start_at      TEXT    NOT NULL,
    start_ticks   INTEGER NOT NULL,
    end_at        TEXT    NOT NULL,
    attendees     TEXT    NOT NULL, -- JSON array of {name, address}
    state         TEXT    NOT NULL,
    tries         INTEGER NOT NULL,
    last_try_at   TEXT,
    last_outcome  TEXT,
    meeting_id    TEXT,
    opened_at     TEXT    NOT NULL,
    closed_at     TEXT,
    PRIMARY KEY (owner_id, event_id)
);

CREATE INDEX transcript_watch_by_start ON transcript_watch (owner_id, start_ticks);

-- The attendees' e-mail addresses of a meeting read from Teams, a JSON array in the order of attendees; NULL for a meeting
-- given by hand, and so for every meeting stored before.
ALTER TABLE meeting ADD COLUMN attendee_addresses TEXT;
