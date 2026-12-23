# Using loom

loom proposes; you answer. You can do it from the web panel, from the Windows tray or from Claude Code, through the
MCP tools: all three show the same state.

Four words come back throughout. A *candidate* is a plan loom proposes and you have not answered yet; once you confirm
it, its steps remind you. A *decision* is one question loom asks you, such as whether a step due now is done. The
*flyout* is the window with the decisions to answer now. The *digest* gathers, at fixed times of the day, what came
since the one before.

- [The web panel](#the-web-panel)
- [The Windows tray](#the-windows-tray)
- [On Linux](#on-linux)
- [Writing something down](#writing-something-down)
- [Meetings](#meetings)
- [Suggestions](#suggestions)

## The web panel

The daemon also serves the panel as a page, on every operating system. To open it signed in, use the tray's *Open the
panel* on Windows, or run `Loom.Host open` on any system: it starts no daemon; it reads the port and the token as the
daemon does, asks the daemon for a code good once and for 60 seconds, and opens the default browser on
`/panel/login?code=…`, which sets the cookie and lands on the page. The token never appears in an address. When the
daemon does not answer, it prints "loom is not running" and exits 1. You can also open `http://127.0.0.1:47821/` (or
the port you set) yourself and paste the local API token (`LocalApiToken` in `secrets.json`) the first time. Either
way the daemon answers with a cookie that keeps the page signed in for 30 days, until the token changes.

At the top of the page is the box that [writes something down](#writing-something-down): `n` reaches it. Under it are
eight tabs:

- *Now*: the decisions the flyout would show and the digest's lines; the digest's candidates are in *Waiting* and its
  deferred decisions in *Deferred*.
- *Your list*: every step still waiting in your confirmed plans that has no card of its own, lines you wrote down and
  steps of extracted plans alike: steps with a time first, by that time, then those waiting on another step, a PR or a
  work item, then those with no reminder. Each says when it reminds and where it comes from, and is closed there with
  *Done* or *Drop*.
- *Suggestions*: see [below](#suggestions).
- *Waiting*: every candidate waiting, answered in one click as in the digest.
- *Deferred*: deferred and stale decisions, answerable there.
- *Answered*: every answer since the last digest, with *Undo*.
- *People*: the aliases a line you write down can use.
- *Meetings*: see [below](#meetings).

*Now*, *Your list*, *Suggestions*, *Waiting* and *Deferred* show how many cards they hold. The page opens on the first
of *Now*, *Your list*, *Waiting* and *Deferred* that holds something, and a later read never changes the tab: an
answered card leaves its tab for *Answered*. While the page is open and notifications are allowed, it raises a browser
notification when the flyout would show something; the notification only says that loom has something to look at, and
a click on it opens *Now*.

### Settings

*Settings* is a button at the top of the page, beside *Sign out*: it shows the settings in place of the tab you were
on, and the button again, or any tab, closes them.

*Settings* lists what varies with you: your name and your day, the extraction provider (among those the evaluation
measured, each shown with its pinned model and last measurement) and the models, each source, the meeting transcripts,
the quick-add shortcut, what a line with no date does, and how long images and missing transcripts are kept.
[configuration.md](configuration.md#settings) describes every key. Each shows its value in use, where it comes from
(the default, loom's store, `loom.json` when the daemon fell back to it, or the environment, which wins and is shown
read-only) and when a change applies.

*Save* checks every value as the daemon does when it starts and saves them in loom's store only if all pass, then
writes `loom.json` as [their copy](configuration.md#where-settings-live), keeping the keys it does not know and the
previous file as `loom.json.bak`; comments in `loom.json` are not kept. *Reset to default* beside a saved setting
deletes what is saved for it, and its default applies. Secrets, pins and the other keys are not there: edit
`loom.json` or `secrets.json` for them.

Most settings apply when loom restarts; the few that apply at once say so. *Restart loom* stops the daemon, and on
Windows the tray starts it again within seconds (it does so only after a restart asked from the panel or from the
tray's own menu). On Linux nothing starts it again unless it runs under a service manager that restarts it, such as
the systemd user unit `scripts/loom.service` (see [install.md](install.md#what-setup-does)).

## The Windows tray

`loom-tray` shows the loom icon in the notification area and the flyout: what the daemon says must be on screen, read
from its tray API about every 30 seconds. It renders and forwards clicks; it decides nothing. It reads the daemon's
port and local API token where the daemon keeps them (`LOOM_CONFIG_DIR` or `%APPDATA%\loom`, `LOOM_PORT` or `Port` in
`loom.json`), so start it with the same `LOOM_` variables as the daemon, if any.

- One tray per Windows session; a second one exits at once.
- The flyout opens at the bottom right, above other windows, without taking the focus. It shows one card per decision,
  one at a time: the counter ("2 of 5"), the arrows or the left and right keys move between them. The grey line under
  a card's title says where it came from and when (hover over it to read it whole); "Details", when there is one,
  holds a mention's text or a notice's technical detail. On a card of one step, one click on an option answers it and
  the next card comes; on a card of several steps, choose one option per step (○ / ●), then the card's "Send", which
  sends that card only. The answered card goes after the ones still to answer, with the option taken and *Undo*, until
  the last card is answered or the window is closed. "Later" or the window's X defers every decision still in the
  window; its candidates wait for the next digest. An answer not taken shows the reason on its card: loom's stays
  until the decision leaves, the tray's "loom is not answering." goes at the next read the daemon answers.
- When the daemon does not answer, or refuses the token, the icon turns gray and its tooltip says why. The icon's menu
  has *Write something down…* (a click on the icon does the same), *Open the panel* (the panel in the default browser,
  already signed in), *Start loom* while the daemon does not answer, *Restart loom* after `secrets.json` changed (see
  [configuration.md](configuration.md#keys-and-tokens)), and *Quit loom*, which stops the daemon and closes the tray,
  without deferring what is on screen: it comes back when the tray starts again. A flyout stays on top while there is
  one; a double click on the icon brings it to the front, or opens the panel when no flyout is open. If the daemon
  stops as it starts, the tooltip says so and the reason is at the end of `loom.log`.
- The tray writes its own log, `tray.log`, beside `loom.log` in the data folder, and rolls it over to `tray.1.log` at
  about 1 MB: when it started and how long after Windows, whether loom answered, when it started loom and how that
  ended, a shortcut it could not take, and any error nothing else caught. A tray that did not start at login leaves no
  line for that morning.

### The digest

The digest comes at the times of `DigestTimes`, by default at the start of day and at 14:00. It brings one card per
candidate still waiting for an answer, after the digest's own decisions: its steps with what each waits for, and five
buttons, "Confirm", "Already done", "Not a commitment", "Duplicate" and "Reject", each answering it in one click.
*Merge with…* joins candidates that say the same thing. A candidate left unanswered comes back in the next digest;
editing its steps or binding its conditions is still done through MCP (`confirm_candidate`).

### How the tray starts loom

When the daemon does not answer the tray's first read, the tray starts it with no window: the executable named by
`DaemonPath` (`LOOM_DAEMONPATH`, else `DaemonPath` in `loom.json`, where `%LOCALAPPDATA%` and the like are expanded),
by default `Loom.Host.exe` in the `loom` folder beside the tray's, as the packages lay them out. The daemon then
writes its log to `loom.log` in the data folder (`%LOCALAPPDATA%\loom\loom.log`) instead of a console. Only the tray
starts at login: remove any other start of the daemon at login (a shortcut in the Startup folder, a Run key of its
own).

The tray does not register itself at login. `setup` does it for you (see [install.md](install.md#what-setup-does)). To
do it by hand:

```
reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v loom-tray /d "%LOCALAPPDATA%\Programs\loom-tray\loom-tray.exe"
```

## On Linux

On Linux there is no tray: the panel and `loom open` are loom's surface there. `setup` makes the `loom` command and
the entry among your applications. To do it by hand, link the published executable as `loom` and install the launcher
`scripts/loom.desktop`, which runs `loom open`:

```
ln -s <publish dir>/Loom.Host ~/.local/bin/loom
cp scripts/loom.desktop ~/.local/share/applications/
mkdir -p ~/.local/share/icons/hicolor/128x128/apps
cp assets/icons/loom-icon-128.png ~/.local/share/icons/hicolor/128x128/apps/loom.png
```

If your desktop does not have `~/.local/bin` on its `PATH`, write the link's full path in the launcher's `Exec=` line.

## Writing something down

One line, in Italian or English, is a private item of yours: it reminds like any step and never reaches a shared
system. Before it is saved, loom shows under the line what it read. No model is called, with two exceptions, neither
of which is given the line:

- a Linear issue named in the line, when loom reads Linear through Claude Code's connector, is looked up with a Claude
  Code run at the save, given the issue's key: the step can then wait on the issue where the reading showed a
  condition;
- a meeting with someone that the line waits on and that is not among today's is looked for in the calendar with a
  Claude Code run at the next poll, given the person's name as typed or their address in *People*.

You can write it:

- **The panel**: the box at the top of the page; `n` reaches it. The reading shows as you type; Enter saves, Esc
  clears. After saving, "✓ Saved: …" with *Undo* for five seconds: *Undo* drops the step just made, so nothing is lost
  and nothing is deleted.
- **The tray**: the box that the [shortcut](#the-shortcut), a click on the icon or its menu opens.
- **The terminal**: `Loom.Host add "<line>"` (`loom add` on Linux) writes the line down through the running daemon and
  prints `Saved:` and the reading; `--preview` only prints the reading. Like `open`, it starts no daemon: when the
  daemon does not answer it prints "loom is not running" and exits 1; a line loom refuses prints the reason and exits
  1; no line prints the usage and exits 2.
- **Claude Code**: the MCP tool `capture`, with the line and optionally a quick time (`this_afternoon`, `tomorrow`,
  `monday`, `in_a_week`) or `noReminder`.

### What a line can say

- **a time**: `oggi`/`today`, `domani`/`tomorrow`, `dopodomani`, a weekday (`lunedì`, `monday`, `next monday`: its
  next occurrence, never today), a date (`3/12`, `3 dicembre`, `3 december`, `december 3`, with a year or the next
  such date), a time (`alle 10`, `at 10`, `10:30`, `10.30`, `3pm`), `tra`/`fra`/`in` N `ore`, `giorni`, `settimane`,
  `mesi` / `hours`, `days`, `weeks`, `months`. A day with no time is at the start of day (now, for today once the day
  has started); a time with no day is today, or tomorrow when it has passed. Months count on the calendar: a month
  after 31 January is the last day of February. Only the first day and the first time of the line count.
- **a pull request or work item to wait for**: a clause opened by `quando`, `dopo che`, `appena`, `when`, `once` or
  `after` that is exactly a pull request or work item named by number and a completion word (`quando la PR 7101 è
  mergiata`, `once work item 4512 is closed`) waits for it, looked up as any
  [reference](sources.md#references-to-pull-requests-and-work-items); not found, or not looked up, it stays a
  condition.
- **a meeting with someone to wait for**: `dopo la riunione con Ele`, `quando finisce la call con Ele`, `after the
  call with Ele`, `when the meeting with Ele ends`. When the calendar is read, the step reminds at the end of the next
  meeting of today with that person: an alias in *People*, or else an attendee whose name or surname starts with that
  word. The reading says which meeting it took; with more than one, pick another with its button in the panel or with
  Tab in the tray's box. After the save loom may offer to remember the name. With no such meeting today the line waits
  as a condition, and loom looks for one in the next 7 days and asks about it in the digest.
- **a condition**: any other clause opened by those words (or `dopo`, `non appena`), up to a comma, a semicolon, a
  full stop or the end of the line, is asked about in the digest ("Did it happen?"), never guessed. A time typed
  beside a condition, or beside a pull request or work item to wait for, is not used unless you pick a quick time,
  which then goes with it.
- **references**: every pull request or work item named by number, shown as a link once looked up.
- **a meeting to set up**: `fissare`, `mettere`, `organizzare`, `prenotare`, `set up`, `schedule` or `book`, an
  article or none, `riunione`, `call`, `meeting` or `sync`, then `con`/`with` and one person (`fissare una call con
  Sara sul budget giovedì alle 10`). The step is a meeting to prepare: the preview, its card and its row in *Your
  list* carry *Open the draft*, a meeting draft in Outlook on the web with the rest of the line as its subject (else
  "Meeting with \<name>"), the day and time the line gives (lasting `Calendar:MeetingMinutes`), the person's address
  when the name is an alias in *People*, and the line as its body. That day and time are the meeting's: the line
  reminds as one with no date, or at the quick time you pick. loom looks for no free slot and sends nothing; you send
  the invite from Outlook, then answer *Sent*, which marks the step done. Extracted `prepare_meeting` steps whose
  person is in *People* get the draft too.

The line itself, as typed, is the step's description. A line with no date and nothing to wait for does what
[`QuickAdd:NoDate`](configuration.md#writing-down-suggestions-and-the-panel) says. The quick times are *This
afternoon* (today at 14:00, until 14:00), *Tomorrow*, *Monday* and *In a week*, at the start of day; one picked
replaces the time typed.

### The shortcut

`QuickAddHotkey`, `Ctrl+Alt+L` by default, is the Windows shortcut that opens the box, read by the tray when it starts
and again each time it starts the daemon, so that *Restart loom* in the panel applies it. It is modifiers among
`Ctrl`, `Alt`, `Shift` and `Win`, then one key (a letter, a digit or `F1` to `F24`), joined by `+`, in any case, with
at least one of `Ctrl`, `Alt` or `Win`; `"none"`, in any case, turns the shortcut off, with no notice.
`LOOM_QUICKADDHOTKEY` overrides the setting. A shortcut the tray cannot read, or that Windows refuses because another
program holds it, is not registered: the tray's tooltip says so, a balloon says it once, and the tray works without
it.

### An image with the line

In the panel's box and the tray's, `Ctrl+V` of an image (a region you cut with the Snipping Tool, `Win+Shift+S`; loom
takes no screenshot itself) keeps it with the line: a thumbnail beside the reading, with an X that removes it; a
second paste replaces the first, and a paste that holds text is pasted into the line as text. Enter saves the line and
its image together, or neither: a line is needed, and only a PNG or a JPEG of at most 10 MB is kept, recognised by its
bytes. The image is a thumbnail on the step's card; the panel opens it whole in a new tab, the tray in a small window
that Esc closes. It is a file `images/<id>.png` (or `.jpg`) beside the database, read by no model and sent nowhere;
`get_plan` lists it without its bytes, and the copy of the database taken before a migration does not include it. Its
file is deleted `Capture:ImageDaysKept` days (2 by default) after the step is done or dropped, with an `image_deleted`
event in the plan's history. MCP's `capture` and `loom add` take no image.

## Meetings

The *Meetings* tab has two tabs of its own: *In memory*, with the search box and each meeting kept with its first
three attendees and how many decisions it holds, whose texts a click opens; and *Missing*, with how many there are,
each with its attendees, *Dismiss all*, which skips them all once confirmed, and the forms to paste a transcript or
give its file.

The *Meetings* tab, `list_meetings` and `get_meeting` list the meetings; `delete_meeting` deletes one with its
passages, its decisions and what the extraction answered about it; its text can still be in the copies of the database
(see [install.md](install.md#where-your-data-is)).
`search_meetings` finds passages by words, and `recall` answers a question about past meetings from the passages it
finds, quoting them, or says that no meeting covers it.

What loom reads of a meeting, and where it looks for its transcript, is in
[sources.md](sources.md#meeting-transcripts).

## Suggestions

Something you might want to track but did not commit to comes as a suggestion, in the *Suggestions* tab and
`list_suggestions`: act on it by writing it down, or ignore it (`ignore_suggestion`). So does every step found in a
[Teams chat](sources.md#teams-chats), what you agreed to there included. A suggestion left open for more than 14 days
leaves the tab; `list_suggestions` still gives it when asked for the open ones.

When you ignore 8 suggestions of one kind in a row (`Suggestions:HideAfterIgnored`), with none of that kind acted on,
that kind leaves the tab. The tab names each hidden kind, with "Show again".
