namespace Loom.Shell.Windows.TrayApi;

// The flyout as GET /tray/flyout returns it (Loom.Core.Presenting.Flyout, serialized by the daemon with web defaults),
// reduced to what the tray renders or sends back. Ids and kinds stay text: the tray echoes them and never branches on
// them. This folder builds without WPF or WinForms, so that the scenario
// tests compile it against the daemon in memory (tests/Loom.Scenarios.Tests/TrayClientScenarios.cs).

/// <summary>What the daemon says must be on screen now.</summary>
/// <param name="Decisions">The decisions to answer; empty when only the digest is on screen.</param>
/// <param name="Digest">The digest, or null.</param>
/// <param name="Later">The label of the flyout's "later".</param>
/// <param name="MeetingHoldInactive">True while loom has no calendar: the flyout carries the mark.</param>
/// <param name="Answered">
/// The cards of this flyout already answered, each shown at the flyout's end with "Undo"; null from an
/// older daemon.
/// </param>
internal sealed record Flyout(
    IReadOnlyList<FlyoutDecision> Decisions,
    FlyoutDigest? Digest,
    string Later,
    bool MeetingHoldInactive,
    IReadOnlyList<FlyoutAnswer>? Answered = null);

/// <summary>
/// One answered card: what it was about and the option taken, in the daemon's words, the id its "Undo" sends, and the id of the image written down with its step, read through <c>GET /tray/images/{id}</c>, or null.
/// </summary>
internal sealed record FlyoutAnswer(string Id, string Card, string CardId, string Title, string Taken, string? Image = null);

/// <summary>
/// One decision: its title, the line naming its source and the source's web page when it has one, the deep dive shown on
/// demand, its steps, or the one-click answer of a notice, and the line saying when loom first saw it and how often it was
/// pushed later.
/// </summary>
internal sealed record FlyoutDecision(
    string Id,
    string Title,
    string? SourceLine,
    string? SourceUrl,
    string? DeepDive,
    IReadOnlyList<FlyoutStep> Steps,
    string? Acknowledge,
    bool Stale,
    string? FirstSeenLine = null);

/// <summary>
/// One step of a decision, with every option the daemon lists for it, in the order of its grid, the
/// PRs and work items it names as links, the id of the image written down with it, and for a
/// meeting to set up "Open the draft", its draft in Outlook on the web.
/// </summary>
internal sealed record FlyoutStep(
    string Id,
    string Description,
    string Action,
    string ActionLabel,
    string? LateLabel,
    IReadOnlyList<FlyoutOption> Options,
    IReadOnlyList<FlyoutLink> Links,
    string? Image = null,
    FlyoutLink? Draft = null);

/// <summary>
/// One option: what the answer names, its button's label, whether it can be picked yet, for "postpone" its number box and
/// units, and for another meeting of "is it this meeting?" the meeting the answer sends back.
/// </summary>
internal sealed record FlyoutOption(string Kind, string Label, bool Available, FlyoutPostpone? Postpone = null, string? Meeting = null);

/// <summary>
/// What "postpone" shows beside it: the number the box starts at and its range, and the unit picked at first among the
/// units, each with its word. The answer sends the number and the unit's name back.
/// </summary>
internal sealed record FlyoutPostpone(int Amount, string Unit, int Least, int Most, IReadOnlyList<FlyoutUnit> Units);

/// <summary>One unit of a postponement: its name, which the answer sends, and its word.</summary>
internal sealed record FlyoutUnit(string Unit, string Label);

/// <summary>
/// A PR or work item a card names, as a link: the text shown and the page. The shell opens it in the system's browser,
/// and only when it is <c>https</c>.
/// </summary>
internal sealed record FlyoutLink(string Text, string Url);

/// <summary>
/// The digest: the time it was due at, which the tray reports back verbatim, its decisions, its lines and the candidates
/// waiting for an answer.
/// </summary>
internal sealed record FlyoutDigest(
    string Until,
    IReadOnlyList<FlyoutDecision> Decisions,
    IReadOnlyList<FlyoutLine> Lines,
    IReadOnlyList<FlyoutCandidate> Candidates);

/// <summary>One line of the digest.</summary>
internal sealed record FlyoutLine(string Text);

/// <summary>
/// One candidate of the digest: its title and source line, its source's web page when it has one, the deep dive naming the
/// sources of the candidates merged into it, its steps, the answers of its card, and the line saying when loom first saw it
/// and how often it was pushed later.
/// </summary>
internal sealed record FlyoutCandidate(
    string Id,
    string Title,
    string SourceLine,
    string? SourceUrl,
    string? DeepDive,
    IReadOnlyList<FlyoutCandidateStep> Steps,
    IReadOnlyList<FlyoutOption> Options,
    string? FirstSeenLine = null);

/// <summary>
/// One step of a candidate: what to do, its kind of work, what it waits for in plain words, if anything, and the PRs and
/// work items it names as links.
/// </summary>
internal sealed record FlyoutCandidateStep(string Id, string Description, string ActionLabel, string? When, IReadOnlyList<FlyoutLink> Links);
