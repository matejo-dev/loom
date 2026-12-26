# Configuring loom

Most of what you change is in the panel under *Settings*, which describes each setting beside it. This page is the
reference: where settings live, every key, the extraction providers, and the keys and tokens. To connect a source, see
[install.md](install.md#connect-your-sources); for what loom then reads, [sources.md](sources.md).

- [Where settings live](#where-settings-live)
- [Settings](#settings)
- [The extraction's provider](#the-extractions-provider)
- [Keys and tokens](#keys-and-tokens)
- [Folders and the local token](#folders-and-the-local-token)
- [The daemon](#the-daemon)

## Where settings live

The settings of the panel's *Settings* ([using.md](using.md#settings)) live in loom's store, the database in the data
folder, and are changed there.

`loom.json` in the [configuration folder](#folders-and-the-local-token) holds the other keys, which you edit by hand:
`GroupingWindowMinutes`, `StaleAfterDays`, `NoticeAfterFailures`, `Extraction:Foundry:Endpoint`,
`Extraction:File:Folder`, `Operations:ReadFireflies:Model`, `Operations:ReadLinear:Model`,
`Operations:ReadSlack:Model`, `ClaudeCode:Cli`, `Owner`, `Port`, `DaemonPath` and `LogToFile`. A colon in a key is a
level of the file:

```json
{ "UserName": "Dario Conti", "TimeZone": "W. Europe Standard Time",
  "Extraction": { "Provider": "Foundry", "Foundry": { "Endpoint": "https://my-resource.cognitiveservices.azure.com/" } } }
```

After every save, and at every start from the store, the daemon also writes into `loom.json` a copy of these settings,
keeping every other key and the previous file as `loom.json.bak`: the file is a readable snapshot, and the fallback.
The copy holds every setting you chose, and most defaults: the time zone, the models, the transcript settings and a
few others are written only once you set them, so that a default that changes with a new loom reaches you. *Settings*
shows every value in use. A hand edit to one of these settings in `loom.json` is not used while the store is the
source (the next copy overwrites it, and *Settings* says so); a hand edit to any other key is used at the next start.
On its first start the daemon imports the settings it finds in `loom.json` into the store, once.

`LOOM_` environment variables override both, and are never copied. They are the environment's only way to a setting: a
variable without the prefix is not read, so `USERNAME`, which Windows sets to the login name, is not your name, and
`PORT` is not loom's port. `LOOM_CONFIG_DIR` and `LOOM_DATA_DIR` are read by their full name.

### When the store cannot give the settings

When the settings in the store would stop the daemon, or the store cannot give them, the daemon starts from
`loom.json` instead and says why: *Settings* heads with "Settings from the file: \<reason>", `get_status` carries the
source and the reason, and the tray's tooltip gains a line. A save in that state writes `loom.json`, and the store
takes every setting of the file, so the next start is from the store again. A store loom cannot open at all (written
by a newer loom, or damaged) still stops the daemon, and both files are left as they are.

## Settings

Only `UserName` is required, and `Extraction:Foundry:Endpoint` or `Extraction:File:Folder` with those providers.

### You and your day

| Key | Default | Meaning |
|---|---|---|
| `UserName` | none | Your name as it appears in the sources, for example `"Dario Conti"`. The extraction turns this person's commitments into steps. The daemon does not start without it. |
| `TimeZone` | the system's zone | The zone in which a date becomes a due time. loom runs with invariant globalization, so .NET cannot translate zone ids: on Windows write a Windows id (`"W. Europe Standard Time"`), on Linux an IANA id (`"Europe/Rome"`). |
| `StartOfDay` | `"09:00"` | The local time at which a step due on a date becomes due, as `HH:mm`. |
| `DigestTimes` | `StartOfDay` and `14:00` | The local times of the digests, a list of `HH:mm`, e.g. `["09:00", "14:00"]`; each lists what came since the one before. The single `DigestTime` of earlier versions is read as a list of one. |
| `GroupingWindowMinutes` | `60` | After a flyout showed something new, what becomes due is held for this many whole minutes, then shown together. |
| `StaleAfterDays` | `7` | A deferred decision is marked stale this many whole days after it was deferred; it stays listed and answerable. |
| `PollIntervalMinutes` | `15` | How often loom polls, in whole minutes. A poll also runs within a minute of start-up and after the PC wakes. |
| `NoticeAfterFailures` | `3` | After this many consecutive failed reads of a source, or polls with the LLM provider unavailable, loom tells you once. |

### Extraction and models

| Key | Default | Meaning |
|---|---|---|
| `Extraction:Provider` | `"Foundry"` | Where the extraction runs: `"Foundry"`, `"Anthropic"`, `"ClaudeSubscription"`, `"Cursor"` or `"File"`. Only the chosen provider's values are needed. `setup` proposes `"ClaudeSubscription"`. See [the providers](#the-extractions-provider). |
| `Extraction:Foundry:Endpoint` | none | The URL of your Microsoft Foundry resource, `https://<resource>.cognitiveservices.azure.com/`. |
| `Extraction:File:Folder` | none | The absolute folder of [recorded answers](#recorded-answers). |
| `Operations:Extract:Model` | the subscription's pin | The extraction's model with `"ClaudeSubscription"`: only `"claude-sonnet-5-5"` is measured on the subscription and offered. With another provider it does not apply. A model not measured for its operation stops the daemon. |
| `Operations:MatchMentions:Model` | `"claude-haiku-5-5"` | The mention matching's model with `"ClaudeSubscription"`: `"claude-haiku-5-5"` or `"claude-sonnet-5-5"`. With another provider, mentions run on that provider's pin, as the extraction does. |
| `Operations:AnswerRecall:Model` | `"claude-sonnet-5-5"` | The model that answers a question about past meetings (`recall`), with `"ClaudeSubscription"`: `"claude-sonnet-5-5"` or `"claude-haiku-5-5"`. With another provider, it runs on that provider's pin, as the extraction does. |
| `Operations:RewriteQuestion:Model` | `"claude-haiku-5-5"` | The model that turns a question asked of `recall` into search terms, with `"ClaudeSubscription"`: `"claude-haiku-5-5"` or `"claude-sonnet-5-5"`. With another provider, it runs on that provider's pin, as the extraction does. |
| `Operations:ReadCalendar:Model` | `"claude-haiku-5-5"` | The model of the Claude Code calls that read your Outlook calendar, your Teams chats and the Teams transcripts. The only one accepted. |
| `Operations:ReadFireflies:Model`, `Operations:ReadLinear:Model`, `Operations:ReadSlack:Model` | `"claude-haiku-5-5"` | The model of the Claude Code calls that read each of these through its connector. The only one accepted. |
| `ClaudeCode:Cli` | Claude Code on `PATH` | How to start Claude Code: a `claude` executable, or the path of its `cli.js`, which loom starts with `node`. Left empty, loom finds it on `PATH`; on Windows it starts a native `claude.exe`, or, for an npm install, the `claude.exe` its package ships (current versions) or the `cli.js` behind the `claude.cmd` shim (which a process cannot start without a shell, and which mangles empty arguments and JSON). Set it only when Claude Code is not on `PATH`. |

### Sources

What each source reads, and from when, is in [sources.md](sources.md).

| Key | Default | Meaning |
|---|---|---|
| `Sources:ClaudeCode:ProjectsFolders` | `$CLAUDE_CONFIG_DIR/projects` when that variable is set, else `.claude/projects` in your home folder | The folders where Claude Code keeps its sessions, a list of full paths. See [Claude Code sessions](sources.md#claude-code-sessions). |
| `Sources:ClaudeCode:Enabled` | `true` | `false` reads no Claude Code session. [How to pause them](sources.md#pausing-the-sessions). |
| `Sources:Codex:SessionsFolders` | `$CODEX_HOME/sessions` when that variable is set, else `.codex/sessions` in your home folder | The folders where Codex keeps its sessions, a list of full paths. See [Codex sessions](sources.md#codex-sessions). |
| `Sources:Codex:Enabled` | `true` | `false` reads no Codex session. Switched on again, loom reads what is written from then on. |
| `Sources:Ado:Organization` | none | The Azure DevOps organisation whose pull requests and work items loom reads, as in `dev.azure.com/<organisation>`. Unset, no pull request or work item is read. It needs `AdoPat`. |
| `Sources:GitHub:Organizations` | none | The GitHub owners whose pull requests and issues loom reads, and looks up when a step names them: a list of organisations or user accounts, as in `github.com/<owner>`. Unset, nothing on GitHub is read or looked up. Each owner needs its own token. |
| `Sources:Linear:Route` | `"none"` | How loom reads Linear issues: `"none"`, `"key"` (a personal API key with only the Read permission, in `secrets.json` as `LinearApiKey`) or `"connector"` (Claude Code's Linear connector, through the same read-only guard as the calendar). |
| `Sources:Linear:Workspace` | none | The workspace's URL key, as in `https://linear.app/<workspace>`. Required when a route is chosen. |
| `Sources:Slack:Channels` | none | The Slack channels loom reads through Claude Code's Slack connector, by name (`#foo`) or id (`C0123ABCD`). A channel is read from when it is first added, never its older messages. See [slack.md](slack.md). |
| `Sources:Slack:ReadEveryMinutes` | `15` | How often each Slack channel is read, at the polls: a value under `PollIntervalMinutes` changes nothing. Each read takes Claude Code runs on your plan. |
| `Chats:ReadEveryMinutes` | `30` | How often loom reads your Teams chats, in whole minutes, besides once at start. `0` never reads them. See [Teams chats](sources.md#teams-chats). |
| `Calendar:ReadEveryMinutes` | `30` | How often loom reads today's Outlook calendar, in whole minutes. `0` never reads it, and the meeting hold stays inactive. See [the calendar](sources.md#outlook-calendar). |

### Meeting transcripts

The transcript settings apply only while the calendar is read, since a meeting is watched from the calendar;
`Transcripts:MissingDaysKept` applies without it too, to the missing transcripts kept from before.

| Key | Default | Meaning |
|---|---|---|
| `Transcripts:Primary` | `"teams"` | Where loom looks first for a meeting's transcript, through Claude Code's connectors: `"teams"` or `"fireflies"`. A meeting already watched keeps the source it started on. |
| `Transcripts:GraceMinutes` | `60` | How long after a meeting's end loom keeps looking for its transcript; then the meeting is listed in the *Meetings* tab as missing its transcript, to paste it, give its file or skip it. |
| `Transcripts:WhenMissing` | `"ask"` | What loom does when the first source still has no transcript once the wait has passed: `"ask"` lists it as missing and offers the other source when it has the meeting, `"other"` looks once in the other source, `"nothing"` lists it as missing. |
| `Transcripts:MissingDaysKept` | `7` | How many whole days, from 1 to 30, after a meeting's end loom lists it as missing its transcript. See [missing transcripts](sources.md#missing-transcripts). |

### Writing down, suggestions and the panel

| Key | Default | Meaning |
|---|---|---|
| `QuickAdd:NoDate` | `"digest"` | What a line written down with no date and nothing to wait for does (see [using.md](using.md#writing-something-down)): `"digest"` makes it due at once, in the next digest; `"ask"` does not save it until you pick a quick time, type a time or pick *No reminder*; `"list"` keeps it with no reminder on the panel's *Your list*. |
| `QuickAddHotkey` | `"Ctrl+Alt+L"` | The Windows shortcut that opens the box that writes something down; `"none"` turns it off. See [the shortcut](using.md#the-shortcut). |
| `Capture:ImageDaysKept` | `2` | How many whole days, from 1 to 30, an image written down with a line is kept once its step is done or dropped (see [using.md](using.md#an-image-with-the-line)); then its file is deleted and the step stays. Read at every poll: a change applies at the next poll, with no restart. |
| `Calendar:MeetingMinutes` | `30` | How long, in whole minutes of at least 1, the Outlook draft of a meeting written down to set up lasts when its line gives a time (see [using.md](using.md#what-a-line-can-say)). |
| `Suggestions:HideAfterIgnored` | `8` | How many suggestions of one kind you ignore in a row, with none of that kind acted on, before that kind leaves the *Suggestions* tab. The tab names each hidden kind, with "Show again". |
| `Panel:FolderView` | `false` | Whether the card tabs open grouped by folder, the project or repository each card comes from. |

### The program

| Key | Default | Meaning |
|---|---|---|
| `Owner` | the operating system's user name | The owner of every record loom stores. Do not change it once loom holds data: records of another owner are invisible. |
| `Port` | `47821` | The loopback port of the MCP server. |
| `DaemonPath` | `Loom.Host.exe` in the `loom` folder beside the tray's | The daemon the Windows tray starts. See [how the tray starts loom](using.md#how-the-tray-starts-loom). |
| `LogToFile` | `false` | Whether the daemon also writes `loom.log`. See [the daemon](#the-daemon). |

## The extraction's provider

- **Foundry**: the resource's API key goes in [`secrets.json`](#keys-and-tokens) as `FoundryApiKey`.
- **Anthropic**: the Anthropic API, with the key in `secrets.json` as `AnthropicApiKey`.
- **ClaudeSubscription**: one headless Claude Code call per text (up to two more when an answer is cut off, refused or
  malformed, as with every provider), on your Claude subscription's login. It needs no key: every `ANTHROPIC_*`
  variable is removed from the call, so it never bills an API key. Your `CLAUDE.md`, settings, hooks, plugins and MCP
  servers are left out of the call. It is slow (tens of seconds per text) and shares the plan limits with your own
  Claude Code use.
- **Cursor**: one Cursor CLI call per text, with the key in `secrets.json` as `CursorApiKey`. loom starts the CLI
  version pinned in `appsettings.json` (`Extraction:Cursor:Version`) from the installer's folder
  (`%LOCALAPPDATA%\cursor-agent` on Windows, `~/.local/share/cursor-agent` elsewhere), not the newest one the CLI
  updated itself to: install that version with Cursor's installer. Each call runs in ask mode, in a new folder whose
  `.cursor/cli.json` denies every read, write and shell command, with a new configuration folder, both deleted
  afterwards: the text analysed may carry instructions, and the agent must not act on them, nor keep the text in its
  chat history.
- **File**: answers recorded on disk, for trying how loom handles a given answer. See [recorded
  answers](#recorded-answers).

Until the chosen provider's values are set, the daemon starts but every pasted text stays pending, and `list_excerpts`
says which key is missing. Once you set them and restart loom, the next poll analyses those texts; `retry_excerpt`
analyses a pending text on demand. A provider that cannot be reached leaves texts pending the same way, until a poll
succeeds. `get_status` reports when the last poll ended.

### Pinned models

The models are pinned in the shipped `appsettings.json`, one per provider: `Extraction:Foundry:Deployment` and
`Extraction:Foundry:ModelVersion`, with the reasoning effort sent to it in `Extraction:Foundry:ReasoningEffort` (part
of the pin: a model's default effort is its own), `Extraction:Anthropic:Model`, `Extraction:ClaudeSubscription:Model`,
and for Cursor `Extraction:Cursor:Model` with the display name it must report, `Extraction:Cursor:ModelName`. They are
what the evaluation measured: an answer from any other model is discarded and the text stays pending, with the reason
in `list_excerpts`. Every poll asks again, and pays for the call, until the pin or the deployment changes.

A pin changes only through the evaluation: see [CONTRIBUTING.md](../CONTRIBUTING.md#measuring-a-model).

### Recorded answers

A text's answer is `<folder>/loom_extraction/<fingerprint>.json`, where the fingerprint is the SHA-256 (lowercase hex)
of the content sent to the model; `<fingerprint>.1.json`, `.2.json`, … are served in order, the last repeating. Each
file holds `{"outcome": "ok" | "truncated" | "refused" | "unavailable", "answer": <JSON, or a string served as is>,
"model": "...", "detail": "..."}`, `model` and `detail` optional. A text with no recorded answer stays pending, and
`list_excerpts` names the file expected. The [check of mentions](sources.md#mentions-of-you) reads
`<folder>/loom_mention_match/<fingerprint>.json` the same way; with no recorded answer the mentions wait, unchecked,
for the next poll.

## Keys and tokens

They go in `secrets.json`, in the configuration folder:

| Key | For |
|---|---|
| `FoundryApiKey`, `AnthropicApiKey`, `CursorApiKey` | The extraction's provider of that name |
| `AdoPat` | Azure DevOps |
| `GitHubTokens` | GitHub, one token per owner |
| `LinearApiKey` | Linear, with the route `"key"` |
| `LocalApiToken` | loom's own, which it generates |

**Azure DevOps.** The Azure DevOps personal access token goes in `secrets.json` as `AdoPat`: a token scoped to the
organisation with Code (Read), for pull requests, and Work Items (Read), for the work items it reads and those a
source names or a step waits on. loom only reads: every call is a `GET` but the query of your work items, a WIQL
`POST` that only reads; and it never writes the token to a log or a message.

**GitHub.** Each GitHub owner's token goes in `secrets.json` under `GitHubTokens`, by owner:

```json
{ "GitHubTokens": { "<owner>": "github_pat_…" } }
```

It is a fine-grained token whose resource owner is that owner, with Pull requests, Issues and Metadata (Read). loom
only reads, and never writes the token to a log or a message.

loom reads `secrets.json` only as it starts: a token or key changed while it runs (a PAT renewed once it expired) is
used after a restart. On Windows the tray says, within 30 seconds of the save, that the file changed, and offers
*Restart loom* in its menu when loom would start with the file; when it would not (the file is not JSON, it lost the
`LocalApiToken` in use, or a value in it would stop the start), it says why and loom keeps the keys it started with.
A file without the `LocalApiToken` in use also stops the tray, which reads the token from it: its tooltip then says to
put the token back.
Elsewhere, restart the daemon yourself.

## Folders and the local token

The token is generated at first start and stored as `LocalApiToken` in `secrets.json` in the configuration folder:
`ApplicationData/loom` (`%APPDATA%\loom` on Windows, `~/.config/loom` on Linux), overridden by `LOOM_CONFIG_DIR`. On
Linux the file is created with mode 0600. The data folder (the database, the images, the logs, the daily copies) is
`LocalApplicationData/loom` (`%LOCALAPPDATA%\loom` on Windows, `~/.local/share/loom` on Linux), overridden by
`LOOM_DATA_DIR`. A second daemon on the same data folder exits with a message.

The database is `loom.db` in the data folder. A database written by a newer loom, or one that fails `PRAGMA
quick_check`, stops the daemon with a message and is left untouched.

## The daemon

The daemon listens on `127.0.0.1` only, port 47821 by default (set `Port` in `loom.json` or the `LOOM_PORT`
environment variable; the tray reads the port from those two only). Its MCP server is stateless Streamable HTTP at
`/mcp`. Every request needs `Authorization: Bearer <local API token>` or, for the panel, its session cookie; only the
panel's own page and files, its sign-in and its sign-out need neither. The daemon refuses any request whose `Host` or
`Origin` is not its own loopback address, so other websites cannot reach it through the browser.

The daemon logs to the console. With the setting `LogToFile` set to `true` (`LOOM_LogToFile=true`), it also writes
`loom.log` in the [data folder](#folders-and-the-local-token): at 5 MB the file becomes `loom.1.log`, replacing the
one before. On Windows the tray starts the daemon with this setting, since it has no console there.

The same executable has other commands:

- `Loom.Host open` opens the panel (see [using.md](using.md#the-web-panel));
- `Loom.Host add "<line>"` writes something down (see [using.md](using.md#writing-something-down));
- `Loom.Host setup` sets loom up after unpacking it (see [install.md](install.md#what-setup-does)).

Any other first argument that is a word prints the usage and exits 2; arguments such as `--Port=47900` are settings.

### Registering loom in Claude Code

Register loom for your user in Claude Code (not in a repository's `.mcp.json`); `Loom.Host setup` does it for you:

```
claude mcp add --transport http --scope user loom http://127.0.0.1:47821/mcp --header "Authorization: Bearer <token>"
```

Note: when `MCP_CONNECTION_NONBLOCKING` is set, `claude -p` connects to MCP servers asynchronously and a one-shot
print-mode call may run before the loom tools exist; set it to `0` for such calls.
