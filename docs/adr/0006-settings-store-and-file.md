# 0006. Settings in the store, `loom.json` as their copy and fallback

Status: Accepted

## Context

Settings started as a hand-edited `loom.json`. A panel that edits them needs one source of truth that it can validate
and save atomically, but a user must still be able to read the settings, and loom must still start when the store
cannot give them.

## Decision

- The settings of the panel's *Settings* tab live in the store. *Save* checks every value as the daemon does when it
  starts, and saves only if all pass.
- After every save and every start, the daemon writes into `loom.json` a complete copy of those settings, keeping every
  other key and the previous file as `loom.json.bak`.
- When the store's settings would stop the daemon, or the store cannot give them, the daemon starts from `loom.json`
  instead and says so in the panel, in `get_status` and in the tray.
- `LOOM_` environment variables override both and are never copied. They are the only environment variables read as
  settings: the host's default source of every unprefixed variable is taken out, since a variable named like a setting
  (`USERNAME` on Windows, `PORT`) would otherwise set it unseen (#4).
- Secrets (tokens, keys) live only in `secrets.json`, read once at start; on Linux it is created with mode 0600.

## Consequences

- A hand edit of a tab setting in `loom.json` is overwritten while the store is the source; the tab says so.
- Comments in `loom.json` are not kept.
- A changed secret applies after a restart; on Windows the tray notices the change and offers it.
