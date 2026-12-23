using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Loom.Core;
using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Suggesting;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Loom.Host;

/// <summary>
/// The MCP adapter over the application layer: one tool per command and query, named after the
/// method (<c>ConfirmCandidateAsync</c> → <c>confirm_candidate</c>). It parses ids and turns a refused command
/// into a tool error; it holds no rule.
/// </summary>
[McpServerToolType]
public sealed class LoomTools(LoomApp app, DaemonInfo info, SettingsOrigin settings)
{
    // ---- Commands ----

    [McpServerTool(Name = "add_source_text")]
    [Description("Hands loom a text the user pasted (meeting notes, a chat, an email) and analyses it at once. The same text pasted again is not analysed again.")]
    public Task<IntakeResult> AddSourceText(
        [Description("The text, as pasted.")] string text,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AddSourceTextAsync(text, cancellationToken));

    [McpServerTool(Name = "add_transcript")]
    [Description("Hands loom the transcript of a meeting, as Teams gives it (WebVTT) or as lines \"Name: text\", with the meeting's subject and start, which are never guessed: ask the user when they are not known. loom keeps the meeting in its meeting memory and analyses it at once: the user's steps become one candidate, other people's commitments are kept as context, and the decisions with their supporting words are kept with the meeting. A meeting loom already holds (same subject and start) is refused with its id; delete it with delete_meeting first to give it again.")]
    public Task<TranscriptIntake> AddTranscript(
        [Description("The transcript, as given.")] string text,
        [Description("The meeting's subject.")] string subject,
        [Description("When the meeting started, with its offset.")] DateTimeOffset start,
        [Description("When the meeting ended, with its offset; relative dates said in it are read from then.")] DateTimeOffset? end = null,
        [Description("The people invited, by name.")] string[]? attendees = null,
        [Description("The calendar event of a meeting whose transcript loom is watching for, from list_meetings' watches: the meeting is linked to it and the watch stops.")] string? @event = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AddTranscriptAsync(text, subject, start, end, Entries(attendees, nameof(attendees)), @event, cancellationToken));

    [McpServerTool(Name = "add_transcript_file")]
    [Description("Hands loom the transcript of a meeting as a file on this PC: a .vtt, .docx (as Teams downloads it, or lines \"Name: text\") or .pdf with a text layer, at most 10 MB. The meeting's subject and start are never read from the file: ask the user for them, or confirm with the user what the file says. loom reads the file into its text, keeps the meeting in its meeting memory and analyses it at once, as add_transcript does; the file itself is not copied. A file loom cannot read, or with no speaker turns, is refused with the reason.")]
    public Task<TranscriptIntake> AddTranscriptFile(
        [Description("The file's full path on this PC.")] string path,
        [Description("The meeting's subject.")] string subject,
        [Description("When the meeting started, with its offset.")] DateTimeOffset start,
        [Description("When the meeting ended, with its offset; relative dates said in it are read from then.")] DateTimeOffset? end = null,
        [Description("The people invited, by name.")] string[]? attendees = null,
        [Description("The calendar event of a meeting whose transcript loom is watching for, from list_meetings' watches: the meeting is linked to it and the watch stops.")] string? @event = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AddTranscriptFileAsync(path, subject, start, end, Entries(attendees, nameof(attendees)), @event, cancellationToken));

    [McpServerTool(Name = "skip_transcript")]
    [Description("Answers \"Skip\" for a meeting whose transcript is missing (a watch of list_meetings in state missing): loom stops looking for it.")]
    public Task<TranscriptWatchSummary> SkipTranscript(
        [Description("The calendar event of the missing transcript, from list_meetings' watches.")] string @event,
        CancellationToken cancellationToken = default) =>
        Run(() => app.SkipTranscriptAsync(@event, cancellationToken));

    [McpServerTool(Name = "fetch_transcript")]
    [Description("Answers \"Take it from Fireflies\" (or \"from Teams\") for a meeting whose transcript is missing (a watch of list_meetings in state missing): loom looks for it once in the source it has not tried, at the next poll. Refused when there is no such source or that source said it does not have the meeting.")]
    public Task<TranscriptWatchSummary> FetchTranscript(
        [Description("The calendar event of the missing transcript, from list_meetings' watches.")] string @event,
        CancellationToken cancellationToken = default) =>
        Run(() => app.FetchTranscriptAsync(@event, cancellationToken));

