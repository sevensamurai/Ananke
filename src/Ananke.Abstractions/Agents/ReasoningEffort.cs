namespace Ananke.Abstractions.Agents;

/// <summary>
/// How hard a model reasons before it answers (<see cref="AgentRequest.ReasoningEffort"/>). Each adapter writes it as
/// its provider's own setting: Anthropic's <c>output_config.effort</c>, OpenAI's <c>reasoning_effort</c>, Gemini's
/// thinking level.
/// </summary>
public enum ReasoningEffort
{
    /// <summary>The least reasoning: fewer thinking tokens, a faster and cheaper reply.</summary>
    Low,

    /// <summary>Between <see cref="Low"/> and <see cref="High"/>.</summary>
    Medium,

    /// <summary>The most reasoning this setting reaches.</summary>
    High
}
