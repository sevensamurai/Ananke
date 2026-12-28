using System.Text.Json;
using System.Text.Json.Serialization;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Simulation;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// A job reads the enum names and ISO 8601 durations its own schema asks a model for.
/// </summary>
[TestFixture]
public class AgentJobReplyValuesTests
{
    private enum Priority { Low, High }

    private enum Severity { Minor, Major, Severe, Critical }

    [JsonConverter(typeof(GradeConverter))]
    private enum Grade { Pass, Fail }

    private sealed record Estimate(Priority Priority, Priority? Fallback, TimeSpan Length, TimeSpan? Slack);

    private sealed record Graded(Grade Grade);

    private sealed record Ranked(
        [property: JsonConverter(typeof(PriorityConverter))] Priority Priority,
        [property: JsonConverter(typeof(PriorityConverter))] Priority? Fallback);

    private sealed record Rated(Severity Severity);

    private sealed record Counted(Dictionary<Severity, int> Counts);

    [Test]
    public async Task Execute_EnumNamesAndIsoDurations_AreReadInOneCall()
    {
        var (reply, calls) = await RunAsync<Estimate>(
            """{"Priority":"High","Fallback":"Low","Length":"PT1H30M","Slack":"P2W"}""");

        reply.ShouldBe(new Estimate(Priority.High, Priority.Low, TimeSpan.FromMinutes(90), TimeSpan.FromDays(14)));
        calls.ShouldBe(1);
    }

    [Test]
    public async Task Execute_EnumNumbersClockDurationsAndNulls_AreStillRead()
    {
        var (reply, calls) = await RunAsync<Estimate>(
            """{"Priority":1,"Fallback":null,"Length":"01:30:00","Slack":null}""");

        reply.ShouldBe(new Estimate(Priority.High, null, TimeSpan.FromMinutes(90), null));
        calls.ShouldBe(1);
    }

    [Test]
    public async Task Execute_AnEnumWithItsOwnConverter_IsReadByIt()
    {
        var (reply, calls) = await RunAsync<Graded>("""{"Grade":"ko"}""");

        reply.Grade.ShouldBe(Grade.Fail);
        calls.ShouldBe(1);
    }

    [Test]
    public async Task Execute_EachWordTheSchemaListsForAnEnumWithItsOwnConverter_IsReadAsItsMember()
    {
        var words = JsonDocument.Parse(JsonSchemaGenerator.Generate<Graded>()).RootElement
            .GetProperty("properties").GetProperty("Grade").GetProperty("enum")
            .EnumerateArray().Select(word => word.GetString()!).ToList();

        var read = new List<Grade>();
        foreach (var word in words)
            read.Add((await RunAsync<Graded>($$"""{"Grade":"{{word}}"}""")).Reply.Grade);

        words.ShouldBe(["ok", "ko"]);
        read.ShouldBe([Grade.Pass, Grade.Fail]);
    }

    [Test]
    public async Task Execute_EachWordTheSchemaListsForAnEnumPropertyWithItsOwnConverter_IsReadAsItsMember()
    {
        var properties = JsonDocument.Parse(JsonSchemaGenerator.Generate<Ranked>()).RootElement.GetProperty("properties");
        var words = Words(properties.GetProperty("Priority"));
        var fallbacks = Words(properties.GetProperty("Fallback").GetProperty("anyOf")[0]);

        var read = new List<Ranked>();
        foreach (var (word, fallback) in words.Zip(fallbacks))
            read.Add((await RunAsync<Ranked>($$"""{"Priority":"{{word}}","Fallback":"{{fallback}}"}""")).Reply);

        words.ShouldBe(["p2", "p1"]);
        fallbacks.ShouldBe(words);
        read.ShouldBe([new Ranked(Priority.Low, Priority.Low), new Ranked(Priority.High, Priority.High)]);

        static List<string> Words(JsonElement schema) =>
            [.. schema.GetProperty("enum").EnumerateArray().Select(word => word.GetString()!)];
    }

    [TestCase("Major, Severe")]
    [TestCase("7")]
    [TestCase("")]
    public async Task Execute_AStringThatIsNoEnumName_IsRepaired(string severity)
    {
        var (reply, calls) = await RunAsync<Rated>(
            $$"""{"Severity":"{{severity}}"}""",
            """{"Severity":"Severe"}""");

        reply.Severity.ShouldBe(Severity.Severe);
        calls.ShouldBe(2);
    }

    [Test]
    public async Task Execute_ANameInAnotherCaseAndEnumKeys_AreRead()
    {
        var (rated, _) = await RunAsync<Rated>("""{"Severity":"major"}""");
        var (counted, _) = await RunAsync<Counted>("""{"Counts":{"Major":2}}""");

        rated.Severity.ShouldBe(Severity.Major);
        counted.Counts.ShouldBe(new Dictionary<Severity, int> { [Severity.Major] = 2 });
    }

    [TestCase("PT")]
    [TestCase("PxW")]
    [TestCase("P99999999999W")]
    [TestCase("P2000000W")]
    [TestCase("P99999999999D")]
    [TestCase("soon")]
    public async Task Execute_AStringThatIsNoDuration_IsRepaired(string length)
    {
        var (reply, calls) = await RunAsync<Estimate>(
            $$"""{"Priority":"Low","Fallback":null,"Length":"{{length}}","Slack":null}""",
            """{"Priority":"Low","Fallback":null,"Length":"PT5M","Slack":null}""");

        reply.Length.ShouldBe(TimeSpan.FromMinutes(5));
        calls.ShouldBe(2);
    }

    /// <summary>What a job read from these answers, given one per call, and how many calls it made.</summary>
    private static async Task<(TResponse Reply, int Calls)> RunAsync<TResponse>(params string[] answers)
        where TResponse : class
    {
        var calls = 0;
        TResponse? reply = null;

        var job = AgentJobFactory.Create<string, TResponse>("reading", new SimulatedAgentModel(_ => answers[calls++]))
            .WithPrompt(state => state)
            .MapResult((state, response) =>
            {
                reply = response;
                return state;
            })
            .Build();

        await job.ExecuteAsync("go", TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);

        return (reply.ShouldNotBeNull(), calls);
    }

    private sealed class PriorityConverter : JsonConverter<Priority>
    {
        public override Priority Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "p1" ? Priority.High : Priority.Low;

        public override void Write(Utf8JsonWriter writer, Priority value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Priority.High ? "p1" : "p2");
    }

    private sealed class GradeConverter : JsonConverter<Grade>
    {
        public override Grade Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "ko" ? Grade.Fail : Grade.Pass;

        public override void Write(Utf8JsonWriter writer, Grade value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Grade.Fail ? "ko" : "ok");
    }
}
