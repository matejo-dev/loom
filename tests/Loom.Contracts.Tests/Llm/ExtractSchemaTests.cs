using System.Text.Json.Nodes;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.Operations.Extract;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// The embedded schema and the C# result types cannot drift apart. Answers are built from the schema
/// itself and read through the real operation, so the check uses the same deserialisation as production.
/// </summary>
public class ExtractSchemaTests
{
    private const string SourceText = "x";

    private static readonly JsonNode Schema = JsonNode.Parse(ExtractOperation.Schema)!;

    [Fact]
    public async Task An_answer_built_from_the_schema_is_accepted()
    {
        var outcome = await Extract(Sample(Schema)!);

        Assert.True(outcome.Status == ExtractionStatus.Ok, outcome.Detail);
    }

    [Fact]
    public async Task Every_action_in_the_schema_maps_to_one_distinct_csharp_action_and_back()
    {
        var mapped = await MapEnum("action", r => r.Steps[0].Action);

        Assert.Equal(Enum.GetValues<ExtractedAction>().Order(), mapped.Order());
    }

    // The later actions. The test above keeps schema and C# in step; this one keeps both on what the product offers.
    [Theory]
    [InlineData("send_message", ExtractedAction.SendMessage)]
    [InlineData("write_document", ExtractedAction.WriteDocument)]
    [InlineData("change_code", ExtractedAction.ChangeCode)]
    [InlineData("review_pull_request", ExtractedAction.ReviewPullRequest)]
    [InlineData("decide", ExtractedAction.Decide)]
    [InlineData("investigate", ExtractedAction.Investigate)]
    public async Task Each_added_action_is_offered_by_the_schema_and_parses_to_its_csharp_action(string value, ExtractedAction expected)
    {
        var offered = Schema["properties"]!["steps"]!["items"]!["properties"]!["action"]!["enum"]!.AsArray()
            .Select(n => n!.GetValue<string>());
        var answer = Sample(Schema)!;
        answer["steps"]![0]!["action"] = value;

        var outcome = await Extract(answer);

        Assert.Contains(value, offered);
        Assert.True(outcome.Status == ExtractionStatus.Ok, outcome.Detail);
        Assert.Equal(expected, outcome.Result!.Steps[0].Action);
    }

