using System.Text.Json.Nodes;
using Ananke.Benchmarks.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueSupportingTests
{
    private static readonly Musique.Question Question = new(
        "2hop__1_2",
        [
            new(3, "Pristina", "  Pristina is the capital of Kosovo. ", true),
            new(0, "Riga", "Riga is in Latvia.", false),
            new(1, "Telemundo", "Telemundo broadcasts in Spanish.", true),
        ],
        "Where is the broadcaster's capital?",
        "Pristina",
        ["Prishtina"],
        true);

    [Test]
    public void Context_Question_HoldsOnlyItsSupportingParagraphsUnderTheirTitlesInTheSetsOrder() =>
        MusiqueSupporting.Context(Question).ShouldBe(
            "[title: Telemundo]\nTelemundo broadcasts in Spanish.\n\n--------------\n\n[title: Pristina]\nPristina is the capital of Kosovo.");

    [TestCase("Pristina, Kosovo", true)]
    [TestCase("prishtina", true)]
    [TestCase("Kosovo", false)]
    [TestCase("Insufficient Information", false)]
    public void Matches_Answer_SharesAWordWithTheAnswerOrAnAlias(string answer, bool expected) =>
        MusiqueSupporting.Matches(answer, Question).ShouldBe(expected);

    [Test]
    public void Matches_InsufficientInformation_NeverMatchesEvenAnAnswerWithItsWords() =>
        MusiqueSupporting.Matches("Insufficient Information", Question with { Answer = "Information" }).ShouldBeFalse();

    [TestCase("Pristina.", true)]
    [TestCase("prishtina", true)]
    [TestCase("Pristina, Kosovo", false)]
    public void MatchesStrictly_Answer_EqualsTheAnswerOrAnAliasNormalized(string answer, bool expected) =>
        MusiqueSupporting.MatchesStrictly(answer, Question).ShouldBe(expected);

    [Test]
    public void Row_MatchedInNeitherRun_IsNotAnswerable()
    {
        var row = MusiqueSupporting.Row(Question, [new JsonObject { ["answer"] = "Insufficient Information" }, new JsonObject { ["answer"] = "Miami" }]);

        ((bool?)row["answerable"]).ShouldBe(false);
        row["answers"]!.AsArray().Select(a => (string?)a).ShouldBe(["Insufficient Information", "Miami"]);
        row["matched"]!.AsArray().Select(m => (bool)m!).ShouldBe([false, false]);
    }

    [Test]
    public void Row_MatchedInOneRunByWordsOnly_IsAnswerableButNotStrictly()
    {
        var row = MusiqueSupporting.Row(Question, [new JsonObject { ["answer"] = "Miami" }, new JsonObject { ["answer"] = "Pristina, Kosovo" }]);

        ((bool?)row["answerable"]).ShouldBe(true);
        ((bool?)row["answerable_strictly"]).ShouldBe(false);
    }

    [Test]
    public void Row_ARunWithNoAnswerAndNoMatch_IsUnknown() =>
        MusiqueSupporting.Row(Question, [new JsonObject { ["answer"] = "Miami" }, new JsonObject { ["error"] = "Timeout" }])["answerable"].ShouldBeNull();

    [TestCase("", "EndTurn")]
    [TestCase("Miami", "MaxTokens")]
    [TestCase("Miami", "ContentFilter")]
    public void Row_ARunWithAnEmptyOrCutReplyAndNoMatch_IsUnknown(string answer, string stop) =>
        MusiqueSupporting.Row(Question, [new JsonObject { ["answer"] = "Miami", ["stop"] = "EndTurn" }, new JsonObject { ["answer"] = answer, ["stop"] = stop }])["answerable"].ShouldBeNull();

    [Test]
    public void Count_Rows_NamesTheNotAnswerable()
    {
        var count = MusiqueSupporting.Count(
        [
            new JsonObject { ["id"] = "a", ["answerable"] = true, ["answerable_strictly"] = false },
            new JsonObject { ["id"] = "b", ["answerable"] = false, ["answerable_strictly"] = false },
            new JsonObject { ["id"] = "c", ["answerable"] = null, ["answerable_strictly"] = null },
        ]);

        ((int)count["answerable"]!).ShouldBe(1);
        ((int)count["not_answerable"]!).ShouldBe(1);
        ((int)count["unknown"]!).ShouldBe(1);
        count["not_answerable_ids"]!.AsArray().Select(i => (string)i!).ShouldBe(["b"]);
        count["not_answerable_strictly_ids"]!.AsArray().Select(i => (string)i!).ShouldBe(["a", "b"]);
    }
}
