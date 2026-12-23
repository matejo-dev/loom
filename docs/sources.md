# What loom reads

Every source is read-only: loom never writes to a shared system. What each source needs to be connected is in
[install.md](install.md#connect-your-sources), and every key in [configuration.md](configuration.md#sources). This
page says what loom reads of each source, from when, and what that costs.

- [Where reading starts](#where-reading-starts)
- [Claude Code sessions](#claude-code-sessions) and [Codex sessions](#codex-sessions)
- [Pull requests](#pull-requests) and [work items and issues](#work-items-and-issues)
- [Linear issues](#linear-issues)
- [Slack channels](#slack-channels)
- [Outlook calendar](#outlook-calendar) and [the meeting hold](#the-meeting-hold)
- [Teams chats](#teams-chats)
- [Meeting transcripts](#meeting-transcripts)
- [Mentions of you](#mentions-of-you)
- [References to pull requests and work items](#references-to-pull-requests-and-work-items)

## Where reading starts

Reading starts from the daemon's first poll on a new database: the Claude Code and Codex sessions that exist then are
marked as read up to their end, and loom does not go back over them. What is written to them afterwards is read, and a
session started afterwards is read from its start. To have loom look at an older session, paste the part that matters
(`add_source_text`). A restart does not start over; a new or deleted database does.

**When you go on with an older session, a little of its past goes along.** New turns of a session, Claude Code's or
Codex's, are sent with up to 4 turns before them, as context, so that the model understands a reply such as "yes, by
Friday". In a session older than loom, or one that grew while reading was switched off, those are turns loom had not
sent before, and the model may propose something from them too. If they must not leave the machine, go on in a new
session.

The other sources start the same way, as their sections say.

## Claude Code sessions

Every poll reads the sessions in each folder that have not been written for 2 minutes: only your messages and Claude's
text replies, never tool calls, tool results, thinking or subagents, and never a session whose working folder lies
under loom's data folder.

A Claude Code session is read again each time it grows. A step that matches one loom already proposed from the same
session (same action, trigger, date, references and description, ignoring case, spacing and trailing punctuation) is
not proposed again, whether you confirmed it, rejected it or have not answered yet, except a step that a new step
waits on, which is proposed again so that the new step keeps its wait, marked as a possible duplicate of the step it
repeats. A step that matches in everything but its description is proposed again, marked as a possible duplicate of
the earlier step (`possibleDuplicateOf`: its description and plan): keep it, edit it or remove it. `get_status` counts
how many such steps you were shown and how many you did not keep.

A session whose new lines loom cannot read is listed in `get_status` under `failingSources`, with the reason, and is
not skipped silently.

### The folders

`Sources:ClaudeCode:ProjectsFolders` is a list of full paths: Claude Code on Windows and Claude Code in WSL, for
example, `["C:\\Users\\<user>\\.claude\\projects", "\\\\wsl.localhost\\Ubuntu\\home\\<user>\\.claude\\projects"]`.

Each folder is a feed of its own, `cc-sessions:<folder>`, with its own read positions, so the order of the list does
not matter. A folder added to the list starts when it is first read: every session it holds then is marked read to its
end, so its history never reaches the model; a folder removed and added again goes on from where it was, as after a
restart. A folder that does not exist or cannot be reached (WSL not running) is listed in `get_status` under
`failingSources`, and the other folders are read as usual. A folder listed twice is read once; folders must not
overlap (one inside another, or one linked to another), since a session would be read twice.

When a project folder moves, Claude Code copies its sessions into the new project's folder and leaves the old copies:
loom reads each session from the copy written last, never the frozen ones, and finds in it where it stopped reading by
the last record it read, so the move sends nothing old to the model (a copy that no longer holds that record is read
from its end).

### Pausing the sessions

`Sources:ClaudeCode:Enabled` set to `false` reads no Claude Code session, and loom notes that the sessions are
switched off. It switches every folder of the list. Started again with them on, loom does not read in one go what was
written to the sessions meanwhile: it marks every session read to its end, as on the first poll of a new database, and
reads what comes after (with up to 4 turns before it, [as context](#where-reading-starts)). Only switching off does
this: a daemon stopped with the sessions on (the PC off over a weekend) reads, when it starts again, everything they
got meanwhile.

If you paused the sessions by pointing `ProjectsFolders` at an empty folder, do not point it back directly, or the
whole backlog is read: loom marks as switched off only the folders listed when it starts. Point the folder back and
set `Sources:ClaudeCode:Enabled` to `false` together, restart the daemon, then set the key to `true` and restart.

## Codex sessions

loom reads the sessions in the folders of `Sources:Codex:SessionsFolders`. Only your typed text and Codex's replies
are read; sessions started by `codex exec` or by Codex as a sub-agent are not analysed. A folder that cannot be
reached is listed in `get_status` under `failingSources`, and the others are read.

Reading starts as for Claude Code: the sessions a folder holds when loom first reads it are marked as read up to their
end, and only what is written afterwards is read. So it is for a folder added to the list, and when Codex is switched
on again after `Sources:Codex:Enabled` was `false`.

## Pull requests

**On Azure DevOps**, in the organisation of `Sources:Ado:Organization`. Every poll reads the active pull requests of
the organisation, in any project, that you created or on which you are a reviewer in person (not only through a
group): their description and their comment threads, never system comments (votes, pushes) or deleted ones.

**On GitHub**, for the owners of `Sources:GitHub:Organizations`. Every poll reads the open pull requests of each owner
that you created, whose review is requested of you in person (not only of a team), or that you have already reviewed:
their description, review comments, conversation comments and review summaries, never comments by bots or approvals
with no text.

Pull requests start from the first poll the same way: the ones loom reads then are marked as read up to their current
threads and description, and one it cannot read then is marked as read up to the time of that poll. Afterwards a
thread is sent to the model when it changed (a new reply sends the whole thread, so that the model sees what the reply
answers), and the description when it changed; a pull request with nothing new costs no model call. A pull request
that starts being read later (a new one, or one you are added to as a reviewer) is read from its start. When a pull
request is completed or abandoned, or you are removed from it, loom reads it once more for what was written at the
end, then stops.

A pull request loom cannot read is listed in `get_status` under `failingSources`, and the others are read as usual.

## Work items and issues

**On Azure DevOps**, every poll reads the work items of the organisation, in any project and any state, that are
assigned to you or that you created, and those a step of a confirmed plan, not yet done or dropped, names or waits on:
their description and their comments, never deleted ones.

**On GitHub**, every poll reads the open issues of each owner that are assigned to you or that you created, and those
a step of a confirmed plan names or waits on, in any state: their description and their comments, never those by bots.
What follows holds for them as for work items.

Work items start from the first poll the same way: the ones loom reads then are marked as read up to their current
revision, description and latest change, and one a plan names that it cannot read then is marked as read up to the
time of that poll. Afterwards a work item whose revision did not move costs nothing beyond the one read of the whole
set; one whose revision moved has its comments read, and its description is sent to the model when it changed, its new
comments with the comments before them that fit as context; a change of its state or of any other field costs no model
call. A description or a comment in HTML is sent as plain text (lists as `- ` lines, links as their text); one in
markdown as written, except an Azure DevOps description, which is always read as HTML and so loses its line breaks.

A work item that starts being read later (newly assigned to you, newly created, newly named by a confirmed plan) is
read from its start. When it is assigned to someone else, or no plan names it any longer, loom reads it once more for
what was written at the end, then stops, unless it comes back. A work item whose comments loom cannot read is listed
in `get_status` under `failingSources`, and the others are read as usual.

### Without a token

- **Azure DevOps**: it needs `AdoPat` in [`secrets.json`](configuration.md#keys-and-tokens). Without it, `get_status`
  lists the pull request feed (`ado-prs`) and the work item feed (`ado-work-items`) under `failingSources` as not
  available, and the other sources are read as usual.
- **GitHub**: each owner needs its own token in `secrets.json` as `GitHubTokens:<owner>`. Without it, `get_status`
  lists that owner's pull request feed (`github-prs:<owner>`) and issue feed (`github-issues:<owner>`) under
  `failingSources` as not available, and the other sources are read as usual.

## Linear issues

loom reads the issues not done that are assigned to you or created by you, and those a plan names, in any state: their
description and their comments. They start from the first poll as work items do. `Sources:Linear:Route` says how: with
`"none"` it reads none; with `"key"`, it uses a personal API key with only the Read permission, in `secrets.json` as
`LinearApiKey`; with `"connector"`, Claude Code's Linear connector, through the same read-only guard as the calendar:
every poll is then at least one Claude Code run on your plan.

## Slack channels

loom reads the messages of the channels of `Sources:Slack:Channels` through Claude Code's Slack connector, besides
your own profile and the names of your channels. A channel is read from when it is first added, never its older
messages; one removed and added again goes on from where it was. Each read takes Claude Code runs on your plan. What
is read, what it costs and what happens when it fails is in [slack.md](slack.md).

## Outlook calendar

loom reads your Outlook calendar through Claude Code's Microsoft 365 connector: one headless `claude -p` call on your
subscription's login, on Haiku unless `Operations:ReadCalendar:Model` says otherwise, with no setting source, so your
`CLAUDE.md`, settings and hooks stay out of it, and a short system prompt of loom's own, at start-up, then every
`Calendar:ReadEveryMinutes` while a meeting of today is still to end, and after the day's last meeting not again until
the next start of day, so nothing is read in the evening or at night.

Each read covers today, from the start of the day so that a meeting under way counts, and replaces the one before.
Apart from these, a line you write that [waits on a meeting with someone](using.md#what-a-line-can-say) not among
today's makes the next poll, at any hour, read the next 7 days for the meetings with that person.

The call may use the connector's `outlook_calendar_search` and nothing else: every other server and tool Claude Code
offers is denied, and a call that is still offered anything else is stopped before the model's first turn. loom keeps,
per event, its id, subject, start and end, organizer and attendees (name and address), how it shows you (busy,
tentative, out of office, free), whether it is all day or cancelled, its Outlook link, and the id of the meeting's
Teams chat, taken from the join link; **never the rest of its body summary nor its location, which hold the join link
and passcode**. A result too large for the stream is read from the file Claude Code saves in its own projects folder
and deleted in the same read.

Each read is counted with the provider calls in `get_status`, as an API-equivalent cost.

Without the connector (Claude Code not signed in with the subscription, the connector removed by you or your admin),
loom tells you once, the hold is inactive and the flyout says so, and loom only checks, at each read time and without
asking the model, whether the connector is back. Other failures (a timeout, a plan limit) count as a source's do, and
the last read keeps holding meanwhile.

### The meeting hold

A flyout due inside an event shown as busy or tentative, not all day and not cancelled, waits for its end; every other
event holds nothing. `get_status` says whether the hold is active (`meetingHoldActive`) and when the calendar was last
read (`calendarReadAt`).

## Teams chats

loom reads your Teams chats through Claude Code's Microsoft 365 connector once at start, then every
`Chats:ReadEveryMinutes` (30 by default). Only the chats where you wrote since the last read are read: your own
messages for steps, the others' around them only as context. What you seem to have agreed to in a chat comes as a
suggestion, never as a step on its own.

## Meeting transcripts

A meeting's transcript, read from Teams or Fireflies, pasted (`add_transcript`) or given as a file
(`add_transcript_file`: `.vtt`, `.docx` or a PDF with a text layer, at most 10 MB), is kept as passages, and the
decisions taken in it are recorded with the words that state them. Only its text is kept, never the file.

loom watches each meeting of your calendar, and keeps looking for its transcript for `Transcripts:GraceMinutes` (60 by
default) after its end. `Transcripts:Primary` says where it looks first, through Claude Code's connectors: `"teams"`
or `"fireflies"`. A meeting already watched keeps the source it started on. The transcript settings apply only while
the calendar is read, since a meeting is watched from the calendar; `Transcripts:MissingDaysKept` applies without it
too, to the missing transcripts kept from before.

### Missing transcripts

When the first source still has no transcript once that wait has passed, `Transcripts:WhenMissing` says what loom
does: `"ask"` lists it as missing and offers the other source when it has the meeting, `"other"` looks once in the
other source, `"nothing"` lists it as missing. The *Meetings* tab lists the missing ones, to paste the transcript,
give its file or skip it.

`Transcripts:MissingDaysKept` (7 by default) is how many whole days after a meeting's end loom lists it; then it is
skipped, as *Skip* does, and loom does not look for it again. The days count from the meeting's end, not from when the
transcript went missing: with loom off for longer than the days set while it was still looking (a weekend, at `1`),
the meeting is listed until the next poll only.

## Mentions of you

A comment in one of these pull requests or work items that names you in person (on Azure DevOps and Linear a mention
of you, on GitHub `@` and your login; not a group or team, not your name as plain text, not your own comments) is kept
as a mention, whatever loom does with the rest of the thread, and costs nothing by itself. A Slack message that names
you is kept the same way (see [slack.md](slack.md)). A condition of a confirmed step can be bound to mentions:
`mentions: true` in a binding of `confirm_candidate` or in `bind_condition`, alone or with a date, a pull request or a
work item, all of which must hold.

At each poll, one model call checks every mention written after the step's source against every condition bound to
mentions, each mention and condition together once. A mention that says the condition happened raises a flyout quoting
it ("This looks like '\<condition>' happened: '\<quote>' (\<author>, \<pull request or work item>). Is it?"): yes
counts the condition as met, as "it happened" does; no leaves the step waiting and that mention is never proposed
again for that condition. The condition stays yours to assert: the "it happened?" in the digest still meets it by
hand.

`list_mentions` lists every mention kept, every check and every call made for them; a check the model answered badly
leaves its mentions not analysed, counted by `get_status` as `mentionsNotAnalysed`, until `retry_mentions` checks them
again.

## References to pull requests and work items

References are resolved on the tracker they belong to. In a session whose repository is on GitHub, `#14`, `PR 12` and
a PR named without a number ("the PR", the open PR of the session's branch) are that repository's; a GitHub URL of an
issue or pull request, or `owner/repo#14`, is resolved wherever it is written. `work item 4512`, `!n` and `AB#n` name
Azure DevOps, and so does `PR 7101` unless the GitHub repository the text was written in has a pull request or issue
with that number. A reference two trackers could both mean, or one whose tracker cannot be reached, stays unresolved:
edit it if it matters.