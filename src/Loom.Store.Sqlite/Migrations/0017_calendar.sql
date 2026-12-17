-- Schema version 17: the user's calendar read through the Microsoft 365 connector.

-- The last read of the calendar, one row per owner: when it was read and the window it covered.
CREATE TABLE calendar_read (
    owner_id     TEXT NOT NULL,
    read_at      TEXT NOT NULL,
    window_from  TEXT NOT NULL,
    window_until TEXT NOT NULL,
    PRIMARY KEY (owner_id)
);

-- The events of that read, current state only: each read replaces them all, so an event gone from the calendar is gone
-- from here. Never the event's body summary nor its location, which hold the meeting's join link and passcode. The
-- organizer is JSON {name, address}, the attendees a JSON array of them; start_ticks (UTC ticks) orders the events.
CREATE TABLE calendar_event (
    owner_id     TEXT    NOT NULL,
    id           TEXT    NOT NULL,
    subject      TEXT    NOT NULL,
    start_at     TEXT    NOT NULL,
    start_ticks  INTEGER NOT NULL,
    end_at       TEXT    NOT NULL,
    organizer    TEXT    NOT NULL,
    attendees    TEXT    NOT NULL,
    show_as      TEXT    NOT NULL,
    is_all_day   INTEGER NOT NULL,
    is_cancelled INTEGER NOT NULL,
    web_link     TEXT,
    read_at      TEXT    NOT NULL,
    PRIMARY KEY (owner_id, id)
);

CREATE INDEX calendar_event_by_start ON calendar_event (owner_id, start_ticks);
