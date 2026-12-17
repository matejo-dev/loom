-- Schema version 6: the provider calls.

-- Every call loom made to the LLM provider, whatever its outcome, keyed by the excerpt it served: when, the
-- operation, the provider and how it is billed, the outcome, the reported model, the four token counts and the reported
-- cost. A count or a cost the service did not report is NULL, never zero. Append-only; the 7- and 30-day totals are sums
-- over these columns. Excerpts analysed before have none.
CREATE TABLE provider_call (
    seq                INTEGER PRIMARY KEY,
    owner_id           TEXT    NOT NULL,
    excerpt_id         TEXT    NOT NULL,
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

CREATE INDEX provider_call_by_excerpt ON provider_call (owner_id, excerpt_id, seq);
CREATE INDEX provider_call_by_time ON provider_call (owner_id, at_ticks);
