# 0001. A local daemon owns everything; MCP, panel, tray and CLI are thin surfaces

Status: Accepted

## Context

loom watches several sources on a schedule, keeps plans and decisions over days, and must reach the user where they
already are: inside Claude Code, in a browser, in the Windows notification area and in a terminal. Each of these
surfaces could hold logic of its own, but then the same rule (what is due, what a click answers) would exist in
several places and drift.

## Decision

One process, the daemon (`Loom.Host`, ASP.NET Core), owns the store, the polling loop and every rule. Everything else
is a client of it:

- **MCP**: a stateless Streamable HTTP server at `/mcp`, for Claude Code.
- **The web panel**: a page the daemon serves, with its own API.
- **The Windows tray** (`Loom.Shell.Windows`): reads what must be on screen from the daemon's tray API about every
  30 seconds, renders it and forwards clicks. It decides nothing. On Windows it also starts the daemon.
- **The CLI verbs** (`open`, `add`, given to the daemon's executable, `Loom.Host`, or `loom` where it is linked): start
  no daemon; they call the running one.

The daemon listens on `127.0.0.1` only. Every request needs the local API token (a bearer header, or a cookie the
panel gets from a one-time code), except the panel's own files, its sign-in and its sign-out; and a request whose `Host` or `Origin` is not the daemon's own loopback address is
refused, so that other websites cannot reach it through the browser.

## Consequences

- A rule is written and tested once, in the core; scenario tests drive the daemon in memory through the same entry
  points the surfaces use.
- The tray and panel are simple, but useless without the daemon: when it does not answer, they say so.
- One daemon per data folder: a second one exits (instance lock).
- Linux has no tray; the panel and the `open` verb are loom's surface there.
