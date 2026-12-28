using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueAgentTests
{
    private const string Question = "Who is the spouse of the actress who played Scarlett O'Hara in Gone with the Wind?";

    private static Musique.Question Asked(params Musique.Paragraph[] paragraphs) =>
        new("2hop__1_2", paragraphs, Question, "Laurence Olivier", [], Answerable: true);

    [Test]
    public void QuestionIds_SpikeOrWholeSample_TakesThatFilesIdsInOrder()
    {
        MusiqueAgent.QuestionIds(wholeSample: false, first: null).ShouldBe(Musique.SampleIds(Musique.SpikeSampleFile));
        MusiqueAgent.QuestionIds(wholeSample: true, first: null).ShouldBe(Musique.SampleIds());
    }

    [Test]
    public void QuestionIds_FirstGiven_LimitsEitherSample()
    {
        MusiqueAgent.QuestionIds(wholeSample: false, first: 5).ShouldBe(Musique.SampleIds(Musique.SpikeSampleFile).Take(5));
        MusiqueAgent.QuestionIds(wholeSample: true, first: 5).ShouldBe(Musique.SampleIds().Take(5));
    }

    [Test]
    public void Answered_EarlierRun_KeepsTheArmsAnswersAndLeavesOutFailures()
    {
        var earlier = JsonNode.Parse("""
            {"arms":{"agent":{"rows":[{"id":"a","answer":"Riga"},{"id":"b","error":"ClientResultException"},{"id":"c","stopped":"cap"}]},
                     "one_search_agent_model":{"rows":[{"id":"b","answer":"Tallinn"}]}}}
            """)!.AsObject();

        MusiqueAgent.Answered(earlier, MusiqueAgent.Agent).Keys.ShouldBe(["a"]);
        MusiqueAgent.Answered(null, MusiqueAgent.Agent).ShouldBeEmpty();
    }

    [Test]
    public void CheckKeepsAnswers_EarlierAnswerOutsideTheQuestions_Throws()
    {
        var earlier = JsonNode.Parse("""
            {"arms":{"one_search_answering_model":{"rows":[{"id":"a","answer":"Riga"}]},
                     "one_search_agent_model":{"rows":[{"id":"a","answer":"Riga"},{"id":"c","error":"ClientResultException"}]},
                     "agent":{"rows":[{"id":"a","answer":"Riga"},{"id":"b","answer":"Tallinn"}]}}}
            """)!.AsObject();

        Should.Throw<InvalidOperationException>(() => MusiqueAgent.CheckKeepsAnswers(earlier, ["a"]));
        Should.NotThrow(() => MusiqueAgent.CheckKeepsAnswers(earlier, ["a", "b"]));
    }

    [Test]
    public void UnseenNames_NameInNeitherQuestionNorResult_IsFlagged()
    {
        var unseen = MusiqueAgent.UnseenNames("Vivien Leigh spouse", Question, ["Gone with the Wind is a 1939 film produced by David O. Selznick."]);

        unseen.ShouldBe(["vivien", "leigh"]);
    }

    [Test]
    public void UnseenNames_NamesFromQuestionAndEarlierResults_IsNotFlagged()
    {
        var unseen = MusiqueAgent.UnseenNames("Vivien Leigh spouse Gone with the Wind", Question,
            ["Scarlett O'Hara was played by Vivien Leigh in the 1939 film."]);

        unseen.ShouldBeEmpty();
    }

    [Test]
    public void UnseenNames_OrdinaryWordsAndSentenceStarts_AreNotNames() =>
        MusiqueAgent.UnseenNames("Who was the spouse born to", Question, []).ShouldBeEmpty();

    [Test]
    public void AnswerUnseen_AnswerInNoReturnedParagraph_IsFlagged()
    {
        MusiqueAgent.AnswerUnseen("Laurence Olivier", ["Vivien Leigh starred in Gone with the Wind."]).ShouldBeTrue();
        MusiqueAgent.AnswerUnseen("Laurence Olivier", ["Leigh married Laurence Olivier in 1940."]).ShouldBeFalse();
        MusiqueAgent.AnswerUnseen("Insufficient Information", []).ShouldBeFalse();
    }

    [Test]
    public void Row_SearchBringsInAName_FlagsTheQuestionAndCountsSupportingRetrieved()
    {
        var film = new Musique.Paragraph(0, "Gone with the Wind (film)", "Scarlett O'Hara is played by Vivien Leigh.", true);
        var leigh = new Musique.Paragraph(1, "Vivien Leigh", "Leigh married Laurence Olivier in 1940.", true);
        var question = Asked(film, leigh);
        var limit = Qa.Limit(1m);

        var clean = MusiqueAgent.Row(question, "Laurence Olivier",
            [("Scarlett O'Hara Gone with the Wind", [Chunk(film)]), ("Vivien Leigh spouse", [Chunk(leigh)])], limit, TimeSpan.Zero);
        var guessed = MusiqueAgent.Row(question, "Laurence Olivier",
            [("Vivien Leigh spouse", [Chunk(leigh)])], limit, TimeSpan.Zero);

        ((bool)clean["flagged"]!).ShouldBeFalse();
        ((bool)clean["all_supporting_retrieved"]!).ShouldBeTrue();
        ((bool)guessed["flagged_search"]!).ShouldBeTrue();
        ((bool)guessed["flagged_answer"]!).ShouldBeFalse();
        ((int)guessed["supporting_retrieved"]!).ShouldBe(1);

        var figures = MusiqueAgent.Figures([clean, guessed]);
        ((int)figures["flagged"]!).ShouldBe(1);
        ((double)figures["searches_per_question"]!).ShouldBe(1.5);
        ((double)figures["seconds_per_question"]!).ShouldBe(0);
    }

    [Test]
    public async Task AskAsync_ModelAsksForMoreThanSixSearches_RunsSixAndRecordsEach()
    {
        var film = new Musique.Paragraph(0, "Gone with the Wind (film)", "Scarlett O'Hara is played by Vivien Leigh.", true);
        var store = new Store([Chunk(film)]);
        var model = new Searcher(rounds: 4, callsPerRound: 2, answer: """{"answer":"Insufficient Information"}""");

        var row = await MusiqueAgent.AskAsync(store, model, MusiqueAgent.Agent, Asked(film), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        store.Searched.ShouldBe(MusiqueAgent.MaxSearches);
        row["searches"]!.AsArray().Count.ShouldBe(MusiqueAgent.MaxSearches);
        ((string)row["answer"]!).ShouldBe("Insufficient Information");
        // Four rounds of searches, the reply, and the reply asked for again as the answer's JSON.
        ((int)row["calls"]!).ShouldBe(6);
    }

    private static KnowledgeChunk Chunk(Musique.Paragraph paragraph) => new()
    {
        Id = $"{Musique.Key(paragraph)}:chunk:0",
        Text = $"{paragraph.Title}\n{paragraph.Text}",
        Score = 1,
        Metadata = new Dictionary<string, string> { ["source"] = Musique.Key(paragraph) },
    };

    private sealed class Store(IReadOnlyList<KnowledgeChunk> chunks) : IKnowledgeStore
    {
        public int Searched;

        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Searched);
            return Task.FromResult(chunks);
        }

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => Task.CompletedTask;
    }

    // Asks for a number of searches a round for a number of rounds, then answers.
    private sealed class Searcher(int rounds, int callsPerRound, string answer) : IAgentModel
    {
        private int _round;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var round = Interlocked.Increment(ref _round);
            if (round > rounds)
                return Task.FromResult(new AgentResponse { Text = answer, StopReason = AgentStopReason.EndTurn, Usage = new TokenUsage { InputTokens = 10, OutputTokens = 2 } });
            return Task.FromResult(new AgentResponse
            {
                ToolCalls = [.. Enumerable.Range(0, callsPerRound).Select(i => new AgentToolCall($"r{round}c{i}", "search_knowledge",
                    JsonSerializer.Serialize(new { query = $"Scarlett O'Hara {round} {i}" })))],
                StopReason = AgentStopReason.ToolCalls,
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 2 },
            });
        }
    }
}
