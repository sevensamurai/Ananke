using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueEntitiesTests
{
    private static EntityPassage Passage(string id, string text) => new(id, id, id, text);

    private const string RigaReply = """{"entities": [{"passage": "1", "quote": "Riga", "name": "Riga", "kind": "place"}]}""";

    [Test]
    public async Task ReadAsync_SecondRun_MakesNoCallAndReadsTheCachedEntities()
    {
        using var folder = new TempFolder();
        var cacheFile = folder.File("cache.jsonl");
        // Each passage is larger than the maximum, so each is a window of its own.
        IReadOnlyList<EntityPassage> passages = [.. Enumerable.Range(0, 8).Select(i => Passage($"p{i}", "Riga. " + new string('x', 400)))];
        var options = MusiqueEntities.Options(100);

        var first = Qa.Limit(1m);
        var read = await MusiqueEntities.ReadAsync(passages, new FixedModel(RigaReply, 0.001m).WithSpendingLimit(first), first, 1m, options,
            cacheFile, MusiqueTags.ReadCache(cacheFile), [], CancellationToken.None);
        first.Calls.ShouldBe(8);
        read.Count.ShouldBe(8);

        var second = Qa.Limit(1m);
        var result = new JsonObject();
        var again = await MusiqueEntities.ReadAsync(passages, new FixedModel(RigaReply, 0.001m).WithSpendingLimit(second), second, 1m, options,
            cacheFile, MusiqueTags.ReadCache(cacheFile), result, CancellationToken.None);

        second.Calls.ShouldBe(0);
        ((int)result["cached"]!).ShouldBe(8);
        again["p3"].Entities.ShouldBe([new Entity("Riga", "place", "Riga")]);
    }

    [Test]
    public async Task ReadAsync_ProbeProjectsAboveTheCap_StopsAfterTheProbe()
    {
        using var folder = new TempFolder();
        IReadOnlyList<EntityPassage> passages = [.. Enumerable.Range(0, 20).Select(i => Passage($"p{i}", "Riga. " + new string('x', 400)))];
        var limit = Qa.Limit(1m);
        var result = new JsonObject();

        var read = await MusiqueEntities.ReadAsync(passages, new FixedModel(RigaReply, 0.1m).WithSpendingLimit(limit), limit, 1m,
            MusiqueEntities.Options(100), folder.File("cache.jsonl"), [], result, CancellationToken.None);

        limit.Calls.ShouldBe(MusiqueEntities.ProbeWindows);
        read.Count.ShouldBe(MusiqueEntities.ProbeWindows);
        ((decimal)result["projected"]!).ShouldBe(2m);
        ((string)result["stopped"]!).ShouldBe("projected $2.0 is above the cap of $1: no full run");
    }

    [Test]
    public async Task ReadAsync_NoProbeWindowReadable_MakesNoFurtherCall()
    {
        using var folder = new TempFolder();
        IReadOnlyList<EntityPassage> passages = [.. Enumerable.Range(0, 20).Select(i => Passage($"p{i}", "Riga. " + new string('x', 400)))];
        var limit = Qa.Limit(1m);
        var result = new JsonObject();

        var read = await MusiqueEntities.ReadAsync(passages, new FixedModel("Riga is a place.", 0m).WithSpendingLimit(limit), limit, 1m,
            MusiqueEntities.Options(100), folder.File("cache.jsonl"), [], result, CancellationToken.None);

        limit.Calls.ShouldBe(MusiqueEntities.ProbeWindows);
        read.ShouldBeEmpty();
        ((string)result["stopped"]!).ShouldBe($"none of the probe's {MusiqueEntities.ProbeWindows} windows could be read: no further call is made");
    }

    [Test]
    public void FoundAgain_TagMatchingAQuoteOrANameCaseAside_IsFoundAndDatesCountApart()
    {
        IReadOnlyList<TextEntities> passages =
        [
            new("a", [new Entity("Nanjing", "place", "City of Nanjing"), new Entity("1407", "date", "1407")], []),
            new("b", [new Entity("Kosovo", "place", "Kosova")], []),
        ];
        var recorded = new Dictionary<string, List<MusiqueTags.Tag>>
        {
            ["a"] = [new("City of Nanjing", "place"), new("nanjing", "place"), new("Ming dynasty", "organisation"), new("1407", "date")],
            ["b"] = [new("Kosova", "place")],
        };

        var found = MusiqueEntities.FoundAgain(passages, recorded);

        ((int)found["names_and_places"]!["recorded"]!).ShouldBe(4);
        ((int)found["names_and_places"]!["found"]!).ShouldBe(3);
        ((int)found["dates"]!["found"]!).ShouldBe(1);
        ((int)found["by_kind"]!["organisation"]!["found"]!).ShouldBe(0);
        found["missing_tags"]!.AsArray().Select(t => (string)t!["text"]!).ShouldBe(["Ming dynasty"]);
    }

    [Test]
    public async Task AliasesAsync_PairJudgedOne_IsMergedAndListedUnderItsName()
    {
        IReadOnlyList<TextEntities> passages =
        [
            new("a", [new Entity("City of Nanjing", "place", "City of Nanjing")], []),
            new("b", [new Entity("Nanjing", "place", "Nanjing")], []),
        ];

        var aliases = await MusiqueEntities.AliasesAsync(passages,
            new FixedModel("""{"pairs": [{"pair": "1", "same": true}]}""", 0m), CancellationToken.None);

        ((int)aliases["pairs_proposed"]!).ShouldBe(1);
        ((int)aliases["merged"]!).ShouldBe(1);
        aliases["nanjing"]!.ToJsonString().ShouldBe("""[["City of Nanjing","Nanjing"]]""");
        aliases["kosovo"]!.AsArray().ShouldBeEmpty();
        aliases["sample"]!.AsArray().Count.ShouldBe(1);
    }

    [Test]
    public async Task CachedReplies_SameRequestAgain_IsServedWithNoCall()
    {
        using var folder = new TempFolder();
        var inner = new FixedModel("yes", 0.01m);
        var request = new AgentRequest { SystemPrompt = "judge", Messages = [AgentMessage.User("1. a and b")] };

        (await new MusiqueEntities.CachedReplies(inner, folder.File("aliases.jsonl"), (_, _) => true).GenerateAsync(request)).Text.ShouldBe("yes");
        var again = await new MusiqueEntities.CachedReplies(inner, folder.File("aliases.jsonl"), (_, _) => true).GenerateAsync(request);
        await new MusiqueEntities.CachedReplies(inner, folder.File("aliases.jsonl"), (_, _) => true)
            .GenerateAsync(request with { Messages = [AgentMessage.User("1. a and c")] });

        again.Text.ShouldBe("yes");
        inner.Calls.ShouldBe(2);
    }

    [Test]
    public async Task AliasesOrWhyNotAsync_JudgeThrows_SaysWhyInsteadOfThrowing()
    {
        IReadOnlyList<TextEntities> passages =
        [
            new("a", [new Entity("City of Nanjing", "place", "City of Nanjing")], []),
            new("b", [new Entity("Nanjing", "place", "Nanjing")], []),
        ];

        var aliases = await MusiqueEntities.AliasesOrWhyNotAsync(passages, new ThrowingModel(), CancellationToken.None);

        ((string)aliases!).ShouldBe("stopped: SpendingLimitExceededException: spent");
    }

    [Test]
    public async Task CachedReplies_ReplyLeavingAPairOut_IsNotKept()
    {
        using var folder = new TempFolder();
        var inner = new FixedModel("""{"pairs": [{"pair": "1", "same": true}]}""", 0.01m);
        var request = new AgentRequest
        {
            SystemPrompt = "judge",
            Messages = [AgentMessage.User("1. \"a\" and \"b\"\n2. \"a\" and \"c\"\n")],
            ResponseFormat = new AgentResponseFormat("pairs", """{"properties": {"pairs": {"items": {"properties": {"pair": {"enum": ["1", "2"]}}}}}}"""),
        };

        await new MusiqueEntities.CachedReplies(inner, folder.File("aliases.jsonl"), MusiqueEntities.JudgedEvery).GenerateAsync(request);
        await new MusiqueEntities.CachedReplies(inner, folder.File("aliases.jsonl"), MusiqueEntities.JudgedEvery).GenerateAsync(request);

        inner.Calls.ShouldBe(2);
    }

    [Test]
    public void JudgedEvery_ReplyAnsweringEveryPair_IsKept()
    {
        var request = new AgentRequest
        {
            Messages = [AgentMessage.User("1. \"a\" and \"b\"\n")],
            ResponseFormat = new AgentResponseFormat("pairs", """{"properties": {"pairs": {"items": {"properties": {"pair": {"enum": ["1"]}}}}}}"""),
        };

        MusiqueEntities.JudgedEvery(request, """```json {"pairs": [{"pair": "1", "same": false}]} ```""").ShouldBeTrue();
        MusiqueEntities.JudgedEvery(request, "not JSON").ShouldBeFalse();
    }

    private sealed class ThrowingModel : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            throw new SpendingLimitExceededException("spent");
    }

    private sealed class FixedModel(string text, decimal cost) : IAgentModel
    {
        private int _calls;

        public int Calls => _calls;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new AgentResponse
            {
                Text = text,
                StopReason = AgentStopReason.EndTurn,
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 10, Cost = cost },
            });
        }
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("musique-entities-");

        public string File(string name) => Path.Combine(_folder.FullName, name);

        public void Dispose() => _folder.Delete(recursive: true);
    }
}
