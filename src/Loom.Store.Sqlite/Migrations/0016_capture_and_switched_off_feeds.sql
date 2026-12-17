-- Schema version 16: writing something down in one line and the switch for Claude Code sessions.

-- A step written down with no reminder: pending with no trigger, never due, listed in the
-- panel's list. Every step stored before is prompted as usual.
ALTER TABLE step ADD COLUMN no_prompt INTEGER NOT NULL DEFAULT 0;

-- On a feed's own record, since when the daemon has run with the feed switched off; the feed's first
-- read once it is on again is its baseline, which clears it. Every feed stored before was on.
ALTER TABLE source_record ADD COLUMN switched_off_at TEXT;
