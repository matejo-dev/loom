using System.Text;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Eval;
using Loom.Testing;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The committed corpora as the evaluation reads them, loaded from the copies
/// the build puts beside the tests: no provider is called. The synthetic corpus holds P23, whose owner flags the scorer
/// checks, and cases whose references keep their kind word. The <c>work_item</c> cases are
/// written as the work item feed writes a work item's description and comments, and P30 is among them.
/// </summary>
public class CorpusTests
{
    private static Corpus Synthetic => Corpus.Load("synthetic", Path.Combine(AppContext.BaseDirectory, "corpus", "synthetic", "cases.json"));

    private static Corpus Pending => Corpus.Load("pending", Path.Combine(AppContext.BaseDirectory, "corpus", "pending", "cases.json"));

    [Fact]
    public void P23_is_a_synthetic_case_expecting_its_two_steps_with_no_owner_stated()
    {
        var p23 = Assert.Single(Synthetic.Cases, c => c.Id == "P23");

        Assert.DoesNotContain(Pending.Cases, c => c.Id == "P23");
        Assert.Equal(
            [(ExtractedAction.WriteDocument, false), (ExtractedAction.Investigate, false), (ExtractedAction.SendMessage, true)],
            p23.Expected.Steps.Select(s => (s.Action, s.OwnerStated)));
    }

    // Two kinds of work are not "owner not stated" (an unanswered proposal of
    // someone else, an item with no owner inside a plan the user asked to track): a case checking one of them says so in its
    // notes, and expects no step whose owner is not stated.
    private const string NotOwnerNotStated = "(a counter-case: the owner is stated)";

    [Fact]
    public void Every_owner_not_stated_case_expects_a_step_whose_owner_is_not_stated_or_is_marked_as_not_one()
    {
        var citing = Synthetic.Cases.Where(c => c.Tags?.Contains("owner-not-stated", StringComparer.Ordinal) == true).ToList();
        var notThis = citing.Where(c => c.Notes?.Contains(NotOwnerNotStated, StringComparison.Ordinal) == true).ToList();

        Assert.NotEmpty(citing.Except(notThis));
        Assert.All(citing.Except(notThis), c => Assert.Contains(c.Expected.Steps, s => !s.OwnerStated));
        Assert.NotEmpty(notThis);
        Assert.All(notThis, c => Assert.DoesNotContain(c.Expected.Steps, s => !s.OwnerStated));
    }

