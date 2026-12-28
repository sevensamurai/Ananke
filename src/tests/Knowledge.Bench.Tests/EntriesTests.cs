using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

/// <summary>A reading of entries and the two steps of its end of reading, with a scripted model.</summary>
public class EntriesTests
{
    private static readonly (string Id, string Title, string Text) Bulls = ("p1", "Chicago Bulls", "The Chicago Bulls play in the NBA.");

    private static readonly (string Id, string Title, string Text) Northcote = ("p2", "Northcote", "The NBA runs the Northcote market.");

    private static readonly (string Id, string Title, string Text) Dario =
        ("p3", "Dario Mwangi", "Dario Mwangi is a senator of Kenya. Captain Dario was born in 1960.");

    private static readonly (string Id, string Title, string Text)[] Networks =
    [
        ("p4", "Ronnie Dapo", "Ronnie Dapo appeared on CBS."),
        ("p5", "Sony Music", "Sony Music bought the record arm of CBS."),
        ("p6", "New York City", "CBS is headquartered in New York City."),
    ];

    private static ReadEntry Entry(string id, string name, string type, string whatItIs, string quote, int passage = 1, params string[] mayBe) =>
        new(id, passage, name, type, [], whatItIs, quote, mayBe);

    private static ReadRow Row(string who, string what, int passage = 1, string[]? names = null, string place = "", string whenAnchor = "") =>
        new(passage, who, "", "", [], [], what, names ?? [], "", "", whenAnchor, "", place, "", what, []);

