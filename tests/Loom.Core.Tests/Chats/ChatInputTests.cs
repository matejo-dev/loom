using Loom.Core.Chats;

namespace Loom.Core.Tests.Chats;

/// <summary>
/// The text the extraction reads for a chat, written by the core so that
/// <c>Loom.Eval</c> writes the same: one line per message in the order given, <c>[HH:mm] Name: text</c> on the clock of the
/// line's own offset (the core gives it in the user's zone), the user's new messages marked <c>(new)</c> after the name, the
/// date added when a line is not on the excerpt's day (the day of its last new line), a cut preview ending in <c>…</c>, a
/// quoted reply preceded by a line <c>&gt; Name: preview</c> or <c>&gt; (earlier message)</c>; lines joined by LF whatever the
/// platform.
/// </summary>
public sealed class ChatInputTests
{
    private static readonly TimeSpan Plus1 = TimeSpan.FromHours(1);

    private static DateTimeOffset Wednesday(int hour, int minute) => new(2026, 11, 4, hour, minute, 0, Plus1);

    [Fact]
    public void Each_line_gives_the_time_the_writer_and_the_text_the_new_ones_marked_after_the_name_and_a_cut_one_ending_in_an_ellipsis()
    {
        var text = ChatInput.Write(
        [
            new ChatLine("Elena Rossi", Wednesday(11, 0), "Can you check why the nightly export failed? It stopped twice in the", Cut: true),
            new ChatLine("Dario Conti", Wednesday(11, 2), "Sure, I'll look at it tomorrow morning", New: true),
            new ChatLine("Elena Rossi", Wednesday(11, 3), "Thanks"),
            new ChatLine("Dario Conti", Wednesday(11, 5), "Also the retry spec", New: true),
        ]);

        Assert.Equal(
            "[11:00] Elena Rossi: Can you check why the nightly export failed? It stopped twice in the…\n"
            + "[11:02] Dario Conti (new): Sure, I'll look at it tomorrow morning\n"
            + "[11:03] Elena Rossi: Thanks\n"
            + "[11:05] Dario Conti (new): Also the retry spec",
            text);
    }

    [Fact]
    public void A_line_on_another_day_than_the_last_new_ones_carries_its_date()
    {
        var text = ChatInput.Write(
        [
            new ChatLine("Elena Rossi", new DateTimeOffset(2026, 11, 3, 23, 40, 0, Plus1), "The export failed again"),
            new ChatLine("Dario Conti", Wednesday(0, 10), "I'll look at it in the morning", New: true),
        ]);

        Assert.Equal(
            "[2026-11-03 23:40] Elena Rossi: The export failed again\n"
            + "[00:10] Dario Conti (new): I'll look at it in the morning",
            text);
    }

    [Fact]
    public void A_quoted_reply_is_preceded_by_the_quoted_writer_and_preview_or_by_earlier_message_when_the_listing_does_not_hold_it()
    {
        var text = ChatInput.Write(
        [
            new ChatLine("Elena Rossi", Wednesday(11, 0), "Can you check the export?"),
            new ChatLine("Dario Conti", Wednesday(11, 2), "On it", New: true, Quote: new ChatQuote("Elena Rossi", "Can you check the export, it failed twice in the", Cut: true)),
            new ChatLine("Dario Conti", Wednesday(11, 4), "And I'll send the numbers", New: true, Quote: new ChatQuote(null, null)),
        ]);

        Assert.Equal(
            "[11:00] Elena Rossi: Can you check the export?\n"
            + "> Elena Rossi: Can you check the export, it failed twice in the…\n"
            + "[11:02] Dario Conti (new): On it\n"
            + "> (earlier message)\n"
            + "[11:04] Dario Conti (new): And I'll send the numbers",
            text);
    }
}
