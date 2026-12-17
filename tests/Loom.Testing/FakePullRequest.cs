using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Loom.Testing;

/// <summary>A pull request of <see cref="FakeAdo"/>: changed by the test between two polls, read by the feed.</summary>
public sealed class FakePullRequest
{
    private const int ListedDescriptionLength = 400;

    private readonly FakeAdo _ado;
    private readonly List<(AdoPerson Person, bool UserInGroup)> _reviewers = [];
    private readonly List<FakeThread> _threads = [];
    private int _nextThreadId;

    internal FakePullRequest(
        FakeAdo ado, int id, string project, string repository, string title, AdoPerson author, DateTimeOffset created, string description)
    {
        _ado = ado;
        Id = id;
        Project = project;
        Repository = repository;
        Title = title;
        Author = author;
        Created = created;
        Description = description;
        _nextThreadId = id * 100;
        SourceBranch = "feature/pr-" + id.ToString(CultureInfo.InvariantCulture);
    }

    public int Id { get; }

    public string Project { get; }

    public string Repository { get; }

    public string Title { get; set; }

    public AdoPerson Author { get; }

    public DateTimeOffset Created { get; }

    /// <summary>The whole description; a listing shows its first 400 characters only.</summary>
    public string Description { get; set; }

    /// <summary><c>active</c>, <c>completed</c> or <c>abandoned</c>.</summary>
    public string Status { get; set; } = "active";

    /// <summary>The branch the PR merges from, without <c>refs/heads/</c>; <c>feature/pr-&lt;id&gt;</c> unless the test sets it.</summary>
    public string SourceBranch { get; set; } = "";

    /// <summary>Its threads, in the order they were added; thread ids are the PR id times 100, plus 1, 2, ...</summary>
    public IReadOnlyList<FakeThread> Threads => _threads;

    /// <summary>The source key the PR feed gives this PR.</summary>
    public string SourceKey => $"ado-pr:{_ado.Organization}/{Project}/{Repository}/{Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The ids ADO gives the project and the repository; the fake answers on them as on the names.</summary>
    public string ProjectId => StableId("project:" + Project);

    public string RepositoryId => StableId("repository:" + Project + "/" + Repository);

    /// <summary>Adds a reviewer in person.</summary>
    public FakePullRequest Reviewer(AdoPerson person)
    {
        _reviewers.Add((person, false));
        return this;
    }

    /// <summary>
    /// Adds a group as a reviewer. With <paramref name="userInGroup"/>, the reviewer search for the user returns this PR, as
    /// if ADO expanded the group: whether it does is not known, and this is the worst case for the feed.
    /// </summary>
    public FakePullRequest GroupReviewer(AdoPerson group, bool userInGroup = true)
    {
        _reviewers.Add((group, userInGroup));
        return this;
    }

    /// <summary>Removes a reviewer.</summary>
    public FakePullRequest RemoveReviewer(AdoPerson person)
    {
        _reviewers.RemoveAll(r => r.Person.Id == person.Id);
        return this;
    }

    /// <summary>Adds a thread on the whole PR, or on a file when <paramref name="file"/> is given.</summary>
    public FakeThread Thread(
        DateTimeOffset at, string? file = null, int? line = null, int? endLine = null, string? status = "active")
    {
        var thread = new FakeThread(this, ++_nextThreadId, at, file, line, endLine, status);
        _threads.Add(thread);
        return thread;
    }

    /// <summary>Adds a thread ADO writes itself (a vote, a push), with one system comment and no status.</summary>
    public FakeThread SystemThread(DateTimeOffset at, string kind, string text)
    {
        var thread = new FakeThread(this, ++_nextThreadId, at, null, null, null, null) { SystemKind = kind };
        thread.SystemComment(at, text);
        _threads.Add(thread);
        return thread;
    }

    internal bool IsIn(string project, string repository) =>
        (FakeAdo.Same(project, Project) || FakeAdo.Same(project, ProjectId))
        && (FakeAdo.Same(repository, Repository) || FakeAdo.Same(repository, RepositoryId));

    internal bool Reviews(string id) =>
        _reviewers.Any(r => FakeAdo.Same(r.Person.Id, id) || (r.Person.IsGroup && r.UserInGroup && FakeAdo.Same(id, _ado.User.Id)));

