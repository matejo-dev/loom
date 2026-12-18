using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The search box of the Meetings tab, in Chromium against the daemon on a
/// real loopback port: at the top of the In memory tab of the Meetings tab, over the meetings in memory; the passages found grouped by meeting, latest first,
/// each meeting with its subject, its date as the cards write a time and its decisions, each passage with its speaker and
/// offset, the passages around one found shown as its context; "Nothing found" when the search finds nothing. The page sends
/// the query to <c>GET /tray/meetings/search</c>, what <c>search_meetings</c> answers, and never calls the recall operation.
/// The daemon's zone is UTC.
/// </summary>
public sealed class PanelMeetingSearchTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private const string October = """
        [00:40] Sara Galli: Retention is thirty days for now.
        [01:10] Dario Conti: Agreed.
        """;

    private const string November = """
        [00:05] Elena Rossi: We keep the retention at ninety days.
        [00:12] Dario Conti: Fine.
        [00:20] Elena Rossi: Release on Friday.
        [00:31] Dario Conti: Badges are next week.
        """;

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Search(PanelPage panel) => panel.Page.Locator("#meetings-search");

    private static ILocator Query(PanelPage panel) =>
        Search(panel).GetByLabel("Search meetings", new LocatorGetByLabelOptions { Exact = true });

    private static ILocator Found(PanelPage panel) => panel.Page.Locator("#meetings-found");

    private static ILocator FoundMeeting(PanelPage panel, string meeting) => Found(panel).Locator($"[data-meeting=\"{meeting}\"]");

    // The two meetings on the retention, the later given first, each with its decisions.
    private static async Task<(string November, string October)> MeetingsAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        daemon.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The release moves to Friday", "release on Friday"),
            ],
        });
        var november = (await mcp.CallAsync("add_transcript", new { text = November, subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention is 30 days", "retention is thirty days")] });
        var october = (await mcp.CallAsync("add_transcript", new { text = October, subject = "Retention review", start = "2026-10-27T10:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        return (november, october);
    }

    private async Task<PanelPage> OpenOnMeetingsAsync(DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("meetings").ClickAsync();
        return panel;
    }

    private static async Task SearchAsync(PanelPage panel, string query)
    {
        await Query(panel).FillAsync(query);
        await PanelPage.Button(Search(panel), "Search").ClickAsync();
    }

    // The search box searches the meetings in memory only: it is on the In memory tab, the one the Meetings tab opens on,
    // over their list, and not on Missing.
    [Fact]
    public async Task The_search_box_is_at_the_top_of_the_in_memory_tab_over_the_meetings_in_memory()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await Expect(Query(panel)).ToBeVisibleAsync();
        Assert.Equal(1, await panel.Page.Locator("#meetings-memory #meetings-search").CountAsync());
        Assert.True(
            await panel.Page.EvaluateAsync<bool>(
                "() => document.querySelector('#meetings-search').compareDocumentPosition(document.querySelector('#meetings-list')) & Node.DOCUMENT_POSITION_FOLLOWING"),
            "the search box is above the meetings in memory");

        await panel.Tab("meetings-missing").ClickAsync();

        await Expect(Query(panel)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task The_passages_found_are_grouped_by_meeting_latest_first_each_with_its_subject_date_and_decisions_and_each_passage_with_its_speaker_and_offset()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, october) = await MeetingsAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await SearchAsync(panel, "What did we decide about the retention?");

        await Expect(Found(panel).Locator("[data-meeting]")).ToHaveCountAsync(2);
        Assert.Equal(
            [november, october],
            await Found(panel).Locator("[data-meeting]").EvaluateAllAsync<string[]>("nodes => nodes.map(n => n.dataset.meeting)"));
        var first = FoundMeeting(panel, november);
        await Expect(first).ToContainTextAsync("Export sync");
        await Expect(first).ToContainTextAsync("Tue 3 Nov, 14:00");
        await Expect(first).ToContainTextAsync("Retention stays at 90 days");
        await Expect(first).ToContainTextAsync("The release moves to Friday");
        var found = first.Locator("[data-passage=\"1\"]");
        await Expect(found).ToContainTextAsync("Elena Rossi");
        await Expect(found).ToContainTextAsync("00:05");
        await Expect(found).ToContainTextAsync("We keep the retention at ninety days.");
        await Expect(first.Locator("[data-passage=\"2\"]")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bcontext\b"));
        await Expect(first.Locator("[data-passage=\"3\"]")).ToHaveCountAsync(0);
        await Expect(FoundMeeting(panel, october)).ToContainTextAsync("Tue 27 Oct, 10:00");
        await Expect(FoundMeeting(panel, october)).ToContainTextAsync("Retention is 30 days");
        Assert.Empty(daemon.Recall.Requests);
    }

    [Fact]
    public async Task A_search_that_finds_nothing_says_nothing_found_and_a_later_search_replaces_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, _) = await MeetingsAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await SearchAsync(panel, "parking spaces");

        await Expect(Found(panel)).ToContainTextAsync("Nothing found");
        await Expect(Found(panel).Locator("[data-meeting]")).ToHaveCountAsync(0);

        await SearchAsync(panel, "badges");

        await Expect(Found(panel).Locator("[data-meeting]")).ToHaveCountAsync(1);
        await Expect(FoundMeeting(panel, november)).ToContainTextAsync("Badges are next week.");
        await Expect(Found(panel)).Not.ToContainTextAsync("Nothing found");
    }

    // ---- The words one letter apart ----

    private static ILocator Variants(PanelPage panel) => panel.Page.Locator("#meetings-variants");

    // Two meetings whose transcripts spell a name both ways and hold two words one letter from "ledger".
    private static async Task<(string Supplier, string Ledger)> SpellingsAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        var supplier = (await mcp.CallAsync("add_transcript", new
        {
            text = "[00:05] Elena Rossi: Mathias sends the Contoso offer today.\n[00:12] Dario Conti: Then Matias checks it.",
            subject = "Supplier call",
            start = "2026-12-09T11:00:00+00:00",
        })).GetProperty("meeting").GetString()!;
        var ledger = (await mcp.CallAsync("add_transcript", new
        {
            text = "[00:40] Sara Galli: The lodger pays monthly.\n[01:10] Dario Conti: The ledgr total is wrong.",
            subject = "Ledger review",
            start = "2026-12-02T10:00:00+00:00",
        })).GetProperty("meeting").GetString()!;
        return (supplier, ledger);
    }

    [Fact]
    public async Task A_search_that_also_looked_for_words_one_letter_apart_says_which_under_the_box_and_a_search_with_none_hides_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (supplier, _) = await SpellingsAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await Expect(Variants(panel)).ToBeHiddenAsync();

        await SearchAsync(panel, "Mathias");

        await Expect(Variants(panel)).ToBeVisibleAsync();
        await Expect(Variants(panel)).ToHaveTextAsync("Also searched: matias (for mathias)");
        await Expect(FoundMeeting(panel, supplier).Locator("[data-passage]")).ToHaveCountAsync(2);
        Assert.True(
            await panel.Page.EvaluateAsync<bool>(
                "() => { const v = document.querySelector('#meetings-variants'); return !!(document.querySelector('#meetings-search').compareDocumentPosition(v) & Node.DOCUMENT_POSITION_FOLLOWING) && !!(v.compareDocumentPosition(document.querySelector('#meetings-found')) & Node.DOCUMENT_POSITION_FOLLOWING); }"),
            "the words also searched are written under the search box, above what was found");

        await SearchAsync(panel, "Contoso");

        await Expect(FoundMeeting(panel, supplier)).ToBeVisibleAsync();
        await Expect(Variants(panel)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Several_words_of_one_term_are_joined_by_commas_and_the_terms_by_semicolons_in_the_terms_order()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (supplier, ledger) = await SpellingsAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await SearchAsync(panel, "ledger Mathias");

        await Expect(Variants(panel)).ToHaveTextAsync("Also searched: ledgr, lodger (for ledger); matias (for mathias)");
        await Expect(Found(panel).Locator("[data-meeting]")).ToHaveCountAsync(2);
        await Expect(FoundMeeting(panel, ledger)).ToContainTextAsync("The lodger pays monthly.");
        await Expect(FoundMeeting(panel, supplier)).ToContainTextAsync("Then Matias checks it.");
    }
}
