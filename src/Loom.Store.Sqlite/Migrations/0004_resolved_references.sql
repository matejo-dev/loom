-- Schema version 4: session to PR.

-- A step's references become objects: the text the source gave and, when loom resolved it, the PR or work item it
-- names. References stored before were never resolved, so each keeps its text alone.
-- The proposed steps keep the references as the extraction gave them, which are still plain text.
UPDATE step SET refs = (SELECT json_group_array(json_object('text', value)) FROM json_each(step.refs));

-- Where an excerpt was written, as its feed reported it: the origin remote's URL and the branch.
-- Excerpts stored before have none.
ALTER TABLE excerpt ADD COLUMN origin_remote TEXT;
ALTER TABLE excerpt ADD COLUMN origin_branch TEXT;
