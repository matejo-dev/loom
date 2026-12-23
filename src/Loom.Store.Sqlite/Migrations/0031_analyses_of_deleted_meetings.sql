-- Schema version 31: a deleted meeting leaves no analysis.

-- Deleting a meeting emptied the text of its excerpt and left the extraction's answers about it, which quote what was said.
-- They now go with the meeting; those of the meetings deleted before go here.
DELETE FROM analysis
WHERE EXISTS (
    SELECT 1 FROM excerpt AS e
    WHERE e.owner_id = analysis.owner_id AND e.id = analysis.excerpt_id
      AND e.source_key LIKE 'meeting:%'
      AND NOT EXISTS (SELECT 1 FROM meeting AS m WHERE m.owner_id = e.owner_id AND 'meeting:' || m.id = e.source_key));
