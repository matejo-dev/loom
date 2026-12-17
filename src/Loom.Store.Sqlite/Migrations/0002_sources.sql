-- Schema version 2: polled sources.

-- Per source, the read position the core committed and the failure record. A failure of a whole feed
-- is recorded under the feed's own key, with no watermark.
CREATE TABLE source_record (
    owner_id             TEXT    NOT NULL,
    source_key           TEXT    NOT NULL,
    feed                 TEXT    NOT NULL,
    watermark            TEXT,
    failure_kind         TEXT,
    failure_detail       TEXT,
    consecutive_failures INTEGER NOT NULL,
    last_failed_at       TEXT,
    PRIMARY KEY (owner_id, source_key)
);

-- Every step a source proposed, as the extraction gave it, never changed afterwards (same-source deduplication). Plans of version 1 have no rows here: they all came from pasted text, a source that never grows.
CREATE TABLE proposed_step (
    owner_id     TEXT NOT NULL,
    step_id      TEXT NOT NULL,
    plan_id      TEXT NOT NULL,
    source_key   TEXT NOT NULL,
    action       TEXT NOT NULL,
    trigger_kind TEXT NOT NULL,
    due_date     TEXT,
    refs         TEXT NOT NULL, -- JSON array of strings, as written in the source
    PRIMARY KEY (owner_id, step_id),
    FOREIGN KEY (owner_id, plan_id) REFERENCES plan (owner_id, id)
);

CREATE INDEX proposed_step_by_source ON proposed_step (owner_id, source_key);
