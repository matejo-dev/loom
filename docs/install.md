# Installing loom

loom comes as one package per system, for x64 only. The package contains .NET: you install nothing else to start it.
Everything goes into your own user folders, with no administrator rights.

You need:

- **Windows**: Windows 11.
- **Linux**: a distribution with glibc 2.34 or newer (Ubuntu 22.04, Debian 12), OpenSSL and the CA certificates, which a
  desktop installation already has; on a minimal one, `apt install libssl3 ca-certificates` or its equivalent. Alpine
  and other musl distributions are not supported.
- **A provider for the extraction**: Claude Code, installed and logged in, for `ClaudeSubscription`, as below, or one of
  the others in [configuration.md](configuration.md#the-extractions-provider).

Download the package for your system and `SHA256SUMS` from the
[Releases page](https://github.com/matejo-dev/loom/releases), into the same folder. The commands below are for version
0.3.2: write yours instead.

The checksum below shows that the download is whole. To check also that the package was built by this repository's
release workflow, and not changed since, use the GitHub CLI: `gh attestation verify loom-0.3.2-linux-x64.tar.gz --repo
matejo-dev/loom` (or the `.zip` on Windows) must succeed.

## Windows

Run these in PowerShell, in the folder of the download.

1. Check the download. This must print `True`:

   ```powershell
   (Get-FileHash .\loom-0.3.2-win-x64.zip).Hash -eq (Select-String 'win-x64' .\SHA256SUMS).Line.Split(' ')[0]
   ```

2. Unpack it. It makes two folders, `loom` (the daemon) and `loom-tray` (the icon in the notification area), which must
   stay side by side:

   ```powershell
   Expand-Archive .\loom-0.3.2-win-x64.zip "$env:LOCALAPPDATA\Programs"
   ```

3. Set it up:

   ```powershell
   & "$env:LOCALAPPDATA\Programs\loom\Loom.Host.exe" setup
   ```

**The programs are not signed.** At the first start Windows may say "Windows protected your PC": once the checksum
matches, choose *More info*, then *Run anyway*. Where Smart App Control is on, Windows can block them with no such
choice, and loom can then only be built from source.

## Linux

1. Check the download. This must print `OK`:

   ```sh
   sha256sum --ignore-missing -c SHA256SUMS
   ```

2. Unpack it:

   ```sh
   mkdir -p ~/.local/lib
   tar -xzf loom-0.3.2-linux-x64.tar.gz -C ~/.local/lib
   ```

3. Set it up:

   ```sh
   ~/.local/lib/loom/Loom.Host setup
   ```

   After it, the program is `loom`: if the terminal does not find it, add `~/.local/bin` to your `PATH`.

## What setup does

`setup` asks your name, as it appears in your sources, and the extraction provider (press Enter for your Claude
subscription, which needs Claude Code installed and logged in; the others need a key, see
[configuration.md](configuration.md#the-extractions-provider)). Then it:

- on the first setup, makes loom start when you log in: on Windows the tray, in your `Run` key; on Linux the link
  `~/.local/bin/loom`, the systemd user service `loom` and the entry among your applications. A later run, an update
  included, leaves that as you have it: if you turned it off, it stays off. On Linux it still points the link and an
  installed service at the new program, without enabling or disabling the service;
- registers loom in Claude Code for your user (`claude mcp add --scope user`), with the token of `secrets.json`, which
  it never prints;
- starts loom and opens the panel.

Each step prints one line saying what it did, skipped or could not do; the exit code is 1 only when a step could not do
its work. Without systemd or without Claude Code, setup says so and goes on: run `loom` in a terminal, or register loom
later by running setup again. Running it again is safe: it asks only for what is missing, and leaves the settings of a
loom that is running to the panel's *Settings*, the button at the top.

Without a terminal to ask in, pass what it would ask: `setup --name "Dario Conti" --provider ClaudeSubscription`.
`--autostart` makes loom start when you log in on a later run too. `--no-autostart`, `--no-claude` and `--no-start`
leave their step out.

On Linux the service finds Claude Code in `~/.local/bin`, `/usr/local/bin` or `/usr/bin`. If `command -v claude` names
another folder, run `systemctl --user edit loom`, add these two lines with that folder in front, and restart the
service:

```ini
[Service]
Environment=PATH=/path/to/folder:%h/.local/bin:/usr/local/bin:/usr/bin:/bin
```

loom's log is `journalctl --user -u loom` on Linux, `loom.log` in the data folder on Windows.

## Connect your sources

Claude Code and Codex sessions are read with nothing to set; every other source needs something from you. Settings go in
*Settings*, the button at the top of the panel. Keys and tokens go in `secrets.json` in the settings folder (see "Where your data is"),
which loom reads only when it starts: after a change, restart loom (on Windows, *Restart loom* in the tray's menu).

| Source | What loom reads | What you need | Where you set it |
|---|---|---|---|
| Claude Code sessions | Your messages and Claude's text replies | Nothing | *Settings*: `Sources:ClaudeCode:Enabled`, `Sources:ClaudeCode:ProjectsFolders` (for Claude Code in WSL, for example) |
| Codex sessions | Your typed text and Codex's replies | Nothing | *Settings*: `Sources:Codex:Enabled`, `Sources:Codex:SessionsFolders` |
| Azure DevOps | Pull requests you created or review, and work items assigned to you or created by you | A personal access token for the organisation with Code (Read) and Work Items (Read) | *Settings*: the organisation (`Sources:Ado:Organization`). `secrets.json`: `AdoPat` |
| GitHub | Pull requests you created, review or were asked to review; open issues assigned to you or created by you; issues and pull requests that a step names | One fine-grained token per owner (organisation or user), resource owner that owner, with Pull requests, Issues and Metadata (Read) | *Settings*: the owners (`Sources:GitHub:Organizations`). `secrets.json`: `"GitHubTokens": { "<owner>": "github_pat_..." }` |
| Linear, with a key | Issues assigned to you or created by you, and those a plan names | A personal API key with only the Read permission | *Settings*: Linear route `key`, Linear workspace. `secrets.json`: `LinearApiKey` |
| Linear, with the connector | The same issues | The Linear connector in Claude Code (below) | *Settings*: Linear route `connector`, Linear workspace |
| Outlook calendar | Today's events, to hold flyouts during your meetings and to watch each meeting for its transcript | The Microsoft 365 connector in Claude Code (below) | *Settings*: `Calendar:ReadEveryMinutes` (`30` by default; `0`: never read) |
| Teams chats | Chats where you wrote since the last read | The Microsoft 365 connector in Claude Code (below) | *Settings*: `Chats:ReadEveryMinutes` (`30` by default; `0`: never read) |
| Teams meeting transcripts | The transcript of each meeting on your calendar | The Microsoft 365 connector in Claude Code (below), and the calendar read | *Settings*: `Transcripts:Primary`, `Transcripts:WhenMissing`, `Transcripts:GraceMinutes` |
| Fireflies transcripts | The same meetings, from Fireflies | The Fireflies connector in Claude Code (below), and the calendar read | The same three settings: `Transcripts:Primary` set to `fireflies` tries it first; with `Transcripts:WhenMissing` at `ask` or `other`, it is the second source |
| Slack channels | Threads and messages in the channels you list, from when you add them | The Slack connector in Claude Code (below), and membership of each channel | *Settings*: Slack channels (`#foo` or `C0123ABCD`), Slack read interval (`15` minutes by default). See [slack.md](slack.md) |

**The connectors.** The calendar, Teams chats, Teams transcripts, Fireflies, Slack and the Linear connector route are
read through Claude Code, whichever provider does the extraction (Foundry, Anthropic and Cursor included). Claude Code
must be logged in with a Claude subscription, and the connector must be among its servers: Claude Code loads the
connectors you add at [claude.ai/customize/connectors](https://claude.ai/customize/connectors) only when it is logged
in to claude.ai that way. loom's own calls leave out every `ANTHROPIC_*` and `CLAUDE*` variable but `CLAUDE_CONFIG_DIR`, so an API key or a
`CLAUDE_CODE_OAUTH_TOKEN` you set for other uses does not get in the way, and does not log loom in either: log in with
`/login` in Claude Code. On a Team or Enterprise plan an Owner may have to add the connector for the organisation
first. `/mcp` in Claude Code lists what it has. Without the connector, loom tells you once and keeps running without
that source; once Claude Code has the connector, loom reads the source again by itself.

What loom reads of each source, and from when, is in [sources.md](sources.md); the other settings are in
[configuration.md](configuration.md).

## Where your data is

| | Windows | Linux |
|---|---|---|
| Settings and secrets | `%APPDATA%\loom` | `~/.config/loom` |
| Database, images, logs | `%LOCALAPPDATA%\loom` | `~/.local/share/loom` |

Neither is inside the program's folders, so updating and removing the program leave them as they are.

On Linux the database, its copies and the images are readable by your user alone.

loom copies its database once a day into `daily-copies`, in the data folder, one file per day (`loom-2026-11-04.db`), and
keeps the last 7. They help with a damaged file or a mistake, not with a lost disk: for that, copy the two folders
elsewhere yourself. Images kept with a step are not in them: a step restored without its image still opens.

**Deleting a meeting does not erase it from the disk.** loom no longer shows it or searches it, but its text stays in the
daily copies made before, in the copy made before the last change of the database's format (`loom.db.v<n>.bak`, kept until
the next one), and can stay in unused parts of `loom.db` and of later copies.

**Putting a copy back**: stop loom, move `loom.db`, and `loom.db-wal` and `loom.db-shm` if they are there, out of the data
folder, copy the file you chose there as `loom.db`, and start loom. What was written after that copy is lost, and so are
the images added after it.

## Update

Stop loom, copy your data, replace the program's folders with the new ones, start it again. Remove the old folders
rather than unpacking over them, so that no old file stays behind.

The copy is your way back: an older loom refuses to open a database that a newer one has changed. The blocks below make
it once loom has stopped, so that the database is copied whole, into a folder `loom-backup-` with the date and time, in
your home folder: `settings` holds the folder of settings and secrets, `data` the folder of the database, images and
logs (see "Where your data is"). It holds your secrets as the originals do: keep it as private, and delete it once you
no longer need it.

Windows: choose *Quit loom* in the tray's menu, then paste this whole block. It waits until loom has stopped, and
ends at the first error:

```powershell
& {
    $ErrorActionPreference = "Stop"
    $package = Resolve-Path .\loom-0.3.2-win-x64.zip
    Get-Process Loom.Host, loom-tray -ErrorAction SilentlyContinue | Wait-Process -Timeout 60
    $backup = "$HOME\loom-backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
    New-Item -ItemType Directory $backup | Out-Null
    Copy-Item -Recurse "$env:APPDATA\loom" "$backup\settings"
    Copy-Item -Recurse "$env:LOCALAPPDATA\loom" "$backup\data"
    Remove-Item -Recurse "$env:LOCALAPPDATA\Programs\loom", "$env:LOCALAPPDATA\Programs\loom-tray"
    Expand-Archive $package "$env:LOCALAPPDATA\Programs"
    & "$env:LOCALAPPDATA\Programs\loom\Loom.Host.exe" setup
}
```

If it says that a process did not stop in time, nothing was changed: end `Loom.Host` and `loom-tray` in the Task
Manager and paste it again.

Linux, in the folder of the download; after the stop, each step runs only if the one before succeeded:

```sh
systemctl --user stop loom
backup=~/loom-backup-$(date +%Y%m%d-%H%M%S)
mkdir "$backup" && cp -a ~/.config/loom "$backup/settings" && cp -a ~/.local/share/loom "$backup/data" &&
  rm -r ~/.local/lib/loom && tar -xzf loom-0.3.2-linux-x64.tar.gz -C ~/.local/lib && loom setup
```

`setup` starts the new loom; the panel shows, at its foot, the version of the loom that answers.

**Going back to an older version**: stop loom, put the program's folders of the older package in place as above, and
the two folders of the copy back where they came from, replacing the ones there; then start loom.

## Remove

Windows: choose *Quit loom*, then paste this whole block, which waits as the one above:

```powershell
& {
    $ErrorActionPreference = "Stop"
    Get-Process Loom.Host, loom-tray -ErrorAction SilentlyContinue | Wait-Process -Timeout 60
    Remove-Item -Recurse "$env:LOCALAPPDATA\Programs\loom", "$env:LOCALAPPDATA\Programs\loom-tray"
    Remove-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run loom-tray -ErrorAction SilentlyContinue
}
```

Linux:

```sh
systemctl --user disable --now loom
rm -r ~/.local/lib/loom
rm -f ~/.local/bin/loom ~/.config/systemd/user/loom.service ~/.local/share/applications/loom.desktop
rm -f ~/.local/share/icons/hicolor/128x128/apps/loom.png
rm -rf ~/.config/systemd/user/loom.service.d
systemctl --user daemon-reload
```

`claude mcp remove --scope user loom` removes it from Claude Code. To delete your data too, delete the two folders under
"Where your data is" and the `loom-backup-` folders that updates left in your home folder: it cannot be undone.
