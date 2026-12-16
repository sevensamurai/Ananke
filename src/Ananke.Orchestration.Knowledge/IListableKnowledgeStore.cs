using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ananke.Orchestration.Knowledge;

/// <summary>
/// A store that can list what it holds by metadata, not only search it: every chunk whose metadata matches a filter, up
/// to a limit. A search returns the top few by relevance, so it can miss some of a set; a list returns them all, as a
/// roundup needs.
/// </summary>
/// <remarks>
/// <see cref="InMemoryKnowledgeStore"/>, <c>QdrantKnowledgeStore</c> and <c>PostgresKnowledgeStore</c> implement it. A
/// store that wraps another lists through it, and throws <see cref="NotSupportedException"/> when the store it wraps
/// can't list.
/// </remarks>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public interface IListableKnowledgeStore : IKnowledgeStore
{
    /// <summary>
    /// The chunks whose metadata has every key and value of <paramref name="filter"/> (its key <c>id</c> being the
    /// chunk's own id), at most <paramref name="limit"/>. Their <see cref="KnowledgeChunk.Score"/> is 0.
    /// </summary>
    /// <param name="filter">The metadata every chunk listed has.</param>
    /// <param name="limit">How many chunks to return at most.</param>
    /// <param name="order">
    /// Newest first by a date in each chunk's metadata, ordered and cut at <paramref name="limit"/> in the store's
    /// query. Without it, chunks come in the store's own order: by id, or by point id in <c>QdrantKnowledgeStore</c>.
    /// </param>
    /// <param name="ct">Cancels the listing.</param>
    Task<IReadOnlyList<KnowledgeChunk>> ListAsync(
        KnowledgeFilter filter, int limit = 1000, KnowledgeDateOrder? order = null, CancellationToken ct = default);

    /// <summary>
    /// Gives <paramref name="listed"/>, a chunk this store listed, <paramref name="metadata"/> in place of its metadata,
    /// keeping its text and its embedding (nothing is embedded again), only while the chunk is still stored with the
    /// text and metadata it was listed with. A chunk written again or deleted since it was listed is left as it is, so
    /// that write or delete is kept.
    /// </summary>
    /// <param name="listed">The chunk as <see cref="ListAsync"/> returned it.</param>
    /// <param name="metadata">The chunk's metadata from now on.</param>
    /// <param name="ct">Cancels the update.</param>
    Task UpdateMetadataAsync(KnowledgeChunk listed, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default);
}

