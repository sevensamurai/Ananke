using Ananke.Benchmarks.Knowledge;
using System.Text.RegularExpressions;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class RowTreeTests
{
    /// <summary>
    /// A notes text folder written by hand as <see cref="NotesText.WriteAsync"/> writes it: Dario Mwangi noted also as
    /// <c>police officer</c> and <c>Captain Dario</c> and merged into w1; Kenya, Nairobi the city and Nairobi the film;
    /// Uhuru Park, placed near the city centre relative to Nairobi; a railway named once with its name and once
    /// otherwise, neither a who, and given by name again by Mombasa; and four questions with their hops, the last one's
    /// third hop referring to its first and second.
    /// </summary>
    private static readonly Dictionary<string, string> Files = new()
    {
        ["articles/Dario Mwangi.txt"] = """
            title: Dario Mwangi

            paragraph: p1
            text: Dario Mwangi, a police officer, is a senator of Kenya. Captain Dario was born in 1960.

            row: r1
            piece: 1
            who: Dario Mwangi
            type: person
            who id: w1
            what: is a senator of Kenya
            names: Kenya
            quote: Dario Mwangi, a police officer, is a senator of Kenya.

            row: r2
            piece: 1
            who: police officer
            type: person
            who id: w1
            what: is a police officer
            quote: a police officer

            row: r3
            piece: 2
            who: Captain Dario
            type: person
            who id: w1
            what: was born
            when: in 1960
            when standard: 1960
            quote: Captain Dario was born in 1960.

            """,
        ["articles/Nairobi.txt"] = """
            title: Nairobi

            paragraph: p2
            text: Nairobi is the capital of Kenya.

            row: r4
            piece: 3
            who: Nairobi
            type: place
            who id: w2
            what: is the capital of Kenya
            names: Kenya
            quote: Nairobi is the capital of Kenya.

            """,
        ["articles/Kenya.txt"] = """
            title: Kenya

            paragraph: p3
            text: Kenya held elections from 1963 to 1966, after the Rift Valley Railway was built.

            row: r5
            piece: 4
            who: Kenya
            type: place
            who id: w4
            what: held elections
            names: Rift Valley Railway
            when: from 1963 to 1966
            when standard: 1963/1966
            when anchor: the Rift Valley Railway
            quote: Kenya held elections from 1963 to 1966

            """,
        ["articles/Nairobi (film).txt"] = """
            title: Nairobi (film)

            paragraph: p4
            text: Nairobi is a film by Captain Dario, shot in Nairobi in March 1965.

            row: r6
            piece: 5
            who: Nairobi
            type: work
            who id: w5
            what: is a film by Captain Dario
            names: Captain Dario
            names: Nairobi
            when: in March 1965
            when standard: 1965-03
            where: in Nairobi
            where standard: Nairobi
            quote: Nairobi is a film by Captain Dario

            """,
        ["articles/Uhuru Park.txt"] = """
            title: Uhuru Park

            paragraph: p5
            text: Uhuru Park lies near the city centre. It opened in 1969.

            row: r7
            piece: 6
            who: Uhuru Park
            type: place
            who id: w3
            what: lies near the city centre
            where: near the city centre
            where anchor: Nairobi
            quote: Uhuru Park lies near the city centre.

            row: r8
            piece: 6
            who: Uhuru Park
            type: place
            who id: w3
            what: opened
            when: in 1969
            when standard: 1969
            quote: It opened in 1969.

            row: r9
            piece: 6
            who: Uhuru Park
            type: place
            who id: w3
            what: is a park
            quote: Uhuru Park
            pruned: the same as r7

            """,
        ["articles/Rift Valley Railways.txt"] = """
            title: Rift Valley Railways

            paragraph: p6
            text: Rift Valley Railways runs trains to Uganda.

            row: r10
            piece: 7
            who: Rift Valley Railways
            type: organisation
            who id: w6
            what: runs trains to Uganda
            names: Uganda
            names: the trains
            quote: Rift Valley Railways runs trains to Uganda.

            """,
        ["articles/Mombasa.txt"] = """
            title: Mombasa

            paragraph: p7
            text: The Rift Valley Railway starts in Mombasa.

            row: r11
            piece: 8
            who: Mombasa
            type: place
            who id: w7
            what: is where the Rift Valley Railway starts
            names: Rift Valley Railway
            quote: The Rift Valley Railway starts in Mombasa.

            """,
        ["whos.txt"] = """
            who: w1
            name: Dario Mwangi
            type: person
            also called: Captain Dario
            also called: police officer
            look-ups: 0
            look-ups by name: 0
            in titles: 2
            rows: r1, r2, r3

            who: w2
            name: Nairobi
            type: place
            look-ups: 0
            look-ups by name: 0
            in titles: 1
            rows: r4

            who: w3
            name: Uhuru Park
            type: place
            look-ups: 0
            look-ups by name: 0
            in titles: 1
            rows: r7, r8, r9

            who: w4
            name: Kenya
            type: place
            look-ups: 0
            look-ups by name: 0
            in titles: 3
            rows: r5

            who: w5
            name: Nairobi
            type: work
            look-ups: 0
            look-ups by name: 0
            in titles: 1
            rows: r6

            who: w6
            name: Rift Valley Railways
            type: organisation
            look-ups: 0
            look-ups by name: 0
            in titles: 1
            rows: r10

            who: w7
            name: Mombasa
            type: place
            look-ups: 0
            look-ups by name: 0
            in titles: 1
            rows: r11

            """,
        ["questions.txt"] = """
            id: 2hop__1_2
            question: What is the capital of the country Dario Mwangi is a senator of?
            answer: Nairobi
            hop 1: Dario Mwangi >> senator of
            hop 1 answer: Kenya
            hop 1 paragraph: 0 | p1 | Dario Mwangi
            hop 2: #1 >> capital
            hop 2 answer: Nairobi
            hop 2 paragraph: 1 | p2 | Nairobi
            paragraph 0: p1 | supporting | Dario Mwangi
            paragraph 1: p2 | supporting | Nairobi

            id: 3hop1__1_2_3
            question: What lies near the capital of the country Dario Mwangi is a senator of?
            answer: Uhuru Park
            hop 1: Dario Mwangi >> senator of
            hop 1 answer: Kenya
            hop 1 paragraph: 0 | p1 | Dario Mwangi
            hop 2: #1 >> capital
            hop 2 answer: Nairobi
            hop 2 paragraph: 1 | p2 | Nairobi
            hop 3: what lies near #2
            hop 3 answer: Uhuru Park
            hop 3 paragraph: 2 | p5 | Uhuru Park
            paragraph 0: p1 | supporting | Dario Mwangi
            paragraph 1: p2 | supporting | Nairobi
            paragraph 2: p5 | supporting | Uhuru Park

            id: 2hop__3_4
            question: Where does the railway built before Kenya's elections run trains to?
            answer: Uganda
            hop 1: what was built before Kenya held elections
            hop 1 answer: Rift Valley Railway
            hop 1 paragraph: 0 | p3 | Kenya
            hop 2: #1 >> runs trains to
            hop 2 answer: Uganda
            hop 2 paragraph: 1 | p6 | Rift Valley Railways
            paragraph 0: p3 | supporting | Kenya
            paragraph 1: p6 | supporting | Rift Valley Railways

            id: 3hop2__1_5_3
            question: When did the country Dario Mwangi is a senator of hold elections, after the railway starting in Mombasa was built?
            answer: from 1963 to 1966
            hop 1: Dario Mwangi >> senator of
            hop 1 answer: Kenya
            hop 1 paragraph: 0 | p1 | Dario Mwangi
            hop 2: what railway starts in Mombasa
            hop 2 answer: Rift Valley Railway
            hop 2 paragraph: 1 | p7 | Mombasa
            hop 3: when did #1 hold elections after #2 was built
            hop 3 answer: from 1963 to 1966
            hop 3 paragraph: 2 | p3 | Kenya
            paragraph 0: p1 | supporting | Dario Mwangi
            paragraph 1: p7 | supporting | Mombasa
            paragraph 2: p3 | supporting | Kenya

            """,
    };

    /// <summary>Each paragraph's id as the notes write it, its title and text hashed (<see cref="Musique.Key"/>), so the hops find it: by its name in <see cref="Files"/>.</summary>
    private static readonly Dictionary<string, string> Paragraphs = Files.Where(f => f.Key.StartsWith("articles/", StringComparison.Ordinal))
        .SelectMany(f => Regex.Matches(f.Value, @"^paragraph: (p\d)\ntext: (.*)$", RegexOptions.Multiline)
            .Select(m => (m.Groups[1].Value, Musique.Key(new Musique.Paragraph(0, f.Value.Split('\n')[0]["title: ".Length..], m.Groups[2].Value, true)))))
        .ToDictionary(p => p.Item1, p => p.Item2);

    private static string P(string name) => Paragraphs[name];

    private static string Folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"row-tree-{Guid.NewGuid():N}");
        foreach (var (file, text) in Files)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Regex.Replace(text, @"\bp\d\b", m => Paragraphs[m.Value]));
        }
        return folder;
    }

    private static T InFolder<T>(Func<string, T> test)
    {
        var folder = Folder();
        try
        {
            return test(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void InFolder(Action<RowTree> test) => InFolder(folder =>
    {
        test(RowTree.Build(folder));
        return 0;
    });

    private static List<string> Ids(IEnumerable<RowNode> rows) => [.. rows.Select(r => r.Id)];

    [Test]
    public void Build_ANotesFolder_LinksEachRowToItsWhoParagraphAndTheWhosItsNamesPlaceAndAnchorsSettleOn() => InFolder(tree =>
    {
        tree.Rows.Select(r => r.Id).ShouldBe(["r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8", "r10", "r11"]);
        var film = tree.Row("r6")!;
        (film.Who, film.Paragraph, film.Title).ShouldBe(("w5", P("p4"), "Nairobi (film)"));
        film.Links.Select(l => (l.Field, l.Text, string.Join(" ", l.Whos))).ShouldBe([
            ("names", "Captain Dario", "w1"),
            ("names", "Nairobi", "w2 w5"),
            ("where", "Nairobi", "w2"),
        ]);
        tree.Row("r7")!.Links.Select(l => (l.Field, l.Text, string.Join(" ", l.Whos))).ShouldBe([("where", "near the city centre", ""), ("where anchor", "Nairobi", "w2")]);
        RowTree.LeadsTo(film).ShouldBe(["w1", "w2"]);
    });

    [Test]
    public void Navigate_TwoHops_FromAWhoByNameThroughTheWhoItsRowNamesToTheRowsNamingIt() => InFolder(tree =>
    {
        var dario = tree.Named("Dario Mwangi").ShouldHaveSingleItem();
        var senator = tree.About(dario.Id).ShouldHaveSingleItem().Rows.Select(id => tree.Row(id)!).Single(r => r.What.Contains("senator", StringComparison.Ordinal));
        var kenya = RowTree.LeadsTo(senator).ShouldHaveSingleItem();
        tree.Who(kenya)!.Name.ShouldBe("Kenya");
        Ids(tree.Naming(kenya)).ShouldBe(["r1", "r4"]);
        var capital = tree.Naming(kenya).Single(r => r.Paragraph != senator.Paragraph);

        tree.Who(capital.Who)!.Name.ShouldBe("Nairobi");
        capital.Paragraph.ShouldBe(P("p2"));
    });

    [Test]
    public void Navigate_ThreeHops_OnFromTheCapitalToWhatLiesNearItByItsPlaceAnchor() => InFolder(tree =>
    {
        var kenya = RowTree.LeadsTo(tree.Row("r1")!).Single();
        var nairobi = tree.Naming(kenya).Single(r => r.Id != "r1").Who;
        var near = tree.Naming(nairobi).Where(r => r.Links.Any(l => l.Field == "where anchor")).ShouldHaveSingleItem();

        (tree.Who(near.Who)!.Name, near.Id).ShouldBe(("Uhuru Park", "r7"));
        tree.Siblings(near).Select(r => r.Id).ShouldBe(["r8"]);
        tree.InParagraph(near.Paragraph).Select(r => r.Id).ShouldBe(["r7", "r8"]);
    });

    [Test]
    public void Navigate_AMergedWho_HoldsTheRowsOfEachNameItWasNotedByAndIsFoundByItsNames() => InFolder(tree =>
    {
        tree.Named("Captain Dario").ShouldHaveSingleItem().Id.ShouldBe("w1");
        tree.Named("dario mwangi").ShouldBeEmpty();
        tree.Named("police officer").ShouldBeEmpty();
        tree.About("w1").ShouldHaveSingleItem().Rows.ShouldBe(["r1", "r2", "r3"]);
        Ids(tree.Naming("w1")).ShouldBe(["r6"]);
        tree.Who("w1")!.NamedIn.ShouldHaveSingleItem().Paragraph.ShouldBe(P("p4"));
        tree.OfType("person").Select(w => w.Id).ShouldBe(["w1"]);
    });

    [Test]
    public void Navigate_ADateOrRange_FindsTheRowsWhoseStandardDateOverlapsIt() => InFolder(tree =>
    {
        Ids(tree.On("1960")).ShouldBe(["r3"]);
        Ids(tree.Between("1964", "1969")).ShouldBe(["r5", "r6", "r8"]);
        Ids(tree.Between("1965-04", "1968-12-31")).ShouldBe(["r5"]);
        Ids(tree.On("1965-03-15")).ShouldBe(["r5", "r6"]);
        Ids(tree.On("1970")).ShouldBeEmpty();
        tree.WhosOf(tree.Between("1964", "1969")).Select(w => w.Id).ShouldBe(["w4", "w5", "w3"]);
    });

    [Test]
    public void Navigate_APlaceOrTitle_FindsARelativePlaceByItsAnchorAndRowsByTitle() => InFolder(tree =>
    {
        Ids(tree.At("Nairobi")).ShouldBe(["r6", "r7"]);
        Ids(tree.At("near the city centre")).ShouldBe(["r7"]);
        Ids(tree.InTitle("Uhuru Park")).ShouldBe(["r7", "r8"]);
        tree.Row("r9").ShouldBeNull();
    });

    [Test]
    public void Navigate_ANameWithNoWho_IsAPlaceOfItsOwnListingEveryRowGivingItSoTwoRowsAreJoinedThroughIt() => InFolder(tree =>
    {
        var elections = tree.Row("r5")!;
        elections.Links.Select(l => (l.Field, l.Text, l.Whos.Count)).ShouldBe([("names", "Rift Valley Railway", 0), ("when anchor", "the Rift Valley Railway", 0)]);
        RowTree.LeadsTo(elections).ShouldBeEmpty();
        tree.Named("Rift Valley Railway").ShouldBeEmpty();

        var railway = tree.Name("rift valley Railway").ShouldNotBeNull();
        (railway.Name, railway.Candidates.Count).ShouldBe(("Rift Valley Railway", 0));
        railway.Rows.ShouldBe(["r5", "r11"]);
        tree.WhosOf(railway.Rows.Select(id => tree.Row(id)!)).Select(w => w.Name).ShouldBe(["Kenya", "Mombasa"]);
        tree.Name("the Rift Valley Railway").ShouldBeSameAs(railway);
        tree.Row("r10")!.Links.Single(l => l.Text == "the trains").Whos.ShouldBeEmpty();
        tree.Name("the trains").ShouldBeNull();
        tree.Name("Kenya").ShouldBeNull();
    });

    [Test]
    public void Navigate_ANameOfSeveralWhos_ListsItsCandidatesAndPicksNone() => InFolder(tree =>
    {
        var film = tree.Row("r6")!;
        var nairobi = tree.Name("Nairobi").ShouldNotBeNull();

        nairobi.Candidates.ShouldBe(["w2", "w5"]);
        nairobi.Rows.ShouldBe(["r6"]);
        tree.Named("Nairobi").Select(w => (w.Id, w.Type)).ShouldBe([("w2", "place"), ("w5", "work")]);
        film.Links.Single(l => l.Field == "names" && l.Text == "Nairobi").Settled.ShouldBeFalse();
        RowTree.LeadsTo(film).ShouldBe(["w1", "w2"]);
        Ids(tree.Naming("w5")).ShouldBeEmpty();
    });

    [Test]
    public async Task Build_ByEntryIds_LinksARowToTheEntriesItGivesAloneWithNoNameNodeAndTwoEntriesOfOneNameStayTwo()
    {
        var notepad = new Notepad();
        (string Id, string Title, string Text) bulls = ("q1", "Chicago Bulls", "The Chicago Bulls play in the NBA in Chicago.");
        (string Id, string Title, string Text) northcote = ("q2", "Northcote", "The NBA runs the market south of the Northcote station since the war, and the fair in the wine valley.");
        foreach (var p in new[] { bulls, northcote })
            notepad.AddParagraph(p.Id, p.Title, p.Text);
        static ReadEntry Entry(string id, string name, string type) => new(id, 1, name, type, [], $"the {name} of the passage", name, []);
        static ReadRow Row(string who, string what, string[] names, string where = "", string place = "", string whereAnchor = "", string when = "", string whenAnchor = "") =>
            new(1, who, "", "", [], [], what, names, when, "", whenAnchor, where, place, whereAnchor, what, []);
        notepad.AddEntries([Entry("e1", "Chicago Bulls", "organisation"), Entry("e2", "NBA", "organisation"), Entry("e3", "Chicago", "place")],
            [Row("e1", "plays in the NBA", ["e2"], where: "in Chicago", place: "e3")], [bulls]);
        notepad.AddEntries([Entry("e1", "NBA", "organisation"), Entry("e2", "Northcote station", "place"), Entry("e3", "the war", "event")],
            [Row("e1", "runs the market", [], where: "south of the Northcote station", whereAnchor: "e2", when: "since the war", whenAnchor: "e3"),
             Row("e1", "runs the fair", [], where: "in the wine valley")], [northcote]);

        var tree = RowTree.Build(notepad, byId: true);

        static List<(string, string, string)> Links(RowNode row) => [.. row.Links.Select(l => (l.Field, l.Text, string.Join(" ", l.Whos)))];
        Links(tree.Row("r1")!).ShouldBe([("names", "NBA", "w2"), ("where", "Chicago", "w3")]);
        Links(tree.Row("r2")!).ShouldBe([("where anchor", "Northcote station", "w5"), ("when anchor", "the war", "w6")]);
        tree.Row("r3")!.Links.ShouldBeEmpty();
        tree.Names.ShouldBeEmpty();
        tree.Named("NBA").Select(w => w.Id).ShouldBe(["w2", "w4"]);
        tree.Naming("w4").ShouldBeEmpty();
        RowTree.Build(notepad).Row("r3")!.Links.ShouldHaveSingleItem().Text.ShouldBe("in the wine valley");

        var folder = Path.Combine(Path.GetTempPath(), $"row-tree-ids-{Guid.NewGuid():N}");
        try
        {
            notepad.Settle([["w2", "w4"]]);
            await NotesText.WriteAsync(folder, notepad, [], CancellationToken.None);
            var read = RowTree.Build(folder, byId: true);
            Links(read.Row("r1")!).ShouldBe([("names", "NBA", "w2"), ("where", "Chicago", "w3")]);
            Links(read.Row("r2")!).ShouldBe([("where anchor", "Northcote station", "w5"), ("when anchor", "the war", "w6")]);
            read.Row("r2")!.Who.ShouldBe("w2");
            Ids(read.Naming("w2")).ShouldBe(["r1"]);
            read.Names.ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task WriteAsync_ATree_IsReadBackFromItsFileAloneTheSame()
    {
        var folder = Folder();
        try
        {
            var built = RowTree.Build(folder);
            await built.WriteAsync(folder, CancellationToken.None);
            foreach (var file in Files.Keys)
                File.Delete(Path.Combine(folder, file));
            var read = RowTree.Read(folder);
            static List<string> Flat(RowTree t) =>
            [
                .. t.Whos.Select(w => $"{w.Id} {w.Name} {w.Type} {string.Join(";", w.Names)} | {string.Join(" ", w.About.Select(b => $"{b.Paragraph}:{b.Title}:{string.Join(",", b.Rows)}"))} | {string.Join(" ", w.NamedIn.Select(b => $"{b.Paragraph}:{string.Join(",", b.Rows)}"))}"),
                .. t.Rows.Select(r => $"{r with { Links = [] }} {string.Join(";", r.Links.Select(l => $"{l.Field}|{l.Text}|{string.Join(",", l.Whos)}"))}"),
            ];

            Flat(read).ShouldBe(Flat(built));
            read.Names.Select(n => $"{n.Name} {string.Join(",", n.Candidates)} {string.Join(",", n.Rows)}").ShouldBe(built.Names.Select(n => $"{n.Name} {string.Join(",", n.Candidates)} {string.Join(",", n.Rows)}"));
            var text = File.ReadAllText(Path.Combine(folder, RowTree.FileName));
            text.ShouldContain("to: names | Nairobi | several w2 w5\n");
            text.ShouldContain("name: Nairobi\ncandidate: w2 Nairobi\ncandidate: w5 Nairobi\nrows: r6\n");
            text.ShouldContain("name: Rift Valley Railway\nrows: r5, r11\n");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void Links_AThirdHopReferringToItsFirstAndSecond_IsLinkedToBothAndTheSecondToNone()
    {
        var questions = InFolder(folder => NotesText.Read(folder).Questions);

        RowTree.Links(questions).Select(l => $"{l.Question.Id} {l.From}->{l.To}").ShouldBe([
            "2hop__1_2 1->2", "3hop1__1_2_3 1->2", "3hop1__1_2_3 2->3", "2hop__3_4 1->2", "3hop2__1_5_3 1->3", "3hop2__1_5_3 2->3",
        ]);
        NoteBench.Links(questions).Where(l => l.Question.Id == "3hop2__1_5_3").Select(l => $"{l.From}->{l.To}").ShouldBe(["1->2", "2->3"]);
    }

    [Test]
    public void Walk_TheQuestionsHops_JoinsThoseWhoseRowsTouchAWhoOrANameInCommonAndListsTheOthersWithTheirRowsAndReason()
    {
        var walk = InFolder(folder => RowTree.Build(folder).Walk(NotesText.Read(folder).Questions));

        ((int)walk["links"]!).ShouldBe(6);
        ((int)walk["joined"]!).ShouldBe(5);
        walk["joined_by_kind"]!.AsObject().Select(k => (k.Key, (int)k.Value!)).ShouldBe([
            ("names + names", 2), ("names + names, a name with no who", 1), ("names + who", 1), ("where anchor + who", 1),
        ]);
        var through = walk["joined_through"]!.AsArray().Select(j => (string)j!).ToList();
        through.Count.ShouldBe(5);
        through.ShouldContain(j => j.EndsWith("(names + names, a name with no who)", StringComparison.Ordinal) && j.Contains(": Rift Valley Railway (", StringComparison.Ordinal));
        var not = walk["not_joined"]!.AsArray().ShouldHaveSingleItem()!;
        ((string)not["question"]!).ShouldBe("2hop__3_4");
        ((string)not["reason"]!).ShouldBe("no who in common; hop 1's answer 'Rift Valley Railway' in hop 1's rows: 'Rift Valley Railway' (names), settling on no who; in hop 2's rows: the who w6 Rift Valley Railways, named otherwise");
        not["hop 1 rows"]!.AsArray().Select(r => (string)r!).ShouldBe(["r5 w4 Kenya: held elections | when: from 1963 to 1966 | to: names Rift Valley Railway -> no who; when anchor the Rift Valley Railway -> no who"]);
        not["hop 2 rows"]!.AsArray().Count.ShouldBe(1);
    }
}
