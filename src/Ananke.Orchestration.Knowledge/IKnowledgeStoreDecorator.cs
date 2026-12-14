using System.Diagnostics.CodeAnalysis;
using Ananke.Orchestration.Knowledge.Documents;

namespace Ananke.Orchestration.Knowledge;

/// <summary>
/// A store that decorates another and reaches only some of its documents: those whose metadata has every key and value
/// of <see cref="Scope"/>, which it sets on every document it upserts and adds to every filter it searches, lists or
/// deletes with. <c>EntityScopedKnowledgeStore</c> implements it.
/// </summary>
/// <remarks>
/// <see cref="CompositeDocumentRecords"/> and <see cref="DocumentProcessor.Records"/> read it to tell which steps reach
/// the same documents: two stores over one <see cref="Inner"/> reach the same documents unless their scopes give one key
/// different values. Where decorators nest, the scope nearer the store wins for a key both set, as it does on upsert.
/// </remarks>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public interface IKnowledgeStoreDecorator : IKnowledgeStore
{
    /// <summary>The store this one decorates.</summary>
    IKnowledgeStore Inner { get; }

    /// <summary>The metadata every document this store reaches has in <see cref="Inner"/>; empty when it reaches all of them.</summary>
    IReadOnlyDictionary<string, string> Scope { get; }
}
