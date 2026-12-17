using FsCheck.Xunit;
using Loom.Core.Application;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Core.Tests;

/// <summary>
/// Isolation as a property: two owners over one store, random commands on both, and no read
/// of one ever returns an id of the other. Texts come from a pool of three, so that both owners paste the same
/// text and their source keys collide on purpose.
/// </summary>
public sealed class IsolationProperties
{
    private static readonly string[] Texts = ["I will write the ADR.", "Luca reruns the load test, I open the item.", "Book the review."];

    [Property(MaxTest = 40)]
    public async Task No_read_of_one_owner_returns_an_id_of_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.With(
            steps: [Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it")],
            suggestions: ["A retention dashboard"]));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        var pasted = new Dictionary<LoomApp, HashSet<string>> { [anna] = [], [dario] = [] };

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 3)
            {
                case 0:
                    var text = Texts[(op >> 3) % Texts.Length];
                    var result = await app.AddSourceTextAsync(text, ct);
                    Assert.Equal(!pasted[app].Add(text), result.AlreadySeen);
                    break;
                case 1 when FirstOf(await app.ListCandidatesAsync(ct)) is { } candidate:
                    await app.ConfirmCandidateAsync(candidate.Id, null, ct);
                    break;
                case 2 when FirstOf(await app.ListCandidatesAsync(ct)) is { } candidate:
                    await app.RejectCandidateAsync(candidate.Id, RejectionReason.Other, null, ct);
                    break;
                case 3 when FirstOf(await app.ListCandidatesAsync(ct)) is { } candidate:
                    await app.EditCandidateAsync(candidate.Id, new CandidateEdit([new StepChange(candidate.Steps[0].Id, Description: "edited")], []), ct);
                    break;
            }

            time.Advance(TimeSpan.FromMinutes(1));
        }

        var seenByAnna = await EveryIdReadByAsync(anna, ct);
        var seenByDario = await EveryIdReadByAsync(dario, ct);

        Assert.Empty(seenByAnna.Intersect(seenByDario));
        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            foreach (var plan in (await other.ListCandidatesAsync(ct)).Concat(await other.ListPlansAsync(ct)))
            {
                Assert.Null(await reader.GetPlanAsync(plan.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.ConfirmCandidateAsync(plan.Id, null, ct));
            }

            foreach (var excerpt in await other.ListExcerptsAsync(ct))
            {
                Assert.Null(await reader.ListAnalysesAsync(excerpt.Id, ct));
            }
        }

        // The provider calls join the property. Their totals carry no id, so each
        // owner's totals must count the calls of its own extractions, one per text it pasted first, and none of the other's.
        foreach (var app in new[] { anna, dario })
        {
            Assert.Equal(pasted[app].Count, (await app.GetStatusAsync(ct)).ProviderCalls.Last30Days.Sum(t => t.Calls));
        }
    }

    /// <summary>
    /// The decisions and the step commands join the property: random
    /// confirmations, polls and answers on both owners, then no decision of one is listed by the other, and no command of
    /// one reaches a decision or a step of the other.
    /// </summary>
    [Property(MaxTest = 30)]
    public async Task No_decision_or_step_of_one_owner_is_read_or_changed_by_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.Plan(
            Extracted.Manual("Write the ADR"),
            Extracted.OnDate("Send it", new DateOnly(2026, 11, 5)),
            Extracted.OnConditions("Review it", "Anna is back")));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        var pasted = 0;

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            try
            {
                switch ((op >> 1) & 3)
                {
                    case 0:
                        var result = await app.AddSourceTextAsync("Text " + (pasted++).ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                        await app.ConfirmCandidateAsync(result.Candidate!.Value, null, ct);
                        break;
                    case 1:
                        time.Advance(TimeSpan.FromHours(6));
                        await app.RunPollAsync(ct);
                        break;
                    case 2 when (await app.ListDecisionsAsync(ct)) is [var decision, ..]:
                        await app.AnswerDecisionAsync(
                            decision.Id, [.. decision.Steps.Select(s => new Loom.Core.Decisions.StepAnswer(s, decision.Options.First(o => o.Step == s).Kind))], ct);
                        break;
                    case 3 when (await app.ListDecisionsAsync(ct)) is [var decision, ..]:
                        await app.DeferDecisionAsync(decision.Id, ct);
                        break;
                }
            }
            catch (LoomCommandException)
            {
                // Refused, and so changed nothing: an answer that no longer fits a step done meanwhile.
            }
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = await reader.ListDecisionsAsync(ct);
            var plans = (await reader.ListPlansAsync(ct)).Select(p => p.Id).ToHashSet();
            Assert.All(mine, d => Assert.Contains(Assert.NotNull(d.Plan), plans));
            var theirs = await other.ListDecisionsAsync(ct);
            Assert.Empty(mine.Select(d => d.Id).Intersect(theirs.Select(d => d.Id)));
            foreach (var decision in theirs)
            {
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.AnswerDecisionAsync(decision.Id, [], ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.DeferDecisionAsync(decision.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.ResurfaceDecisionAsync(decision.Id, ct));
            }

            foreach (var step in (await other.ListPlansAsync(ct)).SelectMany(p => p.Steps))
            {
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.MarkStepDoneAsync(step.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.DropStepAsync(step.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.EditStepAsync(step.Id, new StepEdit("changed"), ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.BindConditionAsync(new ConditionBinding(step.Id, "Anna is back"), ct));
            }
        }
    }

    /// <summary>
    /// The flyout and the tray's reports join the property: random
    /// confirmations, polls, flyouts shown, deferred and dismissed on both owners, then no flyout of one shows a decision,
    /// plan or excerpt of the other, and a report of one naming the other's decisions changes none of them.
    /// Some candidates are left waiting, and no digest of one shows a candidate of the other.
    /// </summary>
    [Property(MaxTest = 30)]
    public async Task No_flyout_of_one_owner_shows_a_decision_of_the_other_and_no_report_of_one_changes_one(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.Plan(
            Extracted.Manual("Write the ADR"),
            Extracted.OnDate("Send it", new DateOnly(2026, 11, 5)),
            Extracted.OnConditions("Review it", "Anna is back")));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        var pasted = 0;

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 3)
            {
                case 0:
                    var result = await app.AddSourceTextAsync("Text " + (pasted++).ToString(System.Globalization.CultureInfo.InvariantCulture), ct);

                    // A candidate left waiting is a card of every digest.
                    if ((op & 8) == 0)
                    {
                        await app.ConfirmCandidateAsync(result.Candidate!.Value, null, ct);
                    }

                    break;
                case 1:
                    time.Advance(TimeSpan.FromHours(7));
                    await app.RunPollAsync(ct);
                    break;
                case 2 when await app.GetFlyoutAsync(ct) is { } flyout:
                    await app.FlyoutShownAsync(CoreHarness.ReportOf(flyout), ct);
                    break;
                case 3 when await app.GetFlyoutAsync(ct) is { } flyout:
                    await ((op & 8) == 0 ? app.FlyoutLaterAsync(CoreHarness.ReportOf(flyout), ct) : app.FlyoutDismissedAsync(CoreHarness.ReportOf(flyout), ct));
                    break;
            }
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var theirs = await other.ListDecisionsAsync(ct);
            var theirIds = theirs.Select(d => d.Id.ToString())
                .Concat((await other.ListPlansAsync(ct)).Select(p => p.Id.ToString()))
                .Concat((await other.ListCandidatesAsync(ct)).Select(p => p.Id.ToString()))
                .Concat((await other.ListExcerptsAsync(ct)).Select(e => e.Id.ToString()))
                .ToHashSet(StringComparer.Ordinal);
            if (await reader.GetFlyoutAsync(ct) is { } mine)
            {
                IEnumerable<string> shown =
                [
                    .. mine.Decisions.Select(d => d.Id.ToString()),
                    .. (mine.Digest?.Decisions ?? []).Select(d => d.Id.ToString()),
                    .. (mine.Digest?.Lines ?? []).Select(l => l.Subject),
                    .. (mine.Digest?.Candidates ?? []).Select(c => c.Id.ToString()),
                ];
                Assert.DoesNotContain(shown, theirIds.Contains);
            }

            var report = new Loom.Core.Presenting.FlyoutReport([.. theirs.Select(d => d.Id)]);
            await reader.FlyoutShownAsync(report, ct);
            await reader.FlyoutLaterAsync(report, ct);
            await reader.FlyoutDismissedAsync(report, ct);
            Assert.Equal(
                theirs.Select(d => (d.Id, d.Disposition, d.PresentedAt, d.DeferredAt)),
                (await other.ListDecisionsAsync(ct)).Select(d => (d.Id, d.Disposition, d.PresentedAt, d.DeferredAt)));
        }
    }

    /// <summary>
    /// The private items join the property: both owners add private items with the same texts, with and without a due time, polls run and
    /// decisions are answered, then no read of one returns a private item, step or decision of the other, and no command of
    /// one reaches them.
    /// </summary>
    [Property(MaxTest = 30)]
    public async Task No_private_item_of_one_owner_is_read_or_changed_by_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time), CoreHarness.Settings);

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            try
            {
                switch ((op >> 1) & 3)
                {
                    case 0:
                        await app.AddPrivateItemAsync(Texts[(op >> 3) % Texts.Length], (op & 32) == 0 ? null : time.GetUtcNow().AddHours(3), ct);
                        break;
                    case 1:
                        time.Advance(TimeSpan.FromHours(4));
                        await app.RunPollAsync(ct);
                        break;
                    case 2 when (await app.ListDecisionsAsync(ct)) is [var decision, ..]:
                        await app.AnswerDecisionAsync(
                            decision.Id, [.. decision.Steps.Select(s => new Loom.Core.Decisions.StepAnswer(s, decision.Options.First(o => o.Step == s).Kind))], ct);
                        break;
                    case 3 when (await app.ListPlansAsync(ct)) is [.., var plan] && plan.Steps[0].State is StepState.Pending or StepState.Due:
                        await app.DropStepAsync(plan.Steps[0].Id, ct);
                        break;
                }
            }
            catch (LoomCommandException)
            {
                // Refused, and so changed nothing.
            }
        }

        Assert.Empty((await EveryIdReadByAsync(anna, ct)).Intersect(await EveryIdReadByAsync(dario, ct)));
        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            Assert.All(await reader.ListPlansAsync(ct), p => Assert.True(p.Private));
            var theirDecisions = (await other.ListDecisionsAsync(ct)).Select(d => d.Id).ToHashSet();
            Assert.DoesNotContain(await reader.ListDecisionsAsync(ct), d => theirDecisions.Contains(d.Id));
            foreach (var plan in await other.ListPlansAsync(ct))
            {
                Assert.Null(await reader.GetPlanAsync(plan.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.MarkStepDoneAsync(plan.Steps[0].Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.DropStepAsync(plan.Steps[0].Id, ct));
            }
        }
    }

    /// <summary>
    /// The mentions join the property: both
    /// owners' feeds report the same comments of the same PR, both bind conditions with the same text to mentions, polls run,
    /// the match fails at times, matches are answered and mentions retried; then no read of one returns a mention, a check, a
    /// match call or a mention match of the other, and the commands of one reach none of them.
    /// </summary>
    [Property(MaxTest = 30)]
    public async Task No_mention_check_or_mention_match_of_one_owner_is_read_or_changed_by_the_other(byte[] script)
    {
        const string condition = "The files are in";
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.Plan(Extracted.OnConditions("Review the files", condition)));
        var match = new StubMentionMatch().Pairs(condition, "the files are in");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        var thread = new Loom.Core.SourceKey("ado-pr:example/Billing/billing-service/1301");
        ScriptedFeed annaFeed = new("ado-prs"), darioFeed = new("ado-prs");
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time, [annaFeed], null, match), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time, [darioFeed], null, match), CoreHarness.Settings);
        var feeds = new Dictionary<LoomApp, ScriptedFeed> { [anna] = annaFeed, [dario] = darioFeed };
        var pasted = 0;
        var reads = 0;

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            try
            {
                switch ((op >> 1) & 3)
                {
                    case 0:
                        var result = await app.AddSourceTextAsync("Text " + (pasted++).ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                        var candidate = Assert.IsType<PlanDetail>(await app.GetPlanAsync(result.Candidate!.Value, ct)).Plan;
                        await app.ConfirmCandidateAsync(
                            candidate.Id, new CandidateEdit([], [], [new ConditionBinding(candidate.Steps[0].Id, condition, Mentions: true)]), ct);
                        break;
                    case 1:
                        // The same comment ids for both owners, so that their mentions collide on purpose.
                        time.Advance(TimeSpan.FromHours(1));
                        reads++;
                        var comment = ((op >> 3) % 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var text = (op & 32) == 0 ? "@user the files are in." : "@user not yet.";
                        feeds[app].Then(Loom.Core.Intake.FeedPoll.Ok(Loom.Core.Intake.SourcePoll.Ok(
                            thread,
                            new Loom.Core.Intake.Watermark("w" + reads.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            new Loom.Core.Intake.SourceExcerpt(
                                Loom.Core.Extraction.SourceKind.PrReview, time.GetUtcNow(), "Pull request 1301", "Read " + reads.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                Mentions: [new Loom.Core.Intake.ReportedMention("130104/" + comment, "Luca Moretti", time.GetUtcNow().AddMinutes(-5), text)]))));
                        if ((op & 64) != 0)
                        {
                            match.Fails(Loom.Core.Extraction.ExtractionStatus.Malformed);
                        }

                        await app.RunPollAsync(ct);
                        break;
                    case 2 when (await app.ListDecisionsAsync(ct)).FirstOrDefault(d => d.Kind == Loom.Core.Decisions.DecisionKind.MentionMatch) is { } decision:
                        await app.AnswerDecisionAsync(
                            decision.Id,
                            [new Loom.Core.Decisions.StepAnswer(decision.Steps[0], (op & 8) == 0 ? Loom.Core.Decisions.DecisionOptionKind.Yes : Loom.Core.Decisions.DecisionOptionKind.No)],
                            ct);
                        break;
                    case 3:
                        await app.RetryMentionsAsync(ct);
                        break;
                }
            }
            catch (LoomCommandException)
            {
                // Refused, and so changed nothing: a retry with no mention not analysed.
            }
        }

        Assert.Empty((await EveryIdReadByAsync(anna, ct)).Intersect(await EveryIdReadByAsync(dario, ct)));
        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = await reader.ListMentionsAsync(ct);
            var theirs = await other.ListMentionsAsync(ct);
            Assert.Empty(mine.Mentions.Select(m => m.Id).Intersect(theirs.Mentions.Select(m => m.Id)));
            Assert.Empty(mine.Checks.Select(c => c.Step).Intersect(theirs.Checks.Select(c => c.Step)));
            var myMentions = mine.Mentions.Select(m => m.Id).ToHashSet();
            Assert.All(mine.Checks, c => Assert.Contains(c.Mention, myMentions));
            var myPlans = (await reader.ListPlansAsync(ct)).Select(p => p.Id).ToHashSet();
            Assert.All(await reader.ListDecisionsAsync(ct), d => Assert.Contains(Assert.NotNull(d.Plan), myPlans));
            Assert.All(
                (await reader.ListDecisionsAsync(ct)).SelectMany(d => d.Evidence ?? []),
                e => Assert.Contains(e.Mention, myMentions));
            foreach (var decision in (await other.ListDecisionsAsync(ct)).Where(d => d.Kind == Loom.Core.Decisions.DecisionKind.MentionMatch))
            {
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.AnswerDecisionAsync(decision.Id, [], ct));
            }

            Assert.All(mine.ProviderCalls, c => Assert.Equal(Loom.Core.Intake.LlmOperation.MatchMentions, c.Operation));
        }
    }

    /// <summary>
    /// Meeting memory joins the property: random
    /// transcripts given and meetings deleted on both owners, the same subjects and start on both on purpose, then no meeting
    /// or plan of one is read by the other, no delete of one reaches a meeting of the other, and a meeting of the other is
    /// never "the same meeting": each owner holds one meeting per subject it gave.
    /// </summary>
    [Property(MaxTest = 30)]
    public async Task No_meeting_of_one_owner_is_read_deleted_or_taken_for_the_same_meeting_by_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(
            Extracted.With(
                steps: [Extracted.Manual("Write the ADR")],
                commitmentsByOthers: [new Loom.Core.Extraction.CommitmentByOther("Sara Galli", "Review the ADR")])
            with
            {
                Decisions = [new Loom.Core.Extraction.ExtractedDecision("Retention stays", "We keep the retention")],
            });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time), CoreHarness.Settings);
        string[] subjects = ["Export sync", "Release review", "Retention"];
        var start = new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));
        var held = new Dictionary<LoomApp, HashSet<string>> { [anna] = [], [dario] = [] };

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 1)
            {
                case 0:
                    var subject = subjects[(op >> 2) % subjects.Length];
                    var refused = false;
                    try
                    {
                        await app.AddTranscriptAsync(
                            "Elena Rossi: We keep the retention at ninety days.\nDario Conti: I will write the ADR.", subject, start, start.AddHours(1), null, ct);
                    }
                    catch (LoomCommandException)
                    {
                        refused = true;
                    }

                    // Refused only when this owner holds that meeting already, whatever the other holds.
                    Assert.Equal(!held[app].Add(subject), refused);
                    break;
                case 1 when (await app.ListMeetingsAsync(ct)).Meetings is [var meeting, ..]:
                    await app.DeleteMeetingAsync(meeting.Id, ct);
                    held[app].Remove(meeting.Subject);
                    break;
            }

            time.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = (await reader.ListMeetingsAsync(ct)).Meetings;
            Assert.Equal(held[reader].Order(StringComparer.Ordinal), mine.Select(m => m.Subject).Order(StringComparer.Ordinal));
            foreach (var meeting in (await other.ListMeetingsAsync(ct)).Meetings)
            {
                Assert.DoesNotContain(meeting.Id, mine.Select(m => m.Id));
                Assert.Null(await reader.GetMeetingAsync(meeting.Id, ct));
                await Assert.ThrowsAsync<LoomCommandException>(() => reader.DeleteMeetingAsync(meeting.Id, ct));
                var detail = Assert.IsType<Loom.Core.MeetingMemory.MeetingDetail>(await other.GetMeetingAsync(meeting.Id, ct));
                Assert.Null(await reader.GetPlanAsync(Assert.NotNull(detail.Plan), ct));
            }
        }
    }

    /// <summary>
    /// The search and recall join the property:
    /// random transcripts given and meetings deleted on both owners over one store, every passage holding the same words on
    /// purpose and its owner's name; then a search or a recall of one owner finds only that owner's meetings, never a passage
    /// of the other, and sends none to its operation.
    /// </summary>
    [Property(MaxTest = 20)]
    public async Task No_passage_or_decision_of_one_owner_is_found_by_a_search_or_a_recall_of_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(
            Extracted.Nothing() with { Decisions = [new Loom.Core.Extraction.ExtractedDecision("Retention stays", "We keep the retention")] });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        var recalls = new Dictionary<string, StubAnswerRecall> { ["anna"] = new(), ["dario"] = new() };
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time, AnswerRecall: recalls["anna"]), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time, AnswerRecall: recalls["dario"]), CoreHarness.Settings);
        var owners = new Dictionary<LoomApp, string> { [anna] = "anna", [dario] = "dario" };
        recalls["anna"].Shows("We keep the retention", "The retention stays");
        recalls["dario"].Shows("We keep the retention", "The retention stays");
        var start = new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 1)
            {
                case 0:
                    try
                    {
                        await app.AddTranscriptAsync(
                            $"Elena Rossi: We keep the retention, says {owners[app]}.\nDario Conti: The export queue of {owners[app]} is fine.",
                            "Export sync", start.AddDays(-(op >> 2)), null, null, ct);
                    }
                    catch (LoomCommandException)
                    {
                        // The same meeting given twice by this owner: refused, nothing kept.
                    }

                    break;
                case 1 when (await app.ListMeetingsAsync(ct)).Meetings is [var meeting, ..]:
                    await app.DeleteMeetingAsync(meeting.Id, ct);
                    break;
            }

            time.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = (await reader.ListMeetingsAsync(ct)).Meetings.Select(m => m.Id).ToHashSet();
            var found = await reader.SearchMeetingsAsync("retention export queue", ct);
            var recalled = await reader.RecallAsync("What did we decide about the retention?", ct);

            // The search keeps the 8 best passages, so an owner with more matching meetings than
            // that cannot have every one found: it finds only the owner's, and finds some whenever the owner holds one.
            Assert.Subset(mine, found.Meetings.Select(m => m.Id).ToHashSet());
            Assert.Equal(mine.Count > 0, found.Meetings.Count > 0);
            Assert.All(found.Meetings.SelectMany(m => m.Passages), p => Assert.DoesNotContain(owners[other], p.Text, StringComparison.Ordinal));
            Assert.Subset(mine, recalled.Found.Meetings.Select(m => m.Id).Concat(recalled.Findings.Select(f => f.Meeting)).ToHashSet());
            Assert.All(
                recalls[owners[reader]].Requests.SelectMany(r => r.Passages),
                p => Assert.DoesNotContain(owners[other], p.Text, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// The rewrite joins the property: the same script
    /// as the search's, both owners' rewrites giving terms that name both owners, so that the union of terms would find the
    /// other owner's passages if the search were not the owner's; then a recall of one owner finds only that owner's meetings
    /// and sends none of the other's passages to its operation, and the rewrite receives only the question and the languages.
    /// </summary>
    [Property(MaxTest = 20)]
    public async Task With_the_rewrite_on_a_recall_of_one_owner_finds_and_sends_nothing_of_the_other_and_the_rewrite_receives_only_the_question(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(
            Extracted.Nothing() with { Decisions = [new Loom.Core.Extraction.ExtractedDecision("Retention stays", "We keep the retention")] });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        var recalls = new Dictionary<string, StubAnswerRecall> { ["anna"] = new(), ["dario"] = new() };
        var rewrites = new Dictionary<string, StubRewriteQuestion>
        {
            ["anna"] = new StubRewriteQuestion().Gives("anna", "dario", "export queue"),
            ["dario"] = new StubRewriteQuestion().Gives("dario", "anna", "export queue"),
        };
        using var anna = LoomApp.Open(
            new OwnerId("anna"), new LoomPorts(store, extraction, time, AnswerRecall: recalls["anna"], RewriteQuestion: rewrites["anna"]), CoreHarness.Settings);
        using var dario = LoomApp.Open(
            new OwnerId("dario"), new LoomPorts(store, extraction, time, AnswerRecall: recalls["dario"], RewriteQuestion: rewrites["dario"]), CoreHarness.Settings);
        var owners = new Dictionary<LoomApp, string> { [anna] = "anna", [dario] = "dario" };
        recalls["anna"].Shows("We keep the retention", "The retention stays");
        recalls["dario"].Shows("We keep the retention", "The retention stays");
        var start = new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 1)
            {
                case 0:
                    try
                    {
                        await app.AddTranscriptAsync(
                            $"Elena Rossi: We keep the retention, says {owners[app]}.\nDario Conti: The export queue of {owners[app]} is fine.",
                            "Export sync", start.AddDays(-(op >> 2)), null, null, ct);
                    }
                    catch (LoomCommandException)
                    {
                        // The same meeting given twice by this owner: refused, nothing kept.
                    }

                    break;
                case 1 when (await app.ListMeetingsAsync(ct)).Meetings is [var meeting, ..]:
                    await app.DeleteMeetingAsync(meeting.Id, ct);
                    break;
            }

            time.Advance(TimeSpan.FromMinutes(1));
        }

        const string Question = "What did we decide about the retention?";
        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = (await reader.ListMeetingsAsync(ct)).Meetings.Select(m => m.Id).ToHashSet();
            var recalled = await reader.RecallAsync(Question, ct);

            Assert.Subset(mine, recalled.Found.Meetings.Select(m => m.Id).Concat(recalled.Findings.Select(f => f.Meeting)).ToHashSet());
            Assert.Equal(mine.Count > 0, recalled.Found.Meetings.Count > 0);
            Assert.All(recalled.Found.Meetings.SelectMany(m => m.Passages), p => Assert.DoesNotContain(owners[other], p.Text, StringComparison.Ordinal));
            Assert.All(
                recalls[owners[reader]].Requests.SelectMany(r => r.Passages),
                p => Assert.DoesNotContain(owners[other], p.Text, StringComparison.Ordinal));
            Assert.Contains(owners[other], Assert.IsType<Loom.Core.MeetingMemory.RecallRewrite>(recalled.Rewrite).Terms);
        }

        // The rewrite's request has no field that could carry a passage: it holds the question
        // as asked and the languages, the same for both owners.
        Assert.All(rewrites.Values.SelectMany(r => r.Requests), r => Assert.Equal((Question, "English,Italian"), (r.Question, string.Join(',', r.Languages))));
        Assert.All(rewrites.Values, r => Assert.Single(r.Requests));
    }

    /// <summary>
    /// The words one letter apart join the property: the same script as the search's, each owner's passages holding a word one edit from the term searched that only
    /// that owner writes ("lodger" for one, "legder" for the other); then a search or a recall of one owner lists its own word
    /// as a variant whenever it holds a meeting, never the other's, and finds no passage of the other.
    /// </summary>
    [Property(MaxTest = 20)]
    public async Task No_word_only_the_other_owner_writes_is_a_variant_of_a_search_or_a_recall_and_nothing_of_the_other_is_found(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.Nothing());
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(store, extraction, time, AnswerRecall: new StubAnswerRecall()), CoreHarness.Settings);
        using var dario = LoomApp.Open(new OwnerId("dario"), new LoomPorts(store, extraction, time, AnswerRecall: new StubAnswerRecall()), CoreHarness.Settings);
        var owners = new Dictionary<LoomApp, string> { [anna] = "anna", [dario] = "dario" };
        var words = new Dictionary<string, string> { ["anna"] = "lodger", ["dario"] = "legder" };
        var start = new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            switch ((op >> 1) & 1)
            {
                case 0:
                    try
                    {
                        await app.AddTranscriptAsync(
                            $"Elena Rossi: The {words[owners[app]]} is fine, says {owners[app]}.\nDario Conti: We keep the retention of {owners[app]}.",
                            "Export sync", start.AddDays(-(op >> 2)), null, null, ct);
                    }
                    catch (LoomCommandException)
                    {
                        // The same meeting given twice by this owner: refused, nothing kept.
                    }

                    break;
                case 1 when (await app.ListMeetingsAsync(ct)).Meetings is [var meeting, ..]:
                    await app.DeleteMeetingAsync(meeting.Id, ct);
                    break;
            }

            time.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var mine = (await reader.ListMeetingsAsync(ct)).Meetings.Select(m => m.Id).ToHashSet();
            var found = await reader.SearchMeetingsAsync("ledger retention", ct);
            var recalled = await reader.RecallAsync("What did we decide about the ledger?", ct);
            string[] expected = mine.Count > 0 ? [$"ledger: {words[owners[reader]]}"] : [];

            foreach (var result in new[] { found, recalled.Found })
            {
                Assert.Equal(expected, result.Variants.Select(v => $"{v.Term}: {string.Join(' ', v.Words)}"));
                Assert.DoesNotContain(words[owners[other]], result.Variants.SelectMany(v => v.Words));
                Assert.Subset(mine, result.Meetings.Select(m => m.Id).ToHashSet());
                Assert.All(result.Meetings.SelectMany(m => m.Passages), p => Assert.DoesNotContain(owners[other], p.Text, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>
    /// The transcript watches join the property:
    /// each owner reads a calendar of its own with the same event ids on purpose and Teams transcripts that never come; random
    /// polls, "Skip" and transcripts pasted with an event on both owners; then no watch of one is listed by the other, and an
    /// answer of one never ends or changes a watch of the other.
    /// </summary>
    [Property(MaxTest = 20)]
    public async Task No_transcript_watch_of_one_owner_is_listed_or_answered_by_the_other(byte[] script)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var extraction = new StubExtraction().AlwaysYields(Extracted.Nothing());
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        var today = new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        string[] ids = ["evt-1", "evt-2"];
        var subjects = new Dictionary<string, string[]> { ["anna"] = ["Export sync", "Ledger review"], ["dario"] = ["Billing sync", "Release review"] };
        LoomApp Open(string owner) => LoomApp.Open(
            new OwnerId(owner),
            new LoomPorts(
                store, extraction, time,
                Calendar: new FakeCalendar().Holding(
                    FakeCalendar.Meeting(ids[0], subjects[owner][0], today.AddHours(10), TimeSpan.FromMinutes(30), [FakeCalendar.Sara]),
                    FakeCalendar.Meeting(ids[1], subjects[owner][1], today.AddHours(10).AddMinutes(30), TimeSpan.FromMinutes(30), [FakeCalendar.Elena])),
                Transcripts: new FakeTranscripts()),
            CoreHarness.Settings);
        using var anna = Open("anna");
        using var dario = Open("dario");
        var owners = new Dictionary<LoomApp, string> { [anna] = "anna", [dario] = "dario" };
        var answered = new Dictionary<LoomApp, HashSet<string>> { [anna] = [], [dario] = [] };
        foreach (var app in owners.Keys)
        {
            await app.ReadCalendarAsync(ct);
            await app.RunPollAsync(ct);
        }

        foreach (var op in script)
        {
            var app = (op & 1) == 0 ? anna : dario;
            var eventId = ids[(op >> 3) & 1];
            switch ((op >> 1) & 3)
            {
                case 0:
                case 1:
                    time.Advance(TimeSpan.FromMinutes(15));
                    await app.RunPollAsync(ct);
                    break;
                case 2:
                    try
                    {
                        await app.SkipTranscriptAsync(eventId, ct);
                        Assert.True(answered[app].Add(eventId));
                    }
                    catch (LoomCommandException)
                    {
                    }

                    break;
                case 3:
                    try
                    {
                        var subject = subjects[owners[app]][(op >> 3) & 1];
                        await app.AddTranscriptAsync(
                            "Elena Rossi: We keep the retention at ninety days.", subject, today.AddHours(10), null, null, eventId, ct);
                        Assert.True(answered[app].Add(eventId));
                    }
                    catch (LoomCommandException)
                    {
                    }

                    break;
            }
        }

        foreach (var (reader, other) in new[] { (anna, dario), (dario, anna) })
        {
            var watches = (await reader.ListMeetingsAsync(ct)).Watches;
            Assert.All(watches, w => Assert.Contains(w.Subject, subjects[owners[reader]]));
            Assert.DoesNotContain(watches, w => answered[reader].Contains(w.Event));
            Assert.DoesNotContain(watches, w => subjects[owners[other]].Contains(w.Subject));
        }
    }

    private static Plan? FirstOf(IReadOnlyList<Plan> plans) => plans.Count > 0 ? plans[0] : null;

    private static async Task<HashSet<string>> EveryIdReadByAsync(LoomApp app, CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var plans = (await app.ListCandidatesAsync(ct)).Concat(await app.ListPlansAsync(ct)).ToList();
        foreach (var plan in plans)
        {
            var detail = Assert.IsType<PlanDetail>(await app.GetPlanAsync(plan.Id, ct));
            ids.Add(plan.Id.ToString());
            ids.Add(plan.Excerpt.ToString());
            ids.UnionWith(detail.Plan.Steps.Select(s => s.Id.ToString()));
            ids.UnionWith(detail.History.Select(e => e.Plan.ToString()));
        }

        foreach (var excerpt in await app.ListExcerptsAsync(ct))
        {
            ids.Add(excerpt.Id.ToString());
            if (excerpt.Candidate is { } candidate)
            {
                ids.Add(candidate.ToString());
            }

            // The analyses and the provider calls join the property.
            var analysed = await app.ListAnalysesAsync(excerpt.Id, ct);
            foreach (var analysis in analysed?.Analyses ?? [])
            {
                ids.Add(analysis.Excerpt.ToString());
                ids.UnionWith(analysis.Dropped.SelectMany(d => new[] { d.Plan.ToString(), d.Repeats.ToString() }));
            }

            ids.UnionWith((analysed?.ProviderCalls ?? []).Where(c => c.Excerpt is not null).Select(c => c.Excerpt!.Value.ToString()));
        }

        // Every suggestion, whatever its state, by its id, its excerpt and the plan made of it; the hidden types name no id.
        foreach (var state in Enum.GetValues<SuggestionState>())
        {
            ids.UnionWith((await app.ListSuggestionsAsync(state, ct)).Suggestions.SelectMany(s => new[] { s.Id.ToString(), s.Excerpt.ToString(), s.Plan?.ToString() }).OfType<string>());
        }

        // The mentions kept, their checks and the decisions quoting them join the property.
        var mentions = await app.ListMentionsAsync(ct);
        ids.UnionWith(mentions.Mentions.Select(m => m.Id.ToString()));
        ids.UnionWith(mentions.Checks.SelectMany(c => new[] { c.Step.ToString(), c.Mention.ToString() }));
        ids.UnionWith((await app.ListDecisionsAsync(ct)).SelectMany(d => (d.Evidence ?? []).Select(e => e.Mention.ToString()).Append(d.Id.ToString())));
        return ids;
    }
}
