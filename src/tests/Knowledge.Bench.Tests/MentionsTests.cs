using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

/// <summary>A reading of mentions and the review of each article at the end of reading, with a scripted reader.</summary>
public class MentionsTests
{
    private static readonly (string Id, string Title, string Text) Ats6 =
        ("p1", "ATS-6", "ATS-6 was used in an experiment between NASA and the Indian Space Research Organisation (ISRO).");

    private static readonly (string Id, string Title, string Text) Gsat7 = ("p2", "GSAT-7", "GSAT-7 is a satellite developed by ISRO.");

    private static readonly (string Id, string Title, string Text) Postal =
        ("p3", "Umayyad Caliphate", "Mu'awiyah introduced postal service. Abd al-Malik extended it throughout his empire.");

    private static readonly (string Id, string Title, string Text) Kalb =
        ("p4", "Umayyad Caliphate", "Muawiyah married Maysum, the daughter of the chief of the Kalb tribe.");

    private static readonly (string Id, string Title, string Text) JustMen = ("p5", "Just Men!", "Just Men! is an American game show that aired on NBC Daytime.");

    private static readonly (string Id, string Title, string Text) Networks = ("p6", "New York City", "NBC is a major broadcast network headquartered in New York City.");

    private static ReadRow Row(int passage, string who, string what, string type = "work", params ReadName[] names) =>
        new(passage, who, type, "", [], [], what, [.. names.Select(n => n.Name)], "", "", "", "", "", "", what, []) { Linked = names };

    private static ReadName Name(string name, string type, string sameAs = "", string note = "", string[]? aliases = null, string[]? mayBe = null) =>
        new(name, type, sameAs) { Note = note, Aliases = aliases ?? [], MayBe = mayBe ?? [] };

    private static List<List<MusiqueNotes.Piece>> OneLane(params (string Id, string Title, string Text)[] paragraphs) =>
        [[.. paragraphs.Select(p => new MusiqueNotes.Piece([p]))]];

    [Test]
    public async Task ReadAsync_AThingARowMentions_IsAWhoWithItsNoteShownToALaterPieceThatNamesItById()
    {
        var notepad = new Notepad { JoinsWhosNotShown = false };
        var reader = new Scripted(_ => """
            {"rows": [{"passage": "1", "who": "ATS-6", "type": "artifact", "same_as": "", "may_be": [], "aliases": [], "what": "was used in an experiment with the Indian Space Research Organisation",
              "names": [{"name": "Indian Space Research Organisation", "type": "organisation", "same_as": "", "may_be": [], "aliases": ["ISRO"], "note": "the Indian space agency"}],
              "when": "", "when_iso": "", "when_anchor": "", "where": "", "where_place": "", "where_anchor": "", "quote": "ATS-6 was used in an experiment"}]}
            """, _ => """
            {"rows": [{"passage": "1", "who": "GSAT-7", "type": "artifact", "same_as": "", "may_be": [], "aliases": [], "what": "was developed by ISRO",
              "names": [{"name": "ISRO", "type": "organisation", "same_as": "w2", "may_be": [], "aliases": [], "note": "the space agency that developed GSAT-7"}],
              "when": "", "when_iso": "", "when_anchor": "", "where": "", "where_place": "", "where_anchor": "", "quote": "developed by ISRO"}]}
            """);

        await MusiqueNotes.ReadAsync(notepad, OneLane(Ats6, Gsat7), sticky: false, reader, CancellationToken.None, mentions: true);

        reader.Requests[0].SystemPrompt.ShouldBe(NoteReader.MentionsPrompt);
        var shown = reader.Requests[1].Messages[^1].Content!;
        shown.ShouldContain("w2 | Indian Space Research Organisation (organisation) | also: ISRO | noted as: the Indian space agency");
        var isro = notepad.Who("w2");
        isro.Notes.ShouldBe(["the Indian space agency", "the space agency that developed GSAT-7"]);
        notepad.Rows.Select(r => r.NameIds.Single()).ShouldBe(["w2", "w2"]);
        notepad.Rows.All(r => r.WhoId != "w2").ShouldBeTrue();
    }

    [Test]
    public void Add_ANameNoWhoShownHoldsAndNoIdGiven_IsANewWhoWhenWhosNotShownAreNotJoined()
    {
        var joining = new Notepad();
        var apart = new Notepad { JoinsWhosNotShown = false };
        foreach (var notepad in new[] { joining, apart })
        {
            notepad.Add([Row(1, "Just Men!", "aired on NBC", names: Name("NBC", "organisation"))], [JustMen], []);
            notepad.Add([Row(1, "NBC", "is a broadcast network", "organisation")], [Networks], []);
        }

        joining.Rows[1].WhoId.ShouldBe(joining.Rows[0].NameIds[0]);
        apart.Rows[1].WhoId.ShouldNotBe(apart.Rows[0].NameIds[0]);
    }

