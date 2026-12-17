using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Loom.Shell.Windows.TrayApi;

/// <summary>
/// One step's answer as the shell sends it: the step and the option picked; for "someone else's", whose the step is; for
/// "postpone", the number and the unit's name; for another meeting, the meeting.
/// </summary>
internal sealed record TrayStepAnswer(string StepId, string Option, string? Person = null, int? Amount = null, string? Unit = null, string? Meeting = null);

/// <summary>
/// Where the daemon's settings come from, as <c>GET /tray/settings/source</c> answers: <c>store</c> or <c>loom.json</c>, the
/// reason of the fallback to the file, and the daemon's line for the tooltip, null while the store is the source; and
/// whether <c>secrets.json</c> changed since the daemon started, null while it has not.
/// </summary>
internal sealed record SettingsSource(string Source, string? Reason, string? Line, SecretsChange? Secrets = null);

/// <summary>
/// <c>secrets.json</c> changed since the daemon started: the line for the tooltip; whether the next start would take the
/// file, and so whether the menu offers "Restart loom"; when it would not, why.
/// </summary>
internal sealed record SecretsChange(string Line, bool Restart, string? Reason);

/// <summary>Where the daemon answers and the local API token to present; the token is null until the daemon wrote one.</summary>
internal sealed record DaemonAddress(Uri BaseAddress, string? Token);

/// <summary>How the tray closed the flyout it had on screen, or that it has it on screen.</summary>
internal enum FlyoutReportKind
{
    Shown,
    Later,
    Dismissed,
}

