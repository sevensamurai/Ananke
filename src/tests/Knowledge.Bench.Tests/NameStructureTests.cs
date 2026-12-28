using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class NameStructureTests
{
    private static NoteWho Entry(string id, string name, string type, string title, string note = "", params string[] others)
    {
        var who = new NoteWho { Id = id, Name = name, Type = type, Title = title, Paragraph = $"{title}#1", Quote = name };
        who.Names.Add(name);
        foreach (var other in others)
            who.Names.Add(other);
        if (note.Length > 0)
            who.Notes.Add(note);
        return who;
    }

    private static NoteRow Row(string id, string title, NoteWho who, string what, IReadOnlyList<NoteWho>? names = null, NoteWho? place = null, string iso = "", NoteWho? whenAnchor = null) => new()
    {
        Id = id,
        Paragraph = $"{title}#1",
        Title = title,
        Who = who.Name,
        Type = who.Type,
        WhoId = who.Id,
        What = what,
        Names = [.. (names ?? []).Select(n => n.Name)],
        NameIds = [.. (names ?? []).Select(n => n.Id)],
        WhenIso = iso,
        When = iso,
        WherePlaceId = place?.Id ?? "",
        WherePlace = place?.Name ?? "",
        WhenAnchorId = whenAnchor?.Id ?? "",
        WhenAnchor = whenAnchor?.Name ?? "",
    };

    // Two articles: the Blue Jays' names its 1953 manager; the manager's own article names his teams.
    private static NameStructure BlueJays()
    {
        var jays = Entry("w1", "Schenectady Blue Jays", "organisation", "Schenectady Blue Jays", "minor league club");
        var manager = Entry("w2", "Skeeter Newsome", "person", "Schenectady Blue Jays", "manager in 1953");
        var city = Entry("w3", "Schenectady, New York", "place", "Schenectady Blue Jays");
        var newsome = Entry("w4", "Skeeter Newsome", "person", "Skeeter Newsome", "baseball player", "Lamar Ashby Newsome");
        var athletics = Entry("w5", "Philadelphia Athletics", "organisation", "Skeeter Newsome");
        var again = Entry("w6", "skeeter newsome", "person", "Skeeter Newsome", "the article's subject");
        return NameStructure.Build([jays, manager, city, newsome, athletics, again],
        [
            Row("r1", "Schenectady Blue Jays", jays, "1953 record 86-65, managed by Skeeter Newsome", [manager], city, "1953"),
            Row("r2", "Skeeter Newsome", newsome, "played for the Philadelphia Athletics", [athletics], iso: "1935/1939"),
            Row("r3", "Skeeter Newsome", again, "born in Phenix City", iso: "1910-10-18"),
            Row("r4", "Schenectady Blue Jays", city, "the season after", whenAnchor: jays),
        ]);
    }

    [Test]
    public void Things_ANameWrittenInAnotherCase_OneNodeAndNothingElseIgnored()
    {
        var structure = BlueJays();

        structure.Things("SKEETER NEWSOME").ShouldBe(["w2", "w4", "w6"]);
        structure.Things("Skeeter Newsome.").ShouldBeEmpty();
        structure.Things("Lamar Ashby Newsome").ShouldBe(["w4"]);
    }

    [Test]
    public void BitsOf_ARowNamingAThingAndAPlace_HangsFromEachNodeItTouches()
    {
        var structure = BlueJays();
        var row = structure.Find("r1");

        structure.BitsOf("w2").Select(b => b.Id).ShouldBe(["r1"]);
        structure.BitsOf("w3").Select(b => b.Id).ShouldBe(["r1", "r4"]);
        structure.Nodes(row).ShouldBe(["w1", "w2", "w3"]);
        structure.Neighbours("w1").ShouldBe(["w2", "w3"]);
    }

    [Test]
    public void BitsOf_ARelativeDate_HangsFromItsAnchor()
    {
        var structure = BlueJays();

        structure.BitsOf("w1").Select(b => b.Id).ShouldBe(["r1", "r4"]);
        structure.Find("r4").Dates.ShouldBeEmpty();
    }

    [Test]
    public void On_AYear_HoldsTheDaysUnderIt()
    {
        var structure = BlueJays();

        structure.On("1910").Select(b => b.Id).ShouldBe(["r3"]);
        structure.On("1910-10").Select(b => b.Id).ShouldBe(["r3"]);
        structure.On("1935").Select(b => b.Id).ShouldBe(["r2"]);
        structure.On("1939").Select(b => b.Id).ShouldBe(["r2"]);
        structure.On("1936").ShouldBeEmpty();
        structure.DateNodes.ShouldBe(["1910", "1910-10", "1910-10-18", "1935", "1939", "1953"]);
        structure.DatesUnder("1910").ShouldBe(["1910-10"]);
        structure.BitsAt("1910").ShouldBeEmpty();
    }

    [Test]
    public void DateKeys_RangesListsAndOpenEnds_EachEndThatIsADate()
    {
        NameStructure.DateKeys("1990/1995").ShouldBe(["1990", "1995"]);
        NameStructure.DateKeys("1947; 1956").ShouldBe(["1947", "1956"]);
        NameStructure.DateKeys("1946/").ShouldBe(["1946"]);
        NameStructure.DateKeys("2007/..").ShouldBe(["2007"]);
        NameStructure.DateKeys("2000-11-07").ShouldBe(["2000-11-07"]);
        NameStructure.DateKeys("-0044").ShouldBe(["-0044"]);
        NameStructure.DateKeys("fall 2007").ShouldBeEmpty();
        NameStructure.Years(["1935", "1939-05", "1910-10-18"]).ShouldBe((1910, 1939));
        NameStructure.Years([]).ShouldBeNull();
    }

    [Test]
    public void Merge_TwoThingsOfOneName_OneThingUnderEveryNameOfEither()
    {
        var structure = BlueJays();

        structure.Merge("w4", "w2", "across").ShouldBeTrue();
        structure.Merge("w2", "w4", "across").ShouldBeFalse();

        structure.Things("Skeeter Newsome").ShouldBe(["w2", "w6"]);
        structure.Things("Lamar Ashby Newsome").ShouldBe(["w2"]);
        structure.Thing("w4").Titles.ShouldBe(["Schenectady Blue Jays", "Skeeter Newsome"]);
        structure.BitsOf("w4").Select(b => b.Id).ShouldBe(["r1", "r2"]);
        structure.Neighbours("w1").ShouldBe(["w2", "w3"]);
        structure.Merges.ShouldHaveSingleItem().ShouldBe(new NoteMerge("across", "w2", "w4"));
    }

    [Test]
    public void AddReason_AThingKeptApart_ABitOfThatThing()
    {
        var structure = BlueJays();

        var reason = structure.AddReason("w6", "Skeeter Newsome", "the article's subject, born 1910", "q3");

        structure.BitsOf("w6").Select(b => b.Id).ShouldBe(["r3", reason.Id]);
        reason.Kind.ShouldBe(Bit.Reason);
        structure.Merge("w4", "w6", "article");
        structure.BitsOf("w4").Select(b => b.Id).ShouldBe(["r2", "r3", reason.Id]);
    }

    [Test]
    public void Check_AWalkOverTwoArticles_StopsWhereTheThingsAreApartAndHoldsOnceOne()
    {
        var walk = FramesStructure.ReadWalks("""
            question: 41
            walk: Schenectady Blue Jays
            bit: Schenectady Blue Jays | managed by
            to: Skeeter Newsome
            bit: Skeeter Newsome | Athletics
            name: Lamar Ashby Newsome
            """).ShouldHaveSingleItem();
        var structure = BlueJays();

        var apart = FramesStructure.Check(structure, walk);
        apart.StoppedAt.ShouldBe(3);
        apart.Trace.Count.ShouldBe(4);

        structure.Merge("w2", "w4", "across");
        FramesStructure.Check(structure, walk).StoppedAt.ShouldBeNull();
    }

    [Test]
    public void Settle_AThingsText_ItsEntriesOneThingAndItsReasonsBits()
    {
        var structure = BlueJays();
        var text = new NotesText.Block();
        text.Add("thing", "w2").Add("name", "Skeeter Newsome").Add("entry", "w2 Skeeter Newsome (person) | manager").Add("entry", "w4 Skeeter Newsome (person) | player")
            .Add("kept apart", "k7 q12 Skeeter Newsome: the player and manager, not the subject's note").End();
        text.Add("thing", "w6").Add("entry", "w6 skeeter newsome (person)").End();

        FramesStructure.Settle(structure, text.ToString());

        structure.Things("Skeeter Newsome").ShouldBe(["w2", "w6"]);
        structure.Resolve("w4").ShouldBe("w2");
        var reason = structure.BitsOf("w2").Single(b => b.Kind == Bit.Reason);
        (reason.Paragraph, reason.Who, reason.What).ShouldBe(("q12", "Skeeter Newsome", "the player and manager, not the subject's note"));
    }

    [Test]
    public void Check_ANameStepThenTo_GoesOnlyFromTheRowsOfTheThingsKept()
    {
        var kept = Entry("w1", "X", "person", "T", "", "Y");
        var dropped = Entry("w2", "X", "person", "T");
        var club = Entry("w3", "Club", "organisation", "T");
        var structure = NameStructure.Build([kept, dropped, club],
            [Row("r1", "T", kept, "ph one"), Row("r2", "T", dropped, "ph two", [club])]);
        var walk = FramesStructure.ReadWalks("question: 1\nwalk: X\nbit: T | ph\nname: Y\nto: Club").ShouldHaveSingleItem();

        FramesStructure.Check(structure, walk).StoppedAt.ShouldBe(3);
    }

    [Test]
    public void ReadWalks_ALineThatIsNoStep_FailsWithItsQuestion()
    {
        Should.Throw<InvalidDataException>(() => FramesStructure.ReadWalks("question: 3\nwalk: G40\nhop: Bridgeton"))
            .Message.ShouldContain("question 3");
    }

    [Test]
    public void Pending_InsideAnArticleFirstThenAcross_OnlyNamesWhoseThingsChanged()
    {
        var structure = BlueJays();
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var (counter, same) = (0, 0);

        var inside = NameSettling.Pending(structure, NameSettling.Article, 1, asked, ref counter, ref same);
        inside.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            q => q.Things.ShouldBe(["w4", "w6"]),
            q => q.Title.ShouldBe("Skeeter Newsome"),
            q => q.Name.ShouldBe("Skeeter Newsome"));
        NameSettling.Pending(structure, NameSettling.Article, 2, asked, ref counter, ref same).ShouldBeEmpty();

        structure.Merge("w4", "w6", NameSettling.Article);
        var across = NameSettling.Pending(structure, NameSettling.Across, 1, asked, ref counter, ref same);
        across.ShouldHaveSingleItem().Things.ShouldBe(["w2", "w4"]);
        NameSettling.Pending(structure, NameSettling.Across, 2, asked, ref counter, ref same).ShouldBeEmpty();
    }

    [Test]
    public void CodeSays_OfATypeSharingANeighbourWithNoDateConflict_One()
    {
        var structure = BlueJays();
        var (manager, player) = (NameSettling.Of(structure, "w2"), NameSettling.Of(structure, "w4"));

        // The manager's neighbours are the club and the city, the player's the Athletics; and 1953 is after his playing years.
        NameSettling.CodeSays(manager, player, "skeeter newsome").ShouldBe((false, "same type, no shared neighbour, years 1953 and 1935-1939 apart"));
        var a = new NameSettling.Evidence("a", ["person"], (1935, 1939), new HashSet<string>(), new Dictionary<string, string> { ["boston red sox"] = "Boston Red Sox" });
        var b = a with { Id = "b", Years = (1953, 1953) };
        NameSettling.CodeSays(a, b, "x").Same.ShouldBeFalse();
        NameSettling.CodeSays(a, b with { Years = null }, "x").ShouldBe((true, "same type, share boston red sox, no date conflict"));
        NameSettling.CodeSays(a, b with { Years = null, Types = ["group"] }, "x").Same.ShouldBeFalse();
    }

    [Test]
    public void Ask_CandidatesNamingEachOther_NoNameOfACandidateSharedAsANeighbour()
    {
        var first = Entry("w1", "John Smith", "person", "A", "", "J. Smith");
        var second = Entry("w2", "John Smith", "person", "B", "", "J. Smith");
        var structure = NameStructure.Build([first, second],
            [Row("r1", "A", first, "father of John Smith", [second]), Row("r2", "B", second, "son of John Smith", [first])]);
        var question = new NameSettling.Question("q1", NameSettling.Across, 1, "john smith", "John Smith", "", ["w1", "w2"]);

        var (_, shown, evidence) = NameSettling.Ask(structure, question);

        shown.ShouldAllBe(line => !line.Contains("shares a name", StringComparison.Ordinal));
        NameSettling.CodeSays(evidence["w1"], evidence["w2"], "john smith").Why.ShouldContain("no shared neighbour");
    }

    [Test]
    public void Parse_AReplyWhoseGroupsHoldNoShownId_Null()
    {
        NameSettling.Parse("""{"things": [{"ids": ["Skeeter Newsome"], "why": "a man"}]}""", new HashSet<string>(["w2", "w4"])).ShouldBeNull();
        NameSettling.Parse("""{"things": []}""", new HashSet<string>(["w2", "w4"])).ShouldBeNull();
    }

    [Test]
    public async Task SettleAsync_AReplyNotRead_NoPairsAndNotKeptApart()
    {
        var structure = BlueJays();
        var model = new MusiqueNotes.NoteCache(new Scripted(_ => """{"things": [{"ids": ["Skeeter Newsome"], "why": "a man"}]}"""),
            Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));
        var verdicts = new List<NameSettling.Verdict>();

        var result = await NameSettling.SettleAsync(structure, model, 1.00m, verdicts, CancellationToken.None);

        verdicts[0].ShouldSatisfyAllConditions(
            v => v.Again.ShouldBeTrue(),
            v => v.Error.ShouldNotBeNull(),
            v => v.Pairs.ShouldBeEmpty());
        ((int)result["rounds"]![0]!["kept_apart"]!).ShouldBe(0);
    }

    [Test]
    public void Parse_AReplyWithProseAndIdsNotShown_EachShownIdOnceInItsFirstGroup()
    {
        var placed = NameSettling.Parse("""
            They are two.
            ```json
            {"things": [{"ids": ["w2", "w4", "w9"], "why": "the manager is the player"}, {"ids": ["w4", "w6"], "why": "the subject"}]}
            ```
            """, new HashSet<string>(["w2", "w4", "w6"]));

        placed.ShouldNotBeNull();
        placed.Select(p => p.Ids).ShouldBe([["w2", "w4"], ["w6"]]);
        placed[1].Why.ShouldBe("the subject");
        NameSettling.Parse("no groups here", new HashSet<string>(["w2"])).ShouldBeNull();
        NameSettling.Parse("""{"things": ["w2", {"ids": ["w2"], "why": ["one", "thing"]}]}""", new HashSet<string>(["w2"]))!
            .ShouldHaveSingleItem().Why.ShouldBe("""["one","thing"]""");
    }

    [Test]
    public async Task SettleAsync_TwoArticles_MergesWhatTheModelSaysOneAndKeepsItsReasonForTheRest()
    {
        var structure = BlueJays();
        var cache = Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl");
        var model = new MusiqueNotes.NoteCache(new Scripted(request =>
        {
            var text = request.Messages[0].Content!;
            return text.Contains("in the article Skeeter Newsome", StringComparison.Ordinal)
                ? """{"things": [{"ids": ["w4", "w6"], "why": "the article's subject"}]}"""
                : """{"things": [{"ids": ["w2"], "why": "a manager"}, {"ids": ["w4"], "why": "a player"}]}""";
        }), cache);
        var verdicts = new List<NameSettling.Verdict>();

        var result = await NameSettling.SettleAsync(structure, model, 1.00m, verdicts, CancellationToken.None);

        result["stopped"].ShouldBeNull();
        verdicts.Select(v => (v.Question.Scope, v.Question.Things.Count)).ShouldBe([(NameSettling.Article, 2), (NameSettling.Across, 2)]);
        structure.Things("Skeeter Newsome").ShouldBe(["w2", "w4"]);
        structure.BitsOf("w2").Where(b => b.Kind == Bit.Reason).Select(b => b.What).ShouldBe(["a manager"]);
        structure.BitsOf("w4").Where(b => b.Kind == Bit.Reason).Select(b => b.What).ShouldBe(["a player"]);
        verdicts[1].Pairs.ShouldHaveSingleItem().ShouldBe(new NameSettling.Pair("w2", "w4", false, false, "same type, no shared neighbour, years 1953 and 1910-1939 apart"));
        verdicts.All(v => v.InputTokens == 10).ShouldBeTrue();
        ((JsonArray)result["rounds"]!).Count.ShouldBe(2);
    }

    [Test]
    public async Task SettleAsync_AReplyThatWritesTheSchemaBack_AskedOnceMoreAsTheObject()
    {
        var structure = BlueJays();
        var model = new MusiqueNotes.NoteCache(new Scripted(request => request.Messages[0].Content!.EndsWith(NameSettling.AskedAgain, StringComparison.Ordinal)
            ? """{"things": [{"ids": ["w4", "w6"], "why": "one man"}, {"ids": ["w2"], "why": "the manager"}]}"""
            : """{"type": "object", "properties": {"things": {"type": "array"}}}"""), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));
        var verdicts = new List<NameSettling.Verdict>();

        await NameSettling.SettleAsync(structure, model, 1.00m, verdicts, CancellationToken.None);

        verdicts[0].ShouldSatisfyAllConditions(
            v => v.Again.ShouldBeTrue(),
            v => v.Error.ShouldBeNull(),
            v => v.InputTokens.ShouldBe(20),
            v => v.Cost.ShouldBe(0.0002m));
        structure.Things("Skeeter Newsome").ShouldBe(["w2", "w4"]);
        NameSettling.Parse("""{"type": "object", "properties": {"things": [{"type": "object", "properties": {"ids": ["w2"], "why": "x"}}]}}""", new HashSet<string>(["w2"]))!
            .ShouldHaveSingleItem().Ids.ShouldBe(["w2"]);
    }

    [Test]
    public async Task SettleAsync_OverWhatIsLeft_AsksNothing()
    {
        var structure = BlueJays();
        var model = new MusiqueNotes.NoteCache(new Scripted(_ => throw new InvalidOperationException("no call")), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));
        var verdicts = new List<NameSettling.Verdict>();

        var result = await NameSettling.SettleAsync(structure, model, 0m, verdicts, CancellationToken.None);

        ((string)result["stopped"]!).ShouldStartWith("article round 1");
        verdicts.ShouldBeEmpty();
        structure.Things("Skeeter Newsome").Count.ShouldBe(3);
    }

    private sealed class Scripted(Func<AgentRequest, string> reply) : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentResponse
            {
                Text = reply(request),
                StopReason = AgentStopReason.EndTurn,
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5, Cost = 0.0001m },
            });
    }
}
