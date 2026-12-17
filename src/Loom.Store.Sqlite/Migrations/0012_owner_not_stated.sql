-- Schema version 12: a step whose owner the source does not state.

-- A step marked owner not stated until the user answers whose it is. Every step stored before is the user's own.
ALTER TABLE step ADD COLUMN owner_not_stated INTEGER NOT NULL DEFAULT 0;

-- The person a "someone else's" answer names is a field of the decision's answer JSON ({step, option, person}); an answer
-- stored before has none, which reads as no person, so no column changes for it.