    [McpServerTool(Name = "delete_meeting")]
    [Description("Deletes a meeting from meeting memory, with its passages, its decisions and what the extraction answered about it. A candidate or plan already made from it stays, and the text can still be in the copies of the database on the disk.")]
    public Task<MeetingSummary> DeleteMeeting(
        [Description("The meeting's id, from list_meetings.")] string meetingId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.DeleteMeetingAsync(Id(meetingId, MeetingId.Parse, "meeting"), cancellationToken));

    [McpServerTool(Name = "retry_excerpt")]
    [Description("Analyses again an excerpt whose analysis failed (status not_analysed).")]
    public Task<IntakeResult> RetryExcerpt(
        [Description("The excerpt's id.")] string excerptId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.RetryExcerptAsync(Id(excerptId, ExcerptId.Parse, "excerpt"), cancellationToken));

    [McpServerTool(Name = "confirm_candidate")]
    [Description("Confirms a candidate plan, optionally applying changes to its steps first. Set alreadyDone only when the candidate was right and the user has since done all of it: the commitment was still open when the source was written (the plan's sourceTimestamp) and every step is finished now. The plan is kept, confirmed with every step done, and counted as a correct extraction reached late. If some steps are still open, confirm without alreadyDone. If the source itself already reported the work as finished, the candidate was wrong: use reject_candidate with already_done. If the user says only that it is already done, ask when the work was done.")]
    public Task<Plan> ConfirmCandidate(
        [Description("The candidate's plan id.")] string planId,
        [Description("Changes to apply before confirming.")] StepChangeInput[]? changes = null,
        [Description("Ids of steps to remove before confirming.")] string[]? removedSteps = null,
        [Description("True when every step was done by the user after the source was written and before this answer.")] bool alreadyDone = false,
        [Description("An optional note, kept with the answer. With alreadyDone, say when the work was done.")] string? note = null,
        [Description("Bindings of the candidate's conditions; a condition left out is \"I will tell you\".")] ConditionBindingInput[]? bindings = null,
        [Description("For each step marked ownerNotStated, the user's answer to \"yours, someone else's (who?), or nobody's?\": option mine, someone_else with the person's name, or nobody. A step left out stays \"owner not stated\" and is asked about in the digest; it never becomes the user's by default.")] StepAnswerInput[]? owners = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.ConfirmCandidateAsync(
            Id(planId, PlanId.Parse, "plan"),
            changes is null && removedSteps is null && bindings is null && owners is null ? null : Edit(changes, removedSteps, bindings, owners),
            alreadyDone,
            note,
            cancellationToken));

    [McpServerTool(Name = "edit_candidate")]
    [Description("Changes a candidate's steps; it stays a candidate. A step that waited on a removed step waits on what the removed step waited on.")]
    public Task<Plan> EditCandidate(
        [Description("The candidate's plan id.")] string planId,
        [Description("Per-step changes; a field left out is not changed.")] StepChangeInput[]? changes = null,
        [Description("Ids of steps to remove.")] string[]? removedSteps = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.EditCandidateAsync(Id(planId, PlanId.Parse, "plan"), Edit(changes, removedSteps), cancellationToken));

    [McpServerTool(Name = "merge_candidates")]
    [Description("Merges two or more candidates waiting for an answer that are one commitment into one. The candidate whose source was written first stays, with its source, and takes a copy of the others' steps after its own, with their triggers; the others are closed as merged into it and never come back. Plans already confirmed are not merged. Returns the plan that stays.")]
    public Task<Plan> MergeCandidates(
        [Description("The candidates' plan ids, two or more.")] string[] planIds,
        CancellationToken cancellationToken = default) =>
        Run(() => app.MergeCandidatesAsync([.. (Entries(planIds, nameof(planIds)) ?? []).Select(p => Id(p, PlanId.Parse, "plan"))], cancellationToken));

    [McpServerTool(Name = "reject_candidate")]
    [Description("Rejects a candidate that was wrong when its source was written. The same source content never yields it again. A candidate that was right and that the user has since done is not rejected: use confirm_candidate with alreadyDone.")]
    public Task<Plan> RejectCandidate(
        [Description("The candidate's plan id.")] string planId,
        [Description("Why the candidate is wrong. already_done is for a source that itself reports the work as finished; work done after the source was written is confirm_candidate with alreadyDone.")] RejectionReason reason,
        [Description("An optional note.")] string? note = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.RejectCandidateAsync(Id(planId, PlanId.Parse, "plan"), reason, note, cancellationToken));

