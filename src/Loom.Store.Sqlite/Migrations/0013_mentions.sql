-- Schema version 13: mentions in the PR threads.

-- A condition bound to mentions is a user-asserted trigger with this mark. Every trigger stored
-- before is not bound to mentions. A decision's trigger JSON gains the same field, which an object stored before lacks
-- and so reads as false.
ALTER TABLE step_trigger ADD COLUMN mentions INTEGER NOT NULL DEFAULT 0;

-- The evidence of a mention match: JSON array of {mention, quote, author, source, written_at}, in the order
-- found. NULL for every other kind, and so for every decision stored before.
ALTER TABLE decision ADD COLUMN evidence TEXT;

-- A call of the match operation serves the mentions and conditions of one poll, not one excerpt. SQLite cannot
-- drop NOT NULL in place, so the table is rebuilt with excerpt_id nullable; every call stored before served an excerpt and
-- keeps its row and its seq.
CREATE TABLE provider_call_v13 (
    seq                INTEGER PRIMARY KEY,
    owner_id           TEXT    NOT NULL,
    excerpt_id         TEXT,             -- NULL for a call of the match operation
    at                 TEXT    NOT NULL,
    at_ticks           INTEGER NOT NULL,
    operation          TEXT    NOT NULL,
    provider           TEXT    NOT NULL,
    billing            TEXT    NOT NULL,
    outcome            TEXT    NOT NULL,
    model              TEXT,
    input_tokens       INTEGER,
    cache_read_tokens  INTEGER,
    cache_write_tokens INTEGER,
    output_tokens      INTEGER,
    cost_usd           REAL,
    FOREIGN KEY (owner_id, excerpt_id) REFERENCES excerpt (owner_id, id)
);

INSERT INTO provider_call_v13 (seq, owner_id, excerpt_id, at, at_ticks, operation, provider, billing, outcome, model,
                               input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd)
SELECT seq, owner_id, excerpt_id, at, at_ticks, operation, provider, billing, outcome, model,
       input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd
FROM provider_call
ORDER BY seq;

DROP TABLE provider_call;
ALTER TABLE provider_call_v13 RENAME TO provider_call;
CREATE INDEX provider_call_by_excerpt ON provider_call (owner_id, excerpt_id, seq);
CREATE INDEX provider_call_by_time ON provider_call (owner_id, at_ticks);
CREATE INDEX provider_call_by_operation ON provider_call (owner_id, operation, seq);

-- Every comment a feed reported as naming the user in person, kept once per source and comment id whatever the number of
-- reads that report it: who wrote it and when, its text as the transcript writes
-- it, the context of the excerpt it came with, the PR as its tracker resolved it, when loom kept it, and its status (kept,
-- or not analysed after the match operation's bad output, with the failure's detail).
CREATE TABLE mention (
    owner_id     TEXT    NOT NULL,
    id           TEXT    NOT NULL,
    source_key   TEXT    NOT NULL,
    comment_id   TEXT    NOT NULL,
    author       TEXT    NOT NULL,
    written_at   TEXT    NOT NULL,
    text         TEXT    NOT NULL,
    context      TEXT    NOT NULL,
    pull_request TEXT,             -- JSON: {tracker, kind, locator, display, title}; NULL when the feed reported none
    kept_at      TEXT    NOT NULL,
    status       TEXT    NOT NULL, -- kept | not_analysed
    detail       TEXT,
    PRIMARY KEY (owner_id, id),
    UNIQUE (owner_id, source_key, comment_id)
);

-- One condition and one mention checked together by the match operation, appended once and never changed. Keyed by the
-- step and the condition's text, not by a trigger row: a plan's triggers are rewritten on every change, and binding a
-- condition away from mentions and back must check nothing again.
CREATE TABLE mention_check (
    seq        INTEGER PRIMARY KEY,
    owner_id   TEXT    NOT NULL,
    step_id    TEXT    NOT NULL,
    condition  TEXT    NOT NULL,
    mention_id TEXT    NOT NULL,
    at         TEXT    NOT NULL,
    matched    INTEGER NOT NULL,
    FOREIGN KEY (owner_id, mention_id) REFERENCES mention (owner_id, id)
);

CREATE INDEX mention_check_by_mention ON mention_check (owner_id, mention_id);
