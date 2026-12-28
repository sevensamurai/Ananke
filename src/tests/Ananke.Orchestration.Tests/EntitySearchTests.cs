using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // the entity search is experimental

namespace Ananke.Orchestration.Tests;

/// <summary>
/// <see cref="EntitySearch"/> on passages of MuSiQue's question 14 (<c>3hop1__857_846_7794</c>): the store's search
/// finds the edict and the Karmapa's visit to Nanjing, and following Nanjing adds the passage with the city's population
/// in 2010. The three Nanjing passages are the greeting, the temple and the population; on MuSiQue's pool the store's
/// search of the question misses the population passage, as <see cref="MissesPopulation"/> does here.
/// </summary>
[TestFixture]
public class EntitySearchTests
{
    private const string Question =
        "In 2010, what was the population of the city where the Yongle emperor greeted the person to whom the edict was addressed?";

    private static readonly (string Id, string Text, string[] Entities)[] Passages =
    [
        ("p-edict",
            "The Information Office of the State Council of the PRC preserves an edict of the Zhengtong Emperor (r. 1435–1449) addressed to the Karmapa in 1445, written after the latter's agent had brought holy relics to the Ming court. Zhengtong had the following message delivered to the Great Treasure Prince of Dharma, the Karmapa:",
            ["Zhengtong Emperor", "Karmapa", "Ming dynasty", "1445"]),
        ("p-greeting",
            "During his travels beginning in 1403, Deshin Shekpa was induced by further exhortations by the Ming court to visit Nanjing by April 10, 1407. Norbu writes that the Yongle Emperor, following the tradition of Mongol emperors and their reverence for the Sakya lamas, showed an enormous amount of deference towards Deshin Shekpa. The Yongle Emperor came out of the palace in Nanjing to greet the Karmapa and did not require him to kowtow like a tributary vassal.",
            ["Deshin Shekpa", "Nanjing", "Yongle Emperor", "Karmapa", "Ming dynasty", "1407"]),
        ("p-temple",
            "Throughout the following month, the Yongle Emperor and his court showered the Karmapa with presents. At Linggu Temple in Nanjing, he presided over the religious ceremonies for the Yongle Emperor's deceased parents, while twenty-two days of his stay were marked by religious miracles that were recorded in five languages on a gigantic scroll that bore the Emperor's seal.",
            ["Yongle Emperor", "Karmapa", "Linggu Temple", "Nanjing"]),
        ("p-population",
            "According to the Sixth China Census, the total population of the City of Nanjing reached 8.005 million in 2010. The statistics in 2011 estimated the total population to be 8.11 million. The birth rate was 8.86 percent and the death rate was 6.88 percent. The urban area had a population of 6.47 million people.",
            ["Nanjing", "Sixth China Census", "2010", "2011"]),
        ("p-usurpation",
            "In his usurpation of the throne from the Jianwen Emperor (r. 1398–1402), the Yongle Emperor was aided by the Buddhist monk Yao Guangxiao, and like his father, the Hongwu Emperor, the Yongle Emperor was 'well-disposed towards Buddhism', claims Rossabi.",
            ["Jianwen Emperor", "Yongle Emperor", "Yao Guangxiao", "Hongwu Emperor"]),
    ];

    private static readonly SearchOptions TopTwo = new() { TopK = 2, Mode = SearchMode.Hybrid };

    private static async Task<(IKnowledgeStore Store, EntityIndex Index)> PoolAsync(bool missesPopulation = true)
    {
        IKnowledgeStore store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        if (missesPopulation)
            store = new MissesPopulation(store);
        await store.UpsertAsync(Passages.Select(p => new KnowledgeDocument
        {
            Id = p.Id,
            Text = p.Text,
            Metadata = new Dictionary<string, string> { ["source"] = p.Id, ["org"] = "a" },
        })).ConfigureAwait(false);
        var index = new EntityIndex(new InMemoryKnowledgeGraph());
        foreach (var (id, _, entities) in Passages)
            await index.AddAsync(new TextEntities(id, [.. entities.Select(e => new Entity(e, "place", e))], [])).ConfigureAwait(false);
        return (store, index);
    }

    private static SpendingLimit Unlimited => new(maxTokens: long.MaxValue);