    [McpServerTool(Name = "edit_step")]
    [Description("Changes a pending or due step of a confirmed plan: its description, the time it is due (replacing its triggers but its wait on other steps), or how often it is asked about again until done.")]
    public Task<Plan> EditStep(
        [Description("The step's id.")] string stepId,
        [Description("A new description.")] string? description = null,
        [Description("A time the step is due.")] DateTimeOffset? dueAt = null,
        [Description("Ask again every this many minutes until the step is done; 0 removes the recurrence.")] int? recurrenceMinutes = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.EditStepAsync(
            Id(stepId, StepId.Parse, "step"),
            new StepEdit(description, dueAt, recurrenceMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null),
            cancellationToken));

    [McpServerTool(Name = "drop_step")]
    [Description("Drops a pending or due step of a confirmed plan; it is never proposed again, and a step waiting on it no longer waits. Dropping the pending steps of a plan overtaken by events closes it.")]
    public Task<Plan> DropStep(
        [Description("The step's id.")] string stepId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.DropStepAsync(Id(stepId, StepId.Parse, "step"), cancellationToken));

    [McpServerTool(Name = "mark_step_done")]
    [Description("Marks a step of a confirmed plan done; the steps waiting on it become due at once.")]
    public Task<Plan> MarkStepDone(
        [Description("The step's id.")] string stepId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.MarkStepDoneAsync(Id(stepId, StepId.Parse, "step"), cancellationToken));

    [McpServerTool(Name = "bind_condition")]
    [Description("Binds a condition of a step, or replaces a PR or work item trigger named by its condition text, to a time, a PR completed, a work item reaching a state, several of these (all must hold), or back to \"I will tell you\" when none is given. A PR or work item the plan has not resolved is looked up now; if it cannot be found, nothing is changed. The step keeps the condition's text.")]
    public Task<Plan> BindCondition(
        [Description("The step's id.")] string stepId,
        [Description("The condition's text, as the step shows it.")] string condition,
        [Description("The time the condition stands for.")] DateTimeOffset? at = null,
        [Description("A PR the condition waits to be completed, as a reference is written (\"PR 7101\").")] string? pullRequest = null,
        [Description("A work item the condition waits on, as a reference is written (\"work item 4512\").")] string? workItem = null,
        [Description("The state the work item must reach, one of its type's states; leave out for the state preselected from the Completed category.")] string? state = null,
        [Description("True to bind the condition to mentions of the user: every new mention in the PR threads loom reads is checked against it, and a match is asked about; the condition is met only on the user's yes.")] bool mentions = false,
        CancellationToken cancellationToken = default) =>
        Run(() => app.BindConditionAsync(
            new ConditionBinding(Id(stepId, StepId.Parse, "step"), condition, at, pullRequest, workItem, state, mentions), cancellationToken));

    [McpServerTool(Name = "add_private_item")]
    [Description("Adds a private item: a reminder of the user's own, from their text, that colleagues never see and loom never writes to a shared system. It is a confirmed plan of one step, due at the time given, or at once when none is given, and it reminds like any other step.")]
    public Task<Plan> AddPrivateItem(
        [Description("What to be reminded of, in the user's words.")] string text,
        [Description("When the reminder is due; leave out for at once.")] DateTimeOffset? dueAt = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AddPrivateItemAsync(text, dueAt, cancellationToken));

    [McpServerTool(Name = "capture")]
    [Description("Writes down one line of the user's own as a private item, as loom's capture box does, in Italian or English: a time (\"domani alle 10\", \"friday\", \"3/12\", \"in 2 hours\") reminds then; \"when PR 7101 is merged\" or \"quando il bug 4512 è chiuso\" waits on that PR or work item; \"dopo la riunione con Ele\" or \"after the call with Ele\" waits on the end of the next meeting of today with that person, and the answer may offer to remember the name (add_person does it); with no such meeting today it is a condition, and loom looks for the meeting in the next 7 days and asks about it in the digest; any other clause opened by when, once, after, quando, dopo, appena is a condition asked about in the digest. The line is kept as typed. Answers what was saved and the reading in words; say it to the user. A line with no date follows the user's setting: due in the next digest, refused until a time is given, or kept on the list with no reminder.")]
    public Task<Captured> Capture(
        [Description("The line, as the user wrote it.")] string text,
        [Description("A quick time the user picked instead of the time in the line: this_afternoon, tomorrow, monday or in_a_week.")] QuickTime? quick = null,
        [Description("True to keep a line with no date on the user's list with no reminder.")] bool noReminder = false,
        [Description("The id of the suggestion the line acts on, from list_suggestions: saved, the suggestion is acted on and points to the private item made. Refused, with nothing saved, for a suggestion not open.")] string? suggestion = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.CaptureAsync(
            text, quick, noReminder, image: null, meeting: null, suggestion is null ? null : Id(suggestion, SuggestionId.Parse, "suggestion"), cancellationToken));

