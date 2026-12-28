using System.Diagnostics.CodeAnalysis;

namespace Ananke.Orchestration.Knowledge.Entities;

/// <summary>
/// How much text one call of <see cref="ModelEntityReader"/> reads, in tokens estimated from characters (four to a
/// token, a passage's title and text counted).
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record ModelEntityReaderOptions
{
    /// <summary>
    /// A call holds passages of other sources only while it is below this size. Default <c>1000</c>; at most
    /// <see cref="MaxTokens"/>.
    /// </summary>
    public int MinTokens { get; init; } = 1000;

    /// <summary>
    /// A call holds no more than this, unless one passage alone is larger: passages are never cut. Default <c>2000</c>.
    /// </summary>
    public int MaxTokens { get; init; } = 2000;
}
