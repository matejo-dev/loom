using Loom.Core;
using Loom.Core.Images;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The rows of the images kept with steps (schema version 20): one <c>step_image</c> row each,
/// never removed; only <c>deleted_at</c> ever changes, once, by compare-and-set.
/// </summary>
internal sealed class StepImageRepository(Sql sql) : IStepImageRepository
{
    private const string Columns = "id, step_id, media_type, size, received_at, deleted_at";

    public void Insert(StepImage image) => sql.Execute(
        """
        INSERT INTO step_image (owner_id, id, step_id, media_type, size, received_at, received_ticks, deleted_at)
        VALUES (@owner, @id, @step, @media_type, @size, @received_at, @ticks, @deleted_at)
        """,
        ("@id", image.Id.ToString()),
        ("@step", image.Step.ToString()),
        ("@media_type", Codec.Name(image.MediaType)),
        ("@size", image.Size),
        ("@received_at", Codec.Instant(image.ReceivedAt)),
        ("@ticks", image.ReceivedAt.UtcTicks),
        ("@deleted_at", Codec.Instant(image.DeletedAt)));

    public StepImage? Get(ImageId id) =>
        sql.Query($"SELECT {Columns} FROM step_image WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    public StepImage? OfStep(StepId step) =>
        sql.Query($"SELECT {Columns} FROM step_image WHERE owner_id = @owner AND step_id = @step", Read, ("@step", step.ToString())).SingleOrDefault();

    public IReadOnlyList<StepImage> Kept() => sql.Query(
        $"SELECT {Columns} FROM step_image WHERE owner_id = @owner AND deleted_at IS NULL ORDER BY received_ticks, id",
        Read);

    public bool MarkDeleted(ImageId id, DateTimeOffset at) => sql.Execute(
        "UPDATE step_image SET deleted_at = @at WHERE owner_id = @owner AND id = @id AND deleted_at IS NULL",
        ("@id", id.ToString()),
        ("@at", Codec.Instant(at))) == 1;

    private static StepImage Read(SqliteDataReader r) => new(
        ImageId.Parse(r.GetString(0)),
        StepId.Parse(r.GetString(1)),
        Codec.Enum<ImageMediaType>(r.GetString(2)),
        r.GetInt64(3),
        Codec.Instant(r.GetString(4)),
        Codec.NullableString(r, 5) is { } deleted ? Codec.Instant(deleted) : null);
}

/// <summary>
/// The image files, in the folder <c>images</c> beside the database file, named
/// <c>&lt;image id&gt;.png</c> or <c>.jpg</c>. A file is written to a temporary file in the same folder, then renamed, so that
/// a reader never sees half of one; the bytes are kept as given.
/// </summary>
internal sealed class ImageFolder(string folder) : IImageFiles
{
    public void Write(ImageId id, ImageMediaType mediaType, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $"{id}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, PathOf(id, mediaType), overwrite: true);
        }
        finally
        {
            // Gone once renamed; left only by a write or a rename that failed.
            File.Delete(temporary);
        }
    }

    public byte[]? Read(ImageId id, ImageMediaType mediaType)
    {
        try
        {
            return File.ReadAllBytes(PathOf(id, mediaType));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public bool Delete(ImageId id, ImageMediaType mediaType)
    {
        var path = PathOf(id, mediaType);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    // A file that cannot be deleted, or a folder that cannot be listed, does not stop the store from opening, so the daemon
    // still starts: what is left goes at the next open, as the migration copies are left.
    internal void PruneOrphans(IReadOnlySet<Guid> kept)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (IdOf(Path.GetFileName(file)) is { } id && !kept.Contains(id))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Left for the next open.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder could not be listed: left for the next open.
        }
    }

    // Only the names this folder writes, including a write interrupted before its rename.
    private static Guid? IdOf(string name)
    {
        var parts = name.Split('.');
        if (parts[0].Length != 36 || !Guid.TryParseExact(parts[0], "D", out var id))
        {
            return null;
        }

        return parts is [_, "png" or "jpg"] ||
               (parts is [_, { Length: 32 } suffix, "tmp"] && Guid.TryParseExact(suffix, "N", out _))
            ? id
            : null;
    }

    private string PathOf(ImageId id, ImageMediaType mediaType) =>
        Path.Combine(folder, id + (mediaType == ImageMediaType.Jpeg ? ".jpg" : ".png"));
}