    [McpServerTool(Name = "ignore_suggestion")]
    [Description("Ignores an open suggestion. Once the user has ignored 8 suggestions of one type (the setting Suggestions:HideAfterIgnored) with none of that type acted on between them, the type is hidden from the panel's default view; list_suggestions says which types are hidden. Refused for a suggestion already acted on or ignored. Answers list_suggestions' default view after the change.")]
    public Task<SuggestionList> IgnoreSuggestion(
        [Description("The suggestion's id, from list_suggestions.")] string suggestionId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.IgnoreSuggestionAsync(Id(suggestionId, SuggestionId.Parse, "suggestion"), cancellationToken));

    [McpServerTool(Name = "show_suggestion_type")]
    [Description("Shows a hidden suggestion type again: its open suggestions are back in the panel's default view at once, and its count of ignored suggestions starts again from now. Refused for a type that is not hidden. Answers list_suggestions' default view after the change.")]
    public Task<SuggestionList> ShowSuggestionType(
        [Description("The type, as list_suggestions gives it under hidden (\"pasted_text:note\").")] string type,
        CancellationToken cancellationToken = default) =>
        Run(() => app.ShowSuggestionTypeAsync(type, cancellationToken));

    [McpServerTool(Name = "answer_decision")]
    [Description("Answers a decision once, with one of its options for each step it asks about that is still due; postpone with a number from 1 to 99 and a unit, hours, days or months; \"mark this step done?\" and \"change this step?\" are answered yes or no; \"yours, someone else's (who?), or nobody's?\" mine, someone_else with the person's name, or nobody; \"is it this meeting?\" yes for the first meeting, other_meeting with the id of another it offers, or no to keep the condition.")]
    public Task<Decision> AnswerDecision(
        [Description("The decision's id.")] string decisionId,
        [Description("One answer per step.")] StepAnswerInput[] answers,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AnswerDecisionAsync(
            Id(decisionId, DecisionId.Parse, "decision"),
            [.. (Entries(answers, nameof(answers)) ?? []).Select(Answer)],
            cancellationToken));

    [McpServerTool(Name = "defer_decision")]
    [Description("Defers an open decision (\"later\"); it stays answerable and is listed with the deferred ones.")]
    public Task<Decision> DeferDecision(
        [Description("The decision's id.")] string decisionId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.DeferDecisionAsync(Id(decisionId, DecisionId.Parse, "decision"), cancellationToken));

    [McpServerTool(Name = "undo_answer")]
    [Description("Undoes an answer given on a card of the flyout or the panel since the last digest: what it changed is put back as it was, a merge included. Refused, changing nothing, when a later answer changed the same plan or decision (undo that one first, as the error names it), or when the answer is older than the last digest or already undone.")]
    public Task<AnswerRecord> UndoAnswer(
        [Description("The answer's id.")] string answerId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.UndoAnswerAsync(Id(answerId, AnswerId.Parse, "answer"), cancellationToken));

    [McpServerTool(Name = "resurface_decision")]
    [Description("Puts a deferred decision back among the open ones, so that it is asked again.")]
    public Task<Decision> ResurfaceDecision(
        [Description("The decision's id.")] string decisionId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.ResurfaceDecisionAsync(Id(decisionId, DecisionId.Parse, "decision"), cancellationToken));

    [McpServerTool(Name = "retry_mentions")]
    [Description("Checks again, at once, the mentions whose check failed (status not_analysed, counted by get_status), against the conditions bound to mentions.")]
    public Task<IReadOnlyList<Mention>> RetryMentions(CancellationToken cancellationToken) =>
        Run(() => app.RetryMentionsAsync(cancellationToken));

    [McpServerTool(Name = "add_person")]
    [Description("Adds a person to the user's own list, which loom uses to find a meeting with someone a line names (\"after the meeting with Ele\"): an alias of one word as the user types it, unique ignoring case, the person's name, given name first, and their e-mail address.")]
    public Task<Person> AddPerson(
        [Description("The one word the user types for the person, e.g. Ele.")] string alias,
        [Description("The person's name, given name first.")] string name,
        [Description("The person's e-mail address.")] string address,
        CancellationToken cancellationToken = default) =>
        Run(() => app.AddPersonAsync(alias, name, address, cancellationToken));

    [McpServerTool(Name = "edit_person")]
    [Description("Changes a person of the user's list; a field left out is not changed. The alias stays one word, unique ignoring case.")]
    public Task<Person> EditPerson(
        [Description("The person's id, from list_people.")] string personId,
        [Description("A new alias.")] string? alias = null,
        [Description("A new name.")] string? name = null,
        [Description("A new e-mail address.")] string? address = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.EditPersonAsync(Id(personId, PersonId.Parse, "person"), alias, name, address, cancellationToken));

