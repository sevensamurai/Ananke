using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueNotesTests
{
    private static ReadRow Row(int passage, string who, string type = "person", string sameAs = "", string what = "a fact",
        string when = "", string whenIso = "", string whenAnchor = "", string where = "", string wherePlace = "", string whereAnchor = "",
        IReadOnlyList<string>? mayBe = null, IReadOnlyList<string>? names = null) =>
        new(passage, who, type, sameAs, mayBe ?? [], [], what, names ?? [], when, whenIso, whenAnchor, where, wherePlace, whereAnchor, "", []);

    private static readonly (string Id, string Title, string Text)[] Kenya = [("p1", "Kenya", "Dario Mwangi is a senator of Kenya.")];

    private static readonly (string Id, string Title, string Text)[] Rome = [("p2", "Rome", "The Senate of Rome met south of the Forum last Monday.")];

    [Test]
    public void Normal_CaseAccentsPunctuationAndArticle_AreOneName()
    {
        Notepad.Normal("The Napoléon,  I").ShouldBe("napoleon i");
        Notepad.Normal("al-Andalus").ShouldBe(Notepad.Normal("Al Andalus"));
    }

    [Test]
    public void Years_IsoDateAndRange_GiveTheirYears()
    {
        Notepad.Years("1525-06-29").ShouldBe(["1525"]);
        Notepad.Years("1990/1995").ShouldBe(["1990", "1995"]);
        Notepad.Years("last Monday").ShouldBeEmpty();
    }

    [Test]
    public void Keys_RelativeWhenAndWhere_AreFoundByTheirAnchors()
    {
        var notepad = new Notepad();
        var row = notepad.Add([Row(1, "Senate of Rome", "organisation", when: "last Monday", whenAnchor: "the article's date", where: "south of the Forum", whereAnchor: "Roman Forum")], Rome, [])[0];

        row.Keys.ShouldContain("roman forum");
        row.Keys.ShouldContain("article s date");
        row.Keys.ShouldNotContain("south of the forum");
        row.Keys.ShouldNotContain("last monday");
    }

    [Test]
    public void Keys_StandardForms_ComeBeforeTheWording()
    {
        var notepad = new Notepad();
        var row = notepad.Add([Row(1, "Dario Mwangi", when: "in June 1525", whenIso: "1525-06", where: "in the capital", wherePlace: "Nairobi")], Kenya, [])[0];

        row.Keys.ShouldContain("1525");
        row.Keys.ShouldContain("nairobi");
        row.Keys.ShouldNotContain("in june 1525");
        row.Keys.ShouldNotContain("in the capital");
    }

    [Test]
    public void Add_SameAsAKnownWho_NotesTheRowUnderIt()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi")], Kenya, []);
        var shown = notepad.Shown("Captain Dario Mwangi spoke.");

        shown.Select(w => w.Id).ShouldBe(["w1"]);
        var added = notepad.Add([Row(1, "Dario Mwangi", sameAs: "w1", what: "captain")], Kenya, shown);

        added[0].WhoId.ShouldBe("w1");
        notepad.Whos.Count.ShouldBe(1);
    }

    [Test]
    public void Add_SameNameAsAShownWhoWithoutSameAs_IsANewWhoTheCodeLeavesApart()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Senate", "organisation")], Kenya, []);
        var shown = notepad.Shown("The Senate met.");
        notepad.Add([Row(1, "Senate", "organisation")], Rome, shown);

        notepad.Whos.Count.ShouldBe(2);
        notepad.MergeByCode().ShouldBe(0);
        notepad.Groups(12).ShouldBe([["w1", "w2"]]);
    }

    [Test]
    public void MergeByCode_OneNameWrittenTwoWaysNeverShown_IsMerged()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Napoléon")], Kenya, []);
        notepad.Add([Row(1, "Napoleon")], Rome, []);

        // The second row's name matches the first's after normalization, so it joins the who not shown.
        notepad.Whos.Count.ShouldBe(1);
        notepad.Who("w1").Names.ShouldBe(["Napoléon", "Napoleon"], ignoreOrder: true);
    }

    [Test]
    public void Settle_AGroupTheModelCallsOne_IsOneWhoUnderBothNames()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi")], Kenya, []);
        var shown = notepad.Shown("Dario Mwangi");
        notepad.Add([Row(1, "Captain Dario", mayBe: ["w1"])], Rome, shown);
        notepad.Groups(12).ShouldBe([["w1", "w2"]]);

        notepad.Settle([["w1", "w2"]]);

        notepad.WhoCount().ShouldBe(1);
        notepad.Merges.ShouldBe([new NoteMerge("model", "w1", "w2")]);
        notepad.Find("Captain Dario").Count.ShouldBe(2);
    }

    [Test]
    public void Groups_OneNamePartOfAnotherFromOneTitle_AreAGroupAndFromTwoTitlesAreNot()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Nanjing", "place"), Row(1, "City of Nanjing", "place")], Kenya, []);
        notepad.Add([Row(1, "Henry", "person")], Kenya, []);
        notepad.Add([Row(1, "Henry Pelham", "person")], Rome, []);

        notepad.Groups(12).ShouldBe([["w1", "w2"]]);
    }

    [Test]
    public void Prune_ARowNoKeyOfWhichIsInItsParagraph_LeavesTheLookupAndStays()
    {
        var notepad = new Notepad();
        notepad.AddParagraph("p1", "Kenya", Kenya[0].Text);
        notepad.Add([Row(1, "Dario Mwangi"), Row(1, "Dario Mwangi"), Row(1, "Lake Turkana", "place")], Kenya, []);

        notepad.Prune();

        notepad.Rows.Select(r => r.Pruned is null).ShouldBe([true, false, false]);
        notepad.Find("Lake Turkana").ShouldBeEmpty();
        notepad.Rows.Count.ShouldBe(3);
    }

    [Test]
    public void Find_PartOfAName_FindsTheWhoWhenNoKeyHoldsIt()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Josip Broz Tito", what: "interred in Belgrade", names: ["Belgrade"])], Kenya, []);

        notepad.Find("Tito").Count.ShouldBe(1);
        notepad.Find("belgrade").Count.ShouldBe(1);
        notepad.Find("1980").ShouldBeEmpty();
    }

    [Test]
    public void Find_AKeyOnlyTheReaderWrote_FindsNothingUnlessReaderKeysIsSet()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi", what: "born in Nyeri", names: ["Nyeri"]) with { Keys = ["birthplace"] }], Kenya, []);

        notepad.Rows[0].Keys.ShouldNotContain("birthplace");
        notepad.Find("birthplace").ShouldBeEmpty();
        notepad.Find("Nyeri").Count.ShouldBe(1);
        notepad.Find("birthplace", readerKeys: true).Count.ShouldBe(1);
        notepad.ReaderKeys = true;
        notepad.Find("birthplace").Count.ShouldBe(1);
    }

    [Test]
    public void LookUp_AKnownWhoInAPiece_IsCountedOncePerPieceByNameAndFromItsTitles()
    {
        var notepad = new Notepad();
        notepad.LookUp(Kenya);
        notepad.Add([Row(1, "Dario Mwangi", names: ["Kenya"]) with { Aliases = ["the senator"], Keys = ["mwangi clan"] }], Kenya, []);

        var shown = notepad.LookUp([("p3", "Nairobi", "Dario Mwangi spoke in Kenya."), ("p4", "Mombasa", "The senator came."), ("p5", "Lamu", "The Mwangi clan met.")]);
        notepad.LookUp([("p6", "Kisumu", "Kenya is large.")]);

        shown.Select(w => w.Id).ShouldBe(["w1"]);
        var who = notepad.Who("w1");
        who.LookedUpIn.ShouldBe([2, 3]);
        who.LookedUpByName.ShouldBe([2]);
        who.LookedUpFrom.Keys.ShouldBe(["Kisumu", "Mombasa", "Nairobi"]);
        notepad.PiecesShownOtherwise.ShouldBe(0);
    }

    [Test]
    public void LookUp_ReaderKeys_AreShownAsAskedAndNotCounted()
    {
        var notepad = new Notepad { ReaderKeys = true };
        notepad.Add([Row(1, "Dario Mwangi") with { Keys = ["mwangi clan"] }], Kenya, []);

        var shown = notepad.LookUp([("p5", "Lamu", "The Mwangi clan met.")]);

        shown.Select(w => w.Id).ShouldBe(["w1"]);
        notepad.Who("w1").LookedUpIn.ShouldBeEmpty();
        notepad.PiecesShownOtherwise.ShouldBe(1);
    }

    [Test]
    public void Settle_TwoWhosLookedUpInOnePiece_CountThatPieceOnce()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi"), Row(1, "Captain Dario")], Kenya, []);
        notepad.LookUp([("p3", "Nairobi", "Dario Mwangi, Captain Dario.")]);

        notepad.Settle([["w1", "w2"]]);

        notepad.Who("w1").LookedUpIn.ShouldBe([1]);
        notepad.Who("w1").LookedUpByName.ShouldBe([1]);
    }

    [Test]
    public void Parse_AReply_GivesItsRowsAndNullForNoRows()
    {
        var rows = NoteReader.Parse("""{"rows": [{"passage": "1", "who": "Riga", "type": "place", "same_as": "", "may_be": [], "aliases": [], "what": "capital of Latvia", "names": ["Latvia"], "when": "", "when_iso": "", "when_anchor": "", "where": "", "where_place": "", "where_anchor": "", "quote": "Riga", "keys": []}]}""");

        rows.ShouldNotBeNull();
        rows.Single().Names.ShouldBe(["Latvia"]);
        NoteReader.Parse("no rows here").ShouldBeNull();
    }

    [Test]
    public void Recent_ASessionPastTheBudget_DropsItsOldestExchanges()
    {
        var session = new List<(string, string)> { (new string('a', 400), "r1"), (new string('b', 400), "r2"), (new string('c', 400), "r3") };

        var kept = MusiqueNotes.Recent(session, tokens: 250);

        kept.Select(m => m.Content![0]).ShouldBe(['b', 'r', 'c', 'r']);
    }

    [Test]
    public void Lanes_Pieces_AreCutIntoRunsOfConsecutivePieces()
    {
        var pieces = Enumerable.Range(0, 5).Select(i => new MusiqueNotes.Piece([($"p{i}", "t", "x")])).ToList();

        var lanes = MusiqueNotes.Lanes(pieces, 2);

        lanes.Select(l => l.Select(p => p.Paragraphs[0].Id)).ShouldBe([["p0", "p1"], ["p2", "p3", "p4"]]);
    }

    [Test]
    public void IsIso_YearsMonthsDaysAndRanges_AreIsoAndWordsAreNot()
    {
        MusiqueNotes.IsIso("1525").ShouldBeTrue();
        MusiqueNotes.IsIso("1525-06-29").ShouldBeTrue();
        MusiqueNotes.IsIso("1990/1995").ShouldBeTrue();
        MusiqueNotes.IsIso("June 1525").ShouldBeFalse();
    }

    [Test]
    public void F1_AnAnswerAgainstTheGoldAndItsAliases_IsTheBest()
    {
        MusiqueNotes.F1("the City of Nanjing", ["Nanjing", "City of Nanjing"]).ShouldBe(1);
        MusiqueNotes.F1("Nanjing city", ["Nanjing"]).ShouldBe(2 * 0.5 * 1 / 1.5, 1e-9);
        MusiqueNotes.F1("Beijing", ["Nanjing"]).ShouldBe(0);
    }

    [Test]
    public async Task NoteCache_ARequestAskedAgain_MakesNoCallAndKeepsItsCost()
    {
        var file = Path.Combine(Path.GetTempPath(), $"notes-{Guid.NewGuid():N}.jsonl");
        try
        {
            var model = new CountingModel();
            var request = new AgentRequest { Messages = [AgentMessage.User("hello")] };
            await new MusiqueNotes.NoteCache(model, file).GenerateAsync(request);
            var again = await new MusiqueNotes.NoteCache(model, file).GenerateAsync(request);

            model.Calls.ShouldBe(1);
            again.Usage!.Cost.ShouldBe(0.002m);
            MusiqueNotes.Ledger(file).ShouldBe(0.002m);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task NoteCache_AReaderReplyWithNoRows_IsNotKeptAndIsAskedAgain()
    {
        var file = Path.Combine(Path.GetTempPath(), $"notes-{Guid.NewGuid():N}.jsonl");
        try
        {
            var model = new CountingModel(text: "no rows here");
            var request = NoteReader.Request("passages", [], 1);
            await new MusiqueNotes.NoteCache(model, file).GenerateAsync(request);
            await new MusiqueNotes.NoteCache(model, file).GenerateAsync(request);

            model.Calls.ShouldBe(2);
            MusiqueNotes.Ledger(file).ShouldBe(0);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void Keeps_APlainReplyToARequestWithNoSchema_IsKept()
    {
        MusiqueNotes.NoteCache.Keeps(new AgentRequest { Messages = [AgentMessage.User("hello")] }, "Nanjing").ShouldBeTrue();
        MusiqueNotes.NoteCache.Keeps(new AgentRequest { Messages = [AgentMessage.User("hello")], ResponseFormat = new AgentResponseFormat("groups", "{}") }, "Nanjing").ShouldBeFalse();
    }

    [Test]
    public async Task NoteCache_AProviderReportingNoCost_IsPricedAtTheFallbackRatesInTheLedger()
    {
        var file = Path.Combine(Path.GetTempPath(), $"notes-{Guid.NewGuid():N}.jsonl");
        try
        {
            var model = new CountingModel(cost: null);
            var request = new AgentRequest { Messages = [AgentMessage.User("hello")] };
            var response = await new MusiqueNotes.NoteCache(model, file).GenerateAsync(request);

            var priced = Qa.FallbackRates.EstimateCost(new TokenUsage { InputTokens = 5, OutputTokens = 5 });
            priced.ShouldBeGreaterThan(0);
            response.Usage!.Cost.ShouldBe(priced);
            MusiqueNotes.Ledger(file).ShouldBe(priced);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void ListCost_APromptOverTheLongPromptSize_IsPricedWholeAtTheLongPromptRates()
    {
        Qa.ListCost(new TokenUsage { InputTokens = 100_000, OutputTokens = 1_000 }).ShouldBe(0.0105m);
        Qa.ListCost(new TokenUsage { InputTokens = 200_000, OutputTokens = 1_000 }).ShouldBe(0.1025m);
    }

    [Test]
    public async Task ListPriced_AProviderReportingNoCost_IsGivenItsListCostAndAReportedCostIsKept()
    {
        var request = new AgentRequest { Messages = [AgentMessage.User("hello")] };

        var unpriced = await new ModelRole.ListPriced(new CountingModel(cost: null)).GenerateAsync(request);
        var reported = await new ModelRole.ListPriced(new CountingModel(cost: 0.25m)).GenerateAsync(request);

        unpriced.Usage!.Cost.ShouldBe(Qa.ListCost(new TokenUsage { InputTokens = 5, OutputTokens = 5 }));
        reported.Usage!.Cost.ShouldBe(0.25m);
    }

    [Test]
    public void MergeByCode_AWhoKeptApartFromOneMergedSince_StaysApart()
    {
        var notepad = new Notepad();
        // w1 and w2 are one name kept apart; w3 is made while w2 is shown and w1 is not; w4 while w3 is shown.
        notepad.Add([Row(1, "Henry")], Kenya, []);
        notepad.Add([Row(1, "Henry")], Kenya, [notepad.Who("w1")]);
        notepad.Add([Row(1, "Henry")], Kenya, [notepad.Who("w2")]);
        notepad.Add([Row(1, "Henry")], Kenya, [notepad.Who("w3")]);
        notepad.Whos.Count.ShouldBe(4);

        notepad.MergeByCode();

        notepad.Resolve("w4").ShouldNotBe(notepad.Resolve("w3"));
        notepad.Resolve("w2").ShouldNotBe(notepad.Resolve("w1"));
    }

    [Test]
    public void Prune_RowsOfOneWhoAndWhatAtTwoDates_AreBothKept()
    {
        var notepad = new Notepad();
        notepad.AddParagraph("p1", "Kenya", Kenya[0].Text);
        notepad.Add([Row(1, "Dario Mwangi", what: "senator of Kenya", whenIso: "1990"), Row(1, "Dario Mwangi", what: "senator of Kenya", whenIso: "2005")], Kenya, []);

        notepad.Prune();

        notepad.Rows.Select(r => r.Pruned is null).ShouldBe([true, true]);
    }

    private sealed class CountingModel(string text = "{}", decimal? cost = 0.002m) : IAgentModel
    {
        public int Calls { get; private set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new AgentResponse { Text = text, StopReason = AgentStopReason.EndTurn, Usage = new TokenUsage { InputTokens = 5, OutputTokens = 5, Cost = cost } });
        }
    }
}
