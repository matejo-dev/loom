-- Schema version 29: a work item step is a reminder from the start.

-- One rule for the options of every decision stored, applied alike to the decision table and to the decisions an answer
-- keeps for its undo, so that an undo's compare-and-set still finds the rows as the answer left them:
--   - "I do it" (i_do_it), never available, is removed whatever the decision's disposition;
--   - in a decision still live (open, presented or deferred), a step's "you do it" becomes the reminder's options, in the
--     order of their grid: done, drop, the two quick snoozes, postpone;
--   - a decision answered or withdrawn keeps "you do it" as it was asked. No answer is changed.
-- The options written are {step, kind}: "available" is no longer read.

CREATE TEMP TABLE reminder_option (ordinal INTEGER NOT NULL, kind TEXT NOT NULL);
INSERT INTO reminder_option (ordinal, kind)
VALUES (0, 'done'), (1, 'drop'), (2, 'snooze_one_hour'), (3, 'snooze_until_start_of_day'), (4, 'postpone');

UPDATE decision
SET options = (
    SELECT json_group_array(json(o.option) ORDER BY o.position, o.ordinal)
    FROM (
        SELECT r.key AS position, 0 AS ordinal, r.value AS option
        FROM json_each(decision.options) AS r
        WHERE json_extract(r.value, '$.kind') NOT IN ('i_do_it', 'you_do_it')
           OR (json_extract(r.value, '$.kind') = 'you_do_it' AND decision.disposition NOT IN ('open', 'presented', 'deferred'))
        UNION ALL
        SELECT r.key, k.ordinal, json_object('step', json_extract(r.value, '$.step'), 'kind', k.kind)
        FROM json_each(decision.options) AS r
        JOIN reminder_option AS k
        WHERE json_extract(r.value, '$.kind') = 'you_do_it' AND decision.disposition IN ('open', 'presented', 'deferred')
    ) AS o
)
WHERE EXISTS (SELECT 1 FROM json_each(decision.options) AS r WHERE json_extract(r.value, '$.kind') IN ('i_do_it', 'you_do_it'));

-- The same rule on each side of an answer: every decision of the side has its options rewritten by its own disposition.
UPDATE answer
SET before = json_set(before, '$.decisions', json((
        SELECT json_group_array(json(json_set(d.value, '$.options', json((
            SELECT json_group_array(json(o.option) ORDER BY o.position, o.ordinal)
            FROM (
                SELECT r.key AS position, 0 AS ordinal, r.value AS option
                FROM json_each(d.value, '$.options') AS r
                WHERE json_extract(r.value, '$.kind') NOT IN ('i_do_it', 'you_do_it')
                   OR (json_extract(r.value, '$.kind') = 'you_do_it'
                       AND json_extract(d.value, '$.disposition') NOT IN ('open', 'presented', 'deferred'))
                UNION ALL
                SELECT r.key, k.ordinal, json_object('step', json_extract(r.value, '$.step'), 'kind', k.kind)
                FROM json_each(d.value, '$.options') AS r
                JOIN reminder_option AS k
                WHERE json_extract(r.value, '$.kind') = 'you_do_it'
                  AND json_extract(d.value, '$.disposition') IN ('open', 'presented', 'deferred')
            ) AS o
        )))) ORDER BY d.key)
        FROM json_each(answer.before, '$.decisions') AS d
    ))),
    after = json_set(after, '$.decisions', json((
        SELECT json_group_array(json(json_set(d.value, '$.options', json((
            SELECT json_group_array(json(o.option) ORDER BY o.position, o.ordinal)
            FROM (
                SELECT r.key AS position, 0 AS ordinal, r.value AS option
                FROM json_each(d.value, '$.options') AS r
                WHERE json_extract(r.value, '$.kind') NOT IN ('i_do_it', 'you_do_it')
                   OR (json_extract(r.value, '$.kind') = 'you_do_it'
                       AND json_extract(d.value, '$.disposition') NOT IN ('open', 'presented', 'deferred'))
                UNION ALL
                SELECT r.key, k.ordinal, json_object('step', json_extract(r.value, '$.step'), 'kind', k.kind)
                FROM json_each(d.value, '$.options') AS r
                JOIN reminder_option AS k
                WHERE json_extract(r.value, '$.kind') = 'you_do_it'
                  AND json_extract(d.value, '$.disposition') IN ('open', 'presented', 'deferred')
            ) AS o
        )))) ORDER BY d.key)
        FROM json_each(answer.after, '$.decisions') AS d
    )))
WHERE before LIKE '%_do_it"%' OR after LIKE '%_do_it"%';

DROP TABLE reminder_option;

-- The step's "you do it" mark goes: nothing reads it, as no step waits for "you do it" any more. The steps an answer
-- keeps still carry it, and it is ignored there.
ALTER TABLE step DROP COLUMN user_does_it;
