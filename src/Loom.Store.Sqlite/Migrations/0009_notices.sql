-- Schema version 9: notices about a source.

-- Notices are decisions about a source, a feed or the provider, with no plan. SQLite cannot drop
-- NOT NULL in place, so the decision table is rebuilt with plan_id nullable and the source a notice is about; every
-- decision stored before is about a plan and keeps its row as it was.
CREATE TABLE decision_v9 (
    owner_id     TEXT NOT NULL,
    id           TEXT NOT NULL,
    kind         TEXT NOT NULL,
    plan_id      TEXT,          -- NULL for a notice
    source_key   TEXT,          -- the source, feed or provider of a notice; NULL for a decision about steps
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

INSERT INTO decision_v9 (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                         deferred_at, answered_at, withdrawn_at, answer)
SELECT owner_id, id, kind, plan_id, NULL, steps, on_trigger, options, disposition, opened_at, presented_at,
       deferred_at, answered_at, withdrawn_at, answer
FROM decision
ORDER BY rowid;

DROP TABLE decision;
ALTER TABLE decision_v9 RENAME TO decision;
CREATE INDEX decision_by_plan ON decision (owner_id, plan_id);

-- When the first of a source's current consecutive failures happened, the "since" a notice names; NULL after
-- a success. A record failing now gets the time of its last failure, the earliest this version knows of.
ALTER TABLE source_record ADD COLUMN failing_since TEXT;

UPDATE source_record SET failing_since = last_failed_at WHERE consecutive_failures > 0;

