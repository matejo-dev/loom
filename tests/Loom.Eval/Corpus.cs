using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core.Chats;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Sources.Ado;
using Loom.Sources.ClaudeCode;

namespace Loom.Eval;

/// <summary>
/// One evaluation case: a source text with its metadata and the expected typed result.
/// The format is the extraction one, plus the optional <see cref="Tags"/> and <see cref="Notes"/>, and
/// <see cref="Turns"/> in place of <see cref="Input"/> for a Claude Code or a Codex session, <see cref="Threads"/> for a pull
/// request review, <see cref="Description"/> and <see cref="Comments"/> for a work item.
/// </summary>
/// <param name="Input">The source text as it is sent; every case but a Claude Code session, a PR review and a work item has it.</param>
/// <param name="Turns">
/// A Claude Code session's turns, which only a <c>claude_session</c> case has, in place of <see cref="Input"/>: each with
/// its <c>role</c> (<c>user</c> or <c>claude</c>), its <c>text</c> and, optionally, its <c>time</c>. They are written
/// as the session feed writes them (<see cref="SessionTranscript"/>), so that the evaluation measures the text the
/// daemon sends; a turn without a time is written at the case's <see cref="Timestamp"/>. A Codex session's turns, which
/// only a <c>codex_session</c> case has, are the same, with the role <c>codex</c> for Codex's
/// replies, written by the core's format as the Codex session feed writes them (<see cref="SessionTranscriptFormat"/>).
/// </param>
/// <param name="Threads">
/// A pull request review's threads, which only a <c>pr_review</c> case has, in place of <see cref="Input"/>: each with
/// its <c>status</c> as ADO's API writes it (<c>active</c>, <c>fixed</c>, ...), optionally the <c>file</c> and
/// <c>line</c> it is on, and its <c>comments</c>, each with its <c>author</c>, its <c>text</c> and, optionally, its
/// <c>time</c>. They are written as the PR feed writes them (<see cref="PrThreadTranscript"/>), so that the evaluation
/// measures the text the daemon sends; a comment without a time is written at the case's <see cref="Timestamp"/>.
/// </param>
/// <param name="Description">
/// A pull request's description, sent before its threads as the PR feed sends it; optional. For a <c>work_item</c> case,
/// the work item's description as plain text, sent before its comments as the work item feed sends it.
/// </param>
/// <param name="Comments">
/// A work item's comments, which only a <c>work_item</c> case has, oldest first: each with its <c>author</c>, its
/// <c>text</c> (plain, mentions written with names) and, optionally, its <c>time</c>. They are written as the work item
/// feed writes them (<see cref="WorkItemTranscript"/>); a comment without a time is written at the case's
/// <see cref="Timestamp"/>. A work item case has a description, comments or both.
/// </param>
/// <param name="Tags">Labels for what this case covers (e.g. <c>github-issue</c>), copied into the result file.</param>
/// <param name="Notes">Free notes for the person adjudicating the case; never read by the evaluation.</param>
/// <param name="Meeting">
/// For a <c>transcript</c> case, the meeting the transcript is of: its
/// <c>subject</c>, its <c>start</c> in the user's zone and its <c>attendees</c>. The case's <see cref="Input"/> is then the
/// transcript as given (WebVTT or lines <c>Name: text</c>), read into passages and sent as the daemon sends a meeting
/// (<see cref="MeetingInput"/>), and its <see cref="Timestamp"/> is the meeting's end. A transcript case without it is sent
/// as written, as.
/// </param>
/// <param name="Chat">
/// For a <c>chat</c> case, in place of <see cref="Input"/>: the chat's kind and its
/// messages, each with its <c>author</c>, its <c>time</c> in the user's zone, its <c>text</c>, whether it is one of the user's
/// <c>new</c> messages, whether its preview was <c>cut</c> and, for a quoted reply, its <c>quote</c>. They are written as the
/// daemon writes a chat's excerpt (<see cref="ChatInput"/>); the case's <see cref="Context"/> names the chat as the daemon does.
/// </param>
internal sealed record Case(
    string Id,
    SourceKind Source,
    DateTimeOffset Timestamp,
    string Context,
    Expected Expected,
    string? Input = null,
    IReadOnlyList<CaseTurn>? Turns = null,
    IReadOnlyList<CaseThread>? Threads = null,
    string? Description = null,
    IReadOnlyList<CaseComment>? Comments = null,
    IReadOnlyList<string>? Tags = null,
    string? Notes = null,
    CaseMeeting? Meeting = null,
    CaseChat? Chat = null)
{
    public bool IsNegative => Expected.Steps.Count == 0;

    /// <summary>The text sent to the extraction.</summary>
    public string Text =>
        Turns is not null && Source == SourceKind.CodexSession
            ? SessionTranscriptFormat.Join(Turns.Select(t => SessionTranscriptFormat.Turn(t.Time ?? Timestamp, t.Role, t.Text)))
        : Turns is not null ? SessionTranscript.Join(Turns.Select(t => SessionTranscript.Turn(t.Time ?? Timestamp, t.Role, t.Text)))
        : Threads is not null ? PrThreadTranscript.Join(
            (Description is null ? [] : new[] { PrThreadTranscript.Description(Description) })
            .Concat(Threads.Select(t => PrThreadTranscript.Thread(new PrTranscriptThread(
                t.Status, t.File, t.Line, null, [.. t.Comments.Select(c => new PrTranscriptComment(c.Time ?? Timestamp, c.Author, c.Text))])))))
        : Source == SourceKind.WorkItem ? WorkItemTranscript.Text(
            Description, (Comments ?? []).Select(c => new WorkItemTranscriptComment(c.Time ?? Timestamp, c.Author, c.Text)))
        : Chat is not null ? ChatInput.Write([.. Chat.Messages.Select(m => new ChatLine(m.Author, m.Time, m.Text, m.New, m.Cut, m.Quote))])
        : Meeting is not null ? MeetingInput.Write(Meeting.Subject, Meeting.Start, Meeting.Attendees ?? [], TranscriptPassages.Read(Input!))
        : Input!;
}

