<img src="assets/icons/loom-icon-128.png" alt="loom" width="96" align="right">

# loom

[![Test execution](https://github.com/matejo-dev/loom/actions/workflows/gate.yml/badge.svg)](https://github.com/matejo-dev/loom/actions/workflows/gate.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

**loom notices what you committed to and what was decided, where it happened, and asks you before it keeps it.**

Commitments get made in many places: a reply in a pull request, a line in a chat, a sentence in a meeting, a promise
to yourself in a Claude Code session. loom reads those places for you, on your machine, and proposes each commitment
or decision it finds as a candidate. You confirm, edit or reject it from Claude Code (through MCP), the web panel or
the Windows tray; what you confirm becomes a plan with steps, reminders and the words it came from. loom only reads:
it never posts, closes or changes anything in a shared system.

<img src="assets/panel.png" alt="The web panel, with commitments waiting for an answer" width="820">

It reads Claude Code and Codex sessions, pull requests, work items and issues on Azure DevOps and GitHub, Linear
issues, Teams chats, Slack channels, the Outlook calendar, meeting transcripts from Teams or Fireflies, and any text
you paste.

**What leaves your machine:** the daemon and its database are local, the model is not. The text loom reads, such as
session turns, review comments, chat messages and meeting transcripts, goes to the extraction provider you choose. The
calendar, Teams, Fireflies, Slack and the Linear connector are read through Claude Code, whichever provider that is. A
source you switch off, or never connect, is not read. Of your Claude Code and Codex sessions, loom reads [what is
written from its first start on](docs/sources.md#where-reading-starts). A line you write down yourself is saved
without calling a model, with two exceptions: a Linear issue it names is looked up through Claude Code when Linear is
read that way, and so is, in the calendar, the person of a meeting it waits on that is not among today's.

**Status:** a young personal project, used daily by its author. The daemon runs on Windows and Linux; the tray is
Windows only.

## Install

Each release comes with packages for Windows and Linux that need no .NET: follow [docs/install.md](docs/install.md).

To build loom from source instead:

1. Install the .NET 10 SDK, 10.0.204 or later (or a newer SDK with the ASP.NET Core 10 runtime), and Claude Code, logged
   in.
2. Set it up from the repository: `dotnet run --project src/Loom.Host -- setup --no-autostart --no-start`. It asks your
   name as it appears in your sources and a [provider for the extraction](docs/configuration.md#the-extractions-provider)
   (press Enter for `ClaudeSubscription`, which runs it on your Claude Code login and needs no key), and registers loom in
   Claude Code for your user.
3. Start the daemon: `dotnet run --project src/Loom.Host`.
4. Open the panel with `dotnet run --project src/Loom.Host -- open`.

Claude Code and Codex sessions are read from then on with nothing to set. The other sources wait for you to [connect
them](docs/install.md#connect-your-sources).

## Documentation

| | |
|---|---|
| [Installing](docs/install.md) | Install, connect your sources, where your data is, update, remove |
| [Using loom](docs/using.md) | The web panel, the Windows tray, writing something down, meetings, suggestions |
| [What loom reads](docs/sources.md) | For each source: what is read, from when, and what it costs. [Slack](docs/slack.md) has its own page |
| [Configuring](docs/configuration.md) | Every setting, the extraction providers, keys and tokens, folders |
| [Contributing](CONTRIBUTING.md) | How the code is laid out, built, tested and reviewed |
| [Decisions](docs/adr/README.md) | Why loom is built the way it is |

To report a vulnerability, read [SECURITY.md](SECURITY.md). loom is released under the [MIT License](LICENSE).