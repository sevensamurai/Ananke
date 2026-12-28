using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class NoteTreeTests
{
    private static ReadRow Row(int passage, string who, string what, string type = "person", string sameAs = "", params ReadName[] names) =>
        new(passage, who, type, sameAs, [], [], what, [.. names.Select(n => n.Name)], "", "", "", "", "", "", "", []) { Linked = names };

    private static ReadName Name(string name, string type = "person", string sameAs = "") => new(name, type, sameAs);

    private static readonly (string Id, string Title, string Text)[] Election = [("p1", "2008 United States presidential election", "Barack Obama defeated John McCain in the United States.")];
    private static readonly (string Id, string Title, string Text)[] Book = [("p2", "Dirty Sexy Politics", "Dirty Sexy Politics was written by Meghan McCain, the child of John McCain.")];
    private static readonly (string Id, string Title, string Text)[] Arizona = [("p3", "Arizona", "Arizona is a state of the United States.")];

    /// <summary>Obama's election names McCain by a new who; the book's piece is shown McCain and names him by id; Arizona
    /// is typed a place as a name and a state as a who, and names the United States by id.</summary>
    private static Notepad Linked(IReadOnlyList<string>? ids = null)
    {
        var notepad = new Notepad();
        (string Id, string Title, string Text)[] Piece((string Id, string Title, string Text)[] piece, int i) =>
            ids is null ? piece : [(ids[i], piece[0].Title, piece[0].Text)];
        var (election, book, arizona) = (Piece(Election, 0), Piece(Book, 1), Piece(Arizona, 2));
        foreach (var piece in new[] { election, book, arizona })
            notepad.AddParagraph(piece[0].Id, piece[0].Title, piece[0].Text);
        notepad.Add([
            Row(1, "2008 United States presidential election", "won by Barack Obama over John McCain", "event", "",
                Name("Barack Obama"), Name("John McCain"), Name("United States", "place")),
            Row(1, "Barack Obama", "won the election", "person", "", Name("2008 United States presidential election", "event")),
            Row(1, "John McCain", "senator from Arizona", "person", "", Name("Arizona", "place")),
        ], election, []);
        var shown = notepad.LookUp(book);
        notepad.Add([
            Row(1, "Dirty Sexy Politics", "written by Meghan McCain", "work", "", Name("Meghan McCain")),
            Row(1, "Meghan McCain", "the child of John McCain", "person", "", Name("John McCain", sameAs: shown.Single(w => w.Name == "John McCain").Id)),
        ], book, shown);
        var known = notepad.LookUp(arizona);
        notepad.Add([Row(1, "Arizona", "a state of the United States", "state", "", Name("United States", "place", known.Single(w => w.Name == "United States").Id))], arizona, known);
        return notepad;
    }

    [Test]
    public void Add_ALinkedReading_NamesEveryNameAsAWhoByIdAndARowsWhoJoinsTheWhoMadeForItsName()
    {
        var notepad = Linked();
        var mccain = notepad.Rows.First(r => r.Who == "John McCain");
        var election = notepad.Rows.First(r => r.Who == "2008 United States presidential election");

        election.NameIds.Count.ShouldBe(3);
        election.NameIds[1].ShouldBe(mccain.WhoId);
        notepad.Rows.First(r => r.Who == "Meghan McCain").NameIds.ShouldBe([mccain.WhoId]);
        notepad.Rows.First(r => r.Who == "Dirty Sexy Politics").NameIds.ShouldBe([notepad.Rows.First(r => r.Who == "Meghan McCain").WhoId]);
        notepad.Rows.First(r => r.Who == "Arizona").NameIds.ShouldBe([election.NameIds[2]]);
        notepad.NameLinks["a known who's id"].ShouldBe(2);
        notepad.NameLinks["a who made earlier in the piece"].ShouldBe(1);
        notepad.Who(election.NameIds[2]).Named.ShouldBeTrue();
        notepad.Rows.ShouldNotContain(r => notepad.Resolve(r.WhoId) == election.NameIds[2]);
    }

    [Test]
    public void Groups_AWhoMadeForANameAndAWhoOfThatNameTypedOtherwise_AreSettledTogether()
    {
        var notepad = Linked();
        var asName = notepad.Rows.First(r => r.Who == "John McCain").NameIds[0];
        var asWho = notepad.Rows.First(r => r.Who == "Arizona").WhoId;

        asName.ShouldNotBe(asWho);
        notepad.Groups(12).ShouldContain(g => g.Contains(asName) && g.Contains(asWho));
    }

    [Test]
    public void Parse_NamesAsWhosOrAsStrings_ReadsBoth()
    {
        var linked = NoteReader.Parse("""{"rows": [{"passage": "1", "who": "Meghan McCain", "type": "person", "same_as": "", "may_be": [], "aliases": [], "what": "child of John McCain", "names": [{"name": "John McCain", "type": "person", "same_as": "w3"}], "when": "", "when_iso": "", "when_anchor": "", "where": "", "where_place": "", "where_anchor": "", "quote": ""}]}""")!;
        var plain = NoteReader.Parse("""{"rows": [{"passage": "1", "who": "Meghan McCain", "type": "person", "same_as": "", "may_be": [], "aliases": [], "what": "child of John McCain", "names": ["John McCain"], "when": "", "when_iso": "", "when_anchor": "", "where": "", "where_place": "", "where_anchor": "", "quote": "", "keys": []}]}""")!;

        linked[0].Names.ShouldBe(["John McCain"]);
        linked[0].Linked.ShouldBe([new ReadName("John McCain", "person", "w3")]);
        plain[0].Names.ShouldBe(["John McCain"]);
        plain[0].Linked.ShouldBeEmpty();
        NoteReader.Schema(2, linked: true).ShouldNotContain("\"keys\"");
    }

    [Test]
    public void Build_LinkedRows_GivesEachWhoItsRowsAndTheRowsNamingItByParagraphAndEachRowTheWhosItNames()
    {
        var notepad = Linked();
        var tree = NoteTree.Build(notepad);
        var mccain = tree.Named("John McCain").Single();

        mccain.About.Select(b => (b.Paragraph, b.Rows.Count)).ShouldBe([("p1", 1)]);
        mccain.NamedIn.Select(b => b.Paragraph).ShouldBe(["p1", "p2"]);
        tree.Rows[mccain.About[0].Rows[0]].Names.ShouldBe([tree.Named("Arizona").Single(w => w.Type == "place").Id]);
        tree.Named("United States").Single().About.ShouldBeEmpty();
        tree.Named("United States").Single().NamedIn.Count.ShouldBe(2);
        tree.Named("McCain").ShouldBeEmpty();
    }

    [Test]
    public async Task WriteAsync_ALinkedNotepadAndItsTree_ReadBackTheSame()
    {
        var notepad = Linked();
        notepad.Settle([[notepad.Rows.First(r => r.Who == "John McCain").NameIds[0], notepad.Rows.First(r => r.Who == "Arizona").WhoId]]);
        notepad.Prune();
        var folder = Path.Combine(Path.GetTempPath(), $"notes-tree-{Guid.NewGuid():N}");
        var again = folder + "-again";
        try
        {
            await NotesText.WriteAsync(folder, notepad, [], CancellationToken.None);
            await NoteTree.Build(notepad).WriteAsync(folder, notepad, CancellationToken.None);
            var (back, _) = NotesText.Read(folder);
            var tree = NoteTree.Read(folder);
            await NotesText.WriteAsync(again, back, [], CancellationToken.None);
            await tree.WriteAsync(again, back, CancellationToken.None);

            back.Rows.Select(r => string.Join(",", r.NameIds)).ShouldBe(notepad.Rows.Select(r => string.Join(",", r.NameIds.Select(notepad.Resolve))));
            NotesText.Whos(back).Select(w => (w.Id, w.Named)).ShouldBe(NotesText.Whos(notepad).Select(w => (w.Id, w.Named)));
            static List<string> Flat(NoteTree t) =>
            [
                .. t.Whos.Select(w => $"{w.Id} {w.Name} {w.Type} {string.Join(";", w.Names)} | {string.Join(" ", w.About.Select(b => $"{b.Paragraph}:{string.Join(",", b.Rows)}"))} | {string.Join(" ", w.NamedIn.Select(b => $"{b.Paragraph}:{string.Join(",", b.Rows)}"))}"),
                .. t.Rows.Values.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => $"{r.Id} {r.Who} {string.Join(",", r.Names)}"),
            ];
            Flat(tree).ShouldBe(Flat(NoteTree.Build(notepad)));
            Flat(tree).ShouldContain(l => l.StartsWith("w", StringComparison.Ordinal) && l.Contains("Arizona place", StringComparison.Ordinal) && l.Contains("p3:", StringComparison.Ordinal));
            foreach (var file in Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories))
                File.ReadAllText(file).ShouldBe(File.ReadAllText(Path.Combine(again, Path.GetRelativePath(folder, file))));
            File.ReadAllText(Path.Combine(folder, NoteTree.FileName)).ShouldContain("named in: p2 | Dirty Sexy Politics\n");
        }
        finally
        {
            foreach (var dir in new[] { folder, again })
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void Entry_AQuestionsNames_EntersAtWhosNamedWholeAndElseByAnExactDateOrPlace()
    {
        var notepad = Linked();
        var browse = new TreeBrowse(new BenchNotes(notepad), NoteTree.Build(notepad));

        browse.Entry(["Barack Obama"]).Select(w => w.Name).ShouldBe(["Barack Obama"]);
        browse.Entry(["Obama"]).ShouldBeEmpty();
        browse.Entry(["barack obama"]).Select(w => w.Name).ShouldNotContain("Barack Obama");
        browse.Entry(["state"]).Select(w => w.Name).ShouldBe(["Arizona"]);
    }

    [Test]
    public void View_AWho_ShowsItsTreeTwoLevelsDeep()
    {
        var notepad = Linked();
        var tree = NoteTree.Build(notepad);
        var browse = new TreeBrowse(new BenchNotes(notepad), tree);
        var obama = tree.Named("Barack Obama").Single();

        var (text, shown) = browse.View(obama, new HashSet<string>());

        text.ShouldContain("won the election");
        text.ShouldContain("won by Barack Obama over John McCain");
        text.ShouldContain("senator from Arizona");
        text.ShouldContain("the child of John McCain");
        shown.Count.ShouldBe(shown.Distinct().Count());
    }

    [Test]
    public async Task SearchAsync_TwoHopsInOneView_PicksBothInOneCall()
    {
        var notepad = Linked();
        var notes = new BenchNotes(notepad);
        var tree = NoteTree.Build(notepad);
        var (election, child) = (notepad.Rows.First(r => r.Who == "2008 United States presidential election"), notepad.Rows.First(r => r.Who == "Meghan McCain"));
        var model = new Scripted($$"""{"picks": [{"row": "{{election.Id}}", "hop": "Obama's opponent", "answer": "John McCain"}, {"row": "{{child.Id}}", "hop": "his child", "answer": "Meghan McCain"}], "stop": "done", "open": "", "look_up": [], "next_hop": ""}""");

        var ranking = await new TreeBrowse(notes, tree).SearchAsync(
            new Musique.Question("2hop__1_2", [], "Who is the child of Obama's opponent?", "Meghan McCain", [], true), model, CancellationToken.None);

        model.Calls.ShouldBe(2);
        ranking.Paragraphs.Take(2).Select(p => p.Paragraph).ShouldBe(["p1", "p2"]);
        model.Messages[^1].ShouldContain("Who w");
        model.Messages[^1].ShouldNotContain("Rows found");
    }

    [Test]
    public async Task SearchAsync_AWhoToOpenWrittenWithItsName_OpensItsTreeNext()
    {
        var notepad = Linked();
        var tree = NoteTree.Build(notepad);
        var (election, mccain) = (notepad.Rows.First(r => r.Who == "2008 United States presidential election"), tree.Named("John McCain").Single());
        var model = new Scripted(
            $$"""{"picks": [{"row": "{{election.Id}}", "hop": "Obama's opponent", "answer": "John McCain"}], "stop": "continue", "open": "{{mccain.Id}} John McCain", "look_up": [], "next_hop": "Who is his child?"}""",
            """{"picks": [], "stop": "cannot", "open": "", "look_up": [], "next_hop": ""}""");

        await new TreeBrowse(new BenchNotes(notepad), tree).SearchAsync(
            new Musique.Question("2hop__1_2", [], "Who is the child of Obama's opponent?", "Meghan McCain", [], true), model, CancellationToken.None);

        model.Calls.ShouldBe(3);
        model.Messages[^1].ShouldContain($"Who {mccain.Id} John McCain (person)");
        model.Messages[^1].ShouldContain("Opened before: ");
    }

    [Test]
    public void HopLinks_HopsJoinedThroughAWhoById_AreCountedOncePerHopAfterTheFirst()
    {
        var (p1, p2, p3) = (new Musique.Paragraph(0, Election[0].Title, Election[0].Text, true), new Musique.Paragraph(1, Book[0].Title, Book[0].Text, true), new Musique.Paragraph(2, Arizona[0].Title, Arizona[0].Text, true));
        var notepad = Linked([Musique.Key(p1), Musique.Key(p2), Musique.Key(p3)]);
        var question = new Musique.Question("3hop__1_2_3", [p1, p2, p3], "?", "x", [], true)
        {
            Decomposition = [new Musique.Hop("Obama's opponent", "John McCain", 0), new Musique.Hop("#1 >> child", "Meghan McCain", 1), new Musique.Hop("#1 >> state", "Arizona", 2)],
        };
        var links = NoteBench.Links([question]);
        var joined = NoteBench.HopLinks([question], new BenchNotes(notepad), NoteTree.Build(notepad));

        links.Select(l => (l.From, l.To)).ShouldBe([(1, 2), (1, 3)]);
        ((int)joined["links"]!).ShouldBe(2);
        ((int)joined["joined_by_id"]!).ShouldBe(2);
    }

    /// <summary>Reads the question as giving Barack Obama; replies <paramref name="steps"/> in turn, the last again past them.</summary>
    private sealed class Scripted(params string[] steps) : IAgentModel
    {
        private int _step;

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
                    ? """{"gives": [{"kind": "who", "text": "Barack Obama"}], "asks": "the child", "hop": "Who was Obama's opponent?", "keys": ["Barack Obama"]}"""
                    : steps[Math.Min(_step++, steps.Length - 1)],
                StopReason = AgentStopReason.EndTurn,
            });
        }
    }
}
