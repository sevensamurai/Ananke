using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // the entity reader is experimental

namespace Ananke.Orchestration.Knowledge.Tests.Entities;

[TestFixture]
public class ModelEntityReaderWindowsTests
{
    /// <summary>A passage of <paramref name="tokens"/> estimated tokens (four characters each), with no title.</summary>
    private static EntityPassage Passage(string id, string source, int tokens) => new(id, source, "", new string('x', tokens * 4));

    private static string[][] Ids(IReadOnlyList<IReadOnlyList<EntityPassage>> windows) =>
        [.. windows.Select(w => w.Select(p => p.Id).ToArray())];

    [Test]
    public void Windows_MixedSources_OneSourceFirstAndAnotherOnlyToReachTheMinimum()
    {
        EntityPassage[] passages =
        [
            Passage("a1", "A", 400), Passage("b1", "B", 400), Passage("a2", "A", 400),
            Passage("c1", "C", 400), Passage("b2", "B", 400), Passage("a3", "A", 400), Passage("d1", "D", 400),
        ];

        var windows = ModelEntityReader.Windows(passages, new ModelEntityReaderOptions { MinTokens = 1000, MaxTokens = 2000 });

        // A's 1,200 tokens reach the minimum, so B starts its own call; B's 800 don't, so C's passage joins them, and
        // with 1,200 the call takes no more of another source.
        Ids(windows).ShouldBe([["a1", "a2", "a3"], ["b1", "b2", "c1"], ["d1"]]);
    }

    [Test]
    public void Windows_Defaults_HoldAtMost2000TokensOfWholePassages()
    {
        new ModelEntityReaderOptions().MaxTokens.ShouldBe(2000);
        EntityPassage[] passages =
        [
            Passage("a1", "A", 900), Passage("a2", "A", 900), Passage("a3", "A", 300),
            Passage("a4", "A", 2500), Passage("b1", "B", 100),
        ];

        var windows = ModelEntityReader.Windows(passages);

        // 900 + 900 + 300 is over 2,000, so a3 starts the next call; a4 alone is over the maximum, and is not cut.
        Ids(windows).ShouldBe([["a1", "a2"], ["a3"], ["a4"], ["b1"]]);
    }

    [Test]
    public void Windows_BelowTheMinimum_TakesTheNextSourceOnlyWithinTheMaximum()
    {
        EntityPassage[] passages = [Passage("a1", "A", 500), Passage("b1", "B", 1800), Passage("c1", "C", 300)];

        var windows = ModelEntityReader.Windows(passages, new ModelEntityReaderOptions { MinTokens = 1000, MaxTokens = 2000 });

        Ids(windows).ShouldBe([["a1"], ["b1"], ["c1"]]);
    }

    [Test]
    public void Windows_TitleCounts_TowardsTheSize()
    {
        EntityPassage[] passages =
        [
            new("a1", "A", new string('t', 400), new string('x', 2400)),
            new("a2", "A", new string('t', 400), new string('x', 2400)),
            new("a3", "A", new string('t', 400), new string('x', 2400)),
        ];

        Ids(ModelEntityReader.Windows(passages))
            .ShouldBe([["a1", "a2"], ["a3"]], "each passage is 700 tokens with its title, 600 without");
    }

    [Test]
    public void Constructor_MinimumAboveMaximum_Throws() =>
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new ModelEntityReader(new NoModel(), new ModelEntityReaderOptions { MinTokens = 1500, MaxTokens = 1000 }));

    private sealed class NoModel : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("no call is expected");
    }
}
