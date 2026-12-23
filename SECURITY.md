# Security policy

## What this software is

loom is a local daemon that reads places where other people write: pull requests, work items, issues, chats, calendars
and meeting transcripts. It sends their text to a model, keeps that text and what it extracts from it in a SQLite file
in the user's profile, and serves it on a loopback port to MCP clients, a web panel and the Windows tray. Two promises
shape its security:

- **Only the local user reaches the daemon.** It listens on `127.0.0.1` only. Every request must name the daemon's own
  loopback host and, when it carries an `Origin`, come from a loopback origin; then it must present the local API
  token, or the panel's session cookie, which is signed with that token. Only the panel's own page and files, its
  sign-in (which takes the token or a one-time code) and its sign-out ask for neither. See
  `src/Loom.Host/HostAndOriginMiddleware.cs`, `src/Loom.Host/LocalAccessMiddleware.cs` and
  `src/Loom.Host/PanelSession.cs`.
- **loom never writes to a shared system.** It proposes; the user acts. See
  [docs/adr/0003-read-only-sources.md](docs/adr/0003-read-only-sources.md) for how each kind of source is kept read-only.

## Supported versions

Security fixes go to the `main` branch and to the next release; earlier releases are not patched. Please check that the
problem is still there on the latest `main` or the latest release before reporting it.

## Reporting a vulnerability

Please report privately through GitHub's private vulnerability reporting: open the repository's **Security** tab and
choose **Report a vulnerability** (<https://github.com/matejo-dev/loom/security/advisories/new>). Do not open a public
issue or pull request for a suspected vulnerability.

Include the version or the commit you ran, the operating system, the surface involved (MCP, panel, tray, command line),
the extraction provider, and steps to reproduce. Do not include other people's messages, transcripts or work items: invent a text that
shows the problem instead. This is a small open-source project maintained on a best-effort basis: there is no
response-time guarantee, but reports are read and taken seriously.

## What counts as a vulnerability

- A request that reaches any route of the daemon (MCP, panel, tray) without the local API token or a valid panel
  session, other than the panel's page, files, sign-in and sign-out, or that reaches any route from outside the
  machine.
- A web page in the user's browser that can read from or act on the daemon: through DNS rebinding, a cross-site
  request, or a script injected into the panel or the tray by the content of a source (a title, a chat message, a
  transcript).
- loom writing to a shared system: any call to Azure DevOps, GitHub or Linear that is not a read; a Claude Code
  connector call whose session can do more than the reads it names; a model provider run that can use a tool, read or
  write a file, or run a command.
- Text in a source making loom do anything other than propose candidates: act, call a tool, read a local file, or send
  data somewhere the user did not configure.
- The local API token, a provider key or a source's token ending up in a log, an MCP result, a panel page or the
  store.

## What does not count

- Anyone who can act as the user's operating-system account. They can read `secrets.json` and the store, and that is
  outside what loom can protect.
- A text that steers what the model proposes, as long as the result stays a candidate that the user must confirm. That
  is a quality problem, and an issue is welcome; it becomes a vulnerability only when it makes loom act.
- Vulnerabilities in third-party software that loom starts or links (Claude Code, the Cursor CLI, the MCP SDK, the .NET
  runtime) that loom does not make worse. Please report those upstream, and tell us if loom's use of them makes them
  exploitable in a way they otherwise would not be.
