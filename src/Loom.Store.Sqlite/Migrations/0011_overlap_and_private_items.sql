-- Schema version 11: overlap with confirmed plans and private items.

-- A private item is a plan with private = 1. Every plan stored before came from a source.
ALTER TABLE plan ADD COLUMN private INTEGER NOT NULL DEFAULT 0;

-- What "change this step?" proposes for its step: JSON {due_at, conditions}, exactly one of the two set.
-- NULL for every other kind, and so for every decision stored before.
ALTER TABLE decision ADD COLUMN new_value TEXT;

-- A step that raised "change this step?" is recorded among the steps proposed from its source, pointing at the confirmed
-- step it would change, so that the same source read again as it grows does
-- not propose it again. That step was proposed itself, from its own source or the same one, so a step id is no longer
-- unique in this table: it is rebuilt keyed by its rowid, every row kept in its order, since same-source deduplication
-- reads them oldest first.
CREATE TABLE proposed_step_v11 (
    owner_id              TEXT NOT NULL,
    step_id               TEXT NOT NULL,
    plan_id               TEXT NOT NULL,
    source_key            TEXT NOT NULL,
    action                TEXT NOT NULL,
    trigger_kind          TEXT NOT NULL,
    due_date              TEXT,
    refs                  TEXT NOT NULL, -- JSON array of strings, as written in the source
    description           TEXT NOT NULL DEFAULT '',
    possible_duplicate_of TEXT,          -- step_id of the earlier proposed step
    FOREIGN KEY (owner_id, plan_id) REFERENCES plan (owner_id, id)
);

INSERT INTO proposed_step_v11 (owner_id, step_id, plan_id, source_key, action, trigger_kind, due_date, refs, description,
                               possible_duplicate_of)
SELECT owner_id, step_id, plan_id, source_key, action, trigger_kind, due_date, refs, description, possible_duplicate_of
FROM proposed_step
ORDER BY rowid;

DROP TABLE proposed_step;
ALTER TABLE proposed_step_v11 RENAME TO proposed_step;
CREATE INDEX proposed_step_by_source ON proposed_step (owner_id, source_key);
CREATE INDEX proposed_step_by_plan ON proposed_step (owner_id, plan_id);
