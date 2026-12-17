-- Schema version 14: the flyout made readable.

-- The source in plain words, the last a read of its feed gave ("Azure DevOps pull request 1301"), so that a notice about
-- the source names it so while its reads fail. NULL until a read names it: every record stored before has none, and a
-- notice about it names it by its key until its feed reads it again.
ALTER TABLE source_record ADD COLUMN display_name TEXT;
