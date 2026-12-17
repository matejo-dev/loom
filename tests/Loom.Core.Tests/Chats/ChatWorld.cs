using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Storage;
using Loom.Testing;

namespace Loom.Core.Tests.Chats;

/// <summary>
/// The chats the core tests script, and how they read them. The clock starts on Wednesday 2026-11-04 at 09:30
/// UTC, 10:30 in the test zone (+01:00); the first read of the chats is made then, and finds nothing to read.
/// </summary>
internal static class ChatWorld
{
    /// <summary>The one-to-one chat with Elena Rossi.</summary>
    public static readonly string Elena = FakeChats.OneOnOne("7a1e0c5d-0000-4000-8000-0000000e1e4a");

    /// <summary>A group chat.</summary>
    public static readonly string Billing = FakeChats.Group("a1b2c3d4e5f60718293a4b5c6d7e8f90");

    /// <summary>The chat of the meeting "Export sync".</summary>
    public static readonly string ExportSync = FakeChats.Meeting("ZXhwb3J0LXN5bmM");

    /// <summary>The chats' own record.</summary>
    public static readonly SourceKey Feed = new("m365-chats");

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>An instant of Wednesday 2026-11-04, in UTC.</summary>
    public static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 11, 4, hour, minute, second, TimeSpan.Zero);

    /// <summary>The record of one chat, keyed <c>m365-chat:&lt;chat id&gt;</c>.</summary>
    public static SourceKey ChatKey(string chatId) => new("m365-chat:" + chatId);

    /// <summary>The URI of one message, which the search finds and the chat call reads.</summary>
    public static string Uri(string chatId, DateTimeOffset at) => FakeChats.MessageUri(chatId, FakeChats.IdOf(at));

    /// <summary>Reads the chats at <paramref name="at"/>.</summary>
    public static Task ReadAtAsync(CoreHarness h, DateTimeOffset at)
    {
        h.Time.SetUtcNow(at);
        return h.App.ReadChatsAsync(Ct);
    }

    /// <summary>Reads the chats half an hour later, when the schedule lets the next read run whoever keeps it.</summary>
    public static Task ReadLaterAsync(CoreHarness h)
    {
        h.Time.Advance(TimeSpan.FromMinutes(30));
        return h.App.ReadChatsAsync(Ct);
    }

    /// <summary>The record of <paramref name="source"/>, read from the store.</summary>
    public static SourceRecord? Record(CoreHarness h, SourceKey source)
    {
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        return tx.Sources.Get(source);
    }

    /// <summary>The extraction's requests for chats.</summary>
    public static List<ExtractionRequest> ChatRequests(CoreHarness h) => [.. h.Extraction.Requests.Where(r => r.SourceKind == SourceKind.Chat)];
}
