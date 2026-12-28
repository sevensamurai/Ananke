using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class MusiqueLanesTests
{
    // Ten search results, best first. The first four share rare tags with each other and with paragraphs search never
    // found, so blended scores would reorder them; "far" is linked to the first result alone, "near" to the second.
    private static readonly List<KnowledgeChunk> Hybrid = [.. Enumerable.Range(0, 10).Select(i => new KnowledgeChunk
    {
        Id = $"h{i}:chunk:0",
        Text = "",
        Score = 1f / (60 + i),
        Metadata = new Dictionary<string, string> { ["source"] = $"h{i}" },
    })];

    private static Dictionary<string, List<MusiqueTags.Tag>> Tags()
    {
        var tags = Enumerable.Range(0, 10).ToDictionary(i => $"h{i}", i => new List<MusiqueTags.Tag> { new($"own{i}", "person") }, StringComparer.Ordinal);
        tags["h0"].AddRange([new("Ada", "person"), new("Oslo", "place")]);
        tags["h1"].AddRange([new("Ada", "person"), new("Lima", "place"), new("Rome", "place")]);
        tags["h3"].AddRange([new("Oslo", "place"), new("1998", "date")]);
        tags["h7"].Add(new("Lima", "place"));
        tags["far"] = [new("Oslo", "place"), new("Ada", "person")];
        tags["near"] = [new("Lima", "place"), new("Rome", "place"), new("1998", "date")];
        tags["lone"] = [new("own9", "person")];
        return tags;
    }

    [Test]
    public async Task SixAsync_AnyLayoutAndLinks_KeepsHybridsFirstResultsInHybridsOrder()
    {
        var tags = Tags();
        foreach (var cutOff in new[] { 3, 10 })
        {
            var graph = await MusiqueSpike.LinksAsync(tags, cutOff, CancellationToken.None);
            var activation = await MusiqueSpike.ActivationAsync(Hybrid, graph, hops: 1, seeds: 10, CancellationToken.None);
            activation.Keys.ShouldContain("h3");

            var fourTwo = await MusiqueLanes.SixAsync("lanes_4_2", Hybrid, activation, graph, CancellationToken.None);
            var threeThree = await MusiqueLanes.SixAsync("lanes_3_3", Hybrid, activation, graph, CancellationToken.None);
            var each = await MusiqueLanes.SixAsync("lanes_each_3", Hybrid, activation, graph, CancellationToken.None);

            fourTwo.Take(4).ShouldBe(["h0", "h1", "h2", "h3"]);
            threeThree.Take(3).ShouldBe(["h0", "h1", "h2"]);
            each.Where((_, i) => i % 2 == 0).ShouldBe(["h0", "h1", "h2"]);
            foreach (var six in new[] { fourTwo, threeThree, each })
            {
                six.Count.ShouldBe(6);
                six.ShouldBeUnique();
                six.Skip(3).ShouldNotContain("h0");
            }
            fourTwo.Skip(4).ShouldBe(MusiqueLanes.LinkLane(activation, ["h0", "h1", "h2", "h3"]).Take(2));
            threeThree.Skip(3).ShouldBe(MusiqueLanes.LinkLane(activation, ["h0", "h1", "h2"]).Take(3));
        }
    }

    [Test]
    public async Task SixAsync_EachOfTheFirstThree_IsFollowedByItsMostStronglyLinkedParagraph()
    {
        var graph = await MusiqueSpike.LinksAsync(Tags(), cutOff: 10, CancellationToken.None);
        var activation = await MusiqueSpike.ActivationAsync(Hybrid, graph, hops: 1, seeds: 10, CancellationToken.None);

        var each = await MusiqueLanes.SixAsync("lanes_each_3", Hybrid, activation, graph, CancellationToken.None);

        // h0 shares two tags with "far", h1 two with "near"; h2 links to nothing, so it takes the link lane's next.
        each[1].ShouldBe("far");
        each[3].ShouldBe("near");
        each[5].ShouldBe(MusiqueLanes.LinkLane(activation, ["h0", "h1", "h2"]).First(s => s is not ("far" or "near")));
    }
}