/// <summary>The meeting a transcript case is of.</summary>
/// <param name="Start">When it started, with the user's offset.</param>
/// <param name="Attendees">The people invited, by name; none leaves the header's line out.</param>
internal sealed record CaseMeeting(string Subject, DateTimeOffset Start, IReadOnlyList<string>? Attendees = null);

/// <summary>The chat a <c>chat</c> case is.</summary>
/// <param name="Kind">One-to-one, group or meeting chat.</param>
/// <param name="Messages">Its messages in time order: the context and the user's new messages.</param>
internal sealed record CaseChat(ChatKind Kind, IReadOnlyList<CaseChatMessage> Messages);

/// <summary>One message of a chat case.</summary>
/// <param name="Time">When it was sent, with the user's offset.</param>
/// <param name="New">One of the user's new messages, which the extraction reads for steps; the others are context.</param>
/// <param name="Cut">A preview the service cut.</param>
/// <param name="Quote">For a quoted reply, the message it quotes: its author and text, or neither for an earlier message.</param>
internal sealed record CaseChatMessage(string Author, DateTimeOffset Time, string Text, bool New = false, bool Cut = false, ChatQuote? Quote = null);

/// <summary>One turn of a Claude Code or a Codex session case.</summary>
/// <param name="Time">When it was written, with the user's offset; the case's timestamp when it is not given.</param>
internal sealed record CaseTurn(SessionSpeaker Role, string Text, DateTimeOffset? Time = null);

/// <summary>One thread of a pull request review case.</summary>
/// <param name="Status">As ADO's API writes it: <c>active</c>, <c>fixed</c>, <c>wontFix</c>, <c>closed</c>, <c>byDesign</c>, <c>pending</c>.</param>
/// <param name="File">The file the thread is on; none for a thread on the whole pull request.</param>
/// <param name="Line">The line it is on, when it has a file.</param>
internal sealed record CaseThread(string Status, IReadOnlyList<CaseComment> Comments, string? File = null, int? Line = null);

/// <summary>One comment of a pull request review case, or of a work item case.</summary>
/// <param name="Time">When it was published, with the user's offset; the case's timestamp when it is not given.</param>
internal sealed record CaseComment(string Author, string Text, DateTimeOffset? Time = null);

/// <param name="Decisions">
/// For a transcript case, the decisions the meeting took; empty for a meeting
/// that took none. Null checks nothing, as for every case written before. Reported, not gated sets the recall
/// thresholds.
/// </param>
internal sealed record Expected(IReadOnlyList<ExpectedStep> Steps, IReadOnlyList<ExpectedDecision>? Decisions = null);

