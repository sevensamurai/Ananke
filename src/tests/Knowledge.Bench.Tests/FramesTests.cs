using System.Text.Json.Nodes;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class FramesTests
{
    private const string Questions = """
        question: 1
        group: difficult
        row: 88
        prompt: Who wrote it?
        answer: Jane Ballou
        reasoning types: Multiple constraints | Temporal reasoning
        article: A.txt
        article: B.txt

        question: 2
        group: simple
        row: 90
        prompt: When?
        answer: 1066
        reasoning types: Temporal reasoning
        article: B.txt

        """;

    private static string Article(string title) => $"title: {title}\nlink: https://en.wikipedia.org/wiki/{title}\nrevision: 12\ndate: 2024-09-13T06:38:47Z\n\nLead.\n\n== History ==\n\nMore.\n";

    [Test]
    public void ReadQuestions_Blocks_EachWithItsFieldsAndArticlesInOrder()
    {
        var questions = Frames.ReadQuestions(Questions);

        questions.Count.ShouldBe(2);
        questions[0].ShouldSatisfyAllConditions(
            q => q.Group.ShouldBe("difficult"),
            q => q.Row.ShouldBe(88),
            q => q.Answer.ShouldBe("Jane Ballou"),
            q => q.ReasoningTypes.ShouldBe("Multiple constraints | Temporal reasoning"),
            q => q.Articles.ShouldBe(["A.txt", "B.txt"]));
        questions[1].Articles.ShouldBe(["B.txt"]);
    }

    [Test]
    public void ReadArticle_File_HeaderFieldsAndTheTextAfterTheBlankLine()
    {
        var article = Frames.ReadArticle("A.txt", Article("A"));

        article.Title.ShouldBe("A");
        article.Revision.ShouldBe("12");
        article.Date.ShouldBe("2024-09-13T06:38:47Z");
        article.Body.ShouldBe("Lead.\n\n== History ==\n\nMore.");
    }

    [Test]
    public void Read_AnArticleNotOnDisk_FailsTheRun()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, Frames.QuestionsFile), Questions);
            Directory.CreateDirectory(Path.Combine(directory, Frames.ArticlesFolder));
            File.WriteAllText(Path.Combine(directory, Frames.ArticlesFolder, "A.txt"), Article("A"));

            Should.Throw<InvalidDataException>(() => Frames.Read(directory)).Message.ShouldContain("B.txt");

            File.WriteAllText(Path.Combine(directory, Frames.ArticlesFolder, "B.txt"), Article("B"));
            Frames.Read(directory).Articles.Keys.Order().ShouldBe(["A.txt", "B.txt"]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestCase("Jane Ballou", "Jane Ballou", true)]
    [TestCase("Her name is Jane Ballou.", "Jane Ballou", true)]
    [TestCase("in 1066", "1066", true)]
    [TestCase("10660", "1066", false)]
    [TestCase("Jane", "Jane Ballou", false)]
    [TestCase("Insufficient Information", "Jane Ballou", false)]
    public void Matches_Answer_HoldsTheExpectedAnswerAsWholeWords(string answer, string expected, bool matched) =>
        Frames.Matches(answer, expected).ShouldBe(matched);

    [Test]
    public void GoldFound_Ranks_CountsGoldArticlesAtEachCutoffPerGroup()
    {
        var questions = Frames.ReadQuestions(Questions);
        var ranks = new Dictionary<int, List<string>>
        {
            [1] = ["A.txt", .. Enumerable.Range(0, 12).Select(i => $"x{i}.txt"), "B.txt"],
            [2] = ["B.txt"],
        };

        var found = Frames.GoldFound(questions, ranks);

        found["difficult"]!["gold_found@10"]!.GetValue<int>().ShouldBe(1);
        found["difficult"]!["gold_found@20"]!.GetValue<int>().ShouldBe(2);
        found["difficult"]!["all_gold@10"]!.GetValue<int>().ShouldBe(0);
        found["difficult"]!["all_gold@20"]!.GetValue<int>().ShouldBe(1);
        found["simple"]!["all_gold@10"]!.GetValue<int>().ShouldBe(1);
        found["all"]!["gold_recall@10"]!.GetValue<double>().ShouldBe(0.6667);
        found["per_question"]![0]!["gold_ranks"]!["B.txt"]!.GetValue<int>().ShouldBe(14);
    }

    [Test]
    public void Scores_Rows_CountsMatchesPerGroupAndListsEveryMiss()
    {
        var questions = Frames.ReadQuestions(Questions);
        JsonObject Row(int question, string group, string given, bool matched) => new()
        {
            ["question"] = question,
            ["group"] = group,
            ["prompt"] = "p",
            ["expected"] = "e",
            ["given"] = given,
            ["matched"] = matched,
            ["strict"] = false,
        };

        var scores = Frames.Scores([Row(1, "difficult", "x", false), Row(2, "simple", "1066", true), new JsonObject { ["question"] = 3, ["stopped"] = "cap" }], questions);

        scores["all"]!["matched"]!.GetValue<int>().ShouldBe(1);
        scores["simple"]!["matched"]!.GetValue<int>().ShouldBe(1);
        scores["not_answered"]!.GetValue<int>().ShouldBe(1);
        scores["misses"]!.AsArray().Select(m => m!["question"]!.GetValue<int>()).ShouldBe([1]);
    }

    [Test]
    public void ProbeSet_Articles_TheFiveNearestTheMedianLength()
    {
        var articles = Enumerable.Range(1, 9).Select(n => new Frames.WikiArticle($"{n}.txt", $"{n}", "", "", "", new string('x', n * 100))).ToList();

        Frames.ProbeSet(articles).Select(a => a.File).ShouldBe(["3.txt", "4.txt", "5.txt", "6.txt", "7.txt"]);
    }

    [Test]
    public void Pick_TheFiftyQuestions_EightDifficultAndTwoSimpleOutsideTheTwelveTheSameEachTime()
    {
        var all = Enumerable.Range(1, 50).Select(n => new Frames.Question(n, n <= 40 ? "difficult" : "simple", n, "", "", "", [])).ToList();

        var picked = FramesFresh.Pick(all);

        picked.Count(q => q.Group == "difficult").ShouldBe(FramesFresh.Difficult);
        picked.Count(q => q.Group == "simple").ShouldBe(FramesFresh.Simple);
        picked.ShouldAllBe(q => !Frames.NotesQuestions.Contains(q.Number));
        picked.Select(q => q.Number).ShouldBe(picked.Select(q => q.Number).Order());
        FramesFresh.Pick(all).Select(q => q.Number).ShouldBe(picked.Select(q => q.Number));
    }

    [Test]
    public void Paragraphs_Article_OneDocumentPerBlockAHeadingWithTheBlockAfterIt()
    {
        var paragraphs = Frames.Paragraphs(Frames.ReadArticle("A.txt", Article("A")));

        paragraphs.Select(p => p.Body).ShouldBe(["Lead.", "== History ==\n\nMore."]);
        paragraphs.Select(p => p.Source).ShouldBe(["A.txt#1", "A.txt#2"]);
        paragraphs.ShouldAllBe(p => p.Tags["title"] == "A");
    }

    [Test]
    public void ReadFacts_HarnessFile_HoldsFactsForEveryNotesQuestion()
    {
        var facts = Frames.ReadFacts(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, Frames.FactsFile)));

        facts.Keys.Order().ShouldBe(Frames.NotesQuestions.Order());
        facts.Values.ShouldAllBe(f => f.Count >= 2);
        facts[49].ShouldContain("Anthem Lights began performing in 2007 under the name Yellow Cavalier | Anthem Lights.txt");
    }

    private static ReadEntry Entry(string name) => new("e1", 1, name, "organisation", [], $"{name}, a network", name, []);

    private static ReadRow Row() => new(1, "e1", "", "", [], [], "is a network", [], "", "", "", "", "", "", "is a network", []);

    [Test]
    public void Joined_AnEntryOfTwoArticlesMadeOne_JoinsThatPairAndLeavesTheThirdApart()
    {
        var notepad = new Notepad();
        (string Id, string Title, string Text)[] paragraphs = [("A.txt#1", "A", "CBS is a network."), ("B.txt#1", "B", "CBS is a network."), ("C.txt#1", "C", "ABC is a network.")];
        notepad.AddEntries([Entry("CBS")], [Row()], [paragraphs[0]]);
        notepad.AddEntries([Entry("CBS")], [Row()], [paragraphs[1]]);
        notepad.AddEntries([Entry("ABC")], [Row()], [paragraphs[2]]);
        var articles = new[] { "A", "B", "C" }.ToDictionary(t => $"{t}.txt", t => new Frames.WikiArticle($"{t}.txt", t, "", "", "", ""));
        var question = new Frames.Question(1, "difficult", 1, "?", "!", "", ["A.txt", "B.txt", "C.txt"]);

        var apart = Frames.Joined(notepad, [question], articles).Single()!;
        notepad.Settle([["w1", "w2"]], "all");
        var joined = Frames.Joined(notepad, [question], articles).Single()!;

        apart["pairs_joined"]!.AsArray().ShouldBeEmpty();
        joined["pairs_joined"]!.AsArray().Select(p => p!.GetValue<string>()).ShouldBe(["A + B: 1 entries (w1 CBS)"]);
        joined["all_joined"]!.GetValue<bool>().ShouldBeFalse();
        joined["not_reached_from_the_first"]!.AsArray().Select(t => t!.GetValue<string>()).ShouldBe(["C"]);
    }

    [Test]
    public void QuestionsText_Question_HoldsItsArticlesFilesAndFacts()
    {
        var articles = new Dictionary<string, Frames.WikiArticle> { ["A.txt"] = new("A.txt", "A/B", "", "", "", "") };
        var question = new Frames.Question(7, "simple", 3, "Who?", "Jane", "Multiple constraints", ["A.txt"]);

        var text = Frames.QuestionsText([question], articles, new Dictionary<int, List<string>> { [7] = ["Jane wrote A | A.txt"] });

        text.ShouldBe("question: 7\ngroup: simple\nprompt: Who?\nanswer: Jane\nreasoning types: Multiple constraints\narticle: A/B | articles/A_B.txt\nfact: Jane wrote A | A.txt\n\n");
    }
}