    [McpServerTool(Name = "remove_person")]
    [Description("Removes a person from the user's list. Steps already waiting on a meeting with them keep it.")]
    public Task<Person> RemovePerson(
        [Description("The person's id, from list_people.")] string personId,
        CancellationToken cancellationToken = default) =>
        Run(() => app.RemovePersonAsync(Id(personId, PersonId.Parse, "person"), cancellationToken));

    // ---- Queries ----

    [McpServerTool(Name = "list_people", ReadOnly = true)]
    [Description("The user's own list of people, by alias, each with its id, alias, name and e-mail address; with search, those whose alias, name or address contains it, ignoring case.")]
    public Task<IReadOnlyList<Person>> ListPeople(
        [Description("Text to look for in the alias, name or address; leave out for everyone.")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.ListPeopleAsync(search, cancellationToken));

    [McpServerTool(Name = "list_meetings", ReadOnly = true)]
    [Description("The meetings of meeting memory, latest start first, each with its id, subject, start and end, its attendees, where its transcript came from, and how many passages and decisions it holds; and the meetings of the calendar whose Teams transcript loom is still waiting for or found missing, each with its event, subject, start, end, attendees, state and tries.")]
    public Task<MeetingList> ListMeetings(CancellationToken cancellationToken) =>
        Run(() => app.ListMeetingsAsync(cancellationToken));

    [McpServerTool(Name = "get_meeting", ReadOnly = true)]
    [Description("One meeting of meeting memory: its subject, start, end and attendees, where its transcript came from, how many passages it holds, the decisions taken in it each with the words of the transcript that support it and the number of its passage, how many decisions were dropped because their words were not found, the commitments of other people, and the candidate or plan made from it.")]
    public Task<MeetingDetail> GetMeeting(
        [Description("The meeting's id, from list_meetings.")] string meetingId,
        CancellationToken cancellationToken = default) =>
        Run(async () => await app.GetMeetingAsync(Id(meetingId, MeetingId.Parse, "meeting"), cancellationToken).ConfigureAwait(false)
            ?? throw new LoomCommandException($"There is no meeting {meetingId}."));

    [McpServerTool(Name = "search_meetings", ReadOnly = true)]
    [Description("Searches meeting memory by words, with no LLM call: the words of the query, less common English and Italian words, each matched as the start of a word, ranked by relevance. Answers the terms searched and the meetings found, latest first, each with its id, subject and start, the 8 best passages found in it with the passage before and after each as context (context true), each passage with its number, speaker, offset and text, and every decision the meeting holds with its supporting words and the number of its passage. No meeting when nothing is found. Also searches the words of meeting memory one letter apart from a word of the query of at least 4 characters (another spelling of a name, a typing slip): variants lists, for each word of the query that has any, the words also searched; the passages the query's own words find come first, and a passage found only by such a word takes a place of the 8 they leave free.")]
    public Task<MeetingSearchResult> SearchMeetings(
        [Description("The words to look for, or the user's question as asked.")] string query,
        CancellationToken cancellationToken = default) =>
        Run(() => app.SearchMeetingsAsync(query, cancellationToken));

    [McpServerTool(Name = "recall", ReadOnly = true)]
    [Description("Answers a question about past meetings from meeting memory: one LLM call turns the question into search terms in English and Italian, the search of search_meetings runs on the question's own words and those terms, then one LLM call over the passages it found. Answers covered (false when no meeting covers the question: say so rather than answering from general knowledge; null when the call failed), the findings latest meeting first, each with the meeting's id, subject and start, the passage's number, speaker and offset, the decision in the model's words, the words of the passage that support it, and superseded when a later meeting changed it; found, what the search found, to read when the call failed (status and detail say how), its terms listing every term searched and its variants the words one letter apart from the question's own words also searched; and rewrite, how the turning into search terms ended (status, detail) and the terms it added, the search running on the question's own words alone when it failed.")]
    public Task<RecallAnswer> Recall(
        [Description("The user's question, as asked.")] string question,
        CancellationToken cancellationToken = default) =>
        Run(() => app.RecallAsync(question, cancellationToken));

    [McpServerTool(Name = "list_mentions", ReadOnly = true)]
    [Description("Every comment that mentions the user in the PR threads loom reads, oldest first, with its status; every condition bound to mentions it was checked against, and whether it matched; and every call made to the LLM provider to check them, with its outcome, tokens and cost.")]
    public Task<MentionList> ListMentions(CancellationToken cancellationToken) =>
        Run(() => app.ListMentionsAsync(cancellationToken));

    [McpServerTool(Name = "list_answers", ReadOnly = true)]
    [Description("The answers given on cards of the flyout or the panel since the last digest and not undone, newest first, each with its id (for undo_answer), the kind and id of its card, what the card was about and the option taken.")]
    public Task<IReadOnlyList<FlyoutAnswer>> ListAnswers(CancellationToken cancellationToken) =>
        Run(() => app.ListAnswersAsync(cancellationToken));

    [McpServerTool(Name = "list_decisions", ReadOnly = true)]
    [Description("The decisions not yet answered (open, presented or deferred), oldest first, each with its steps, the trigger that fired and the options per step.")]
    public Task<IReadOnlyList<Decision>> ListDecisions(CancellationToken cancellationToken) =>
        Run(() => app.ListDecisionsAsync(cancellationToken));

    [McpServerTool(Name = "list_candidates", ReadOnly = true)]
    [Description("The open candidate plans, oldest first.")]
    public Task<IReadOnlyList<Plan>> ListCandidates(CancellationToken cancellationToken) =>
        Run(() => app.ListCandidatesAsync(cancellationToken));

    [McpServerTool(Name = "list_plans", ReadOnly = true)]
    [Description("The confirmed plans, oldest first.")]
    public Task<IReadOnlyList<Plan>> ListPlans(CancellationToken cancellationToken) =>
        Run(() => app.ListPlansAsync(cancellationToken));

    [McpServerTool(Name = "get_plan", ReadOnly = true)]
    [Description("One plan, whatever its status, with its history.")]
    public Task<PlanDetail> GetPlan(
        [Description("The plan id.")] string planId,
        CancellationToken cancellationToken = default) =>
        Run(async () => await app.GetPlanAsync(Id(planId, PlanId.Parse, "plan"), cancellationToken).ConfigureAwait(false)
            ?? throw new LoomCommandException($"There is no plan {planId}."));

    [McpServerTool(Name = "list_excerpts", ReadOnly = true)]
    [Description("Every text handed to loom, oldest first, with its analysis status.")]
    public Task<IReadOnlyList<Excerpt>> ListExcerpts(CancellationToken cancellationToken) =>
        Run(() => app.ListExcerptsAsync(cancellationToken));

    [McpServerTool(Name = "list_analyses", ReadOnly = true)]
    [Description("What loom kept about the analysis of one text handed to loom. The analyses: every answer the extraction gave, oldest first, with when, the prompt version, the model the service reported, the steps, suggestions and commitments by others as returned, and the steps not proposed because each equals one already proposed from the same source. The provider calls: every call made to the LLM provider for the text, oldest first, whatever its outcome, with when, the operation, the provider and how it is billed, the outcome, the reported model, the tokens the service reported (null when not reported) and the reported cost. For finding out afterwards why a text yielded nothing and what it cost.")]
    public Task<ExcerptAnalyses> ListAnalyses(
        [Description("The excerpt id, as list_excerpts gives it.")] string excerptId,
        CancellationToken cancellationToken = default) =>
        Run(async () => await app.ListAnalysesAsync(Id(excerptId, ExcerptId.Parse, "excerpt"), cancellationToken).ConfigureAwait(false)
            ?? throw new LoomCommandException($"There is no excerpt {excerptId}."));

    [McpServerTool(Name = "list_suggestions", ReadOnly = true)]
    [Description("Things the sources suggest tracking that nobody committed to. Without state, what the panel's Suggestions tab shows: the open suggestions of the last 14 days whose type is not hidden, newest first. With state, every suggestion in it, newest first: open (older ones and those of hidden types included, still answerable by id), acted (each with the plan made of it) or ignored. Each with its id, type, the type in words, text, where it came from and when, its excerpt, state and answer time. Always the types hidden now, each with how many of its suggestions were ignored and since when it is hidden. To act on a suggestion, capture a line with its id; to drop it, ignore_suggestion.")]
    public Task<SuggestionList> ListSuggestions(
        [Description("open, acted or ignored; leave out for the panel's default view.")] SuggestionState? state = null,
        CancellationToken cancellationToken = default) =>
        Run(() => app.ListSuggestionsAsync(state, cancellationToken));

    [McpServerTool(Name = "get_status", ReadOnly = true)]
    [Description("The daemon's version and start time, the noise counts of the last 7 and 30 days (flyouts shown, answered later and dismissed included), the texts waiting for analysis, when the last poll ended, the sources whose last read failed, the calls made to the LLM provider in the last 7 and 30 days per provider and model: how many, the tokens (input not read from cache, read from cache, written to cache, output), the cost the provider reported and how the provider is billed (a plan's cost is an API-equivalent, not money spent), and whether the meeting rule is active (never without a calendar, before its first read, or while it is not available: flyouts may then come during meetings), with when the calendar was last read, and where the settings come from: loom's store, or loom.json with the reason when loom fell back to the file.")]
    public Task<StatusAnswer> GetStatus(CancellationToken cancellationToken) =>
        Run(async () =>
        {
            var status = await app.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            return new StatusAnswer(
                info.Version, info.StartedAt, status.Noise, status.ExcerptsPending, status.ExcerptsNotAnalysed, status.LastPollAt, status.FailingSources,
                status.ProviderCalls, status.MeetingHoldActive, status.MentionsNotAnalysed, status.CalendarReadAt, settings);
        });

    private static CandidateEdit Edit(
        StepChangeInput[]? changes, string[]? removedSteps, ConditionBindingInput[]? bindings = null, StepAnswerInput[]? owners = null) => new(
        [.. (Entries(changes, nameof(changes)) ?? []).Select(c => new StepChange(
            Id(c.StepId, StepId.Parse, "step"), c.Description, c.Action, Entries(c.References, "references"), c.DueAt))],
        [.. (Entries(removedSteps, nameof(removedSteps)) ?? []).Select(s => Id(s, StepId.Parse, "step"))],
        bindings is null
            ? null
            : [.. Entries(bindings, nameof(bindings)).Select(b => new ConditionBinding(Id(b.StepId, StepId.Parse, "step"), b.Condition, b.At, b.PullRequest, b.WorkItem, b.State, b.Mentions))],
        owners is null ? null : [.. Entries(owners, nameof(owners)).Select(Answer)]);

    // Omitted lists keep their meaning; a supplied list may contain no null entry.
    [return: NotNullIfNotNull(nameof(entries))]
    private static T[]? Entries<T>(T[]? entries, string parameter) where T : class
    {
        if (entries is not null && Array.Exists(entries, entry => entry is null))
        {
            throw new LoomCommandException($"The {parameter} parameter contains a null entry.");
        }

        return entries;
    }

    private static StepAnswer Answer(StepAnswerInput answer)
    {
        var step = Id(answer.StepId, StepId.Parse, "step");
        try
        {
            return new(step, answer.Option, answer.Person, answer.Postponed(), answer.Meeting);
        }
        catch (FormatException ex)
        {
            throw new LoomCommandException(ex.Message, ex);
        }
    }

    private static T Id<T>(string? text, Func<string, T> parse, string what)
    {
        try
        {
            return parse(text ?? string.Empty);
        }
        catch (FormatException)
        {
            throw new LoomCommandException($"\"{text}\" is not a {what} id.");
        }
    }

    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (LoomCommandException ex)
        {
            // The message reaches the client as the tool's error text.
            throw new McpException(ex.Message, ex);
        }
    }
}

