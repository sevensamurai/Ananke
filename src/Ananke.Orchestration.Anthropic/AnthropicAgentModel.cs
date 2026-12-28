using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Ananke.Abstractions.Agents;

namespace Ananke.Orchestration.Anthropic;

public sealed class AnthropicAgentModel : IStreamingAgentModel
{
    private readonly AnthropicClient _client;
    private readonly string _model;
    private readonly int _maxTokens;
    private readonly bool _promptCaching;

    /// <param name="client">The Anthropic client the calls go through.</param>
    /// <param name="model">Model name (e.g. <c>"claude-sonnet-5-5"</c>).</param>
    /// <param name="maxTokens">The output limit of a request that sets none.</param>
    /// <param name="promptCaching">
    /// Asks for Anthropic's automatic prompt caching on every request, so a prefix repeated within the cache's lifetime is
    /// read from the cache at a lower rate than input; writing it costs more than input. Off by default.
    /// </param>
    public AnthropicAgentModel(
        AnthropicClient client, string model = Models.Anthropic.Starred, int maxTokens = 16384, bool promptCaching = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _client = client;
        _model = model;
        _maxTokens = maxTokens;
        _promptCaching = promptCaching;
    }

    /// <summary>
    /// Creates an <see cref="AnthropicAgentModel"/> from an API key, model name, and optional
    /// custom endpoint. Use <paramref name="endpoint"/> for Anthropic-compatible providers such as
    /// Moonshot/Kimi or Zhipu/GLM. Convenience factory for use with <c>ModelResolver</c>
    /// or standalone construction.
    /// A request's <see cref="AgentRequest.ResponseFormat"/> is sent as Anthropic's structured output
    /// format only, so an endpoint that does not read it gives a reply held to no schema.
    /// </summary>
    /// <param name="apiKey">API key for the target endpoint.</param>
    /// <param name="model">Model name (e.g. <c>"claude-sonnet-4-5"</c>).</param>
    /// <param name="endpoint">Custom API base URL, or <see langword="null"/> for the default Anthropic endpoint.</param>
    public static AnthropicAgentModel Create(string apiKey, string model, Uri? endpoint = null) =>
        Create(apiKey, model, endpoint, promptCaching: false);

    /// <summary>
    /// Creates an <see cref="AnthropicAgentModel"/> as <see cref="Create(string, string, Uri?)"/> does, with prompt
    /// caching on or off. Registered with <c>ModelResolver</c> through a lambda:
    /// <c>(key, model, endpoint) =&gt; AnthropicAgentModel.Create(key, model, endpoint, promptCaching: true)</c>.
    /// </summary>
    /// <param name="apiKey">API key for the target endpoint.</param>
    /// <param name="model">Model name (e.g. <c>"claude-sonnet-4-5"</c>).</param>
    /// <param name="endpoint">Custom API base URL, or <see langword="null"/> for the default Anthropic endpoint.</param>
    /// <param name="promptCaching">
    /// Asks for automatic prompt caching on every request, as the constructor's <c>promptCaching</c> does.
    /// </param>
    public static AnthropicAgentModel Create(string apiKey, string model, Uri? endpoint, bool promptCaching)
    {
        var options = endpoint is not null
            ? new ClientOptions { ApiKey = apiKey, BaseUrl = endpoint.ToString() }
            : new ClientOptions { ApiKey = apiKey };

        var client = new AnthropicClient(options);
        return new AnthropicAgentModel(client, model, promptCaching: promptCaching);
    }

    public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
    {
        var parameters = BuildParameters(request);
        var message = await _client.Messages.Create(parameters, ct);

        return MapMessage(message);
    }

