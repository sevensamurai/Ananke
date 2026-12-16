using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ananke.Abstractions.Agents;
using Ananke.Design;
using Ananke.Orchestration.Anthropic;
using Anthropic;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// <see cref="AnthropicAgentModel"/>'s prompt caching: the request asks for automatic caching only when the model was
/// created with it, and the cache reads and writes Anthropic reports come back in <see cref="TokenUsage"/>, on plain
/// and streamed calls.
/// </summary>
[TestFixture]
public sealed class AnthropicPromptCachingTests
{
    private const string Plain = """{"model":"claude-sonnet-5-5","max_tokens":16384,"messages":[{"role":"user","content":"hi"}]}""";

    private const string WithCache =
        """{ "input_tokens": 10, "cache_read_input_tokens": 1000, "cache_creation_input_tokens": 200, "output_tokens": 7 }""";

    private const string NoCache = """{ "input_tokens": 10, "output_tokens": 7 }""";

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_PromptCachingOn_AsksForAutomaticCachingAtTheTopLevel(bool streamed)
    {
        var handler = new Answering(NoCache);

        await Call(Model(handler, promptCaching: true), streamed);

        using var body = JsonDocument.Parse(handler.Bodies.ShouldHaveSingleItem());
        body.RootElement.GetProperty("cache_control").GetRawText().ShouldBe("""{"type":"ephemeral"}""");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Create_ResolvedWithPromptCaching_AsksForAutomaticCachingAsTheConstructorDoes(bool promptCaching)
    {
        var handler = new Answering(NoCache);
        using var server = new LocalServer(handler);
        var manifest = WorkflowManifest.Parse([
            "name: test",
            "models:",
            "  main:",
            "    provider: anthropic",
            $"    model: {Models.Anthropic.Sonnet55}",
            $"    endpoint: {server.Endpoint}",
            "jobs:",
            "connections:",
        ]);
        var resolver = promptCaching
            ? new ModelResolver().Register("anthropic", "Anthropic",
                (key, model, endpoint) => AnthropicAgentModel.Create(key, model, endpoint, promptCaching: true))
            : new ModelResolver().Register("anthropic", "Anthropic", AnthropicAgentModel.Create);

        var resolved = resolver.Resolve(manifest, key => key == "Anthropic:ApiKey" ? "stub-key" : null)["main"];
        await Call(resolved.ShouldBeOfType<AnthropicAgentModel>(), streamed: false);

        using var body = JsonDocument.Parse(handler.Bodies.ShouldHaveSingleItem());
        body.RootElement.TryGetProperty("cache_control", out var cacheControl).ShouldBe(promptCaching);
        if (promptCaching)
            cacheControl.GetRawText().ShouldBe("""{"type":"ephemeral"}""");
    }

    [Test]
    public async Task Generate_PromptCachingOff_SendsTheRequestAsBefore()
    {
        var plain = new Answering(NoCache);
        var streamed = new Answering(NoCache);

        await Call(Model(plain, promptCaching: false), streamed: false);
        await Call(Model(streamed, promptCaching: false), streamed: true);

        plain.Bodies.ShouldHaveSingleItem().ShouldBe(Plain);
        streamed.Bodies.ShouldHaveSingleItem().ShouldBe(Plain[..^1] + ""","stream":true}""");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_UsageWithCacheReadsAndWrites_CarriesThemInsideInputTokens(bool streamed)
    {
        var usage = (await Call(Model(new Answering(WithCache), promptCaching: true), streamed)).Usage.ShouldNotBeNull();

        usage.InputTokens.ShouldBe(1210);
        usage.CachedInputTokens.ShouldBe(1000);
        usage.CacheWriteTokens.ShouldBe(200);
        usage.OutputTokens.ShouldBe(7);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_UsageWithNoCacheCounts_LeavesThemNull(bool streamed)
    {
        var usage = (await Call(Model(new Answering(NoCache)), streamed)).Usage.ShouldNotBeNull();

        usage.InputTokens.ShouldBe(10);
        usage.CachedInputTokens.ShouldBeNull();
        usage.CacheWriteTokens.ShouldBeNull();
    }

    private static async Task<AgentResponse> Call(AnthropicAgentModel model, bool streamed)
    {
        var request = new AgentRequest { Messages = [AgentMessage.User("hi")] };
        if (!streamed)
            return await model.GenerateAsync(request).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        AgentResponse? completed = null;
        await foreach (var chunk in model.GenerateStreamAsync(request)
            .WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token).ConfigureAwait(false))
            completed = chunk.CompletedResponse ?? completed;

        return completed.ShouldNotBeNull();
    }

    private static AnthropicAgentModel Model(HttpMessageHandler handler, bool promptCaching = false) =>
        new(
            new AnthropicClient(new global::Anthropic.Core.ClientOptions
            {
                ApiKey = "stub-key",
                HttpClient = new HttpClient(handler),
                MaxRetries = 0
            }),
            Models.Anthropic.Sonnet55,
            promptCaching: promptCaching);

    /// <summary>
    /// A server on a free local port that answers each request through the handler it is given, for a model made by
    /// <see cref="AnthropicAgentModel.Create(string, string, Uri?, bool)"/>, which builds its own HTTP client.
    /// </summary>
    private sealed class LocalServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly HttpMessageInvoker _invoker;

        public LocalServer(HttpMessageHandler handler)
        {
            _invoker = new HttpMessageInvoker(handler);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Endpoint = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(Endpoint.ToString());
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public Uri Endpoint { get; }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                using var reader = new StreamReader(context.Request.InputStream);
                using var request = new HttpRequestMessage(HttpMethod.Post, context.Request.Url)
                {
                    Content = new StringContent(await reader.ReadToEndAsync().ConfigureAwait(false), Encoding.UTF8, "application/json")
                };
                using var response = await _invoker.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                await response.Content.CopyToAsync(context.Response.OutputStream).ConfigureAwait(false);
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Close();
            _invoker.Dispose();
        }
    }

    /// <summary>
    /// Records each request body and answers "ok" with <paramref name="usage"/>: whole, or as a stream whose
    /// <c>message_start</c> carries it and whose <c>message_delta</c> carries the output count only.
    /// </summary>
    private sealed class Answering(string usage) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Bodies.Add(body);

            using var parsed = JsonDocument.Parse(usage);
            var output = parsed.RootElement.GetProperty("output_tokens").GetInt32();
            var message = """{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","stop_sequence":null,""";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = body.Contains("\"stream\":true", StringComparison.Ordinal)
                    ? new StringContent(
                        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":" + message
                        + "\"content\":[],\"stop_reason\":null,\"usage\":" + usage + "}}\n\n"
                        + "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n"
                        + "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}\n\n"
                        + "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n"
                        + "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},"
                        + "\"usage\":{\"output_tokens\":" + output + "}}\n\n"
                        + "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
                        Encoding.UTF8, "text/event-stream")
                    : new StringContent(
                        message + "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\",\"usage\":" + usage + "}",
                        Encoding.UTF8, "application/json")
            };
        }
    }
}