/// <summary>Changes to one step, as MCP receives them.</summary>
public sealed record StepChangeInput(
    [property: Description("The step's id.")] string StepId,
    [property: Description("A new description.")] string? Description = null,
    [property: Description("A new action.")] StepAction? Action = null,
    [property: Description("New references, replacing the old ones.")] string[]? References = null,
    [property: Description("A time the step is due; it replaces the step's triggers except its wait on other steps.")] DateTimeOffset? DueAt = null);

/// <summary>The binding of one condition, as MCP receives it.</summary>
public sealed record ConditionBindingInput(
    [property: Description("The step's id.")] string StepId,
    [property: Description("The condition's text, or the condition text of a PR or work item trigger, as the step shows it.")] string Condition,
    [property: Description("The time the condition stands for.")] DateTimeOffset? At = null,
    [property: Description("A PR the condition waits to be completed, as a reference is written (\"PR 7101\"); one the plan has not resolved is looked up when confirming.")] string? PullRequest = null,
    [property: Description("A work item the condition waits on, as a reference is written (\"work item 4512\").")] string? WorkItem = null,
    [property: Description("The state the work item must reach, one of its type's states; leave out for the state preselected from the Completed category.")] string? State = null,
    [property: Description("True to bind the condition to mentions of the user; the condition is met only on the user's yes to a match.")] bool Mentions = false);