    public async IAsyncEnumerable<AgentStreamChunk> GenerateStreamAsync(
        AgentRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var parameters = BuildParameters(request);

        var fullText = new StringBuilder();
        var toolCallBuilders = new Dictionary<long, (string id, string name, StringBuilder args)>();

        // Reasoning arrives split across events: the block is declared at ContentBlockStart, its
        // text accumulates over thinking deltas, and its signature lands as a *separate* delta
        // afterwards (Anthropic 12.39.0). So a ReasoningPart is only well-formed once the stream
        // has moved past the block — which is why parts are assembled at the end rather than
        // emitted incrementally.
        var streamBlocks = new SortedDictionary<long, StreamBlock>();

        long streamInputTokens = 0, streamOutputTokens = 0;
        long? streamCacheReadTokens = null, streamCacheWriteTokens = null;
        string? stopReason = null;

        await foreach (var evt in _client.Messages.CreateStreaming(parameters, ct))
        {
            // The start event carries the input counts, cache reads and writes among them.
            if (evt.TryPickStart(out var msgStart) && msgStart.Message.Usage is { } startUsage)
            {
                streamInputTokens = startUsage.InputTokens;
                streamCacheReadTokens = startUsage.CacheReadInputTokens;
                streamCacheWriteTokens = startUsage.CacheCreationInputTokens;
            }

            // The delta event carries the output count, and the input counts again where the service sends them.
            if (evt.TryPickDelta(out var msgDelta))
            {
                if (msgDelta.Usage is { } deltaUsage)
                {
                    streamOutputTokens = deltaUsage.OutputTokens;
                    streamInputTokens = deltaUsage.InputTokens ?? streamInputTokens;
                    streamCacheReadTokens = deltaUsage.CacheReadInputTokens ?? streamCacheReadTokens;
                    streamCacheWriteTokens = deltaUsage.CacheCreationInputTokens ?? streamCacheWriteTokens;
                }

                stopReason = msgDelta.Delta.StopReason?.Raw() ?? stopReason;
            }

            if (evt.TryPickContentBlockStart(out var blockStart))
            {
                if (blockStart.ContentBlock.TryPickToolUse(out var toolUse))
                {
                    toolCallBuilders[blockStart.Index] = (toolUse.ID, toolUse.Name, new StringBuilder());
                }
                else if (blockStart.ContentBlock.TryPickThinking(out var thinkingBlock))
                {
                    var block = GetOrAddBlock(streamBlocks, blockStart.Index, StreamBlockKind.Reasoning);
                    block.Text.Append(thinkingBlock.Thinking);
                    block.Signature ??= thinkingBlock.Signature;
                }
                else if (blockStart.ContentBlock.TryPickRedactedThinking(out var redactedBlock))
                {
                    var block = GetOrAddBlock(streamBlocks, blockStart.Index, StreamBlockKind.RedactedReasoning);
                    block.Text.Append(redactedBlock.Data);
                }
            }
            else if (evt.TryPickContentBlockDelta(out var blockDelta))
            {
                if (blockDelta.Delta.TryPickText(out var textDelta))
                {
                    fullText.Append(textDelta.Text);
                    GetOrAddBlock(streamBlocks, blockDelta.Index, StreamBlockKind.Text).Text.Append(textDelta.Text);
                    yield return new AgentStreamChunk { TextDelta = textDelta.Text };
                }
                else if (blockDelta.Delta.TryPickThinking(out var thinkingDelta))
                {
                    GetOrAddBlock(streamBlocks, blockDelta.Index, StreamBlockKind.Reasoning)
                        .Text.Append(thinkingDelta.Thinking);
                }
                else if (blockDelta.Delta.TryPickSignature(out var signatureDelta))
                {
                    // Arrives after the thinking text it belongs to, keyed by the same block index.
                    GetOrAddBlock(streamBlocks, blockDelta.Index, StreamBlockKind.Reasoning)
                        .Signature = signatureDelta.Signature;
                }
                else if (blockDelta.Delta.TryPickInputJson(out var jsonDelta))
                {
                    if (toolCallBuilders.TryGetValue(blockDelta.Index, out var builder))
                        builder.args.Append(jsonDelta.PartialJson);
                }
            }
        }

        var toolCalls = toolCallBuilders.Count > 0
            ? toolCallBuilders.Values
                .Select(tc => new AgentToolCall(tc.id, tc.name, tc.args.ToString()))
                .ToList()
            : null;

        yield return new AgentStreamChunk
        {
            CompletedResponse = new AgentResponse
            {
                Text = fullText.Length > 0 ? fullText.ToString() : null,
                Parts = BuildStreamParts(streamBlocks),
                ToolCalls = toolCalls,
                Usage = (streamInputTokens > 0 || streamOutputTokens > 0 || streamCacheReadTokens > 0 || streamCacheWriteTokens > 0)
                    ? MapUsage(streamInputTokens, streamOutputTokens, streamCacheReadTokens, streamCacheWriteTokens)
                    : null,
                StopReason = MapStopReason(stopReason)
            }
        };
    }

