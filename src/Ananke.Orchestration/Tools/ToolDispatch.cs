using System.Text.Json;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Tools;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Jobs;
using Microsoft.Extensions.Logging;

namespace Ananke.Orchestration.Tools;

/// <summary>
/// The one place a tool call is parsed and invoked. A malformed argument or a delegate that
/// throws becomes a <see cref="ToolResult.Error(string)"/> the model can see and correct,
/// instead of failing the run outright.
/// </summary>
internal static class ToolDispatch
{
    /// <summary>
    /// The answer to a call, within a turn, that already returned a non-retryable error
    /// (<see cref="FatalKey"/>): the tool loops do not run it again.
    /// </summary>
    public const string NotRunAfterFatal = "Not executed: this tool returned a permanent error earlier in this turn.";

    /// <summary>
    /// A call's tool and its arguments with the keys of every object in order and no whitespace, so the
    /// same call reads the same however it is written.
    /// </summary>
    public static string CallKey(AgentToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments);

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return call.FunctionName + "\n" + string.Join("\n", doc.RootElement.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => p.Name + "=" + Canonical(p.Value)));
        }
        catch (JsonException)
        {
        }
        catch (InvalidOperationException)
        {
            // A string that does not read as text (a lone surrogate escape): the arguments as written.
        }

        return call.FunctionName + "\n" + call.Arguments;
    }

    /// <summary>A JSON value with the keys of every object in order, no whitespace and strings escaped one way.</summary>
    private static string Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", value.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", value.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.String => JsonSerializer.Serialize(value.GetString()),
        _ => value.GetRawText()
    };

    /// <summary>
    /// What a call that returned a non-retryable error is held by for the rest of the turn: a call to a
    /// tool in <paramref name="tools"/> by the tool and its arguments (<see cref="CallKey"/>), so the same
    /// call is not run again and one with other arguments is; a call to a tool that does not exist by
    /// its name alone, since it is unknown whatever its arguments.
    /// </summary>
    public static string FatalKey(AgentToolCall call, IReadOnlyDictionary<string, ToolDefinition>? tools) =>
        tools?.ContainsKey(call.FunctionName) == true ? CallKey(call) : call.FunctionName;

    /// <summary>
    /// Runs one call the model asked for: looks the tool up in <paramref name="tools"/>, parses its
    /// arguments and invokes it, or reports it as unknown through <see cref="UnknownTools.ReportAsync"/>. Returns the result, the tool it reached (none when
    /// the arguments were malformed or the tool is unknown), and whether the arguments were malformed.
    /// </summary>
    public static async Task<(ToolResult Result, ToolDefinition? Tool, bool Malformed)> DispatchAsync(
        AgentToolCall call,
        IReadOnlyDictionary<string, ToolDefinition> tools,
        IHallucinationObserver? observer,
        string? kitName,
        string agentId,
        string episodeId,
        TimeProvider timeProvider,
        CancellationToken ct,
        ILogger? logger = null)
    {
        // The tool is looked up before its arguments are parsed: a call to a tool that does not
        // exist is reported as unknown whatever its arguments, never as one to re-emit.
        if (!tools.TryGetValue(call.FunctionName, out var tool))
        {
            var unknown = await UnknownTools.ReportAsync(
                observer, call.FunctionName, kitName, agentId, episodeId, timeProvider, ct).ConfigureAwait(false);
            return (unknown, null, false);
        }

        if (!TryParseArguments(call.Arguments, call.FunctionName, out var args, out var parseError))
            return (parseError, null, true);

        return (await InvokeAsync(tool, args, ct, logger).ConfigureAwait(false), tool, false);
    }

    /// <summary>
    /// Parses a tool call's raw JSON arguments. Missing or whitespace-only arguments are treated
    /// as none. Arguments that do not parse, or that parse to something other than a JSON object,
    /// are reported as a retryable <see cref="ToolResult.Error(string)"/> rather than thrown.
    /// </summary>
    public static bool TryParseArguments(
        string? arguments,
        string toolName,
        out IReadOnlyDictionary<string, object?> args,
        out ToolResult error)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            args = new Dictionary<string, object?>();
            error = default!;
            return true;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(arguments);
        }
        catch (JsonException)
        {
            args = null!;
            error = ToolResult.Error(
                $"Invalid JSON arguments for '{toolName}'. Re-emit the call with a JSON object.");
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                args = null!;
                error = ToolResult.Error(
                    $"Invalid JSON arguments for '{toolName}'. Re-emit the call with a JSON object.");
                return false;
            }

            var dict = new Dictionary<string, object?>();
            foreach (var prop in doc.RootElement.EnumerateObject())
                dict[prop.Name] = prop.Value.Clone();
            args = dict;
            error = default!;
            return true;
        }
    }

    /// <summary>
    /// Runs a tool's delegate, turning anything it throws into a <see cref="ToolResult.Error(string)"/>
    /// the model can see and correct, rather than failing the whole job. Cancellation, and the
    /// exceptions that exist to unwind the run itself, are never caught: a guardrail, an interrupted
    /// sub-flow, and a model the tool called that repeated itself or ran out of time
    /// (<see cref="TerminalProviderError.IsRepeatOrTimeout"/>), wrapped or not.
    /// </summary>
    /// <remarks>
    /// An error that only reads like a depleted account is still the tool's to report: the service a
    /// tool calls is not the model provider, and its quota does not end the run.
    /// </remarks>
    public static async Task<ToolResult> InvokeAsync(
        ToolDefinition tool,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct,
        ILogger? logger = null)
    {
        try
        {
            return await tool.ExecuteAsync(args, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (GuardrailException) { throw; }
        catch (SubFlowInterruptedException) { throw; }
        catch (Exception ex) when (TerminalProviderError.IsRepeatOrTimeout(ex)) { throw; }
        catch (ArgumentException ex)
        {
            logger?.LogWarning(ex, "Tool '{Tool}' rejected its arguments", tool.Name);
            return ToolResult.Error(
                $"Tool '{tool.Name}' rejected its arguments: {ex.Message} Re-emit the call with corrected arguments.");
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Tool '{Tool}' failed", tool.Name);
            return ToolResult.Error($"Tool '{tool.Name}' failed: {ex.Message}");
        }
    }
}
