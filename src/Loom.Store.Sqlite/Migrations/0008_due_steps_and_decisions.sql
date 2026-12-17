-- Schema version 8: due steps and decisions.

-- The decisions: one question loom puts to the user, with its options per step and its disposition, and the time of
-- each change of disposition. The steps, the options and the answer are JSON arrays; the trigger is the one that fired
-- (steps due) or the condition asked about ("it happened?"), as JSON, and NULL when no trigger fired.
CREATE TABLE decision (
    owner_id     TEXT NOT NULL,
    id           TEXT NOT NULL,
    kind         TEXT NOT NULL,
    plan_id      TEXT NOT NULL,
    steps        TEXT NOT NULL, -- JSON array of step ids
    on_trigger   TEXT,          -- JSON: {kind, step, at, text, latched_at, condition}
    options      TEXT NOT NULL, -- JSON array of {step, kind, available}
    disposition  TEXT NOT NULL,
    opened_at    TEXT NOT NULL,
    presented_at TEXT,
    deferred_at  TEXT,
    answered_at  TEXT,
    withdrawn_at TEXT,
    answer       TEXT NOT NULL, -- JSON array of {step, option}
    PRIMARY KEY (owner_id, id),
    FOREIGN KEY (owner_id, plan_id) REFERENCES plan (owner_id, id)
);

CREATE INDEX decision_by_plan ON decision (owner_id, plan_id);

-- plan_id is required because every decision of this migration is about a plan. Migration 0009 rebuilds this table
-- with plan_id nullable for the notices about a source, which have no plan.

-- A step's marks and times: its recurrence (TimeSpan, invariant "c" format), its next prompt time, the original due time
-- of a step made due late, and the user's "you do it". Steps stored before have none.
ALTER TABLE step ADD COLUMN recurrence TEXT;
ALTER TABLE step ADD COLUMN next_prompt_at TEXT;
ALTER TABLE step ADD COLUMN late TEXT;
ALTER TABLE step ADD COLUMN user_does_it INTEGER NOT NULL DEFAULT 0;

-- When a trigger latched, and the text of the condition a trigger was bound from. No trigger latched before.
ALTER TABLE step_trigger ADD COLUMN latched_at TEXT;
ALTER TABLE step_trigger ADD COLUMN condition TEXT;

-- The step a plan event is about: the step events. The events stored before are the plans' own.
ALTER TABLE event ADD COLUMN step_id TEXT;

-- Plans confirmed in shadow mode: every confirmed plan with a pending step. They are never evaluated until the user
-- confirms them again. Plans confirmed as already done, and those with every step done or dropped, are complete and
-- are not marked.
ALTER TABLE plan ADD COLUMN confirmed_in_shadow_mode INTEGER NOT NULL DEFAULT 0;

UPDATE plan
SET confirmed_in_shadow_mode = 1
WHERE status = 'confirmed'
  AND EXISTS (SELECT 1 FROM step s WHERE s.owner_id = plan.owner_id AND s.plan_id = plan.id AND s.state = 'pending');
