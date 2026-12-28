using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Linking;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueSpikeTests
{
    private const string Question = "Which city is the director of Moonfall from?";

    // The chain: Moonfall's paragraph names its director; the director's paragraph names the city and shares no word
    // with the question. The others share the question's words and no rare tag with the chain.
    private static readonly (string Source, string Text, MusiqueTags.Tag[] Tags)[] Corpus =
    [
        ("moonfall", "Moonfall is a 1998 film; its director is Jane Roe.", [new("Moonfall", "work"), new("1998", "date"), new("Jane Roe", "person")]),
        ("roe", "Jane Roe grew up in Oslo, Norway.", [new("Jane Roe", "person"), new("Oslo", "place"), new("Norway", "place")]),
        ("city1", "The city of Lagos.", [new("Lagos", "place")]),
        ("city2", "A museum director from Lima.", [new("Lima", "place")]),
        ("city3", "A city hall in Quito.", [new("Quito", "place")]),
        ("other", "Rivers flow into seas.", []),
    ];

    private static Dictionary<string, List<MusiqueTags.Tag>> Tags() =>
        Corpus.ToDictionary(c => c.Source, c => c.Tags.ToList(), StringComparer.Ordinal);

    private static async Task<InMemoryKnowledgeStore> StoreAsync()
    {
        var store = new InMemoryKnowledgeStore(new WordEmbedder());
        await store.UpsertAsync(Corpus.Select(c => new KnowledgeDocument
        {
            Id = c.Source + ":chunk:0",
            Text = c.Text,
            Metadata = new Dictionary<string, string> { ["source"] = c.Source },
        })).ConfigureAwait(false);
        return store;
    }

    [Test]
    public async Task FollowAsync_TwoStepChain_FindsTheSecondParagraphHybridMisses()
    {
        var store = await StoreAsync();
        var graph = await MusiqueSpike.LinksAsync(Tags(), cutOff: 5, CancellationToken.None);
        var hybrid = await store.SearchAsync(Question, new SearchOptions { Mode = SearchMode.Hybrid, TopK = 3, MaxPerSource = 1 });

        var followed = await MusiqueSpike.FollowAsync(hybrid, graph, new MusiqueSpike.Settings(CutOff: 5, Hops: 2, Seeds: 3, Blend: 2), CancellationToken.None);

        hybrid.Select(Retrieval.Source).ShouldContain("moonfall");
        hybrid.Select(Retrieval.Source).ShouldNotContain("roe");
        followed.Take(3).Select(c => c.Source).ShouldContain("roe");
    }

    [Test]
    public async Task FollowAsync_AnyBlend_KeepsEveryHybridResultAmongTheCandidates()
    {
        // Twenty search results, and ten paragraphs linked to the first one by a tag of their own.
        var hybrid = Enumerable.Range(0, 20).Select(i => new KnowledgeChunk
        {
            Id = $"h{i}:chunk:0",
            Text = "",
            Score = 1f / (60 + i),
            Metadata = new Dictionary<string, string> { ["source"] = $"h{i}" },
        }).ToList();
        var tags = hybrid.ToDictionary(c => Retrieval.Source(c), c => new List<MusiqueTags.Tag> { new("Riga", "place") }, StringComparer.Ordinal);
        tags["h0"] = [new("Ada", "person")];
        for (var i = 0; i < 10; i++)
            tags[$"linked{i}"] = [new("Ada", "person")];
        var graph = await MusiqueSpike.LinksAsync(tags, cutOff: 11, CancellationToken.None);

        foreach (var blend in new[] { 0.1, 1, 100 })
        {
            var followed = await MusiqueSpike.FollowAsync(hybrid, graph, new MusiqueSpike.Settings(11, 3, 20, blend), CancellationToken.None);

            followed.Select(c => c.Source).ShouldBeSubsetOf(tags.Keys);
            hybrid.Select(Retrieval.Source).ShouldBeSubsetOf(followed.Select(c => c.Source));
            followed.Select(c => c.Source).ShouldContain("linked9");
        }
    }

    [Test]
    public async Task LinksAsync_TagInMoreThanTheCutOff_IsNotLinked()
    {
        var tags = new Dictionary<string, List<MusiqueTags.Tag>>(StringComparer.Ordinal)
        {
            ["a"] = [new("1998", "date"), new("Jane Roe", "person")],
            ["b"] = [new("1998", "date"), new("Jane Roe", "person")],
            ["c"] = [new("1998", "date")],
        };

        var graph = await MusiqueSpike.LinksAsync(tags, cutOff: 2, CancellationToken.None);

        (await graph.GetLinksAsync("a")).Select(l => l.TargetId).ShouldBe(["b"]);
        (await graph.GetLinksAsync("c")).ShouldBeEmpty();
    }

    [Test]
    public void Weight_RarerTag_WeighsMore()
    {
        MusiqueSpike.Weight(2, 100).ShouldBeGreaterThan(MusiqueSpike.Weight(10, 100));
        MusiqueSpike.Weight(1, 100).ShouldBe(1, tolerance: 1e-9);
    }

    [Test]
    public void Borrowed_ParagraphSharingARareTag_GetsTheOthersTitleNotItsOwn()
    {
        IReadOnlyList<BenchDocument> pool =
        [
            new("a", "Moonfall is a film by Jane Roe.", new Dictionary<string, string> { ["title"] = "Moonfall" }),
            new("b", "Jane Roe grew up in Oslo.", new Dictionary<string, string> { ["title"] = "Jane Roe" }),
            new("c", "Oslo is a city.", new Dictionary<string, string> { ["title"] = "Oslo" }),
        ];
        var tags = new Dictionary<string, List<MusiqueTags.Tag>>(StringComparer.Ordinal)
        {
            ["a"] = [new("Moonfall", "work"), new("Jane Roe", "person")],
            ["b"] = [new("Jane Roe", "person"), new("Oslo", "place")],
            ["c"] = [new("Oslo", "place")],
        };

        var borrowed = MusiqueSpike.Borrowed(pool, tags, cutOff: 5);

        borrowed["a"].ShouldBe("Jane Roe");
        borrowed["b"].ShouldBe("Moonfall; Oslo");
        borrowed["c"].ShouldBe("Jane Roe");
    }

    // Three hops: the film's paragraph gives its director, hers gives a city, the city's gives its mayor.
    private static Musique.Question Chain(string directorParagraph = "Jane Roe grew up in Oslo.") => new("3hop1__1_2_3",
    [
        new(0, "Moonfall", "A film directed by Jane Roe.", true),
        new(1, "The director", directorParagraph, true),
        new(2, "City government", "The mayor of Oslo is Kari Vik.", true),
    ], "Who is the mayor of the city Moonfall's director is from?", "Kari Vik", [], true)
    {
        Decomposition = [new("Moonfall >> director", "Jane Roe", 0), new("#1 >> place of birth", "Oslo", 1), new("who is the mayor of #2", "Kari Vik", 2)],
    };

    private static string?[] Misses(Musique.Question question, params int[] found)
    {
        var keys = found.Select(i => Musique.Key(question.Paragraphs[i])).ToHashSet(StringComparer.Ordinal);
        return [.. question.Decomposition.Select(hop => MusiqueSpike.Miss(question, hop, keys))];
    }

    [Test]
    public void Miss_OnlyTheFirstParagraphFound_IsTheBridgeThenBehindIt() =>
        Misses(Chain(), 0).ShouldBe([null, "bridge_in_both", "behind_earlier_miss"]);

    [Test]
    public void Miss_FirstParagraphMissed_IsTheFirstHop() =>
        Misses(Chain(), 1, 2).ShouldBe(["first_hop_missed", null, null]);

    [Test]
    public void Miss_BridgeUnderAnotherName_IsNamedDifferently() =>
        Misses(Chain(directorParagraph: "J. Roe grew up in Oslo."), 0, 2).ShouldBe([null, "bridge_named_differently", null]);

    /// <summary>Each lower-cased word counted into one of 1,024 slots by a fixed hash, so texts with no word in common have a cosine of 0.</summary>
    private sealed class WordEmbedder : IEmbeddingModel
    {
        public Task<ReadOnlyMemory<float>> EmbedAsync(string text, CancellationToken ct = default)
        {
            var vector = new float[1024];
            foreach (var word in text.ToLowerInvariant().Split([' ', ',', '.', '?'], StringSplitOptions.RemoveEmptyEntries))
                vector[word.Aggregate(17u, (h, c) => unchecked((h * 31) + c)) % 1024] += 1;
            return Task.FromResult<ReadOnlyMemory<float>>(vector);
        }

        public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            [.. await Task.WhenAll(texts.Select(t => EmbedAsync(t, ct))).ConfigureAwait(false)];
    }
}
