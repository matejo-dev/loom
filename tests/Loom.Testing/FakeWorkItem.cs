using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Testing;

/// <summary>
/// A work item of <see cref="FakeAdo"/>, with the fields the work tracker and the work item feed read, its revisions and
/// its comments. A revision is added when it is created, at each <see cref="MoveTo"/>, <see cref="Describe"/> and
/// <see cref="AssignTo"/>, and a few seconds after each comment, as the service does (a new
/// comment raises <c>System.Rev</c>, <c>System.ChangedDate</c> and <c>System.CommentCount</c> about six seconds after its
/// <c>createdDate</c>).
/// </summary>
/// <remarks>
/// Assumed: deleting a comment adds no revision, and a deleted comment is returned only when
/// <c>includeDeleted=true</c> is asked, with <c>isDeleted</c> set (Microsoft Learn's documented shape).
/// </remarks>
public sealed partial class FakeWorkItem
{
    /// <summary>How long after a comment's <c>createdDate</c> the revision it causes is made.</summary>
    public static readonly TimeSpan CommentRevisionDelay = TimeSpan.FromSeconds(6);

    private readonly List<FakeRevision> _revisions = [];
    private readonly List<FakeWorkItemComment> _comments = [];

    public FakeWorkItem(
        int id,
        string project,
        string title,
        string type,
        string state,
        DateTimeOffset created,
        AdoPerson? createdBy = null,
        AdoPerson? assignedTo = null,
        string description = "")
    {
        Id = id;
        Project = project;
        Title = title;
        Type = type;
        CreatedBy = createdBy ?? AdoPerson.Anna;
        AssignedTo = assignedTo;
        Description = description;
        _revisions.Add(new FakeRevision(1, state, created));
    }

    public int Id { get; }

    public string Project { get; }

    public string Title { get; }

    public string Type { get; }

    /// <summary>Who created it; never changes.</summary>
    public AdoPerson CreatedBy { get; }

    /// <summary>Who it is assigned to, or null when it is unassigned (the service then leaves the field out).</summary>
    public AdoPerson? AssignedTo { get; private set; }

    /// <summary>Its description as the service stores it; empty when it has none (the service then leaves the field out).</summary>
    public string Description { get; private set; }

    /// <summary>The format of its description, <c>html</c> or <c>markdown</c>.</summary>
    public string DescriptionFormat { get; private set; } = "html";

    /// <summary>Its state now: the state of its last revision.</summary>
    public string State => _revisions[^1].State;

    /// <summary>Its revision number now.</summary>
    public int Rev => _revisions[^1].Rev;

    /// <summary>When its last revision was made (<c>System.ChangedDate</c>).</summary>
    public DateTimeOffset ChangedDate => _revisions[^1].ChangedAt;

    public IReadOnlyList<FakeRevision> Revisions => _revisions;

    /// <summary>Its comments, deleted ones included, in the order they were written.</summary>
    public IReadOnlyList<FakeWorkItemComment> Comments => _comments;

