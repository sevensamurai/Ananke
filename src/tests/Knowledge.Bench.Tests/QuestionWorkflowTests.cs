using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Benchmarks.Knowledge.Demo;
using Ananke.Orchestration.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class QuestionWorkflowTests
{
    private const string Question = "Who is the spouse of the actress who played Scarlett O'Hara in Gone with the Wind?";

    // p1 and p2 are found; Vivien Leigh is carried by three paragraphs, Selznick by two, Gone with the Wind (in the
    // question) by two, and 1939 is a date.
    private static readonly Dictionary<string, List<MusiqueTags.Tag>> Tags = new(StringComparer.Ordinal)
    {
        ["p1"] = [new("Gone with the Wind", "work"), new("Vivien Leigh", "person"), new("1939", "date")],
        ["p2"] = [new("David O. Selznick", "person"), new("Vivien Leigh", "person")],
        ["p3"] = [new("Vivien Leigh", "person"), new("Laurence Olivier", "person"), new("1939", "date")],
        ["p4"] = [new("David O. Selznick", "person"), new("Gone with the Wind", "work")],
    };

    private static readonly Dictionary<string, HashSet<string>> Carriers = QuestionWorkflow.Carriers(Tags);

    private static List<Candidate> Candidates(params string[] followed) =>
        QuestionWorkflow.Candidates(Question, ["p1", "p2"], followed, Tags, Carriers);

    [Test]
    public void Candidates_NamesOnFoundParagraphs_LeaveOutDatesAndNamesWithNothingLeftToFind()
    {
        var candidates = Candidates();

        candidates.Select(c => (c.Name, c.Carriers, c.NotFound, c.From, c.InQuestion)).ShouldBe(
        [
            ("Gone with the Wind", 2, 1, 0, true),
            ("Vivien Leigh", 3, 1, 0, false),
            ("David O. Selznick", 2, 1, 1, false),
        ]);
    }

    [Test]
    public void Candidates_NameOnlyInsideAWordOfTheQuestion_IsNotInTheQuestion()
    {
        Dictionary<string, List<MusiqueTags.Tag>> tags = new(StringComparer.Ordinal)
        {
            ["p1"] = [new("US", "place"), new("Leigh", "person")],
            ["p2"] = [new("US", "place"), new("Leigh", "person")],
        };

        var candidates = QuestionWorkflow.Candidates(
            "Which business in Leighton Buzzard was used by the Leigh family?", ["p1"], [], tags, QuestionWorkflow.Carriers(tags));

        candidates.Select(c => (c.Name, c.InQuestion)).ShouldBe([("US", false), ("Leigh", true)]);
    }

    [Test]
    public void Candidates_NameAlreadyFollowed_IsLeftOut() =>
        Candidates("Vivien Leigh").Select(c => c.Name).ShouldBe(["Gone with the Wind", "David O. Selznick"]);

    [Test]
    public void Choose_TopRarest_TakesTheBestRankedParagraphsRarestNameNotInTheQuestion()
    {
        var (picked, order, _) = QuestionWorkflow.Choose(Candidates(), PickRule.TopRarest);

        // Selznick is rarer, but comes from the second paragraph; Gone with the Wind is in the question.
        picked!.Name.ShouldBe("Vivien Leigh");
        order.Select(c => c.Name).ShouldBe(["Vivien Leigh", "David O. Selznick"]);
    }

    [Test]
    public void Choose_Rarest_TakesTheRarestOfAllTiesByName()
    {
        var (picked, order, _) = QuestionWorkflow.Choose(Candidates(), PickRule.Rarest);

        picked!.Name.ShouldBe("David O. Selznick");
        order.Select(c => c.Name).ShouldBe(["David O. Selznick", "Gone with the Wind", "Vivien Leigh"]);
    }

    [Test]
    public void Choose_OnlyNamesFromTheQuestion_TopRarestPicksNone()
    {
        var (picked, _, why) = QuestionWorkflow.Choose(Candidates("Vivien Leigh", "David O. Selznick"), PickRule.TopRarest);

        picked.ShouldBeNull();
        why.ShouldBe("every candidate is in the question already");
    }

    [Test]
    public void Choose_NoCandidate_PicksNone() =>
        QuestionWorkflow.Choose([], PickRule.Rarest).Picked.ShouldBeNull();

    private static readonly PoolParagraph[] Sources =
    [
        new("p1", "Gone with the Wind (film)", "Scarlett O'Hara was played by Vivien Leigh."),
        new("p3", "Vivien Leigh", "Leigh was married to Laurence Olivier from 1940 to 1960."),
    ];

    [Test]
    public void Failed_QuoteInTheNamedSourceAndAnswerInTheQuote_Passes() =>
        QuestionWorkflow.Failed(new SourcedAnswer("Laurence Olivier", "married to Laurence Olivier from 1940", "Vivien Leigh"), Sources).ShouldBeNull();

    [Test]
    public void Failed_QuoteInAnotherSource_IsNotFound() =>
        QuestionWorkflow.Failed(new SourcedAnswer("Vivien Leigh", "Scarlett O'Hara was played by Vivien Leigh", "Vivien Leigh"), Sources)
            .ShouldBe("the quote is not in the source titled 'Vivien Leigh'");

    [Test]
    public void Failed_AnswerNotInTheQuote_IsNotFound() =>
        QuestionWorkflow.Failed(new SourcedAnswer("Olivier Laurence", "married to Laurence Olivier", "Vivien Leigh"), Sources)
            .ShouldBe("the answer is not in the quote");

    [Test]
    public void Failed_NoSourceOfThatTitle_IsNotFound() =>
        QuestionWorkflow.Failed(new SourcedAnswer("Laurence Olivier", "married to Laurence Olivier", "Laurence Olivier"), Sources)
            .ShouldBe("no source is titled 'Laurence Olivier'");

    [Test]
    public void Failed_InsufficientInformation_IsNotFound() =>
        QuestionWorkflow.Failed(new SourcedAnswer("Insufficient Information", "", ""), Sources)
            .ShouldBe("the model found no answer in the sources");

    [Test]
    public async Task RunAsync_AnswersOff_RunsTheJobsInOrderAndCallsNoModel()
    {
        var pool = new Dictionary<string, PoolParagraph>(StringComparer.Ordinal)
        {
            ["p1"] = new("p1", "Gone with the Wind (film)", "Scarlett O'Hara was played by Vivien Leigh."),
            ["p2"] = new("p2", "Selznick", "David O. Selznick produced it with Vivien Leigh."),
            ["p3"] = new("p3", "Vivien Leigh", "Leigh was married to Laurence Olivier."),
            ["p4"] = new("p4", "Selznick International", "David O. Selznick founded it; Gone with the Wind was its film."),
        };
        var model = new CountingModel();
        var workflow = new QuestionWorkflow(new Store(), pool, Tags, model);
        var state = new DemoState(Question, new DemoSettings(Answers: false, PerStep: 2), new HashSet<string> { "p1", "p3" });
        var jobs = new List<string>();

        var execution = await workflow.Build(step =>
        {
            jobs.Add(step.Job);
            return Task.CompletedTask;
        }).RunAsync(state).WaitAsync(TimeSpan.FromSeconds(10));

        execution.IsSuccess.ShouldBeTrue(execution.Result?.Error);
        jobs.ShouldBe(["search", "pick", "follow", "pick", "follow", "pick", "sources"]);
        state.Followed.ShouldBe(["Vivien Leigh", "David O. Selznick"]);
        state.Found.Select(f => f.Paragraph.Source).ShouldBe(["p1", "p2", "p3", "p4"]);
        model.Calls.ShouldBe(0);
    }

    // Returns the pool's paragraphs in source order, only those the filter allows.
    private sealed class Store : IKnowledgeStore
    {
        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default)
        {
            string[] all = ["p1", "p2", "p3", "p4"];
            var allowed = options?.Filter?.AnyOf.TryGetValue("source", out var among) == true ? among : all;
            IReadOnlyList<KnowledgeChunk> found = [.. all.Where(allowed.Contains).Select(s => new KnowledgeChunk
            {
                Id = s,
                Text = s,
                Score = 1,
                Metadata = new Dictionary<string, string> { ["source"] = s },
            })];
            return Task.FromResult(found);
        }

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CountingModel : IAgentModel
    {
        public int Calls;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("no model call is expected");
        }
    }
}