/// <summary>A decision a transcript case expects.</summary>
/// <param name="Quote">
/// Words of the transcript, as it writes them, that the expected decision rests on. How a decision of the answer is matched
/// to it is the scorer's, written with the implementation.
/// </param>
internal sealed record ExpectedDecision(string Quote);

/// <param name="References">
/// Each must appear, ignoring case, in the matching step's references or in its description.
/// </param>
/// <param name="DueDate">Checked only when set.</param>
/// <param name="OwnerStated">
/// Whether the source states the step's owner; false for something to do whose owner it does not state. Left
/// out of a case, true: every step of a case written is the user's own.
/// </param>
/// <param name="ReferencesAsWritten">
/// References the step must list as the source wrote them, the kind word included (<c>PR 1301</c>, <c>work item 4512</c>,
/// <c>#4630</c>, <c>bug 77</c>, <c>thread 5521</c>): each must appear, ignoring case, in one of the step's references
/// themselves, never only in its description. Null or empty checks nothing.
/// </param>
internal sealed record ExpectedStep(
    ExtractedAction Action,
    ExtractedTrigger Trigger,
    IReadOnlyList<string> References,
    DateOnly? DueDate,
    bool OwnerStated = true,
    IReadOnlyList<string>? ReferencesAsWritten = null);

internal sealed record Corpus(string Label, string Hash, IReadOnlyList<Case> Cases)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    /// <summary>Loads a cases file; the hash is SHA-256 of the file's bytes, so it identifies exactly what ran.</summary>
    public static Corpus Load(string label, string path)
    {
        var bytes = File.ReadAllBytes(path);
        // Decoding as UTF-8 drops a BOM, which the JSON reader would reject.
        var cases = JsonSerializer.Deserialize<List<Case>>(Encoding.UTF8.GetString(bytes).TrimStart('﻿'), Options)
            ?? throw new InvalidOperationException($"{path} holds no cases.");
        foreach (var c in cases)
        {
            // Sessions, PR reviews and work items are measured only as their feeds write them, so such a case cannot carry
            // a text written by hand.
            var problem = c.Source switch
            {
                SourceKind.ClaudeSession when c.Turns is not { Count: > 0 } || c.Input is not null || c.Threads is not null || c.Description is not null
                    || c.Comments is not null || c.Chat is not null =>
                    "is a Claude Code session, so it needs turns and nothing else",
                SourceKind.CodexSession when c.Turns is not { Count: > 0 } || c.Input is not null || c.Threads is not null || c.Description is not null
                    || c.Comments is not null || c.Chat is not null =>
                    "is a Codex session, so it needs turns and nothing else",
                SourceKind.PrReview when c.Threads is not { Count: > 0 } || c.Threads.Any(t => t.Comments.Count == 0) || c.Input is not null || c.Turns is not null
                    || c.Comments is not null || c.Chat is not null =>
                    "is a pull request review, so it needs threads, each with comments, an optional description and nothing else",
                SourceKind.WorkItem when (string.IsNullOrWhiteSpace(c.Description) && c.Comments is not { Count: > 0 }) || c.Input is not null || c.Turns is not null
                    || c.Threads is not null || c.Comments is { Count: 0 } || c.Chat is not null =>
                    "is a work item, so it needs a description, comments or both, and nothing else",
                SourceKind.Chat when c.Chat is not { Messages.Count: > 0 } || !c.Chat.Messages.Any(m => m.New) || c.Input is not null || c.Turns is not null
                    || c.Threads is not null || c.Description is not null || c.Comments is not null =>
                    "is a Teams chat, so it needs its chat, with at least one new message, and nothing else",
                not (SourceKind.ClaudeSession or SourceKind.CodexSession or SourceKind.PrReview or SourceKind.WorkItem or SourceKind.Chat)
                    when c.Input is null || c.Turns is not null || c.Threads is not null || c.Description is not null || c.Comments is not null
                        || c.Chat is not null =>
                    "needs an input and nothing else; only a Claude Code or a Codex session has turns, only a pull request review threads, only a work item comments, and only a chat its messages",
                _ => null,
            };
            if (problem is not null)
            {
                throw new InvalidOperationException($"{path}: case {c.Id} {problem}.");
            }
        }

        return new Corpus(label, Convert.ToHexStringLower(SHA256.HashData(bytes)), cases);
    }
}