    /// <summary>The source key the work item feed gives this work item in <paramref name="organization"/>.</summary>
    public string SourceKeyIn(string organization) =>
        $"ado-wi:{organization}/{Project}/{Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The id ADO gives the project, as it writes it in the URLs of the answers.</summary>
    public string ProjectId => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("project:" + Project))[..16]).ToString();

    /// <summary>Moves it to <paramref name="state"/> at <paramref name="at"/>: a new revision.</summary>
    public FakeWorkItem MoveTo(string state, DateTimeOffset at)
    {
        _revisions.Add(new FakeRevision(Rev + 1, state, at));
        return this;
    }

    /// <summary>A new revision at <paramref name="at"/> that leaves the state as it is (a title, a tag or an area changed).</summary>
    public FakeWorkItem Touch(DateTimeOffset at) => MoveTo(State, at);

    /// <summary>Its description becomes <paramref name="text"/>, in <paramref name="format"/>, at <paramref name="at"/>: a new revision.</summary>
    public FakeWorkItem Describe(string text, DateTimeOffset at, string format = "html")
    {
        Description = text;
        DescriptionFormat = format;
        return Touch(at);
    }

    /// <summary>It is assigned to <paramref name="person"/>, or unassigned with null, at <paramref name="at"/>: a new revision.</summary>
    public FakeWorkItem AssignTo(AdoPerson? person, DateTimeOffset at)
    {
        AssignedTo = person;
        return Touch(at);
    }

    /// <summary>
    /// A comment by <paramref name="author"/> written at <paramref name="at"/>, in <paramref name="format"/> (<c>markdown</c>
    /// or <c>html</c>); its id is the work item's id times 100, plus 1, 2, ... The mentions the service
    /// lists with it are read from the text: <c>@&lt;guid&gt;</c> in markdown, an anchor with <c>data-vss-mention</c> in
    /// HTML (use <see cref="HtmlMention"/>).
    /// </summary>
    public FakeWorkItem Comment(AdoPerson author, DateTimeOffset at, string text, string format = "markdown")
    {
        _comments.Add(new FakeWorkItemComment((Id * 100) + _comments.Count + 1, author, at, text, format));
        _revisions.Add(new FakeRevision(Rev + 1, State, at + CommentRevisionDelay));
        return this;
    }

    /// <summary>A comment already deleted: the service answers it only to <c>includeDeleted=true</c>.</summary>
    public FakeWorkItem DeletedComment(AdoPerson author, DateTimeOffset at, string text, string format = "markdown")
    {
        Comment(author, at, text, format);
        _comments[^1] = _comments[^1] with { IsDeleted = true };
        return this;
    }

    /// <summary>The anchor the service writes in an HTML comment that mentions <paramref name="person"/>.</summary>
    public static string HtmlMention(AdoPerson person)
    {
        ArgumentNullException.ThrowIfNull(person);
        return $"<a href=\"#\" data-vss-mention=\"version:2.0,{person.Id}\">@{person.DisplayName}</a>";
    }

    /// <summary>The ids a comment's text mentions, lower case and dashed as the service lists them in <c>mentions[]</c>.</summary>
    internal static IReadOnlyList<string> MentionedIds(string text) =>
        [.. MentionInText().Matches(text).Select(m => (m.Groups["md"].Success ? m.Groups["md"].Value : m.Groups["html"].Value).ToLowerInvariant()).Distinct()];

    internal void WriteComment(Utf8JsonWriter w, FakeWorkItemComment comment, string organization)
    {
        w.WriteStartObject();
        w.WriteStartArray("mentions");
        foreach (var id in MentionedIds(comment.Text))
        {
            w.WriteStartObject();
            w.WriteString("artifactId", id);
            w.WriteString("artifactType", "Person");
            w.WriteNumber("commentId", comment.Id);
            w.WriteString("targetId", id);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteNumber("workItemId", Id);
        w.WriteNumber("id", comment.Id);
        w.WriteNumber("version", 1);
        w.WriteString("text", comment.Text);
        w.WritePropertyName("createdBy");
        WriteIdentity(w, comment.Author, organization);
        w.WriteString("createdDate", FakeAdo.Date(comment.At));
        w.WritePropertyName("modifiedBy");
        WriteIdentity(w, comment.Author, organization);
        w.WriteString("modifiedDate", FakeAdo.Date(comment.At));
        if (comment.IsDeleted)
        {
            w.WriteBoolean("isDeleted", true);
        }

        w.WriteString("format", comment.Format);
        w.WriteString("renderedText", "");
        w.WriteString(
            "url",
            $"https://dev.azure.com/{organization}/{ProjectId}/_apis/wit/workItems/{Id.ToString(CultureInfo.InvariantCulture)}/comments/{comment.Id.ToString(CultureInfo.InvariantCulture)}");
        w.WriteEndObject();
    }

    /// <summary>An identity as the work item APIs write it: the fields of an assignee, a creator or a comment's author.</summary>
    internal static void WriteIdentity(Utf8JsonWriter w, AdoPerson person, string organization)
    {
        var avatar = $"https://dev.azure.com/{organization}/_apis/GraphProfile/MemberAvatars/aad.{person.Id.Replace("-", "", StringComparison.Ordinal)}";
        w.WriteStartObject();
        w.WriteString("displayName", person.DisplayName);
        w.WriteString("url", $"https://dev.azure.com/{organization}/_apis/Identities/{person.Id}");
        w.WriteStartObject("_links");
        w.WriteStartObject("avatar");
        w.WriteString("href", avatar);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteString("id", person.Id);
        w.WriteString("uniqueName", person.UniqueName);
        w.WriteString("imageUrl", avatar);
        w.WriteString("descriptor", "aad." + person.Id.Replace("-", "", StringComparison.Ordinal));
        w.WriteEndObject();
    }

    [GeneratedRegex(
        @"@<(?<md>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})>|data-vss-mention=""version:2\.0,(?<html>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})""")]
    private static partial Regex MentionInText();
}

/// <summary>One revision of a <see cref="FakeWorkItem"/>.</summary>
public sealed record FakeRevision(int Rev, string State, DateTimeOffset ChangedAt);

/// <summary>A comment of a <see cref="FakeWorkItem"/>.</summary>
/// <param name="Id">Its id, unique in the organisation.</param>
/// <param name="Author">Who wrote it.</param>
/// <param name="At">When it was written (<c>createdDate</c>).</param>
/// <param name="Text">Its text as the service stores it: HTML or markdown.</param>
/// <param name="Format"><c>html</c> or <c>markdown</c>.</param>
public sealed record FakeWorkItemComment(int Id, AdoPerson Author, DateTimeOffset At, string Text, string Format)
{
    public bool IsDeleted { get; init; }
}
