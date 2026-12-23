-- Schema version 30: the origin of an excerpt holds no credentials.

-- An origin was kept as the repository's configuration writes it, with the user name, password or token its URL may carry.
-- They go as the core takes them out of a new one (GitOrigin): over HTTP everything before the last @ of the host's part,
-- over any other scheme the password alone. The short form git@host:path has no scheme and no password.
-- rtrim(x, replace(x, c, '')) is x up to its last c: SQLite has no search from the end.
UPDATE excerpt
SET origin_remote = (
    WITH
        url (whole, start) AS (SELECT origin_remote, instr(origin_remote, '://') + 3),
        tail (whole, start, rest) AS (SELECT whole, start, replace(replace(substr(whole, start), '?', '/'), '#', '/') FROM url),
        host (whole, start, authority) AS (SELECT whole, start, substr(rest, 1, instr(rest || '/', '/') - 1) FROM tail),
        login (whole, start, user) AS (SELECT whole, start, rtrim(authority, replace(authority, '@', '')) FROM host)
    SELECT CASE
        WHEN user = '' THEN whole
        WHEN lower(ltrim(whole)) LIKE 'http%' THEN substr(whole, 1, start - 1) || substr(whole, start + length(user))
        WHEN instr(user, ':') > 0 THEN substr(whole, 1, start + instr(user, ':') - 2) || substr(whole, start + length(user) - 1)
        ELSE whole
    END
    FROM login)
WHERE instr(origin_remote, '://') > 0 AND instr(origin_remote, '@') > 0;
