using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// One fact noted from a passage: about <see cref="Who"/> (with its <see cref="Type"/>), what the passage states about
/// it (<see cref="What"/>, naming the other entities in <see cref="Names"/>), where and when as the passage words them,
/// the standard form only when the passage settles it and what a relative one is relative to, the paragraph and the
/// quote. <see cref="Keys"/> are what the row is found by; a row <see cref="Pruned"/> is out of the lookup and kept.
/// The reader's own keys (<see cref="Extra"/>) are kept from its reply and are not among them.
/// </summary>
internal sealed class NoteRow
{
    public required string Id { get; init; }

    public required string Paragraph { get; init; }

    public required string Title { get; init; }

    /// <summary>The piece the row was read from: the count of <see cref="Notepad.Add"/> calls, from 1; 0 for a row the end
    /// of reading added (<see cref="Notepad.Relate"/>).</summary>
    public int Piece { get; init; }

    public required string Who { get; init; }

    public required string Type { get; init; }

    /// <summary>The who the row was noted under; <see cref="Notepad.Resolve"/> gives the one it is after merges.</summary>
    public required string WhoId { get; init; }

    public IReadOnlyList<string> Aliases { get; init; } = [];

    public string What { get; init; } = "";

    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>The who each of <see cref="Names"/> was noted under, in the same order, when the reading links names
    /// (<see cref="ReadRow.Linked"/>); empty otherwise. <see cref="Notepad.Resolve"/> gives each after merges.</summary>
    public IReadOnlyList<string> NameIds { get; init; } = [];

    public string When { get; init; } = "";

    public string WhenIso { get; init; } = "";

    public string WhenAnchor { get; init; } = "";

    public string Where { get; init; } = "";

    public string WherePlace { get; init; } = "";

    public string WhereAnchor { get; init; } = "";

    /// <summary>In a reading of entries (<see cref="Notepad.AddEntries"/>), the entry of the row's place, of the thing its
    /// where and of the thing its when is worded with; "" otherwise. <see cref="Notepad.Resolve"/> gives each after merges.</summary>
    public string WherePlaceId { get; init; } = "";

    public string WhereAnchorId { get; init; } = "";

    public string WhenAnchorId { get; init; } = "";

    /// <summary>The whos the row is about or names by id, as noted: its who, its names, its place and its anchors.</summary>
    public IEnumerable<string> EntryIds => new[] { WhoId }.Concat(NameIds).Concat([WherePlaceId, WhereAnchorId, WhenAnchorId]).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal);

    public string Quote { get; init; } = "";

    public bool QuoteFound { get; init; }

    /// <summary>Keys the reader added beside those of the row's fields: used by the lookup only under
    /// <see cref="Notepad.ReaderKeys"/>, and never written to the text.</summary>
    public IReadOnlyList<string> Extra { get; init; } = [];

    /// <summary>Known whos the reader noted as possibly the same as this row's.</summary>
    public IReadOnlyList<string> MayBe { get; init; } = [];

    public string? Pruned { get; set; }

    /// <summary>
    /// What the row is found by, from its fields only, normalized: its who and other names, the other entities it names,
    /// where (the place's full name and the anchor when there are any, else the wording), when (the years of its
    /// standard form, else the anchor, else the wording).
    /// </summary>
    public IReadOnlyList<string> Keys => KeysOf([]);

    /// <summary><see cref="Keys"/> and the reader's own keys.</summary>
    public IReadOnlyList<string> KeysWithExtra => KeysOf(Extra);

    private string[] KeysOf(IEnumerable<string> extra) => [.. new[] { Who }.Concat(Aliases).Concat(Names)
        .Concat(WherePlace.Length > 0 || WhereAnchor.Length > 0 ? [WherePlace, WhereAnchor] : [Where])
        .Concat(Notepad.Years(WhenIso) is { Count: > 0 } years ? years : WhenAnchor.Length > 0 ? [WhenAnchor] : [When])
        .Concat(extra)
        .Select(Notepad.Normal).Where(k => k.Length >= 2).Distinct(StringComparer.Ordinal)];

    /// <summary>The row in one line, as a reader or a search is shown it.</summary>
    public string Line(string? whoName = null)
    {
        var text = new StringBuilder($"{Id} | {whoName ?? Who} ({Type}) | {What}");
        if (When.Length > 0)
            text.Append(CultureInfo.InvariantCulture, $" | when: {When}{(WhenIso.Length > 0 && WhenIso != When ? $" [{WhenIso}]" : "")}{(WhenAnchor.Length > 0 ? $" (relative to {WhenAnchor})" : "")}");
        if (Where.Length > 0)
            text.Append(CultureInfo.InvariantCulture, $" | where: {Where}{(WherePlace.Length > 0 && WherePlace != Where ? $" [{WherePlace}]" : "")}{(WhereAnchor.Length > 0 ? $" (relative to {WhereAnchor})" : "")}");
        text.Append(CultureInfo.InvariantCulture, $" | title: {Title}");
        return text.ToString();
    }
}

/// <summary>An entity rows are noted about: its first name and type, every name it was written as, and the whos shown to the
/// reader when it was made (those the reader kept apart from it).</summary>
internal sealed class NoteWho
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    /// <summary>In a reading of entries, the article the entry is of, the paragraph that first names it and the words
    /// naming it there; "" otherwise. What it is in that article is its first note.</summary>
    public string Title { get; init; } = "";

    public string Paragraph { get; init; } = "";

    public string Quote { get; init; } = "";

    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Seen { get; init; } = new(StringComparer.Ordinal);

    public string? MergedInto { get; set; }

    /// <summary>Whether a row names this who by id (<see cref="NoteRow.NameIds"/>): a who made for a name has no rows of its own.</summary>
    public bool Named { get; set; }

    /// <summary>What the reader noted the who is, each time a row named it (<see cref="ReadName.Note"/>), each note once.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Known whos the reader noted may be this one when a row named it (<see cref="ReadName.MayBe"/>).</summary>
    public HashSet<string> MayBe { get; } = new(StringComparer.Ordinal);

    /// <summary>The pieces (counted as <see cref="Notepad.LookUp"/> is called, from 1) whose lookup found this who:
    /// each is one look-up.</summary>
    public SortedSet<int> LookedUpIn { get; } = [];

    /// <summary>The pieces of <see cref="LookedUpIn"/> in which its <see cref="Name"/> appears.</summary>
    public SortedSet<int> LookedUpByName { get; } = [];

    /// <summary>Per title, the pieces whose lookup found this who in a paragraph of that title.</summary>
    public SortedDictionary<string, SortedSet<int>> LookedUpFrom { get; } = new(StringComparer.Ordinal);
}

/// <summary>A merge at the end of reading: by code (the same name written two ways) or by the model (a group settled).</summary>
internal sealed record NoteMerge(string How, string Into, string From);

/// <summary>
/// The rows noted while reading and the whos they are about, with a lookup by key held in memory: before a piece is read,
/// the whos whose keys appear in it are shown with it (<see cref="Shown(string)"/>); after reading, the end of reading merges,
/// settles and prunes (<see cref="MergeByCode"/>, <see cref="Groups"/>, <see cref="Prune"/>); search finds rows by key
/// (<see cref="Find(string)"/>).
/// </summary>
internal sealed class Notepad
{
    /// <summary>Whos shown with a piece, at most.</summary>
    public const int ShownWhos = 30;

    /// <summary>Rows shown per who shown.</summary>
    public const int ShownRows = 3;

    private readonly List<NoteRow> _rows = [];
    private readonly Dictionary<string, NoteWho> _whos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _titles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
    private readonly List<NoteMerge> _merges = [];
    private int _pieces;
    private int _lookUps;
    private int _lastWho;

    public IReadOnlyList<NoteRow> Rows => _rows;

    public IReadOnlyCollection<NoteWho> Whos => _whos.Values;

    public IReadOnlyList<NoteMerge> Merges => _merges;