/// <summary>
/// The tray's side of the tray API: read the flyout, report what is on screen and how it was
/// closed, forward an answer. It holds no rule; every failure of transport or status reaches the caller as an
/// <see cref="HttpRequestException"/> (a 401 carries its status), except the refusal of an answer, which is the
/// daemon's reason. The address and the token are asked for at every call, so the tray follows a daemon that wrote its
/// token, or moved port, after the tray started.
/// </summary>
internal sealed class TrayClient(HttpClient http, Func<DaemonAddress> address)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>What must be on screen now, or null when the daemon answers that nothing must (204).</summary>
    public async Task<Flyout?> GetFlyoutAsync(CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, "tray/flyout");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<Flyout>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The daemon answered an empty flyout.");
    }

    /// <summary>
    /// Reports the flyout on screen: its decisions and, when it shows the digest, the digest's end, as the daemon sent it,
    /// and its candidates.
    /// </summary>
    public async Task ReportAsync(FlyoutReportKind kind, Flyout flyout, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/flyout/" + kind.ToString().ToLowerInvariant());
        request.Content = JsonContent.Create(
            new
            {
                decisions = flyout.Decisions.Select(d => d.Id).ToArray(),
                digestUntil = flyout.Digest?.Until,
                candidates = flyout.Digest?.Candidates.Select(c => c.Id).ToArray(),
            },
            options: Json);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
    }

    /// <summary>
    /// Answers a decision with one option per step (none for a notice). Returns null when the daemon took it, or the
    /// daemon's reason when it refused it (409), "already answered" included.
    /// </summary>
    public Task<string?> AnswerAsync(string decisionId, IReadOnlyList<(string StepId, string Option)> answers, CancellationToken cancellationToken) =>
        AnswerAsync(decisionId, [.. answers.Select(a => new TrayStepAnswer(a.StepId, a.Option))], cancellationToken);

    /// <summary>
    /// Answers a decision as above, each answer with the person it names: for "someone else's", whose the step
    /// is; null for every other option.
    /// </summary>
    public Task<string?> AnswerAsync(
        string decisionId, IReadOnlyList<(string StepId, string Option, string? Person)> answers, CancellationToken cancellationToken) =>
        AnswerAsync(decisionId, [.. answers.Select(a => new TrayStepAnswer(a.StepId, a.Option, a.Person))], cancellationToken);

    /// <summary>
    /// Answers a decision as above, each answer with what its option carries: the person of "someone else's", the number
    /// and the unit of "postpone".
    /// </summary>
    public async Task<string?> AnswerAsync(string decisionId, IReadOnlyList<TrayStepAnswer> answers, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"tray/decisions/{Uri.EscapeDataString(decisionId)}/answer");
        request.Content = JsonContent.Create(
            new
            {
                answers = answers
                    .Select(a => new { stepId = a.StepId, option = a.Option, person = a.Person, amount = a.Amount, unit = a.Unit, meeting = a.Meeting })
                    .ToArray(),
            },
            options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Merges two or more candidates of the digest into one. Returns null when the daemon took it, or
    /// the daemon's reason when it refused it (409), "already answered" included; the next read of the flyout shows the
    /// candidate that stays.
    /// </summary>
    public async Task<string?> MergeCandidatesAsync(IReadOnlyList<string> planIds, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/candidates/merge");
        request.Content = JsonContent.Create(new { plans = planIds.ToArray() }, options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers a candidate of the digest with one option of its card. Returns null when the daemon took it, or
    /// the daemon's reason when it refused it (409), "already answered" included.
    /// </summary>
    public async Task<string?> AnswerCandidateAsync(string planId, string option, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"tray/candidates/{Uri.EscapeDataString(planId)}/answer");
        request.Content = JsonContent.Create(new { option }, options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Undoes an answer the flyout shows among its answered cards. Returns null when the daemon undid
    /// it, or the daemon's reason when it refused it (409): the later answer to undo first, or an answer older than the last
    /// digest.
    /// </summary>
    public async Task<string?> UndoAnswerAsync(string answerId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"tray/answers/{Uri.EscapeDataString(answerId)}/undo");
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An image kept with a step, read through the daemon, never from its data folder: its
    /// bytes and media type, or null when the daemon has no such image (404), its file deleted included.
    /// </summary>
    public async Task<(byte[] Bytes, string MediaType)?> GetImageAsync(string imageId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, $"tray/images/{Uri.EscapeDataString(imageId)}");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? throw new JsonException("The daemon answered an image with no media type.");
        return (await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false), mediaType);
    }

    /// <summary>
    /// What the daemon reads in a line before it is saved: nothing is written. Returns the preview, or
    /// the daemon's reason when it refused the line (409): an empty line, a quick time not offered now.
    /// </summary>
    public async Task<(CapturePreview? Preview, string? Refused)> PreviewCaptureAsync(CaptureLine line, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/capture/preview");
        request.Content = JsonContent.Create(Body(line), options: Json);
        return await SendCaptureAsync<CapturePreview>(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a line down as the preview read it. Returns what was saved, or the daemon's reason when it
    /// refused the line (409), a line with no date the user's setting asks a time for included.
    /// </summary>
    public async Task<(CaptureSaved? Saved, string? Refused)> CaptureAsync(CaptureLine line, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/capture");
        request.Content = JsonContent.Create(SavedBody(line), options: Json);
        return await SendCaptureAsync<CaptureSaved>(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers one step of the list done or drop, an answer the daemon records as any card's. Returns null when the daemon took it, or its reason when it refused it (409).
    /// </summary>
    public async Task<string?> AnswerStepAsync(string stepId, string option, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"tray/steps/{Uri.EscapeDataString(stepId)}/answer");
        request.Content = JsonContent.Create(new { option }, options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The box's "Undo": drops the step it just saved, telling the daemon so, since it is not an answer
    /// and never shows among the answered. Returns null when the daemon took it, or its reason when it refused
    /// it (409).
    /// </summary>
    public async Task<string?> UndoCaptureAsync(string stepId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"tray/steps/{Uri.EscapeDataString(stepId)}/answer");
        request.Content = JsonContent.Create(new { option = "drop", undoCapture = true }, options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The box's "Yes" to "Remember ... ?": adds the person the daemon offered to remember to
    /// the user's list, as the panel's People tab does. Returns null when the daemon took it, or its reason when it refused it
    /// (409), an alias taken meanwhile included.
    /// </summary>
    public async Task<string?> AddPersonAsync(CaptureRemember person, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(person);
        using var request = Request(HttpMethod.Post, "tray/people");
        request.Content = JsonContent.Create(new { alias = person.Alias, name = person.Name, address = person.Address }, options: Json);
        return await SendAnswerAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The address that opens the panel signed in: a code the daemon gives for the token, good once and for 60
    /// seconds, in <c>/panel/login?code=…</c> on the daemon's address. The token is never in the address.
    /// </summary>
    public async Task<Uri> PanelLoginAsync(CancellationToken cancellationToken)
    {
        var daemon = address();
        using var request = Request(daemon, HttpMethod.Post, "tray/panel-code");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        var code = (await response.Content.ReadFromJsonAsync<PanelCode>(Json, cancellationToken).ConfigureAwait(false))?.Code;
        if (string.IsNullOrEmpty(code))
        {
            throw new JsonException("The daemon answered no code.");
        }

        return new Uri(daemon.BaseAddress, "panel/login?code=" + Uri.EscapeDataString(code));
    }

    /// <summary>Asks the daemon to stop, the menu's "Quit loom": it stops once it has answered.</summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/shutdown");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
    }

    /// <summary>
    /// Asks the daemon to restart, the menu's "Restart loom": as the panel's button,
    /// it stops once it has answered, leaving the mark this tray starts it again on.
    /// </summary>
    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "tray/restart");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
    }

    /// <summary>
    /// Where the daemon's settings come from: its store, or <c>loom.json</c> when it fell back to the
    /// file, with the reason and the line the tray's tooltip gains then (null while the store is the source).
    /// </summary>
    public async Task<SettingsSource> GetSettingsSourceAsync(CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, "tray/settings/source");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<SettingsSource>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The daemon answered no source of its settings.");
    }

    private async Task<string?> SendAnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<Problem>(Json, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(problem?.Detail) ? "loom refused the answer." : problem.Detail;
        }

        EnsureSuccess(response);
        return null;
    }

    private static object Body(CaptureLine line) => new { text = line.Text, quick = line.Quick, noReminder = line.NoReminder, meeting = line.Meeting };

    // The line to save, with the image pasted into the box, if any, as base64; the preview does not read the image.
    private static object SavedBody(CaptureLine line) => new
    {
        text = line.Text,
        quick = line.Quick,
        noReminder = line.NoReminder,
        meeting = line.Meeting,
        image = line.Image is { } image ? new { mediaType = image.MediaType, data = Convert.ToBase64String(image.Bytes) } : null,
    };

    // A capture's answer: what the daemon read or saved, or the reason of a refusal (409).
    private async Task<(T? Value, string? Refused)> SendCaptureAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
        where T : class
    {
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<Problem>(Json, cancellationToken).ConfigureAwait(false);
            return (null, string.IsNullOrWhiteSpace(problem?.Detail) ? "loom refused the line." : problem.Detail);
        }

        EnsureSuccess(response);
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The daemon answered nothing."), null);
    }

    private HttpRequestMessage Request(HttpMethod method, string path) => Request(address(), method, path);

    private static HttpRequestMessage Request(DaemonAddress daemon, HttpMethod method, string path)
    {
        var (baseAddress, token) = daemon;
        var request = new HttpRequestMessage(method, new Uri(baseAddress, path));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    // The message names the route and the status only: never a header, so never the token.
    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                string.Create(CultureInfo.InvariantCulture, $"{response.RequestMessage?.RequestUri?.AbsolutePath} answered {(int)response.StatusCode}."),
                inner: null,
                response.StatusCode);
        }
    }

    // The problem details the daemon answers a refused command with.
    private sealed record Problem(string? Detail);

    // What the daemon answers POST /tray/panel-code with.
    private sealed record PanelCode(string? Code);
}
