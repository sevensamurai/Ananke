using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueTests
{
    private static Musique.Paragraph Paragraph(int idx, string title, string text, bool supporting = false) => new(idx, title, text, supporting);

    [Test]
    public void SampleIds_HarnessFile_Holds300DistinctIds()
    {
        var ids = Musique.SampleIds();

        ids.Count.ShouldBe(300);
        ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(300);
        ids.ShouldAllBe(id => id.Contains("hop", StringComparison.Ordinal) && id.Contains("__", StringComparison.Ordinal));
    }

    [Test]
    public void SampleIds_SpikeSampleFile_Holds40DistinctIdsOfTheSample()
    {
        var ids = Musique.SampleIds(Musique.SpikeSampleFile);

        ids.Count.ShouldBe(40);
        ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(40);
        ids.ShouldBeSubsetOf(Musique.SampleIds());
    }

    [Test]
    public void RestIds_HarnessFiles_HoldTheOther260OfTheSample()
    {
        var ids = MusiqueSpike.RestIds();

        ids.Count.ShouldBe(260);
        ids.Intersect(Musique.SampleIds(Musique.SpikeSampleFile)).ShouldBeEmpty();
    }

    [Test]
    public void Key_SameTitleAndText_IsTheSameWhateverTheIdx() =>
        Musique.Key(Paragraph(0, "Riga", "A city.")).ShouldBe(Musique.Key(Paragraph(7, "Riga", "A city.", supporting: true)));

    [Test]
    public void Key_OtherTitle_Differs() =>
        Musique.Key(Paragraph(0, "Riga", "A city.")).ShouldNotBe(Musique.Key(Paragraph(0, "Tallinn", "A city.")));

    [Test]
    public void Pool_ParagraphInTwoQuestions_IsOneDocumentWithItsTitle()
    {
        var shared = Paragraph(0, "Riga", "A city.");
        Musique.Question Question(string id, params Musique.Paragraph[] paragraphs) => new(id, paragraphs, "?", "x", [], true);

        var pool = Musique.Pool([Question("2hop__1_2", shared, Paragraph(1, "B", "b")), Question("2hop__3_4", shared with { Idx = 5 })]);

        pool.Count.ShouldBe(2);
        pool[0].Source.ShouldBe(Musique.Key(shared));
        pool[0].Tags["title"].ShouldBe("Riga");
    }

    [Test]
    public void Recall_TwoOfThreeSupportingInTopK_IsTwoThirds()
    {
        var supporting = new HashSet<string>(["a", "b", "c"]);

        Musique.Recall(["a", "x", "b", "y", "c"], supporting, 3).ShouldBe(2.0 / 3, 1e-12);
        Musique.Recall(["a", "x", "b", "y", "c"], supporting, 5).ShouldBe(1.0);
    }

    [Test]
    public void Recall_ParagraphRankedTwice_CountsOnce() =>
        Musique.Recall(["a", "a"], new HashSet<string>(["a", "b"]), 2).ShouldBe(0.5);

    [Test]
    public void Read_FullSet_PicksTheAskedTwinInTheSamplesOrderAndKeepsItsLine()
    {
        var file = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"musique-{Guid.NewGuid():N}.jsonl");
        const string unanswerable = """{"id": "2hop__1_2", "paragraphs": [{"idx": 0, "title": "T", "paragraph_text": "p", "is_supporting": false}], "question": "Q1?", "answer": "A", "answer_aliases": ["a"], "answerable": false}""";
        File.WriteAllLines(file,
        [
            """{"id": "2hop__1_2", "paragraphs": [], "question": "Q1?", "answer": "A", "answer_aliases": [], "answerable": true}""",
            unanswerable,
            """{"id": "3hop1__3_4_5", "paragraphs": [], "question": "Q2?", "answer": "B", "answer_aliases": [], "answerable": false}""",
        ]);
        try
        {
            var read = Musique.Read(file, ["3hop1__3_4_5", "2hop__1_2"], answerable: false);

            read.Select(q => q.Id).ShouldBe(["3hop1__3_4_5", "2hop__1_2"]);
            read[1].Line.ShouldBe(unanswerable);
            read[1].Paragraphs.Single().Text.ShouldBe("p");
            read[1].AnswerAliases.ShouldBe(["a"]);
            read[0].Hops.ShouldBe("3hop");
            Should.Throw<InvalidDataException>(() => Musique.Read(file, ["4hop1__9"], answerable: false));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void MissingInPool_OneOfTwoMissingParagraphsPooled_IsFalseUntilBothAre()
    {
        var (first, second, kept) = (Paragraph(0, "A", "a", supporting: true), Paragraph(1, "B", "b", supporting: true), Paragraph(2, "C", "c", supporting: true));
        var answerable = new Musique.Question("3hop1__1_2_3", [first, second, kept], "?", "x", [], true);
        var unanswerable = new Musique.Question("3hop1__1_2_3", [kept, Paragraph(3, "D", "d")], "?", "x", [], false);

        Musique.MissingInPool(answerable, unanswerable, new HashSet<string>([Musique.Key(first)])).ShouldBeFalse();
        Musique.MissingInPool(answerable, unanswerable, new HashSet<string>([Musique.Key(first), Musique.Key(second)])).ShouldBeTrue();
    }

    [TestCase("Insufficient Information", true)]
    [TestCase("insufficient information.", true)]
    [TestCase("The information is insufficient", false)]
    [TestCase("Riga", false)]
    public void Insufficient_PromptsWords_AreReadWithoutCaseOrPunctuation(string answer, bool expected) =>
        Musique.Insufficient(answer).ShouldBe(expected);
}
