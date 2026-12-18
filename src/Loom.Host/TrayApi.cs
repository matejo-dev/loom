using System.Globalization;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Images;
using Loom.Core.MeetingMemory;
using Loom.Core.People;
using Loom.Core.Presenting;
using Loom.Core.Suggesting;
using Loom.Sources.Files;
using Microsoft.AspNetCore.Http.Features;

namespace Loom.Host;

/// <summary>
/// The tray API: the adapter the Windows tray talks to, over the same
/// application layer as MCP, behind the same local access rules. It holds no rule: <c>GET /tray/flyout</c> answers what
/// must be on screen now, already grouped and held by the core, with every label; the tray reports what it
/// shows and how the user closed it, and forwards answers.
/// </summary>
public static class TrayApi
{
    /// <summary>The path every route of the tray API starts with.</summary>
    public const string Prefix = "/tray";

    /// <summary>The route that gives an opener a code to sign the panel in; the token only.</summary>
    public const string PanelCodePath = Prefix + "/panel-code";

    /// <summary>The route that stops the daemon, the tray's "Quit loom"; the token only.</summary>
    public const string ShutdownPath = Prefix + "/shutdown";

    /// <summary>
    /// Maps the routes: <c>GET /tray/flyout</c> (200 with the flyout, 204 when nothing must be on screen);
    /// <c>GET /tray/panel</c>, what the web panel shows (200 with the panel, its <c>now</c> null when the flyout would show
    /// nothing); <c>GET /tray/about</c> (200 with <c>{version, startedAt}</c>, the daemon's version and start, shown at the
    /// foot of the panel);
    /// <c>POST /tray/flyout/shown</c>, <c>/later</c> and <c>/dismissed</c>, each with the flyout's decision ids and the
    /// digest's end (204); <c>POST /tray/decisions/{id}/answer</c> with one answer per step, none for a notice (200 with
    /// the decision, 409 with the reason when the core refuses it, "already answered" included);
    /// <c>POST /tray/candidates/{planId}/answer</c> with one option of a candidate's card (200 with the plan, 409 with the
    /// reason when the core refuses it, "already answered" included, 400 on an option the card does not name);
    /// <c>POST /tray/decisions/{id}/defer</c>, the panel's "later" on one decision (200 with the decision, 409 with the
    /// reason when the core refuses it);
    /// <c>POST /tray/candidates/merge</c> with the plan ids of two or more candidates (200 with the plan that stays, 409 with
    /// the reason when the core refuses it, 400 on a body that names none or a bad id). An answer's
    /// postpone carries its number and unit; one without, or outside 1 to 99, is a 400.
    /// <c>POST /tray/panel-code</c> (200 with a code good once and for 60 seconds) and <c>POST /tray/shutdown</c>
    /// (202, then the daemon stops) take the token only, never the panel's cookie: a page signed in neither mints codes
    /// nor stops the daemon. Every other route takes the token or the cookie.
    /// <c>POST /tray/capture/preview</c> and <c>POST /tray/capture</c> with <c>{"text", "quick", "noReminder"}</c>, the box
    /// that writes something down in one line: 200 with what the line would make, nothing written, or
    /// with what saving it made; 409 with the reason when the core refuses it; 400 on a body with no text or an unknown quick
    /// time. <c>POST /tray/steps/{id}/answer</c> with <c>{"option": "done" | "drop"}</c>, the panel's list, an answer recorded
    /// as any card's, and with <c>"undoCapture": true</c> and "drop" the box's "Undo", which drops
    /// the step it just saved and is not an answer: 200 with the plan, 409 when the core refuses
    /// it, 400 on any other option.
    /// <c>POST /tray/answers/{id}/undo</c>, the "Undo" of an answered card: 200 with the answer, marked
    /// undone; 409 with the reason when the core refuses it, the later answer to undo first included; 400 on a bad id.
    /// <c>POST /tray/capture</c> also takes the image pasted into the box, <c>"image": {"mediaType", "data"}</c> with the bytes as
    /// base64: saved with the line or neither; 409 with the reason for an image the core does
    /// not keep, 400 for data missing or not base64.
    /// <c>GET /tray/images/{id}</c>, an image kept with a step: its bytes with their media type
    /// and <c>Cache-Control: no-store</c>; 404 for an image this owner does not keep (its file deleted or gone included), 400
    /// on a bad id.
    /// The panel's People tab: <c>GET /tray/people</c> with <c>?search=</c> (200 with the
    /// people), <c>POST /tray/people</c> with <c>{"alias", "name", "address"}</c> (200 with the person added),
    /// <c>POST /tray/people/{id}</c> with the fields changed (200 with the person) and <c>POST /tray/people/{id}/remove</c>
    /// (200 with the person removed); 409 with the reason when the core refuses it, 400 on a bad id or body.
    /// The panel's form for a meeting's transcript: <c>POST /tray/transcripts</c> with
    /// <c>{"text", "subject", "start", "end", "attendees"}</c> (200 with what <c>add_transcript</c> answers); a time with no
    /// offset is read in the user's zone; 409 with the reason when the core refuses it, the same meeting given again included;
    /// 400 for a missing text, subject or start, or a time it cannot read.
    /// A transcript file from the Meetings tab, as <c>multipart/form-data</c> with the
    /// file in the part <c>file</c>: <c>POST /tray/transcripts/file/preview</c> (200 with what the file proposes, its subject,
    /// start, attendees and passages, nothing kept) and <c>POST /tray/transcripts/file</c> with the fields <c>subject</c>,
    /// <c>start</c>, <c>end</c>, <c>attendees</c> (one field per name) and <c>event</c> (200 with what <c>add_transcript</c>
    /// answers); 409 with the reason when the core refuses it; 400 for a body that is not a form, no file, no subject or start,
    /// or a time it cannot read; 413 for a file over 10 MB.
    /// The Suggestions tab: <c>GET /tray/suggestions</c> (200 with what
    /// <c>list_suggestions</c> answers by default; nothing logged); <c>POST /tray/suggestions/shown</c> with <c>{"ids"}</c>, the
    /// cards the tab showed while selected on a visible page (204, each open one logged shown once; 400 on a body with no ids or
    /// a bad id); <c>POST /tray/suggestions/ignore</c> with <c>{"id"}</c> and <c>POST /tray/suggestions/show</c> with
    /// <c>{"type"}</c> (200 with the tab's listing after the change, 409 with the reason when the core refuses it, 400 on a body
    /// that names none or a bad id). <c>POST /tray/capture</c> takes <c>"suggestion"</c>, the id of the suggestion the line acts
    /// on (400 on a bad id); the box's "Undo" puts that suggestion back open.
    /// The Meetings tab: <c>GET /tray/meetings</c> (200 with what <c>list_meetings</c> answers); <c>GET /tray/meetings/{id}</c>
    /// (200 with what <c>get_meeting</c> answers, 404 for a meeting loom does not hold, 400 on a bad id);
    /// <c>POST /tray/transcripts/skip</c> and <c>/fetch</c> with <c>{"event"}</c> (200 with the watch, 409 with the reason when
    /// the core refuses it, 400 with no event); <c>POST /tray/transcripts/skip-all</c> with <c>{"events"}</c>, the events of
    /// the missing rows the page shows, "Dismiss all" (200 with the watches skipped; an event no longer missing or not watched
    /// is passed over; 400 when the events are missing or empty).
    /// </summary>
    public static void MapTray(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var tray = endpoints.MapGroup(Prefix).WithLocalCredential(LocalCredential.TokenOrPanelSession);

        // Writing something down: the preview writes nothing; both are refused alike.
        tray.MapPost("/capture/preview", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            CaptureAsync(request, body => loom.PreviewCaptureAsync(body.Text!, body.Quick, body.NoReminder ?? false, body.Meeting, cancellationToken), cancellationToken));
        tray.MapPost("/capture", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            CaptureAsync(
                request,
                body => loom.CaptureAsync(
                    body.Text!, body.Quick, body.NoReminder ?? false, body.Image?.Data, body.Meeting,
                    body.Suggestion is { Length: > 0 } suggestion ? SuggestionId.Parse(suggestion) : null, cancellationToken),
                cancellationToken));

        // The Suggestions tab: its read logs nothing; the tab reports what it showed the
        // user, while selected on a visible page.
        tray.MapGet("/suggestions", async (LoomApp loom, CancellationToken cancellationToken) =>
            Results.Json(await loom.ListSuggestionsAsync(null, cancellationToken).ConfigureAwait(false), LoomJson.Options));
        tray.MapPost("/suggestions/shown", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            SuggestionsShownAsync(loom, request, cancellationToken));
        tray.MapPost("/suggestions/ignore", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            SuggestionAsync<TraySuggestionId>(
                loom,
                request,
                body => body?.Id is { Length: > 0 } id && SuggestionId.Parse(id) is var suggestion
                    ? (loom, ct) => loom.IgnoreSuggestionAsync(suggestion, ct)
                    : throw new JsonException("A suggestion is ignored with {\"id\": \"...\"}, the id list_suggestions gives."),
                cancellationToken));
        tray.MapPost("/suggestions/show", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            SuggestionAsync<TraySuggestionType>(
                loom,
                request,
                body => body?.Type is { Length: > 0 } type
                    ? (loom, ct) => loom.ShowSuggestionTypeAsync(type, ct)
                    : throw new JsonException("A hidden type is shown again with {\"type\": \"...\"}, the type the listing gives."),
                cancellationToken));

        tray.MapPost("/steps/{id}/answer", async (string id, LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
        {
            StepId step;
            DecisionOptionKind option;
            bool undoCapture;
            try
            {
                step = StepId.Parse(id);
                var body = await request.ReadFromJsonAsync<TrayStepOption>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
                option = body?.Option is DecisionOptionKind.Done or DecisionOptionKind.Drop
                    ? body.Option.Value
                    : throw new JsonException("A step is answered done or drop.");
                undoCapture = body.UndoCapture ?? false;
                if (undoCapture && option != DecisionOptionKind.Drop)
                {
                    throw new JsonException("The box's \"Undo\" drops the step it saved.");
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                // The box's "Undo" only takes back the line just saved, and puts back open a suggestion it acted on: it is not an
                // answer, and never shows among the answered.
                var plan = undoCapture
                    ? await loom.UndoCaptureAsync(step, cancellationToken).ConfigureAwait(false)
                    : await loom.AnswerStepAsync(step, option, cancellationToken).ConfigureAwait(false);
                return Results.Json(plan, LoomJson.Options);
            }
            catch (LoomCommandException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });

        tray.MapGet("/flyout", async (LoomApp loom, CancellationToken cancellationToken) =>
            await loom.GetFlyoutAsync(cancellationToken).ConfigureAwait(false) is { } flyout
                ? Results.Json(flyout, LoomJson.Options)
                : Results.NoContent());

        // The panel's read: built by the core like the flyout; it presents its candidates, no decision.
        tray.MapGet("/panel", async (LoomApp loom, CancellationToken cancellationToken) =>
            Results.Json(await loom.GetPanelAsync(cancellationToken).ConfigureAwait(false), LoomJson.Options));

        // Which loom answers: the panel shows its version, so that an update can be checked from the page.
        tray.MapGet("/about", (DaemonInfo info) => Results.Json(info, LoomJson.Options));

        tray.MapPost("/flyout/shown", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            ReportAsync(request, report => loom.FlyoutShownAsync(report, cancellationToken), cancellationToken));
        tray.MapPost("/flyout/later", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            ReportAsync(request, report => loom.FlyoutLaterAsync(report, cancellationToken), cancellationToken));
        tray.MapPost("/flyout/dismissed", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            ReportAsync(request, report => loom.FlyoutDismissedAsync(report, cancellationToken), cancellationToken));

        tray.MapPost("/decisions/{id}/answer", async (string id, LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
        {
            DecisionId decision;
            IReadOnlyList<StepAnswer> answers;
            try
            {
                decision = DecisionId.Parse(id);
                var body = await request.ReadFromJsonAsync<TrayAnswer>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
                var inputs = body?.Answers ?? [];
                if (inputs.Any(a => a is null))
                {
                    throw new JsonException("The answers list contains a null entry.");
                }

                answers = [.. inputs.Select(a => new StepAnswer(StepId.Parse(a.StepId), a.Option, a.Person, a.Postponed(), a.Meeting))];
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentNullException)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Json(await loom.AnswerDecisionAsync(decision, answers, cancellationToken).ConfigureAwait(false), LoomJson.Options);
            }
            catch (LoomCommandException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // The panel is not a flyout: it reports no "later" for the noise log, it defers the one decision.
        tray.MapPost("/decisions/{id}/defer", async (string id, LoomApp loom, CancellationToken cancellationToken) =>
        {
            DecisionId decision;
            try
            {
                decision = DecisionId.Parse(id);
            }
            catch (FormatException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Json(await loom.DeferDecisionAsync(decision, cancellationToken).ConfigureAwait(false), LoomJson.Options);
            }
            catch (LoomCommandException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // "Undo" on an answered card: the daemon puts back what the answer changed.
        tray.MapPost("/answers/{id}/undo", async (string id, LoomApp loom, CancellationToken cancellationToken) =>
        {
            AnswerId answer;
            try
            {
                answer = AnswerId.Parse(id);
            }
            catch (FormatException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Json(await loom.UndoAnswerAsync(answer, cancellationToken).ConfigureAwait(false), LoomJson.Options);
            }
            catch (LoomCommandException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // An image kept with a step: never cached, since it is the user's and is deleted later.
        tray.MapGet("/images/{id}", async (string id, LoomApp loom, HttpContext context, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            ImageId image;
            try
            {
                image = ImageId.Parse(id);
            }
            catch (FormatException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            return await loom.GetImageAsync(image, cancellationToken).ConfigureAwait(false) is { } content
                ? Results.Bytes(content.Bytes, MediaTypeOf(content.Image.MediaType))
                : Results.Problem(detail: "loom keeps no such image.", statusCode: StatusCodes.Status404NotFound);
        });

        // The People tab, and the box's "Remember ...", which adds a person.
        tray.MapGet("/people", async (string? search, LoomApp loom, CancellationToken cancellationToken) =>
            Results.Json(await loom.ListPeopleAsync(search, cancellationToken).ConfigureAwait(false), LoomJson.Options));
        tray.MapPost("/people", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            PersonAsync(
                request,
                id: null,
                PersonBody.Whole,
                (_, body) => loom.AddPersonAsync(body!.Alias!, body.Name!, body.Address!, cancellationToken),
                cancellationToken));
        tray.MapPost("/people/{id}", (string id, LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            PersonAsync(
                request,
                id,
                PersonBody.Changes,
                (person, body) => loom.EditPersonAsync(person!.Value, body!.Alias, body.Name, body.Address, cancellationToken),
                cancellationToken));
        tray.MapPost("/people/{id}/remove", (string id, LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            PersonAsync(request, id, PersonBody.None, (person, _) => loom.RemovePersonAsync(person!.Value, cancellationToken), cancellationToken));

        // The Meetings tab: its read is list_meetings', its "Skip" skip_transcript's, and
        // the form for a transcript, with the event "Paste it" links, add_transcript's.
        tray.MapGet("/meetings", async (LoomApp loom, CancellationToken cancellationToken) =>
            Results.Json(await loom.ListMeetingsAsync(cancellationToken).ConfigureAwait(false), LoomJson.Options));
        // The Meetings tab's search box: search_meetings' answer for ?q=,
        // a query that finds nothing included; no q is a request the panel never makes. No LLM call: the panel never recalls.
        tray.MapGet("/meetings/search", async (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            request.Query.TryGetValue("q", out var query) && query.Count > 0
                ? Results.Json(await loom.SearchMeetingsAsync(query.ToString(), cancellationToken).ConfigureAwait(false), LoomJson.Options)
                : Results.Problem(detail: "The search needs its words, as q.", statusCode: StatusCodes.Status400BadRequest));
        // A meeting's row opened in the Meetings tab: get_meeting's answer, for its decisions' texts.
        tray.MapGet("/meetings/{id}", async (string id, LoomApp loom, CancellationToken cancellationToken) =>
        {
            MeetingId meeting;
            try
            {
                meeting = MeetingId.Parse(id);
            }
            catch (FormatException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            return await loom.GetMeetingAsync(meeting, cancellationToken).ConfigureAwait(false) is { } detail
                ? Results.Json(detail, LoomJson.Options)
                : Results.Problem(detail: "loom keeps no such meeting.", statusCode: StatusCodes.Status404NotFound);
        });
        tray.MapPost("/transcripts/skip", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            WatchAnswerAsync(request, "skipped", loom.SkipTranscriptAsync, cancellationToken));
        // "Dismiss all": "Skip" at once for the missing transcripts the page shows, by their events; the panel's alone, no MCP tool.
        tray.MapPost("/transcripts/skip-all", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            SkipAllAsync(loom, request, cancellationToken));
        // "Take it from Fireflies" (or "from Teams"), as "Skip" is answered.
        tray.MapPost("/transcripts/fetch", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            WatchAnswerAsync(request, "taken from its other source", loom.FetchTranscriptAsync, cancellationToken));
        tray.MapPost("/transcripts", (LoomApp loom, DaemonSettings daemon, HttpRequest request, CancellationToken cancellationToken) =>
            TranscriptAsync(loom, daemon.Settings.TimeZone, request, cancellationToken));
        // A transcript file from the Meetings tab: what it proposes, nothing kept, and the
        // file itself with the fields the user confirmed, add_transcript_file's path for a file the panel uploads.
        tray.MapPost("/transcripts/file/preview", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            TranscriptFilePreviewAsync(loom, request, cancellationToken));
        tray.MapPost("/transcripts/file", (LoomApp loom, DaemonSettings daemon, HttpRequest request, CancellationToken cancellationToken) =>
            TranscriptFileAsync(loom, daemon.Settings.TimeZone, request, cancellationToken));

        // The opener's code: never cached, since it signs a browser in.
        tray.MapPost("/panel-code", (HttpContext context, PanelCodes codes) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new PanelCode(codes.Issue()), LoomJson.Options);
        }).WithLocalCredential(LocalCredential.Token);

        // "Quit loom": the daemon stops once the answer is sent, so that the tray learns it was heard.
        tray.MapPost("/shutdown", (HttpContext context, IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        {
            var logger = loggers.CreateLogger(typeof(TrayApi).FullName!);
            DaemonLog.StopAsked(logger);
            context.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Accepted();
        }).WithLocalCredential(LocalCredential.Token);

        // Merging candidates is the panel's and the flyout's; MCP has merge_candidates.
        tray.MapPost("/candidates/merge", (LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
            MergeAsync(loom, request, cancellationToken));

        tray.MapPost("/candidates/{planId}/answer", async (string planId, LoomApp loom, HttpRequest request, CancellationToken cancellationToken) =>
        {
            PlanId plan;
            CandidateOptionKind option;
            try
            {
                plan = PlanId.Parse(planId);
                var body = await request.ReadFromJsonAsync<TrayCandidateAnswer>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
                option = body?.Option ?? throw new JsonException("The answer names one option of the candidate's card.");
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Json(await loom.AnswerCandidateAsync(plan, option, cancellationToken).ConfigureAwait(false), LoomJson.Options);
            }
            catch (LoomCommandException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        });
    }

    // A command on the user's people: a bad id, a body that is not JSON, and an addition without each of alias,
    // name and address are 400; a refusal of the core's is 409 with its reason.
    private static async Task<IResult> PersonAsync(
        HttpRequest request, string? id, PersonBody expected, Func<PersonId?, TrayPerson?, Task<Person>> command, CancellationToken cancellationToken)
    {
        PersonId? person = null;
        TrayPerson? body = null;
        try
        {
            if (id is not null)
            {
                person = PersonId.Parse(id);
            }

            if (expected != PersonBody.None)
            {
                body = await request.ReadFromJsonAsync<TrayPerson>(LoomJson.Options, cancellationToken).ConfigureAwait(false)
                    ?? throw new JsonException("A person's fields are sent as a JSON object.");
                if (expected == PersonBody.Whole && body is not { Alias: not null, Name: not null, Address: not null })
                {
                    throw new JsonException("A person is added as {\"alias\": \"...\", \"name\": \"...\", \"address\": \"...\"}.");
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await command(person, body).ConfigureAwait(false), LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // A meeting's transcript from the panel's form: a body with no text, subject or start, or a
    // time it cannot read, is 400; a refusal of the core's, the same meeting given again included, is 409 with its reason.
    private static async Task<IResult> TranscriptAsync(LoomApp loom, TimeZoneInfo zone, HttpRequest request, CancellationToken cancellationToken)
    {
        TrayTranscript body;
        DateTimeOffset start;
        DateTimeOffset? end;
        try
        {
            body = await request.ReadFromJsonAsync<TrayTranscript>(LoomJson.Options, cancellationToken).ConfigureAwait(false) is { Text: not null, Subject: not null, Start: not null } read
                ? read
                : throw new JsonException("A transcript is sent as {\"text\": \"...\", \"subject\": \"...\", \"start\": \"...\"}, with \"end\" and \"attendees\" when known.");
            start = MeetingTime(body.Start!, zone);
            end = body.End is { Length: > 0 } given ? MeetingTime(given, zone) : null;
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(
                await loom.AddTranscriptAsync(
                    body.Text!, body.Subject!, start, end, body.Attendees, body.Event is { Length: > 0 } eventId ? eventId : null, cancellationToken)
                    .ConfigureAwait(false),
                LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // An answer to a missing transcript by its calendar event, "Skip" or "Take it from" the other source: the watch's summary, a conflict with the core's reason when the command refuses, and a
    // bad request without an event.
    private static async Task<IResult> WatchAnswerAsync(
        HttpRequest request,
        string answered,
        Func<string, CancellationToken, Task<TranscriptWatchSummary>> command,
        CancellationToken cancellationToken)
    {
        string eventId;
        try
        {
            eventId = await request.ReadFromJsonAsync<TraySkip>(LoomJson.Options, cancellationToken).ConfigureAwait(false) is { Event: { Length: > 0 } given }
                ? given
                : throw new JsonException($"A missing transcript is {answered} with {{\"event\": \"...\"}}, the event list_meetings gives.");
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await command(eventId, cancellationToken).ConfigureAwait(false), LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // "Dismiss all" with the events of the rows the page shows: the watches skipped, and a bad request without events.
    private static async Task<IResult> SkipAllAsync(LoomApp loom, HttpRequest request, CancellationToken cancellationToken)
    {
        string[] events;
        try
        {
            events = await request.ReadFromJsonAsync<TraySkipAll>(LoomJson.Options, cancellationToken).ConfigureAwait(false) is { Events: { Length: > 0 } given }
                && given.All(e => !string.IsNullOrEmpty(e))
                ? [.. given.OfType<string>()]
                : throw new JsonException("\"Dismiss all\" is sent with {\"events\": [\"...\"]}, the events of the missing transcripts list_meetings gives.");
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Json(await loom.SkipMissingTranscriptsAsync(events, cancellationToken).ConfigureAwait(false), LoomJson.Options);
    }

    // A transcript file's proposal: the file read and nothing kept.
    private static async Task<IResult> TranscriptFilePreviewAsync(LoomApp loom, HttpRequest request, CancellationToken cancellationToken)
    {
        var (_, file, problem) = await TranscriptFormAsync(request, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        try
        {
            var content = file!.OpenReadStream();
            await using (content.ConfigureAwait(false))
            {
                return Results.Json(await loom.PreviewTranscriptFileAsync(file.FileName, content, cancellationToken).ConfigureAwait(false), LoomJson.Options);
            }
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // A transcript file with the fields the user confirmed: a time read as the paste form's.
    private static async Task<IResult> TranscriptFileAsync(LoomApp loom, TimeZoneInfo zone, HttpRequest request, CancellationToken cancellationToken)
    {
        var (form, file, problem) = await TranscriptFormAsync(request, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        string subject;
        DateTimeOffset start;
        DateTimeOffset? end;
        try
        {
            subject = form!["subject"] is { Count: > 0 } named && named.ToString().Length > 0
                ? named.ToString()
                : throw new JsonException("A transcript file is sent with its meeting's \"subject\" and \"start\".");
            start = form["start"] is { Count: > 0 } began && began.ToString().Length > 0
                ? MeetingTime(began.ToString(), zone)
                : throw new JsonException("A transcript file is sent with its meeting's \"subject\" and \"start\".");
            end = form["end"] is { Count: > 0 } ended && ended.ToString().Length > 0 ? MeetingTime(ended.ToString(), zone) : null;
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        string[] attendees = [.. form["attendees"].Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!)];
        var eventId = form["event"].ToString() is { Length: > 0 } linked ? linked : null;
        try
        {
            var content = file!.OpenReadStream();
            await using (content.ConfigureAwait(false))
            {
                return Results.Json(
                    await loom.AddTranscriptFileAsync(file.FileName, content, subject, start, end, attendees, eventId, cancellationToken)
                        .ConfigureAwait(false),
                    LoomJson.Options);
            }
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // The form of a transcript file and its file part, or the answer that refuses it: 400 for a body that is not a form or a
    // form with no file, 413 for a file over the reader's 10 MB. A form larger than the file's limit and some room for the
    // fields is not read past it. The form's buffered copy of the file stays in memory and goes with the request
    // (TranscriptFileForm).
    private static async Task<(IFormCollection? Form, IFormFile? File, IResult? Problem)> TranscriptFormAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return (null, null, Results.Problem(
                detail: "A transcript file is sent as multipart/form-data, the file in the part \"file\".", statusCode: StatusCodes.Status400BadRequest));
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(TranscriptFileForm(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return (null, null, Results.Problem(
                detail: "The file is larger than 10 MB, the most loom reads.", statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        if (form.Files.GetFile("file") is not { } file)
        {
            return (form, null, Results.Problem(
                detail: "A transcript file is sent in the part \"file\" of the form.", statusCode: StatusCodes.Status400BadRequest));
        }

        return file.Length > TranscriptFileReader.MaxBytes
            ? (form, file, Results.Problem(detail: TranscriptFileReader.TooLarge(file.FileName), statusCode: StatusCodes.Status413PayloadTooLarge))
            : (form, file, null);
    }

    // What a transcript file's form may hold beyond the file: its fields and the parts' headers.
    private const long FormRoom = 1024 * 1024;

    /// <summary>
    /// How the tray reads a transcript file's form: a part is read up to the
    /// reader's 10 MB and the room for the fields, and buffered in memory up to that same size, so that an upload never goes to
    /// ASP.NET Core's temporary file (by default past 64 KB), where a daemon stopped mid-request would leave the transcript on
    /// disk. A larger part is refused before it is buffered past the limit.
    /// </summary>
    public static FormOptions TranscriptFileForm() => new()
    {
        MultipartBodyLengthLimit = TranscriptFileReader.MaxBytes + FormRoom,
        MemoryBufferThreshold = (int)(TranscriptFileReader.MaxBytes + FormRoom),
    };

    // A meeting's start or end: with no offset, as a date-and-time field gives it ("2026-11-03T14:00"), it is the user's wall
    // clock; with one, it is taken as it is.
    private static DateTimeOffset MeetingTime(string text, TimeZoneInfo zone)
    {
        string[] local = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"];
        if (DateTime.TryParseExact(text, local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
        {
            return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        }

        string[] instant = ["yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];
        return DateTimeOffset.TryParseExact(text, instant, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at
            : throw new JsonException($"\"{text}\" is not a date and time such as 2026-11-03T14:00 or 2026-11-03T14:00:00+01:00.");
    }

    // What a command on the people reads from the body: every field to add a person, the fields changed, or nothing.
    private enum PersonBody
    {
        Whole,
        Changes,
        None,
    }

    // The media type an image is served with, from what its first bytes said it is.
    private static string MediaTypeOf(ImageMediaType mediaType) => mediaType == ImageMediaType.Jpeg ? "image/jpeg" : "image/png";

    private static async Task<IResult> CaptureAsync<T>(HttpRequest request, Func<TrayCapture, Task<T>> command, CancellationToken cancellationToken)
    {
        TrayCapture body;
        try
        {
            body = await request.ReadFromJsonAsync<TrayCapture>(LoomJson.Options, cancellationToken).ConfigureAwait(false) is { Text: not null } read
                ? read
                : throw new JsonException("A line to write down is sent as {\"text\": \"...\"}.");
            if (body.Image is { Data: null })
            {
                throw new JsonException("An image is sent as {\"mediaType\": \"...\", \"data\": \"<base64>\"}.");
            }

            if (body.Suggestion is { Length: > 0 } suggestion && !Guid.TryParse(suggestion, CultureInfo.InvariantCulture, out _))
            {
                throw new JsonException($"\"{suggestion}\" is not a suggestion id.");
            }
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await command(body).ConfigureAwait(false), LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // A command of the Suggestions tab: a body that is not JSON, names nothing or a bad id is 400; a refusal of the core's is
    // 409 with its reason; done, the core's listing after it.
    private static async Task<IResult> SuggestionAsync<TBody>(
        LoomApp loom,
        HttpRequest request,
        Func<TBody?, Func<LoomApp, CancellationToken, Task<SuggestionList>>> command,
        CancellationToken cancellationToken)
    {
        Func<LoomApp, CancellationToken, Task<SuggestionList>> run;
        try
        {
            run = command(await request.ReadFromJsonAsync<TBody>(LoomJson.Options, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await run(loom, cancellationToken).ConfigureAwait(false), LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    // The suggestions the Suggestions tab showed: 204 once logged; 400 on a body with no ids or a
    // bad id; 409 with the core's reason.
    private static async Task<IResult> SuggestionsShownAsync(LoomApp loom, HttpRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<SuggestionId> shown;
        try
        {
            var body = await request.ReadFromJsonAsync<TraySuggestionsShown>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
            shown = [.. (body?.Ids ?? throw new JsonException("The suggestions shown are sent as {\"ids\": [\"...\"]}.")).Select(SuggestionId.Parse)];
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentNullException)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            await loom.SuggestionsShownAsync(shown, cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> MergeAsync(LoomApp loom, HttpRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<PlanId> plans;
        try
        {
            var body = await request.ReadFromJsonAsync<TrayMerge>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
            plans = [.. (body?.Plans ?? throw new JsonException("A merge names the candidates' plan ids.")).Select(PlanId.Parse)];
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentNullException)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Json(await loom.MergeCandidatesAsync(plans, cancellationToken).ConfigureAwait(false), LoomJson.Options);
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> ReportAsync(HttpRequest request, Func<FlyoutReport, Task> report, CancellationToken cancellationToken)
    {
        FlyoutReport? body;
        try
        {
            body = await request.ReadFromJsonAsync<FlyoutReport>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        if (body is null)
        {
            return Results.Problem(detail: "The report names the flyout's decisions.", statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            await report(body).ConfigureAwait(false);
            return Results.NoContent();
        }
        catch (LoomCommandException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}

/// <summary>The answer to one decision, as the tray sends it: one answer per step, none for a notice.</summary>
public sealed record TrayAnswer(StepAnswerInput[]? Answers);

/// <summary>The candidates to merge, as the tray and the panel send them.</summary>
public sealed record TrayMerge(string[]? Plans);

/// <summary>The answer to one candidate of the digest, as the tray sends it: one option of its card.</summary>
public sealed record TrayCandidateAnswer(CandidateOptionKind? Option);

/// <summary>
/// A line to write down, or to read before saving, as the box and the terminal send it: the line, the
/// quick time picked, "No reminder", the image pasted into the box, if any, which the preview
/// does not read, and the meeting picked for a line that waits on a meeting with someone, or none for the best
/// guess; and the suggestion the line acts on, if any.
/// </summary>
public sealed record TrayCapture(
    string? Text, QuickTime? Quick, bool? NoReminder, TrayImage? Image = null, string? Meeting = null, string? Suggestion = null);

/// <summary>
/// The suggestions the Suggestions tab showed, as it reports them while it is the selected tab of a visible page: their ids.
/// </summary>
public sealed record TraySuggestionsShown(string[]? Ids);

/// <summary>"Ignore" on a suggestion, as the Suggestions tab sends it: its id.</summary>
public sealed record TraySuggestionId(string? Id);

/// <summary>"Show again" on a hidden type, as the Suggestions tab sends it: the type.</summary>
public sealed record TraySuggestionType(string? Type);

/// <summary>
/// An image pasted into the box: the media type the box declares, which is taken and ignored,
/// since its first bytes decide what it is, and its bytes as base64.
/// </summary>
public sealed record TrayImage(string? MediaType, byte[]? Data);

/// <summary>
/// The answer to one step of the panel's list, done or drop, or, with <paramref name="UndoCapture"/>,
/// the box's "Undo", drop, which is not an answer.
/// </summary>
public sealed record TrayStepOption(DecisionOptionKind? Option, bool? UndoCapture = null);

/// <summary>
/// A person of the user's list as the panel's People tab and the box's "Remember ..." send it: all three to add one, the fields changed to edit one.
/// </summary>
public sealed record TrayPerson(string? Alias, string? Name, string? Address);

/// <summary>
/// A meeting's transcript as the panel's form sends it: the text, the subject, the start and,
/// when known, the end, each a date and time with or without an offset, and the attendees by name; with "Paste it", the
/// calendar event of the missing transcript it answers.
/// </summary>
public sealed record TrayTranscript(
    string? Text, string? Subject, string? Start, string? End = null, string[]? Attendees = null, string? Event = null);

/// <summary>
/// "Skip" on a missing transcript, as the Meetings tab sends it, and "Take it from" its other
/// source: its calendar event.
/// </summary>
public sealed record TraySkip(string? Event);

/// <summary>"Dismiss all" on the Meetings tab: the events of the missing transcripts the page shows.</summary>
public sealed record TraySkipAll(string?[]? Events);
