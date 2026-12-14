using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Tests;

namespace Ananke.Qdrant.Tests.Containers;

/// <summary><see cref="DatedRecordWriterCases"/> on <see cref="QdrantKnowledgeStore"/>.</summary>
[TestFixture]
public class QdrantDatedRecordWriterTests : DatedRecordWriterCases
{
    protected override IListableKnowledgeStore NewStore(IEmbeddingModel embedder) =>
        new QdrantKnowledgeStore(QdrantServer.Require(), embedder, QdrantServer.NewCollection("writer"), vectorSize: 64);
}
