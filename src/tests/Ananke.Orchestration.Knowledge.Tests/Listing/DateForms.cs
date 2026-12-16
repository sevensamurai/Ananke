namespace Ananke.Orchestration.Knowledge.Tests;

/// <summary>
/// Metadata values and how <c>KnowledgeDateOrder.ReadDate</c> and Qdrant's datetime index read them, shared by the
/// unit tests of <c>ReadDate</c>, each store's listing tests and the Qdrant test that checks the table against a real
/// Qdrant. Every date has an instant of its own, so a listing by date has one order.
/// </summary>
public static class DateForms
{
    /// <summary>Forms Qdrant's index reads that <c>ReadDate</c> read as no date in 0.9.4, and the instant both read.</summary>
    public static readonly (string Value, string At)[] Read =
    [
        ("2026-03-04 10:01:00", "2026-03-04T10:01:00Z"),
        ("2026-03-04 10:02:00.25", "2026-03-04T10:02:00.25Z"),
        ("2026-03-04t10:03:00Z", "2026-03-04T10:03:00Z"),
        ("2026-03-04T10:04:00z", "2026-03-04T10:04:00Z"),
        ("2026-03-04 10:05:00z", "2026-03-04T10:05:00Z"),
        ("2026-03-04T10:06:00UTC", "2026-03-04T10:06:00Z"),
        ("2026-03-04 10:07:00 utc", "2026-03-04T10:07:00Z"),
        ("2026-03-04T12:08:00 +02:00", "2026-03-04T10:08:00Z"),
        ("2026-03-04 15:39:00+05:30", "2026-03-04T10:09:00Z"),
        ("2026-03-04 07:40:00-0230", "2026-03-04T10:10:00Z"),
        ("2026-03-04 10:11:00 Z", "2026-03-04T10:11:00Z"),
        ("2026-03-04 15:16:00+05", "2026-03-04T10:16:00Z"),
        ("2026-3-6", "2026-03-06T00:00:00Z"),
        ("2026-3-04T1:2:3", "2026-03-04T01:02:03Z"),
        ("2026-03-04 1:2:4.5", "2026-03-04T01:02:04.5Z"),
        ("2026-03-04 10:12", "2026-03-04T10:12:00Z"),
        ("2026-03-04 2:3", "2026-03-04T02:03:00Z"),
        ("2026-03-04T10:13:00.123456789Z", "2026-03-04T10:13:00.1234567Z"),
        ("2026-03-04T23:59:60Z", "2026-03-05T00:00:00Z"),
        ("2026-03-04 10:14:60.5", "2026-03-04T10:15:00.5Z"),
    ];

    /// <summary>Forms both read as dates in 0.9.4 too, and the instant both read.</summary>
    public static readonly (string Value, string At)[] ReadBefore =
    [
        ("2026-03-03", "2026-03-03T00:00:00Z"),
        ("2026-03-03T10:00", "2026-03-03T10:00:00Z"),
        ("2026-03-03T11:00:00Z", "2026-03-03T11:00:00Z"),
        ("2026-03-03T17:30:00.1234567+05:30", "2026-03-03T12:00:00.1234567Z"),
        ("2026-03-04T03:00:00+14:00", "2026-03-03T13:00:00Z"),
        ("2026-03-03T00:00:00-14", "2026-03-03T14:00:00Z"),
        ("2026-03-03T20:30:00+0530", "2026-03-03T15:00:00Z"),
        ("0001-01-01T05:00:00+05:00", "0001-01-01T00:00:00Z"),
        ("9999-12-31T23:59:59.9999999Z", "9999-12-31T23:59:59.9999999Z"),
    ];

    /// <summary>Values neither reads as a date. <c>2026-03-04T10:00Z</c> was a date to <c>ReadDate</c> in 0.9.4.</summary>
    public static readonly string[] NotRead =
    [
        "today", "infinity", "03/04/2026", "20260304", "2026-03-04T10:00Z", "2026-03-04 10:00Z", "2026-03-04t10:00",
        "2026-03-04T10:00:00.Z", "2026-03-04T24:00:00", "2026-03-04T10:00:61Z", "2026-02-29", "2026-13-01",
        "2026-03-04T10:00:00+2", "2026-03-04 10:00:00 ", "2026-03-04T10:00:00+14:00:00", "2026-03-04T10:00:00UTC+01:00",
    ];

    /// <summary>
    /// Values Qdrant's index reads as dates and <c>ReadDate</c> doesn't: whitespace other than one space for the
    /// <c>T</c> or before the offset, a year with a sign, an offset over 14 hours, an instant outside
    /// <see cref="DateTimeOffset"/>'s range, a minus sign that isn't <c>-</c>.
    /// </summary>
    public static readonly string[] LeftOut =
    [
        " 2026-03-04", "2026-03-04  10:00:00", "2026-03-04\t10:00:00", "2026- 03-04", "2026-03-04T10: 00:00Z",
        "2026-03-04T10:00:00Z ", "2026-03-04T10:00:00 Z", "2026-03-04T10:00:00+02 :00", "+2026-03-04",
        "2026-03-04T10:00:00+14:30", "2026-03-04T10:00:00-23:59", "0000-01-01", "9999-12-31T23:59:59-01:00",
        "9999-12-31T23:59:60Z", "2026-03-04T10:00:00−02:00",
    ];
}