    internal void WriteJson(Utf8JsonWriter w, string organization, bool whole)
    {
        var api = $"https://dev.azure.com/{organization}/{ProjectId}/_apis/git/repositories/{RepositoryId}";
        w.WriteStartObject();
        w.WriteStartObject("repository");
        w.WriteString("id", RepositoryId);
        w.WriteString("name", Repository);
        w.WriteString("url", $"https://dev.azure.com/{organization}/{ProjectId}/_apis/git/repositories/{RepositoryId}");
        w.WriteStartObject("project");
        w.WriteString("id", ProjectId);
        w.WriteString("name", Project);
        w.WriteString("state", "wellFormed");
        w.WriteString("visibility", "private");
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteNumber("pullRequestId", Id);
        w.WriteNumber("codeReviewId", Id);
        w.WriteString("status", Status);
        w.WritePropertyName("createdBy");
        WritePerson(w, Author, organization);
        w.WriteString("creationDate", FakeAdo.Date(Created));
        w.WriteString("title", Title);
        w.WriteString("description", whole || Description.Length <= ListedDescriptionLength ? Description : Description[..ListedDescriptionLength]);
        w.WriteString("sourceRefName", "refs/heads/" + SourceBranch);
        w.WriteString("targetRefName", "refs/heads/main");
        w.WriteString("mergeStatus", "succeeded");
        w.WriteBoolean("isDraft", false);
        w.WriteStartArray("reviewers");
        foreach (var (person, _) in _reviewers)
        {
            w.WriteStartObject();
            w.WriteString("reviewerUrl", $"{api}/pullRequests/{Id.ToString(CultureInfo.InvariantCulture)}/reviewers/{person.Id}");
            w.WriteNumber("vote", 0);
            w.WriteBoolean("hasDeclined", false);
            w.WriteBoolean("isFlagged", false);
            WritePersonFields(w, person, organization);
            if (person.IsGroup)
            {
                w.WriteBoolean("isContainer", true);
            }

            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteString("url", $"{api}/pullRequests/{Id.ToString(CultureInfo.InvariantCulture)}");
        w.WriteBoolean("supportsIterations", true);
        if (whole)
        {
            w.WriteString("artifactId", $"vstfs:///Git/PullRequestId/{ProjectId}%2f{RepositoryId}%2f{Id.ToString(CultureInfo.InvariantCulture)}");
        }

        w.WriteEndObject();
    }

    internal void WriteThreads(Utf8JsonWriter w, string organization)
    {
        w.WriteStartObject();
        w.WriteStartArray("value");
        foreach (var thread in _threads)
        {
            thread.WriteJson(w, organization);
        }

        w.WriteEndArray();
        w.WriteNumber("count", _threads.Count);
        w.WriteEndObject();
    }

    internal static void WritePerson(Utf8JsonWriter w, AdoPerson person, string organization)
    {
        w.WriteStartObject();
        WritePersonFields(w, person, organization);
        w.WriteEndObject();
    }

    private static void WritePersonFields(Utf8JsonWriter w, AdoPerson person, string organization)
    {
        w.WriteString("displayName", person.DisplayName);
        w.WriteString("url", $"https://dev.azure.com/{organization}/_apis/Identities/{person.Id}");
        w.WriteString("id", person.Id);
        w.WriteString("uniqueName", person.UniqueName);
    }

    private static string StableId(string text) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text))[..16]).ToString();
}

/// <summary>A comment thread of a <see cref="FakePullRequest"/>.</summary>
public sealed class FakeThread
{
    private readonly FakePullRequest _pr;
    private readonly List<FakeComment> _comments = [];

    internal FakeThread(FakePullRequest pr, int id, DateTimeOffset at, string? file, int? line, int? endLine, string? status)
    {
        _pr = pr;
        Id = id;
        Published = at;
        LastUpdated = at;
        File = file;
        Line = line;
        EndLine = endLine;
        Status = status;
    }

    public int Id { get; }

    public DateTimeOffset Published { get; }

    /// <summary>When the thread last changed: a comment added, edited or deleted, or its status set.</summary>
    public DateTimeOffset LastUpdated { get; private set; }

    public string? File { get; }

    public int? Line { get; }

    public int? EndLine { get; }

    public string? Status { get; private set; }

    public bool IsDeleted { get; private set; }

    internal string? SystemKind { get; init; }

    /// <summary>The pull request the thread belongs to.</summary>
    public FakePullRequest PullRequest => _pr;

    /// <summary>A comment written by a person; the first is the thread's, the others reply to it.</summary>
    public FakeThread Comment(AdoPerson author, DateTimeOffset at, string text) => Add(new FakeComment(_comments.Count + 1, author, at, text, "text"));