    // A reference expected as written must be written so in the case: otherwise the expectation, not the model, is wrong.
    [Fact]
    public void Every_reference_expected_as_written_is_written_so_in_its_cases_text_and_its_case_is_tagged_so()
    {
        var withKind = Synthetic.Cases.Where(c => c.Expected.Steps.Any(s => s.ReferencesAsWritten is { Count: > 0 })).ToList();

        Assert.True(withKind.Count >= 4, $"at least four cases of the kind word are expected; {withKind.Count} found");
        Assert.All(withKind, c =>
        {
            Assert.Contains("reference-as-written", c.Tags ?? []);
            var text = c.Context + "\n" + c.Text;
            Assert.All(c.Expected.Steps.SelectMany(s => s.ReferencesAsWritten ?? []), r => Assert.Contains(r, text, StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void Both_corpora_load_and_every_case_id_is_unique_across_them()
    {
        var ids = Synthetic.Cases.Concat(Pending.Cases).Select(c => c.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    // ---- Transcripts with their meeting ----

    private static readonly string[] Slice4a = ["P66", "P67", "P68", "P69", "P70", "P71", "P72"];

    [Fact]
    public void The_transcript_cases_are_pending_with_their_meeting_and_decisions_three_of_them_negative()
    {
        var cases = Pending.Cases.Where(c => Slice4a.Contains(c.Id)).ToList();

        Assert.Equal(Slice4a, cases.Select(c => c.Id).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Synthetic.Cases, c => Slice4a.Contains(c.Id));
        Assert.All(cases, c =>
        {
            Assert.Equal(SourceKind.Transcript, c.Source);
            Assert.NotNull(c.Meeting);
            Assert.NotNull(c.Expected.Decisions);
            Assert.True(c.Tags?.Any(id => id.StartsWith("transcript-", StringComparison.Ordinal)) == true, $"case {c.Id} carries no transcript tag");
            Assert.True(c.Meeting.Start < c.Timestamp, $"case {c.Id}: the timestamp is the meeting's end, after its start");
        });
        Assert.True(cases.Count(c => c.IsNegative) >= 3, "at least three cases with no step for the user");
        Assert.True(cases.Count(c => c.Expected.Decisions is { Count: 0 }) >= 2, "at least two cases with no decision");
        Assert.Contains(cases, c => c.Input!.StartsWith("WEBVTT", StringComparison.Ordinal));
        Assert.Contains(cases, c => !c.Input!.StartsWith("WEBVTT", StringComparison.Ordinal));
    }

    // An expected decision rests on words the transcript writes: otherwise the expectation, not the model, is wrong.
    [Fact]
    public void Every_expected_decision_rests_on_words_its_transcript_writes()
    {
        var withDecisions = Pending.Cases.Concat(Synthetic.Cases).Where(c => c.Expected.Decisions is { Count: > 0 }).ToList();

        Assert.NotEmpty(withDecisions);
        Assert.All(withDecisions, c => Assert.All(c.Expected.Decisions!, d => Assert.Contains(d.Quote, c.Input!, StringComparison.OrdinalIgnoreCase)));
    }

    // Measured as the daemon sends a meeting: the passages read from the transcript as given,
    // under the header of the meeting.
    [Fact]
    public void A_transcript_case_with_its_meeting_is_sent_as_the_daemon_writes_a_meeting()
    {
        var p67 = Assert.Single(Pending.Cases, c => c.Id == "P67");
        var p71 = Assert.Single(Pending.Cases, c => c.Id == "P71");

        Assert.Equal(
            "Meeting: Release planning\nDate: 2026-11-12 (Thursday)\nStart: 10:00\nAttendees: Dario Conti, Anna Ferri, Marco Bianchi\n\n"
            + "Anna Ferri: Two options for the release: Monday or the week after.\n"
            + "Marco Bianchi: The load tests are green, I see no reason to wait.\n"
            + "Anna Ferri: Then we release on Monday. Decided.\n"
            + "Dario Conti: OK. I will tell the support team about the Monday release by tomorrow.\n"
            + "Marco Bianchi: I will freeze the branch on Friday evening.\n"
            + "Anna Ferri: One more thing. We drop the old CSV export in the same release.",
            p67.Text);
        Assert.StartsWith(
            "Meeting: Incident review\nDate: 2026-11-19 (Thursday)\nStart: 16:00\nAttendees: Dario Conti, Anna Ferri, Paolo Neri\n\n"
            + "Anna Ferri: The root cause was the expired certificate on the export gateway.\n",
            p71.Text,
            StringComparison.Ordinal);
    }

    // ---- Work items ----

    [Fact]
    public void The_synthetic_corpus_holds_at_least_eight_work_item_cases_three_of_them_negative_each_tagged_work_item()
    {
        // The GitHub issue cases share the kind and are left out by their tag; the Linear
        // issue cases share it too and are left out the same way.
        var workItems = Synthetic.Cases.Where(c => c.Source == SourceKind.WorkItem
            && c.Tags?.Contains("github-issue", StringComparer.Ordinal) != true
            && c.Tags?.Contains("linear-issue", StringComparer.Ordinal) != true).ToList();

        Assert.True(workItems.Count >= 8, $"at least eight work item cases are expected; {workItems.Count} found");
        Assert.True(workItems.Count(c => c.IsNegative) >= 3, "at least three of them negative");
        Assert.All(workItems, c =>
        {
            Assert.Contains("work-item", c.Tags ?? []);
            Assert.StartsWith("Work item ", c.Context, StringComparison.Ordinal);
            Assert.True(c.Description is not null || c.Comments is { Count: > 0 }, $"case {c.Id} sends nothing");
        });
    }

    [Fact]
    public void P30_is_a_synthetic_work_item_description_case_expecting_a_review_gated_on_a_condition()
    {
        var p30 = Assert.Single(Synthetic.Cases, c => c.Id == "P30");

        Assert.DoesNotContain(Pending.Cases, c => c.Id == "P30");
        Assert.Equal(SourceKind.WorkItem, p30.Source);
        Assert.Null(p30.Input);
        Assert.StartsWith("Decision: retention period of the billing event store.", p30.Description, StringComparison.Ordinal);
        Assert.Equal([(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Condition)], p30.Expected.Steps.Select(s => (s.Action, s.Trigger)));
    }

    [Fact]
    public void A_work_item_case_is_sent_as_the_work_item_feed_writes_it()
    {
        var p46 = Assert.Single(Synthetic.Cases, c => c.Id == "P46");
        var p47 = Assert.Single(Synthetic.Cases, c => c.Id == "P47");

        Assert.Equal(
            "[2026-11-04 09:00 +01:00] Anna Ferri: The writer needs the new retry policy. @Dario Conti once PR 1301 is merged, can the export runbook say how the retries work?\n"
            + "[2026-11-04 09:20 +01:00] Dario Conti: Yes. Once PR 1301 is merged I will update the export runbook with the new retry settings.",
            p46.Text);
        Assert.StartsWith("Description of the work item:\nRotate the export signing keys before the audit.", p47.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"input":"Pasted by hand."}""")]
    [InlineData("""{"description":"Split the export job.","threads":[{"status":"active","comments":[{"author":"Anna Ferri","text":"A remark."}]}]}""")]
    [InlineData("""{"comments":[]}""")]
    [InlineData("""{}""")]
    public void A_work_item_case_with_a_hand_written_input_another_kinds_fields_or_nothing_to_send_is_refused(string fields)
    {
        using var folder = new TempFolder();
        var path = folder.File("cases.json");
        var extra = fields.Trim().TrimStart('{').TrimEnd('}');
        File.WriteAllText(
            path,
            "[{\"id\":\"X01\",\"source\":\"work_item\",\"timestamp\":\"2026-11-04T10:00:00+01:00\","
            + "\"context\":\"Work item 4620 'Split the export job' (Task, Active) in Platform, the user is the assignee\","
            + "\"expected\":{\"steps\":[]}" + (extra.Length > 0 ? "," + extra : "") + "}]",
            Encoding.UTF8);

        var refused = Assert.Throws<InvalidOperationException>(() => Corpus.Load("bad", path));

        Assert.Contains("X01 is a work item", refused.Message, StringComparison.Ordinal);
    }

    // ---- GitHub issues ----

    [Fact]
    public void The_synthetic_corpus_holds_at_least_five_github_issue_cases_two_of_them_negative_each_tagged_github_issue()
    {
        var issues = Synthetic.Cases.Where(c => c.Tags?.Contains("github-issue", StringComparer.Ordinal) == true).ToList();

        Assert.True(issues.Count >= 5, $"at least five GitHub issue cases are expected; {issues.Count} found");
        Assert.True(issues.Count(c => c.IsNegative) >= 2, "at least two of them negative");
        Assert.All(issues, c =>
        {
            Assert.Equal(SourceKind.WorkItem, c.Source);
            Assert.Matches(
                @"^Issue [a-z0-9-]+/[a-z0-9-]+#[0-9]+ '[^']+' \((open|closed)\), (the user \(login [a-z0-9-]+\) is the (assignee|author)|a plan of the user \(login [a-z0-9-]+\) references it)$",
                c.Context);
            Assert.True(c.Description is not null || c.Comments is { Count: > 0 }, $"case {c.Id} sends nothing");
        });
    }

    [Fact]
    public void A_github_issue_case_is_sent_as_the_issue_feed_writes_it()
    {
        var p79 = Assert.Single(Synthetic.Cases, c => c.Id == "P79");
        var p80 = Assert.Single(Synthetic.Cases, c => c.Id == "P80");

        Assert.Equal(
            "[2026-11-04 10:00 +01:00] anna: The export can switch only once #44 is merged. Whoever finishes it, please tell the reporting team.\n"
            + "[2026-11-04 10:20 +01:00] dario: Once #44 is merged I'll tell the reporting team that the export has switched.",
            p79.Text);
        Assert.StartsWith(
            "Description of the work item:\nThe export runbook has no section on the retry settings.",
            p80.Text,
            StringComparison.Ordinal);
    }

    // ---- Linear issues ----

    [Fact]
    public void The_synthetic_corpus_holds_three_linear_issue_cases_one_of_them_negative_each_named_as_the_linear_feed_names_an_issue()
    {
        var issues = Synthetic.Cases.Where(c => c.Tags?.Contains("linear-issue", StringComparer.Ordinal) == true).ToList();

        Assert.True(issues.Count >= 3, $"at least three Linear issue cases are expected; {issues.Count} found");
        Assert.True(issues.Any(c => c.IsNegative), "at least one of them negative");
        Assert.All(issues, c =>
        {
            Assert.Equal(SourceKind.WorkItem, c.Source);
            Assert.Matches(
                @"^Issue [A-Z][A-Z0-9]*-[0-9]+ '[^']+' \([^)]+\), (the user \([^)]+\) is the (assignee|creator)|a plan of the user \([^)]+\) references it)$",
                c.Context);
            Assert.True(c.Description is not null || c.Comments is { Count: > 0 }, $"case {c.Id} sends nothing");
        });
    }

    [Fact]
    public void A_linear_issue_case_is_sent_as_the_linear_feed_writes_it_with_the_mention_as_linear_writes_it()
    {
        var p84 = Assert.Single(Synthetic.Cases, c => c.Id == "P84");

        Assert.Equal(
            "[2026-11-04 10:00 +01:00] anna@example.com: [@dario](https://linear.example.com/example/profiles/dario) the finance team plans its "
            + "cutover around this. Can you tell them once ENG-44 is done?\n"
            + "[2026-11-04 10:20 +01:00] Dario Conti: Sure, once ENG-44 is done I'll tell the finance team that the export has switched.",
            p84.Text);
    }

    // ---- Codex sessions ----

    private static readonly string[] Slice7a = ["P87", "P88", "P89", "P90"];

    [Fact]
    public void The_four_codex_session_cases_are_synthetic_two_of_them_negative_each_named_as_the_codex_feed_names_a_session()
    {
        var cases = Synthetic.Cases.Where(c => c.Source == SourceKind.CodexSession).ToList();

        Assert.Equal(Slice7a, cases.Select(c => c.Id).Order(StringComparer.Ordinal));
        Assert.Equal(2, cases.Count(c => c.IsNegative));
        Assert.All(cases, c =>
        {
            Assert.Contains("codex-session", c.Tags ?? []);
            Assert.NotEmpty(c.Turns!);
            Assert.Contains(c.Turns!, t => t.Role == SessionSpeaker.Codex);
            Assert.DoesNotContain(c.Turns!, t => t.Role == SessionSpeaker.Claude);
            Assert.Matches(@"^Codex session [0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}, project folder /[^,]+, branch [^,]+$", c.Context);
        });
    }

    // Measured as the Codex session feed sends a session: the turns written by the core's format.
    [Fact]
    public void A_codex_session_case_is_sent_as_the_codex_feed_writes_it_with_codex_turns()
    {
        var p89 = Assert.Single(Synthetic.Cases, c => c.Id == "P89");

        Assert.StartsWith(
            "[2026-11-04 15:10 +01:00] USER: why does the ledger test fail on CI and not here?\n\n"
            + "[2026-11-04 15:20 +01:00] CODEX: The fixture builds its dates in the machine's local time zone",
            p89.Text,
            StringComparison.Ordinal);
        Assert.EndsWith("[2026-11-04 15:30 +01:00] CODEX: All 412 tests pass.", p89.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"input":"USER: I will write the ADR."}""")]
    [InlineData("""{"turns":[]}""")]
    [InlineData("""{"turns":[{"role":"user","text":"I will write the ADR."}],"chat":{"kind":"one_on_one","messages":[{"author":"Dario Conti","time":"2026-11-04T11:12:00+01:00","text":"Sure","new":true}]}}""")]
    public void A_codex_session_case_with_a_hand_written_input_no_turn_or_another_kinds_fields_is_refused(string fields)
    {
        using var folder = new TempFolder();
        var path = folder.File("cases.json");
        File.WriteAllText(
            path,
            "[{\"id\":\"X01\",\"source\":\"codex_session\",\"timestamp\":\"2026-11-04T11:12:00+01:00\","
            + "\"context\":\"Codex session s, project folder /work/billing-service, branch main\",\"expected\":{\"steps\":[]}," + fields.Trim()[1..^1] + "}]",
            Encoding.UTF8);

        var refused = Assert.Throws<InvalidOperationException>(() => Corpus.Load("bad", path));

        Assert.Contains("X01 is a Codex session", refused.Message, StringComparison.Ordinal);
    }

    // ---- Teams chats ----

    [Fact]
    public void The_chat_cases_are_synthetic_with_their_chat_at_least_five_two_of_them_negative_each_named_as_the_daemon_names_a_chat()
    {
        var chats = Synthetic.Cases.Where(c => c.Source == SourceKind.Chat).ToList();

        Assert.True(chats.Count >= 5, $"{chats.Count} chat cases");
        Assert.True(chats.Count(c => c.IsNegative) >= 2, "fewer than two negative chat cases");
        Assert.All(chats, c =>
        {
            Assert.NotNull(c.Chat);
            Assert.Null(c.Input);
            Assert.StartsWith("Teams ", c.Context, StringComparison.Ordinal);
            Assert.Contains(c.Chat!.Messages, m => m.New);
        });
        Assert.Contains(chats, c => c.Chat!.Messages.Any(m => m.Quote is not null));
    }

    // Measured as the daemon sends a chat: the messages written by the core's writer.
    [Fact]
    public void A_chat_case_is_sent_as_the_daemon_writes_a_chats_excerpt()
    {
        var p74 = Assert.Single(Synthetic.Cases, c => c.Id == "P74");
        var p77 = Assert.Single(Synthetic.Cases, c => c.Id == "P77");

        Assert.Equal(
            "[11:05] Marco Bianchi: Hi Dario, can you send me the capacity numbers for Q1? I need them for the planning on Friday.\n"
            + "[11:12] Dario Conti (new): Sure, I'll send them by Thursday",
            p74.Text);
        Assert.EndsWith(
            "> Luca Moretti: Who can update the runbook for the new export gateway before the release?\n"
            + "[16:20] Dario Conti (new): I'll take it, by Monday",
            p77.Text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"input":"Marco Bianchi: can you send the numbers?\nDario Conti: sure"}""")]
    [InlineData("""{"chat":{"kind":"one_on_one","messages":[{"author":"Marco Bianchi","time":"2026-11-04T11:05:00+01:00","text":"Can you send the numbers?"}]}}""")]
    [InlineData("""{"chat":{"kind":"one_on_one","messages":[{"author":"Dario Conti","time":"2026-11-04T11:12:00+01:00","text":"Sure","new":true}]},"turns":[{"role":"user","text":"Sure"}]}""")]
    public void A_chat_case_with_a_hand_written_input_no_new_message_or_another_kinds_fields_is_refused(string fields)
    {
        using var folder = new TempFolder();
        var path = folder.File("cases.json");
        File.WriteAllText(
            path,
            "[{\"id\":\"X01\",\"source\":\"chat\",\"timestamp\":\"2026-11-04T11:12:00+01:00\","
            + "\"context\":\"Teams chat with Marco Bianchi\",\"expected\":{\"steps\":[]}," + fields.Trim()[1..^1] + "}]",
            Encoding.UTF8);

        var refused = Assert.Throws<InvalidOperationException>(() => Corpus.Load("bad", path));

        Assert.Contains("X01 is a Teams chat", refused.Message, StringComparison.Ordinal);
    }
}
