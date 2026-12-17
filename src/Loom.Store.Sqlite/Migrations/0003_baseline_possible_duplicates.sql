-- Schema version 3: the baseline of a feed and possible duplicates.

-- On a feed's own record, when its baseline was committed: the store's first poll of the feed.
-- A feed that has neither this nor a watermark on one of its sources is asked for a baseline instead of a poll. Stores
-- of version 2 that read sessions already hold watermarks, so they are not baselined again.
ALTER TABLE source_record ADD COLUMN baselined_at TEXT;

-- The description as the source proposed it, compared since this version, and the earlier proposed step a
-- step was marked as a possible duplicate of, which the noise counts read.
ALTER TABLE proposed_step ADD COLUMN description TEXT NOT NULL DEFAULT '';
ALTER TABLE proposed_step ADD COLUMN possible_duplicate_of TEXT; -- step_id of the earlier proposed step

-- Version 2 did not keep the description as proposed. The nearest left is the step's own description, which the user
-- may have edited; a step the user removed has none, and keeps the empty one, so a new step alike to it is marked,
-- never dropped.
UPDATE proposed_step
SET description = (SELECT s.description FROM step s WHERE s.owner_id = proposed_step.owner_id AND s.id = proposed_step.step_id)
WHERE EXISTS (SELECT 1 FROM step s WHERE s.owner_id = proposed_step.owner_id AND s.id = proposed_step.step_id);

-- The mark as the user sees it on the step: the earlier step's plan, id and description as proposed.
ALTER TABLE step ADD COLUMN duplicate_of_plan TEXT;
ALTER TABLE step ADD COLUMN duplicate_of_step TEXT;
ALTER TABLE step ADD COLUMN duplicate_of_description TEXT;