    /// <summary>How each name a linked reading returned was given its who (<see cref="Add"/>): by a known who's id the
    /// reader gave, as a who made earlier in the same piece, joining a who of the same name and type not shown, or as a
    /// new who; and those whose id was not a known who's.</summary>
    public SortedDictionary<string, int> NameLinks { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the lookup (<see cref="Shown(string)"/>, <see cref="Prune"/>, <see cref="Find(string)"/>) also matches the reader's own
    /// keys (<see cref="NoteRow.Extra"/>): set only to ask again the requests a reading or search made with them, as
    /// they are cached.
    /// </summary>
    public bool ReaderKeys { get; set; }

    /// <summary>
    /// Whether a row's who or a name the reader gave no known id joins a who of the same name and type that was not shown
    /// with the piece (<see cref="Add"/>). Off, only the reader's own ids and its own names within one piece say which
    /// who a name is.
    /// </summary>
    public bool JoinsWhosNotShown { get; init; } = true;

    private static IReadOnlyList<string> KeysOf(NoteRow row, bool readerKeys) => readerKeys ? row.KeysWithExtra : row.Keys;

    /// <summary>Pieces whose lookup, under <see cref="ReaderKeys"/>, showed other whos than the rows' fields alone find.</summary>
    public int PiecesShownOtherwise { get; private set; }

    /// <summary>The paragraphs added, by id: title and text.</summary>
    public IReadOnlyDictionary<string, (string Title, string Text)> Paragraphs =>
        _texts.ToDictionary(t => t.Key, t => (_titles[t.Key], t.Value), StringComparer.Ordinal);

    public NoteWho Who(string id) => _whos[Resolve(id)];

    /// <summary>The who <paramref name="id"/> is after merges.</summary>
    public string Resolve(string id)
    {
        while (_whos.TryGetValue(id, out var who) && who.MergedInto is { } into)
            id = into;
        return id;
    }

    /// <summary>The whos that hold rows, after merges.</summary>
    public int WhoCount(bool keptOnly = false) =>
        _rows.Where(r => !keptOnly || r.Pruned is null).Select(r => Resolve(r.WhoId)).Distinct(StringComparer.Ordinal).Count();

    /// <summary>A name or key as the lookup compares it: lower case, no accents, punctuation as spaces, no leading article.</summary>
    internal static string Normal(string text)
    {
        var plain = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            plain.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        var words = plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words[0] is "the")
            words = words[1..];
        return string.Join(' ', words);
    }

