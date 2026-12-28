using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // the entity reader is experimental

namespace Ananke.Orchestration.Knowledge.Tests.Entities;

[TestFixture]
public class ModelEntityReaderTests
{
    private static readonly EntityPassage Population = new(
        "p-population", "Nanjing", "Nanjing",
        "According to the Sixth China Census, the total population of the City of Nanjing reached 8.005 million in 2010.");

    private static readonly EntityPassage Visit = new(
        "p-visit", "Sino-Tibetan relations during the Ming dynasty", "Sino-Tibetan relations during the Ming dynasty",
        "Deshin Shekpa was induced by the Ming court to visit Nanjing by April 10, 1407.");

    private static string Reply(params (string? Passage, string Name, string Kind, string Quote)[] entities) =>
        new JsonObject
        {
            ["entities"] = new JsonArray([.. entities.Select(e =>
            {
                var item = new JsonObject { ["name"] = e.Name, ["kind"] = e.Kind, ["quote"] = e.Quote };
                if (e.Passage is not null)
                    item["passage"] = e.Passage;
                return (JsonNode?)item;
            })]),
        }.ToJsonString();

    [Test]
    public async Task ReadPassagesAsync_OneCall_ShowsEachTitleAndCreditsEachPassageItsEntities()
    {
        var model = new FakeModel(_ => Reply(
            ("1", "Nanjing", "place", "City of Nanjing"),
            ("1", "2010", "date", "2010"),
            ("2", "Deshin Shekpa", "person", "Deshin Shekpa"),
            ("2", "Nanjing", "place", "Nanjing")));
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population, Visit]);

        model.Requests.Count.ShouldBe(1);
        var shown = model.Requests[0].Messages[0].Content!;
        shown.ShouldContain("<passage id=\"1\">\nTitle: Nanjing\n");
        shown.ShouldContain("<passage id=\"2\">\nTitle: Sino-Tibetan relations during the Ming dynasty\n");
        model.Requests[0].ResponseFormat.ShouldNotBeNull().JsonSchema.ShouldContain("\"enum\":[\"1\",\"2\"]");
        read.Select(r => r.PassageId).ShouldBe(["p-population", "p-visit"]);
        read[0].Entities.ShouldBe([new Entity("Nanjing", "place", "City of Nanjing"), new Entity("2010", "date", "2010")]);
        read[1].Entities.ShouldBe([new Entity("Deshin Shekpa", "person", "Deshin Shekpa"), new Entity("Nanjing", "place", "Nanjing")]);
        read.ShouldAllBe(r => r.Error == null && r.Dropped.Count == 0);
    }

    [Test]
    public async Task ReadPassagesAsync_QuoteNotInTheCreditedPassage_IsDroppedAndListed()
    {
        var model = new FakeModel(_ => Reply(
            ("2", "Nanjing", "place", "City of Nanjing"),
            ("2", "Ming dynasty", "organisation", "Ming dynasty"),
            ("1", "Nanjing", "city", "Nanjing"),
            ("1", " ", "place", "Nanjing")));
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population, Visit]);

        read[1].Entities.ShouldBe([new Entity("Ming dynasty", "organisation", "Ming dynasty")], "a quote from the passage's title holds");
        read[1].Dropped.ShouldBe([new Entity("Nanjing", "place", "City of Nanjing")], "City of Nanjing is written in the other passage");
        read[0].Entities.ShouldBeEmpty();
        read[0].Dropped.Count.ShouldBe(2, "an unknown kind and a blank name are dropped too");
    }

    [Test]
    public async Task ReadPassagesAsync_UnreadableReply_SplitsTheCallAndReportsThePassageThatStillFails()
    {
        var passages = Enumerable.Range(1, 4).Select(n => new EntityPassage($"p{n}", "s", "Title", $"Text {n} names Paris.")).ToList();
        var model = new FakeModel(message => message.Contains("Text 3", StringComparison.Ordinal)
            ? "{\"entities\": [ cut off"
            : Reply([.. Enumerable.Range(1, message.Split("<passage id=").Length - 1).Select(k => ((string?)$"{k}", "Paris", "place", "Paris"))]));
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync(passages);

        model.Requests.Count.ShouldBe(5, "the four, then 1 and 2, 3 and 4, then 3 and 4 alone");
        model.Requests.Select(r => r.Messages[0].Content!.Split("<passage id=").Length - 1).ShouldBe([4, 2, 2, 1, 1]);
        read.Select(r => r.PassageId).ShouldBe(["p1", "p2", "p3", "p4"]);
        read[2].Error.ShouldNotBeNull().ShouldStartWith("the reply could not be read");
        read[2].Entities.ShouldBeEmpty();
        read.Where((_, i) => i != 2).ShouldAllBe(r => r.Error == null && r.Entities.Single() == new Entity("Paris", "place", "Paris"));
    }

    [Test]
    public async Task ReadPassagesAsync_ReplyCreditingAPassageTheCallDidNotHold_IsAskedAgainInHalves()
    {
        var model = new FakeModel(message => message.Contains("<passage id=\"2\">", StringComparison.Ordinal)
            ? Reply(("3", "Nanjing", "place", "Nanjing"))
            : Reply(("1", "Nanjing", "place", "Nanjing")));
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population, Visit]);

        model.Requests.Count.ShouldBe(3, "both, then each alone");
        read.ShouldAllBe(r => r.Error == null && r.Entities.Single() == new Entity("Nanjing", "place", "Nanjing"));
    }

    [Test]
    public async Task ReadPassagesAsync_ReplyInACodeFenceAfterASentence_IsRead()
    {
        var model = new FakeModel(_ => "Here are the entities:\n```json\n" + Reply(("1", "Nanjing", "place", "City of Nanjing")) + "\n```");
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population]);

        read.Single().Error.ShouldBeNull();
        read.Single().Entities.ShouldBe([new Entity("Nanjing", "place", "City of Nanjing")]);
    }

    [Test]
    public async Task ReadPassagesAsync_PassageIdAsANumber_IsCreditedToThatPassage()
    {
        var model = new FakeModel(_ => "{\"entities\":[{\"passage\":2,\"name\":\"Nanjing\",\"kind\":\"place\",\"quote\":\"Nanjing\"}]}");
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population, Visit]);

        model.Requests.Count.ShouldBe(1);
        read[1].Entities.ShouldBe([new Entity("Nanjing", "place", "Nanjing")]);
        read.ShouldAllBe(r => r.Error == null);
    }

    [Test]
    public async Task ReadPassagesAsync_ReplyWithADuplicateKey_IsReportedNotThrown()
    {
        var model = new FakeModel(_ => "{\"entities\":[{\"passage\":\"1\",\"name\":\"Nanjing\",\"name\":\"Nanking\",\"kind\":\"place\",\"quote\":\"Nanjing\"}]}");
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population]);

        read.Single().Error.ShouldNotBeNull().ShouldStartWith("the reply could not be read");
    }

    [Test]
    public async Task ReadPassagesAsync_ReplyCutOffAtTheTokenLimit_SaysSo()
    {
        var model = new FakeModel(_ => "{\"entities\": [", AgentStopReason.MaxTokens);
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadPassagesAsync([Population]);

        read.Single().Error.ShouldNotBeNull().ShouldStartWith("the reply was cut off at the output-token limit");
    }

    [Test]
    public async Task ReadPassagesAsync_NoPassages_MakesNoCall()
    {
        var model = new FakeModel(_ => Reply());

        (await new ModelEntityReader(model).ReadPassagesAsync([])).ShouldBeEmpty();

        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task ReadTextAsync_AQuestion_IsReadInOneCallWithNoPassageAndQuoteChecked()
    {
        const string question = "In 2010, what was the population of the city where the Yongle emperor greeted the Karmapa?";
        var model = new FakeModel(_ => Reply(
            (null, "Yongle Emperor", "person", "Yongle emperor"),
            (null, "Karmapa", "person", "Karmapa"),
            (null, "Nanjing", "place", "Nanjing")));
        var reader = new ModelEntityReader(model);

        var read = await reader.ReadTextAsync(question);

        model.Requests.Count.ShouldBe(1);
        model.Requests[0].Messages[0].Content.ShouldBe(question);
        model.Requests[0].ResponseFormat.ShouldNotBeNull().JsonSchema.ShouldNotContain("passage");
        read.PassageId.ShouldBeNull();
        read.Entities.ShouldBe([new Entity("Yongle Emperor", "person", "Yongle emperor"), new Entity("Karmapa", "person", "Karmapa")]);
        read.Dropped.ShouldBe([new Entity("Nanjing", "place", "Nanjing")], "the question does not write Nanjing");
    }

    [Test]
    public async Task ReadTextAsync_UnreadableReply_IsReportedNotThrown()
    {
        var model = new FakeModel(_ => "not json");

        var read = await new ModelEntityReader(model).ReadTextAsync("Where is Nanjing?");

        read.Error.ShouldNotBeNull().ShouldStartWith("the reply could not be read");
        read.Entities.ShouldBeEmpty();
        model.Requests.Count.ShouldBe(1);
    }

    private sealed class FakeModel(Func<string, string?> reply, AgentStopReason stop = AgentStopReason.EndTurn) : IAgentModel
    {
        public List<AgentRequest> Requests { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AgentResponse { Text = reply(request.Messages[0].Content!), StopReason = stop });
        }
    }
}
