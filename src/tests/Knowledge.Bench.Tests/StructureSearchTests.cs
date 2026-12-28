using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class StructureSearchTests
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

    private static NoteRow Row(string id, string title, NoteWho who, string what, IReadOnlyList<NoteWho>? names = null, NoteWho? place = null, string iso = "") => new()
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
    };

    // The Blue Jays' article names its 1953 manager; his own article, a thing kept apart under his name, names his teams.
    private static NameStructure BlueJays()
    {
        var jays = Entry("w1", "Schenectady Blue Jays", "organisation", "Schenectady Blue Jays", "minor league club");
        var manager = Entry("w2", "Skeeter Newsome", "person", "Schenectady Blue Jays", "manager in 1953");
        var reading = Entry("w3", "Reading", "organisation", "Schenectady Blue Jays", "opponent in 1953");
        var league = Entry("w4", "Eastern League", "organisation", "Schenectady Blue Jays");
        var city = Entry("w5", "Schenectady, New York", "place", "Schenectady Blue Jays");
        var newsome = Entry("w6", "Skeeter Newsome", "person", "Skeeter Newsome", "baseball player", "Lamar Ashby Newsome");
        var athletics = Entry("w7", "Philadelphia Athletics", "organisation", "Skeeter Newsome");
        var redSox = Entry("w8", "Boston Red Sox", "organisation", "Skeeter Newsome");
        var tigers = Entry("w9", "Detroit Tigers", "organisation", "Skeeter Newsome");
        return NameStructure.Build([jays, manager, reading, league, city, newsome, athletics, redSox, tigers],
        [
            Row("r1", "Schenectady Blue Jays", jays, "1953 record 86-65, managed by Skeeter Newsome, lost to Reading", [manager, reading, league], iso: "1953"),
            Row("r2", "Schenectady Blue Jays", jays, "attendance of 81,912", iso: "1952"),
            Row("r3", "Schenectady Blue Jays", jays, "played in Schenectady", place: city, iso: "1946/1957"),
            Row("r4", "Skeeter Newsome", newsome, "played for the Philadelphia Athletics", [athletics], iso: "1935/1939"),
            Row("r5", "Skeeter Newsome", newsome, "played for the Boston Red Sox", [redSox], iso: "1941/1945"),
            Row("r6", "Skeeter Newsome", newsome, "managed in the Detroit Tigers' system", [tigers]),
            Row("r7", "Schenectady Blue Jays", jays, "won the Eastern League pennant", [league], city, "1950"),
        ]);
    }

    private static StructureSearch.QuestionRow QRow(int n, string who, string what, string[] names, string when = "", string where = "") => new(n, who, what, names, when, where);

    [Test]
    public void Candidates_ANameAsWritten_TheThingsUnderIt()
    {
        var structure = BlueJays();

        Entered(structure, "schenectady blue jays").ShouldBe("name: w1");
        Entered(structure, "Skeeter Newsome").ShouldBe("name: w2 w6");
    }

    [Test]
    public void Candidates_NoSuchName_TheNamesHoldingAllItsWordsOrNone()
    {
        var structure = BlueJays();

        Entered(structure, "Blue Jays").ShouldBe("words: w1");
        Entered(structure, "Newsome").ShouldBe("words: w2 w6");
        Entered(structure, "Toronto Blue Jays").ShouldBe("none: ");
        Entered(structure, "--").ShouldBe("none: ");
    }

    private static string Entered(NameStructure structure, string name) =>
        StructureSearch.Candidates(structure, name) is var (how, things) ? $"{how}: {string.Join(' ', things)}" : "";

    [Test]
    public void Pick_TheRowWithTheMostKnownSidesFirst_ThenTheFewestFacts()
    {
        var structure = BlueJays();
        StructureSearch.QuestionRow[] rows =
        [
            QRow(1, "?1", "played for", ["?2"]),
            QRow(2, "?1", "manager of", ["Schenectady Blue Jays"], "1953"),
            QRow(3, "?3", "league of", ["Schenectady Blue Jays"]),
        ];
        var fills = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        IReadOnlyList<string>? Known(string side) => side == "Schenectady Blue Jays" ? ["w1"] : fills.GetValueOrDefault(side);

        var first = StructureSearch.Pick(structure, rows, Known, new HashSet<int>())!;
        first.Row.N.ShouldBe(2);
        (first.Blank, first.Anchor, first.Known, first.Date).ShouldBe(("?1", "w1", 2, "1953"));

        fills["?1"] = ["w6"];
        var next = StructureSearch.Pick(structure, rows, Known, new HashSet<int> { 2 })!;
        next.Row.N.ShouldBe(1);
        (next.Blank, next.Anchor, next.Known).ShouldBe(("?2", "w6", 1));

        fills.Remove("?1");
        StructureSearch.Pick(structure, rows, Known, new HashSet<int> { 2, 3 }).ShouldBeNull();
    }

    [Test]
    public void Pick_ARowWithAPlaceAndASecondThing_TheAnchorHasTheFewestFacts()
    {
        var structure = BlueJays();
        StructureSearch.QuestionRow[] rows = [QRow(1, "?1", "won", ["Eastern League", "Schenectady Blue Jays"], "1950", "Schenectady, New York")];
        var known = new Dictionary<string, string> { ["Eastern League"] = "w4", ["Schenectady Blue Jays"] = "w1", ["Schenectady, New York"] = "w5" };

        var pick = StructureSearch.Pick(structure, rows, s => known.TryGetValue(s, out var t) ? [t] : null, new HashSet<int>())!;

        (pick.Anchor, pick.Place, pick.Known).ShouldBe(("w4", "w5", 4));
        pick.Others.ShouldBe(["w1"]);
    }

    [Test]
    public void Build_NarrowedByADate_FactsOnItOrSpanningIt()
    {
        var structure = BlueJays();

        var view = StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(Date: "1953"), "", [], new StructureSearch.LookUps());

        (view.FactsAll, view.FactsKept).ShouldBe((4, 2));
        view.Lines.SelectMany(l => l.Facts).Distinct().ShouldBe(["r1", "r3"], ignoreOrder: true);
        view.Lines.Select(l => l.Thing).ShouldBe(["w5", "w2", "w3", "w4"], ignoreOrder: true);
        StructureSearch.OnDate(structure.Find("r3"), "1958").ShouldBeFalse();
        StructureSearch.OnDate(structure.Find("r1"), "1953-06-05").ShouldBeTrue();
        StructureSearch.OnDate(structure.Find("r2"), "1953").ShouldBeFalse();
    }

    [Test]
    public void Build_NarrowedByAPlaceOrASecondThing_FactsHangingFromIt()
    {
        var structure = BlueJays();
        var lookUps = new StructureSearch.LookUps();

        var byPlace = StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(Place: "w5"), "", [], lookUps);
        var bySecond = StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(Second: "w4"), "", [], lookUps);

        byPlace.Lines.SelectMany(l => l.Facts).Distinct().ShouldBe(["r3", "r7"], ignoreOrder: true);
        bySecond.Lines.SelectMany(l => l.Facts).Distinct().ShouldBe(["r1", "r7"], ignoreOrder: true);
        StructureSearch.Render(structure, bySecond).ShouldContain("narrowed by facts shared with w4 Eastern League: 4 facts, 2 kept");
    }

    [Test]
    public void Build_NoNarrowing_FactsFirstThenNeighboursReachedTheWantedTypeAndTheMostLookedUp()
    {
        var structure = BlueJays();
        var lookUps = new StructureSearch.LookUps();

        var plain = StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(), "", [], lookUps);
        (plain.Lines[0].Group, plain.Lines[0].Decade, plain.Lines[0].Thing, plain.Lines[0].Text).ShouldBe(("facts", "1950s", (string?)null, "r2 [1952] Schenectady Blue Jays: attendance of 81,912"));
        plain.Lines[0].Facts.ShouldBe(["r2"]);
        plain.Lines.Skip(1).Select(l => l.Thing).ShouldBe(["w4", "w5", "w2", "w3"]);

        StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(), "person", [], lookUps).Lines[1].Thing.ShouldBe("w2");
        lookUps.Up("w3");
        StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(), "", [], lookUps).Lines[1].Thing.ShouldBe("w3");
        structure.Merge("w2", "w6", "test");
        StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(), "person", ["w7"], lookUps).Lines[1].Thing.ShouldBe("w2");
    }

    [Test]
    public void Card_AThingWithAnotherUnderItsName_ShowsItKeptApartWithItsReason()
    {
        var structure = BlueJays();
        structure.AddReason("w6", "Skeeter Newsome", "the player of the 1930s and 1940s", "q1");

        var card = StructureSearch.Card(structure, "w2");

        card.ShouldContain("w2 | names: Skeeter Newsome | type: person | articles: Schenectady Blue Jays | years 1953 | 1 facts");
        card.ShouldContain("kept apart under the same name: w6 Skeeter Newsome; Lamar Ashby Newsome (person) | Skeeter Newsome | is: baseball player | why: the player of the 1930s and 1940s");
        StructureSearch.Build(structure, "w2", new StructureSearch.Narrowing(), "", [], new StructureSearch.LookUps()).Shown.ShouldContain("w6");
    }

    // A show with 230 people of two decades and 10 works: more than a view shows.
    private static NameStructure Friends()
    {
        var friends = Entry("w1", "Friends", "work", "Friends");
        var entries = new List<NoteWho> { friends };
        var rows = new List<NoteRow>();
        for (var i = 0; i < 240; i++)
        {
            var who = Entry($"w{i + 2}", $"Name {i}", i < 230 ? "person" : "work", "Friends");
            entries.Add(who);
            rows.Add(Row($"r{i + 1}", "Friends", friends, $"with {who.Name}", [who], iso: i % 2 == 0 ? "1994" : "2004"));
        }
        return NameStructure.Build(entries, rows);
    }

    [Test]
    public void Render_ALongView_AnIndexByTypeThenByDecadeAndNothingCut()
    {
        var structure = Friends();
        var view = StructureSearch.Build(structure, "w1", new StructureSearch.Narrowing(), "", [], new StructureSearch.LookUps());

        view.Lines.Count.ShouldBe(240);
        var index = StructureSearch.Render(structure, view);
        index.ShouldContain("Lines: 240 lines, more than 200, shown as an index by type: open one group, its name as written between the quotes.");
        index.ShouldContain("open \"person\" (230): Name 0; Name 1; Name 2; Name 3; Name 4; ...");
        index.ShouldContain("open \"work\" (10): ");

        var people = StructureSearch.Render(structure, view, "person");
        people.ShouldContain("Group person: 230 lines, more than 200, shown as an index by decade:");
        people.ShouldContain("open \"person | 1990s\" (115)");
        people.ShouldContain("open \"person | 2000s\" (115)");

        var nineties = StructureSearch.Render(structure, view, "person | 1990s");
        nineties.ShouldContain("Group person | 1990s (115):");
        nineties.ShouldContain("w2 Name 0 (person) · 1 fact: r1 [1994] Friends: with Name 0");

        nineties.ShouldContain("Its other groups: 10 lines, shown as an index by type: open one group, its name as written between the quotes.\nopen \"work\" (10): ");
        StructureSearch.Render(structure, view, "work").ShouldContain("Group work (10):");
        StructureSearch.Render(structure, view, "work").ShouldContain("open \"person\" (230)");
        StructureSearch.Render(structure, view, "w2").ShouldContain("Opened w2: the 1 facts it shares with w1");
        StructureSearch.Opens(view, "person | 2000s").ShouldBeTrue();
        StructureSearch.Opens(view, "place").ShouldBeFalse();
    }

    [Test]
    public void Ways_InOrder_TheViewKeptApartUnderTheNameWithoutNarrowingAndTheOtherSide()
    {
        var structure = BlueJays();
        var pick = new StructureSearch.Picked(QRow(1, "?1", "of", ["Skeeter Newsome", "Schenectady Blue Jays"], "1953", "Schenectady, New York"), "?1", "w2", 4, ["w1"], "1953", "w5");

        var ways = StructureSearch.Ways(structure, pick, new StructureSearch.LookUps());

        ways.ShouldBe(
        [
            new("first", "w2", new StructureSearch.Narrowing("1953", "w5", "w1")),
            new("same name, kept apart", "w6", new StructureSearch.Narrowing("1953", "w5", "w1")),
            new("without date, place or second thing", "w2", new StructureSearch.Narrowing()),
            new("other side", "w1", new StructureSearch.Narrowing("1953", "w5")),
            new("other side, without date or place", "w1", new StructureSearch.Narrowing()),
        ]);
        StructureSearch.Ways(structure, pick with { Date = "", Place = "", Others = [] }, new StructureSearch.LookUps())
            .Select(w => w.Kind).ShouldBe(["first", "same name, kept apart"]);
    }

    [Test]
    public void LookUps_EnteredOrChosen_CountedAndListedMostFirst()
    {
        var lookUps = new StructureSearch.LookUps();

        lookUps.Up("w9");
        lookUps.Up("w2");
        lookUps.Up("w9");

        (lookUps.Of("w9"), lookUps.Of("w2"), lookUps.Of("w1")).ShouldBe((2, 1, 0));
        lookUps.All.Select(c => c.Key).ShouldBe(["w9", "w2"]);
    }

    [Test]
    public void ParseReading_ARowsReply_BlanksRowsAndEveryNameWritten()
    {
        var reading = StructureSearch.ParseReading("""
            Here: {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "person", "several": false}, {"id": "x", "type": "", "several": true}],
            "rows": [{"who": "?1", "what": "manager of", "names": ["Schenectady Blue Jays"], "when": "1953", "where": ""},
                     {"who": "?1", "what": "played for", "names": ["?2"], "when": "", "where": "Major League Baseball"}]}
            """)!;

        reading.Names.ShouldBe(["Schenectady Blue Jays", "Major League Baseball"]);
        reading.Blanks.ShouldBe([new StructureSearch.Blank("?1", "person", false)]);
        reading.BlankOf("?2").ShouldBe(new StructureSearch.Blank("?2", "", false));
        reading.Rows[1].ToString().ShouldBe("2 ?1 | played for | ?2 | where Major League Baseball");
        StructureSearch.ParseReading("no rows").ShouldBeNull();
    }

    [Test]
    public void ParseReading_ANameWrittenTwice_NamedOnce()
    {
        var reading = StructureSearch.ParseReading("""
            {"names": ["Schenectady Blue Jays", "Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "person", "several": false}],
             "rows": [{"who": "?1", "what": "manager of", "names": ["Schenectady Blue Jays"], "when": "1953", "where": ""}]}
            """)!;

        reading.Names.ShouldBe(["Schenectady Blue Jays"]);
    }

    [Test]
    public void ParseView_EachAction_AndAnyOtherReadAsNotHere()
    {
        StructureSearch.ParseView("""{"action": "fill", "things": ["w2"], "value": "", "facts": ["r1"], "open": "", "why": "managed"}""")
            .ShouldBe(new StructureSearch.ViewReply("fill", ["w2"], "", ["r1"], "", "managed"), new ViewReplyComparer());
        StructureSearch.ParseView("""{"action": "open", "open": "person | 1990s"}""").Open.ShouldBe("person | 1990s");
        StructureSearch.ParseView("""{"action": "guess"}""").Action.ShouldBe("not_here");
        StructureSearch.ParseView("not json").Action.ShouldBe("not_here");
    }

    [Test]
    public void Json_ASchemaWrittenBackOrTheAnswerInsideIt_TheObjectHoldingTheAnswer()
    {
        const string schema = """{"type":"object","properties":{"answer":{"type":"string"},"rests_on":{"type":"string"}}}""";

        StructureSearch.Json(schema + "\n\n" + """{"answer": "The Mock Election {1827}", "rests_on": "r88"}""", "answer")!["answer"]!.ToString().ShouldBe("The Mock Election {1827}");
        StructureSearch.Json("""{"type":"object","properties":{"answer":"Martin","rests_on":"r1"}}""", "answer")!["answer"]!.ToString().ShouldBe("Martin");
        StructureSearch.Json(schema, "answer").ShouldBeNull();
        StructureSearch.Json("""{"answer": "a \"quoted\" } brace"}""", "answer")!["answer"]!.ToString().ShouldBe("a \"quoted\" } brace");
    }

    private sealed class ViewReplyComparer : IEqualityComparer<StructureSearch.ViewReply>
    {
        public bool Equals(StructureSearch.ViewReply? x, StructureSearch.ViewReply? y) =>
            x is not null && y is not null && x.Action == y.Action && x.Things.SequenceEqual(y.Things) && x.Value == y.Value && x.Facts.SequenceEqual(y.Facts) && x.Open == y.Open && x.Why == y.Why;

        public int GetHashCode(StructureSearch.ViewReply obj) => obj.Action.GetHashCode(StringComparison.Ordinal);
    }

    private const string Rows = """
        {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "person", "several": false}, {"id": "?2", "type": "organisation", "several": true}],
         "rows": [{"who": "?1", "what": "manager of", "names": ["Schenectady Blue Jays"], "when": "1953", "where": ""},
                  {"who": "?1", "what": "played for", "names": ["?2"], "when": "", "where": ""}]}
        """;

    [Test]
    public async Task SearchAsync_AThingKeptApartHoldsTheBlank_TheSidewaysStepFillsIt()
    {
        var structure = BlueJays();
        var lookUps = new StructureSearch.LookUps();
        var model = new MusiqueNotes.NoteCache(new Scripted(request => request.SystemPrompt switch
        {
            StructureSearch.ReadPrompt => Rows,
            StructureSearch.ViewPrompt when request.Messages[0].Content!.Contains("Fill ?1", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w2"], "facts": ["r1"], "why": "managed in 1953"}""",
            StructureSearch.ViewPrompt when request.Messages[0].Content!.Contains("View of w6", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w7", "w8", "w99"], "facts": ["r4", "r5"], "why": "played for"}""",
            StructureSearch.ViewPrompt => """{"action": "not_here", "why": "only the 1953 season"}""",
            _ => """{"answer": "Philadelphia Athletics, Boston Red Sox", "rests_on": "r4, r5"}""",
        }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));
        var caller = new StructureSearch.Caller(model, 1m);

        var searched = await StructureSearch.SearchAsync(structure, "The manager of the Schenectady Blue Jays in 1953 played for which teams?", caller, lookUps,
            new Dictionary<string, string>(), CancellationToken.None);

        searched.Answer.ShouldBe("Philadelphia Athletics, Boston Red Sox");
        searched.Stopped.ShouldBeNull();
        searched.Calls.Select(c => c.Kind).ShouldBe(["read question", "read view", "read view", "read view", "answer"]);
        var branch = searched.Branches.ShouldHaveSingleItem();
        branch.Fills["?1"].Things.ShouldBe(["w2"]);
        branch.Fills["?2"].Things.ShouldBe(["w7", "w8"]);
        searched.FactsUsed.ShouldBe(["r1", "r4", "r5"]);
        searched.Record.ShouldContain("-- 4 view, same name, kept apart:\nView of w6 Skeeter Newsome: 3 facts");
        (lookUps.Of("w1"), lookUps.Of("w2"), lookUps.Of("w7"), lookUps.Of("w6")).ShouldBe((1, 1, 1, 0));
        searched.Calls[^1].Message.ShouldContain("r4 | Skeeter Newsome | Skeeter Newsome: played for the Philadelphia Athletics | when 1935/1939");
    }

    [Test]
    public async Task SearchAsync_ABlankOfSeveralThingsAStepNeeds_ABranchEach()
    {
        var structure = BlueJays();
        var model = new MusiqueNotes.NoteCache(new Scripted(request => request.SystemPrompt switch
        {
            StructureSearch.ReadPrompt => """
                {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "organisation", "several": true}, {"id": "?2", "type": "value", "several": false}],
                 "rows": [{"who": "Schenectady Blue Jays", "what": "played against", "names": ["?1"], "when": "1953", "where": ""},
                          {"who": "?1", "what": "is in", "names": ["?2"], "when": "", "where": ""}]}
                """,
            StructureSearch.ViewPrompt when request.Messages[0].Content!.Contains("Fill ?1", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w3", "w4"], "facts": ["r1"]}""",
            StructureSearch.ViewPrompt => """{"action": "not_here"}""",
            _ => """{"answer": "not in the notes", "rests_on": ""}""",
        }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

        var searched = await StructureSearch.SearchAsync(structure, "Where were the 1953 opponents?", new StructureSearch.Caller(model, 1m), new StructureSearch.LookUps(),
            new Dictionary<string, string>(), CancellationToken.None);

        searched.Branches.Select(b => (b.Id, b.From)).ShouldBe([(1, ""), (2, "?1 = w4")]);
        searched.Branches.Select(b => b.Fills["?1"].Things.Single()).ShouldBe(["w3", "w4"]);
        searched.Branches.ShouldAllBe(b => b.NotFilled.ContainsKey(2));
        searched.Calls[^1].Message.ShouldContain("not filled: row 2 ?1 | is in | ?2: no way in filled ?2");
    }

    [Test]
    public async Task SearchAsync_ARowWithTwoBlanks_BothFilled()
    {
        var structure = BlueJays();
        var model = new MusiqueNotes.NoteCache(new Scripted(request => request.SystemPrompt switch
        {
            StructureSearch.ReadPrompt => """
                {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "person", "several": false}, {"id": "?2", "type": "organisation", "several": false}],
                 "rows": [{"who": "Schenectady Blue Jays", "what": "managed by, lost to", "names": ["?1", "?2"], "when": "1953", "where": ""}]}
                """,
            StructureSearch.ViewPrompt when request.Messages[0].Content!.Contains("Fill ?1", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w2"], "facts": ["r1"]}""",
            StructureSearch.ViewPrompt when request.Messages[0].Content!.Contains("Fill ?2", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w3"], "facts": ["r1"]}""",
            _ => """{"answer": "Skeeter Newsome; Reading", "rests_on": "r1"}""",
        }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

        var searched = await StructureSearch.SearchAsync(structure, "Who managed the 1953 Blue Jays, and who beat them?", new StructureSearch.Caller(model, 1m),
            new StructureSearch.LookUps(), new Dictionary<string, string>(), CancellationToken.None);

        var branch = searched.Branches.ShouldHaveSingleItem();
        (branch.Fills["?1"].Things.Single(), branch.Fills["?2"].Things.Single()).ShouldBe(("w2", "w3"));
        branch.Closed.ShouldBe([1]);
    }

    // The reader fills ?1 by name; told so, it gives the ids when secondIds, else the names again.
    private static async Task<(StructureSearch.Searched Searched, List<string> Messages)> SearchedWithNames(bool secondIds)
    {
        var messages = new List<string>();
        var model = new MusiqueNotes.NoteCache(new Scripted(request =>
        {
            var message = request.Messages[0].Content!;
            messages.Add(message);
            return request.SystemPrompt switch
            {
                StructureSearch.ReadPrompt => Rows,
                StructureSearch.ViewPrompt when message.Contains("Fill ?1", StringComparison.Ordinal) && message.Contains("View of w1", StringComparison.Ordinal) =>
                    message.Contains("Your fill gave", StringComparison.Ordinal) && secondIds
                        ? """{"action": "fill", "things": ["w2"], "facts": ["r1"], "why": "managed in 1953"}"""
                        : """{"action": "fill", "things": ["Skeeter Newsome"], "facts": ["r1"], "why": "managed in 1953"}""",
                StructureSearch.ViewPrompt when message.Contains("View of w6", StringComparison.Ordinal) =>
                    """{"action": "fill", "things": ["w7", "w8"], "facts": ["r4", "r5"], "why": "played for"}""",
                StructureSearch.ViewPrompt => """{"action": "not_here", "why": "not here"}""",
                _ => """{"answer": "Philadelphia Athletics, Boston Red Sox", "rests_on": "r4, r5"}""",
            };
        }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));
        var searched = await StructureSearch.SearchAsync(BlueJays(), "The manager of the Schenectady Blue Jays in 1953 played for which teams?",
            new StructureSearch.Caller(model, 1m), new StructureSearch.LookUps(), new Dictionary<string, string>(), CancellationToken.None).ConfigureAwait(false);
        return (searched, messages);
    }

    [Test]
    public async Task SearchAsync_AFillWithThingsThatAreNoIdsOfTheView_AskedOnceMoreToldSo()
    {
        var (searched, messages) = await SearchedWithNames(secondIds: true);

        searched.Calls.Select(c => c.Kind).Take(3).ShouldBe(["read question", "read view", "read view again"]);
        messages[2].ShouldStartWith(messages[1]);
        messages[2].ShouldContain("Your fill gave \"Skeeter Newsome\": none of them is the id of a thing of this view.");
        searched.Record.ShouldContain("   a fill with things that are no ids of the view: asked once more\n-- 5 read again: ");
        var branch = searched.Branches.ShouldHaveSingleItem();
        branch.Fills["?1"].Things.ShouldBe(["w2"]);
        branch.Fills["?2"].Things.ShouldBe(["w7", "w8"]);
        searched.Answer.ShouldBe("Philadelphia Athletics, Boston Red Sox");
    }

    [Test]
    public async Task SearchAsync_AFillWithNoIdsTwice_ReadAsNotHere()
    {
        var (searched, _) = await SearchedWithNames(secondIds: false);

        // The first view's two replies, then the next way in (the view without its date) asks again in the same way.
        searched.Calls.Select(c => c.Kind).Take(5).ShouldBe(["read question", "read view", "read view again", "read view", "read view again"]);
        searched.Record.ShouldContain("-- 5 read again: {\"action\": \"fill\", \"things\": [\"Skeeter Newsome\"]");
        searched.Record.ShouldContain("   a fill with no thing of the view and no value: read as not here\n");
        searched.Branches.ShouldAllBe(b => !b.Fills.ContainsKey("?1"));
    }

    [Test]
    public async Task SearchAsync_NothingLeftToSpend_StoppedBeforeAnyCall()
    {
        var model = new MusiqueNotes.NoteCache(new Scripted(_ => throw new InvalidOperationException("no call")), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

        var searched = await StructureSearch.SearchAsync(BlueJays(), "Who managed the Blue Jays?", new StructureSearch.Caller(model, 0m), new StructureSearch.LookUps(),
            new Dictionary<string, string>(), CancellationToken.None);

        searched.Stopped.ShouldNotBeNull().ShouldStartWith("a read question call is estimated at");
        searched.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task SearchAsync_AReadingWithNoRows_NoAnswerAndNotStopped()
    {
        var model = new MusiqueNotes.NoteCache(new Scripted(_ => """{"rows": []}"""), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

        var searched = await StructureSearch.SearchAsync(BlueJays(), "Who managed the Blue Jays?", new StructureSearch.Caller(model, 1m), new StructureSearch.LookUps(),
            new Dictionary<string, string>(), CancellationToken.None);

        (searched.Reading, searched.Stopped, searched.Answer).ShouldBe(((StructureSearch.Reading?)null, (string?)null, ""));
        searched.Calls.ShouldHaveSingleItem().Kind.ShouldBe("read question");
    }

    [Test]
    public void ReadingFailed_ARowWithNoBlankOfItsOwnAndANameThatEntersNothing_EachNamed()
    {
        var reading = new StructureSearch.Reading(["Schenectady Blue Jays", "WTA singles ranking", "Reading"], [new("?1", "person", true)],
        [
            QRow(1, "Schenectady Blue Jays", "fifth season", []),
            QRow(2, "?1", "manager of", ["Schenectady Blue Jays"]),
            QRow(3, "?1", "appeared in music video", []),
            QRow(4, "?1", "ranked in", ["WTA singles ranking"]),
        ]);
        StructureSearch.Entry[] entries =
        [
            new("Schenectady Blue Jays", "name", ["w1"], "w1", ""),
            new("WTA singles ranking", "none", [], null, ""),
            new("Reading", "words", ["w3", "w9"], null, "neither is the city"),
        ];

        StructureSearch.ReadingFailed(reading, entries).ShouldBe(
        [
            "row 1 Schenectady Blue Jays | fifth season has no blank: the search has nothing to fill on it",
            "row 3 ?1 | appeared in music video has no blank of its own: ?1 is found by an earlier row, so the search has nothing to fill on it",
            "row 4 ?1 | ranked in | WTA singles ranking has no blank of its own: ?1 is found by an earlier row, so the search has nothing to fill on it",
            "the name \"WTA singles ranking\" enters nothing: no name in the notes is it or holds all its words",
            "the name \"Reading\" enters nothing: of the 2 things under names holding all its words, none is the thing the question names",
        ]);
    }

    [Test]
    public void ReadingFailed_ARowWrittenBeforeTheRowThatFindsItsBlank_TakenInTheOrderTheSearchReachesThem()
    {
        // Row 1 has no known side: the search reaches it only once row 2 has found ?2, so ?2 is row 2's own and ?1 row 1's.
        var reading = new StructureSearch.Reading(["Blue Rooms", "guitar"], [new("?1", "person", false), new("?2", "group", false)],
        [
            QRow(1, "?1", "founded", ["?2"]),
            QRow(2, "Blue Rooms", "album recorded by", ["?2"]),
            QRow(3, "?1", "played", ["guitar"]),
        ]);
        StructureSearch.Entry[] entries = [new("Blue Rooms", "name", ["w1"], "w1", ""), new("guitar", "name", ["w2"], "w2", "")];

        StructureSearch.ReadingFailed(reading, entries).ShouldBe(
            ["row 3 ?1 | played | guitar has no blank of its own: ?1 is found by an earlier row, so the search has nothing to fill on it"]);
    }

    [Test]
    public void SearchFailed_ARowNoBranchFilled_ItsWayInOrNotSearched_AndARowOneBranchFilledIsNot()
    {
        var reading = new StructureSearch.Reading(["Friends"], [new("?1", "person", true), new("?2", "work", true), new("?3", "value", false)],
        [
            QRow(1, "?1", "main cast member of", ["Friends"]),
            QRow(2, "?1", "appeared in music video", ["?2"]),
            QRow(3, "?3", "year of", ["?4"]),
        ]);
        var one = new StructureSearch.Branch(1, "");
        one.Fills["?1"] = new("?1", ["w2"], "", ["r1"], "", 1);
        one.NotFilled[2] = "row 2 ?1 | appeared in music video | ?2: no way in filled ?2, from the views of w2 Lisa Kudrow";
        var two = new StructureSearch.Branch(2, "?1 = w3");
        two.Fills["?1"] = new("?1", ["w3"], "", ["r1"], "", 1);
        two.Fills["?2"] = new("?2", ["w8"], "", ["r4"], "", 2);

        StructureSearch.SearchFailed(reading, [one, two]).ShouldBe(["row 3 ?3 | year of | ?4: not searched, no known thing to start from"]);
        StructureSearch.SearchFailed(reading, [one]).ShouldBe(
        [
            "row 2 ?1 | appeared in music video | ?2: no way in filled ?2, from the views of w2 Lisa Kudrow",
            "row 3 ?3 | year of | ?4: not searched, no known thing to start from",
        ]);
    }

    // The reader answers with the first rows, and with Rows when it is told what failed.
    private static MusiqueNotes.NoteCache ReadAgain(string first, List<string> messages) => new(new Scripted(request =>
    {
        var message = request.Messages[0].Content!;
        messages.Add(message);
        return request.SystemPrompt switch
        {
            StructureSearch.ReadPrompt => message.Contains("What failed:", StringComparison.Ordinal) ? Rows : first,
            StructureSearch.ViewPrompt when message.Contains("Fill ?1", StringComparison.Ordinal) && message.Contains("View of w1", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w2"], "facts": ["r1"], "why": "managed in 1953"}""",
            StructureSearch.ViewPrompt when message.Contains("View of w6", StringComparison.Ordinal) =>
                """{"action": "fill", "things": ["w7", "w8"], "facts": ["r4", "r5"], "why": "played for"}""",
            StructureSearch.ViewPrompt => """{"action": "not_here", "why": "not here"}""",
            _ => """{"answer": "Philadelphia Athletics, Boston Red Sox", "rests_on": "r4, r5"}""",
        };
    }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

    private static Task<StructureSearch.Searched> SearchedAfter(string first, List<string> messages) =>
        StructureSearch.SearchAsync(BlueJays(), "The manager of the Schenectady Blue Jays in 1953 played for which teams?",
            new StructureSearch.Caller(ReadAgain(first, messages), 1m), new StructureSearch.LookUps(), new Dictionary<string, string>(), CancellationToken.None);

    private static void SearchedAgainFromRows(StructureSearch.Searched searched)
    {
        searched.Reading!.Rows.Select(r => r.ToString()).ShouldBe(["1 ?1 | manager of | Schenectady Blue Jays | when 1953", "2 ?1 | played for | ?2"]);
        var branch = searched.Branches.ShouldHaveSingleItem();
        branch.Fills["?2"].Things.ShouldBe(["w7", "w8"]);
        searched.Answer.ShouldBe("Philadelphia Athletics, Boston Red Sox");
        searched.Calls.Count(c => c.Kind is "read question" or "read again").ShouldBe(2);
    }

    [Test]
    public async Task SearchAsync_ARowWithNoBlank_ReadAgainBeforeAnyViewAndSearchedFromTheNewRows()
    {
        var messages = new List<string>();

        var searched = await SearchedAfter("""
            {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?1", "type": "organisation", "several": true}],
             "rows": [{"who": "Schenectady Blue Jays", "what": "manager in 1953 played for teams", "names": [], "when": "1953", "where": ""}]}
            """, messages);

        searched.Calls.Select(c => c.Kind).Take(2).ShouldBe(["read question", "read again"]);
        searched.Failed.ShouldBe(["row 1 Schenectady Blue Jays | manager in 1953 played for teams | when 1953 has no blank: the search has nothing to fill on it"]);
        searched.FirstReading!.Rows.ShouldHaveSingleItem();
        messages[1].ShouldContain("It was read into these rows, and a search of the notes could not go through them:\n1 Schenectady Blue Jays | manager in 1953 played for teams | when 1953\n");
        messages[1].ShouldContain("What failed:\n- row 1 Schenectady Blue Jays");
        SearchedAgainFromRows(searched);
    }

    [Test]
    public async Task SearchAsync_ANameThatEntersNothing_ReadAgainBeforeAnyViewAndSearchedFromTheNewRows()
    {
        var messages = new List<string>();

        var searched = await SearchedAfter("""
            {"names": ["Blue Jays club of Schenectady"], "blanks": [{"id": "?1", "type": "person", "several": false}, {"id": "?2", "type": "organisation", "several": true}],
             "rows": [{"who": "?1", "what": "manager of", "names": ["Blue Jays club of Schenectady"], "when": "1953", "where": ""},
                      {"who": "?1", "what": "played for", "names": ["?2"], "when": "", "where": ""}]}
            """, messages);

        searched.Calls.Select(c => c.Kind).Take(2).ShouldBe(["read question", "read again"]);
        searched.Failed.ShouldBe(["the name \"Blue Jays club of Schenectady\" enters nothing: no name in the notes is it or holds all its words"]);
        searched.Entries.Select(e => e.Name).ShouldBe(["Schenectady Blue Jays"]);
        SearchedAgainFromRows(searched);
    }

    [Test]
    public async Task SearchAsync_ARowNoWayInFills_ReadAgainAfterTheLoopAndSearchedFromTheNewRows()
    {
        var messages = new List<string>();

        var searched = await SearchedAfter("""
            {"names": ["Schenectady Blue Jays"], "blanks": [{"id": "?2", "type": "organisation", "several": true}],
             "rows": [{"who": "Schenectady Blue Jays", "what": "manager played for", "names": ["?2"], "when": "1953", "where": ""}]}
            """, messages);

        // The view as narrowed by the date, then without it: neither fills ?2.
        searched.Calls.Select(c => c.Kind).Take(4).ShouldBe(["read question", "read view", "read view", "read again"]);
        searched.Failed.ShouldBe(["row 1 Schenectady Blue Jays | manager played for | ?2 | when 1953: no way in filled ?2, from the views of w1 Schenectady Blue Jays"]);
        searched.Record.ShouldContain("== read again, on what failed:");
        SearchedAgainFromRows(searched);
    }

    [Test]
    public async Task SearchAsync_TheSecondReadingFailsToo_ReadOnceMoreOnlyAndAnswered()
    {
        var model = new MusiqueNotes.NoteCache(new Scripted(request => request.SystemPrompt switch
        {
            StructureSearch.ReadPrompt => """
                {"names": ["Schenectady Blue Jays"], "blanks": [], "rows": [{"who": "Schenectady Blue Jays", "what": "manager", "names": [], "when": "", "where": ""}]}
                """,
            _ => """{"answer": "not in the notes", "rests_on": ""}""",
        }), Path.Combine(Directory.CreateTempSubdirectory().FullName, "cache.jsonl"));

        var searched = await StructureSearch.SearchAsync(BlueJays(), "Who managed the Blue Jays?", new StructureSearch.Caller(model, 1m), new StructureSearch.LookUps(),
            new Dictionary<string, string>(), CancellationToken.None);

        searched.Calls.Select(c => c.Kind).ShouldBe(["read question", "read again", "answer"]);
        searched.Answer.ShouldBe("not in the notes");
        searched.Record.ShouldContain("still failed after the second reading:\n  row 1 Schenectady Blue Jays | manager has no blank");
    }

    [Test]
    public async Task SearchAsync_EveryRowFilled_NotReadAgain()
    {
        var messages = new List<string>();

        var searched = await SearchedAfter(Rows, messages);

        searched.Calls.Select(c => c.Kind).ShouldNotContain("read again");
        (searched.FirstReading, searched.Failed.Count).ShouldBe(((StructureSearch.Reading?)null, 0));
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
