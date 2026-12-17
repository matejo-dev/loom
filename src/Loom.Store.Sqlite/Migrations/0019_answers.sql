-- Schema version 19: answering without waiting.

-- Every answer given on a card (a decision, a candidate's card, a merge, a step of "Your list"), kept with the rows it
-- changed: as they were before it and as it left them, each a JSON object {plans, decisions} whose plans are whole, with
-- their steps and triggers, and whose decisions are whole rows, in the shapes of the plan, step, step_trigger and decision
-- tables. A row the answer created is in "after" only. "Undo" puts the rows back by compare-and-set on "after" and sets
-- undone_at, once; a row is never removed. at_ticks (UTC ticks) and seq order the answers. A store of an earlier
-- version has no answer: what was answered before cannot be undone.
CREATE TABLE answer (
    seq       INTEGER PRIMARY KEY,
    owner_id  TEXT    NOT NULL,
    id        TEXT    NOT NULL,
    card      TEXT    NOT NULL, -- decision | candidate | merge | step
    card_id   TEXT    NOT NULL,
    option    TEXT    NOT NULL,
    at        TEXT    NOT NULL,
    at_ticks  INTEGER NOT NULL,
    before    TEXT    NOT NULL, -- JSON: {plans, decisions}
    after     TEXT    NOT NULL, -- JSON: {plans, decisions}
    undone_at TEXT,
    UNIQUE (owner_id, id)
);

CREATE INDEX answer_by_time ON answer (owner_id, at_ticks, seq);
