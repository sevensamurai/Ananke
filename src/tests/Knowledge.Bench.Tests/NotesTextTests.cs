using System.Text.Json;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class NotesTextTests
{
    private static ReadRow Row(int passage, string who, string type = "person", string sameAs = "", string what = "a fact",
        IReadOnlyList<string>? aliases = null, IReadOnlyList<string>? names = null, IReadOnlyList<string>? mayBe = null, IReadOnlyList<string>? keys = null) =>
        new(passage, who, type, sameAs, mayBe ?? [], aliases ?? [], what, names ?? [], "in June 1525", "1525-06", "", "south of Nairobi", "", "Nairobi", "Dario Mwangi is a senator", keys ?? []);

    [Test]
    public async Task WriteAsync_ANotepadAndItsQuestions_ReadBackTheSame()
    {
        var kenya = new Musique.Paragraph(0, "Kenya", "Dario Mwangi is a senator of Kenya. It borders Lake Turkana.", true);
        var rome = new Musique.Paragraph(1, "Senate (Rome)", "The Senate of Rome met; Captain Dario spoke of Kenya.", false);
        var (k, r) = (Musique.Key(kenya), Musique.Key(rome));
        var question = new Musique.Question("2hop__1_2", [kenya, rome], "Where is the senator from?", "Kenya", ["Republic of Kenya"], Answerable: true)
        {
            Decomposition = [new Musique.Hop("Who is the senator?", "Dario Mwangi", 0), new Musique.Hop("#1 >> country", "Kenya", null)],
        };
        var notepad = new Notepad();
        notepad.AddParagraph(k, kenya.Title, kenya.Text);
        notepad.AddParagraph(r, rome.Title, rome.Text);
        notepad.LookUp([(k, kenya.Title, kenya.Text)]);
        notepad.Add([Row(1, "Dario Mwangi", what: "senator of Kenya", names: ["Kenya"], keys: ["senator"]), Row(1, "Kenya", "place", aliases: ["It"])], [(k, kenya.Title, kenya.Text)], []);
        var shown = notepad.LookUp([(r, rome.Title, rome.Text)]);
        notepad.Add([Row(1, "Captain Dario", mayBe: ["w1"]), Row(1, "Senate of Rome", "organisation")], [(r, rome.Title, rome.Text)], shown);
        notepad.Settle([["w1", "w3"]]);
        notepad.Prune();
        var folder = Path.Combine(Path.GetTempPath(), $"notes-text-{Guid.NewGuid():N}");
        var again = folder + "-again";
        try
        {
            await NotesText.WriteAsync(folder, notepad, [question], CancellationToken.None);
            var (back, questions) = NotesText.Read(folder);
            await NotesText.WriteAsync(again, back, questions, CancellationToken.None);

            JsonSerializer.Serialize(questions).ShouldBe(JsonSerializer.Serialize(new[] { question }));
            back.Rows.Select(x => (x.Id, x.Who, x.WhoId, x.What, x.WhenIso, x.WhereAnchor, x.QuoteFound, x.Piece, x.Pruned))
                .ShouldBe(notepad.Rows.Select(x => (x.Id, x.Who, notepad.Resolve(x.WhoId), x.What, x.WhenIso, x.WhereAnchor, x.QuoteFound, x.Piece, x.Pruned)));
            back.Rows.ShouldAllBe(x => x.Extra.Count == 0);
            NotesText.Whos(back).Select(w => (w.Id, w.Name, w.Type, string.Join("; ", w.Names.Order(StringComparer.Ordinal)), w.LookedUpIn.Count, w.LookedUpByName.Count, w.LookedUpFrom.Count))
                .ShouldBe(NotesText.Whos(notepad).Select(w => (w.Id, w.Name, w.Type, string.Join("; ", w.Names.Order(StringComparer.Ordinal)), w.LookedUpIn.Count, w.LookedUpByName.Count, w.LookedUpFrom.Count)));
            static List<string> Flat(Dictionary<string, List<NotesText.Share>> shares) =>
                [.. shares.OrderBy(s => s.Key, StringComparer.Ordinal).SelectMany(s => s.Value.Select(v => $"{s.Key} {v}"))];
            Flat(NotesText.Shares(back)).ShouldBe(Flat(NotesText.Shares(notepad)));
            Flat(NotesText.Shares(back)).Count.ShouldBe(4);
            NotesText.Whos(back).Sum(w => w.LookedUpIn.Count).ShouldBeGreaterThan(0);
            foreach (var file in Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories))
                File.ReadAllText(file).ShouldBe(File.ReadAllText(Path.Combine(again, Path.GetRelativePath(folder, file))));
            Directory.GetFiles(again, "*.txt", SearchOption.AllDirectories).Length.ShouldBe(4);
            File.ReadAllText(Path.Combine(folder, NotesText.WhosFile)).ShouldNotContain("senator\n");
            File.ReadAllText(Path.Combine(folder, "articles", "Senate (Rome).txt")).ShouldContain("who id: w1\n");
        }
        finally
        {
            foreach (var dir in new[] { folder, again })
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Read_AWhoAddedAfterAMergedWhoIsLeftOut_GetsANewId()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi"), Row(1, "Captain Dario"), Row(1, "Kenya", "place")], [("p1", "Kenya", "Dario Mwangi, Captain Dario, Kenya")], []);
        notepad.AddParagraph("p1", "Kenya", "Dario Mwangi, Captain Dario, Kenya");
        notepad.Settle([["w1", "w2"]]);
        var folder = Path.Combine(Path.GetTempPath(), $"notes-text-{Guid.NewGuid():N}");
        try
        {
            await NotesText.WriteAsync(folder, notepad, [], CancellationToken.None);
            var (back, _) = NotesText.Read(folder);

            var added = back.Add([Row(1, "Lake Turkana", "place")], [("p2", "Turkana", "Lake Turkana")], []);

            added[0].WhoId.ShouldBe("w4");
            back.Who("w3").Name.ShouldBe("Kenya");
            added[0].Piece.ShouldBe(2);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task WriteAsync_AFolderWithAnEarlierArticle_LeavesOnlyThisNotepadsArticles()
    {
        var notepad = new Notepad();
        notepad.AddParagraph("p1", "Kenya", "Dario Mwangi of Kenya");
        notepad.Add([Row(1, "Dario Mwangi")], [("p1", "Kenya", "Dario Mwangi of Kenya")], []);
        var folder = Path.Combine(Path.GetTempPath(), $"notes-text-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, NotesText.ArticlesFolder));
            await File.WriteAllTextAsync(Path.Combine(folder, NotesText.ArticlesFolder, "Rome.txt"), "title: Rome\n\nparagraph: p9\ntext: Rome\n\n");

            await NotesText.WriteAsync(folder, notepad, [], CancellationToken.None);

            NotesText.Read(folder).Notepad.Paragraphs.Keys.ShouldBe(["p1"]);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void Shares_AWhoNamedInATitlesRows_CountsTheRowsAboutItOrNamingIt()
    {
        var notepad = new Notepad();
        notepad.Add([Row(1, "Dario Mwangi", names: ["Kenya"]), Row(1, "Kenya", "place"), Row(1, "Lake Turkana", "place")], [("p1", "Kenya", "Dario Mwangi of Kenya, Lake Turkana")], []);
        notepad.Add([Row(1, "Senate of Rome", "organisation")], [("p2", "Rome", "The Senate of Rome")], []);

        NotesText.Shares(notepad)["w2"].ShouldBe([new NotesText.Share("Kenya", 2, 3)]);
        NotesText.Shares(notepad)["w4"].ShouldBe([new NotesText.Share("Rome", 1, 1)]);
    }

    [Test]
    public void Files_TwoTitlesOneFileName_GetTwoFiles()
    {
        var files = NotesText.Files(["AC/DC", "AC_DC", "Kenya"]);

        files.Values.ShouldBe(["articles/AC_DC.txt", "articles/AC_DC (2).txt", "articles/Kenya.txt"], ignoreOrder: true);
    }

    [TestCase("Bulldog.txt#12", 12)]
    [TestCase("Bulldog.txt#2", 2)]
    [TestCase("musique:0a1b", 0)]
    public void ParagraphOrder_Id_TheNumberAfterItsLastHash(string id, int order) =>
        NotesText.ParagraphOrder(id).ShouldBe(order);

    [Test]
    public async Task WriteAsync_AParagraphOfSeveralLines_IsATextLineEachAndReadBackJoined()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var notepad = new Notepad();
        notepad.AddParagraph("A.txt#2", "A", "== Teams ==\nPhiladelphia Athletics | 1935\nBoston Red Sox | 1941");

        await NotesText.WriteAsync(folder, notepad, [], CancellationToken.None);

        File.ReadAllText(Path.Combine(folder, "articles", "A.txt")).ShouldContain("text: == Teams ==\ntext: Philadelphia Athletics | 1935\ntext: Boston Red Sox | 1941\n");
        NotesText.Read(folder).Notepad.Paragraphs["A.txt#2"].Text.ShouldBe("== Teams ==\nPhiladelphia Athletics | 1935\nBoston Red Sox | 1941");
    }
}