/// <summary>The answer for one step of a decision, as MCP and the tray receive it.</summary>
public sealed record StepAnswerInput(
    [property: Description("The step's id.")] string StepId,
    [property: Description("The option picked for the step.")] DecisionOptionKind Option,
    [property: Description("With someone_else, whose step it is; left out for every other option.")] string? Person = null,
    [property: Description("With postpone, how many units, from 1 to 99; left out for every other option.")] int? Amount = null,
    [property: Description("With postpone, the unit: hours, days or months; left out for every other option.")] PostponeUnit? Unit = null,
    [property: Description("With other_meeting, the id of the meeting the decision offers (its options name each); left out for every other option.")] string? Meeting = null)
{
    /// <summary>
    /// For postpone, the number and the unit as the core takes them; null for every other option, which carries
    /// none.
    /// </summary>
    /// <exception cref="FormatException">Postpone lacks a number from 1 to 99 or a unit.</exception>
    public Postponement? Postponed() => Option == DecisionOptionKind.Postpone ? Postponement.Of(Amount, Unit) : null;
}

/// <summary>What <c>get_status</c> answers.</summary>
public sealed record StatusAnswer(
    string Version,
    DateTimeOffset StartedAt,
    NoiseCounts Noise,
    int ExcerptsPending,
    int ExcerptsNotAnalysed,
    DateTimeOffset? LastPollAt,
    IReadOnlyList<SourceHealth> FailingSources,
    ProviderCallWindows ProviderCalls,
    bool MeetingHoldActive,
    int MentionsNotAnalysed,
    DateTimeOffset? CalendarReadAt,
    SettingsOrigin Settings);

