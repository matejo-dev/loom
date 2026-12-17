-- Schema version 24: suggestions as a thing the user sees.

-- A suggestion's type (the key suggestions are counted by), its state (open, acted, ignored), when it was answered and, acted on, the plan
-- of the private item made of it. The suggestions stored before take "<source kind>:note" from their excerpt, the source kind
-- as the extraction is told it (pasted_text:note), and are open.
ALTER TABLE suggestion ADD COLUMN type        TEXT NOT NULL DEFAULT '';
ALTER TABLE suggestion ADD COLUMN state       TEXT NOT NULL DEFAULT 'open';
ALTER TABLE suggestion ADD COLUMN answered_at TEXT;
ALTER TABLE suggestion ADD COLUMN plan_id     TEXT;

UPDATE suggestion
SET type = (SELECT e.kind FROM excerpt e WHERE e.owner_id = suggestion.owner_id AND e.id = suggestion.excerpt_id) || ':note';

-- Each time the user showed a hidden type again: the last one per type restarts its count of ignored suggestions.
-- The user's data, isolated by owner.
CREATE TABLE suggestion_type_shown (
    owner_id TEXT NOT NULL,
    type     TEXT NOT NULL,
    at       TEXT NOT NULL
);

CREATE INDEX suggestion_type_shown_by_type ON suggestion_type_shown (owner_id, type);
