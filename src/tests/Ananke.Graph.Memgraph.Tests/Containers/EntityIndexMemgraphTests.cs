using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // the entity index is experimental

namespace Ananke.Graph.Memgraph.Tests.Containers;

/// <summary>
/// <see cref="EntityIndex"/> on <see cref="MemgraphKnowledgeGraph"/>, against the Memgraph that <see cref="MemgraphServer"/> starts.
/// </summary>
[TestFixture]
[Category("Containers")]
[Explicit("Starts a container. Run with: bash scripts/ci.sh --containers")]
public partial class EntityIndexMemgraphTests
{
    [Test]
    public async Task MergeAliasesAsync_OnMemgraph_LookupsFollowTheAliasesAndAPairIsNotAskedAgain()
    {
        var graph = new MemgraphKnowledgeGraph(MemgraphServer.Require());
        await graph.EnsureSchemaAsync();
        var index = new EntityIndex(graph);
        var run = Guid.NewGuid().ToString("N");
        await index.AddAsync(Read($"{run}-population", "City of Nanjing", "2010"));
        await index.AddAsync(Read($"{run}-visit", "Nanjing", "Deshin Shekpa"));
        await index.AddAsync(Read($"{run}-university", "Nanjing University"));
        await index.AddAsync(Read($"{run}-visit", "Nanjing", "Deshin Shekpa"));

        var model = new JudgeModel();
        var first = await index.MergeAliasesAsync(model);
        var second = await new EntityIndex(graph).MergeAliasesAsync(model);

        model.Asked.ShouldBe([("City of Nanjing", "Nanjing"), ("Nanjing", "Nanjing University")], ignoreOrder: true);
        (first.Calls, first.Same, first.Different, second.Pairs).ShouldBe((1, 1, 1, 0));
        (await index.PassagesOfAsync("Nanjing")).ShouldBe([$"{run}-population", $"{run}-visit"]);
        (await index.PassagesOfAsync("Nanjing University")).ShouldBe([$"{run}-university"]);
        (await index.EntitiesOfAsync($"{run}-visit")).ShouldBe([new MentionedEntity("Deshin Shekpa", 1), new MentionedEntity("Nanjing", 2)]);
        var alias = (await graph.NeighborsAsync("entity:Nanjing", "same_as")).ShouldHaveSingleItem();
        (alias.FromId, alias.ToId, alias.Provenance).ShouldBe(("entity:City of Nanjing", "entity:Nanjing", EdgeProvenance.Inferred));
    }

    private static TextEntities Read(string passageId, params string[] names) =>
        new(passageId, [.. names.Select(n => new Entity(n, "place", n))], []);

    /// <summary>Judges City of Nanjing and Nanjing one thing, every other pair two.</summary>
    private sealed partial class JudgeModel : IAgentModel
    {
        public List<(string, string)> Asked { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var answers = new JsonArray();
            foreach (Match line in PairLine().Matches(request.Messages[0].Content!))
            {
                var pair = (line.Groups[2].Value, line.Groups[3].Value);
                Asked.Add(pair);
                answers.Add(new JsonObject { ["pair"] = line.Groups[1].Value, ["same"] = pair == ("City of Nanjing", "Nanjing") });
            }
            return Task.FromResult(new AgentResponse { Text = new JsonObject { ["pairs"] = answers }.ToJsonString() });
        }

        [GeneratedRegex("^(\\d+)\\. \"(.*)\" and \"(.*)\"$", RegexOptions.Multiline)]
        private static partial Regex PairLine();
    }
}
