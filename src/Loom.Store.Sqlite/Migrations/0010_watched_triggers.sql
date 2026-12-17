-- Schema version 10: watched PRs and work items.

-- A trigger on a PR or a work item its tracker watches (kind pr_completed or work_item_state): the PR or work item as its
-- tracker resolved it, in the shape a step reference keeps it; for a work item the state picked and its type's states;
-- the tracker's watermark, where its next read starts; and why the last read found it blocked. Every trigger stored
-- before is of another kind and keeps NULL in all five.
ALTER TABLE step_trigger ADD COLUMN reference TEXT; -- JSON: {tracker, kind, locator, display, title}
ALTER TABLE step_trigger ADD COLUMN state TEXT;
ALTER TABLE step_trigger ADD COLUMN states TEXT;    -- JSON array of state names, in the type's order
ALTER TABLE step_trigger ADD COLUMN watermark TEXT;
ALTER TABLE step_trigger ADD COLUMN blocked TEXT;
