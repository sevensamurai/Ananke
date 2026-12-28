using System.Globalization;
using System.Text.RegularExpressions;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// A bit of a thing: a row the reading noted (<see cref="Row"/>), or the reason the settling gave for keeping a thing
/// apart from others of its name (<see cref="Reason"/>). It hangs from every node it touches: the entries of its who,
/// of each thing it names, of its place and of its anchors (<see cref="Entries"/>), and the date nodes of its when
/// (<see cref="Dates"/>). A relative date or place hangs from its anchor's entry.
/// </summary>
internal sealed record Bit(
    string Id, string Kind, string Title, string Paragraph, string Who, string What, string When, string WhenIso, string Where, string Quote,
    string WhoEntry, IReadOnlyList<string> NameEntries, string PlaceEntry, string WhereAnchorEntry, string WhenAnchorEntry, IReadOnlyList<string> Dates)
{
    public const string Row = "row";

    public const string Reason = "reason";

    /// <summary>The entries the bit hangs from: its who, its names, its place and its anchors, each once.</summary>
    public IEnumerable<string> Entries => new[] { WhoEntry }.Concat(NameEntries).Concat([PlaceEntry, WhereAnchorEntry, WhenAnchorEntry])
        .Where(e => e.Length > 0).Distinct(StringComparer.Ordinal);
}

/// <summary>A thing: the entries settled as one, known by the id of its first entry.</summary>
internal sealed record Thing(string Id, IReadOnlyList<NoteWho> Entries)
{
    /// <summary>Every name its entries were written as, its first entry's name first, each once as written.</summary>
    public IReadOnlyList<string> Names => [.. Entries.SelectMany(e => new[] { e.Name }.Concat(e.Names.Order(StringComparer.Ordinal))).Distinct(StringComparer.Ordinal)];

    public IReadOnlyList<string> Types => [.. Entries.Select(e => e.Type).Distinct(StringComparer.Ordinal)];

