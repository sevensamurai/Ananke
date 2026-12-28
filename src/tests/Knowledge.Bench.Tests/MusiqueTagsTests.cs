using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Agents;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueTagsTests
{
    private static BenchDocument Paragraph(string source, string text) => new(source, text, new Dictionary<string, string> { ["title"] = "T" });

    [Test]
    public void Check_TagNotInItsParagraph_IsDropped()
    {
        var (kept, dropped) = MusiqueTags.Check("Riga is the capital of Latvia since 1918.",
        [
            new("Riga", "place"),
            new("1918", "date"),
            new("Republic of Latvia", "place"),
            new("riga", "place"),
            new("Latvia", "nation"),
            new("Riga", "place"),
        ]);

        kept.ShouldBe([new("Riga", "place"), new("1918", "date")]);
        dropped.ShouldBe([new("Republic of Latvia", "place"), new("riga", "place"), new("Latvia", "nation")]);
    }

    [Test]
    public void Checked_DroppedTags_AreCountedByKindWithTheParagraphsWithNoTag()
    {
        IReadOnlyList<BenchDocument> pool = [Paragraph("a", "Ada Lovelace wrote Notes in 1843."), Paragraph("b", "It rained."), Paragraph("c", "Paris.")];
        var replies = new Dictionary<string, List<MusiqueTags.Tag>>
        {
            ["a"] = [new("Ada Lovelace", "person"), new("Notes", "work"), new("1843", "date"), new("Charles Babbage", "person")],
            ["b"] = [new("London", "place")],
        };

        var (kept, summary) = MusiqueTags.Checked(pool, replies);

        kept["a"].Count.ShouldBe(3);
        kept["b"].ShouldBeEmpty();
        kept.ContainsKey("c").ShouldBeFalse();
        ((int)summary["kept"]!).ShouldBe(3);
        ((int)summary["dropped"]!).ShouldBe(2);
        ((int)summary["dropped_by_kind"]!["person"]!).ShouldBe(1);
        ((int)summary["dropped_by_kind"]!["place"]!).ShouldBe(1);
        ((int)summary["kept_by_kind"]!["work"]!).ShouldBe(1);
        ((int)summary["paragraphs_with_no_tag"]!).ShouldBe(1);
        ((int)summary["untagged"]!).ShouldBe(1);
        summary["dropped_tags"]!.AsArray().Select(t => (string)t!["text"]!).ShouldBe(["Charles Babbage", "London"]);
    }

    [Test]
    public void Parse_SchemasReply_ReadsEachTag() =>
        MusiqueTags.Parse("""{"tags": [{"text": "Riga", "kind": "place"}, {"text": "1918", "kind": "date"}]}""")
            .ShouldBe([new("Riga", "place"), new("1918", "date")]);

    [Test]
    public void Parse_TagWithoutText_Throws() =>
        Should.Throw<System.Text.Json.JsonException>(() => MusiqueTags.Parse("""{"tags": [{"kind": "place"}]}"""));

    [Test]
    public void Parse_TagWithoutKind_Throws() =>
        Should.Throw<System.Text.Json.JsonException>(() => MusiqueTags.Parse("""{"tags": [{"text": "Riga"}]}"""));

    [Test]
    public void Check_WhitespaceTag_IsDropped()
    {
        var (kept, dropped) = MusiqueTags.Check("Riga is the capital of Latvia.", [new(" ", "place"), new("Riga", "place")]);

        kept.ShouldBe([new("Riga", "place")]);
        dropped.ShouldBe([new(" ", "place")]);
    }

    [Test]
    public async Task TagAsync_TooManyCappedReplies_StopsWithTheLimitsOwnMessage()
    {
        using var folder = new TempFolder();
        var limit = Qa.Limit(1m);
        var model = new FixedModel(AgentStopReason.MaxTokens).WithSpendingLimit(limit);
        var todo = Enumerable.Range(0, 10).Select(i => Paragraph($"p{i}", "Riga.")).ToList();
        var result = new JsonObject();

        await MusiqueTags.TagAsync(todo, model, limit, 1m, "m", folder.File("cache.jsonl"), [], result, CancellationToken.None);

        ((string)result["stopped"]!).ShouldBe(
            "Spending limit reached after 6 calls: 6 replies were cut at their output limit, more than the 5 allowed. No further model call is made.");
    }

    [TestCase(MusiqueTags.Probe + 10, MusiqueTags.Probe)]
    [TestCase(2, 2)]
    public async Task TagAsync_NoProbeReplyReadableAsTags_SaysWhyAndMakesNoFurtherCall(int untagged, int calls)
    {
        using var folder = new TempFolder();
        var limit = Qa.Limit(1m);
        var model = new FixedModel(AgentStopReason.EndTurn, "Riga is a place.").WithSpendingLimit(limit);
        var todo = Enumerable.Range(0, untagged).Select(i => Paragraph($"p{i}", "Riga.")).ToList();
        var result = new JsonObject();

        var failed = await MusiqueTags.TagAsync(todo, model, limit, 1m, "m", folder.File("cache.jsonl"), [], result, CancellationToken.None);

        ((string?)result["stopped"]).ShouldBe($"none of the probe's {calls} replies could be read as tags: no further call is made");
        limit.Calls.ShouldBe(calls);
        failed.ShouldBe(calls);
    }

    [Test]
    public async Task TagAsync_CacheEndsInACutLine_KeepsTheNextReplyOnItsOwnLine()
    {
        using var folder = new TempFolder();
        var cacheFile = folder.File("cache.jsonl");
        const string whole = """{"source":"a","reply":{"tags":[]}}""";
        const string cut = """{"source":"b","reply":{"ta""";
        await File.WriteAllTextAsync(cacheFile, $"{whole}\n{cut}");
        var limit = Qa.Limit(1m);
        var model = new FixedModel(AgentStopReason.EndTurn).WithSpendingLimit(limit);

        await MusiqueTags.TagAsync([Paragraph("b", "Riga."), Paragraph("c", "Riga.")], model, limit, 1m, "m", cacheFile, [], [], CancellationToken.None);

        var lines = await File.ReadAllLinesAsync(cacheFile);
        lines.Length.ShouldBe(4);
        lines[..2].ShouldBe([whole, cut]);
        MusiqueTags.ReadCache(cacheFile).Keys.ShouldBe(["a", "b", "c"], ignoreOrder: true);
    }

    [Test]
    public void CacheName_WithAndWithoutAnEffort_NamesTheEffortOnlyWhenSet()
    {
        MusiqueTags.CacheName("openai/gpt-6-luna", null).ShouldBe("musique-tags-openai_gpt-6-luna.jsonl");
        MusiqueTags.CacheName("openai/gpt-6-luna", "low").ShouldBe("musique-tags-openai_gpt-6-luna-effort-low.jsonl");
    }

    [Test]
    public void CacheName_AnotherProviderOrEndpoint_NamesThemSoRepliesAreNotShared()
    {
        MusiqueTags.CacheName("qwen3:8b", null, ModelRole.OpenAICompatible, new Uri("http://localhost:11434/v1"))
            .ShouldBe("musique-tags-openai-localhost_11434-qwen3_8b.jsonl");
        MusiqueTags.CacheName("claude-haiku-5-5", null, ModelRole.Anthropic).ShouldBe("musique-tags-anthropic-claude-haiku-5-5.jsonl");
    }

    [TestCase(MusiqueTags.Probe + 1, false)]
    [TestCase(MusiqueTags.Probe, true)]
    public async Task SaveAsync_FileCoversMoreParagraphs_IsReplacedOnlyWhenAProbeCoversTheUntagged(int untagged, bool written)
    {
        using var folder = new TempFolder();
        var tagsFile = folder.File("tags.json");
        (await MusiqueTags.SaveAsync(tagsFile, new() { ["a"] = [], ["b"] = [] }, untagged: 0, CancellationToken.None)).ShouldBeTrue();

        (await MusiqueTags.SaveAsync(tagsFile, new() { ["c"] = [] }, untagged, CancellationToken.None)).ShouldBe(written);

        JsonNode.Parse(await File.ReadAllTextAsync(tagsFile))!.AsObject().Count.ShouldBe(written ? 1 : 2);
    }

    private sealed class FixedModel(AgentStopReason stop, string text = """{"tags": [{"text": "Riga", "kind": "place"}]}""") : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentResponse { Text = text, StopReason = stop });
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("musique-tags-");

        public string File(string name) => Path.Combine(_folder.FullName, name);

        public void Dispose() => _folder.Delete(recursive: true);
    }
}
