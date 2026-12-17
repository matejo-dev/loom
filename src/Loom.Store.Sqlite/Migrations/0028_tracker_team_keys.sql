-- The last team keys read for each tracker.
CREATE TABLE tracker_team_keys (
    owner_id TEXT NOT NULL,
    tracker TEXT NOT NULL,
    keys_json TEXT NOT NULL,
    read_at TEXT NOT NULL,
    PRIMARY KEY (owner_id, tracker)
);
