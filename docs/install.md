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

Download the package for your system and `SHA256SUMS` from this repository's Releases page, into the same folder. The
commands below are for version 0.1.0: write yours instead.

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

3. Tell loom your name, as it appears in your sources, and the provider:

   ```powershell
   New-Item -ItemType Directory -Force "$env:APPDATA\loom"; notepad "$env:APPDATA\loom\loom.json"
   ```

   ```json
   { "UserName": "Dario Conti", "Extraction": { "Provider": "ClaudeSubscription" } }
   ```

4. Start the tray. It starts the daemon, and *Open the panel* in its menu opens loom in the browser:

   ```powershell
   & "$env:LOCALAPPDATA\Programs\loom-tray\loom-tray.exe"
   ```

5. To start loom when you log in:

   ```powershell
   Set-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run loom-tray "`"$env:LOCALAPPDATA\Programs\loom-tray\loom-tray.exe`""
   ```

**The programs are not signed.** At the first start Windows may say "Windows protected your PC": once the checksum
matches, choose *More info*, then *Run anyway*. Where Smart App Control is on, Windows can block them with no such
choice, and loom can then only be built from source.

## Linux

1. Check the download. This must print `OK`:

   ```sh
   sha256sum --ignore-missing -c SHA256SUMS
   ```

2. Unpack it, and link the program as `loom`:

   ```sh
   mkdir -p ~/.local/lib ~/.local/bin ~/.config/loom
   tar -xzf loom-0.1.0-linux-x64.tar.gz -C ~/.local/lib
   ln -sf ~/.local/lib/loom/Loom.Host ~/.local/bin/loom
   ```

3. Write `~/.config/loom/loom.json` with your name, as it appears in your sources, and the provider:

   ```json
   { "UserName": "Dario Conti", "Extraction": { "Provider": "ClaudeSubscription" } }
   ```

4. Start the daemon as a service of your user, which also starts it when you log in and after *Restart loom* in the
   panel:

   ```sh
   mkdir -p ~/.config/systemd/user
   cp ~/.local/lib/loom/loom.service ~/.config/systemd/user/
   systemctl --user daemon-reload
   systemctl --user enable --now loom
   ```

   The service finds Claude Code in `~/.local/bin`, `/usr/local/bin` or `/usr/bin`. If `command -v claude` names another
   folder, run `systemctl --user edit loom`, add these two lines with that folder in front, and restart the service:

   ```ini
   [Service]
   Environment=PATH=/path/to/folder:%h/.local/bin:/usr/local/bin:/usr/bin:/bin
   ```

   loom's log is `journalctl --user -u loom`. Without systemd, run `loom` in a terminal.

5. Open the panel with `loom open`. If the terminal does not find `loom`, add `~/.local/bin` to your `PATH`. To have loom
   among your applications too:

   ```sh
   mkdir -p ~/.local/share/applications ~/.local/share/icons/hicolor/128x128/apps
   sed "s|^Exec=loom|Exec=$HOME/.local/bin/loom|" ~/.local/lib/loom/loom.desktop > ~/.local/share/applications/loom.desktop
   cp ~/.local/lib/loom/loom.png ~/.local/share/icons/hicolor/128x128/apps/
   ```

## Register it in Claude Code

At its first start loom writes `LocalApiToken` in `secrets.json`, beside `loom.json`. With that token:

```
claude mcp add --transport http --scope user loom http://127.0.0.1:47821/mcp --header "Authorization: Bearer <token>"
```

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
    & "$env:LOCALAPPDATA\Programs\loom-tray\loom-tray.exe"
}
```

If it says that a process did not stop in time, nothing was changed: end `Loom.Host` in the Task Manager and paste
it again.

Linux:

```sh
systemctl --user stop loom
rm -r ~/.local/lib/loom
tar -xzf loom-0.1.0-linux-x64.tar.gz -C ~/.local/lib
cp ~/.local/lib/loom/loom.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user start loom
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