    // Every step says whether the source states its owner, required like every other
    // property, and false reaches the typed result as a step whose owner is not stated.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_step_says_whether_its_owner_is_stated_as_a_required_boolean_that_parses_to_the_owner_flag(bool stated)
    {
        var step = Schema["properties"]!["steps"]!["items"]!;
        var answer = Sample(Schema)!;
        answer["steps"]![0]!["owner_stated"] = stated;

        var outcome = await Extract(answer);

        Assert.Equal("boolean", step["properties"]?["owner_stated"]?["type"]?.GetValue<string>());
        Assert.Contains("owner_stated", step["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(outcome.Status == ExtractionStatus.Ok, outcome.Detail);
        Assert.Equal(stated, outcome.Result!.Steps[0].OwnerStated);
    }

    [Fact]
    public async Task Every_trigger_in_the_schema_maps_to_one_distinct_csharp_trigger_and_back()
    {
        var mapped = await MapEnum("trigger", r => r.Steps[0].Trigger);

        Assert.Equal(Enum.GetValues<ExtractedTrigger>().Order(), mapped.Order());
    }

    [Fact]
    public async Task Every_object_requires_all_its_properties_and_nothing_else_in_schema_and_code_alike()
    {
        var problems = new List<string>();
        var objectCount = Objects(Sample(Schema)!).Count();
        for (var i = 0; i < objectCount; i++)
        {
            foreach (var key in Objects(Sample(Schema)!).ElementAt(i).Select(p => p.Key).ToList())
            {
                var withoutKey = Sample(Schema)!;
                Objects(withoutKey).ElementAt(i).Remove(key);
                if ((await Extract(withoutKey)).Status != ExtractionStatus.Malformed)
                {
                    problems.Add($"an answer without '{key}' was accepted");
                }
            }

            var withExtra = Sample(Schema)!;
            Objects(withExtra).ElementAt(i)["not_in_schema"] = "x";
            if ((await Extract(withExtra)).Status != ExtractionStatus.Malformed)
            {
                problems.Add($"an undeclared property next to '{Objects(withExtra).ElementAt(i).First().Key}' was accepted");
            }
        }

        // Strict structured output requires every declared property to be listed as required.
        foreach (var schemaObject in SchemaObjects(Schema))
        {
            var declared = schemaObject["properties"]!.AsObject().Select(p => p.Key).Order();
            var required = schemaObject["required"]!.AsArray().Select(n => n!.GetValue<string>()).Order();
            if (!declared.SequenceEqual(required))
            {
                problems.Add($"schema object with {string.Join(",", declared)} requires only {string.Join(",", required)}");
            }

            if (schemaObject["additionalProperties"]?.GetValue<bool>() != false)
            {
                problems.Add($"schema object with {string.Join(",", declared)} allows additional properties");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // ---- Decisions, for transcripts only ----

    private static JsonNode TranscriptSchema => JsonNode.Parse(ExtractOperation.SchemaFor(SourceKind.Transcript))!;

    [Fact]
    public void The_schema_of_a_transcript_asks_for_decisions_each_with_a_text_and_a_quote_and_no_other_kind_asks_for_them()
    {
        var schema = TranscriptSchema;
        var decisions = schema["properties"]?["decisions"];
        var item = decisions?["items"];

        Assert.Contains("decisions", schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("array", decisions?["type"]?.GetValue<string>());
        Assert.Equal("object", item?["type"]?.GetValue<string>());
        Assert.Equal(["quote", "text"], item!["required"]!.AsArray().Select(n => n!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal(["string", "string"], new[] { item["properties"]!["quote"]!["type"]!.GetValue<string>(), item["properties"]!["text"]!["type"]!.GetValue<string>() });
        Assert.False(item["additionalProperties"]!.GetValue<bool>());

        // The rest of the transcript's schema is the shared one.
        var rest = schema.DeepClone().AsObject();
        rest["properties"]!.AsObject().Remove("decisions");
        rest["required"] = new JsonArray([.. rest["required"]!.AsArray().Where(n => n!.GetValue<string>() != "decisions").Select(n => (JsonNode?)n!.GetValue<string>())]);
        Assert.True(JsonNode.DeepEquals(Schema, rest), "the transcript's schema differs from the shared one by more than its decisions");
        Assert.All(
            Enum.GetValues<SourceKind>().Where(k => k != SourceKind.Transcript),
            kind => Assert.Equal(ExtractOperation.Schema, ExtractOperation.SchemaFor(kind)));
        Assert.Null(Schema["properties"]!["decisions"]);
    }

    [Fact]
    public async Task A_transcripts_answer_reads_its_decisions_as_returned_and_one_without_them_is_malformed()
    {
        var answer = Sample(TranscriptSchema)!;
        answer["decisions"] = new JsonArray(new JsonObject { ["text"] = "Retention stays at 90 days", ["quote"] = "we keep the retention" });
        var without = answer.DeepClone();
        without.AsObject().Remove("decisions");

        var outcome = await Extract(answer, SourceKind.Transcript);
        var missing = await Extract(without, SourceKind.Transcript);

        Assert.True(outcome.Status == ExtractionStatus.Ok, outcome.Detail);
        Assert.Equal([new ExtractedDecision("Retention stays at 90 days", "we keep the retention")], outcome.Result!.Decisions);
        Assert.Equal(ExtractionStatus.Malformed, missing.Status);
    }

    [Theory]
    [InlineData(SourceKind.PastedText)]
    [InlineData(SourceKind.PrReview)]
    [InlineData(SourceKind.ClaudeSession)]
    [InlineData(SourceKind.WorkItem)]
    public async Task An_answer_for_any_other_kind_that_carries_decisions_is_malformed_since_its_schema_has_none(SourceKind kind)
    {
        var answer = Sample(Schema)!;
        answer["decisions"] = new JsonArray(new JsonObject { ["text"] = "x", ["quote"] = "x" });

        var outcome = await Extract(answer, kind);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
    }

    [Fact]
    public async Task A_transcript_is_sent_with_the_transcripts_schema_and_the_prompt_says_what_a_decision_and_its_quote_are()
    {
        var provider = FakeProvider.Answering(Sample(TranscriptSchema)!.ToJsonString());

        await new ExtractOperation(provider).ExtractAsync(
            new ExtractionRequest(SourceKind.Transcript, new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.FromHours(1)), "", SourceText, "Dario Conti"),
            TestContext.Current.CancellationToken);

        var sent = Assert.IsType<StructuredCompletionRequest>(provider.LastRequest);
        Assert.Equal(ExtractOperation.SchemaFor(SourceKind.Transcript), sent.JsonSchema);
        Assert.Contains("\"decisions\"", sent.JsonSchema, StringComparison.Ordinal);
        Assert.Contains("Source kind: transcript\n", sent.UserContent, StringComparison.Ordinal);
        Assert.Contains("`decisions`", ExtractOperation.PromptTemplate, StringComparison.Ordinal);
        Assert.Contains("`quote`", ExtractOperation.PromptTemplate, StringComparison.Ordinal);
    }

    private static async Task<List<T>> MapEnum<T>(string property, Func<ExtractionResult, T> read)
    {
        var values = Schema["properties"]!["steps"]!["items"]!["properties"]![property]!["enum"]!.AsArray()
            .Select(n => n!.GetValue<string>()).ToList();
        var mapped = new List<T>();
        foreach (var value in values)
        {
            var answer = Sample(Schema)!;
            answer["steps"]![0]![property] = value;
            var outcome = await Extract(answer);
            Assert.True(outcome.Status == ExtractionStatus.Ok, $"{property} '{value}': {outcome.Detail}");
            mapped.Add(read(outcome.Result!));
        }

        Assert.Equal(values.Count, mapped.Distinct().Count());
        return mapped;
    }

    private static Task<ExtractionOutcome> Extract(JsonNode answer) =>
        new ExtractOperation(FakeProvider.Answering(answer.ToJsonString())).ExtractAsync(
            new ExtractionRequest(SourceKind.PastedText, new DateTimeOffset(2026, 11, 4, 9, 0, 0, TimeSpan.Zero), "", SourceText, "Dario Conti"),
            TestContext.Current.CancellationToken);

    private static Task<ExtractionOutcome> Extract(JsonNode answer, SourceKind kind) =>
        new ExtractOperation(FakeProvider.Answering(answer.ToJsonString())).ExtractAsync(
            new ExtractionRequest(kind, new DateTimeOffset(2026, 11, 4, 9, 0, 0, TimeSpan.Zero), "", SourceText, "Dario Conti"),
            TestContext.Current.CancellationToken);

    // A minimal valid answer: every property present, one item per array, the first enum value, null where allowed.
    private static JsonNode? Sample(JsonNode schema) => schema["type"] switch
    {
        JsonArray types when types.Any(t => t!.GetValue<string>() == "null") => null,
        JsonValue type => type.GetValue<string>() switch
        {
            "object" => new JsonObject(schema["properties"]!.AsObject().Select(p => KeyValuePair.Create(p.Key, Sample(p.Value!)))),
            "array" => new JsonArray(Sample(schema["items"]!)),
            "string" => schema["enum"] is JsonArray values ? values[0]!.GetValue<string>() : "x",
            "boolean" => true,
            var other => throw new NotSupportedException($"Schema type {other} has no sample yet."),
        },
        var other => throw new NotSupportedException($"Schema type {other} has no sample yet."),
    };

    private static IEnumerable<JsonObject> Objects(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            yield return obj;
        }

        var children = node switch
        {
            JsonObject o => o.Select(p => p.Value),
            JsonArray a => a.AsEnumerable(),
            _ => [],
        };
        foreach (var child in children.OfType<JsonNode>())
        {
            foreach (var nested in Objects(child))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<JsonObject> SchemaObjects(JsonNode schema)
    {
        if (schema["type"] is JsonValue t && t.GetValue<string>() == "object")
        {
            yield return schema.AsObject();
            foreach (var p in schema["properties"]!.AsObject())
            {
                foreach (var nested in SchemaObjects(p.Value!))
                {
                    yield return nested;
                }
            }
        }
        else if (schema["items"] is { } items)
        {
            foreach (var nested in SchemaObjects(items))
            {
                yield return nested;
            }
        }
    }
}
