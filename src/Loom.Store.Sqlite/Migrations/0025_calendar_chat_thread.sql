-- Schema version 25: Teams chats as a source.

-- The thread of an event's Teams meeting chat, 19:meeting_…@thread.v2, decoded from its join link by the calendar read, so
-- that a meeting's chat is named after the meeting. Only the thread is kept, never the link nor its passcode. The events
-- stored before have none until the next calendar read replaces them.
ALTER TABLE calendar_event ADD COLUMN chat_thread TEXT;
