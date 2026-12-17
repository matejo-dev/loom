# 0004. One SQLite file per user, every row scoped to its owner

Status: Accepted

## Context

loom runs on one machine for one person, but must keep plans, decisions and read positions for weeks, survive
crashes and upgrades, and never mix records of different owners (tests run several owners in one store).

## Decision

The store is one SQLite file, `loom.db`, in the state folder, in WAL mode, with hand-written SQL.

- **Migrations** are numbered SQL files applied in order on `PRAGMA user_version`, forward only. Before each one the
  file is copied next to itself (`loom.db.v<n>.bak`).
- **A file written by a newer loom**, or failing `PRAGMA quick_check`, stops the daemon with a message and is left
  untouched.
- **Every table has `owner_id`.** Every command goes through one gate that binds the owner as `@owner` and refuses
  SQL that does not mention it. Isolation property tests check that one owner never sees another's rows.
- **Every change of a command happens in one transaction**: a command either applies entirely or not at all.
- Images written down with a line are files beside the database, deleted some days after their step closes.

## Consequences

- No server to install or run; a backup is a file copy.
- No downgrade: an older loom refuses a newer file.
- The SQL is explicit and reviewed with the schema, at the cost of writing it by hand.
