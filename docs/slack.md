# Reading Slack channels

loom reads the Slack channels you list through Claude Code's Slack connector, and only reads: it never posts, reacts or
marks anything as read. Each thread with new messages, and each day of new messages outside threads, is analysed like any
other source: your commitments become candidates, a change to a confirmed step is asked, and a message that names you
(`@you`) is kept as a mention.

## Setup

1. On claude.ai, open *Settings*, *Connectors*, *Slack*, and connect it to your workspace, with the same account Claude Code
   is signed in with. Your workspace may need an admin to allow Claude's Slack app.
2. List the channels in the panel's *Settings*, *Slack channels*, by name or id. The same setting as a key:

   ```json
   { "Sources": { "Slack": { "Channels": ["#foo-team", "C0123ABCD"] } } }
   ```

   You must be a member of each channel. A name is looked up among your channels once each time loom starts.
3. Restart loom. A channel is read from that moment: its older messages are not read, except the first message of a
   thread, as context for a new reply. A channel removed and added again while others stay listed goes on from where
   it was: what was written meanwhile is read.

## What is read, and what it costs

- Each channel is read at the first poll that starts `Sources:Slack:ReadEveryMinutes` minutes or more after the poll of
  its last read, 15 by default, and at the first poll after you add it: a value under `PollIntervalMinutes` changes nothing. A read is one Claude Code run on your plan for the
  channels' listings and one for the threads with new replies, more when there are more than 10 channels or threads or
  more than a page to read, each costing more the more was written.
- Those runs load the Slack connector alone and wait for it to connect. Only the reading tools are allowed in them:
  every tool that writes is denied. loom asks for the channels you listed and nothing else, and checks after the run
  that the calls made were exactly those: an answer to any other call is discarded and never analysed. The check comes
  after the call, so it does not stop the run's own model from having read another channel or a direct message.
- **A thread** is one text: its new messages, marked `(new)`, after its first message as context. A reply to a thread up
  to 2 days old is read; a reply to an older one is not. To find those replies, each read lists the channel's last 2 days
  (up to 1,000 messages), so a busy channel costs more per read than a quiet one. loom knows a thread has something new
  by its number of replies: if one is deleted and another written between two reads, the new one is read when the next
  reply comes.
- **A thread Slack refuses**, for a rate limit say, is asked for again at the next reads, while the rest of the channel is read
  as usual. After 20 refusals in a row (5 hours at the default interval) loom stops asking until someone replies in it; its
  first message is then context, not new.
- **Messages outside threads** are one text per channel, day (in your time zone) and read, with the new messages only.
- Mentions of people are written as their names and links as `label (url)`. Joins and leaves are left out. A message
  edited after loom read it is not read again.
- Authors are named as your people in loom when the address Slack shows matches one, else by their Slack name.
- After loom was stopped, the next read reads what was written meanwhile, once. A read takes up to 1,000 messages of a
  channel and 2,000 of a thread: what is over that is read by the next ones, each going on from where the last stopped,
  and what is written in the channel meanwhile comes after it. A reply written meanwhile to a thread that is over 2 days
  old by the end is not read. Switched off (the channel list emptied) and
  on again, loom starts from then.

## When it fails

`get_status` lists a failing channel or thread under `failingSources` with the reason, and the others are read as usual:

| Reason | What to do |
|---|---|
| The Slack connector is not among Claude Code's servers, or needs to be signed in again | Connect it on claude.ai (step 1). loom tries again by itself. |
| Slack refused to read a thread | Nothing: loom asks again by itself, up to 20 times. |
| Not everything written in a channel is read: Slack refused the rest of a long listing | Nothing: loom asks again by itself, up to 20 times, then goes on from the newest message it listed. The failure then names the span to look at in Slack, and stays for 2 days. |
| You are not a member of a channel | Join the channel in Slack, or remove it from the list. |
| No channel of yours has that name, or Slack does not know the id | Check the name or the id. |
| The connector's answer is not in a format loom reads | Slack changed its connector; loom needs an update. |
