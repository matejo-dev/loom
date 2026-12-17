using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Images;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Storage;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// A line written down with an image pasted into the box: saved with its line or not at
/// all, its bytes in a file beside the database and a row in the store, read by no model, shown on the step's card, said by
/// <c>get_plan</c> without its bytes, left as it is by an edit, and its file deleted by the poll two days (by default) after
/// the step is done or dropped, the row kept with a plan event. It is Wednesday 4 November 2026, 10:30 in the user's zone
/// (+01:00), 09:30 UTC, and the day starts at 09:00.
/// </summary>
public sealed class CaptureImageTests : IDisposable
{
    private const string EmptyLine = "The line is empty; there is nothing to write down. Nothing was saved.";

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private string ImagesFolder => Path.Combine(Path.GetDirectoryName(_h.Store.Path)!, "images");

    private string[] ImageFiles => Directory.Exists(ImagesFolder) ? Directory.GetFiles(ImagesFolder) : [];

    private async Task<PlanDetail> DetailAsync(PlanId plan) => Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan, Ct));

    [Fact]
    public async Task A_line_with_a_png_is_saved_with_its_image_kept_as_received_in_a_file_and_get_plan_says_the_step_has_it()
    {
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, false, TestImages.Png, Ct);

        var image = Assert.Single((await DetailAsync(captured.Plan.Id)).Images);
        Assert.Equal(
            (captured.Step, ImageMediaType.Png, (long)TestImages.Png.Length, _h.Time.GetUtcNow(), (DateTimeOffset?)null),
            (image.Step, image.MediaType, image.Size, image.ReceivedAt, image.DeletedAt));
        var content = Assert.IsType<ImageContent>(await _h.App.GetImageAsync(image.Id, Ct));
        Assert.Equal(TestImages.Png, content.Bytes);
        Assert.Equal([Path.Combine(ImagesFolder, image.Id + ".png")], ImageFiles);
        Assert.Equal(TestImages.Png, await File.ReadAllBytesAsync(Path.Combine(ImagesFolder, image.Id + ".png"), Ct));
        Assert.Empty(_h.Extraction.Requests);
    }

    [Fact]
    public async Task A_jpeg_declared_by_nothing_but_its_bytes_is_kept_as_a_jpg_file()
    {
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, false, TestImages.Jpeg, Ct);

        var image = Assert.Single((await DetailAsync(captured.Plan.Id)).Images);
        Assert.Equal(ImageMediaType.Jpeg, image.MediaType);
        Assert.Equal([Path.Combine(ImagesFolder, image.Id + ".jpg")], ImageFiles);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_image_with_an_empty_line_is_refused_as_an_empty_line_is_and_nothing_is_saved(string line)
    {
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync(line, null, false, TestImages.Png, Ct));

        Assert.Equal(EmptyLine, refused.Message);
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
        Assert.Empty(ImageFiles);
    }

    [Fact]
    public async Task A_line_with_an_image_loom_does_not_keep_is_refused_whole_with_the_images_reason_and_nothing_is_saved()
    {
        var gif = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync("Comprare il latte", null, false, TestImages.Gif, Ct));
        var large = await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.CaptureAsync("Comprare il latte", null, false, TestImages.PngOfSize(PastedImage.MaxBytes + 1), Ct));

        Assert.Equal("The image is neither a PNG nor a JPEG, so it is not kept. Nothing was saved.", gif.Message);
        Assert.Equal("The image is larger than 10 MB, so it is not kept. Nothing was saved.", large.Message);
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Empty(ImageFiles);
    }

    [Fact]
    public async Task A_line_with_no_image_has_none_and_an_edit_of_the_step_leaves_an_image_as_it_is()
    {
        var alone = await _h.App.CaptureAsync("Comprare il latte", null, false, null, Ct);
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, false, TestImages.Png, Ct);
        var image = Assert.Single((await DetailAsync(captured.Plan.Id)).Images);

        await _h.App.EditStepAsync(captured.Step, new StepEdit(Description: "Rispondere a Luca sul layout nuovo"), Ct);

        Assert.Empty((await DetailAsync(alone.Plan.Id)).Images);
        Assert.Equal(image, Assert.Single((await DetailAsync(captured.Plan.Id)).Images));
        Assert.Equal(TestImages.Png, Assert.IsType<ImageContent>(await _h.App.GetImageAsync(image.Id, Ct)).Bytes);
    }

    [Fact]
    public async Task The_image_is_on_the_steps_card_in_your_list_in_the_flyout_and_among_the_answered()
    {
        var listed = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, true, TestImages.Png, Ct);
        var due = await _h.App.CaptureAsync("Chiamare Anna domani alle 10", null, false, TestImages.Jpeg, Ct);
        var listedImage = Assert.Single((await DetailAsync(listed.Plan.Id)).Images).Id;
        var dueImage = Assert.Single((await DetailAsync(due.Plan.Id)).Images).Id;

        // The line with a reminder is on the list too, with its own image, until it reminds.
        var list = (await _h.App.GetPanelAsync(Ct)).List;
        Assert.Equal(listedImage, list.Single(i => i.Id == listed.Step).Image);
        Assert.Equal(dueImage, list.Single(i => i.Id == due.Step).Image);

        await _h.PollAtAsync(new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));
        var card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal(dueImage, Assert.Single(card.Steps).Image);

        await _h.App.AnswerStepAsync(listed.Step, DecisionOptionKind.Done, Ct);

        var answered = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        Assert.Equal(listedImage, answered.Image);
    }

    [Theory]
    [InlineData(StepState.Done)]
    [InlineData(StepState.Dropped)]
    public async Task Two_days_after_the_step_is_done_or_dropped_the_poll_deletes_the_file_keeps_the_row_and_writes_image_deleted(StepState closed)
    {
        // Dropped is also what the box's "Undo" does: its image follows the same count.
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, true, TestImages.Png, Ct);
        var image = Assert.Single((await DetailAsync(captured.Plan.Id)).Images);
        var closedAt = _h.Time.GetUtcNow();
        if (closed == StepState.Done)
        {
            await _h.App.MarkStepDoneAsync(captured.Step, Ct);
        }
        else
        {
            await _h.App.DropStepAsync(captured.Step, Ct);
        }

        await _h.PollAtAsync(closedAt.AddDays(2));
        Assert.NotNull(await _h.App.GetImageAsync(image.Id, Ct));
        Assert.Single(ImageFiles);

        var deletedAt = closedAt.AddDays(2).AddMinutes(15);
        await _h.PollAtAsync(deletedAt);

        Assert.Null(await _h.App.GetImageAsync(image.Id, Ct));
        Assert.Empty(ImageFiles);
        var detail = await DetailAsync(captured.Plan.Id);
        Assert.Equal(image with { DeletedAt = deletedAt }, Assert.Single(detail.Images));
        var deleted = Assert.Single(detail.History, e => e.Kind == PlanEventKind.ImageDeleted);
        Assert.Equal((deletedAt, (StepId?)captured.Step), (deleted.At, deleted.Step));

        await _h.PollAtAsync(deletedAt.AddDays(1));

        Assert.Single((await DetailAsync(captured.Plan.Id)).History, e => e.Kind == PlanEventKind.ImageDeleted);
    }

    [Fact]
    public async Task The_image_of_a_step_still_to_answer_is_never_deleted()
    {
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", null, true, TestImages.Png, Ct);
        var image = Assert.Single((await DetailAsync(captured.Plan.Id)).Images);

        await _h.PollAtAsync(_h.Time.GetUtcNow().AddDays(40));

        Assert.NotNull(await _h.App.GetImageAsync(image.Id, Ct));
        Assert.Null(Assert.Single((await DetailAsync(captured.Plan.Id)).Images).DeletedAt);
    }

    [Fact]
    public async Task When_the_plans_transaction_fails_the_file_written_before_it_is_removed_and_nothing_is_saved()
    {
        using var folder = new TempFolder();
        var store = SqliteStore.Open(folder.File("loom.db"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using var app = LoomApp.Open(new OwnerId("dario"), new LoomPorts(new FailingStore(store), new StubExtraction(), time), CoreHarness.Settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => app.CaptureAsync("Rispondere a Luca sul layout", null, false, TestImages.Png, Ct));

        var images = Path.Combine(folder.Path, "images");
        Assert.Empty(Directory.Exists(images) ? Directory.GetFiles(images) : []);
        Assert.Empty(await app.ListPlansAsync(Ct));
        using var owner = store.ForOwner(new OwnerId("dario"));
        using var tx = owner.Begin();
        Assert.Empty(tx.Images.Kept());
    }

    /// <summary>The real store, except that inserting an excerpt, which saving a line does inside its transaction, fails.</summary>
    private sealed class FailingStore(IStore inner) : IStore
    {
        public IOwnerStore ForOwner(OwnerId owner) => new Owner(inner.ForOwner(owner));

        private sealed class Owner(IOwnerStore inner) : IOwnerStore
        {
            public IImageFiles ImageFiles => inner.ImageFiles;

            public IStoreTransaction Begin() => new Transaction(inner.Begin());

            public void Dispose() => inner.Dispose();
        }

        private sealed class Transaction(IStoreTransaction inner) : IStoreTransaction
        {
            public IPlanRepository Plans => inner.Plans;

            public IExcerptRepository Excerpts => new FailingExcerpts(inner.Excerpts);

            public ISuggestionRepository Suggestions => inner.Suggestions;

            public INoiseLog Noise => inner.Noise;

            public ISourceRecordRepository Sources => inner.Sources;

            public IProposedStepRepository ProposedSteps => inner.ProposedSteps;

            public IAnalysisRepository Analyses => inner.Analyses;

            public IProviderCallRepository ProviderCalls => inner.ProviderCalls;

            public IDecisionRepository Decisions => inner.Decisions;

            public IMentionRepository Mentions => inner.Mentions;

            public ICalendarRepository Calendar => inner.Calendar;

            public IAnswerRepository Answers => inner.Answers;

            public IStepImageRepository Images => inner.Images;

            public IPersonRepository People => inner.People;

            public IMeetingRepository Meetings => inner.Meetings;

            public ITranscriptWatchRepository TranscriptWatches => inner.TranscriptWatches;

            public ITeamKeysRepository TeamKeys => inner.TeamKeys;

            public void Commit() => inner.Commit();

            public void Dispose() => inner.Dispose();
        }

        private sealed class FailingExcerpts(IExcerptRepository inner) : IExcerptRepository
        {
            public Excerpt? Get(ExcerptId id) => inner.Get(id);

            public Excerpt? Find(SourceKey source, string contentHash) => inner.Find(source, contentHash);

            public IReadOnlyList<Excerpt> List(ExcerptStatus status) => inner.List(status);

            public void Insert(Excerpt excerpt) => throw new InvalidOperationException("injected failure of the plan's transaction");

            public void Update(Excerpt excerpt) => inner.Update(excerpt);
        }
    }
}
