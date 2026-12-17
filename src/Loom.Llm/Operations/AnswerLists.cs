namespace Loom.Llm.Operations;

// RespectNullableAnnotations checks the lists themselves but not their elements.
internal static class AnswerLists
{
    public static string? NullEntry<T>(IEnumerable<T> entries, string list) where T : class =>
        entries.Any(entry => entry is null) ? $"the {list} list contains a null entry" : null;
}
