using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class BeirTests
{
    // Query q1 has d1 (grade 2), d2 (grade 1) and d4 (grade 0, judged not relevant) judged; d3 and d5 are unjudged.
    private static readonly Dictionary<string, int> Grades = new() { ["d1"] = 2, ["d2"] = 1, ["d4"] = 0 };

    [Test]
    public void Ndcg_BestOrder_IsOne() =>
        Beir.Ndcg(["d1", "d2", "d3"], Grades, 10).ShouldBe(1.0, 1e-12);

    [Test]
    public void Ndcg_HandMadeRanking_MatchesTrecEval()
    {
        // DCG = 1/log2(3) + 2/log2(5) (d2 at rank 2, d1 at rank 4); ideal = 2/log2(2) + 1/log2(3).
        var expected = (1 / Math.Log2(3) + 2 / Math.Log2(5)) / (2 + 1 / Math.Log2(3));

        Beir.Ndcg(["d3", "d2", "d4", "d1"], Grades, 10).ShouldBe(expected, 1e-12);
        expected.ShouldBe(0.5672, 1e-4);
    }

    [Test]
    public void Ndcg_RelevantBelowCutoff_CountsNothing() =>
        Beir.Ndcg(["d3", "d5", "d1"], Grades, 2).ShouldBe(0.0);

    [Test]
    public void Ndcg_DocumentRankedTwice_CountsItsFirstRankOnly() =>
        Beir.Ndcg(["d1", "d1", "d2"], Grades, 10).ShouldBe(1.0, 1e-12);

    [Test]
    public void Recall_JudgedNotRelevantRetrieved_CountsOnlyGradesAboveZero() =>
        Beir.Recall(["d4", "d2", "d3"], Grades, 100).ShouldBe(0.5);

    [Test]
    public void Judgements_BeirTsvWithHeader_GroupsGradesByQuery()
    {
        var file = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"qrels-{Guid.NewGuid():N}.tsv");
        File.WriteAllText(file, "query-id\tcorpus-id\tscore\nq1\td1\t2\nq1\td2\t1\nq2\td9\t1\n");
        try
        {
            var judged = Beir.Judgements(file);

            judged.Keys.ShouldBe(["q1", "q2"], ignoreOrder: true);
            judged["q1"].ShouldBe(new Dictionary<string, int> { ["d1"] = 2, ["d2"] = 1 });
        }
        finally
        {
            File.Delete(file);
        }
    }
}
