-- Schema version 18: the settings in the store.

-- One row per setting the user set, keyed as the configuration names it (Sources:Ado:Organization), its value as JSON
-- text: a text, a number, true or false, or a list of texts. A setting with no row takes its default. Keys are compared
-- ignoring case, as configuration keys are.
CREATE TABLE setting (
    owner_id   TEXT NOT NULL,
    key        TEXT NOT NULL COLLATE NOCASE,
    value      TEXT NOT NULL,
    changed_at TEXT NOT NULL,
    PRIMARY KEY (owner_id, key)
);

-- That the user's loom.json was imported into the settings, once: from which file and when. A store of an earlier version
-- has no row, so its first start on this version imports the file.
CREATE TABLE setting_import (
    owner_id    TEXT NOT NULL PRIMARY KEY,
    source      TEXT NOT NULL,
    imported_at TEXT NOT NULL
);
