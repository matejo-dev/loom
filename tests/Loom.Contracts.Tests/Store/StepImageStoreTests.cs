using Loom.Core;
using Loom.Core.Images;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The images kept with steps on the real SQLite engine and file system: a row per
/// image in <c>step_image</c> (owner, image, step, media type, size, received at, deleted at), never removed, marked deleted
/// once by compare-and-set, one owner's only; and the image's file, <c>images/&lt;id&gt;.&lt;png|jpg&gt;</c> beside the
/// database, written atomically, read and deleted by id. A restart is opening the same file again.
/// </summary>
public sealed class StepImageStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    private string ImagesFolder => Path.Combine(_folder.Path, "images");

    public void Dispose() => _folder.Dispose();

    private static StepImage AnImage(DateTimeOffset at, ImageMediaType mediaType = ImageMediaType.Png) =>
        new(ImageId.New(), StepId.New(), mediaType, 70, at);

    [Fact]
    public void An_image_reads_back_after_a_restart_by_its_id_and_by_its_step()
    {
        var image = AnImage(T0, ImageMediaType.Jpeg);
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Images.Insert(image);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(image, read.Images.Get(image.Id));
        Assert.Equal(image, read.Images.OfStep(image.Step));
        Assert.Null(read.Images.Get(ImageId.New()));
        Assert.Null(read.Images.OfStep(StepId.New()));
    }

    [Fact]
    public void The_images_kept_are_listed_oldest_first_and_one_marked_deleted_once_stays_with_its_time_and_leaves_the_list()
    {
        var early = AnImage(T0);
        var late = AnImage(T0.AddHours(2));
        var later = AnImage(T0.AddHours(3));
        var deletedAt = T0.AddDays(3);
        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            tx.Images.Insert(later);
            tx.Images.Insert(early);
            tx.Images.Insert(late);
            tx.Commit();
        }

        using (var tx = owner.Begin())
        {
            Assert.Equal([early, late, later], tx.Images.Kept());
            Assert.True(tx.Images.MarkDeleted(late.Id, deletedAt));
            Assert.False(tx.Images.MarkDeleted(late.Id, deletedAt.AddHours(1)));
            Assert.False(tx.Images.MarkDeleted(ImageId.New(), deletedAt));
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal([early, later], read.Images.Kept());
        Assert.Equal(late with { DeletedAt = deletedAt }, read.Images.Get(late.Id));
    }

    [Fact]
    public void Another_owner_neither_reads_lists_nor_marks_an_image()
    {
        var image = AnImage(T0);
        var store = SqliteStore.Open(DbPath);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Images.Insert(image);
            tx.Commit();
        }

        using (var other = store.ForOwner(Anna))
        using (var tx = other.Begin())
        {
            Assert.Null(tx.Images.Get(image.Id));
            Assert.Null(tx.Images.OfStep(image.Step));
            Assert.Empty(tx.Images.Kept());
            Assert.False(tx.Images.MarkDeleted(image.Id, T0.AddDays(3)));
            tx.Commit();
        }

        using var dario = store.ForOwner(Dario);
        using var read = dario.Begin();
        Assert.Null(Assert.IsType<StepImage>(read.Images.Get(image.Id)).DeletedAt);
    }

    [Theory]
    [InlineData(ImageMediaType.Png, ".png")]
    [InlineData(ImageMediaType.Jpeg, ".jpg")]
    public void A_file_is_written_beside_the_database_under_images_named_by_its_id_and_kind_leaving_no_other_file(
        ImageMediaType mediaType, string extension)
    {
        var id = ImageId.New();
        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);

        owner.ImageFiles.Write(id, mediaType, TestImages.Png);

        Assert.Equal([Path.Combine(ImagesFolder, id + extension)], Directory.GetFiles(ImagesFolder));
        Assert.Equal(TestImages.Png, File.ReadAllBytes(Path.Combine(ImagesFolder, id + extension)));
        Assert.Equal(TestImages.Png, owner.ImageFiles.Read(id, mediaType));
    }

    [Fact]
    public void A_file_is_deleted_once_and_a_file_that_is_not_there_reads_as_none()
    {
        var id = ImageId.New();
        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        owner.ImageFiles.Write(id, ImageMediaType.Png, TestImages.Png);

        Assert.True(owner.ImageFiles.Delete(id, ImageMediaType.Png));
        Assert.False(owner.ImageFiles.Delete(id, ImageMediaType.Png));
        Assert.Null(owner.ImageFiles.Read(id, ImageMediaType.Png));
        Assert.Null(owner.ImageFiles.Read(ImageId.New(), ImageMediaType.Jpeg));
        Assert.Empty(Directory.GetFiles(ImagesFolder));
    }
}