    [Test]
    public async Task ReviewAsync_TwoSpellingsOfOneArticleTheModelCallsTheSame_AreOneWho()
    {
        var notepad = new Notepad { JoinsWhosNotShown = false };
        foreach (var p in new[] { Postal, Kalb })
            notepad.AddParagraph(p.Id, p.Title, p.Text);
        notepad.Add([Row(1, "Mu'awiyah", "introduced postal service", "person")], [Postal], []);
        notepad.Add([Row(1, "Abd al-Malik", "extended the postal service", "person")], [Postal], []);
        notepad.Add([Row(1, "Muawiyah", "married Maysum", "person", Name("Maysum", "person", note: "daughter of the chief of the Kalb"))], [Kalb], []);
        var reviewer = new Scripted(_ => """{"judgements": [{"first": "w1", "second": "w3", "relation": "same", "how": ""}, {"first": "w1", "second": "w2", "relation": "different", "how": ""}]}""");

        var review = await MusiqueNotes.ReviewAsync(notepad, reviewer, CancellationToken.None);

        reviewer.Requests.Count.ShouldBe(1);
        var shown = reviewer.Requests[0].Messages[^1].Content!;
        shown.ShouldContain("w1 | Mu'awiyah (person)");
        shown.ShouldContain("w3 | Muawiyah (person)");
        shown.ShouldContain("quote: \"married Maysum\"");
        notepad.Resolve("w3").ShouldBe("w1");
        notepad.Resolve("w2").ShouldBe("w2");
        notepad.Merges.ShouldBe([new NoteMerge("model", "w1", "w3")]);
        ((int)review["merged"]!).ShouldBe(1);
    }

    [Test]
    public async Task ReviewAsync_AReplyWithNoJudgement_MergesNothingWhateverTheNames()
    {
        var notepad = new Notepad { JoinsWhosNotShown = false };
        foreach (var p in new[] { Postal, Kalb })
            notepad.AddParagraph(p.Id, p.Title, p.Text);
        notepad.Add([Row(1, "Mu'awiyah", "introduced postal service", "person")], [Postal], []);
        notepad.Add([Row(1, "Mu'awiyah", "married Maysum", "person")], [Kalb], []);

        await MusiqueNotes.ReviewAsync(notepad, new Scripted(_ => """{"judgements": []}"""), CancellationToken.None);

        notepad.Rows.Select(r => notepad.Resolve(r.WhoId)).Distinct().Count().ShouldBe(2);
        notepad.Merges.ShouldBeEmpty();
    }

    [Test]
    public async Task ReviewAsync_TwoWhosTheModelCallsRelatedOrDifferent_StayApartAndTheRelationIsARow()
    {
        var notepad = new Notepad { JoinsWhosNotShown = false };
        foreach (var p in new[] { Networks, JustMen })
            notepad.AddParagraph(p.Id, p.Title, p.Text);
        notepad.Add([Row(1, "NBC", "is a broadcast network headquartered in New York City", "organisation", Name("New York City", "place"))], [Networks], []);
        var shown = notepad.Shown(JustMen.Text);
        shown.Select(w => w.Id).ShouldBe(["w1"]);
        notepad.Add([Row(1, "Just Men!", "aired on NBC Daytime", names: Name("NBC Daytime", "organisation", note: "a daytime schedule", mayBe: ["w1"]))], [JustMen], shown);
        var nbcDaytime = notepad.Rows[1].NameIds[0];
        var reviewer = new Scripted(request => request.Messages[^1].Content!.StartsWith("Article: Just Men!", StringComparison.Ordinal)
            ? $$"""{"judgements": [{"first": "{{nbcDaytime}}", "second": "w1", "relation": "related", "how": "the daytime schedule of"}, {"first": "w3", "second": "w1", "relation": "different", "how": ""}]}"""
            : """{"judgements": []}""");

        var review = await MusiqueNotes.ReviewAsync(notepad, reviewer, CancellationToken.None);
        notepad.Prune();

        var asked = reviewer.Requests.Select(r => r.Messages[^1].Content!).Single(m => m.StartsWith("Article: Just Men!", StringComparison.Ordinal));
        asked.ShouldContain($"{nbcDaytime} / w1");
        asked.ShouldContain("Entries from other articles:\nw1 | NBC (organisation)");
        notepad.Resolve(nbcDaytime).ShouldNotBe("w1");
        notepad.Merges.ShouldBeEmpty();
        var relation = notepad.Rows[^1];
        (relation.WhoId, relation.What, relation.NameIds.Single(), relation.Paragraph, relation.Piece, relation.Pruned)
            .ShouldBe((nbcDaytime, "the daytime schedule of NBC", "w1", JustMen.Id, 0, (string?)null));
        ((int)review["related_kept_as_rows"]!).ShouldBe(1);
        ((int)review["different"]!).ShouldBe(1);
        RowTree.Build(notepad).Row(relation.Id)!.Links.Single().Whos.ShouldBe(["w1"]);
    }

    [Test]
    public void Build_ANameGivenAWhoById_LinksToThatWhoWrittenOtherwiseAndTheWhoIsInTheTree()
    {
        var notepad = new Notepad { JoinsWhosNotShown = false };
        notepad.Add([Row(1, "ATS-6", "was used with the Indian Space Research Organisation", "artifact", Name("Indian Space Research Organisation (ISRO)", "organisation"))], [Ats6], []);
        notepad.Add([Row(1, "GSAT-7", "was developed by ISRO", "artifact", Name("ISRO", "organisation", sameAs: "w2"))], [Gsat7], notepad.Shown(Gsat7.Text));

        var tree = RowTree.Build(notepad);

        tree.Rows.Select(r => r.Links.Single().Whos.Single()).ShouldBe(["w2", "w2"]);
        tree.Who("w2")!.Name.ShouldBe("Indian Space Research Organisation (ISRO)");
        tree.Naming("w2").Select(r => r.Id).ShouldBe(["r1", "r2"]);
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
}
