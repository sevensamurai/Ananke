using System.Diagnostics.CodeAnalysis;

namespace Ananke.Orchestration.Knowledge.Entities;

/// <summary>
/// Reads text into the entities it names: passages at ingestion, each passage's entities apart, and one text, such as a
/// question, at search time. <see cref="ModelEntityReader"/> reads with a model.
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public interface IEntityReader
{
    /// <summary>
    /// The entities of each of <paramref name="passages"/>, one <see cref="TextEntities"/> per passage in the order
    /// given. A passage that could not be read has its <see cref="TextEntities.Error"/> set, and is not thrown.
    /// </summary>
    Task<IReadOnlyList<TextEntities>> ReadPassagesAsync(IReadOnlyList<EntityPassage> passages, CancellationToken ct = default);

    /// <summary>
    /// The entities of one text read on its own, such as a question; its <see cref="TextEntities.PassageId"/> is
    /// <see langword="null"/>.
    /// </summary>
    Task<TextEntities> ReadTextAsync(string text, CancellationToken ct = default);
}

/// <summary>A passage to read: its id, the source (document) it is part of, that source's title, and its text.</summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record EntityPassage(string Id, string Source, string Title, string Text);

/// <summary>
/// An entity a text names: <see cref="Name"/> is what the thing is called (<c>Nanjing</c>), <see cref="Quote"/> how
/// this text writes it (<c>City of Nanjing</c>), character for character.
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record Entity(string Name, string Kind, string Quote);

/// <summary>
/// What a read found in one text: the passage's id (<see langword="null"/> for a text read on its own), the entities
/// kept, those dropped because their quote is not in the text or their name or kind is missing, and, when the text
/// could not be read at all, why.
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record TextEntities(string? PassageId, IReadOnlyList<Entity> Entities, IReadOnlyList<Entity> Dropped, string? Error = null);
