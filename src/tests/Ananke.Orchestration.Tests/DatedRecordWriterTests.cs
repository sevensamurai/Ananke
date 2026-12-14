using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Embeddings;

#pragma warning disable ANNKEEXP004

namespace Ananke.Orchestration.Tests;

/// <summary><see cref="DatedRecordWriterCases"/> on <see cref="InMemoryKnowledgeStore"/>.</summary>
[TestFixture]
public class DatedRecordWriterTests : DatedRecordWriterCases
{
    protected override IListableKnowledgeStore NewStore(IEmbeddingModel embedder) => new InMemoryKnowledgeStore(embedder);
}