    [Test]
    public async Task SearchAsync_FollowingNanjing_FindsThePopulationPassage()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 1, PassagesPerStep = 1 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        var searched = await store.SearchAsync(Question, TopTwo);
        searched.Select(c => c.Id).ShouldNotContain("p-population");
        searched.Select(c => c.Id).ShouldContain("p-greeting");
        result.Searched.Select(c => c.Id).ShouldBe(searched.Select(c => c.Id));
        result.QuestionEntities.ShouldBe(["Yongle Emperor", "2010"]);
        var step = result.Steps.ShouldHaveSingleItem();
        step.Offered.Take(2).ShouldBe(["Yongle Emperor", "2010"]);
        step.Offered.ShouldContain("Nanjing");
        step.Picked.ShouldBe("Nanjing");
        // The temple passage holds Nanjing too: the store's search of the question among the two ranks the population first.
        step.Added.Select(c => c.Id).ShouldBe(["p-population"]);
        result.Chunks.Select(c => c.Id).ShouldBe([.. searched.Select(c => c.Id), "p-population"]);
        result.Stop.ShouldBe(EntitySearchStop.StepsUsed);
        model.Picks.ShouldBe(1);
    }

    [Test]
    public async Task SearchAsync_StepByStep_AddsEachStepsPassagesAfterTheSearchsInTheOrderFollowedUntilNoneIsLeft()
    {
        var (store, index) = await PoolAsync();
        string[] order = ["Nanjing", "Linggu Temple", "Yongle Emperor"];
        var model = new FakeModel(offered => order.FirstOrDefault(offered.Contains) ?? offered[0]);
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        result.Steps.Select(s => s.Picked).ShouldBe(["Nanjing", "Yongle Emperor"]);
        result.Steps[0].Added.Select(c => c.Id).ShouldBe(["p-population", "p-temple"]);
        // Linggu Temple's one passage was found by following Nanjing, so it is not offered again.
        result.Steps[1].Offered.ShouldNotContain("Linggu Temple");
        result.Steps[1].Offered.ShouldNotContain("Nanjing");
        result.Chunks.Select(c => c.Id).ShouldBe([.. result.Searched.Select(c => c.Id), .. result.Steps.SelectMany(s => s.Added).Select(c => c.Id)]);
        result.Chunks.Select(c => c.Id).ShouldBeUnique();
        result.Stop.ShouldBe(EntitySearchStop.NothingToFollow);
    }

    [Test]
    public async Task SearchAsync_AReplyNamingAnEntityNotOffered_IsRefusedAndEndsWithTheSearchsResults()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(_ => "Beijing");
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        result.Stop.ShouldBe(EntitySearchStop.Refused);
        var step = result.Steps.ShouldHaveSingleItem();
        step.Picked.ShouldBeNull();
        step.Added.ShouldBeEmpty();
        step.Refused.ShouldNotBeNull().ShouldContain("Beijing");
        result.Chunks.ShouldBe(result.Searched);
        model.Picks.ShouldBe(1);
    }

    [Test]
    public async Task SearchAsync_APickThatDiffersFromOneNameOnlyInCapitals_FollowsTheNameOffered()
    {
        var (store, index) = await PoolAsync();
        var search = new EntitySearch(store, index, new FakeModel(_ => "nanjing"), new EntitySearchOptions { Steps = 1 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        result.Stop.ShouldBe(EntitySearchStop.StepsUsed);
        var step = result.Steps.ShouldHaveSingleItem();
        step.Picked.ShouldBe("Nanjing");
        step.Refused.ShouldBeNull();
        step.Added.Select(c => c.Id).ShouldContain("p-population");
    }

    [TestCase("Nanjing", "Nanjing")]
    [TestCase("NANJING", "NANJING")]
    [TestCase("nanjing", null)]
    public async Task SearchAsync_NamesOfferedThatDifferOnlyInCapitals_FollowsOnlyAnExactPick(string pick, string? followed)
    {
        var (store, index) = await PoolAsync();
        foreach (var id in new[] { "p-greeting", "p-population" })
            await index.AddAsync(new TextEntities(id, [new Entity("NANJING", "place", "NANJING")], []));
        var search = new EntitySearch(store, index, new FakeModel(_ => pick), new EntitySearchOptions { Steps = 1 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        var step = result.Steps.ShouldHaveSingleItem();
        step.Offered.ShouldContain("Nanjing");
        step.Offered.ShouldContain("NANJING");
        step.Picked.ShouldBe(followed);
        result.Stop.ShouldBe(followed is null ? EntitySearchStop.Refused : EntitySearchStop.StepsUsed);
    }

    [Test]
    public async Task SearchAsync_AReplyThatCannotBeRead_IsRefused()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(_ => null, pickReply: "I would follow Nanjing.");
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        result.Stop.ShouldBe(EntitySearchStop.Refused);
        result.Steps.ShouldHaveSingleItem().Refused.ShouldBe("I would follow Nanjing.");
        result.Chunks.ShouldBe(result.Searched);
    }

    [Test]
    public async Task SearchAsync_WhateverEntitiesAreOffered_SendsTheSameSchemaOfOneStringField()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0]);

        var result = await new EntitySearch(store, index, model).SearchAsync(Question, Unlimited, TopTwo);

        result.Steps.Count.ShouldBeGreaterThan(1);
        result.Steps[1].Offered.ShouldNotBe(result.Steps[0].Offered);
        model.PickSchemas.Count.ShouldBe(result.Steps.Count);
        var schema = JsonNode.Parse(model.PickSchemas.Distinct().ShouldHaveSingleItem())!;
        var field = schema["properties"]!.AsObject().ShouldHaveSingleItem();
        field.Key.ShouldBe("entity");
        field.Value!["type"]!.GetValue<string>().ShouldBe("string");
        field.Value.AsObject().ContainsKey("enum").ShouldBeFalse();
    }

    [Test]
    public async Task SearchAsync_TheLimitReachedAfterAPick_ReturnsWhatItHas()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0], tokensPerCall: 100);
        var limit = new SpendingLimit(maxTokens: 200);
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, limit, TopTwo);

        result.Stop.ShouldBe(EntitySearchStop.LimitReached);
        result.Steps.ShouldHaveSingleItem().Picked.ShouldBe("Nanjing");
        result.Chunks.Select(c => c.Id).ShouldContain("p-population");
        model.Calls.ShouldBe(2);
        limit.Calls.ShouldBe(2);
        limit.Tokens.ShouldBe(200);
    }

    [Test]
    public async Task SearchAsync_TheLimitReachedBeforeAnyCall_ReturnsTheSearchsResults()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(_ => "Nanjing");
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, new SpendingLimit(maxTokens: 0), TopTwo);

        result.Stop.ShouldBe(EntitySearchStop.LimitReached);
        result.Steps.ShouldBeEmpty();
        result.Chunks.ShouldBe(result.Searched);
        result.Searched.Count.ShouldBe(2);
        model.Calls.ShouldBe(0);
    }

    [Test]
    public async Task SearchAsync_NoEntityHoldsAPassageNotFound_EndsWithNoPick()
    {
        var (store, index) = await PoolAsync(missesPopulation: false);
        var model = new FakeModel(offered => offered[0]);
        var search = new EntitySearch(store, index, model);

        var result = await search.SearchAsync(Question, Unlimited, new SearchOptions { TopK = 10, Mode = SearchMode.Hybrid });

        result.Searched.Count.ShouldBe(Passages.Length);
        result.Stop.ShouldBe(EntitySearchStop.NothingToFollow);
        result.Steps.ShouldBeEmpty();
        model.Picks.ShouldBe(0);
    }

    [Test]
    public async Task SearchAsync_APassageOutsideTheCallersFilter_IsNotAdded()
    {
        var (store, index) = await PoolAsync();
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = "p-other-org",
            Text = "Nanjing had a population of 8 million in 2010.",
            Metadata = new Dictionary<string, string> { ["source"] = "p-other-org", ["org"] = "b" },
        }]);
        await index.AddAsync(new TextEntities("p-other-org", [new Entity("Nanjing", "place", "Nanjing")], []));
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 1 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo with { Filter = new KnowledgeFilter { ["org"] = "a" } });

        result.Steps.ShouldHaveSingleItem().Picked.ShouldBe("Nanjing");
        result.Chunks.Select(c => c.Id).ShouldNotContain("p-other-org");
        result.Chunks.Select(c => c.Id).ShouldContain("p-population");
    }

    [Test]
    public async Task SearchAsync_ASparseSearch_AddsAFollowedPassageWithNoTermOfTheQuestion()
    {
        var (store, index) = await PoolAsync();
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = "p-wall",
            Text = "Its Ming wall ran thirty-five kilometres.",
            Metadata = new Dictionary<string, string> { ["source"] = "p-wall", ["org"] = "a" },
        }]);
        await index.AddAsync(new TextEntities("p-wall", [new Entity("Nanjing", "place", "Nanjing")], []));
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 1, PassagesPerStep = 10 });

        var result = await search.SearchAsync(Question, Unlimited, new SearchOptions { TopK = 2, Mode = SearchMode.Sparse });

        result.Steps.ShouldHaveSingleItem().Picked.ShouldBe("Nanjing");
        result.Steps[0].Added.Select(c => c.Id).ShouldContain("p-wall");
    }

    [Test]
    public async Task SearchAsync_AnEntityWhosePassagesLeftAreOutsideTheCallersFilter_IsNotOffered()
    {
        var (store, index) = await PoolAsync();
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = "p-other-org",
            Text = "The Yongle Emperor moved the capital to Beijing.",
            Metadata = new Dictionary<string, string> { ["source"] = "p-other-org", ["org"] = "b" },
        }]);
        await index.AddAsync(new TextEntities("p-other-org", [new Entity("Yongle Emperor", "person", "Yongle Emperor"), new Entity("Ming dynasty", "organization", "Ming")], []));
        var model = new FakeModel(offered => offered.Contains("Yongle Emperor") ? "Yongle Emperor" : offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 10 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo with { Filter = new KnowledgeFilter { ["org"] = "a" } });

        // The other organisation's passage is outside the filter, so the Ming dynasty, whose one passage left is that
        // one, is not offered for a step that would add nothing.
        result.Steps[0].Picked.ShouldBe("Yongle Emperor");
        result.Steps.ShouldAllBe(s => s.Added.Count > 0);
        result.Steps.ShouldAllBe(s => !s.Offered.Contains("Ming dynasty"));
        result.Chunks.Select(c => c.Id).ShouldNotContain("p-other-org");
        result.Stop.ShouldBe(EntitySearchStop.NothingToFollow);
    }

    [Test]
    public async Task SearchAsync_AfterADocumentIsEditedAndProcessedAgain_TakesNoStepForItsDeletedChunks()
    {
        const string Greeting = "The Yongle Emperor came out of the palace in Nanjing to greet the Karmapa.";
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        var index = new EntityIndex(new InMemoryKnowledgeGraph());
        foreach (var second in new[] { "Nanjing had a population of 8 million in 2010.", "Its wall is thirty-five kilometres long." })
        {
            var document = new ExtractedDocument([new ExtractedSection(Greeting), new ExtractedSection(second)], new Dictionary<string, string>());
            await new DocumentProcessor(new HttpClient(), [new OneDocument(document)], new SlidingWindowChunker(), store)
            {
                Entities = new DocumentEntityOptions(new NamesInText("Yongle Emperor", "Nanjing", "2010"), index),
            }.ProcessAsync(new MemoryStream(), ".md", "nanjing.md");
        }
        (await index.PassagesOfAsync("Nanjing")).Count.ShouldBe(2);
        (await index.PassagesOfAsync("2010")).Count.ShouldBe(1);
        var model = new FakeModel(offered => offered[0]);

        var result = await new EntitySearch(store, index, model).SearchAsync(Question, Unlimited, TopTwo);

        result.Searched.Count.ShouldBe(2);
        result.Steps.ShouldBeEmpty();
        result.Stop.ShouldBe(EntitySearchStop.NothingToFollow);
        model.Picks.ShouldBe(0);
    }

    [Test]
    public async Task SearchAsync_AnIndexHoldingAPassageTheStoreNoLongerHas_OffersOnlyEntitiesWithAnotherLeft()
    {
        var (pool, index) = await PoolAsync();
        await index.AddAsync(new TextEntities("p-deleted", [new Entity("Nanjing", "place", "Nanjing"), new Entity("Deshin Shekpa", "person", "Deshin Shekpa")], []));
        var store = new CountsSearches(pool);
        var model = new FakeModel(offered => offered.Contains("Nanjing") ? "Nanjing" : offered[0]);

        var result = await new EntitySearch(store, index, model).SearchAsync(Question, Unlimited, TopTwo);

        // Deshin Shekpa's one passage besides the greeting, which the search finds, is the deleted one.
        result.Searched.Select(c => c.Id).ShouldContain("p-greeting");
        result.Steps.Select(s => s.Picked).ShouldBe(["Nanjing", "Yongle Emperor"]);
        result.Steps.ShouldAllBe(s => s.Added.Count > 0 && !s.Offered.Contains("Deshin Shekpa"));
        result.Stop.ShouldBe(EntitySearchStop.NothingToFollow);
        // The question's, one look-up of every passage the first round names, and each step's own: the later rounds
        // name no passage not looked up before.
        store.Searches.ShouldBe(4);
    }

    [Test]
    public async Task SearchAsync_AnEntityOfMorePassagesThanOneLookUpTakes_IsOfferedAndTheSmallerOnesAreLookedUpFirst()
    {
        var (pool, index) = await PoolAsync();
        var many = Enumerable.Range(0, 300).Select(i => $"a-{i}").ToList();
        await pool.UpsertAsync(many.Select(id => new KnowledgeDocument { Id = id, Text = "A street of the old town.", Metadata = new Dictionary<string, string>() }));
        foreach (var id in many)
            await index.AddAsync(new TextEntities(id, [new Entity("Nanjing", "place", "Nanjing")], []));
        await index.AddAsync(new TextEntities("p-deleted", [new Entity("Deshin Shekpa", "person", "Deshin Shekpa")], []));
        var store = new CountsSearches(pool);
        var search = new EntitySearch(store, index, new FakeModel(_ => "Nanjing"), new EntitySearchOptions { Steps = 1 });

        var result = await search.SearchAsync(Question, Unlimited, TopTwo);

        var step = result.Steps.ShouldHaveSingleItem();
        step.Picked.ShouldBe("Nanjing");
        step.Added.Count.ShouldBe(6);
        step.Offered.ShouldNotContain("Deshin Shekpa");
        store.MostAsked.ShouldBe(256);
    }

    [Test]
    public async Task SearchAsync_ASearchThatJoinsPassages_IsRefused()
    {
        var (store, index) = await PoolAsync();
        var search = new EntitySearch(store, index, new FakeModel(offered => offered[0]));

        await Should.ThrowAsync<ArgumentException>(() =>
            search.SearchAsync(Question, Unlimited, TopTwo with { MaxPerSource = 2, JoinPerSource = true }));
    }

    [Test]
    public async Task SearchAsync_ThePickPrompt_ShowsTheQuestionThePassagesFoundWithTheirEntitiesAndTheEntitiesOffered()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(offered => offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 1 });

        await search.SearchAsync(Question, Unlimited, TopTwo);

        var prompt = model.PickPrompts.ShouldHaveSingleItem();
        prompt.ShouldStartWith($"Question: {Question}");
        prompt.ShouldContain("came out of the palace in Nanjing");
        prompt.ShouldContain("Entities: 1407, Deshin Shekpa, Karmapa, Ming dynasty, Nanjing, Yongle Emperor\n");
        prompt.ShouldContain("- Nanjing\n");
    }

    [Test]
    public async Task SearchAsync_ThePickPrompt_SaysOnlyTheNamesListedLastMayBeGivenAndWhyOthersAreMissing()
    {
        var (store, index) = await PoolAsync();
        var model = new FakeModel(offered => offered[0]);
        var search = new EntitySearch(store, index, model, new EntitySearchOptions { Steps = 1 });

        await search.SearchAsync(Question, Unlimited, TopTwo);

        // The list the instructions call the last one ends the message.
        model.PickPrompts.ShouldHaveSingleItem().Split("\n\n")[^1].ShouldStartWith("Entities whose passages can be added:\n- ");
        var instructions = model.PickInstructions.ShouldHaveSingleItem().ReplaceLineEndings(" ");
        instructions.ShouldContain("Only a name in the last list, the entities whose passages can be added, may be given");
        instructions.ShouldContain("missing from that list has no passage left to add: its passages are all found already, or it was picked before");
    }

    /// <summary>
    /// Reads the question into <c>Yongle Emperor</c> and <c>2010</c>, and picks by <c>pick</c> from the names offered,
    /// read back from the prompt's list; <c>pickReply</c>, when given, is the pick's whole reply.
    /// </summary>
    private sealed class FakeModel(Func<string[], string?> pick, string? pickReply = null, int tokensPerCall = 0) : IAgentModel
    {
        public int Calls { get; private set; }

        public int Picks => PickPrompts.Count;

        public List<string> PickPrompts { get; } = [];

        public List<string> PickInstructions { get; } = [];

        public List<string> PickSchemas { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            string text;
            if (request.ResponseFormat!.SchemaName == "entities")
            {
                text = """{"entities":[{"quote":"Yongle emperor","name":"Yongle Emperor","kind":"person"},{"quote":"2010","name":"2010","kind":"date"}]}""";
            }
            else
            {
                var prompt = request.Messages[0].Content!;
                PickPrompts.Add(prompt);
                PickInstructions.Add(request.SystemPrompt!);
                PickSchemas.Add(request.ResponseFormat.JsonSchema);
                var offered = prompt.Split("\nEntities whose passages can be added:\n")[1]
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line["- ".Length..]).ToArray();
                text = pickReply ?? new JsonObject { ["entity"] = pick(offered) }.ToJsonString();
            }
            return Task.FromResult(new AgentResponse
            {
                Text = text,
                StopReason = AgentStopReason.EndTurn,
                Usage = new TokenUsage { InputTokens = tokensPerCall },
            });
        }
    }

    /// <summary>
    /// The store's search, except that a search not limited to ids leaves out the population passage, as hybrid
    /// search over MuSiQue's whole pool does for question 14; a search among ids, as a step's, is the store's own.
    /// </summary>
    private sealed class MissesPopulation(IKnowledgeStore inner) : IKnowledgeStore
    {
        public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default)
        {
            var found = await inner.SearchAsync(query, options is null ? null : options with { TopK = options.TopK + 1 }, ct).ConfigureAwait(false);
            return options?.Filter?.AnyOf.ContainsKey("id") == true
                ? found.Take(options.TopK).ToList()
                : found.Where(c => c.Id != "p-population").Take(options?.TopK ?? 5).ToList();
        }

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => inner.UpsertAsync(documents, ct);

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => inner.DeleteAsync(filter, ct);
    }

    /// <summary>The store's own search, counted, with the most results one asked for.</summary>
    private sealed class CountsSearches(IKnowledgeStore inner) : IKnowledgeStore
    {
        public int Searches { get; private set; }

        public int MostAsked { get; private set; }

        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default)
        {
            Searches++;
            MostAsked = Math.Max(MostAsked, options?.TopK ?? 0);
            return inner.SearchAsync(query, options, ct);
        }

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => inner.UpsertAsync(documents, ct);

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => inner.DeleteAsync(filter, ct);
    }

    private sealed class OneDocument(ExtractedDocument document) : IDocumentExtractor
    {
        public bool CanExtract(string fileExtension) => true;

        public Task<ExtractedDocument> ExtractAsync(Stream data, CancellationToken ct = default) => Task.FromResult(document);
    }

    /// <summary>Reads a passage into those of <c>names</c> its text holds.</summary>
    private sealed class NamesInText(params string[] names) : IEntityReader
    {
        public Task<IReadOnlyList<TextEntities>> ReadPassagesAsync(IReadOnlyList<EntityPassage> passages, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TextEntities>>([.. passages.Select(p => Read(p.Id, p.Text))]);

        public Task<TextEntities> ReadTextAsync(string text, CancellationToken ct = default) => Task.FromResult(Read(null, text));

        private TextEntities Read(string? id, string text) =>
            new(id, [.. names.Where(n => text.Contains(n, StringComparison.Ordinal)).Select(n => new Entity(n, "thing", n))], []);
    }
}