    private static string Reply(IEnumerable<ReadEntry> entries, IEnumerable<ReadRow> rows) => new JsonObject
    {
        ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)new JsonObject
        {
            ["id"] = e.Id, ["passage"] = e.Passage.ToString(System.Globalization.CultureInfo.InvariantCulture), ["name"] = e.Name, ["type"] = e.Type,
            ["aliases"] = new JsonArray(), ["what_it_is"] = e.WhatItIs, ["quote"] = e.Quote, ["may_be"] = new JsonArray([.. e.MayBe.Select(m => (JsonNode)m)]),
        })]),
        ["rows"] = new JsonArray([.. rows.Select(r => (JsonNode)new JsonObject
        {
            ["passage"] = r.Passage.ToString(System.Globalization.CultureInfo.InvariantCulture), ["who"] = r.Who, ["what"] = r.What,
            ["names"] = new JsonArray([.. r.Names.Select(n => (JsonNode)n)]), ["when"] = "", ["when_iso"] = "", ["when_anchor"] = r.WhenAnchor,
            ["where"] = "", ["where_place"] = r.WherePlace, ["where_anchor"] = "", ["quote"] = r.Quote,
        })]),
    }.ToJsonString();

    private static List<List<MusiqueNotes.Piece>> OneLane(params (string Id, string Title, string Text)[] paragraphs) =>
        [[.. paragraphs.Select(p => new MusiqueNotes.Piece([p]))]];

    private static List<NoteWho> Named(Notepad notepad, string name) => [.. notepad.Whos.Where(w => w.Name == name).OrderBy(w => w.Id, StringComparer.Ordinal)];

    [Test]
    public async Task ReadAsync_NbaInTwoArticlesWithTwoMeanings_IsTwoEntriesEachWithItsOwnLineAndNoKnownEntryIsShown()
    {
        var notepad = new Notepad();
        var reader = new Scripted(
            _ => Reply([Entry("e1", "Chicago Bulls", "organisation", "a basketball team", "The Chicago Bulls"), Entry("e2", "NBA", "organisation", "the National Basketball Association, a basketball league", "the NBA")],
                [Row("e1", "plays in the NBA", names: ["e2"])]),
            _ => Reply([Entry("e1", "NBA", "organisation", "the Northcote Business Association", "The NBA"), Entry("e2", "Northcote market", "place", "a market in Northcote", "the Northcote market")],
                [Row("e1", "runs the Northcote market", names: ["e2"])]));

        await MusiqueNotes.ReadAsync(notepad, OneLane(Bulls, Northcote), sticky: true, reader, CancellationToken.None, entries: true);

        reader.Requests.Select(r => r.SystemPrompt).ShouldAllBe(p => p == NoteReader.EntriesPrompt);
        reader.Requests[1].Messages[^1].Content.ShouldBe(NoteReader.Passages([Northcote]));
        reader.Requests[1].Messages.Count.ShouldBe(3);
        var nba = Named(notepad, "NBA");
        nba.Select(w => (w.Title, w.Paragraph, w.Quote, w.Notes.Single())).ShouldBe([
            ("Chicago Bulls", "p1", "the NBA", "the National Basketball Association, a basketball league"),
            ("Northcote", "p2", "The NBA", "the Northcote Business Association"),
        ]);
        notepad.Rows[0].NameIds.ShouldBe([nba[0].Id]);
        notepad.Rows[1].WhoId.ShouldBe(nba[1].Id);
    }

    [Test]
    public void AddEntries_ManyEntriesAndAThingOfAnotherArticleInOnePiece_KeepsEveryEntryAndMakesItANewEntryOfThatArticle()
    {
        var notepad = new Notepad();
        var many = Enumerable.Range(1, 40).Select(i => Entry($"e{i}", $"Player {i}", "person", "a player of the Chicago Bulls", $"Player {i}")).ToList();
        many.Add(Entry("e41", "NBA", "organisation", "a basketball league", "the NBA"));
        var rows = many.Take(40).Select(e => Row(e.Id, "plays in the NBA", names: ["e41"])).Append(Row("e41", "runs the Northcote market", passage: 2)).Append(Row("e99", "is no entry")).ToList();

        notepad.AddEntries(many, rows, [Bulls, Northcote]);

        notepad.Whos.Count.ShouldBe(42);
        notepad.Rows.Count.ShouldBe(41);
        notepad.EntriesNotGiven.ShouldBe(1);
        var nba = Named(notepad, "NBA");
        nba.Select(w => (w.Title, w.Paragraph, w.Quote)).ShouldBe([("Chicago Bulls", "p1", "the NBA"), ("Northcote", "p2", "")]);
        notepad.Rows[^1].WhoId.ShouldBe(nba[1].Id);
        notepad.Rows.Take(40).Select(r => r.NameIds.Single()).Distinct().ShouldBe([nba[0].Id]);
    }

    [Test]
    public async Task ClusterArticlesAsync_DarioAndCaptainDarioTheModelCallsOne_BecomeOneAndAnArticleOfOneEntryIsNotAsked()
    {
        var notepad = new Notepad();
        foreach (var p in new[] { Dario, Bulls })
            notepad.AddParagraph(p.Id, p.Title, p.Text);
        notepad.AddEntries([Entry("e1", "Dario Mwangi", "person", "a senator of Kenya", "Dario Mwangi"), Entry("e2", "Kenya", "place", "a country", "Kenya"),
            Entry("e3", "Captain Dario", "person", "a captain born in 1960", "Captain Dario", 1, "e1")],
            [Row("e1", "is a senator of Kenya", names: ["e2"]), Row("e3", "was born in 1960")], [Dario]);
        notepad.AddEntries([Entry("e1", "Chicago Bulls", "organisation", "a basketball team", "The Chicago Bulls")], [Row("e1", "is a team")], [Bulls]);
        var model = new Scripted(_ => """{"groups": [{"ids": ["w1", "w3"]}]}""");

        var result = await MusiqueNotes.ClusterArticlesAsync(notepad, model, CancellationToken.None);

        var asked = model.Requests.ShouldHaveSingleItem();
        asked.SystemPrompt.ShouldBe(MusiqueNotes.ArticlePrompt);
        var shown = asked.Messages.Single().Content!;
        shown.ShouldStartWith("Article: Dario Mwangi\n\nEntries:\nw1 | Dario Mwangi (person) | is: a senator of Kenya | paragraph 1: \"Dario Mwangi\"\n");
        shown.ShouldContain("w3 | Captain Dario (person) | is: a captain born in 1960 | paragraph 1: \"Captain Dario\" | may be: w1\n");
        shown.ShouldContain("r1 | about w1 Dario Mwangi | is a senator of Kenya | names: w2 Kenya");
        notepad.Resolve("w3").ShouldBe("w1");
        notepad.Merges.ShouldBe([new NoteMerge("article", "w1", "w3")]);
        ((int)result["entries_before"]!, (int)result["entries_after"]!, (int)result["articles_asked"]!).ShouldBe((4, 3, 1));
    }

    [Test]
    public async Task ClusterAllAsync_CbsOfThreeArticlesTheModelCallsOne_BecomesOneAndTheTwoNbasStayTwo()
    {
        var notepad = new Notepad();
        notepad.AddEntries([Entry("e1", "NBA", "organisation", "a basketball league", "the NBA")], [Row("e1", "is a league")], [Bulls]);
        notepad.AddEntries([Entry("e1", "NBA", "organisation", "the Northcote Business Association", "The NBA")], [Row("e1", "runs a market")], [Northcote]);
        foreach (var p in Networks)
            notepad.AddEntries([Entry("e1", "CBS", "organisation", $"a network named in {p.Title}", "CBS")], [Row("e1", "is a network")], [p]);
        var model = new Scripted(_ => """{"groups": [{"ids": ["w3", "w4", "w5"]}, {"ids": ["w1", "w9"]}]}""");

        var result = await MusiqueNotes.ClusterAllAsync(notepad, model, CancellationToken.None);

        model.Requests.Count.ShouldBe(2);
        var shown = model.Requests[0].Messages.Single().Content!;
        shown.ShouldContain("w1 | NBA (organisation) | a basketball league | Chicago Bulls\n");
        shown.ShouldContain("w2 | NBA (organisation) | the Northcote Business Association | Northcote");
        shown.ShouldContain("w4 | CBS (organisation) | a network named in Sony Music | Sony Music");
        notepad.Resolve("w4").ShouldBe("w3");
        notepad.Resolve("w5").ShouldBe("w3");
        notepad.Resolve("w2").ShouldBe("w2");
        notepad.Merges.Select(m => m.How).ShouldBe(["all", "all"]);
        ((int)result["passes"]!, (int)result["calls"]!, (int)result["entries_after"]!).ShouldBe((2, 2, 3));
        result["per_pass"]!.AsArray().Select(p => (int)p!["merged"]!).ShouldBe([2, 0]);
        var again = model.Requests[1].Messages.Single().Content!;
        again.ShouldNotContain("w4 |");
        again.Split('\n').Single(l => l.StartsWith("w3 |", StringComparison.Ordinal)).ShouldEndWith("| Ronnie Dapo; New York City; Sony Music");
        again.ShouldContain("w1 | NBA (organisation) | a basketball league | Chicago Bulls\n");
    }

    [Test]
    public async Task ClusterAllAsync_EntriesOfManyArticles_AreListedByNameThenArticle()
    {
        var notepad = new Notepad();
        foreach (var p in Networks)
            notepad.AddEntries([Entry("e1", p.Title, "work", "the article's subject", p.Title), Entry("e2", "CBS", "organisation", "a network", "CBS")], [Row("e1", "is with CBS", names: ["e2"])], [p]);
        var model = new Scripted(_ => """{"groups": []}""");

        await MusiqueNotes.ClusterAllAsync(notepad, model, CancellationToken.None);

        var shown = model.Requests.ShouldHaveSingleItem().Messages.Single().Content!.Split('\n').Skip(1).Select(l => l.Split(" | ")[0]);
        // CBS of New York City, Ronnie Dapo, Sony Music; then the three subjects by name.
        shown.ShouldBe(["w6", "w2", "w4", "w5", "w1", "w3"]);
    }

    [Test]
    public async Task ClusterAllAsync_EachPassReturnsANewGroup_IsAskedFiveTimesAndNoMore()
    {
        var notepad = new Notepad();
        foreach (var p in Networks)
            notepad.AddEntries([Entry("e1", "CBS", "organisation", "a television network", "CBS"), Entry("e2", "CBS Radio", "organisation", "a radio network", "CBS Radio")], [Row("e1", "is a network")], [p]);
        var model = new Scripted(_ => """{"groups": [{"ids": ["w1", "w3"]}]}""", _ => """{"groups": [{"ids": ["w1", "w5"]}]}""",
            _ => """{"groups": [{"ids": ["w2", "w4"]}]}""", _ => """{"groups": [{"ids": ["w2", "w6"]}]}""",
            _ => """{"groups": [{"ids": ["w1", "w2"]}]}""", _ => """{"groups": [{"ids": ["w1", "w2"]}]}""");

        var result = await MusiqueNotes.ClusterAllAsync(notepad, model, CancellationToken.None);

        model.Requests.Count.ShouldBe(5);
        model.Requests.ShouldAllBe(r => r.MaxOutputTokens == MusiqueNotes.AllOutputTokens);
        notepad.Merges.ShouldBe([
            new NoteMerge("all", "w1", "w3"), new NoteMerge("all 2", "w1", "w5"), new NoteMerge("all 3", "w2", "w4"),
            new NoteMerge("all 4", "w2", "w6"), new NoteMerge("all 5", "w1", "w2")]);
        ((int)result["passes"]!, (int)result["merged"]!, (int)result["entries_after"]!).ShouldBe((5, 5, 1));
        result["groups_returned"]!.AsArray().Select(g => (string)g!).ShouldBe([
            "pass 1: w1 CBS (Ronnie Dapo) + w3 CBS (Sony Music)",
            "pass 2: w1 CBS (Ronnie Dapo) + w5 CBS (New York City)",
            "pass 3: w2 CBS Radio (Ronnie Dapo) + w4 CBS Radio (Sony Music)",
            "pass 4: w2 CBS Radio (Ronnie Dapo) + w6 CBS Radio (New York City)",
            "pass 5: w1 CBS (Ronnie Dapo) + w2 CBS Radio (Ronnie Dapo)"]);
        MusiqueNotes.EntryMergesToRead(notepad, 30, "all 2", "all 3", "all 4", "all 5").Count.ShouldBe(4);
    }

    [Test]
    public async Task ClusterAllAsync_EntriesOverTheSize_AreSplitBySizeAndAPassWithNoGroupIsTheLast()
    {
        var notepad = new Notepad();
        foreach (var p in Networks)
            notepad.AddEntries([Entry("e1", "CBS", "organisation", "a television network", "CBS"), Entry("e2", "CBS", "organisation", "a television network", "CBS")], [Row("e1", "is a network")], [p]);
        var model = new Scripted(_ => """{"groups": []}""");

        var result = await MusiqueNotes.ClusterAllAsync(notepad, model, CancellationToken.None, tokens: 40);

        ((int)result["passes"]!, (int)result["calls"]!, (bool)result["per_pass"]![0]!["split_by_size"]!).ShouldBe((1, 3, true));
        model.Requests.Select(r => r.Messages.Single().Content!.Split('\n').Count(l => l.StartsWith('w'))).ShouldBe([2, 2, 2]);
        notepad.Merges.ShouldBeEmpty();
        MusiqueNotes.Entries(notepad).ShouldBe(6);
    }

    [Test]
    public void LinksJoined_PerQuestionFigures_AreSummedAndAQuestionWithNoneBeforeCountsNone()
    {
        JsonNode?[] perQuestion =
        [
            new JsonObject { ["id"] = "q1", ["links"] = 2, ["joined_before"] = 1, ["joined_after"] = 2 },
            new JsonObject { ["id"] = "q2", ["links"] = 3, ["joined_before"] = null, ["joined_after"] = 1 },
        ];

        var joined = MusiqueNotes.LinksJoined(perQuestion);

        ((int)joined["questions"]!, (int)joined["links"]!, (int)joined["joined_before"]!, (int)joined["joined_after"]!).ShouldBe((2, 5, 1, 3));
    }

    [Test]
    public void Relevance_AnEntryAfterClustering_IsCountedByTheArticlesAndRowsNamingIt()
    {
        var notepad = new Notepad();
        foreach (var p in Networks)
            notepad.AddEntries([Entry("e1", p.Title, "work", "the article's subject", p.Title), Entry("e2", "CBS", "organisation", "a network", "CBS")], [Row("e1", "is with CBS", names: ["e2"])], [p]);
        notepad.Settle([["w2", "w4", "w6"]], "all");

        var relevance = MusiqueNotes.Relevance(notepad);

        relevance[0].ShouldSatisfyAllConditions(r => r.Who.Id.ShouldBe("w2"), r => r.Articles.ShouldBe(3), r => r.Rows.ShouldBe(3));
        relevance.Skip(1).ShouldAllBe(r => r.Articles == 1);
    }

    /// <summary>Replies to each request in turn by the next of <paramref name="replies"/>, the last again past them; keeps the requests.</summary>
    private sealed class Scripted(params Func<AgentRequest, string>[] replies) : IAgentModel
    {
        private readonly Lock _gate = new();

        public List<AgentRequest> Requests { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Func<AgentRequest, string> reply;
            lock (_gate)
            {
                reply = replies[Math.Min(Requests.Count, replies.Length - 1)];
                Requests.Add(request);
            }
            return Task.FromResult(new AgentResponse { Text = reply(request), StopReason = AgentStopReason.EndTurn });
        }
    }

    [Test]
    public void SameGroups_IdsWrittenWithoutTheirLetter_AreTheShownIdsTheyNumber()
    {
        var groups = MusiqueNotes.SameGroups("""{"groups": [{"ids": ["3944", "w12"]}, {"ids": ["7", "8"]}]}""", new HashSet<string> { "w3944", "w12", "w7" });

        groups.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(["w3944", "w12"]);
    }
}