    /// <summary>The years of an ISO 8601 date or range (<c>1990</c>, <c>1990-05</c>, <c>1990/1995</c>).</summary>
    internal static IReadOnlyList<string> Years(string iso) =>
        [.. iso.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length >= 4 && p[..4].All(char.IsAsciiDigit)).Select(p => p[..4]).Distinct(StringComparer.Ordinal)];

    private static bool IsNumber(string key) => key.All(c => char.IsAsciiDigit(c) || c == ' ');

    /// <summary>Normalized word runs of a text, up to <paramref name="longest"/> words.</summary>
    internal static HashSet<string> Grams(string text, int longest = 6)
    {
        var words = Normal(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var grams = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < words.Length; i++)
            for (var n = 1; n <= longest && i + n <= words.Length; n++)
                grams.Add(string.Join(' ', words[i..(i + n)]));
        return grams;
    }

    public void AddParagraph(string id, string title, string text)
    {
        _titles[id] = title;
        _texts[id] = text;
    }

    /// <summary>
    /// The whos, after merges, with a key (other than a number alone) that appears in <paramref name="text"/>: the
    /// longest key matched first, then the who with the fewest rows under it, at most <see cref="ShownWhos"/>.
    /// </summary>
    public List<NoteWho> Shown(string text) => [.. Found(text, ReaderKeys).Take(ShownWhos)];

    /// <summary>As <see cref="Shown(string)"/>, every who found, with or without the reader's own keys.</summary>
    private List<NoteWho> Found(string text, bool readerKeys)
    {
        var grams = Grams(text);
        var score = new Dictionary<string, (int Words, int Rows)>(StringComparer.Ordinal);
        var rowsOf = _rows.Where(r => r.Pruned is null).ToLookup(r => Resolve(r.WhoId), StringComparer.Ordinal);
        // A who a linked reading made for a name has no rows of its own and is found by its names alone.
        foreach (var who in _whos.Values.Where(w => w.MergedInto is null && (rowsOf.Contains(w.Id) || w.Named)))
        {
            var group = rowsOf[who.Id];
            var keys = who.Names.Select(Normal).Concat(group.SelectMany(r => KeysOf(r, readerKeys))).Where(k => !IsNumber(k) && grams.Contains(k)).ToList();
            if (keys.Count > 0)
                score[who.Id] = (keys.Max(k => k.Count(c => c == ' ') + 1), group.Count());
        }
        return [.. score.OrderByDescending(s => s.Value.Words).ThenBy(s => s.Value.Rows).ThenBy(s => Order(s.Key)).Select(s => _whos[s.Key])];
    }

    /// <summary>
    /// The lookup before a piece is read: the whos <see cref="Shown(string)"/> with it. Each who the lookup finds from
    /// the rows' fields alone (without the reader's own keys, whatever <see cref="ReaderKeys"/> says, and before the
    /// <see cref="ShownWhos"/> are taken) is counted as
    /// looked up in this piece, by its name when that name (not another it was written as) appears in the piece, and from the titles of the
    /// piece's paragraphs in which one of its names or keys (other than a number alone) appears.
    /// </summary>
    public List<NoteWho> LookUp(IReadOnlyList<(string Id, string Title, string Text)> paragraphs)
    {
        var piece = ++_lookUps;
        var text = string.Join("\n", paragraphs.Select(p => $"{p.Title}\n{p.Text}"));
        var found = Found(text, readerKeys: false);
        var shown = Shown(text);
        if (!shown.Select(w => w.Id).SequenceEqual(found.Take(ShownWhos).Select(w => w.Id)))
            PiecesShownOtherwise++;
        var grams = paragraphs.Select(p => (p.Title, Grams: Grams($"{p.Title}\n{p.Text}"))).ToList();
        foreach (var who in found)
        {
            who.LookedUpIn.Add(piece);
            if (Normal(who.Name) is var name && grams.Any(g => g.Grams.Contains(name)))
                who.LookedUpByName.Add(piece);
            var names = who.Names.Select(Normal).ToHashSet(StringComparer.Ordinal);
            var keys = names.Concat(_rows.Where(r => r.Pruned is null && Resolve(r.WhoId) == who.Id).SelectMany(r => r.Keys))
                .Where(k => !IsNumber(k)).ToHashSet(StringComparer.Ordinal);
            foreach (var (title, _) in grams.Where(g => keys.Overlaps(g.Grams)))
                (who.LookedUpFrom.TryGetValue(title, out var pieces) ? pieces : who.LookedUpFrom[title] = []).Add(piece);
        }
        return shown;
    }

    private static int Order(string id) => int.Parse(id.AsSpan(1), CultureInfo.InvariantCulture);

    /// <summary>A who as a reader or a settling call is shown it: its id, name, type, other names, titles and first rows.</summary>
    public string Describe(NoteWho who, int rows = ShownRows)
    {
        var its = _rows.Where(r => r.Pruned is null && Resolve(r.WhoId) == who.Id).ToList();
        var titles = its.Select(r => r.Title).Distinct(StringComparer.Ordinal).Take(3);
        var others = who.Names.Where(n => n != who.Name).Take(4).ToList();
        var facts = its.Take(rows).Select(r => r.What + (r.When.Length > 0 ? $" ({r.When})" : "") + (r.Where.Length > 0 ? $" [{r.Where}]" : ""));
        var text = $"{who.Id} | {who.Name} ({who.Type}){(others.Count > 0 ? $" | also: {string.Join("; ", others)}" : "")}{(who.Notes.Count > 0 ? $" | noted as: {string.Join("; ", who.Notes.Take(ShownRows))}" : "")} | in: {string.Join("; ", titles)} | facts: {string.Join("; ", facts)}";
        if (its.Count >= rows)
            return text;
        var naming = _rows.Where(r => r.Pruned is null && r.NameIds.Any(n => Resolve(n) == who.Id)).Take(rows - its.Count).ToList();
        return naming.Count == 0 ? text : $"{text} | named by: {string.Join("; ", naming.Select(r => $"{Who(r.WhoId).Name}: {r.What} ({r.Title})"))}";
    }

    /// <summary>
    /// Adds a piece's rows as a reader returned them, each credited to its paragraph. A row names its who by a known
    /// id (<c>same_as</c>) or by name: a name and type already noted under a who not shown with the piece joins that
    /// who; otherwise it is a new who, which a later row of the same piece with the same name and type joins.
    /// </summary>
    public List<NoteRow> Add(IReadOnlyList<ReadRow> read, IReadOnlyList<(string Id, string Title, string Text)> paragraphs, IReadOnlyCollection<NoteWho> shown)
    {
        var piece = ++_pieces;
        var shownIds = shown.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var made = new Dictionary<(string, string), string>();
        var added = new List<NoteRow>();
        foreach (var row in read)
        {
            if (row.Passage < 1 || row.Passage > paragraphs.Count || row.Who.Trim().Length == 0)
                continue;
            var (paragraph, title, text) = paragraphs[row.Passage - 1];
            var (name, type) = (row.Who.Trim(), row.Type.Trim().ToLowerInvariant());
            var key = (Normal(name), type);
            string whoId;
            if (row.SameAs.Length > 0 && _whos.ContainsKey(row.SameAs))
                whoId = Resolve(row.SameAs);
            else if (made.TryGetValue(key, out var newer))
                whoId = newer;
            else if (NotShown(key, shown, shownIds) is { } earlier)
                whoId = earlier.Id;
            else
            {
                whoId = $"w{++_lastWho}";
                _whos[whoId] = new NoteWho { Id = whoId, Name = name, Type = type, Seen = [.. shownIds] };
                made[key] = whoId;
            }
            var who = _whos[whoId];
            who.Names.Add(name);
            foreach (var alias in row.Aliases.Where(a => a.Trim().Length > 0))
                who.Names.Add(alias.Trim());
            var linked = row.Linked.Where(n => n.Name.Trim().Length > 0).ToList();
            var nameIds = linked.Select(n => NameWho(n, made, shown, shownIds)).ToList();
            var note = new NoteRow
            {
                Id = $"r{_rows.Count + 1}",
                Paragraph = paragraph,
                Title = title,
                Piece = piece,
                Who = name,
                Type = type,
                WhoId = whoId,
                Aliases = [.. row.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0)],
                What = row.What.Trim(),
                Names = linked.Count > 0 ? [.. linked.Select(n => n.Name.Trim())] : [.. row.Names.Select(a => a.Trim()).Where(a => a.Length > 0)],
                NameIds = nameIds,
                When = row.When.Trim(),
                WhenIso = row.WhenIso.Trim(),
                WhenAnchor = row.WhenAnchor.Trim(),
                Where = row.Where.Trim(),
                WherePlace = row.WherePlace.Trim(),
                WhereAnchor = row.WhereAnchor.Trim(),
                Quote = row.Quote.Trim(),
                QuoteFound = QuoteIn(text, row.Quote),
                Extra = [.. row.Keys.Select(a => a.Trim()).Where(a => a.Length > 0)],
                MayBe = [.. row.MayBe.Where(m => _whos.ContainsKey(m) && Resolve(m) != whoId).Distinct(StringComparer.Ordinal)],
            };
            _rows.Add(note);
            added.Add(note);
        }
        return added;
    }

    /// <summary>
    /// The who a name of a linked reading is noted under, by the rule a row's who is: the known who whose id the reader
    /// gave; else a who made earlier in the same piece with the same name and type; else one of that name and type not
    /// shown with the piece (when no who shown holds the name); else a new who, made for the name, with no rows of its own.
    /// </summary>
    private string NameWho(ReadName name, Dictionary<(string, string), string> made, IReadOnlyCollection<NoteWho> shown, HashSet<string> shownIds)
    {
        var (text, type) = (name.Name.Trim(), name.Type.Trim().ToLowerInvariant());
        var key = (Normal(text), type);
        string id, how;
        if (name.SameAs.Length > 0 && _whos.ContainsKey(name.SameAs))
            (id, how) = (Resolve(name.SameAs), "a known who's id");
        else if (made.TryGetValue(key, out var newer))
            (id, how) = (newer, "a who made earlier in the piece");
        else if (NotShown(key, shown, shownIds) is { } earlier)
            (id, how) = (earlier.Id, "a who of that name and type not shown");
        else
        {
            id = $"w{++_lastWho}";
            _whos[id] = new NoteWho { Id = id, Name = text, Type = type, Seen = [.. shownIds] };
            made[key] = id;
            how = "a new who";
        }
        if (name.SameAs.Length > 0 && !_whos.ContainsKey(name.SameAs))
            NameLinks["an id that is no known who's"] = NameLinks.GetValueOrDefault("an id that is no known who's") + 1;
        NameLinks[how] = NameLinks.GetValueOrDefault(how) + 1;
        var who = _whos[id];
        who.Names.Add(text);
        // Names and notes are written one a line (NotesText), so a line break in the reply's text is a space.
        foreach (var alias in name.Aliases.Select(Collapse).Where(a => a.Length > 0))
            who.Names.Add(alias);
        if (Collapse(name.Note) is { Length: > 0 } note && !who.Notes.Contains(note))
            who.Notes.Add(note);
        foreach (var other in name.MayBe.Where(m => _whos.ContainsKey(m) && Resolve(m) != id))
            who.MayBe.Add(other);
        who.Named = true;
        return id;
    }

    /// <summary>Under <see cref="JoinsWhosNotShown"/>, the who of a name and type not shown with the piece, when no who
    /// shown holds the name.</summary>
    private NoteWho? NotShown((string Name, string Type) key, IReadOnlyCollection<NoteWho> shown, HashSet<string> shownIds) =>
        !JoinsWhosNotShown ? null : _whos.Values.FirstOrDefault(w => w.MergedInto is null && w.Type == key.Type && !shownIds.Contains(w.Id)
            && w.Names.Any(n => Normal(n) == key.Name) && !shown.Any(s => s.Names.Any(n => Normal(n) == key.Name)));

    /// <summary>Whether a quote is in a paragraph's text as written, runs of white space aside.</summary>
    internal static bool QuoteIn(string text, string quote) =>
        quote.Trim().Length > 0 && Collapse(text).Contains(Collapse(quote), StringComparison.Ordinal);

    /// <summary>Puts back whos and rows as they were written out after the end of reading (<see cref="NotesText"/>),
    /// the rows in the order given.</summary>
    public void Restore(IEnumerable<NoteWho> whos, IEnumerable<NoteRow> rows)
    {
        foreach (var who in whos)
        {
            _whos.Add(who.Id, who);
            // Whos merged away are not written out, so a who added later is numbered past the highest id, not the count.
            _lastWho = Math.Max(_lastWho, Order(who.Id));
            _lookUps = Math.Max(_lookUps, who.LookedUpIn.Count > 0 ? who.LookedUpIn.Max : 0);
        }
        foreach (var row in rows)
        {
            _rows.Add(row);
            _pieces = Math.Max(_pieces, row.Piece);
        }
    }

    private static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private void Union(string how, string a, string b)
    {
        var (x, y) = (Resolve(a), Resolve(b));
        if (x == y)
            return;
        var (into, from) = Order(x) < Order(y) ? (x, y) : (y, x);
        _whos[from].MergedInto = into;
        foreach (var name in _whos[from].Names)
            _whos[into].Names.Add(name);
        _whos[into].Seen.UnionWith(_whos[from].Seen);
        _whos[into].Named |= _whos[from].Named;
        foreach (var note in _whos[from].Notes.Where(n => !_whos[into].Notes.Contains(n)))
            _whos[into].Notes.Add(note);
        _whos[into].MayBe.UnionWith(_whos[from].MayBe);
        _whos[into].LookedUpIn.UnionWith(_whos[from].LookedUpIn);
        _whos[into].LookedUpByName.UnionWith(_whos[from].LookedUpByName);
        foreach (var (title, pieces) in _whos[from].LookedUpFrom)
            (_whos[into].LookedUpFrom.TryGetValue(title, out var own) ? own : _whos[into].LookedUpFrom[title] = []).UnionWith(pieces);
        _merges.Add(new NoteMerge(how, into, from));
    }

    /// <summary>
    /// Merges whos of one type whose names are one name written two ways (case, accents, punctuation, a leading
    /// article), unless the reader was shown one when it made the other: those it kept apart are left for
    /// <see cref="Groups"/>.
    /// </summary>
    public int MergeByCode()
    {
        var before = _merges.Count;
        var byName = _whos.Values.Where(w => w.MergedInto is null).GroupBy(w => (Normal(w.Name), w.Type)).Where(g => g.Count() > 1);
        foreach (var group in byName)
        {
            var members = group.OrderBy(w => Order(w.Id)).ToList();
            for (var i = 0; i < members.Count; i++)
                for (var j = i + 1; j < members.Count; j++)
                {
                    var (a, b) = (_whos[Resolve(members[i].Id)], _whos[Resolve(members[j].Id)]);
                    // Seen holds whos as they were when shown; one merged since is kept apart by the who it is now.
                    if (a.Id != b.Id && !a.Seen.Any(s => Resolve(s) == b.Id) && !b.Seen.Any(s => Resolve(s) == a.Id))
                        Union("code", a.Id, b.Id);
                }
        }
        return _merges.Count - before;
    }

    /// <summary>
    /// The groups of whos left to settle with their rows in view: whos linked by a reader's possible match; of one type
    /// and one name and kept apart; or of one type, one's name part of the other's (<see cref="PartOf"/>), when they
    /// are noted from one title or the reader was shown one when it made the other. Each group in id order, at most
    /// <paramref name="largest"/> whos (a larger one is cut into parts).
    /// </summary>
    public List<List<string>> Groups(int largest)
    {
        var links = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Link(string a, string b)
        {
            (a, b) = (Resolve(a), Resolve(b));
            if (a == b)
                return;
            (links.TryGetValue(a, out var x) ? x : links[a] = new(StringComparer.Ordinal)).Add(b);
            (links.TryGetValue(b, out var y) ? y : links[b] = new(StringComparer.Ordinal)).Add(a);
        }
        foreach (var row in _rows.Where(r => r.Pruned is null))
            foreach (var other in row.MayBe)
                Link(row.WhoId, other);
        foreach (var group in _whos.Values.Where(w => w.MergedInto is null).GroupBy(w => (Normal(w.Name), w.Type)).Where(g => g.Count() > 1))
        {
            var ids = group.Select(w => w.Id).ToList();
            for (var i = 1; i < ids.Count; i++)
                Link(ids[0], ids[i]);
        }
        var live = _whos.Values.Where(w => w.MergedInto is null).ToList();
        var titles = _rows.GroupBy(r => Resolve(r.WhoId)).ToDictionary(g => g.Key, g => g.Select(r => r.Title).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        void Near(NoteWho a, NoteWho b)
        {
            if (a.Id != b.Id && a.Type == b.Type && PartOf(a.Name, b.Name))
                Link(a.Id, b.Id);
        }
        foreach (var byTitle in live.Where(w => titles.ContainsKey(w.Id)).SelectMany(w => titles[w.Id].Select(t => (Title: t, Who: w))).GroupBy(x => x.Title))
        {
            var members = byTitle.Select(x => x.Who).ToList();
            for (var i = 0; i < members.Count; i++)
                for (var j = i + 1; j < members.Count; j++)
                    Near(members[i], members[j]);
        }
        foreach (var who in live)
            foreach (var seen in who.Seen)
                Near(who, Who(seen));
        // A who made for a name may be one with rows the reader typed otherwise: the same name of any type is settled.
        var byName = live.GroupBy(w => Normal(w.Name)).Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var who in live.Where(w => !titles.ContainsKey(w.Id) && byName.ContainsKey(Normal(w.Name))))
            foreach (var other in byName[Normal(who.Name)])
                Link(who.Id, other.Id);
        var groups = new List<List<string>>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in links.Keys.OrderBy(Order))
        {
            if (!done.Add(start))
                continue;
            var component = new List<string> { start };
            var queue = new Queue<string>([start]);
            while (queue.TryDequeue(out var at))
                foreach (var next in links[at])
                    if (done.Add(next))
                    {
                        component.Add(next);
                        queue.Enqueue(next);
                    }
            component.Sort((a, b) => Order(a).CompareTo(Order(b)));
            groups.AddRange(component.Chunk(largest).Where(c => c.Length > 1).Select(c => c.ToList()));
        }
        return groups;
    }

    /// <summary>Whether one name is the other written two ways, or all the words of one (a word of three letters or more
    /// among them, not a number) are among the more words of the other.</summary>
    internal static bool PartOf(string a, string b)
    {
        var (x, y) = (Normal(a), Normal(b));
        if (x == y)
            return x.Length > 0;
        var (wx, wy) = (x.Split(' '), y.Split(' '));
        static bool Part(string[] small, string[] large) =>
            small.Length < large.Length && small.Any(w => w.Length >= 3 && !w.All(char.IsAsciiDigit)) && small.All(large.Contains);
        return Part(wx, wy) || Part(wy, wx);
    }

    /// <summary>Merges each set of a settled group into one who, each merge recorded as made <paramref name="how"/>.</summary>
    public void Settle(IEnumerable<IReadOnlyList<string>> same, string how = "model")
    {
        foreach (var set in same)
            for (var i = 1; i < set.Count; i++)
                if (_whos.ContainsKey(set[0]) && _whos.ContainsKey(set[i]))
                    Union(how, set[0], set[i]);
    }

    /// <summary>
    /// Adds a piece of a reading of entries (<see cref="NoteReader.EntriesPrompt"/>): each entry of the reply a new who
    /// of the article of its passage, with what it is there as its note, its paragraph and quote, and the entries of
    /// the reply it may be; then each row, its who, names, place and anchors the entries it gives by the reply's own
    /// ids. Nothing is joined to a who of another piece. An entry a row of another article gives is a new who of that
    /// article, so a who is of one article. A row whose who is no entry of the reply is left out, and so is an id of a
    /// name, place or anchor that is none (both counted in <see cref="EntriesNotGiven"/>).
    /// </summary>
    public List<NoteRow> AddEntries(IReadOnlyList<ReadEntry> entries, IReadOnlyList<ReadRow> read, IReadOnlyList<(string Id, string Title, string Text)> paragraphs)
    {
        var piece = ++_pieces;
        var given = new Dictionary<string, ReadEntry>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => e.Passage >= 1 && e.Passage <= paragraphs.Count && e.Id.Trim().Length > 0 && e.Name.Trim().Length > 0))
            given.TryAdd(entry.Id.Trim(), entry);
        var made = new Dictionary<(string Entry, string Title), string>();
        string? Entry(string local, int passage)
        {
            if (local.Trim() is not { Length: > 0 } key)
                return null;
            if (!given.TryGetValue(key, out var entry))
            {
                EntriesNotGiven++;
                return null;
            }
            var (paragraph, title, _) = paragraphs[passage - 1];
            if (made.TryGetValue((key, title), out var id))
                return id;
            var own = paragraphs[entry.Passage - 1];
            var (at, quote) = own.Title == title ? (own.Id, entry.Quote.Trim()) : (paragraph, "");
            id = $"w{++_lastWho}";
            var who = _whos[id] = new NoteWho { Id = id, Name = Collapse(entry.Name), Type = entry.Type.Trim().ToLowerInvariant(), Title = title, Paragraph = at, Quote = Collapse(quote) };
            who.Names.Add(who.Name);
            foreach (var alias in entry.Aliases.Select(Collapse).Where(a => a.Length > 0))
                who.Names.Add(alias);
            if (Collapse(entry.WhatItIs) is { Length: > 0 } note)
                who.Notes.Add(note);
            made[(key, title)] = id;
            return id;
        }
        foreach (var entry in given.Values)
            Entry(entry.Id, entry.Passage);
        var added = new List<NoteRow>();
        foreach (var row in read)
        {
            if (row.Passage < 1 || row.Passage > paragraphs.Count || Entry(row.Who, row.Passage) is not { } whoId)
                continue;
            var (paragraph, title, text) = paragraphs[row.Passage - 1];
            var names = row.Names.Select(n => Entry(n, row.Passage)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var (place, whereAnchor, whenAnchor) = (Entry(row.WherePlace, row.Passage) ?? "", Entry(row.WhereAnchor, row.Passage) ?? "", Entry(row.WhenAnchor, row.Passage) ?? "");
            string NameOf(string id) => id.Length > 0 ? _whos[id].Name : "";
            var who = _whos[whoId];
            var note = new NoteRow
            {
                Id = $"r{_rows.Count + 1}",
                Paragraph = paragraph,
                Title = title,
                Piece = piece,
                Who = who.Name,
                Type = who.Type,
                WhoId = whoId,
                What = Collapse(row.What),
                Names = [.. names.Select(NameOf)],
                NameIds = names,
                When = Collapse(row.When),
                WhenIso = row.WhenIso.Trim(),
                WhenAnchor = NameOf(whenAnchor),
                WhenAnchorId = whenAnchor,
                Where = Collapse(row.Where),
                WherePlace = NameOf(place),
                WherePlaceId = place,
                WhereAnchor = NameOf(whereAnchor),
                WhereAnchorId = whereAnchor,
                Quote = row.Quote.Trim(),
                QuoteFound = QuoteIn(text, row.Quote),
            };
            _rows.Add(note);
            added.Add(note);
        }
        // An entry may be another of the reply, in the same article: a note for the end of reading, which settles it.
        foreach (var entry in given.Values)
            foreach (var ((key, title), id) in made.Where(m => m.Key.Entry == entry.Id.Trim()))
                foreach (var other in entry.MayBe.Select(m => made.GetValueOrDefault((m.Trim(), title))).OfType<string>().Where(o => o != id))
                    _whos[id].MayBe.Add(other);
        return added;
    }

    /// <summary>Ids a reading of entries gave for a row's who, name, place or anchor that are no entry of its reply.</summary>
    public int EntriesNotGiven { get; private set; }

    /// <summary>
    /// Keeps a relation the model settled between two whos it keeps apart as a row of <paramref name="from"/> naming
    /// <paramref name="to"/> (<c>part of</c> Sazerac Company), in the first paragraph of <paramref name="title"/> whose
    /// kept rows are about or name either, else the title's first paragraph; null when the two are one who or the
    /// title has no paragraph.
    /// </summary>
    public NoteRow? Relate(string from, string to, string how, string title)
    {
        var (a, b) = (Who(from), Who(to));
        if (a.Id == b.Id)
            return null;
        bool Touches(NoteRow r) => Resolve(r.WhoId) is var w && (w == a.Id || w == b.Id) || r.NameIds.Any(n => Resolve(n) is var x && (x == a.Id || x == b.Id));
        var paragraph = _rows.FirstOrDefault(r => r.Pruned is null && r.Title == title && Touches(r))?.Paragraph
            ?? _titles.Where(t => t.Value == title).Select(t => t.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        if (paragraph is null)
            return null;
        var row = new NoteRow
        {
            Id = $"r{_rows.Count + 1}",
            Paragraph = paragraph,
            Title = title,
            Who = a.Name,
            Type = a.Type,
            WhoId = a.Id,
            What = $"{Collapse(how)} {b.Name}",
            Names = [b.Name],
            NameIds = [b.Id],
        };
        _rows.Add(row);
        return row;
    }

    /// <summary>
    /// The whos an article's kept rows are about or name, after merges, in the order its rows first touch them; then
    /// the pairs the reader noted may be one (a row's <see cref="NoteRow.MayBe"/> and a who's <see cref="NoteWho.MayBe"/>)
    /// that hold one of them, each pair once, its first who the article's.
    /// </summary>
    public (List<string> Whos, List<(string, string)> MayBe) Article(string title)
    {
        var rows = _rows.Where(r => r.Pruned is null && r.Title == title).ToList();
        var whos = rows.SelectMany(r => r.NameIds.Prepend(r.WhoId)).Select(Resolve).Distinct(StringComparer.Ordinal).ToList();
        // A merge moves a who's may-be set to the who it is merged into, so the who after merges holds them all.
        var pairs = rows.SelectMany(r => r.MayBe.Select(m => (A: Resolve(r.WhoId), B: Resolve(m))))
            .Concat(whos.SelectMany(w => Who(w).MayBe.Select(m => (A: w, B: Resolve(m)))))
            .Where(p => p.A != p.B)
            .DistinctBy(p => string.CompareOrdinal(p.A, p.B) < 0 ? (p.A, p.B) : (p.B, p.A))
            .Select(p => (p.A, p.B))
            .ToList();
        return (whos, pairs);
    }

    /// <summary>
    /// An article's whos as the end of reading's review is shown them: each who with its id, name, type, other names
    /// and notes; the article's kept rows, each with the whos it is about and names by id, its when, where and quote;
    /// the may-be pairs; then each who of a pair from outside the article with its first rows.
    /// </summary>
    public string ReviewText(string title, IReadOnlyList<string> whos, IReadOnlyList<(string, string)> mayBe, int rowsOutside = 5)
    {
        string Entry(string id)
        {
            var who = Who(id);
            var others = who.Names.Where(n => n != who.Name).Order(StringComparer.Ordinal).ToList();
            return $"{who.Id} | {who.Name} ({who.Type}){(others.Count > 0 ? $" | also: {string.Join("; ", others)}" : "")}{(who.Notes.Count > 0 ? $" | noted as: {string.Join("; ", who.Notes)}" : "")}";
        }
        string Line(NoteRow r)
        {
            var names = r.NameIds.Count == r.Names.Count ? r.Names.Select((n, i) => $"{Resolve(r.NameIds[i])} {n}") : r.Names;
            return $"{r.Id} | about {Resolve(r.WhoId)} {r.Who} | {r.What}{(r.Names.Count > 0 ? $" | names: {string.Join("; ", names)}" : "")}"
                + (r.When.Length > 0 ? $" | when: {r.When}" : "") + (r.Where.Length > 0 ? $" | where: {r.Where}" : "")
                + (r.Quote.Length > 0 ? $" | quote: \"{r.Quote}\"" : "");
        }
        var text = new StringBuilder($"Article: {title}\n\nEntries:\n");
        foreach (var id in whos)
            text.Append(Entry(id)).Append('\n');
        text.Append("\nRows:\n");
        foreach (var row in _rows.Where(r => r.Pruned is null && r.Title == title))
            text.Append(Line(row)).Append('\n');
        if (mayBe.Count > 0)
        {
            text.Append("\nMay be one:\n");
            foreach (var (a, b) in mayBe)
                text.Append(CultureInfo.InvariantCulture, $"{a} / {b}\n");
        }
        var outside = mayBe.Select(p => p.Item2).Where(id => !whos.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
        if (outside.Count > 0)
        {
            text.Append("\nEntries from other articles:\n");
            foreach (var id in outside)
            {
                text.Append(Entry(id)).Append('\n');
                var touching = _rows.Where(r => r.Pruned is null && (Resolve(r.WhoId) == id || r.NameIds.Any(n => Resolve(n) == id))).Take(rowsOutside);
                foreach (var row in touching)
                    text.Append(CultureInfo.InvariantCulture, $"  {Line(row)} | title: {row.Title}\n");
            }
        }
        return text.ToString();
    }

    /// <summary>An entry over all articles, as the end of reading's last step is shown it: id, name, type, other names,
    /// what it is (each note) and its article; an entry made one with entries of other articles, its own article then
    /// theirs.</summary>
    public string EntryLine(NoteWho who)
    {
        var others = who.Names.Where(n => n != who.Name).Order(StringComparer.Ordinal).ToList();
        var articles = _whos.Values.Where(w => w.Title != who.Title && w.MergedInto is not null && Resolve(w.Id) == who.Id)
            .Select(w => w.Title).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Prepend(who.Title);
        return $"{who.Id} | {who.Name} ({who.Type}){(others.Count > 0 ? $" | also: {string.Join("; ", others)}" : "")} | {string.Join("; ", who.Notes)} | {string.Join("; ", articles)}";
    }

    /// <summary>
    /// An article's entries as the end of reading's first step is shown them: each entry of the title, after merges,
    /// with its id, name, type, other names, what it is, its paragraph (counted in the article from 1) and the words
    /// naming it, and the entries it may be; then the article's rows, each with the entries it is about and gives by id,
    /// its when, where and quote.
    /// </summary>
    public string ArticleText(string title)
    {
        var paragraphs = _titles.Where(t => t.Value == title).Select(t => t.Key).Order(StringComparer.Ordinal).ToList();
        var text = new StringBuilder($"Article: {title}\n\nEntries:\n");
        foreach (var who in _whos.Values.Where(w => w.MergedInto is null && w.Title == title).OrderBy(w => Order(w.Id)))
        {
            var others = who.Names.Where(n => n != who.Name).Order(StringComparer.Ordinal).ToList();
            var mayBe = who.MayBe.Select(Resolve).Where(m => m != who.Id).Distinct(StringComparer.Ordinal).ToList();
            text.Append(CultureInfo.InvariantCulture, $"{who.Id} | {who.Name} ({who.Type}){(others.Count > 0 ? $" | also: {string.Join("; ", others)}" : "")} | is: {string.Join("; ", who.Notes)}")
                .Append(CultureInfo.InvariantCulture, $" | paragraph {paragraphs.IndexOf(who.Paragraph) + 1}{(who.Quote.Length > 0 ? $": \"{who.Quote}\"" : "")}")
                .Append(mayBe.Count > 0 ? $" | may be: {string.Join(", ", mayBe)}" : "").Append('\n');
        }
        text.Append("\nRows:\n");
        string Named(string id) => $"{Resolve(id)} {Who(id).Name}";
        foreach (var row in _rows.Where(r => r.Pruned is null && r.Title == title))
        {
            text.Append(CultureInfo.InvariantCulture, $"{row.Id} | about {Named(row.WhoId)} | {row.What}");
            if (row.NameIds.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $" | names: {string.Join("; ", row.NameIds.Select(Named))}");
            if (row.When.Length > 0)
                text.Append(CultureInfo.InvariantCulture, $" | when: {row.When}{(row.WhenAnchorId.Length > 0 ? $" ({Named(row.WhenAnchorId)})" : "")}");
            if (row.Where.Length > 0 || row.WherePlaceId.Length > 0)
                text.Append(CultureInfo.InvariantCulture, $" | where: {row.Where}{(row.WherePlaceId.Length > 0 ? $" ({Named(row.WherePlaceId)})" : "")}{(row.WhereAnchorId.Length > 0 ? $" (relative to {Named(row.WhereAnchorId)})" : "")}");
            text.Append(CultureInfo.InvariantCulture, $" | quote: \"{row.Quote}\"\n");
        }
        return text.ToString();
    }

    /// <summary>
    /// Marks the rows nothing can find: those none of whose keys, nor its who's names, appear in its paragraph's title
    /// or text; and a row that repeats another of the same who and paragraph. Marked rows leave the lookup and stay in
    /// the rows.
    /// </summary>
    public void Prune()
    {
        var seen = new HashSet<(string, string, string)>();
        var grams = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in _rows)
        {
            if (!grams.TryGetValue(row.Paragraph, out var inText))
                grams[row.Paragraph] = inText = Grams($"{_titles.GetValueOrDefault(row.Paragraph)} {_texts.GetValueOrDefault(row.Paragraph)}", 10);
            var who = Who(row.WhoId);
            if (!KeysOf(row, ReaderKeys).Concat(who.Names.Select(Normal)).Any(inText.Contains))
                row.Pruned = "no key in its paragraph";
            else if (!seen.Add((who.Id, row.Paragraph, $"{Normal(row.What)}|{Normal(row.When)}|{Normal(row.WhenIso)}|{Normal(row.Where)}|{Normal(row.WherePlace)}")))
                row.Pruned = "repeats a row of the same who and paragraph";
        }
    }

    /// <summary>
    /// The rows kept that a key finds: rows holding it among their keys, and the rows of a who named by it; when
    /// neither holds it, the rows of whos with a name holding all its words (not for a number).
    /// </summary>
    public List<NoteRow> Find(string key) => Find(key, ReaderKeys);

    /// <summary>As <see cref="Find(string)"/>, with or without the reader's own keys.</summary>
    public List<NoteRow> Find(string key, bool readerKeys)
    {
        var normal = Normal(key);
        if (normal.Length < 2)
            return [];
        var whos = _whos.Values.Where(w => w.MergedInto is null && w.Names.Any(n => Normal(n) == normal)).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var found = _rows.Where(r => r.Pruned is null && (whos.Contains(Resolve(r.WhoId)) || KeysOf(r, readerKeys).Contains(normal))).ToList();
        if (found.Count > 0 || IsNumber(normal))
            return found;
        var words = normal.Split(' ');
        var partial = _whos.Values.Where(w => w.MergedInto is null && w.Names.Any(n => Normal(n).Split(' ') is var name && words.All(name.Contains)))
            .Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        return [.. _rows.Where(r => r.Pruned is null && partial.Contains(Resolve(r.WhoId)))];
    }
}

