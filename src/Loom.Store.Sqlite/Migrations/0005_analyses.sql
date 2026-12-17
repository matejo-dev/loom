-- Schema version 5: the analysis record.

-- Every ok answer of the extraction, kept as evidence beside the excerpt it analysed: when, the prompt
-- version, the model the service reported, the typed result as JSON, and the steps same-source deduplication dropped,
-- each with the earlier proposed step it equals. Append-only. Excerpts analysed before have none.
CREATE TABLE analysis (
    seq            INTEGER PRIMARY KEY,
    owner_id       TEXT    NOT NULL,
    excerpt_id     TEXT    NOT NULL,
    at             TEXT    NOT NULL,
    prompt_version TEXT    NOT NULL,
    model          TEXT,
    result         TEXT    NOT NULL, -- JSON: the extraction result, in the extraction schema's names
    dropped        TEXT    NOT NULL, -- JSON array of {step, plan, repeats}
    FOREIGN KEY (owner_id, excerpt_id) REFERENCES excerpt (owner_id, id)
);

CREATE INDEX analysis_by_excerpt ON analysis (owner_id, excerpt_id, seq);