    /// <summary>Anthropic's <c>stop_reason</c>, by the wire value the API documents.</summary>
    private static AgentStopReason MapStopReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => AgentStopReason.EndTurn,
        "tool_use" => AgentStopReason.ToolCalls,
        "max_tokens" => AgentStopReason.MaxTokens,
        "refusal" => AgentStopReason.Refusal,
        _ => AgentStopReason.Unknown
    };

    private enum StreamBlockKind { Text, Reasoning, RedactedReasoning }

    private sealed class StreamBlock(StreamBlockKind kind)
    {
        public StreamBlockKind Kind { get; } = kind;
        public StringBuilder Text { get; } = new();
        public string? Signature { get; set; }
    }

    private static StreamBlock GetOrAddBlock(
        SortedDictionary<long, StreamBlock> blocks, long index, StreamBlockKind kind)
    {
        if (blocks.TryGetValue(index, out var existing))
            return existing;

        var created = new StreamBlock(kind);
        blocks[index] = created;
        return created;
    }

    /// <summary>
    /// Assembles the streamed blocks into <see cref="AgentResponse.Parts"/>, in the block order the
    /// provider sent them.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="null"/> for a purely textual response. That isD1: parts
    /// are required only when the response carries something that is not a <see cref="TextPart"/>,
    /// so a plain text reply keeps letting <see cref="AgentResponse.Text"/> carry it rather than
    /// paying for a wrapper that adds nothing.
    /// </remarks>
    /// <summary>
    /// AppliesD1 to an assembled part list: a purely textual response leaves
    /// <c>Parts</c> null and lets <c>Text</c> carry it.
    /// </summary>
    /// <remarks>
    /// <see cref="GenerateStreamAsync"/>'s <c>BuildStreamParts</c> applies the same rule, so a
    /// text-only reply has <c>Parts = null</c> on both paths — wrapping text in a part carries
    /// nothing <c>Text</c> does not.
    /// </remarks>
    private static IReadOnlyList<ContentPart>? PartsOrNull(List<ContentPart> parts) =>
        parts.Count == 0 || parts.TrueForAll(p => p is TextPart) ? null : parts;

    private static IReadOnlyList<ContentPart>? BuildStreamParts(SortedDictionary<long, StreamBlock> blocks)
    {
        if (blocks.Count == 0 || blocks.Values.All(b => b.Kind == StreamBlockKind.Text))
            return null;

        var parts = new List<ContentPart>();
        foreach (var block in blocks.Values)
        {
            var text = block.Text.ToString();
            switch (block.Kind)
            {
                case StreamBlockKind.Text when text.Length > 0:
                    parts.Add(new TextPart(text));
                    break;
                case StreamBlockKind.Reasoning:
                    parts.Add(new ReasoningPart(text) { Signature = block.Signature });
                    break;
                case StreamBlockKind.RedactedReasoning:
                    parts.Add(new ReasoningPart(text) { IsRedacted = true });
                    break;
            }
        }

        return parts.Count > 0 ? parts : null;
    }

    private static AgentResponse MapMessage(Message message)
    {
        var toolCalls = new List<AgentToolCall>();
        var textBuilder = new StringBuilder();
        var responseParts = new List<ContentPart>();

        foreach (var block in message.Content)
        {
            block.Match<object?>(
                t =>
                {
                    if (t.Text is { Length: > 0 })
                    {
                        if (textBuilder.Length > 0) textBuilder.Append('\n');
                        textBuilder.Append(t.Text);
                        responseParts.Add(new TextPart(t.Text));
                    }
                    return null;
                },
                t =>
                {
                    if (t.Thinking is { Length: > 0 })
                        responseParts.Add(new ReasoningPart(t.Thinking)
                        {
                            Signature = t.Signature is { Length: > 0 } ? t.Signature : null
                        });
                    return null;
                },
                t =>
                {
                    if (t.Data is { Length: > 0 })
                        responseParts.Add(new ReasoningPart(t.Data) { IsRedacted = true });
                    return null;
                },
                t => { toolCalls.Add(new AgentToolCall(t.ID, t.Name, ToJsonString(t.Input))); return null; },
                _ => null,
                _ => null,
                _ => null,
                _ => null,
                _ => null,
                _ => null,
                _ => null,
                _ => null);
        }

        var text = textBuilder.Length > 0 ? textBuilder.ToString() : null;

        return new AgentResponse
        {
            Text = text,
            Parts = PartsOrNull(responseParts),
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
            StopReason = MapStopReason(message.StopReason?.Raw()),
            Usage = message.Usage is { } usage
                ? MapUsage(usage.InputTokens, usage.OutputTokens, usage.CacheReadInputTokens, usage.CacheCreationInputTokens)
                : null
        };
    }

    /// <summary>
    /// Anthropic's usage as a <see cref="TokenUsage"/>. Anthropic's <c>input_tokens</c> leaves out the tokens read from
    /// and written to the cache, so <see cref="TokenUsage.InputTokens"/> adds them back; a cache count of zero is
    /// reported as none.
    /// </summary>
    private static TokenUsage MapUsage(long input, long output, long? cacheRead, long? cacheWrite) => new()
    {
        InputTokens = (int)(input + (cacheRead ?? 0) + (cacheWrite ?? 0)),
        OutputTokens = (int)output,
        CachedInputTokens = cacheRead > 0 ? (int)cacheRead : null,
        CacheWriteTokens = cacheWrite > 0 ? (int)cacheWrite : null
    };

    private MessageCreateParams BuildParameters(AgentRequest request)
    {
#pragma warning disable ANNKEEXP003 // a request's own fields are experimental
        request.ThrowIfRequestFields("The Anthropic adapter");
#pragma warning restore ANNKEEXP003

        IReadOnlyList<ToolUnion>? tools = request.Tools is { Count: > 0 }
            ? request.Tools.Select<AgentTool, ToolUnion>(t => new Tool
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = JsonSerializer.Deserialize<InputSchema>(t.ParametersJsonSchema)!
            }).ToList()
            : null;

        var parameters = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = request.MaxOutputTokens ?? _maxTokens,
            Messages = MapMessages(request),
            Tools = tools
        };

        if (request.SystemPrompt is not null)
            parameters = parameters with { System = request.SystemPrompt };

        // Only when set: null must reach the provider as "absent", not as 0.
        //
        // Anthropic deprecated sampling parameters — temperature, top_p and top_k — on **Opus 4.7
        // and later**. The SDK's obsolete message describes a softer rule than the service applies:
        // rejection is by **presence, not value**, so sending temperature at all is a 400 on those
        // models even when the value is 1.0. Sonnet 5 and later and Haiku 5.5 reject non-default values.
        // Opus 4.6 and below, Sonnet 4.6 and Haiku 4.5 still accept [0, 1].
        //
        // Passed through anyway, deliberately. The caller asked for a temperature and Anthropic is
        // entitled to refuse it; swallowing it here would mean a request that quietly did something
        // other than what it said, which is worse than a 400 that names the problem. The default is
        // null, so nothing is sent unless a caller opts in — which is the correct wire shape for
        // Opus 4.7+.
