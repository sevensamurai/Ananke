using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using Ananke.A2A.Client;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Distributed;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Anthropic;
using Ananke.Orchestration.Google;
using Ananke.Orchestration.OpenAI;
using Ananke.Orchestration.Tests.Fakes;
using Ananke.Orchestration.Tools;
using Anthropic;
using Google.GenAI;
using OpenAI;
using OpenAI.Chat;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// <see cref="AgentRequest.ReasoningEffort"/>: set from a job or a streaming chat, written by each adapter as its provider's own setting
/// on plain and streamed calls, kept apart by the cache, and refused by the A2A adapter.
/// </summary>
[TestFixture]
public sealed class ReasoningEffortTests
{
    [Test]
    public async Task AgentJob_WithReasoningEffort_EachRequestItMakesCarriesIt()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "echo", "{}"),
            ScriptedAgentModel.Say("""{"Text":"done"}"""));

        var job = AgentJobFactory.Create<string, Answer>("answer", model)
            .WithPrompt(s => s)
            .WithTools(Echo())
            .WithReasoningEffort(ReasoningEffort.Low)
            .MapResult((_, answer) => answer.Text)
            .Build();

        (await job.ExecuteAsync("question").WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("done");

        // The tool round, the answer after it, and the structured call that reads it.
        model.Requests.Count.ShouldBe(3);
        model.Requests.ShouldAllBe(request => request.ReasoningEffort == ReasoningEffort.Low);
    }

    [Test]
    public async Task TextAgentJob_WithReasoningEffort_EachRequestItMakesCarriesIt()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "echo", "{}"),
            ScriptedAgentModel.Say("done"));

        var job = AgentJobFactory.Create<string>("answer", model)
            .WithPrompt(s => s)
            .WithTools(Echo())
            .WithReasoningEffort(ReasoningEffort.High)
            .MapResult((_, text) => text)
            .Build();

        (await job.ExecuteAsync("question").WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("done");

        model.Requests.Count.ShouldBe(2);
        model.Requests.ShouldAllBe(request => request.ReasoningEffort == ReasoningEffort.High);
    }

    [Test]
    public async Task AgentJob_WithoutReasoningEffort_ItsRequestsCarryNone()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("""{"Text":"done"}"""));

        var job = AgentJobFactory.Create<string, Answer>("answer", model)
            .WithPrompt(s => s)
            .MapResult((_, answer) => answer.Text)
            .Build();

        await job.ExecuteAsync("question").WaitAsync(TimeSpan.FromSeconds(10));

        model.Requests.ShouldNotBeEmpty();
        model.Requests.ShouldAllBe(request => request.ReasoningEffort == null);
    }

    [Test]
    public async Task StreamingChat_WithReasoningEffort_EachRequestItMakesCarriesIt()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "echo", "{}"),
            ScriptedAgentModel.Call("c2", "echo", "{}"),
            ScriptedAgentModel.Say("done"));

        var execution = await StreamingChatWorkflow.Create("chat", model)
            .WithTools(Echo())
            .WithReasoningEffort(ReasoningEffort.Medium)
            .Build()
            .RunAsync(new StreamingChatState { Messages = [AgentMessage.User("question")] })
            .WaitAsync(TimeSpan.FromSeconds(10));

        execution.State.FullText.ShouldBe("done");
        // Two tool rounds and the answer after them.
        model.Requests.Count.ShouldBe(3);
        model.Requests.ShouldAllBe(request => request.ReasoningEffort == ReasoningEffort.Medium);
    }

    [Test]
    public async Task StreamingChat_WithoutReasoningEffort_ItsRequestsCarryNone()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "echo", "{}"),
            ScriptedAgentModel.Say("done"));

        await StreamingChatWorkflow.Create("chat", model)
            .WithTools(Echo())
            .Build()
            .RunAsync(new StreamingChatState { Messages = [AgentMessage.User("question")] })
            .WaitAsync(TimeSpan.FromSeconds(10));

        model.Requests.Count.ShouldBe(2);
        model.Requests.ShouldAllBe(request => request.ReasoningEffort == null);
    }

    [Test]
    public async Task Caching_TwoRequestsDifferingOnlyInEffort_AreCachedApart()
    {
        await using var store = new InMemoryDistributedLock();
        var inner = new ScriptedAgentModel(ScriptedAgentModel.Say("hello"));
        var caching = new CachingAgentModel(inner, store, TimeSpan.FromMinutes(5));

        await caching.GenerateAsync(Hi() with { ReasoningEffort = ReasoningEffort.High });
        await caching.GenerateAsync(Hi() with { ReasoningEffort = ReasoningEffort.Low });
        await caching.GenerateAsync(Hi() with { ReasoningEffort = ReasoningEffort.Low });
        await caching.GenerateAsync(Hi());

        inner.Requests.Count.ShouldBe(3);
    }

    [Test]
    public async Task Generate_A2A_ARequestSettingEffort_IsRefused_NamingTheField()
    {
        var adapter = new A2AAgentModel(new A2AAgentModelOptions
        {
            AgentUrl = new Uri("http://fake-a2a-agent/"),
            HttpClient = new HttpClient(new NeverCalled()) { BaseAddress = new Uri("http://fake-a2a-agent/") }
        });

        var thrown = await Should.ThrowAsync<NotSupportedException>(
            () => adapter.GenerateAsync(Hi() with { ReasoningEffort = ReasoningEffort.Low }).WaitAsync(TimeSpan.FromSeconds(10)));

        thrown.Message.ShouldContain(nameof(AgentRequest.ReasoningEffort));
    }

    [Test]
    public async Task GenerateStream_A2A_ARequestSettingEffort_IsRefused_NamingTheField()
    {
        var adapter = new A2AAgentModel(new A2AAgentModelOptions
        {
            AgentUrl = new Uri("http://fake-a2a-agent/"),
            HttpClient = new HttpClient(new NeverCalled()) { BaseAddress = new Uri("http://fake-a2a-agent/") }
        });

        var thrown = await Should.ThrowAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in adapter.GenerateStreamAsync(Hi() with { ReasoningEffort = ReasoningEffort.Low }))
            {
            }
        });

        thrown.Message.ShouldContain(nameof(AgentRequest.ReasoningEffort));
    }

    // Each adapter's request with no effort, plain and streamed, as it goes on the wire: no effort field of any kind.
    private static IEnumerable<TestCaseData> Adapters()
    {
        yield return new TestCaseData(
            new Func<HttpMessageHandler, IStreamingAgentModel>(Anthropic),
            """{"model":"claude-sonnet-5","max_tokens":16384,"messages":[{"role":"user","content":"hi"}]}""",
            """{"model":"claude-sonnet-5","max_tokens":16384,"messages":[{"role":"user","content":"hi"}],"stream":true}""")
            .SetArgDisplayNames("Anthropic");
        yield return new TestCaseData(
            new Func<HttpMessageHandler, IStreamingAgentModel>(OpenAI),
            """{"messages":[{"role":"user","content":"hi"}],"model":"gpt-5.6-luna","store":false}""",
            """{"messages":[{"role":"user","content":"hi"}],"model":"gpt-5.6-luna","store":false,"stream":true,"stream_options":{"include_usage":true}}""")
            .SetArgDisplayNames("OpenAI");
        yield return new TestCaseData(
            new Func<HttpMessageHandler, IStreamingAgentModel>(Gemini),
            """{"contents":[{"parts":[{"text":"hi"}],"role":"user"}],"generationConfig":{}}""",
            """{"contents":[{"parts":[{"text":"hi"}],"role":"user"}],"generationConfig":{}}""")
            .SetArgDisplayNames("Gemini");
    }

    [TestCaseSource(nameof(Adapters))]
    public async Task Generate_NoEffort_SendsTheRequestAsBefore(
        Func<HttpMessageHandler, IStreamingAgentModel> create, string plain, string streamed)
    {
        (await SentAsync(create, Hi(), streamed: false)).ShouldHaveSingleItem().ShouldBe(plain);
        (await SentAsync(create, Hi(), streamed: true)).ShouldHaveSingleItem().ShouldBe(streamed);
    }

    [TestCase(ReasoningEffort.Low, "low", false)]
    [TestCase(ReasoningEffort.Medium, "medium", false)]
    [TestCase(ReasoningEffort.High, "high", true)]
    public async Task Anthropic_WithEffort_SendsItAsOutputConfigEffort(ReasoningEffort effort, string wire, bool streamed)
    {
        var body = (await SentAsync(Anthropic, Hi() with { ReasoningEffort = effort }, streamed)).ShouldHaveSingleItem();

        body.ShouldContain($$"""
            "output_config":{"effort":"{{wire}}"}
            """.Trim());
        body.ShouldNotContain("thinking");
    }

    [TestCase(ReasoningEffort.Low, "low", false)]
    [TestCase(ReasoningEffort.Medium, "medium", true)]
    [TestCase(ReasoningEffort.High, "high", false)]
    public async Task OpenAI_WithEffort_SendsItAsReasoningEffort(ReasoningEffort effort, string wire, bool streamed)
    {
        var body = (await SentAsync(OpenAI, Hi() with { ReasoningEffort = effort }, streamed)).ShouldHaveSingleItem();

        body.ShouldContain($$"""
            "reasoning_effort":"{{wire}}"
            """.Trim());
    }

    [TestCase(ReasoningEffort.Low, "LOW", true)]
    [TestCase(ReasoningEffort.Medium, "MEDIUM", false)]
    [TestCase(ReasoningEffort.High, "HIGH", false)]
    public async Task Gemini_WithEffort_SendsItAsThinkingLevel(ReasoningEffort effort, string wire, bool streamed)
    {
        var body = (await SentAsync(Gemini, Hi() with { ReasoningEffort = effort }, streamed)).ShouldHaveSingleItem();

        body.ShouldContain($$"""
            "thinkingConfig":{"thinkingLevel":"{{wire}}"}
            """.Trim());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenAI_WithEffort_WhenTheServiceAsksForNone_IsRefusedAsItIs(bool streamed)
    {
        // The service's rejection names 'none' as the fix; a caller who chose an effort gets the rejection, not a
        // retry that drops the effort it chose.
        var bodies = await SentAsync(
            OpenAI, Hi() with { ReasoningEffort = ReasoningEffort.Low }, streamed,
            refusal: "Function tools with reasoning_effort are not supported for gpt-5.6-luna in /v1/chat/completions. "
                + "To use function tools, use /v1/responses or set reasoning_effort to 'none'.");

        bodies.ShouldHaveSingleItem().ShouldContain("\"reasoning_effort\":\"low\"");
    }

    [Test]
    public async Task OpenAI_EffortAndAReasoningEffortField_IsRefusedBeforeAnyCall()
    {
        var handler = new Recording("refused by the test");
#pragma warning disable ANNKEEXP003 // a request's own fields are experimental
        var model = ((OpenAIChatAgentModel)OpenAI(handler))
            .WithRequestFields(new Dictionary<string, System.Text.Json.Nodes.JsonNode> { ["reasoning_effort"] = "minimal" });
#pragma warning restore ANNKEEXP003

        var thrown = await Should.ThrowAsync<ArgumentException>(
            () => model.GenerateAsync(Hi() with { ReasoningEffort = ReasoningEffort.High }).WaitAsync(TimeSpan.FromSeconds(10)));

        thrown.Message.ShouldContain(nameof(AgentRequest.ReasoningEffort));
        handler.Bodies.ShouldBeEmpty();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OpenAI_ReasoningEffortField_WhenTheServiceAsksForNone_IsRefusedAsItIs(bool streamed)
    {
        // The field would be written over the retry's 'none', so a retry could only send the same body again.
#pragma warning disable ANNKEEXP003 // a request's own fields are experimental
        var request = Hi() with
        {
            RequestFields = new Dictionary<string, System.Text.Json.Nodes.JsonNode> { ["reasoning_effort"] = "low" }
        };
#pragma warning restore ANNKEEXP003

        var bodies = await SentAsync(
            OpenAI, request, streamed,
            refusal: "Function tools with reasoning_effort are not supported for gpt-5.6-luna in /v1/chat/completions. "
                + "To use function tools, use /v1/responses or set reasoning_effort to 'none'.");

        bodies.ShouldHaveSingleItem().ShouldContain("\"reasoning_effort\":\"low\"");
    }

    /// <summary>
    /// What <paramref name="create"/>'s adapter sent for <paramref name="request"/>, each call answered with a 400
    /// carrying <paramref name="refusal"/>.
    /// </summary>
    private static async Task<List<string>> SentAsync(
        Func<HttpMessageHandler, IStreamingAgentModel> create, AgentRequest request, bool streamed,
        string refusal = "refused by the test")
    {
        var handler = new Recording(refusal);
        var model = create(handler);

        await Should.ThrowAsync<Exception>(async () =>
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

        return handler.Bodies;
    }

    private static IStreamingAgentModel Anthropic(HttpMessageHandler handler) =>
        new AnthropicAgentModel(
            new AnthropicClient(new global::Anthropic.Core.ClientOptions
            {
                ApiKey = "stub-key",
                HttpClient = new HttpClient(handler),
                MaxRetries = 0
            }),
            Ananke.Abstractions.Agents.Models.Anthropic.Sonnet5);

    private static IStreamingAgentModel OpenAI(HttpMessageHandler handler) =>
        new OpenAIChatAgentModel(new ChatClient("gpt-5.6-luna", new ApiKeyCredential("stub-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("https://contoso.example.invalid/openai/v1/"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0)
        }));

    private static IStreamingAgentModel Gemini(HttpMessageHandler handler) =>
        new GeminiAgentModel(
            new Client(apiKey: "stub-key", clientOptions: new global::Google.GenAI.Types.ClientOptions { HttpClientFactory = () => new HttpClient(handler) }),
            Ananke.Abstractions.Agents.Models.Google.Gemini35FlashLite);

    private static ToolKit Echo() =>
        new ToolKit("k").AddTool("echo", "Returns a fixed payload", () => ToolResult.Ok("echoed"));

    private static AgentRequest Hi() => new() { Messages = [AgentMessage.User("hi")] };

    private sealed record Answer
    {
        public string Text { get; init; } = "";
    }

    /// <summary>Records each request's body and answers it with a 400 carrying <paramref name="message"/>.</summary>
    private sealed class Recording(string message) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":" + System.Text.Json.JsonSerializer.Serialize(message)
                    + ",\"type\":\"invalid_request_error\",\"code\":400,\"status\":\"INVALID_ARGUMENT\"}}",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>Fails the test if a request reaches the wire.</summary>
    private sealed class NeverCalled : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A refused request reached the wire.");
    }
}
