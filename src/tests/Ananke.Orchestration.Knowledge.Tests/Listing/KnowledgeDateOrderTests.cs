using System.Globalization;
using Shouldly;

#pragma warning disable ANNKEEXP004 // reads dates as the experimental listing does

namespace Ananke.Orchestration.Knowledge.Tests.Listing;

/// <summary><see cref="KnowledgeDateOrder.ReadDate"/> on each form in <see cref="DateForms"/>.</summary>
[TestFixture]
public class KnowledgeDateOrderTests
{
    private static IEnumerable<TestCaseData> Dates() =>
        DateForms.Read.Concat(DateForms.ReadBefore).Select(f => new TestCaseData(f.Value, f.At).SetArgDisplayNames(f.Value));

    private static IEnumerable<TestCaseData> NotDates() =>
        DateForms.NotRead.Concat(DateForms.LeftOut).Select(v => new TestCaseData(v).SetArgDisplayNames(v));

    [TestCaseSource(nameof(Dates))]
    public void ReadDate_AFormQdrantReads_IsTheInstantQdrantReads(string value, string at) =>
        KnowledgeDateOrder.ReadDate(value)!.Value.UtcDateTime
            .ShouldBe(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture).UtcDateTime);

    [TestCaseSource(nameof(NotDates))]
    public void ReadDate_AValueThatIsNoDate_IsNull(string value) =>
        KnowledgeDateOrder.ReadDate(value).ShouldBeNull();

    [TestCase("2026-03-04 15:39:00+05:30", 330)]
    [TestCase("2026-03-04 07:40:00-0230", -150)]
    [TestCase("2026-03-04T10:00:00UTC", 0)]
    [TestCase("2026-03-04 10:00:00", 0)]
    public void ReadDate_AnOffset_IsKept(string value, int minutes) =>
        KnowledgeDateOrder.ReadDate(value)!.Value.Offset.ShouldBe(TimeSpan.FromMinutes(minutes));

    [TestCase("9999-12-31T23:59:60+01:00", "9999-12-31T23:00:00Z")]
    [TestCase("9999-12-31 23:59:60.5 +14:00", "9999-12-31T10:00:00.5Z")]
    public void ReadDate_AClockTimePastTheLastDayAheadOfUtc_IsTheInstantInUtc(string value, string at)
    {
        var date = KnowledgeDateOrder.ReadDate(value);
        date.ShouldBe(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture));
        date!.Value.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Test]
    public void ReadDate_Null_IsNull() => KnowledgeDateOrder.ReadDate(null).ShouldBeNull();
}