#pragma warning disable CS0618 // Deprecated by Anthropic; passed through so refusal is visible, not silent.
        if (request.Temperature is { } temperature)
            parameters = parameters with { Temperature = temperature };
#pragma warning restore CS0618

        // Effort only, never a thinking setting: current Claude models think by default, and effort is
        // what sets how much. A level the model does not accept is the service's 400 to give.
        OutputConfig? output = null;
        if (request.ReasoningEffort is { } effort)
            output = new OutputConfig { Effort = ToEffort(effort) };

        // The schema as given: one the service does not take is the service's 400 to give.
        if (request.ResponseFormat is { } format)
            output = (output ?? new OutputConfig()) with
            {
                Format = new JsonOutputFormat { Schema = ParseJsonElementDict(format.JsonSchema) }
            };

        if (output is not null)
            parameters = parameters with { OutputConfig = output };

        // Automatic caching: the service puts the cache breakpoint on the last block it can cache and moves it as a
        // conversation grows, at its default lifetime.
        if (_promptCaching)
            parameters = parameters with { CacheControl = new CacheControlEphemeral() };

        return parameters;
    }

    private static Effort ToEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => Effort.Low,
        ReasoningEffort.Medium => Effort.Medium,
        ReasoningEffort.High => Effort.High,
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Not a reasoning effort.")
    };

    private static List<MessageParam> MapMessages(AgentRequest request)
    {
        var messages = new List<MessageParam>();

        foreach (var msg in request.Messages)
        {
            switch (msg.Role)
            {
                case AgentRole.User:
                    if (msg.Parts is { Count: > 0 })
                    {
                        var contentBlocks = new List<ContentBlockParam>(msg.Parts.Count);
                        foreach (var part in msg.Parts)
                        {
                            switch (part)
                            {
                                case TextPart text:
                                    contentBlocks.Add(new TextBlockParam(text.Text));
                                    break;
                                case ImagePart image when image.Data is not null:
                                    contentBlocks.Add(new ImageBlockParam(
                                        new Base64ImageSource
                                        {
                                            Data = Convert.ToBase64String(image.Data),
                                            MediaType = image.MimeType
                                        }));
                                    break;
                                case ImagePart image when image.Uri is not null:
                                    contentBlocks.Add(new ImageBlockParam(
                                        new UrlImageSource { Url = image.Uri.ToString() }));
                                    break;
                                case DocumentPart doc when doc.Data is not null && doc.MimeType == "application/pdf":
                                    // Base64PdfSource's media type is a fixed discriminator the SDK
                                    // sets from this constructor — it is not independently assignable.
                                    contentBlocks.Add(new DocumentBlockParam(
                                        new Base64PdfSource(Convert.ToBase64String(doc.Data))));
                                    break;
                                case DocumentPart doc when doc.Data is not null && doc.MimeType == "text/plain":
                                    contentBlocks.Add(new DocumentBlockParam(
                                        new PlainTextSource(Encoding.UTF8.GetString(doc.Data))));
                                    break;
                                case DocumentPart doc when doc.Uri is not null && doc.MimeType == "application/pdf":
                                    contentBlocks.Add(new DocumentBlockParam(
                                        new UrlPdfSource(doc.Uri.ToString())));
                                    break;
                                case DocumentPart doc:
                                    throw new NotSupportedException(
                                        $"DocumentPart with MIME type '{doc.MimeType}' is not supported by the Anthropic " +
                                        "adapter — only 'application/pdf' and 'text/plain' are supported (a URI source is " +
                                        "supported for PDF only).");
                                case ReasoningPart reasoning when reasoning.IsRedacted:
                                    contentBlocks.Add(new RedactedThinkingBlockParam(reasoning.Text));
                                    break;
                                case ReasoningPart reasoning when reasoning.Signature is { Length: > 0 }:
                                    contentBlocks.Add(new ThinkingBlockParam
                                    {
                                        Thinking = reasoning.Text,
                                        Signature = reasoning.Signature
                                    });
                                    break;
                                case ReasoningPart:
                                    // Anthropic rejects a thinking block sent back without a valid signature —
                                    // fail loudly here with a clear local exception instead of an opaque 400.
                                    throw new NotSupportedException(
                                        "ReasoningPart without a Signature is not supported by the Anthropic adapter " +
                                        "— Anthropic requires a valid signature to echo a thinking block back on a " +
                                        "later turn. Only signed, non-redacted ReasoningPart instances (or redacted " +
                                        "ones, which carry no signature) can be sent.");
                                default:
                                    throw new NotSupportedException(
                                        $"{part.GetType().Name} is not supported by the Anthropic adapter's request content mapping.");
                            }
                        }
                        messages.Add(new MessageParam
                        {
                            Role = "user",
                            Content = contentBlocks
                        });
                    }
                    else
                    {
                        messages.Add(new MessageParam
                        {
                            Role = "user",
                            Content = msg.Content!
                        });
                    }
                    break;

                case AgentRole.Assistant when msg.ToolCalls is { Count: > 0 }:
                    var toolUseBlocks = msg.ToolCalls.Select<AgentToolCall, ContentBlockParam>(tc =>
                        new ToolUseBlockParam
                        {
                            ID = tc.Id,
                            Name = tc.FunctionName,
                            Input = ParseJsonElementDict(tc.Arguments)
                        }).ToList();
                    messages.Add(new MessageParam
                    {
                        Role = "assistant",
                        Content = toolUseBlocks
                    });
                    break;

                case AgentRole.Assistant:
                    messages.Add(new MessageParam
                    {
                        Role = "assistant",
                        Content = msg.Content ?? string.Empty
                    });
                    break;

                case AgentRole.Tool:
                    messages.Add(new MessageParam
                    {
                        Role = "user",
                        Content = new List<ContentBlockParam>
                        {
                            new ToolResultBlockParam
                            {
                                ToolUseID = msg.ToolCallId!,
                                Content = msg.Content!
                            }
                        }
                    });
                    break;
            }
        }

        return messages;
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseJsonElementDict(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static string ToJsonString(object? input)
    {
        if (input is null) return "{}";
        if (input is JsonElement el) return el.GetRawText();
        return JsonSerializer.Serialize(input);
    }
}
