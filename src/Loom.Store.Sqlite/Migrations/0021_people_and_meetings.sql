-- Schema version 21: a line that waits on a meeting with someone, and the user's people.

-- The user's own list of people: the one word the user types for each (the alias), the name, given name first, and the
-- e-mail address the meeting match and the calendar's attendee filter use. The user's data, isolated by owner; a
-- person removed is deleted, since the list is not a history. The core keeps an alias unique per owner ignoring case; the
-- index backs that up for ASCII letters, which is all NOCASE folds.
CREATE TABLE person (
    owner_id TEXT NOT NULL,
    id       TEXT NOT NULL,
    alias    TEXT NOT NULL,
    name     TEXT NOT NULL,
    address  TEXT NOT NULL,
    PRIMARY KEY (owner_id, id)
);

CREATE UNIQUE INDEX person_by_alias ON person (owner_id, alias COLLATE NOCASE);

-- A meeting trigger: JSON {id, subject, start, end, with: {name, address}}, the event's id and the times as round-trip text. NULL for
-- every other kind, and so for every trigger stored before. A decision's trigger JSON gains the same field, which an object
-- stored before lacks.
ALTER TABLE step_trigger ADD COLUMN meeting TEXT;

-- The person, as typed, whose meetings loom has still to look for in the calendar for this step's line; NULL for every
-- other step, and so for every step stored before.
ALTER TABLE step ADD COLUMN find_meeting_with TEXT;

-- The meetings an "is it this meeting?" decision offers: JSON array of {id, subject, start, end, with: {name, address}},
-- best guess first. NULL for every other kind, and so for every decision stored before. Its options and its answer, JSON
-- already, gain the meeting an "other meeting" names, which an object stored before lacks.
ALTER TABLE decision ADD COLUMN meetings TEXT;
