<img src="assets/icons/loom-icon-128.png" alt="loom" width="96" align="right">

# loom

[![Test execution](https://github.com/matejo-dev/loom/actions/workflows/gate.yml/badge.svg)](https://github.com/matejo-dev/loom/actions/workflows/gate.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

**loom notices what you committed to and what was decided, where it happened, and asks you before it keeps it.**

Commitments get made in many places: a reply in a pull request, a line in a chat, a sentence in a meeting, a promise to
yourself in a Claude Code session. loom reads those places for you, on your machine, and proposes each commitment or
decision it finds as a candidate. You confirm, edit or reject it from Claude Code (through MCP), the web panel or the
Windows tray; what you confirm becomes a plan with steps, reminders and the words it came from. loom only reads: it
never posts, closes or changes anything in a shared system.

**What leaves your machine:** the daemon and its database are local, the model is not. The text loom reads, such as
session turns, review comments, chat messages and meeting transcripts, goes to the extraction provider you choose. The
calendar, Teams, Fireflies and the Linear connector are read through Claude Code, whichever provider that is. A source
you switch off, or never connect, is not read. A line you write down yourself is saved without calling a model.

**Status:** a young personal project, used daily by its author. The daemon runs on Windows and Linux; the tray is
Windows only. Each release comes with packages that need no .NET: see
[docs/install.md](docs/install.md). The steps below build loom from source.

## Quick start

1. Install the .NET SDK pinned in `global.json`, and Claude Code, logged in.
2. Set it up from the repository: `dotnet run --project src/Loom.Host -- setup --no-autostart --no-start`. It asks your
   name as it appears in your sources and a provider for the extraction (press Enter for `ClaudeSubscription`, which
   runs it on your Claude Code login and needs no key; the other providers are listed under "Configuration" below), and
   registers loom in Claude Code for your user. See [docs/install.md](docs/install.md), under "What setup does".
3. Start the daemon: `dotnet run --project src/Loom.Host`.
4. Open the panel with `dotnet run --project src/Loom.Host -- open`. *Settings*, the button at the top of the panel, the
   tables below and [docs/install.md](docs/install.md), "Connect your sources", say which sources loom reads and how to
   connect the others: Azure DevOps, GitHub, Linear, the calendar, Teams chats and meeting transcripts.

The rest of this page is the reference. To contribute, read [CONTRIBUTING.md](CONTRIBUTING.md); to report a
vulnerability, [SECURITY.md](SECURITY.md). loom is released under the [MIT License](LICENSE).

## Overview

loom is a local daemon that watches the places where work gets decided (Claude Code and Codex sessions, pull requests and work items on Azure DevOps and GitHub, Linear issues, Teams chats, Slack channels, meeting transcripts, pasted text), proposes commitments and decisions as candidates, and lets the user confirm them through MCP, the web panel or the Windows tray. The main architecture decisions are recorded in `docs/adr/`. Every source is read-only: loom never writes to a shared system.

## Layout

```
src/    Loom.Core (domain, ports, no I/O)
        Loom.Store.Sqlite, Loom.Sources.*, Loom.Llm   adapters, each referencing Core (some also Loom.Cli)
        Loom.Llm.*                                    one project per LLM provider, referencing Loom.Llm and Core (some also Loom.Cli)
        Loom.Cli                                      running Claude Code and Cursor read-only; reading session files and git remotes
        Loom.Host                                     composition root (ASP.NET Core daemon, MCP server, web panel)
        Loom.Shell.Windows                            the Windows tray and flyout (net10.0-windows, Loom.Windows.slnx only)
tests/  Loom.Core.Tests        the core's rules, in memory
        Loom.Contracts.Tests   each adapter against recorded or fake services, and the store
        Loom.Scenarios.Tests   the daemon end to end, in memory
        Loom.Panel.Tests       the web panel in Chromium (Playwright)
        Loom.Eval              the evaluation console: extraction, mention matching and recall measured on the corpora
        Loom.Testing, Loom.CliDouble   shared helpers and a stand-in command-line program
docs/   install.md, releasing.md
        adr/ (architecture decision records)
```

An architecture test in `Loom.Core.Tests` fails on a forbidden project reference.

## Build and test

Requires the .NET SDK pinned in `global.json`.

```
dotnet build Loom.slnx
dotnet test --solution Loom.slnx
```

Tests run on Microsoft Testing Platform (selected in `global.json`), hence `--solution`.

On Windows, `Loom.Windows.slnx` is `Loom.slnx` plus the tray (`src/Loom.Shell.Windows`, net10.0-windows), which the Linux gate compiles but does not run:

```
dotnet build Loom.Windows.slnx
```

## Gate

Linux is the reference platform. The gate builds and tests, and compiles the Windows tray, inside the `mcr.microsoft.com/dotnet/sdk:10.0.403` container, on a copy of the repo:

```
pwsh scripts/gate.ps1      # Windows; starts Docker Desktop if needed
sh scripts/gate.sh         # inside a Linux container with the repo at /src
```

On GitHub, the workflow `.github/workflows/gate.yml` runs the same script in the same container on every pull request to `main` and every push to it, without the mutation run (`LOOM_GATE_MUTATION`) and the evaluation.

## Releases

The packages for Windows and Linux are built, checked and published by `.github/workflows/release.yml`, started by hand: see [docs/releasing.md](docs/releasing.md).

## Running the daemon and registering it in Claude Code

```
dotnet run --project src/Loom.Host
```

The daemon listens on `127.0.0.1` only, port 47821 by default (set `Port` in `loom.json` or the `LOOM_PORT` environment variable; the tray reads the port from those two only). Its MCP server is stateless Streamable HTTP at `/mcp`. Every request needs `Authorization: Bearer <local API token>`, and a request with a non-loopback `Origin` header is refused.

The daemon logs to the console. With the setting `LogToFile` set to `true` (`LOOM_LogToFile=true`), it also writes `loom.log` in the state folder (below): at 5 MB the file becomes `loom.1.log`, replacing the one before. On Windows the tray starts the daemon with this setting, since it has no console there.

The same executable opens the panel: `Loom.Host open` (see "The web panel"), and writes something down: `Loom.Host add "<line>"` (see "Writing something down"), and sets loom up after unpacking it: `Loom.Host setup` (see [docs/install.md](docs/install.md)). Any other first argument that is a word prints the usage and exits 2; arguments such as `--Port=47900` are settings, as before.

### Configuration

The settings of the panel's *Settings* (see "The web panel") live in loom's store, the database in the state folder, and are changed there. `loom.json` in the configuration folder (below) holds the other keys of the table: the folders' and the port's, `Owner`, `DaemonPath`, the provider's endpoint and the like, which you still edit by hand. After every save and at every start the daemon also writes into `loom.json` a complete copy of these settings, each with its value in use, defaults included (the time zone only when one is chosen), keeping every other key and the previous file as `loom.json.bak`: the file is a readable snapshot, and the fallback. A hand edit to one of these settings in `loom.json` is not used while the store is the source (the next copy overwrites it, and *Settings* says so); a hand edit to any other key is used at the next start, as before. `LOOM_` environment variables override both, as before, and are never copied. They are the environment's only way to a setting: a variable without the prefix is not read, so `USERNAME`, which Windows sets to the login name, is not your name, and `PORT` is not loom's port. `LOOM_CONFIG_DIR` and `LOOM_DATA_DIR` are read by their full name.

On the first start of this version the daemon imports the settings it finds in `loom.json` into the store, once. When the settings in the store would stop the daemon, or the store cannot give them, the daemon starts from `loom.json` instead and says why: the tab heads with "Settings from the file: <reason>", `get_status` carries the source and the reason, and the tray's tooltip gains a line. A save in that state writes `loom.json`, and the store takes every setting of the file, so the next start is from the store again. A store loom cannot open at all (written by a newer loom, or damaged) still stops the daemon, and both files are left as they are.

| Key | Required | Default | Meaning |
|---|---|---|---|
| `UserName` | yes | none | Your name as it appears in the sources, for example `"Dario Conti"`. The extraction turns this person's commitments into steps. The daemon does not start without it. |
| `Owner` | no | the operating system's user name | The owner of every record loom stores. Do not change it once loom holds data: records of another owner are invisible. |
| `TimeZone` | no | the system's zone | The zone in which a date becomes a due time. loom runs with invariant globalization, so .NET cannot translate zone ids: on Windows write a Windows id (`"W. Europe Standard Time"`), on Linux an IANA id (`"Europe/Rome"`). |
| `StartOfDay` | no | `"09:00"` | The local time at which a step due on a date becomes due, as `HH:mm`. |
| `Port` | no | `47821` | The loopback port of the MCP server. |
| `PollIntervalMinutes` | no | `15` | How often loom polls, in whole minutes. A poll also runs within a minute of start-up and after the PC wakes. |
| `GroupingWindowMinutes` | no | `60` | After a flyout showed something new, what becomes due is held for this many whole minutes, then shown together. |
| `DigestTimes` | no | `StartOfDay` and `14:00` | The local times of the digests, a list of `HH:mm`, e.g. `["09:00", "14:00"]`; each lists what came since the one before. The single `DigestTime` of earlier versions is read as a list of one. |
| `StaleAfterDays` | no | `7` | A deferred decision is marked stale this many whole days after it was deferred; it stays listed and answerable. |
| `NoticeAfterFailures` | no | `3` | After this many consecutive failed reads of a source, or polls with the LLM provider unavailable, loom tells you once. |
| `Extraction:Provider` | no | `"Foundry"` | Where the extraction runs: `"Foundry"`, `"Anthropic"`, `"ClaudeSubscription"`, `"Cursor"` or `"File"`. Only the chosen provider's values are needed. |
| `Extraction:Foundry:Endpoint` | for Foundry | none | The URL of your Microsoft Foundry resource, `https://<resource>.cognitiveservices.azure.com/`. |
| `Extraction:File:Folder` | for File | none | The absolute folder of recorded answers (below). |
| `Sources:ClaudeCode:ProjectsFolders` | no | `$CLAUDE_CONFIG_DIR/projects` when that variable is set, else `.claude/projects` in your home folder | The folders where Claude Code keeps its sessions, a list of full paths: Claude Code on Windows and Claude Code in WSL, for example, `["C:\\Users\\<user>\\.claude\\projects", "\\\\wsl.localhost\\Ubuntu\\home\\<user>\\.claude\\projects"]`. Every poll reads the sessions in each folder that have not been written for 2 minutes: only your messages and Claude's text replies, never tool calls, tool results, thinking or subagents, and never a session whose working folder lies under loom's data folder. Each folder is a feed of its own, `cc-sessions:<folder>`, with its own read positions, so the order of the list does not matter. A folder added to the list starts when it is first read: every session it holds then is marked read to its end, so its history never reaches the model; a folder removed and added again goes on from where it was, as after a restart. A folder that does not exist or cannot be reached (WSL not running) is listed in `get_status` under `failingSources`, and the other folders are read as usual. A folder listed twice is read once; folders must not overlap (one inside another, or one linked to another), since a session would be read twice. When a project folder moves, Claude Code copies its sessions into the new project's folder and leaves the old copies: loom reads each session from the copy written last, never the frozen ones, and finds in it where it stopped reading by the last record it read, so the move sends nothing old to the model (a copy that no longer holds that record is read from its end). |
| `Sources:ClaudeCode:Enabled` | no | `true` | `false` reads no Claude Code session, and loom notes that the sessions are switched off. Started again with them on, loom does not read in one go what was written to the sessions meanwhile: it marks every session read to its end, as on the first poll of a new database, and reads what comes after. Only switching off does this: a daemon stopped with the sessions on (the PC off over a weekend) reads, when it starts again, everything they got meanwhile. If you paused the sessions by pointing `ProjectsFolders` at an empty folder, do not point it back directly, or the whole backlog is read: set this key to `false`, restart the daemon, point the folder back, then set the key to `true` (or remove it) and restart. `false` switches every folder of the list. |
| `QuickAddHotkey` | no | `"Ctrl+Alt+L"` | The Windows shortcut that opens the box that writes something down (see "Writing something down"), read by the tray when it starts and again each time it starts the daemon, so that *Restart loom* in the panel applies it (`LOOM_QUICKADDHOTKEY`, else `QuickAddHotkey` in `loom.json`); `"none"`, in any case, turns the shortcut off, with no notice: modifiers among `Ctrl`, `Alt`, `Shift` and `Win`, then one key (a letter, a digit or `F1` to `F24`), joined by `+`, in any case, with at least one of `Ctrl`, `Alt` or `Win`. A shortcut the tray cannot read, or that Windows refuses because another program holds it, is not registered: the tray's tooltip says so, a balloon says it once, and the tray works without it. |
| `QuickAdd:NoDate` | no | `"digest"` | What a line written down with no date and nothing to wait for does (see "Writing something down"): `"digest"` makes it due at once, in the next digest; `"ask"` does not save it until you pick a quick time, type a time or pick *No reminder*; `"list"` keeps it with no reminder on the panel's *Your list*. |
| `Capture:ImageDaysKept` | no | `2` | How many whole days, from 1 to 30, an image written down with a line is kept once its step is done or dropped (see "Writing something down"); then its file is deleted and the step stays. Read at every poll: a change applies at the next poll, with no restart. |
| `Sources:Ado:Organization` | no | none | The Azure DevOps organisation whose pull requests and work items loom reads, as in `dev.azure.com/<organisation>`. Unset, no pull request or work item is read. Every poll reads the active pull requests of the organisation, in any project, that you created or on which you are a reviewer in person (not only through a group): their description and their comment threads, never system comments (votes, pushes) or deleted ones. It also reads the work items of the organisation, in any project and any state, that are assigned to you or that you created, and those a step of a confirmed plan, not yet done or dropped, names or waits on: their description and their comments, never deleted ones. It needs `AdoPat` in `secrets.json` (below); without it, `get_status` lists the pull request feed (`ado-prs`) and the work item feed (`ado-work-items`) under `failingSources` as not available, and the other sources are read as usual. |
| `Sources:GitHub:Organizations` | no | none | The GitHub owners whose pull requests loom reads, and whose pull requests and issues it looks up when a step names them: a list of organisations or user accounts, as in `github.com/<owner>`. Every poll reads the open pull requests of each owner that you created, whose review is requested of you in person (not only of a team), or that you have already reviewed: their description, review comments, conversation comments and review summaries, never comments by bots or approvals with no text. Each owner needs its own token in `secrets.json` as `GitHubTokens:<owner>` (below); without it, `get_status` lists that owner's pull request feed (`github-prs:<owner>`) under `failingSources` as not available, and the other sources are read as usual. Unset, nothing on GitHub is read or looked up. |
| `Calendar:ReadEveryMinutes` | no | `30` | How often loom reads today's Outlook calendar, in whole minutes, while a meeting of today is still to end, besides once at start-up; after the day's last meeting, the next read is at the next start of day (below). `0` never reads it, and the meeting hold stays inactive. |
| `Calendar:MeetingMinutes` | no | `30` | How long, in whole minutes of at least 1, the Outlook draft of a meeting written down to set up lasts when its line gives a time (see "Writing something down"). |
| `Operations:Extract:Model` | no | the subscription's pin | The extraction's model with `"ClaudeSubscription"`: only `"claude-sonnet-5-5"` is measured on the subscription and offered. With another provider it does not apply. A model not measured for its operation stops the daemon. |
| `Operations:MatchMentions:Model` | no | `"claude-haiku-5-5"` | The mention matching's model with `"ClaudeSubscription"`: `"claude-haiku-5-5"` or `"claude-sonnet-5-5"`. With another provider, mentions run on that provider's pin, as the extraction does. |
| `ClaudeCode:Cli` | no | Claude Code on `PATH` | How to start Claude Code: a `claude` executable, or the path of its `cli.js`, which loom starts with `node`. Left empty, loom finds it on `PATH`; on Windows it starts a native `claude.exe`, or, for an npm install, the `claude.exe` its package ships (current versions) or the `cli.js` behind the `claude.cmd` shim (which a process cannot start without a shell, and which mangles empty arguments and JSON). Set it only when Claude Code is not on `PATH`. |

```json
{ "UserName": "Dario Conti", "TimeZone": "W. Europe Standard Time",
  "Extraction": { "Provider": "Foundry", "Foundry": { "Endpoint": "https://my-resource.cognitiveservices.azure.com/" } } }
```

The providers:

- **Foundry**: the resource's API key goes in `secrets.json` (below) as `FoundryApiKey`.
- **Anthropic**: the Anthropic API, with the key in `secrets.json` as `AnthropicApiKey`.
- **ClaudeSubscription**: one headless Claude Code call per text, on your Claude subscription's login. It needs no key: every `ANTHROPIC_*` variable is removed from the call, so it never bills an API key. Your `CLAUDE.md`, settings, hooks, plugins and MCP servers are left out of the call. It is slow (tens of seconds per text) and shares the plan limits with your own Claude Code use.
- **Cursor**: one Cursor CLI call per text, with the key in `secrets.json` as `CursorApiKey`. loom starts the CLI version pinned in `appsettings.json` (`Extraction:Cursor:Version`) from the installer's folder (`%LOCALAPPDATA%\cursor-agent` on Windows, `~/.local/share/cursor-agent` elsewhere), not the newest one the CLI updated itself to: install that version with Cursor's installer. Each call runs in ask mode, in a new folder whose `.cursor/cli.json` denies every read, write and shell command, with a new configuration folder, both deleted afterwards: the text analysed may carry instructions, and the agent must not act on them, nor keep the text in its chat history.
- **File**: answers recorded on disk, for trying how loom handles a given answer. A text's answer is `<folder>/loom_extraction/<fingerprint>.json`, where the fingerprint is the SHA-256 (lowercase hex) of the content sent to the model; `<fingerprint>.1.json`, `.2.json`, … are served in order, the last repeating. Each file holds `{"outcome": "ok" | "truncated" | "refused" | "unavailable", "answer": <JSON, or a string served as is>, "model": "...", "detail": "..."}`, `model` and `detail` optional. A text with no recorded answer stays pending, and `list_excerpts` names the file expected. The check of mentions (below) reads `<folder>/loom_mention_match/<fingerprint>.json` the same way; with no recorded answer the mentions wait, unchecked, for the next poll.

The models are pinned in the shipped `appsettings.json`, one per provider: `Extraction:Foundry:Deployment` and `Extraction:Foundry:ModelVersion`, with the reasoning effort sent to it in `Extraction:Foundry:ReasoningEffort` (part of the pin: a model's default effort is its own), `Extraction:Anthropic:Model`, `Extraction:ClaudeSubscription:Model`, and for Cursor `Extraction:Cursor:Model` with the display name it must report, `Extraction:Cursor:ModelName`. They are what the evaluation measured: an answer from any other model is discarded and the text stays pending, with the reason in `list_excerpts`. Every poll asks again, and pays for the call, until the pin or the deployment changes. Change a pin only through the evaluation: `Loom.Eval` reads the pin from the same file, Foundry's reasoning effort included, and an answer from another model fails its run. `--models a,b` compares other deployments unpinned; with Foundry, `--reasoning-effort` sets the effort they are measured at. It measures one provider per run: `--provider Foundry` (default), `Anthropic`, `ClaudeSubscription` or `Cursor`, with the keys from `LOOM_FOUNDRY_KEY`, `LOOM_ANTHROPIC_KEY` and `LOOM_CURSOR_KEY` or, when unset, from the daemon's own `secrets.json` under the names above (`LOOM_CONFIG_DIR` applies), and `--claude-cli` naming Claude Code as `ClaudeCode:Cli` does. For the subscription mode the result file records the Claude Code version, which is recorded rather than pinned, since Claude Code updates itself.

Until the chosen provider's values are set, the daemon starts but every pasted text stays pending, and `list_excerpts` says which key is missing. The next poll after configuration analyses them; `retry_excerpt` analyses a pending text on demand. A provider that cannot be reached leaves texts pending the same way, until a poll succeeds. `get_status` reports when the last poll ended.

Reading starts from the daemon's first poll on a new database: the sessions that exist then are marked as read up to their end and never analysed, so nothing from before loom ran is sent to the model. What is written to them afterwards is read, and a session started afterwards is read from its start. To have loom look at an older session, paste the part that matters (`add_source_text`). A restart does not start over; a new or deleted database does. A Claude Code session is read again each time it grows. A step that matches one loom already proposed from the same session (same action, trigger, date, references and description, ignoring case, spacing and trailing punctuation) is not proposed again, whether you confirmed it, rejected it or have not answered yet, except a step that a new step waits on, which is proposed again so that the new step keeps its wait, marked as a possible duplicate of the step it repeats. A step that matches in everything but its description is proposed again, marked as a possible duplicate of the earlier step (`possibleDuplicateOf`: its description and plan): keep it, edit it or remove it. `get_status` counts how many such steps you were shown and how many you did not keep. A session whose new lines loom cannot read is listed in `get_status` under `failingSources`, with the reason, and is not skipped silently.

Pull requests start from the first poll the same way: the ones loom reads then are marked as read up to their current threads and description, and one it cannot read then is marked as read up to the time of that poll. Afterwards a thread is sent to the model when it changed (a new reply sends the whole thread, so that the model sees what the reply answers), and the description when it changed; a pull request with nothing new costs no model call. A pull request that starts being read later (a new one, or one you are added to as a reviewer) is read from its start. When a pull request is completed or abandoned, or you are removed from it, loom reads it once more for what was written at the end, then stops. A pull request loom cannot read is listed in `get_status` under `failingSources`, and the others are read as usual.

Work items start from the first poll the same way: the ones loom reads then are marked as read up to their current revision, description and latest change, and one a plan names that it cannot read then is marked as read up to the time of that poll. Afterwards a work item whose revision did not move costs nothing beyond the one read of the whole set; one whose revision moved has its comments read, and its description is sent to the model when it changed, its new comments with the comments before them that fit as context; a change of its state or of any other field costs no model call. A description or a comment in HTML is sent as plain text (lists as `- ` lines, links as their text); one in markdown as written. A work item that starts being read later (newly assigned to you, newly created, newly named by a confirmed plan) is read from its start. When it is assigned to someone else, or no plan names it any longer, loom reads it once more for what was written at the end, then stops, unless it comes back. A work item whose comments loom cannot read is listed in `get_status` under `failingSources`, and the others are read as usual.

A comment in one of those pull requests or work items that names you in person (on Azure DevOps a mention of you, on GitHub `@` and your login; not a group or team, not your name as plain text, not your own comments) is kept as a mention, whatever loom does with the rest of the thread, and costs nothing by itself. A condition of a confirmed step can be bound to mentions: `mentions: true` in a binding of `confirm_candidate` or in `bind_condition`, alone or with a date, a pull request or a work item, all of which must hold. At each poll, one model call checks every mention written after the step's source against every condition bound to mentions, each mention and condition together once. A mention that says the condition happened raises a flyout quoting it ("This looks like '<condition>' happened: '<quote>' (<author>, <pull request or work item>). Is it?"): yes counts the condition as met, as "it happened" does; no leaves the step waiting and that mention is never proposed again for that condition. The condition stays yours to assert: the "it happened?" in the digest still meets it by hand. `list_mentions` lists every mention kept, every check and every call made for them; a check the model answered badly leaves its mentions not analysed, counted by `get_status` as `mentionsNotAnalysed`, until `retry_mentions` checks them again.

The Azure DevOps personal access token goes in `secrets.json` as `AdoPat`: a token scoped to the organisation with Code (Read), for pull requests, and Work Items (Read), for the work items it reads and those a source names or a step waits on. loom only reads: every call is a `GET` but the query of your work items, a WIQL `POST` that only reads; and it never writes the token to a log or a message.

loom reads `secrets.json` only as it starts: a token or key changed while it runs (a PAT renewed once it expired) is used after a restart. On Windows the tray says, within 30 seconds of the save, that the file changed, and offers *Restart loom* in its menu when loom would start with the file; when it would not (the file is not JSON, it lost the `LocalApiToken` in use, or a value in it would stop the start), it says why and loom keeps the keys it started with. Elsewhere, restart the daemon yourself.

Each GitHub owner's token goes in `secrets.json` under `GitHubTokens`, by owner: `{ "GitHubTokens": { "<owner>": "github_pat_…" } }`, a fine-grained token whose resource owner is that owner, with Pull requests, Issues and Metadata (Read). loom only reads, and never writes the token to a log or a message.

References are resolved on the tracker they belong to. In a session whose repository is on GitHub, `#14`, `PR 12` and a PR named without a number ("the PR", the open PR of the session's branch) are that repository's; a GitHub URL of an issue or pull request, or `owner/repo#14`, is resolved wherever it is written. `PR 7101`, `work item 4512`, `!n` and `AB#n` name Azure DevOps, unless the GitHub repository the text was written in has a pull request or issue with that number. A reference two trackers could both mean, or one whose tracker cannot be reached, stays unresolved: edit it if it matters.

**The calendar.** loom reads your Outlook calendar through Claude Code's Microsoft 365 connector: one headless `claude -p` call on your subscription's login, pinned to Haiku (`Operations:ReadCalendar:Model` in `appsettings.json`), with no setting source, so your `CLAUDE.md`, settings and hooks stay out of it, and a short system prompt of loom's own, at start-up, then every `Calendar:ReadEveryMinutes` while a meeting of today is still to end, and after the day's last meeting not again until the next start of day, so nothing is read in the evening or at night. Each read covers today, from the start of the day so that a meeting under way counts, and replaces the one before. The call may use the connector's `outlook_calendar_search` and nothing else: every other server and tool Claude Code offers is denied, and a call that is still offered anything else is stopped before the model's first turn. loom keeps, per event, its id, subject, start and end, organizer and attendees (name and address), how it shows you (busy, tentative, out of office, free), whether it is all day or cancelled, and its Outlook link; **never its body summary nor its location, which hold the meeting's join link and passcode**. A result too large for the stream is read from the file Claude Code saves in its own projects folder and deleted in the same read. Each read is counted with the provider calls in `get_status`, as an API-equivalent cost.

The meeting hold: a flyout due inside an event shown as busy or tentative, not all day and not cancelled, waits for its end; every other event holds nothing. `get_status` says whether the hold is active (`meetingHoldActive`) and when the calendar was last read (`calendarReadAt`). Without the connector (Claude Code not signed in with the subscription, the connector removed by you or your admin), loom tells you once, the hold is inactive and the flyout says so, and loom only checks, at each read time and without asking the model, whether the connector is back. Other failures (a timeout, a plan limit) count as a source's do, and the last read keeps holding meanwhile.

The database is `loom.db` in the state folder. A database written by a newer loom, or one that fails `PRAGMA quick_check`, stops the daemon with a message and is left untouched.

### Token and folders

The token is generated at first start and stored as `LocalApiToken` in `secrets.json` in the configuration folder: `ApplicationData/loom` (`%APPDATA%\loom` on Windows, `~/.config/loom` on Linux), overridden by `LOOM_CONFIG_DIR`. On Linux the file is created with mode 0600. State (the instance lock, later the database) lives in `LocalApplicationData/loom`, overridden by `LOOM_DATA_DIR`. A second daemon on the same data folder exits with a message.

Register loom for your user in Claude Code (not in a repository's `.mcp.json`); `Loom.Host setup` does it for you:

```
claude mcp add --transport http --scope user loom http://127.0.0.1:47821/mcp --header "Authorization: Bearer <token>"
```

Note: when `MCP_CONNECTION_NONBLOCKING` is set, `claude -p` connects to MCP servers asynchronously and a one-shot print-mode call may run before the loom tools exist; set it to `0` for such calls.

## More sources

Each of these is set in the panel's *Settings*, which also describes each setting beside it, or by its key in `loom.json`.

| Key | Default | Meaning |
|---|---|---|
| `Sources:Codex:SessionsFolders` | Codex's own sessions folder | The folders where Codex keeps its sessions, a list of full paths. Only your typed text and Codex's replies are read; sessions started by `codex exec` or by Codex as a sub-agent are not analysed. A folder added is read from its start; one that cannot be reached is listed in `get_status` under `failingSources`, and the others are read. |
| `Sources:Codex:Enabled` | `true` | `false` reads no Codex session. Switched on again, loom reads what is written from then on. |
| `Sources:Linear:Route` | `"none"` | How loom reads Linear issues: `"none"`, `"key"` (a personal API key with only the Read permission, in `secrets.json` as `LinearApiKey`) or `"connector"` (Claude Code's Linear connector, through the same read-only guard as the calendar). |
| `Sources:Linear:Workspace` | none | The workspace's URL key, as in `https://linear.app/<workspace>`. Required when a route is chosen. |
| `Sources:Slack:Channels` | none | The Slack channels loom reads through Claude Code's Slack connector, by name (`#foo`) or id (`C0123ABCD`). Nothing else on Slack is read; a channel is read from when it is added, never its older messages. See [docs/slack.md](docs/slack.md). |
| `Sources:Slack:ReadEveryMinutes` | `15` | How often each Slack channel is read. Each read is a Claude Code run on your plan. |
| `Chats:ReadEveryMinutes` | `30` | How often loom reads your Teams chats through Claude Code's Microsoft 365 connector, besides once at start. Only the chats where you wrote since the last read are read: your own messages for steps, the others' around them only as context. What you seem to have agreed to in a chat comes as a suggestion, never as a step on its own. `0` never reads them. |
| `Transcripts:GraceMinutes` | `60` | How long after a meeting's end loom keeps looking for its transcript; then the meeting is listed in the *Meetings* tab as missing its transcript, to paste it, give its file or skip it. |
| `Transcripts:Primary` | `"teams"` | Where loom looks first for a meeting's transcript, through Claude Code's connectors: `"teams"` or `"fireflies"`. A meeting already watched keeps the source it started on. |
| `Transcripts:WhenMissing` | `"ask"` | What loom does when the first source still has no transcript once the wait has passed: `"ask"` lists it as missing and offers the other source when it has the meeting, `"other"` looks once in the other source, `"nothing"` lists it as missing. |
| `Transcripts:MissingDaysKept` | `7` | How many whole days, from 1 to 30, after a meeting's end loom lists it as missing its transcript; then it is skipped, as *Skip* does, and loom does not look for it again. Read at every poll: a change applies at the next poll, with no restart. The days count from the meeting's end, not from when the transcript went missing: with loom off for longer than the days set while it was still looking (a weekend, at `1`), the meeting is listed until the next poll only. |
| `Suggestions:HideAfterIgnored` | `8` | How many suggestions of one kind you ignore in a row, with none of that kind acted on, before that kind leaves the *Suggestions* tab. The tab names each hidden kind, with "Show again". |
| `Panel:FolderView` | `false` | Whether the card tabs open grouped by folder, the project or repository each card comes from. |

The transcript settings apply only while the calendar is read, since a meeting is watched from the calendar; `Transcripts:MissingDaysKept` applies without it too, to the missing transcripts kept from before.

**Meetings.** A meeting's transcript, read from Teams or Fireflies, pasted (`add_transcript`) or given as a file (`add_transcript_file`: `.vtt`, `.docx` or a PDF with a text layer, at most 10 MB), is kept as passages, and the decisions taken in it are recorded with the words that state them. Only its text is kept, never the file. The *Meetings* tab, `list_meetings` and `get_meeting` list them; `delete_meeting` deletes one with its passages; its text can still be in the copies of the database (see [docs/install.md](docs/install.md), "Where your data is"). The tab has two tabs of its own: *In memory*, with the search box and each meeting kept with its first three attendees and how many decisions it holds, whose texts a click opens; and *Missing*, with how many there are, each with its attendees, *Dismiss all*, which skips them all once confirmed, and the forms to paste a transcript or give its file. `search_meetings` finds passages by words, and `recall` answers a question about past meetings from the passages it finds, quoting them, or says that no meeting covers it.

**Suggestions.** Something you might want to track but did not commit to comes as a suggestion, in the *Suggestions* tab and `list_suggestions`: act on it by writing it down, or ignore it (`ignore_suggestion`).

## The Windows tray

`loom-tray` shows the loom icon in the notification area and the flyout: what the daemon says must be on screen, read from its tray API about every 30 seconds. It renders and forwards clicks; it decides nothing. It reads the daemon's port and local API token where the daemon keeps them (`LOOM_CONFIG_DIR` or `%APPDATA%\loom`, `LOOM_PORT` or `Port` in `loom.json`), so start it with the same `LOOM_` variables as the daemon, if any.

On Windows the tray owns the daemon. Publish the two side by side:

```
dotnet run --project src/Loom.Shell.Windows
dotnet publish src/Loom.Host -c Release -o %LOCALAPPDATA%\Programs\loom
dotnet publish src/Loom.Shell.Windows -c Release -o %LOCALAPPDATA%\Programs\loom-tray
```

When the daemon does not answer the tray's first read, the tray starts it with no window: the executable named by `DaemonPath` (`LOOM_DAEMONPATH`, else `DaemonPath` in `loom.json`, where `%LOCALAPPDATA%` and the like are expanded), by default `Loom.Host.exe` in the `loom` folder beside the tray's, which is the layout above. The daemon then writes its log to `loom.log` in the state folder (`%LOCALAPPDATA%\loom\loom.log`) instead of a console. Only the tray starts at login: remove any other start of the daemon at login (a shortcut in the Startup folder, a Run key of its own).

- One tray per Windows session; a second one exits at once.
- The flyout opens at the bottom right, above other windows, without taking the focus. It shows one card per decision, one at a time: the counter ("2 of 5"), the arrows or the left and right keys move between them. The grey line under a card's title says where it came from and when (hover over it to read it whole); "Details", when there is one, holds a mention's text or a notice's technical detail. On a card of one step, one click on an option answers it, and the card shows "✓ <option>" for a moment before the next card comes; on a card of several steps, choose one option per step (○ / ●), then the card's "Send", which sends that card only. "Later" or the window's X defers every card still in the window. An answer not taken shows the reason on its card: loom's stays until the decision leaves, the tray's "loom is not answering." goes at the next read the daemon answers.
- When the daemon does not answer, or refuses the token, the icon turns gray and its tooltip says why. The icon's menu has *Open the panel* (the panel in the default browser, already signed in), *Start loom* while the daemon does not answer, and *Quit loom*, which stops the daemon and closes the tray, without deferring what is on screen: it comes back when the tray starts again. A flyout stays on top while there is one; a double click on the icon brings it to the front, or opens the panel when no flyout is open. If the daemon stops as it starts, the tooltip says so and the reason is at the end of `loom.log`.
- The tray writes its own log, `tray.log`, beside `loom.log` in the state folder, and rolls it over to `tray.1.log` at about 1 MB: when it started and how long after Windows, whether loom answered, when it started loom and how that ended, a shortcut it could not take, and any error nothing else caught. A tray that did not start at login leaves no line for that morning.
- The tray does not register itself at login. To start it at login, add it to your Run key yourself: `reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v loom-tray /d "%LOCALAPPDATA%\Programs\loom-tray\loom-tray.exe"`.

- The digest, once a day at the start of day, also brings one card per candidate still waiting for an answer, after the digest's own decisions: its steps with what each waits for, and five buttons, "Confirm", "Already done", "Not a commitment", "Duplicate" and "Reject", each answering it in one click (with the same five-second "Undo"). A candidate left unanswered comes back in the next digest; editing its steps or binding its conditions is still done through MCP (`confirm_candidate`).

## The web panel

The daemon also serves the panel as a page, on every operating system. To open it signed in, use the tray's *Open the panel* on Windows, or run `Loom.Host open` on any system: it starts no daemon; it reads the port and the token as the daemon does, asks the daemon for a code good once and for 60 seconds, and opens the default browser on `/panel/login?code=…`, which sets the cookie and lands on the page. The token never appears in an address. When the daemon does not answer, it prints "loom is not running" and exits 1. You can also open `http://127.0.0.1:47821/` (or the port you set) yourself and paste the local API token (`LocalApiToken` in `secrets.json`) the first time. Either way the daemon answers with a cookie that keeps the page signed in for 30 days, until the token changes.

At the top of the page is the box that writes something down (below): `n` reaches it. Under it are eight tabs: *Now* (what the flyout would show), *Your list* (every step still waiting in your confirmed plans that has no card of its own, lines you wrote down and steps of extracted plans alike: steps with a time first, by that time, then those waiting on another step, a PR or a work item, then those with no reminder; each says when it reminds and where it comes from, and is closed there with *Done* or *Drop*), *Suggestions* (see "More sources"), *Waiting* (every candidate waiting, answered in one click as in the digest), *Deferred* (deferred and stale decisions, answerable there), *Answered* (every answer since the last digest, with *Undo*), *People* and *Meetings* (see "More sources"). *Settings* is a button at the top of the page, beside *Sign out*: it shows the settings in place of the tab you were on, and the button again, or any tab, closes them. *Now*, *Your list*, *Suggestions*, *Waiting* and *Deferred* show how many cards they hold. The page opens on the first of *Now*, *Your list*, *Waiting* and *Deferred* that holds something, and a later read never changes the tab: an answered card leaves its tab for *Answered*. While the page is open and notifications are allowed, it raises a browser notification when the flyout would show something; the notification only says that loom has something to look at, and a click on it opens *Now*. The daemon refuses any request whose `Host` or `Origin` is not its own loopback address, so other websites cannot reach it through the browser. The page, and the login by code, are tested end to end with Playwright in the gate (`tests/Loom.Panel.Tests`).

*Settings* lists what varies with you: your name, time zone, start of day, digest times, poll interval, the extraction provider (among those the evaluation measured, each shown with its pinned model and last measurement), the Azure DevOps organisation, the GitHub owners, the Claude Code sessions folder, whether Claude Code sessions are read, the quick-add shortcut and what a line with no date does. Each shows its value in use, where it comes from (the default, loom's store, `loom.json` when the daemon fell back to it, or the environment, which wins and is shown read-only) and when a change applies. *Save* checks every value as the daemon does when it starts and saves them in loom's store only if all pass, then writes `loom.json` as their copy (see "Configuration"), keeping the keys it does not know and the previous file as `loom.json.bak`; comments in `loom.json` are not kept. *Reset to default* beside a saved setting deletes what is saved for it, and its default applies. Secrets, pins and the other keys of the table above are not there: edit `loom.json` or `secrets.json` for them. Today every setting applies when loom restarts: *Restart loom* stops the daemon, and on Windows the tray starts it again within seconds (it does so only after a restart asked from the panel). On Linux nothing starts it again unless it runs under a service manager that restarts it, such as the systemd user unit `scripts/loom.service` (see [docs/install.md](docs/install.md)).

On Linux there is no tray: the panel and `loom open` are loom's surface there. Link the published executable as `loom` and install the launcher `scripts/loom.desktop`, which runs `loom open`:

```
ln -s <publish dir>/Loom.Host ~/.local/bin/loom
cp scripts/loom.desktop ~/.local/share/applications/
mkdir -p ~/.local/share/icons/hicolor/128x128/apps
cp assets/icons/loom-icon-128.png ~/.local/share/icons/hicolor/128x128/apps/loom.png
```

If your desktop does not have `~/.local/bin` on its `PATH`, write the link's full path in the launcher's `Exec=` line.

## Writing something down

One line, in Italian or English, is a private item of yours: it reminds like any step and never reaches a shared system. Before it is saved, loom shows under the line what it read, and saves exactly that; no model is called. It reads:

- **a time**: `oggi`/`today`, `domani`/`tomorrow`, `dopodomani`, a weekday (`lunedì`, `monday`, `next monday`: its next occurrence, never today), a date (`3/12`, `3 dicembre`, `3 december`, `december 3`, with a year or the next such date), a time (`alle 10`, `at 10`, `10:30`, `10.30`, `3pm`), `tra`/`fra`/`in` N `ore`, `giorni`, `settimane`, `mesi` / `hours`, `days`, `weeks`, `months`. A day with no time is at the start of day (now, for today once the day has started); a time with no day is today, or tomorrow when it has passed. Months count on the calendar: a month after 31 January is the last day of February. Only the first day and the first time of the line count.
- **a pull request or work item to wait for**: a clause opened by `quando`, `dopo che`, `appena`, `when`, `once` or `after` that is exactly a pull request or work item named by number and a completion word (`quando la PR 7101 è mergiata`, `once work item 4512 is closed`) waits for it, looked up as any reference (above); not found, or not looked up, it stays a condition.
- **a condition**: any other clause opened by those words (or `dopo`, `non appena`), up to a comma, a semicolon, a full stop or the end of the line, is asked about in the digest ("Did it happen?"), never guessed. A time typed beside a condition, or beside a pull request or work item to wait for, is not used unless you pick a quick time, which then goes with it.
- **references**: every pull request or work item named by number, shown as a link once looked up.
- **a meeting to set up**: `fissare`, `mettere`, `organizzare`, `prenotare`, `set up`, `schedule` or `book`, an article or none, `riunione`, `call`, `meeting` or `sync`, then `con`/`with` and one person (`fissare una call con Sara sul budget giovedì alle 10`). The step is a meeting to prepare: the preview, its card and its row in *Your list* carry *Open the draft*, a meeting draft in Outlook on the web with the rest of the line as its subject (else "Meeting with <name>"), the day and time the line gives (lasting `Calendar:MeetingMinutes`), the person's address when the name is an alias in *People*, and the line as its body. That day and time are the meeting's: the line reminds as one with no date, or at the quick time you pick. loom looks for no free slot and sends nothing; you send the invite from Outlook, then answer *Sent*, which marks the step done. Extracted `prepare_meeting` steps whose person is in *People* get the draft too.

The line itself, as typed, is the step's description. A line with no date and nothing to wait for does what `QuickAdd:NoDate` says (above). The quick times are *This afternoon* (today at 14:00, until 14:00), *Tomorrow*, *Monday* and *In a week*, at the start of day; one picked replaces the time typed.

Where:

- **The panel**: the box at the top of the page; `n` reaches it. The reading shows as you type; Enter saves, Esc clears. After saving, "✓ Saved: …" with *Undo* for five seconds: *Undo* drops the step just made, so nothing is lost and nothing is deleted.
- **The terminal**: `Loom.Host add "<line>"` (`loom add` on Linux) writes the line down through the running daemon and prints `Saved:` and the reading; `--preview` only prints the reading. Like `open`, it starts no daemon: when the daemon does not answer it prints "loom is not running" and exits 1; a line loom refuses prints the reason and exits 1; no line prints the usage and exits 2.
- **Claude Code**: the MCP tool `capture`, with the line and optionally a quick time (`this_afternoon`, `tomorrow`, `monday`, `in_a_week`) or `noReminder`.

**An image with the line.** In the panel's box and the tray's, `Ctrl+V` of an image (a region you cut with the Snipping Tool, `Win+Shift+S`; loom takes no screenshot itself) keeps it with the line: a thumbnail beside the reading, with an X that removes it; a second paste replaces the first, and a paste that holds text is pasted into the line as text. Enter saves the line and its image together, or neither: a line is needed, and only a PNG or a JPEG of at most 10 MB is kept, recognised by its bytes. The image is a thumbnail on the step's card; the panel opens it whole in a new tab, the tray in a small window that Esc closes. It is a file `images/<id>.png` (or `.jpg`) beside the database, read by no model and sent nowhere; `get_plan` lists it without its bytes, and the copy of the database taken before a migration does not include it. Its file is deleted `Capture:ImageDaysKept` days (2 by default) after the step is done or dropped, with an `image_deleted` event in the plan's history. MCP's `capture` and `loom add` take no image.
