using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class NoteBenchTests
{
    private static ReadRow Row(int passage, string who, string what, string type = "person", IReadOnlyList<string>? names = null, IReadOnlyList<string>? aliases = null) =>
        new(passage, who, type, "", [], aliases ?? [], what, names ?? [], "", "", "", "", "", "", "", []);

    /// <summary>Obama's first election names McCain; McCain's article; a book about his daughter; a hub named everywhere.</summary>
    private static BenchNotes Notes()
    {
        var notepad = new Notepad();
        (string Id, string Title, string Text)[] election = [("p1", "2008 United States presidential election", "Barack Obama defeated John McCain in the United States.")];
        (string Id, string Title, string Text)[] mccain = [("p2", "John McCain", "John McCain was a senator of the United States from Arizona.")];
        (string Id, string Title, string Text)[] book = [("p3", "Dirty Sexy Politics", "Dirty Sexy Politics was written by Meghan McCain, the child of John McCain.")];
        foreach (var piece in new[] { election, mccain, book })
            notepad.AddParagraph(piece[0].Id, piece[0].Title, piece[0].Text);
        notepad.Add([Row(1, "2008 United States presidential election", "won by Barack Obama over John McCain", "event", ["Barack Obama", "John McCain", "United States"]),
            Row(1, "Barack Obama", "won the election", aliases: ["he"])], election, []);
        notepad.Add([Row(1, "John McCain", "senator from Arizona", names: ["Arizona", "United States"]), Row(1, "John McCain", "ran in 2008")], mccain, []);
        notepad.Add([Row(1, "Dirty Sexy Politics", "written by Meghan McCain", "work", ["Meghan McCain"]),
            Row(1, "Meghan McCain", "the child of John McCain", names: ["John McCain"])], book, []);
        return new BenchNotes(notepad);
    }

    [Test]
    public void WhosIn_ANameAndAText_MatchWhenOneHoldsTheOthersWordsAndNeverByAnOtherNameInLowerCase()
    {
        var notes = Notes();

        notes.WhosIn("Obama", 5).Select(w => notes.Notepad.Who(w.Who).Name).ShouldBe(["Barack Obama"]);
        notes.WhosIn("John McCain's daughter", 5).Select(w => notes.Notepad.Who(w.Who).Name).ShouldBe(["John McCain"]);
        notes.WhosIn("he", 5).ShouldBeEmpty();
    }

    [Test]
    public void Weight_AWhoCentralToItsArticle_WeighsMoreThanOneNamedInPassingInManyArticles()
    {
        var notes = Notes();
        var central = notes.Kept.First(r => r.Who == "Meghan McCain");
        var inPassing = notes.Kept.First(r => r.Who == "2008 United States presidential election");

        notes.Local(central).ShouldBe(1);
        notes.Spread(notes.WhoOf(notes.Kept.First(r => r.Who == "John McCain"))).ShouldBe(1 / Math.Log2(4));
        notes.Spread(notes.WhoOf(notes.Kept.First(r => r.Who == "John McCain"))).ShouldBeLessThan(notes.Spread(notes.WhoOf(central)));
        notes.Weight(central).ShouldBeGreaterThan(1);
        notes.Weight(central).ShouldBeLessThanOrEqualTo(2);
        notes.Weight(inPassing).ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    public void FirstMissingHop_HopsInTheQuestionsOrder_GivesTheFirstWhoseParagraphIsNotRanked()
    {
        var first = new Musique.Paragraph(0, "2008 United States presidential election", "Barack Obama defeated John McCain in the United States.", true);
        var second = new Musique.Paragraph(1, "Dirty Sexy Politics", "Dirty Sexy Politics was written by Meghan McCain, the child of John McCain.", true);
        var question = new Musique.Question("2hop__1_2", [first, second], "Who is the child of Obama's opponent?", "Meghan McCain", [], true)
        {
            Decomposition = [new Musique.Hop("Obama's opponent", "John McCain", 0), new Musique.Hop("#1 >> child", "Meghan McCain", 1)],
        };
        var (a, b) = (Musique.Key(first), Musique.Key(second));

        NoteBench.FirstMissingHop(question, [a, "x", b], 2).ShouldBe(2);
        NoteBench.FirstMissingHop(question, [b, "x", a], 2).ShouldBe(1);
        NoteBench.FirstMissingHop(question, [b, "x", a], 3).ShouldBeNull();
    }

    [Test]
    public void Layout_BridgedParagraphs_ComeAfterHybridsFirstFourAndFourteenAndNeverTwice()
    {
        var hybrid = Enumerable.Range(1, 20).Select(i => $"h{i}").ToList();
        List<string> bridged = ["b1", "h6", "b2", "b3", "b4", "b5"];

        var layout = HybridBridge.Layout(hybrid, bridged);

        layout.Take(6).ShouldBe(["h1", "h2", "h3", "h4", "b1", "h6"]);
        layout.Count.ShouldBe(NoteBench.Top);
        layout.Distinct().Count().ShouldBe(NoteBench.Top);
        layout.Skip(14).ShouldBe(["h14", "b2", "b3", "b4", "b5", "h15"]);
    }

    [Test]
    public void Layout_ABridgedParagraphHybridAlreadyRanks_LeavesItsPlaceToTheNextBridged()
    {
        var hybrid = Enumerable.Range(1, 20).Select(i => $"h{i}").ToList();
        List<string> bridged = ["b1", "b2", "h7", "b3", "b4", "b5", "b6"];

        var layout = HybridBridge.Layout(hybrid, bridged);

        layout.Skip(14).Take(6).ShouldBe(["h13", "h14", "b3", "b4", "b5", "b6"]);
    }

    [Test]
    public void ByParagraph_Rows_GiveTheirParagraphsInTheOrderOfTheirFirstRowWithAtMostThreeRowsEach()
    {
        var notes = Notes();
        var rows = notes.Kept.Reverse().ToList();

        var ranked = NoteBench.ByParagraph(rows);

        ranked.Select(r => r.Paragraph).ShouldBe(["p3", "p2", "p1"]);
        ranked[0].Rows.Count.ShouldBe(2);
    }

    [Test]
    public async Task NoteWalk_FromTheNameTheQuestionGives_ReachesTheParagraphOfTheNextHopWithNoOtherCall()
    {
        var notes = Notes();
        var model = new Scripted(pick: "");

        var ranking = await new NoteWalk(notes, relevance: false).SearchAsync(Question(), model, CancellationToken.None);

        model.Calls.ShouldBe(1);
        ranking.Paragraphs.Select(p => p.Paragraph).ShouldContain("p1");
        ranking.Paragraphs.Select(p => p.Paragraph).ShouldContain("p3");
        ranking.Paragraphs.First(p => p.Paragraph == "p3").Rows.ShouldNotBeEmpty();
    }

    [Test]
    public async Task NoteChain_TwoStepsInARowWithNoPick_StopTheChain()
    {
        var notes = Notes();
        var model = new Scripted(pick: "");

        var ranking = await new NoteChain(notes, await RowsAsync(notes), relevance: false).SearchAsync(Question(), model, CancellationToken.None);

        model.Calls.ShouldBe(1 + NoteChain.EmptySteps);
        ranking.Trace[^1].ShouldBe("ended: two empty steps");
    }

    [Test]
    public async Task NoteChain_APick_ShowsTheOtherRowsOfItsParagraphAtTheNextStepAndRanksItsParagraphFirst()
    {
        var notes = Notes();
        var pick = notes.Kept.First(r => r.Who == "2008 United States presidential election").Id;
        var model = new Scripted(pick);

        var ranking = await new NoteChain(notes, await RowsAsync(notes), relevance: false).SearchAsync(Question(), model, CancellationToken.None);

        ranking.Paragraphs[0].Paragraph.ShouldBe("p1");
        model.Messages[2].ShouldContain("Other rows of the passage of the last row picked:");
        model.Messages[2].ShouldContain("Barack Obama (person) | won the election");
    }

    [Test]
    public async Task NoteChain_LookUp_FindsAWhoWhoseNameIsInsideALongerKey()
    {
        var notes = Notes();

        var found = await new NoteChain(notes, await RowsAsync(notes), relevance: false)
            .LookUpAsync(["Meghan McCain memoir original language"], "What language?", new HashSet<string>(), CancellationToken.None);

        found.ShouldContain(r => r.Who == "Meghan McCain");
    }

    [Test]
    public async Task NoteChain_LookUpWithNoHopAndNoKeys_FindsNothingAndDoesNotThrow()
    {
        var notes = Notes();

        var found = await new NoteChain(notes, await RowsAsync(notes), relevance: false)
            .LookUpAsync([], "", new HashSet<string>(), CancellationToken.None);

        found.ShouldBeEmpty();
    }

    private static Musique.Question Question() =>
        new("2hop__1_2", [], "Who is the child of Obama's opponent in the election?", "Meghan McCain", [], true);

    private static async Task<InMemoryKnowledgeStore> RowsAsync(BenchNotes notes)
    {
        var store = new InMemoryKnowledgeStore(new WordEmbedder());
        await store.UpsertAsync(notes.Kept.Select(r => new KnowledgeDocument
        {
            Id = r.Id,
            Text = BenchNotes.IndexText(r),
            Metadata = new Dictionary<string, string> { ["source"] = r.Id },
        })).ConfigureAwait(false);
        return store;
    }

    /// <summary>Reads the question as giving Obama; picks <paramref name="pick"/> at every step and goes on.</summary>
    private sealed class Scripted(string pick) : IAgentModel
    {
        public int Calls { get; private set; }

        public List<string> Messages { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            Messages.Add(request.Messages[^1].Content ?? "");
            var reading = request.SystemPrompt == NoteSearch.ReadPrompt;
            return Task.FromResult(new AgentResponse
            {
                Text = reading
                    ? """{"gives": [{"kind": "who", "text": "Obama"}], "asks": "the child", "hop": "Who was Obama's opponent?", "keys": ["Obama"]}"""
                    : $$"""{"pick": "{{pick}}", "hop_answer": "", "stop": "continue", "next_hop": "Who is his child?", "next_keys": ["John McCain"]}""",
                StopReason = AgentStopReason.EndTurn,
            });
        }
    }

    private sealed class WordEmbedder : IEmbeddingModel
    {
        public Task<ReadOnlyMemory<float>> EmbedAsync(string text, CancellationToken ct = default)
        {
            var vector = new float[256];
            foreach (var word in text.ToLowerInvariant().Split([' ', ',', '.', '?', ';', ':', '|'], StringSplitOptions.RemoveEmptyEntries))
                vector[word.Aggregate(17u, (h, c) => unchecked((h * 31) + c)) % 256] += 1;
            return Task.FromResult<ReadOnlyMemory<float>>(vector);
        }

        public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            [.. await Task.WhenAll(texts.Select(t => EmbedAsync(t, ct)))];
    }
}