/// <summary>A row as the reader's reply gives it, before it is credited to a who.</summary>
internal sealed record ReadRow(
    int Passage, string Who, string Type, string SameAs, IReadOnlyList<string> MayBe, IReadOnlyList<string> Aliases,
    string What, IReadOnlyList<string> Names, string When, string WhenIso, string WhenAnchor,
    string Where, string WherePlace, string WhereAnchor, string Quote, IReadOnlyList<string> Keys)
{
    /// <summary>The names as a linked reading returns them, each a who: its name, type and a known who's id or "".
    /// When there are any, <see cref="Names"/> is theirs.</summary>
    public IReadOnlyList<ReadName> Linked { get; init; } = [];
}

/// <summary>A name a row's what names, as a linked reading returns it: a who by a known id (<see cref="SameAs"/>) or a new one.
/// A reading of mentions (<see cref="NoteReader.MentionsPrompt"/>) also gives its other names, the known whos it may be
/// and a short note of what it is.</summary>
internal sealed record ReadName(string Name, string Type, string SameAs)
{
    public IReadOnlyList<string> Aliases { get; init; } = [];

    public IReadOnlyList<string> MayBe { get; init; } = [];

    public string Note { get; init; } = "";
}

/// <summary>An entry as a reading of entries returns it: the reply's own id, the first passage naming it, its name, type and
/// other names, what it is in that passage's article, the words naming it, and the reply's entries it may be.</summary>
internal sealed record ReadEntry(string Id, int Passage, string Name, string Type, IReadOnlyList<string> Aliases, string WhatItIs, string Quote, IReadOnlyList<string> MayBe);

