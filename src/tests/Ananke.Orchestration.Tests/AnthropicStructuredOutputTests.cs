using System.Net;
using System.Text;
using System.Text.Json;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Anthropic;
using Anthropic;
using Anthropic.Exceptions;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// <see cref="AgentRequest.ResponseFormat"/> through <see cref="AnthropicAgentModel"/>: the schema goes to the service
/// as its structured output format, as given, and never into the system prompt, on plain and streamed calls.
/// </summary>
[TestFixture]
public sealed class AnthropicStructuredOutputTests
{
    private const string Schema =
        """{"type":"object","properties":{"name":{"type":["string","null"]},"kind":{"type":"string","enum":["a","b"]}},"required":["name","kind"],"additionalProperties":false}""";

    // A keyword the service does not take.
    private const string RefusedSchema =
        """{"type":"object","properties":{"age":{"type":"integer","minimum":3}},"required":["age"],"additionalProperties":false}""";

    private const string Refusal = "output_config.format.schema: For integer type, property minimum is not supported";

    [TestCase(null, false)]
    [TestCase(null, true)]
    [TestCase("Be brief.", false)]
    [TestCase("Be brief.", true)]
    public async Task Generate_ResponseFormat_SendsTheSchemaAsGiven_AndLeavesTheSystemPromptAlone(
        string? systemPrompt, bool streamed)
    {
        var (body, _) = await SentAsync(
            Hi() with { SystemPrompt = systemPrompt, ResponseFormat = new AgentResponseFormat("answer", Schema) }, streamed);

        using var sent = JsonDocument.Parse(body);
        sent.RootElement.GetProperty("output_config").GetRawText()
            .ShouldBe("""{"format":{"type":"json_schema","schema":""" + Schema + "}}");
        sent.RootElement.TryGetProperty("system", out var system).ShouldBe(systemPrompt is not null);
        if (systemPrompt is not null)
            system.GetString().ShouldBe(systemPrompt);
    }

    [Test]
    public async Task Generate_ResponseFormatAndEffort_SendsBoth()
    {
        var (body, _) = await SentAsync(
            Hi() with { ReasoningEffort = ReasoningEffort.Low, ResponseFormat = new AgentResponseFormat("answer", Schema) },
            streamed: false);

        using var sent = JsonDocument.Parse(body);
        var config = sent.RootElement.GetProperty("output_config");
        config.GetProperty("effort").GetString().ShouldBe("low");
        config.GetProperty("format").GetProperty("schema").GetRawText().ShouldBe(Schema);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_ASchemaTheServiceRefuses_FailsWithTheServicesError(bool streamed)
    {
        var (body, error) = await SentAsync(
            Hi() with { ResponseFormat = new AgentResponseFormat("answer", RefusedSchema) }, streamed);

        using var sent = JsonDocument.Parse(body);
        sent.RootElement.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetRawText()
            .ShouldBe(RefusedSchema);
        error.ShouldBeOfType<AnthropicBadRequestException>().Message.ShouldContain(Refusal);
    }

    [TestCase(false, "")]
    [TestCase(true, ""","stream":true""")]
    public async Task Generate_NoResponseFormat_SendsTheRequestAsBefore(bool streamed, string end)
    {
        var (body, _) = await SentAsync(Hi() with { SystemPrompt = "Be brief." }, streamed);

        body.ShouldBe(
            """{"model":"claude-haiku-5-5","max_tokens":16384,"messages":[{"role":"user","content":"hi"}],"system":"Be brief." """.TrimEnd()
            + end + "}");
    }

    /// <summary>
    /// The one body sent for <paramref name="request"/>, and the error its caller got: the service answers with a 400
    /// carrying <see cref="Refusal"/>.
    /// </summary>
    private static async Task<(string Body, Exception Error)> SentAsync(AgentRequest request, bool streamed)
    {
        var handler = new Refusing();
        var model = new AnthropicAgentModel(
            new AnthropicClient(new global::Anthropic.Core.ClientOptions
            {
                ApiKey = "stub-key",
                HttpClient = new HttpClient(handler),
                MaxRetries = 0
            }),
            Models.Anthropic.Haiku55);

        var error = await Should.ThrowAsync<Exception>(async () =>
        {
            if (!streamed)
            {
                await model.GenerateAsync(request).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                return;
            }

            await foreach (var _ in model.GenerateStreamAsync(request).ConfigureAwait(false))
            {
            }
        }).ConfigureAwait(false);

        return (handler.Bodies.ShouldHaveSingleItem(), error);
    }

    private static AgentRequest Hi() => new() { Messages = [AgentMessage.User("hi")] };

    private sealed class Refusing : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"type":"error","error":{"type":"invalid_request_error","message":""" + JsonSerializer.Serialize(Refusal) + "}}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
