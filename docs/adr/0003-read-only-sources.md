# 0003. Every source is read-only

Status: Accepted

## Context

loom reads places shared with other people: pull requests, work items, issues, chats, calendars, meeting transcripts.
Its texts go to a model, and a text can carry instructions. A tool that could write back could post, close or change
something on the user's behalf by mistake or by injection.

## Decision

loom never writes to a shared system. It proposes; the user acts.

- **APIs called directly** (Azure DevOps, GitHub, Linear by key) use tokens scoped to read, and loom only reads: every
  call is a `GET`, except queries that only read (a WIQL `POST`, a GraphQL query). Tokens are never logged.
- **Claude Code connectors** (Microsoft 365, Linear, transcript services) are called through one guard,
  `ReadOnlyConnector`: a headless `claude -p` call pinned to a model, with no built-in tool and no setting source. A
  first probe stops Claude Code at its init event, before any model turn, to see what the session offers; then each
  call allows only the named reads and denies everything else. A call whose session still offers anything else is
  stopped as not read-only.
- **Model providers that run an agent** cannot act: Claude Code runs with no tool at all, and the Cursor CLI in ask mode,
  in a new folder whose configuration denies every read, write and shell command, deleted afterwards.
- Meeting drafts are opened in the user's own Outlook for the user to send; loom sends nothing.

## Consequences

- loom cannot close the loop by itself: every action stays the user's.
- A connector whose tools change is refused until the guard sees only reads again.
- Each new source must show, in its contract tests, which calls it makes.
