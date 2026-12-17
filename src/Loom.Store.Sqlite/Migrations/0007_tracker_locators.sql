-- Schema version 7: several work trackers.

-- Every resolved reference of a step is rewritten from the Azure DevOps shape (organisation, project, repository, id) to
-- the tracker's: its tracker id, its kind, the tracker's locator, its display form and its title. Every resolution
-- stored so far came from Azure DevOps. The locator is the text the adapter writes: compact JSON, keys in the order
-- project, repository (a PR only), id. json_object returns JSON, which a second json_object would nest as an object;
-- "|| ''" makes it plain text, so the locator is stored as a string. A reference never resolved is left as it is.
-- Resolutions are stored nowhere else: proposed steps and analyses keep the references as text.
UPDATE step
SET refs = (
    SELECT json_group_array(
        CASE
            WHEN json_type(r.value, '$.resolved') = 'object' THEN json_object(
                'text', json_extract(r.value, '$.text'),
                'resolved', json_object(
                    'tracker', 'ado:' || json_extract(r.value, '$.resolved.organization'),
                    'kind', json_extract(r.value, '$.resolved.kind'),
                    'locator', CASE json_extract(r.value, '$.resolved.kind')
                        WHEN 'pull_request' THEN json_object(
                            'project', json_extract(r.value, '$.resolved.project'),
                            'repository', json_extract(r.value, '$.resolved.repository'),
                            'id', json_extract(r.value, '$.resolved.id')) || ''
                        ELSE json_object(
                            'project', json_extract(r.value, '$.resolved.project'),
                            'id', json_extract(r.value, '$.resolved.id')) || ''
                    END,
                    'display', CASE json_extract(r.value, '$.resolved.kind') WHEN 'pull_request' THEN 'PR ' ELSE 'work item ' END
                        || json_extract(r.value, '$.resolved.id'),
                    'title', json_extract(r.value, '$.resolved.title')))
            ELSE json(r.value)
        END)
    FROM json_each(step.refs) AS r)
WHERE EXISTS (SELECT 1 FROM json_each(step.refs) AS r WHERE json_type(r.value, '$.resolved') = 'object');