    /// <summary>A comment ADO writes itself.</summary>
    public FakeThread SystemComment(DateTimeOffset at, string text) =>
        Add(new FakeComment(_comments.Count + 1, new AdoPerson("00000002-0000-8888-8000-000000000000", "Microsoft.VisualStudio.Services.TFS", "00000002-0000-8888-8000-000000000000@e27c780f-d086-5ebb-bfa8-2196cd582f98"), at, text, "system"));

    /// <summary>A comment written and then deleted by its author.</summary>
    public FakeThread DeletedComment(AdoPerson author, DateTimeOffset at, string text) =>
        Add(new FakeComment(_comments.Count + 1, author, at, text, "text") { IsDeleted = true });

    /// <summary>
    /// Edits a comment, as its author does: its text and its last update change, its publication does not, and the thread
    /// counts as updated.
    /// </summary>
    public FakeThread Edit(int commentId, string text, DateTimeOffset at)
    {
        var index = _comments.FindIndex(c => c.Id == commentId);
        _comments[index] = _comments[index] with { Text = text, EditedAt = at };
        if (at > LastUpdated)
        {
            LastUpdated = at;
        }

        return this;
    }

    /// <summary>Sets the thread's status, as a reviewer resolving it does.</summary>
    public FakeThread SetStatus(string status, DateTimeOffset at)
    {
        Status = status;
        LastUpdated = at;
        return this;
    }

    /// <summary>Deletes the thread.</summary>
    public FakeThread Delete(DateTimeOffset at)
    {
        IsDeleted = true;
        LastUpdated = at;
        return this;
    }

    private FakeThread Add(FakeComment comment)
    {
        _comments.Add(comment);
        if (comment.At > LastUpdated)
        {
            LastUpdated = comment.At;
        }

        return this;
    }

    internal void WriteJson(Utf8JsonWriter w, string organization)
    {
        w.WriteStartObject();
        w.WriteNull("pullRequestThreadContext");
        w.WriteNumber("id", Id);
        w.WriteString("publishedDate", FakeAdo.Date(Published));
        w.WriteString("lastUpdatedDate", FakeAdo.Date(LastUpdated));
        w.WriteStartArray("comments");
        foreach (var comment in _comments)
        {
            w.WriteStartObject();
            w.WriteNumber("id", comment.Id);
            w.WriteNumber("parentCommentId", comment.Id == 1 ? 0 : 1);
            w.WritePropertyName("author");
            FakePullRequest.WritePerson(w, comment.Author, organization);
            w.WriteString("content", comment.Text);
            w.WriteString("publishedDate", FakeAdo.Date(comment.At));
            w.WriteString("lastUpdatedDate", FakeAdo.Date(comment.EditedAt ?? comment.At));
            w.WriteString("lastContentUpdatedDate", FakeAdo.Date(comment.EditedAt ?? comment.At));
            if (comment.IsDeleted)
            {
                w.WriteBoolean("isDeleted", true);
            }

            w.WriteString("commentType", comment.Type);
            w.WriteStartArray("usersLiked");
            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        if (File is null)
        {
            w.WriteNull("threadContext");
        }
        else
        {
            w.WriteStartObject("threadContext");
            w.WriteString("filePath", File);
            if (Line is { } line)
            {
                w.WriteStartObject("rightFileStart");
                w.WriteNumber("line", line);
                w.WriteNumber("offset", 1);
                w.WriteEndObject();
                w.WriteStartObject("rightFileEnd");
                w.WriteNumber("line", EndLine ?? line);
                w.WriteNumber("offset", 80);
                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        if (Status is not null)
        {
            w.WriteString("status", Status);
        }

        w.WriteStartObject("properties");
        if (SystemKind is not null)
        {
            w.WriteStartObject("CodeReviewThreadType");
            w.WriteString("$type", "System.String");
            w.WriteString("$value", SystemKind);
            w.WriteEndObject();
        }

        w.WriteEndObject();
        w.WriteNull("identities");
        w.WriteBoolean("isDeleted", IsDeleted);
        w.WriteEndObject();
    }

    private sealed record FakeComment(int Id, AdoPerson Author, DateTimeOffset At, string Text, string Type)
    {
        public bool IsDeleted { get; init; }

        /// <summary>When its author last edited it, or null.</summary>
        public DateTimeOffset? EditedAt { get; init; }
    }
}