    public IReadOnlyList<string> Titles => [.. Entries.Select(e => e.Title).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>What it is in each of its articles, as each entry was noted, each once.</summary>
    public IReadOnlyList<string> Notes => [.. Entries.SelectMany(e => e.Notes).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// The notes as a structure held in memory, built by code: a name node per name as written (an entry's name and each
/// name it is also called, case ignored and nothing else changed) holding the entries of that name; the things those
/// entries are (each entry its own thing until settled with others: <see cref="Merge"/>); and the bits, each hanging
/// from the entries and date nodes it touches. Dates are a tree by year, month and day (<c>1953</c>,
/// <c>1953-07</c>, <c>1953-07-29</c>). A place is an entry like any other, so the thing of a bit's who is the same node
/// as the thing another bit has as its where. Navigation steps from a node to its bits and from a bit to the other
/// nodes; no name is compared but by <see cref="NameKey"/>.
/// </summary>
internal sealed partial class NameStructure
{
    private readonly Dictionary<string, NoteWho> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bit> _bits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _hanging = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, List<string>> _dates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _into = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _members = new(StringComparer.Ordinal);
    private readonly List<NoteMerge> _merges = [];
    private int _reasons;

    /// <summary>The structure of a notepad's entries and rows as read: every entry its own thing, whatever merges the
    /// notepad holds.</summary>
    public static NameStructure Build(IEnumerable<NoteWho> entries, IEnumerable<NoteRow> rows)
    {
        var structure = new NameStructure();
        foreach (var entry in entries.OrderBy(e => Order(e.Id)))
            structure.AddEntry(entry);
        foreach (var row in rows.OrderBy(r => Order(r.Id)))
            structure.AddBit(new Bit(row.Id, Bit.Row, row.Title, row.Paragraph, row.Who, row.What, row.When, row.WhenIso, row.Where, row.Quote,
                row.WhoId, row.NameIds, row.WherePlaceId, row.WhereAnchorId, row.WhenAnchorId, DateKeys(row.WhenIso)));
        return structure;
    }

    /// <summary>A name as its node is found: lower case, nothing else changed.</summary>
    public static string NameKey(string name) => name.ToLowerInvariant();

    /// <summary>
    /// The date nodes of an ISO 8601 date, range or list (<c>1953</c>, <c>1953-07-29</c>, <c>1990/1995</c>, <c>1947;
    /// 1956</c>): each end that is a year, month or day, as written; an open end or a part that is not such a date
    /// gives none.
    /// </summary>
    internal static List<string> DateKeys(string iso) =>
    [
        .. iso.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(part => part.Split('/', StringSplitOptions.TrimEntries))
            .Where(end => IsoDay().IsMatch(end)).Distinct(StringComparer.Ordinal),
    ];

    /// <summary>The years a date node or ISO 8601 value spans, first and last; null when it gives no date.</summary>
    internal static (int From, int To)? Years(IEnumerable<string> keys)
    {
        var years = keys.Select(k => int.Parse(k.AsSpan(0, k.StartsWith('-') ? 5 : 4), CultureInfo.InvariantCulture)).ToList();
        return years.Count == 0 ? null : (years.Min(), years.Max());
    }

    public IEnumerable<NoteWho> Entries => _entries.Values.OrderBy(e => Order(e.Id));

    public IEnumerable<Bit> Bits => _bits.Values.OrderBy(b => b.Kind == Bit.Row ? 0 : 1).ThenBy(b => Order(b.Id));

    public IReadOnlyList<NoteMerge> Merges => _merges;

    /// <summary>The name nodes, each by its key.</summary>
    public IEnumerable<string> NameKeys => _names.Keys.Order(StringComparer.Ordinal);

    /// <summary>The thing an entry is now.</summary>
    public string Resolve(string entry)
    {
        while (_into.TryGetValue(entry, out var into))
            entry = into;
        return entry;
    }

    public Thing Thing(string id)
    {
        var at = Resolve(id);
        return new Thing(at, [.. _members[at].OrderBy(Order).Select(e => _entries[e])]);
    }

    /// <summary>The things now, each once, in the order of their ids.</summary>
    public IEnumerable<Thing> Things() => _members.Keys.Where(k => !_into.ContainsKey(k)).OrderBy(Order).Select(Thing);

    /// <summary>The things under a name node: those one of whose entries is written so, case ignored.</summary>
    public List<string> Things(string name) =>
        [.. (_names.GetValueOrDefault(NameKey(name)) ?? []).Select(Resolve).Distinct(StringComparer.Ordinal).OrderBy(Order)];

    /// <summary>The entries under a name node, as read.</summary>
    public IReadOnlyCollection<string> EntriesNamed(string name) => _names.GetValueOrDefault(NameKey(name)) ?? [];

    public Bit Find(string bit) => _bits[bit];

    /// <summary>An entry as read.</summary>
    public NoteWho Entry(string id) => _entries[id];

    /// <summary>The bits hanging from a thing: from any of its entries, each once, in id order.</summary>
    public List<Bit> BitsOf(string thing) =>
        [.. _members[Resolve(thing)].SelectMany(e => _hanging.GetValueOrDefault(e) ?? []).Distinct(StringComparer.Ordinal).Select(b => _bits[b])
            .OrderBy(b => b.Kind == Bit.Row ? 0 : 1).ThenBy(b => Order(b.Id))];

    /// <summary>The things a bit hangs from, its who first.</summary>
    public List<string> Nodes(Bit bit) => [.. bit.Entries.Select(Resolve).Distinct(StringComparer.Ordinal)];

    /// <summary>The things reached from a thing through its bits, itself aside, each once in id order.</summary>
    public List<string> Neighbours(string thing)
    {
        var at = Resolve(thing);
        return [.. BitsOf(at).SelectMany(Nodes).Where(n => n != at).Distinct(StringComparer.Ordinal).OrderBy(Order)];
    }

    /// <summary>The bits hanging from a date node and every node under it (<c>1953</c> holds <c>1953-07-29</c>).</summary>
    public List<Bit> On(string date) =>
        [.. _dates.Where(d => d.Key == date || d.Key.StartsWith(date + "-", StringComparison.Ordinal)).SelectMany(d => d.Value)
            .Distinct(StringComparer.Ordinal).Select(b => _bits[b]).OrderBy(b => Order(b.Id))];

    /// <summary>The date nodes that hold a bit, and every year and month above them, in order.</summary>
    public IEnumerable<string> DateNodes => _dates.Keys.SelectMany(Above).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>The nodes right under a date node: a year's months, a month's days.</summary>
    public IEnumerable<string> DatesUnder(string date) => DateNodes.Where(d => d.Length > date.Length && d.StartsWith(date + "-", StringComparison.Ordinal)
        && !d.AsSpan(date.Length + 1).Contains('-'));

    /// <summary>The bits hanging from a date node itself, not from those under it.</summary>
    public IReadOnlyList<string> BitsAt(string date) => _dates.GetValueOrDefault(date) ?? [];

    /// <summary>Makes <paramref name="from"/>'s thing part of <paramref name="into"/>'s, the one with the first id kept;
    /// false when they are one thing already.</summary>
    public bool Merge(string into, string from, string how)
    {
        var (a, b) = (Resolve(into), Resolve(from));
        if (a == b)
            return false;
        if (Order(b) < Order(a))
            (a, b) = (b, a);
        _into[b] = a;
        _members[a].AddRange(_members[b]);
        _members.Remove(b);
        _merges.Add(new NoteMerge(how, a, b));
        return true;
    }

    /// <summary>Adds the settling's reason for keeping a thing apart from the others of a name, as a bit of that thing.</summary>
    public Bit AddReason(string thing, string name, string why, string question)
    {
        var at = Resolve(thing);
        var bit = new Bit($"k{++_reasons}", Bit.Reason, "", question, name, why, "", "", "", "", at, [], "", "", "", []);
        AddBit(bit);
        return bit;
    }

    private void AddEntry(NoteWho entry)
    {
        _entries[entry.Id] = entry;
        _members[entry.Id] = [entry.Id];
        foreach (var name in entry.Names.Append(entry.Name))
            (_names.TryGetValue(NameKey(name), out var held) ? held : _names[NameKey(name)] = new(Comparer<string>.Create((x, y) => Order(x).CompareTo(Order(y))))).Add(entry.Id);
    }

    private void AddBit(Bit bit)
    {
        _bits[bit.Id] = bit;
        foreach (var entry in bit.Entries.Where(_entries.ContainsKey))
            (_hanging.TryGetValue(entry, out var held) ? held : _hanging[entry] = []).Add(bit.Id);
        foreach (var date in bit.Dates)
            (_dates.TryGetValue(date, out var held) ? held : _dates[date] = []).Add(bit.Id);
    }

    private static IEnumerable<string> Above(string date)
    {
        var parts = date.TrimStart('-').Split('-');
        var sign = date.StartsWith('-') ? "-" : "";
        for (var n = 1; n <= parts.Length; n++)
            yield return sign + string.Join('-', parts[..n]);
    }

    /// <summary>An id's number (<c>w2633</c>, <c>r10004</c>), so ids sort as they were made.</summary>
    internal static int Order(string id) => int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;

    [GeneratedRegex(@"^-?\d{4}(-\d{2}(-\d{2})?)?$")]
    private static partial Regex IsoDay();
}