/// <summary>
/// The reader of a piece: its prompt, the schema of its reply and the reply read into rows. A piece is shown with the
/// known whos the lookup finds in it; a sticky reader also gets the pieces read just before it in the same session,
/// each with the reply it gave.
/// </summary>
internal static class NoteReader
{
    public const string Prompt = """
        You read encyclopedia passages and note their facts as rows, one fact per row.

        For each fact a passage states, write a row:
        - passage: the id of the passage that states it.
        - who: the entity the fact is about, named in full as the passage allows it (Senate of Pakistan, not Senate; Barack Obama, not Obama, when the passage gives the full name). A place can be the who of a fact about it (its population, its region).
        - type: what the who is: person, organisation, place, artifact, work, group, kind, event, or another single word the text needs.
        - same_as: when the who is one of the known whos listed with the passages, its id (w12), and write its name as listed; else "".
        - may_be: ids of known whos that may be this who though the passage does not settle it (Dario, police officer, and Captain Dario); else [].
        - aliases: other names this passage uses for the who.
        - what: the association the passage states about the who, standing alone (senator of Kenya; a race of warriors; performer of "Hey Jude"; capital of Jiangsu; population 8.005 million).
        - names: the other entities the what names, in full (Kenya; "Hey Jude"; Jiangsu).
        - when: the time of the fact as the passage words it (in 1525; last Monday; Wednesday next; during the war), else "".
        - when_iso: the ISO 8601 form (1525; 1525-06; 1525-06-29; 1990/1995 for a range) only when the passage itself settles the date; never work out a relative date; else "".
        - when_anchor: for a relative when, what it is relative to as the passage gives it (the article's date, an event: "the coronation"); else "".
        - where: the place of the fact as the passage words it (in Nanjing; south of Paris; the wine valley), else "".
        - where_place: the place's full name only when the passage settles it (Nanjing, Jiangsu, China); else "".
        - where_anchor: for a relative where, the place it is relative to (Paris for south of Paris); else "".
        - quote: the words of the passage that state the fact, character for character.
        - keys: anything else the row should be found by (another form of a name, a short form the question might use); else [].

        Note every fact a question could ask about: who did what, what is part of what, who holds which office, dates, places, numbers. Write many short rows rather than one long one. Keep the same who for the same entity in every row.
        """;

