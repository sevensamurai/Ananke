using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Shouldly;

#pragma warning disable ANNKEEXP004

namespace Ananke.Orchestration.Knowledge.Tests.Documents;

/// <summary><see cref="DocumentSummarizer.AutoDescribeAsync"/>: a description from the chunks of a source.</summary>
[TestFixture]
public class DocumentSummarizerTests
{
    [Test]
    public async Task AutoDescribeAsync_ANoteStoredUnderTheSource_IsNotRead()
    {
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        await store.UpsertAsync(
        [
            new KnowledgeDocument
            {
                Id = "guide.md:chunk:0",
                Text = "guide.md OAuth token refresh",
                Metadata = new Dictionary<string, string> { ["source"] = "guide.md", [DocumentHeaderOptions.DocumentChunkKey] = "true" },
            },
            new KnowledgeDocument
            {
                Id = "guide.md:note",
                Text = "guide.md a host's own note",
                Metadata = new Dictionary<string, string> { ["source"] = "guide.md" },
            },
        ]);
        var model = new FakeAgentModel();

        var described = await new ProcessingResult(1, 1, "guide.md").AutoDescribeAsync(model, store);

        described.Description.ShouldBe("OAuth token refresh.");
        model.UserContent.ShouldBe("guide.md OAuth token refresh");
    }

    private sealed class FakeAgentModel : IAgentModel
    {
        public string? UserContent { get; private set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            UserContent = request.Messages[0].Content;
            return Task.FromResult(new AgentResponse { Text = "OAuth token refresh." });
        }
    }
}
