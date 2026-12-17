-- Schema version 15: the flyout and the panel after the first days of answering.

-- The plan a candidate was merged into, set on the candidate that is rejected as merged.
-- Every plan stored before was merged into none.
ALTER TABLE plan ADD COLUMN merged_into TEXT;

CREATE INDEX plan_by_merged_into ON plan (owner_id, merged_into);

-- A reminder still asked about gets postpone, its options in the order of their grid:
-- done, drop, the two quick snoozes, postpone. A reminder's step is one offered
-- snooze_until_start_of_day; a work item step keeps its own options, in their order. Decisions answered or withdrawn keep
-- the options they were asked with. A step's options were written as {step, kind, available}, all available.
UPDATE decision
SET options = (
    SELECT json_group_array(json(o.option) ORDER BY o.step_ordinal, o.ordinal)
    FROM (
        SELECT s.key AS step_ordinal, k.ordinal AS ordinal,
               json_object('step', s.value, 'kind', k.kind, 'available', json('true')) AS option
        FROM json_each(decision.steps) AS s
        JOIN (SELECT 0 AS ordinal, 'done' AS kind
              UNION ALL SELECT 1, 'drop'
              UNION ALL SELECT 2, 'snooze_one_hour'
              UNION ALL SELECT 3, 'snooze_until_start_of_day'
              UNION ALL SELECT 4, 'postpone') AS k
        WHERE EXISTS (SELECT 1 FROM json_each(decision.options) AS r
                      WHERE json_extract(r.value, '$.step') = s.value
                        AND json_extract(r.value, '$.kind') = 'snooze_until_start_of_day')
        UNION ALL
        SELECT s.key, r.key, r.value
        FROM json_each(decision.steps) AS s
        JOIN json_each(decision.options) AS r ON json_extract(r.value, '$.step') = s.value
        WHERE NOT EXISTS (SELECT 1 FROM json_each(decision.options) AS t
                          WHERE json_extract(t.value, '$.step') = s.value
                            AND json_extract(t.value, '$.kind') = 'snooze_until_start_of_day')
    ) AS o
)
WHERE kind = 'steps_due' AND disposition IN ('open', 'presented', 'deferred');
