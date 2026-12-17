-- Schema version 27: Fireflies as the transcript watch's second source.

-- A watch keeps the thread of its meeting's Teams chat, 19:meeting_…@thread.v2, from the calendar read (Fireflies matches a
-- recording by it); the source it is trying (teams, fireflies); when it moved to the other source, NULL while it is on its
-- first, whose grace period runs from the meeting's end; and what the other source answered when asked whether it holds the
-- meeting (unknown, has_it, none). The watches stored before are on Teams, never moved, with no thread and no answer.
ALTER TABLE transcript_watch ADD COLUMN chat_thread TEXT;
ALTER TABLE transcript_watch ADD COLUMN source TEXT NOT NULL DEFAULT 'teams';
ALTER TABLE transcript_watch ADD COLUMN moved_at TEXT;
ALTER TABLE transcript_watch ADD COLUMN other_answer TEXT NOT NULL DEFAULT 'unknown';

-- meeting.origin takes 'fireflies' for a meeting read from Fireflies; the column is free text, so nothing changes here.
