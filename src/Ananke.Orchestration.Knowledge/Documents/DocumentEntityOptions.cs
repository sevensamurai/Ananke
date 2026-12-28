using System.Diagnostics.CodeAnalysis;
using Ananke.Orchestration.Knowledge.Entities;

namespace Ananke.Orchestration.Knowledge.Documents;

/// <summary>
/// How <see cref="DocumentProcessor"/> reads a document's chunks into entities as it stores them: the chunks
/// <see cref="Index"/> does not hold as read are read by <see cref="Reader"/>, all of a document's in one
/// <see cref="IEntityReader.ReadPassagesAsync"/>, and each read chunk added to <see cref="Index"/>.
/// </summary>
/// <remarks>
/// The index keeps each chunk by the id the processor gives it, <c>{source}:chunk:{hash}</c>, which holds no entity a
/// store is scoped to: processors whose stores are scoped to different entities each need an index on a graph of its own,
/// or one entity's names and passages are found, counted and paired in the alias pass with another's.
/// </remarks>
/// <param name="Reader">Reads the chunks; <see cref="ModelEntityReader"/> reads them with a model, in windows.</param>
/// <param name="Index">Keeps each chunk's entities, by its id, on a knowledge graph.</param>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record DocumentEntityOptions(IEntityReader Reader, EntityIndex Index);
