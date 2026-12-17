using System.Globalization;

namespace Loom.Eval;

/// <summary>
/// Command line: <c>--corpus synthetic</c> (default), <c>--corpus mentions</c> (the mention matching corpus,
/// run through the match operation) or <c>--corpus recall</c> (the committed recall set, run through the
/// search and the Answer recall operation), and <c>--cases-file &lt;path&gt;</c> for another file of the same kind; <c>--cases P01,P03</c>;
/// <c>--user &lt;name&gt;</c>; <c>--runs N</c>; <c>--provider Foundry|Anthropic|ClaudeSubscription|Cursor</c> (default Foundry);
/// <c>--models a,b</c>; <c>--endpoint &lt;url&gt;</c> (Foundry); <c>--claude-cli &lt;path&gt;</c> (the subscription mode, as the
/// daemon's <c>ClaudeCode:Cli</c>; on Windows give Claude Code's <c>cli.js</c>); <c>--out &lt;dir&gt;</c>.
/// Without <c>--models</c> the run measures the provider's pin in the product (<see cref="ProductPin"/>); with it, the
/// named deployments or models are measured unpinned, to compare them, and no threshold is evaluated.
/// <c>--reasoning-effort none|low|medium|high</c> (Foundry, with <c>--models</c> only): sent with every request; the
/// product does not send one, so measuring its pin with one would measure something the daemon does not run.
/// </summary>
internal sealed record Options(
    EvalCorpus Corpus,
    EvalProvider Provider,
    string? ClaudeCli,
    IReadOnlyList<string>? Models,
    int Runs,
    string? Endpoint,
    IReadOnlySet<string>? Filter,
    string? CasesFile,
    string UserName,
    string OutRoot,
    string? ReasoningEffort)
{
    public static Options Parse(string[] args)
    {
        var corpus = EvalCorpus.Synthetic;
        var provider = EvalProvider.Foundry;
        string? claudeCli = null;
        string[]? models = null;
        var runs = 3;
        string? endpoint = null;
        HashSet<string>? filter = null;
        string? casesFile = null;
        var user = "Dario Conti";
        var outRoot = Path.Combine(Directory.GetCurrentDirectory(), "out");
        string? reasoningEffort = null;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--corpus":
                    corpus = value switch
                    {
                        "synthetic" => EvalCorpus.Synthetic,
                        "mentions" => EvalCorpus.Mentions,
                        "recall" => EvalCorpus.Recall,
                        _ => throw new ArgumentException("--corpus takes 'synthetic', 'mentions' or 'recall'; use --cases-file for any other file of their kind."),
                    };

                    break;
                case "--cases-file": casesFile = Path.GetFullPath(value); break;
                case "--cases": filter = Split(value).ToHashSet(StringComparer.OrdinalIgnoreCase); break;
                case "--user": user = value; break;
                case "--runs": runs = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--provider": provider = Enum.Parse<EvalProvider>(value, ignoreCase: true); break;
                case "--claude-cli": claudeCli = value; break;
                case "--models": models = Split(value); break;
                case "--endpoint": endpoint = value; break;
                case "--out": outRoot = Path.GetFullPath(value); break;
                case "--reasoning-effort": reasoningEffort = value; break;
                default: throw new ArgumentException($"Unknown argument {args[i]}.");
            }

            i++;
        }

        if (reasoningEffort is not null && (provider != EvalProvider.Foundry || models is null))
        {
            throw new ArgumentException("--reasoning-effort applies to Foundry with --models only: the product sends none.");
        }

        return new Options(corpus, provider, claudeCli, models, runs, endpoint, filter, casesFile, user, outRoot, reasoningEffort);
    }

    private static string[] Split(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// What is evaluated: the extraction on the synthetic corpus (or a cases file of its kind), mention matching on its own
/// corpus, or recall on a recall set.
/// </summary>
internal enum EvalCorpus
{
    Synthetic,
    Mentions,
    Recall,
}