    /// <summary>
    /// <see cref="Prompt"/> with each name the what names returned as a who, a known one by its id or a new one, and no
    /// keys of the reader's own: a row is found by its fields.
    /// </summary>
    public const string LinkedPrompt = """
        You read encyclopedia passages and note their facts as rows, one fact per row.

        For each fact a passage states, write a row:
        - passage: the id of the passage that states it.
        - who: the entity the fact is about, named in full as the passage allows it (Senate of Pakistan, not Senate; Barack Obama, not Obama, when the passage gives the full name). A place can be the who of a fact about it (its population, its region).
        - type: what the who is: person, organisation, place, artifact, work, group, kind, event, or another single word the text needs.
        - same_as: when the who is one of the known whos listed with the passages, its id (w12), and write its name as listed; else "".
        - may_be: ids of known whos that may be this who though the passage does not settle it (Dario, police officer, and Captain Dario); else [].
        - aliases: other names this passage uses for the who.
        - what: the association the passage states about the who, standing alone (senator of Kenya; a race of warriors; performer of "Hey Jude"; capital of Jiangsu; population 8.005 million).
        - names: each other entity the what names (Kenya; "Hey Jude"; Jiangsu), as a who: its name in full as the passage allows it, its type as for who, and same_as, the id of the known who it is when it is one of those listed, else "". Write a name the same way in every row, as you would write it as a who.
        - when: the time of the fact as the passage words it (in 1525; last Monday; Wednesday next; during the war), else "".
        - when_iso: the ISO 8601 form (1525; 1525-06; 1525-06-29; 1990/1995 for a range) only when the passage itself settles the date; never work out a relative date; else "".
        - when_anchor: for a relative when, what it is relative to as the passage gives it (the article's date, an event: "the coronation"); else "".
        - where: the place of the fact as the passage words it (in Nanjing; south of Paris; the wine valley), else "".
        - where_place: the place's full name only when the passage settles it (Nanjing, Jiangsu, China); else "".
        - where_anchor: for a relative where, the place it is relative to (Paris for south of Paris); else "".
        - quote: the words of the passage that state the fact, character for character.

        Note every fact a question could ask about: who did what, what is part of what, who holds which office, dates, places, numbers. Write many short rows rather than one long one. Keep the same who for the same entity in every row, as who and as name.
        """;

