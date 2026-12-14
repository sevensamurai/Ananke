using System.Globalization;
using Qdrant.Client.Grpc;
using Shouldly;

namespace Ananke.Qdrant.Tests;

/// <summary>
/// <see cref="QdrantKnowledgeStore.DateIn"/>, the date a listing by date pages from, read as the other stores read one.
/// No Qdrant connection is needed.
/// </summary>
[TestFixture]
public class QdrantKnowledgeStoreDateTests
{
    [TestCase("03/04/2026", null)]
    [TestCase("today", null)]
    [TestCase("2026-03-04", "2026-03-04T00:00:00Z")]
    [TestCase("2026-03-04T10:00:00Z", "2026-03-04T10:00:00Z")]
    public void DateIn_AValue_IsADateOnlyAsTheListingReadsOne(string value, string? expected)
    {
        var payload = new Dictionary<string, Value> { ["effective_at"] = value };

        QdrantKnowledgeStore.DateIn(payload, "effective_at")
            .ShouldBe(expected is null ? null : DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture).UtcDateTime);
    }
}
