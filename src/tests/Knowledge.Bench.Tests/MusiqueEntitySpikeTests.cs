using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueEntitySpikeTests
{
    private const string Question = "Which city is the director of Moonfall from?";

    private static readonly SearchOptions Hybrid = new() { Mode = SearchMode.Hybrid, TopK = 1, MaxPerSource = 1 };

    [Test]
    public void Selection_HarnessFile_Holds62QuestionsOfTheSample17Lost()
    {
        var selection = MusiqueEntitySpike.Selection(Path.Combine(AppContext.BaseDirectory, MusiqueEntitySpike.SelectionFile));

        selection.Count.ShouldBe(62);
        selection.Select(s => s.Id).Distinct().Count().ShouldBe(62);
        selection.Select(s => s.Id).ShouldBeSubsetOf(Musique.SampleIds());
        selection.Count(s => s.Group == "lost").ShouldBe(17);
        selection.ShouldAllBe(s => s.HybridRanks.Count == s.Hops && s.EntityRanks.Count == s.Hops);
    }

    [TestCase("Napoléon", "Napoleon")]
    [TestCase("The Godfather", "Godfather")]
    [TestCase("U.S. Senate", "US Senate")]
    [TestCase("June 25, 1950", "25 June 1950")]
    [TestCase("al-Andalus", "Al Andalus")]
    [TestCase("Pakistan’s", "Pakistan's")]
    public void NameKey_SpellingVariants_AreOneKey(string one, string other) =>
        MusiqueEntitySpike.NameKey(one).ShouldBe(MusiqueEntitySpike.NameKey(other));

    [TestCase("City of Nanjing", "Nanjing")]
    [TestCase("Hank Williams", "Williams")]
    [TestCase("John F. Kennedy", "John Kennedy")]
    [TestCase("April 1407", "1407")]
    public void NameKey_TwoNames_StayTwo(string one, string other) =>
        MusiqueEntitySpike.NameKey(one).ShouldNotBe(MusiqueEntitySpike.NameKey(other));

    [Test]
    public async Task ByName_NamesOfOneKey_AreOneEntityUnderTheNameMostPassagesWrite()
    {
        var entities = new MusiqueEntitySpike.ByName(
        [
            ("p1", ["Kosovo", "Serbia"]),
            ("p2", ["Kosovo"]),
            ("p3", ["kosovo"]),
            ("p4", ["Kosova"]),
        ]);

        entities.Count.ShouldBe(3);
        entities.NameOf("KOSOVO").ShouldBe("Kosovo");
        (await entities.NamesOfAsync("p3", CancellationToken.None)).ShouldBe(["Kosovo"]);
        (await entities.PassagesOfAsync("Kosovo", CancellationToken.None)).ShouldBe(["p1", "p2", "p3"]);
        (await entities.PassagesOfAsync("Kosova", CancellationToken.None)).ShouldBe(["p4"]);
    }

    [Test]
    public void Layouts_ThreeFollowed_ReplaceHybridsLastThreeOrComeAfterItsTwenty()
    {
        List<string> hybrid = [.. Enumerable.Range(1, 26).Select(i => $"h{i}")];
        List<string> followed = ["f1", "f2", "f3"];

        var replaced = MusiqueEntitySpike.Replaced(hybrid, followed);
        var appended = MusiqueEntitySpike.Appended(hybrid, followed);

        replaced.Count.ShouldBe(20);
        replaced[16].ShouldBe("h17");
        replaced[^3..].ShouldBe(followed);
        appended.Count.ShouldBe(23);
        appended[19].ShouldBe("h20");
        appended[^3..].ShouldBe(followed);
        MusiqueEntitySpike.Replaced(hybrid, []).ShouldBe(hybrid[..20]);
    }

    [Test]
    public async Task SearchAsync_MayStopAndTheModelAnswersEnough_EndsWithNothingFollowed()
    {
        var store = await StoreAsync();
        var model = new Scripted(MusiqueEntitySpike.Enough);

        var found = await MusiqueEntitySpike.SearchAsync(store, Entities(), model, Question, await HybridAsync(store), Hybrid,
            new EntitySearchOptions { Steps = 3, PassagesPerStep = 1 }, new MusiqueEntitySpike.Switches(false, MayStop: true, false), CancellationToken.None);

        found.Stop.ShouldBe("Enough");
        found.Steps.Count.ShouldBe(1);
        found.Followed.ShouldBeEmpty();
        model.Schemas.Single().ShouldContain(MusiqueEntitySpike.Enough);
    }

    [Test]
    public async Task SearchAsync_SwitchesOff_OffersNoWayToStop()
    {
        var store = await StoreAsync();
        var model = new Scripted("Jane Roe");

        var found = await MusiqueEntitySpike.SearchAsync(store, Entities(), model, Question, await HybridAsync(store), Hybrid,
            new EntitySearchOptions { Steps = 1, PassagesPerStep = 1 }, new MusiqueEntitySpike.Switches(false, false, false), CancellationToken.None);

        found.Stop.ShouldBe("StepsUsed");
        model.Schemas.Single().ShouldNotContain(MusiqueEntitySpike.Enough);
        found.Steps.Single().From.ShouldBeNull();
    }

    [Test]
    public async Task SearchAsync_FromPassage_RanksTheEntitysPassagesWithThePassageFollowedFrom()
    {
        // Jane Roe's two passages: the question alone ranks the one about a city first; with Moonfall's passage, the
        // one about Moonfall's year.
        var store = await StoreAsync();
        var options = new EntitySearchOptions { Steps = 1, PassagesPerStep = 1 };

        async Task<MusiqueEntitySpike.Searched> SearchAsync(bool fromPassage) =>
            await MusiqueEntitySpike.SearchAsync(store, Entities(), new Scripted("Jane Roe"), Question, await HybridAsync(store), Hybrid,
                options, new MusiqueEntitySpike.Switches(false, false, fromPassage), CancellationToken.None);

        var byQuestion = await SearchAsync(fromPassage: false);
        var withPassage = await SearchAsync(fromPassage: true);

        Retrieval.Source(byQuestion.Followed.Single()).ShouldBe("roe-city");
        Retrieval.Source(withPassage.Followed.Single()).ShouldBe("roe-year");
        withPassage.Steps.Single().From.ShouldBe("moonfall:chunk:0");
    }

    private static readonly (string Source, string Text, string[] Names)[] Corpus =
    [
        ("moonfall", "Moonfall is a 1998 film; its director is Jane Roe.", ["Moonfall", "1998", "Jane Roe"]),
        ("roe-city", "Which city is the director from? From a city.", ["Jane Roe"]),
        ("roe-year", "Moonfall, a 1998 film; its director is Jane Roe of Moonfall.", ["Jane Roe", "Moonfall"]),
    ];

    private static MusiqueEntitySpike.ByName Entities() => new(Corpus.Select(c => (c.Source + ":chunk:0", (IEnumerable<string>)c.Names)));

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

    /// <summary>The question's search: Moonfall's passage alone.</summary>
    private static async Task<IReadOnlyList<KnowledgeChunk>> HybridAsync(InMemoryKnowledgeStore store)
    {
        var filter = new KnowledgeFilter();
        filter.AnyOf["id"] = ["moonfall:chunk:0"];
        return await store.SearchAsync(Question, Hybrid with { Filter = filter }).ConfigureAwait(false);
    }

    /// <summary>Reads the question into no entity, and picks <paramref name="pick"/> at every step.</summary>
    private sealed class Scripted(string pick) : IAgentModel
    {
        public List<string> Schemas { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var picking = request.SystemPrompt?.Contains("Pick the one entity", StringComparison.Ordinal) == true;
            if (picking)
                Schemas.Add(request.ResponseFormat!.JsonSchema);
            return Task.FromResult(new AgentResponse
            {
                Text = picking ? $$"""{"entity": "{{pick}}"}""" : """{"entities": []}""",
                StopReason = AgentStopReason.EndTurn,
            });
        }
    }

    private sealed class WordEmbedder : IEmbeddingModel
    {
        public Task<ReadOnlyMemory<float>> EmbedAsync(string text, CancellationToken ct = default)
        {
            var vector = new float[1024];
            foreach (var word in text.ToLowerInvariant().Split([' ', ',', '.', '?', ';'], StringSplitOptions.RemoveEmptyEntries))
                vector[word.Aggregate(17u, (h, c) => unchecked((h * 31) + c)) % 1024] += 1;
            return Task.FromResult<ReadOnlyMemory<float>>(vector);
        }

        public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            [.. await Task.WhenAll(texts.Select(t => EmbedAsync(t, ct)))];
    }
}