/// <summary>
/// The JSON of the MCP surface: camelCase, enum values as snake_case strings, ids as strings, a trigger as an object
/// with a <c>kind</c>, and a resolved reference without its tracker's locator, a watched trigger without its watermark.
/// </summary>
public static class LoomJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { TriggerKinds, NoLocator } },
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        options.Converters.Add(new TextConverter<PlanId>(PlanId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<StepId>(StepId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<ExcerptId>(ExcerptId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<DecisionId>(DecisionId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<MentionId>(MentionId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<AnswerId>(AnswerId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<ImageId>(ImageId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<PersonId>(PersonId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<MeetingId>(MeetingId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<MeetingDecisionId>(MeetingDecisionId.Parse, v => v.ToString()));
        options.Converters.Add(new TextConverter<SuggestionId>(t => new SuggestionId(Guid.Parse(t)), v => v.ToString()));
        options.Converters.Add(new TextConverter<SourceKey>(t => new SourceKey(t), v => v.Value));
        options.Converters.Add(new TextConverter<OwnerId>(t => new OwnerId(t), v => v.Value));
        options.MakeReadOnly();
        return options;
    }

    // A resolved reference shows its tracker, kind, display form and title. The locator is the tracker's own
    // address, read only by the store and the adapter, so it is left out here
    // rather than marked in the core, which knows nothing of JSON.
    // A watched trigger's watermark is its tracker's read position, opaque to the core for the same reason, so it is left
    // out too.
    private static void NoLocator(JsonTypeInfo info)
    {
        var hidden = info.Type == typeof(ResolvedReference) ? nameof(ResolvedReference.Locator)
            : typeof(WatchedTrigger).IsAssignableFrom(info.Type) ? nameof(WatchedTrigger.Watermark)
            : null;
        if (hidden is null)
        {
            return;
        }

        foreach (var property in info.Properties.Where(p => p.AttributeProvider is PropertyInfo { Name: var name } && name == hidden).ToList())
        {
            info.Properties.Remove(property);
        }
    }

    private static void TriggerKinds(JsonTypeInfo info)
    {
        if (info.Type != typeof(Trigger))
        {
            return;
        }

        info.PolymorphismOptions = new JsonPolymorphismOptions
        {
            TypeDiscriminatorPropertyName = "kind",
            DerivedTypes =
            {
                new JsonDerivedType(typeof(AfterStepTrigger), "after_step"),
                new JsonDerivedType(typeof(TimeTrigger), "time"),
                new JsonDerivedType(typeof(UserAssertedTrigger), "user_asserted"),
                new JsonDerivedType(typeof(PullRequestTrigger), "pr_completed"),
                new JsonDerivedType(typeof(WorkItemStateTrigger), "work_item_state"),
                new JsonDerivedType(typeof(MeetingTrigger), "meeting"),
            },
        };
    }

    private sealed class TextConverter<T>(Func<string, T> parse, Func<T, string> format) : JsonConverter<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            parse(reader.GetString() ?? throw new JsonException($"A {typeof(T).Name} must be a string."));

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(format(value));
    }
}
