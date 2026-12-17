using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core.Mentions;

namespace Loom.Eval;

/// <summary>
/// One evaluation case of mention matching: the conditions bound to mentions
/// still waiting and the new mentions one call checks, with the matches expected. A negative case expects none.
/// </summary>
/// <param name="Id">Unique across every corpus, <c>Mnn</c>.</param>
/// <param name="Conditions">The conditions, each with the id the call gives it, its text, its step's description and its plan's source.</param>
/// <param name="Mentions">The mentions, each with the id the call gives it, its author, time, text and source (the PR).</param>
/// <param name="Expected">The matches expected, each with a quote of its mention; none for a negative case.</param>
/// <param name="Tags">Labels for what this case covers, copied into the result file.</param>
/// <param name="Notes">Free notes for the person adjudicating the case; never read by the evaluation.</param>
internal sealed record MentionCase(
    string Id,
    IReadOnlyList<CaseCondition> Conditions,
    IReadOnlyList<CaseMention> Mentions,
    ExpectedMatches Expected,
    IReadOnlyList<string>? Tags = null,
    string? Notes = null)
{
    public bool IsNegative => Expected.Matches.Count == 0;
}

/// <summary>One condition of a mention case, as the match operation receives it.</summary>
internal sealed record CaseCondition(string Id, string Text, string Step, string Source);

/// <summary>One mention of a mention case, as the match operation receives it; the time has the user's offset.</summary>
internal sealed record CaseMention(string Id, string Author, DateTimeOffset Time, string Text, string Source);

internal sealed record ExpectedMatches(IReadOnlyList<ExpectedMatch> Matches);

/// <summary>
/// A match expected: the condition and the mention by their ids in the case, and words of the mention that say the condition
/// happened, verbatim. The quote documents the expectation for the person adjudicating it; the scorer does not compare it,
/// since the operation already rejects a quote that is not in its mention.
/// </summary>
internal sealed record ExpectedMatch(string Condition, string Mention, string Evidence);

internal sealed record MentionCorpus(string Label, string Hash, IReadOnlyList<MentionCase> Cases)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    /// <summary>Loads a cases file; the hash is SHA-256 of the file's bytes, so it identifies exactly what ran.</summary>
    public static MentionCorpus Load(string label, string path)
    {
        var bytes = File.ReadAllBytes(path);

        // Decoding as UTF-8 drops a BOM, which the JSON reader would reject.
        var cases = JsonSerializer.Deserialize<List<MentionCase>>(Encoding.UTF8.GetString(bytes).TrimStart('﻿'), Options)
            ?? throw new InvalidOperationException($"{path} holds no cases.");
        foreach (var c in cases.Where(c => c.Conditions.Count == 0 || c.Mentions.Count == 0))
        {
            throw new InvalidOperationException($"{path}: case {c.Id} needs at least one condition and one mention.");
        }

        return new MentionCorpus(label, Convert.ToHexStringLower(SHA256.HashData(bytes)), cases);
    }
}

/// <summary>
/// Deterministic scoring of mention matching: a run passes a case when its matches, as pairs of a
/// condition and a mention, equal the expected ones, whatever their order and their quotes. An answered pair not expected
/// is a false match, which the threshold counts apart, since a false match is a flyout.
/// </summary>
internal static class MentionScorer
{
    /// <summary>
    /// <c>(true, "ok")</c> when the pairs are the expected ones; otherwise false, with <c>missed:c/m</c> for each pair
    /// expected and not answered and <c>false_match:c/m</c> for each pair answered and not expected, space-separated.
    /// </summary>
    public static (bool Pass, string Outcome) Score(ExpectedMatches expected, IReadOnlyList<MentionMatch> output)
    {
        var wanted = expected.Matches.Select(m => (m.Condition, m.Mention)).Distinct().ToList();
        var answered = output.Select(m => (m.ConditionId, m.MentionId)).Distinct().ToList();
        List<string> problems =
        [
            .. wanted.Except(answered).Select(p => $"missed:{p.Item1}/{p.Item2}"),
            .. answered.Except(wanted).Select(p => $"false_match:{p.Item1}/{p.Item2}"),
        ];
        return problems.Count == 0 ? (true, "ok") : (false, string.Join(' ', problems));
    }
}