    /// <summary>
    /// <see cref="LinkedPrompt"/> with each thing a row mentions (in its what, where or when) a who of its own as the
    /// row's who is, with its other names, the known whos it may be, and a short note of what it is; and a when or where worded with a
    /// named event or place gives it as the anchor.
    /// </summary>
    public const string MentionsPrompt = """
        You read encyclopedia passages and note their facts as rows, one fact per row.

        For each fact a passage states, write a row:
        - passage: the id of the passage that states it.
        - who: the entity the fact is about, named in full as the passage allows it (Senate of Pakistan, not Senate; Barack Obama, not Obama, when the passage gives the full name). A place can be the who of a fact about it (its population, its region).
        - type: what the who is: person, organisation, place, artifact, work, group, kind, event, or another single word the text needs.
        - same_as: when the who is one of the known whos listed with the passages, its id (w12), and write its name as listed; else "".
        - may_be: ids of known whos that may be this who though the passage does not settle it (Dario, police officer, and Captain Dario); else [].
        - aliases: other names this passage uses for the who.
        - what: the association the passage states about the who, standing alone (senator of Kenya; a race of warriors; performer of "Hey Jude"; capital of Jiangsu; population 8.005 million).
        - names: each other thing the row mentions, in its what, its where or its when (a person, organisation, place, work, or a named event such as a war or an era), as a who of its own, just as the row's who: name in full as the passage allows it; type as for who; same_as, the id of the known who it is when it is one of those listed, else ""; may_be, ids of listed whos it may be though the passage does not settle it, else []; aliases, other names the passage uses for it; note, a few words on what it is as the passage shows it (the Indian space agency; a television network's daytime schedule). Write a name the same way in every row, as you would write it as a who.
        - when: the time of the fact as the passage words it (in 1525; last Monday; Wednesday next; during the war), else "".
        - when_iso: the ISO 8601 form (1525; 1525-06; 1525-06-29; 1990/1995 for a range) only when the passage itself settles the date; never work out a relative date; else "".
        - when_anchor: what the when is relative to or worded with, when it is an event or another time the passage names (the coronation for after the coronation; the Great Depression for during the years of the Great Depression; the article's date for last Monday); else "".
        - where: the place of the fact as the passage words it (in Nanjing; south of Paris; the wine valley), else "".
        - where_place: the place's full name only when the passage settles it (Nanjing, Jiangsu, China); else "".
        - where_anchor: the place a relative where is relative to or worded with, when the passage names it (Paris for south of Paris; the Pearl River for up the Pearl River); else "".
        - quote: the words of the passage that state the fact, character for character.

        Note every fact a question could ask about: who did what, what is part of what, who holds which office, dates, places, numbers. Write many short rows rather than one long one. Keep the same who for the same entity in every row, as who and as name.
        """;

    /// <summary>
    /// A reading of entries: the reader is shown the passages alone, no known who, and writes every thing a row names
    /// as an entry of the reply (its id, what it is in its article, the words naming it), then the rows, which give their
    /// who, names, place and anchors by those ids.
    /// </summary>
    public const string EntriesPrompt = """
        You read encyclopedia passages and note their facts as rows, one fact per row. Each thing a row names is an entry.

        First write the entries: each person, organisation, place, work, group, kind, event (a war, an era, a game) or other thing a row names, as the row's who, in its what, as its place, or as what its when or where is worded with.
        - id: e1, e2, ... One entry per thing in these passages, used by every row that names it. The ids are this reply's own: a thing of passages read before is written again here as an entry of its own.
        - passage: the id of the first passage that names it. An entry is of the article of that passage (its title): a thing named in passages of two titles is an entry for each.
        - name: in full as the passage allows it (Senate of Pakistan, not Senate; Barack Obama, not Obama, when the passage gives the full name).
        - type: person, organisation, place, artifact, work, group, kind, event, or another single word the text needs.
        - aliases: other names the passages use for it.
        - what_it_is: a few words on what it is in this article, as the passage shows it (NBA: the National Basketball Association, a basketball league; ISRO: the Indian space agency). One name can be another thing in another article (NBA: the Northcote Business Association).
        - quote: the words of the passage that name it, character for character.
        - may_be: ids of other entries here that may be this one though the passages do not settle it (Dario, police officer, and Captain Dario); else [].

        Then the rows. For each fact a passage states, write a row:
        - passage: the id of the passage that states it.
        - who: the id of the entry the fact is about. A place can be the who of a fact about it (its population, its region).
        - what: the association the passage states about the who, standing alone (senator of Kenya; a race of warriors; performer of "Hey Jude"; capital of Jiangsu; population 8.005 million).
        - names: the ids of the other entries the what names.
        - when: the time of the fact as the passage words it (in 1525; last Monday; Wednesday next; during the war), else "".
        - when_iso: the ISO 8601 form (1525; 1525-06; 1525-06-29; 1990/1995 for a range) only when the passage itself settles the date; never work out a relative date; else "".
        - when_anchor: the id of the entry the when is relative to or worded with, when the passage names it (the coronation for after the coronation; the Great Depression for during the years of the Great Depression); else "".
        - where: the place of the fact as the passage words it (in Nanjing; south of Paris; the wine valley), else "".
        - where_place: the id of the entry of the place, when the passage names it (Nanjing for in Nanjing); else "".
        - where_anchor: the id of the entry a relative where is relative to or worded with (Paris for south of Paris; the Pearl River for up the Pearl River); else "".
        - quote: the words of the passage that state the fact, character for character.

        Note every fact a question could ask about: who did what, what is part of what, who holds which office, dates, places, numbers. Write many short rows rather than one long one.
        """;

    /// <summary>The request of a piece of a reading of entries: <see cref="EntriesPrompt"/>, the session's pieces before, the passages alone.</summary>
    public static AgentRequest EntriesRequest(IReadOnlyList<(string Id, string Title, string Text)> paragraphs, IReadOnlyList<AgentMessage> before) => new()
    {
        SystemPrompt = EntriesPrompt,
        Messages = [.. before, AgentMessage.User(Passages(paragraphs))],
        ResponseFormat = new AgentResponseFormat("entries", EntriesSchema(paragraphs.Count)),
        MaxOutputTokens = EntriesOutputTokens,
    };

    /// <summary>The output a reading of entries may give for one piece, at most: its entries and rows, and the thinking
    /// before them.</summary>
    public const int EntriesOutputTokens = 32_000;