/// <summary>
/// The order for <see cref="IListableKnowledgeStore.ListAsync"/>: newest first by the date in metadata key
/// <paramref name="Key"/>, a date and time such as <c>DocumentHeaderOptions.EffectiveAtKey</c> holds, read as UTC when
/// it has no offset. Chunks without the key, or whose value isn't a date, come after the dated ones.
/// </summary>
/// <remarks>
/// A date is <c>yyyy-M-d</c> (month and day of one or two digits), optionally followed by <c>T</c> or a space and a time
/// <c>H:m</c>, or by <c>T</c>, <c>t</c> or a space and a time <c>H:m:s</c> (hour, minute and second of one or two
/// digits, a second of <c>60</c> being the first second of the next minute) with any number of digits of a fraction and
/// an offset, which may follow a space: <c>Z</c>, <c>z</c>, <c>UTC</c> in any case, <c>+hh</c>, <c>+hh:mm</c> or
/// <c>+hhmm</c>, at most 14 hours. It must be within the range of <see cref="DateTimeOffset"/> in UTC. These are the
/// forms Qdrant's datetime index reads as dates, read to the same instant to the microsecond (Qdrant drops the digits
/// after it), as <see cref="ReadDate"/> reads them. Any other value, such as <c>infinity</c>, <c>epoch</c>,
/// <c>today</c>, <c>03/04/2026</c> or <c>2026-03-04T10:00Z</c> (a time without seconds followed by an offset), is no
/// date, in every store.
/// <c>QdrantKnowledgeStore</c> lists by Qdrant's datetime index, which also reads, as dates, values with whitespace
/// elsewhere (before the date, after the offset, around <c>-</c> and <c>:</c>, other than one space before the offset or
/// for the <c>T</c>), a year with a sign, or an offset over 14 hours: it lists them as no date too.
/// </remarks>
/// <param name="Key">The metadata key holding each chunk's date.</param>
/// <param name="Since">When given, only chunks dated at or after it are listed; those without a date are left out.</param>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed partial record KnowledgeDateOrder(string Key, DateTimeOffset? Since = null)
{
    /// <summary>
    /// The date <paramref name="value"/> holds when it is a date as <see cref="KnowledgeDateOrder"/> says, with its
    /// offset (UTC when it has none); otherwise <see langword="null"/>. A fraction of a second is read to seven digits.
    /// </summary>
    /// <param name="value">A metadata value.</param>
    public static DateTimeOffset? ReadDate(string? value)
    {
        if (value is null || DatePattern().Match(value) is not { Success: true } date)
            return null;

        var year = Number(date, 1);
        var month = Number(date, 2);
        var day = Number(date, 3);
        if (year < 1 || day > DateTime.DaysInMonth(year, month))
            return null;

        var withSeconds = date.Groups[6].Success;
        var fraction = date.Groups[9].Value;
        var local = new DateTime(year, month, day).Ticks
            + (Number(date, withSeconds ? 6 : 4) * TimeSpan.TicksPerHour)
            + (Number(date, withSeconds ? 7 : 5) * TimeSpan.TicksPerMinute)
            + (Number(date, 8) * TimeSpan.TicksPerSecond)
            + (fraction.Length == 0 ? 0 : long.Parse(fraction.Length > 7 ? fraction[..7] : fraction.PadRight(7, '0'), CultureInfo.InvariantCulture));
        var offset = Offset(date.Groups[10].Value);
        var utc = local - offset.Ticks;
        if (utc < DateTime.MinValue.Ticks || utc > DateTime.MaxValue.Ticks)
            return null;

        // A clock time past DateTime's last tick (a second of 60 on 9999-12-31, ahead of UTC) can't keep its offset: it
        // is the same instant in UTC, as Qdrant and PostgresKnowledgeStore read it.
        return local <= DateTime.MaxValue.Ticks
            ? new DateTimeOffset(local, offset)
            : new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static int Number(Match date, int group) =>
        date.Groups[group].Success ? int.Parse(date.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;

    /// <summary>The offset written as <c>Z</c>, <c>UTC</c>, <c>+hh</c>, <c>+hhmm</c> or <c>+hh:mm</c>; none is UTC.</summary>
    private static TimeSpan Offset(string offset)
    {
        if (offset.Length == 0 || offset[0] is not ('+' or '-'))
            return TimeSpan.Zero;

        var digits = offset.Replace(":", "", StringComparison.Ordinal);
        var minutes = (int.Parse(digits.AsSpan(1, 2), CultureInfo.InvariantCulture) * 60)
            + (digits.Length == 5 ? int.Parse(digits.AsSpan(3, 2), CultureInfo.InvariantCulture) : 0);
        return TimeSpan.FromMinutes(offset[0] == '-' ? -minutes : minutes);
    }

    // Groups: year, month, day; hour and minute of a time without seconds; hour, minute, second, fraction and offset of
    // one with them. PostgresKnowledgeStore checks the same pattern in SQL: change both together.
    [GeneratedRegex(@"^([0-9]{4})-(0?[1-9]|1[0-2])-(0?[1-9]|[12][0-9]|3[01])(?:[T ]([01]?[0-9]|2[0-3]):([0-5]?[0-9])|[Tt ]([01]?[0-9]|2[0-3]):([0-5]?[0-9]):([0-5]?[0-9]|60)(?:\.([0-9]+))?(?: ?([Zz]|[Uu][Tt][Cc]|[+-](?:(?:0[0-9]|1[0-3])(?::?[0-5][0-9])?|14(?::?00)?)))?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}

/// <summary>Listing through a store that may not list.</summary>
internal static class KnowledgeStoreListing
{
    /// <summary>
    /// The chunks <paramref name="store"/> lists for <paramref name="filter"/>, at most <paramref name="limit"/>;
    /// <see langword="null"/> when it is not an <see cref="IListableKnowledgeStore"/> or wraps one that can't list.
    /// </summary>
#pragma warning disable ANNKEEXP004 // lists through the experimental listing
    internal static async Task<IReadOnlyList<KnowledgeChunk>?> TryListAsync(
        this IKnowledgeStore store, KnowledgeFilter filter, int limit, CancellationToken ct)
    {
        if (store is not IListableKnowledgeStore listable)
            return null;
        try
        {
            return await listable.ListAsync(filter, limit, ct: ct).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists through <paramref name="inner"/>, the store a wrapper wraps, as <see cref="IListableKnowledgeStore.ListAsync"/>
    /// does; throws <see cref="NotSupportedException"/> when it is not an <see cref="IListableKnowledgeStore"/>.
    /// </summary>
    internal static Task<IReadOnlyList<KnowledgeChunk>> ListThroughAsync(
        this IKnowledgeStore inner, KnowledgeFilter filter, int limit, KnowledgeDateOrder? order, CancellationToken ct) =>
        inner is IListableKnowledgeStore listable
            ? listable.ListAsync(filter, limit, order, ct)
            : throw new NotSupportedException($"The store this one wraps ({inner.GetType().Name}) can't list.");

    /// <summary>
    /// Updates through <paramref name="inner"/>, the store a wrapper wraps, as
    /// <see cref="IListableKnowledgeStore.UpdateMetadataAsync"/> does; throws <see cref="NotSupportedException"/> when it
    /// is not an <see cref="IListableKnowledgeStore"/>.
    /// </summary>
    internal static Task UpdateMetadataThroughAsync(
        this IKnowledgeStore inner, KnowledgeChunk listed, IReadOnlyDictionary<string, string> metadata, CancellationToken ct) =>
        inner is IListableKnowledgeStore listable
            ? listable.UpdateMetadataAsync(listed, metadata, ct)
            : throw new NotSupportedException($"The store this one wraps ({inner.GetType().Name}) can't list.");
#pragma warning restore ANNKEEXP004
}
