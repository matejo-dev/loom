# Installing loom

loom comes as one package per system, for x64 only. The package contains .NET: you install nothing else to start it.
Everything goes into your own user folders, with no administrator rights.

You need:

- **Windows**: Windows 11.
- **Linux**: a distribution with glibc 2.34 or newer (Ubuntu 22.04, Debian 12), OpenSSL and the CA certificates, which a
  desktop installation already has; on a minimal one, `apt install libssl3 ca-certificates` or its equivalent. Alpine
  and other musl distributions are not supported.
- **A provider for the extraction**: Claude Code, installed and logged in, for `ClaudeSubscription`, as below, or one of
  the others in the README, under "Configuration".

Download the package for your system and `SHA256SUMS` from the
[Releases page](https://github.com/matejo-dev/loom/releases), into the same folder. The commands below are for version
0.1.0: write yours instead.

The checksum below shows that the download is whole. To check also that the package was built by this repository's
release workflow, and not changed since, use the GitHub CLI: `gh attestation verify loom-0.1.0-linux-x64.tar.gz --repo
matejo-dev/loom` (or the `.zip` on Windows) must succeed.

## Windows

Run these in PowerShell, in the folder of the download.

1. Check the download. This must print `True`:

   ```powershell
   (Get-FileHash .\loom-0.1.0-win-x64.zip).Hash -eq (Select-String 'win-x64' .\SHA256SUMS).Line.Split(' ')[0]
   ```

2. Unpack it. It makes two folders, `loom` (the daemon) and `loom-tray` (the icon in the notification area), which must
   stay side by side:

   ```powershell
   Expand-Archive .\loom-0.1.0-win-x64.zip "$env:LOCALAPPDATA\Programs"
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
   tar -xzf loom-0.1.0-linux-x64.tar.gz -C ~/.local/lib
   ```

3. Set it up:

   ```sh
   ~/.local/lib/loom/Loom.Host setup
   ```

   After it, the program is `loom`: if the terminal does not find it, add `~/.local/bin` to your `PATH`.

## What setup does

`setup` asks your name, as it appears in your sources, and the extraction provider (press Enter for your Claude
subscription, which needs Claude Code installed and logged in; the others need a key, see the README, under
"Configuration"). Then it:

- makes loom start when you log in: on Windows the tray, in your `Run` key; on Linux the link `~/.local/bin/loom`, the
  systemd user service `loom` and the entry among your applications;
- registers loom in Claude Code for your user (`claude mcp add --scope user`), with the token of `secrets.json`, which
  it never prints;
- starts loom and opens the panel.

Each step prints one line saying what it did, skipped or could not do; the exit code is 1 only when a step could not do
its work. Without systemd or without Claude Code, setup says so and goes on: run `loom` in a terminal, or register loom
later by running setup again. Running it again is safe: it asks only for what is missing, and leaves the settings of a
loom that is running to the panel's *Settings* tab.

Without a terminal to ask in, pass what it would ask: `setup --name "Dario Conti" --provider ClaudeSubscription`.
`--no-autostart`, `--no-claude` and `--no-start` leave their step out.

On Linux the service finds Claude Code in `~/.local/bin`, `/usr/local/bin` or `/usr/bin`. If `command -v claude` names
another folder, run `systemctl --user edit loom`, add these two lines with that folder in front, and restart the
service:

```ini
[Service]
Environment=PATH=/path/to/folder:%h/.local/bin:/usr/local/bin:/usr/bin:/bin
```

loom's log is `journalctl --user -u loom` on Linux, `loom.log` in the data folder on Windows.

## Where your data is

| | Windows | Linux |
|---|---|---|
| Settings and secrets | `%APPDATA%\loom` | `~/.config/loom` |
| Database, images, logs | `%LOCALAPPDATA%\loom` | `~/.local/share/loom` |

Neither is inside the program's folders, so updating and removing the program leave them as they are.

## Update

Stop loom, replace the program's folders with the new ones, start it again. Remove the old folders rather than unpacking
over them, so that no old file stays behind.

Windows: choose *Quit loom* in the tray's menu, then paste this whole block. It waits until loom has stopped, and
ends at the first error:

```powershell
& {
    $ErrorActionPreference = "Stop"
    $package = Resolve-Path .\loom-0.1.0-win-x64.zip
    Get-Process Loom.Host, loom-tray -ErrorAction SilentlyContinue | Wait-Process -Timeout 60
    Remove-Item -Recurse "$env:LOCALAPPDATA\Programs\loom", "$env:LOCALAPPDATA\Programs\loom-tray"
    Expand-Archive $package "$env:LOCALAPPDATA\Programs"
    & "$env:LOCALAPPDATA\Programs\loom\Loom.Host.exe" setup
}
```

If it says that a process did not stop in time, nothing was changed: end `Loom.Host` in the Task Manager and paste
it again.

Linux:

```sh
systemctl --user stop loom
rm -r ~/.local/lib/loom
tar -xzf loom-0.1.0-linux-x64.tar.gz -C ~/.local/lib
loom setup
```

**Going back to an older version** works only while the newer one has not changed the database: an older loom refuses to
open a database it does not know. Copy the data folder before an update if you may want to go back.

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
"Where your data is": it cannot be undone.