    public static string EntriesSchema(int passages)
    {
        JsonObject Passage() => new() { ["type"] = "string", ["enum"] = new JsonArray([.. Enumerable.Range(1, passages).Select(n => (JsonNode?)n.ToString(CultureInfo.InvariantCulture))]) };
        static JsonObject Items(JsonObject properties) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray([.. properties.Select(p => (JsonNode?)p.Key)]),
                ["additionalProperties"] = false,
            },
        };
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entries"] = Items(new JsonObject
                {
                    ["id"] = Text("e1, e2, ..."),
                    ["passage"] = Passage(),
                    ["name"] = Text("The thing in full"),
                    ["type"] = Text("person, organisation, place, artifact, work, group, kind, event, or another word"),
                    ["aliases"] = Texts(),
                    ["what_it_is"] = Text("A few words on what it is in this article"),
                    ["quote"] = Text("The passage's words naming it, character for character"),
                    ["may_be"] = Texts(),
                }),
                ["rows"] = Items(new JsonObject
                {
                    ["passage"] = Passage(),
                    ["who"] = Text("The id of the entry the fact is about"),
                    ["what"] = Text("The association stated about the who"),
                    ["names"] = Texts(),
                    ["when"] = Text("As the passage words it, or empty"),
                    ["when_iso"] = Text("ISO 8601 only when the passage settles it, or empty"),
                    ["when_anchor"] = Text("The id of the entry the when is worded with, or empty"),
                    ["where"] = Text("As the passage words it, or empty"),
                    ["where_place"] = Text("The id of the entry of the place, or empty"),
                    ["where_anchor"] = Text("The id of the entry a relative where is relative to, or empty"),
                    ["quote"] = Text("The passage's words, character for character"),
                }),
            },
            ["required"] = new JsonArray("entries", "rows"),
            ["additionalProperties"] = false,
        }.ToJsonString();
    }

    /// <summary>The entries and rows of a reading of entries' reply, a row's who, names, place and anchors as the reply's
    /// entry ids; null when it holds no entries and rows arrays it can be read from.</summary>
    public static (List<ReadEntry> Entries, List<ReadRow> Rows)? ParseEntries(string? reply)
    {
        try
        {
            var text = (reply ?? "").Trim();
            var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
            if (start < 0 || end <= start || JsonNode.Parse(text[start..(end + 1)]) is not JsonObject root || root["entries"] is not JsonArray entries || root["rows"] is not JsonArray rows)
                return null;
            static string S(JsonNode? item, string name) => item?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : item?[name]?.ToString() ?? "";
            static List<string> L(JsonNode? item, string name) => item?[name] is JsonArray a ? [.. a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)] : [];
            static int N(JsonNode? item) => int.TryParse(S(item, "passage"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            return (
                [.. entries.OfType<JsonObject>().Select(e => new ReadEntry(S(e, "id"), N(e), S(e, "name"), S(e, "type"), L(e, "aliases"), S(e, "what_it_is"), S(e, "quote"), L(e, "may_be")))],
                [.. rows.OfType<JsonObject>().Select(r => new ReadRow(N(r), S(r, "who"), "", "", [], [], S(r, "what"), L(r, "names"),
                    S(r, "when"), S(r, "when_iso"), S(r, "when_anchor"), S(r, "where"), S(r, "where_place"), S(r, "where_anchor"), S(r, "quote"), []))]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The passages of a piece as the reader is given them, numbered from 1.</summary>
    public static string Passages(IReadOnlyList<(string Id, string Title, string Text)> paragraphs)
    {
        var text = new StringBuilder("Passages:\n\n");
        for (var k = 0; k < paragraphs.Count; k++)
            text.Append(CultureInfo.InvariantCulture, $"<passage id=\"{k + 1}\">\nTitle: {paragraphs[k].Title}\n\n{paragraphs[k].Text}\n</passage>\n\n");
        return text.ToString();
    }

    /// <summary>The message a piece is read from: the known whos shown with it, then its passages.</summary>
    public static string Message(string known, IReadOnlyList<(string Id, string Title, string Text)> paragraphs) =>
        $"Known whos, from passages read before (id | name (type) | other names | titles | facts):\n{(known.Length > 0 ? known : "none")}\n\n{Passages(paragraphs)}";

    public static AgentRequest Request(string message, IReadOnlyList<AgentMessage> before, int passages, bool linked = false, bool mentions = false) => new()
    {
        SystemPrompt = mentions ? MentionsPrompt : linked ? LinkedPrompt : Prompt,
        Messages = [.. before, AgentMessage.User(message)],
        ResponseFormat = new AgentResponseFormat("rows", Schema(passages, linked || mentions, mentions)),
    };

    private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Texts() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };

    public static string Schema(int passages, bool linked = false, bool mentions = false)
    {
        var properties = new JsonObject
        {
            ["passage"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. Enumerable.Range(1, passages).Select(n => (JsonNode?)n.ToString(CultureInfo.InvariantCulture))]) },
            ["who"] = Text("The entity the fact is about, in full"),
            ["type"] = Text("person, organisation, place, artifact, work, group, kind, event, or another word"),
            ["same_as"] = Text("A known who's id, or empty"),
            ["may_be"] = Texts(),
            ["aliases"] = Texts(),
            ["what"] = Text("The association stated about the who"),
            ["names"] = Texts(),
            ["when"] = Text("As the passage words it, or empty"),
            ["when_iso"] = Text("ISO 8601 only when the passage settles it, or empty"),
            ["when_anchor"] = Text("What a relative when is relative to, or empty"),
            ["where"] = Text("As the passage words it, or empty"),
            ["where_place"] = Text("The place's full name only when the passage settles it, or empty"),
            ["where_anchor"] = Text("The place a relative where is relative to, or empty"),
            ["quote"] = Text("The passage's words, character for character"),
            ["keys"] = Texts(),
        };
        if (linked)
        {
            properties.Remove("keys");
            var name = new JsonObject
            {
                ["name"] = Text("The entity in full"),
                ["type"] = Text("person, organisation, place, artifact, work, group, kind, event, or another word"),
                ["same_as"] = Text("A known who's id, or empty"),
            };
            if (mentions)
            {
                name["may_be"] = Texts();
                name["aliases"] = Texts();
                name["note"] = Text("A few words on what it is");
            }
            properties["names"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = name,
                    ["required"] = new JsonArray([.. name.Select(p => (JsonNode?)p.Key)]),
                    ["additionalProperties"] = false,
                },
            };
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["rows"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = properties,
                        ["required"] = new JsonArray([.. properties.Select(p => (JsonNode?)p.Key)]),
                        ["additionalProperties"] = false,
                    },
                },
            },
            ["required"] = new JsonArray("rows"),
            ["additionalProperties"] = false,
        }.ToJsonString();
    }

    /// <summary>The rows of a reply; null when it holds no rows array it can be read from.</summary>
    public static List<ReadRow>? Parse(string? reply)
    {
        try
        {
            var text = (reply ?? "").Trim();
            var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
            if (start < 0 || end <= start || JsonNode.Parse(text[start..(end + 1)])?["rows"] is not JsonArray rows)
                return null;
            static string S(JsonNode? item, string name) => item?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : item?[name]?.ToString() ?? "";
            static List<string> L(JsonNode? item, string name) => item?[name] is JsonArray a ? [.. a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)] : [];
            // A linked reading's names are objects (name, type, same_as); a reading's otherwise are strings.
            // A reading of mentions adds may_be, aliases and note; a name without them reads as a linked reading's.
            static List<ReadName> Linked(JsonNode? item) => item?["names"] is JsonArray a
                ? [.. a.OfType<JsonObject>().Select(x => new ReadName(S(x, "name"), S(x, "type"), S(x, "same_as")) is var n && x.ContainsKey("note")
                    ? n with { MayBe = L(x, "may_be"), Aliases = L(x, "aliases"), Note = S(x, "note") } : n).Where(x => x.Name.Length > 0)]
                : [];
            return [.. rows.Select(r => Linked(r) is var linked && linked.Count > 0
                ? Read(r, [.. linked.Select(x => x.Name)]) with { Linked = linked }
                : Read(r, r?["names"] is JsonArray a ? [.. a.OfType<JsonValue>().Select(x => x.ToString()).Where(x => x.Length > 0)] : []))];

            ReadRow Read(JsonNode? r, List<string> names) => new(
                int.TryParse(S(r, "passage"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0,
                S(r, "who"), S(r, "type"), S(r, "same_as"), L(r, "may_be"), L(r, "aliases"), S(r, "what"), names,
                S(r, "when"), S(r, "when_iso"), S(r, "when_anchor"), S(r, "where"), S(r, "where_place"), S(r, "where_anchor"),
                S(r, "quote"), L(r, "keys"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a reply can be kept in the cache: it parses into rows.</summary>
    public static bool Readable(AgentRequest _, string reply) => Parse(reply) is not null;
}
