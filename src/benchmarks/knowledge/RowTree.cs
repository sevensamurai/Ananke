using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// A name, place or anchor a row gives, and the whos it settles on by name: one is a link; none or several are kept
/// and marked, and lead nowhere.
/// </summary>
internal sealed record RowLink(string Field, string Text, IReadOnlyList<string> Whos)
{
    public bool Settled => Whos.Count == 1;
}

/// <summary>
/// A name rows give that settles on no who or on several, as a place in the tree of its own: not a who, it lists every
/// row giving it and the whos it may be (none, or its candidates, none of them picked).
/// </summary>
internal sealed record TreeName(string Name, IReadOnlyList<string> Candidates, IReadOnlyList<string> Rows);

/// <summary>A kept row as the row tree holds it: its who after merges, its paragraph and title, its fields and its links.</summary>
internal sealed record RowNode(string Id, string Who, string Paragraph, string Title, string What, string When, string WhenStandard, string Where, string WhereStandard, IReadOnlyList<RowLink> Links);

/// <summary>
/// The kept rows of a notes text folder (<see cref="NotesText"/>) as a tree, built by code from the rows' fields with
/// no model call: per who after merges, its rows by paragraph and the rows naming it; per row, its paragraph and title
/// and the whos it leads to. A row's names the reader gave a who by id (a linked reading) are links to those whos
/// alone, two whos of one name staying two, and those whos are in the tree with or without rows of their own. A row's
/// other names, its place (<c>where standard</c>, else <c>where</c>) and its anchors (<c>where anchor</c>, <c>when
/// anchor</c>) each settle on the whos of the tree one of whose names is that text, normalized and whole; a text matches only when written as a name (<see cref="BenchNotes.Proper"/>), and a place
/// settling on several whos settles on the one of them typed a place, when there is one. A text settling on one who is
/// a link; on none or several it is kept and marked, and, written as a name, is a <see cref="TreeName"/> listing the
/// rows giving it, so rows giving the same name are joined through it. Navigation is lookups only: by id, name,
/// type, date or date range, place, title and paragraph. Written beside the notes as <see cref="FileName"/> and read
/// back from it alone.
/// </summary>
internal sealed partial class RowTree
{
    public const string FileName = "row-tree.txt";

    /// <summary>The fields a row's links are made from, in the order written.</summary>
    public static readonly string[] LinkFields = ["names", "where", "where anchor", "when anchor"];

    private readonly Dictionary<string, TreeWho> _whos;
    private readonly Dictionary<string, RowNode> _rows;
    private readonly Dictionary<string, List<string>> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _byParagraph = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _byTitle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _byPlace = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _naming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TreeName> _names = new(StringComparer.Ordinal);
    private readonly List<(string Row, long From, long To)> _dated = [];

    private RowTree(IEnumerable<TreeWho> whos, IEnumerable<RowNode> rows)
    {
        _whos = whos.ToDictionary(w => w.Id, StringComparer.Ordinal);
        _rows = rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var who in Whos)
            foreach (var name in NamesOf(who))
                Add(_byName, name, who.Id);
        foreach (var row in Rows)
        {
            Branch(_whos[row.Who].About, row);
            foreach (var who in LeadsTo(row))
            {
                Branch(_whos[who].NamedIn, row);
                Add(_naming, who, row.Id);
            }
            foreach (var link in row.Links.Where(IsName))
            {
                var key = Notepad.Normal(link.Text);
                var name = _names.GetValueOrDefault(key) ?? new TreeName(link.Text, _byName.GetValueOrDefault(key) ?? [], []);
                if (!name.Rows.Contains(row.Id))
                    _names[key] = name with { Rows = [.. name.Rows, row.Id] };
            }
            Add(_byParagraph, row.Paragraph, row.Id);
            Add(_byTitle, Notepad.Normal(row.Title), row.Id);
            foreach (var place in new[] { row.Where, row.WhereStandard }.Concat(row.Links.Where(l => l.Field == "where anchor").Select(l => l.Text)))
                if (Notepad.Normal(place) is { Length: > 0 } normal && !(_byPlace.GetValueOrDefault(normal)?.Contains(row.Id) ?? false))
                    Add(_byPlace, normal, row.Id);
            foreach (var (from, to) in Dates(row.WhenStandard))
                _dated.Add((row.Id, from, to));
        }
    }

    private static void Add(Dictionary<string, List<string>> index, string key, string id) =>
        (index.TryGetValue(key, out var ids) ? ids : index[key] = []).Add(id);

    private static void Branch(List<TreeBranch> branches, RowNode row)
    {
        var at = branches.FindIndex(b => b.Paragraph == row.Paragraph);
        if (at < 0)
            branches.Add(new TreeBranch(row.Paragraph, row.Title, [row.Id]));
        else if (!branches[at].Rows.Contains(row.Id))
            branches[at] = branches[at] with { Rows = [.. branches[at].Rows, row.Id] };
    }

    /// <summary>A who's names as links settle on them: its name and other names written as names, normalized.</summary>
    private static IEnumerable<string> NamesOf(TreeWho who) =>
        who.Names.Prepend(who.Name).Where(BenchNotes.Proper).Select(Notepad.Normal).Distinct(StringComparer.Ordinal);

    private static int Order(string id) => int.Parse(id.AsSpan(1), CultureInfo.InvariantCulture);

    /// <summary>The whos, in id order.</summary>
    public IEnumerable<TreeWho> Whos => _whos.Values.OrderBy(w => Order(w.Id));

    /// <summary>The rows, in id order.</summary>
    public IEnumerable<RowNode> Rows => _rows.Values.OrderBy(r => Order(r.Id));

    public TreeWho? Who(string id) => _whos.GetValueOrDefault(id);

    public RowNode? Row(string id) => _rows.GetValueOrDefault(id);

    /// <summary>The whos one of whose names is <paramref name="name"/>, written as a name, normalized and whole; in id order.</summary>
    public List<TreeWho> Named(string name) =>
        !BenchNotes.Proper(name) ? [] : [.. (_byName.GetValueOrDefault(Notepad.Normal(name)) ?? []).Select(id => _whos[id])];

    /// <summary>The whos of a type, in id order.</summary>
    public List<TreeWho> OfType(string type) => [.. Whos.Where(w => w.Type == type)];

    /// <summary>A who's own rows, a branch a paragraph, in the order the paragraphs were first noted.</summary>
    public IReadOnlyList<TreeBranch> About(string who) => Who(who)?.About ?? [];

    /// <summary>The rows of other whos leading to <paramref name="who"/>, in id order.</summary>
    public List<RowNode> Naming(string who) => [.. (_naming.GetValueOrDefault(who) ?? []).Select(id => _rows[id])];

    /// <summary>
    /// The name <paramref name="name"/>, written as a name, normalized and whole, as rows give it settling on no who or
    /// on several: the rows giving it, in id order, and its candidates; null when no row gives it so.
    /// </summary>
    public TreeName? Name(string name) => BenchNotes.Proper(name) ? _names.GetValueOrDefault(Notepad.Normal(name)) : null;

    /// <summary>The names settling on no who or on several, in the order first given.</summary>
    public IEnumerable<TreeName> Names => _names.Values;

    /// <summary>Whether a link is to a <see cref="TreeName"/>: it settles on no who or on several, and is written as a name.</summary>
    private static bool IsName(RowLink link) => !link.Settled && BenchNotes.Proper(link.Text);

    /// <summary>The whos a row leads to: those its links settle on, its own left out, each once, in the order given.</summary>
    public static List<string> LeadsTo(RowNode row) =>
        [.. row.Links.Where(l => l.Settled && l.Whos[0] != row.Who).Select(l => l.Whos[0]).Distinct(StringComparer.Ordinal)];

    /// <summary>A paragraph's rows, in id order.</summary>
    public List<RowNode> InParagraph(string paragraph) => [.. (_byParagraph.GetValueOrDefault(paragraph) ?? []).Select(id => _rows[id])];

    /// <summary>The other rows of a row's paragraph, in id order.</summary>
    public List<RowNode> Siblings(RowNode row) => [.. InParagraph(row.Paragraph).Where(r => r.Id != row.Id)];

    /// <summary>A title's rows, the title normalized; in id order.</summary>
    public List<RowNode> InTitle(string title) => [.. (_byTitle.GetValueOrDefault(Notepad.Normal(title)) ?? []).Select(id => _rows[id])];

    /// <summary>The rows whose where, where standard or where anchor is <paramref name="place"/>, normalized and whole; in id order.</summary>
    public List<RowNode> At(string place) => [.. (_byPlace.GetValueOrDefault(Notepad.Normal(place)) ?? []).Select(id => _rows[id])];

    /// <summary>The rows whose when standard falls on <paramref name="date"/> (<c>1990</c>, <c>1990-05</c>, <c>1990-05-03</c>), or overlaps it.</summary>
    public List<RowNode> On(string date) => Between(date, date);

    /// <summary>
    /// The rows whose when standard overlaps the range from <paramref name="from"/> to <paramref name="to"/>, each an
    /// ISO 8601 date (a year, a month or a day); in id order. A when standard that is not such a date or range is not
    /// found by date.
    /// </summary>
    public List<RowNode> Between(string from, string to)
    {
        var (start, end) = (Dates(from).Single().From, Dates(to).Single().To);
        return [.. _dated.Where(d => d.From <= end && d.To >= start).Select(d => d.Row).Distinct(StringComparer.Ordinal).Select(id => _rows[id]).OrderBy(r => Order(r.Id))];
    }

    /// <summary>The whos of rows, each once, in the order first met.</summary>
    public List<TreeWho> WhosOf(IEnumerable<RowNode> rows) => [.. rows.Select(r => r.Who).Distinct(StringComparer.Ordinal).Select(id => _whos[id])];

    [GeneratedRegex(@"^(-?\d{1,4})(?:-(\d{2}))?(?:-(\d{2}))?$")]
    private static partial Regex IsoDate();

    /// <summary>
    /// The spans of an ISO 8601 date, range or list (<c>1990</c>, <c>1990-05-03</c>, <c>1990/1995</c>, <c>1990;
    /// 1992/1994</c>), each as two numbers ordered as the days are (year, month, day as digits); a range open at one
    /// end runs on to the earliest or latest. A part that is not such a date gives no span.
    /// </summary>
    internal static List<(long From, long To)> Dates(string iso)
    {
        static (long From, long To)? Day(string part)
        {
            if (IsoDate().Match(part.Trim()) is not { Success: true } m)
                return null;
            var year = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 10000;
            var (month, day) = (m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0, m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0);
            return (year + (month == 0 ? 1 : month) * 100 + (day == 0 ? 1 : day), year + (month == 0 ? 12 : month) * 100 + (day == 0 ? 31 : day));
        }
        var spans = new List<(long, long)>();
        foreach (var part in iso.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ends = part.Split('/');
            if (ends.Length == 1 && Day(part) is { } one)
                spans.Add(one);
            else if (ends.Length == 2 && (ends[0].Trim().Length == 0 ? (long.MinValue, long.MinValue) : Day(ends[0])) is { } a
                && (ends[1].Trim().Length == 0 ? (long.MaxValue, long.MaxValue) : Day(ends[1])) is { } b && (a.Item1 != long.MinValue || b.Item1 != long.MaxValue))
                spans.Add((a.Item1, b.Item2));
        }
        return spans;
    }

    /// <summary>The tree of the kept rows of the notes text in <paramref name="folder"/>, with no other file and no model call.</summary>
    public static RowTree Build(string folder, bool byId = false) => Build(NotesText.Read(folder).Notepad, byId);

    /// <summary>
    /// The tree of a notepad's kept rows. <paramref name="byId"/> (a reading of entries): a row's links are the entries
    /// it gives by id alone, its names, place and anchors, each to its who after merges; a text with no id is no link,
    /// and no text is matched to a name, so there is no <see cref="TreeName"/>.
    /// </summary>
    public static RowTree Build(Notepad notepad, bool byId = false)
    {
        var kept = notepad.Rows.Where(r => r.Pruned is null).ToList();
        var holding = kept.SelectMany(r => r.EntryIds).Select(notepad.Resolve).ToHashSet(StringComparer.Ordinal);
        var whos = notepad.Whos.Where(w => w.MergedInto is null && holding.Contains(w.Id))
            .Select(w => new TreeWho { Id = w.Id, Name = w.Name, Type = w.Type, Names = [.. w.Names.Where(n => n != w.Name).Order(StringComparer.Ordinal)] })
            .OrderBy(w => Order(w.Id)).ToList();
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var who in whos)
            foreach (var name in NamesOf(who))
                Add(byName, name, who.Id);
        var types = whos.ToDictionary(w => w.Id, w => w.Type, StringComparer.Ordinal);
        RowLink Link(string field, string text)
        {
            List<string> named = BenchNotes.Proper(text) ? byName.GetValueOrDefault(Notepad.Normal(text)) ?? [] : [];
            // A where names a place: of several whos of that name, the one place among them is the one it names.
            if (named.Count > 1 && field is "where" or "where anchor" && named.Where(id => types[id] == "place").ToList() is [var place])
                named = [place];
            return new(field, text, named);
        }
        RowLink ById(string field, string text, string id) => new(field, text, [notepad.Resolve(id)]);
        var rows = kept.Select(r => new RowNode(r.Id, notepad.Resolve(r.WhoId), r.Paragraph, r.Title, r.What, r.When, r.WhenIso, r.Where, r.WherePlace, byId ?
        [
            .. r.NameIds.Select((id, i) => ById("names", r.Names[i], id)),
            .. r.WherePlaceId.Length > 0 ? [ById("where", r.WherePlace, r.WherePlaceId)] : Array.Empty<RowLink>(),
            .. r.WhereAnchorId.Length > 0 ? [ById("where anchor", r.WhereAnchor, r.WhereAnchorId)] : Array.Empty<RowLink>(),
            .. r.WhenAnchorId.Length > 0 ? [ById("when anchor", r.WhenAnchor, r.WhenAnchorId)] : Array.Empty<RowLink>(),
        ] :
        [
            // A name the reader gave a who by id is a link to that who after merges, whatever it is written as.
            .. r.Names.Select((n, i) => r.NameIds.Count == r.Names.Count ? new RowLink("names", n, [notepad.Resolve(r.NameIds[i])]) : Link("names", n)),
            .. (r.WherePlace.Length > 0 ? r.WherePlace : r.Where) is { Length: > 0 } place ? [Link("where", place)] : Array.Empty<RowLink>(),
            .. r.WhereAnchor.Length > 0 ? [Link("where anchor", r.WhereAnchor)] : Array.Empty<RowLink>(),
            .. r.WhenAnchor.Length > 0 ? [Link("when anchor", r.WhenAnchor)] : Array.Empty<RowLink>(),
        ]));
        return new RowTree(whos, rows);
    }

    private const string NoWho = "no who";

    private const string Several = "several";

    /// <summary>A link's whos as written: a who's id and name, <c>no who</c>, or <c>several</c> and their ids.</summary>
    private string Target(RowLink link) => link.Whos.Count switch
    {
        0 => NoWho,
        1 => $"{link.Whos[0]} {_whos[link.Whos[0]].Name}",
        _ => $"{Several} {string.Join(' ', link.Whos)}",
    };

    /// <summary>
    /// The tree as text: a block a who (id order) with its name, type and other names, then each paragraph of its own
    /// rows (<c>about</c>), each row as its what followed by its when and where and a <c>to</c> line per link (field,
    /// text, whos); then a block a name settling on no who or on several, with its candidates and the rows giving it. The
    /// rows naming a who and the names are not read back: they are each row's links read the other way.
    /// </summary>
    public async Task WriteAsync(string folder, CancellationToken ct)
    {
        var text = new NotesText.Block();
        foreach (var who in Whos)
        {
            text.Add("who", who.Id).Add("name", who.Name).Add("type", who.Type);
            foreach (var name in who.Names)
                text.Add("also called", name);
            foreach (var branch in who.About)
            {
                text.Add("about", $"{branch.Paragraph} | {branch.Title}");
                foreach (var row in branch.Rows.Select(id => _rows[id]))
                {
                    text.Add("row", $"{row.Id} | {row.What}").Add("when", row.When).Add("when standard", row.WhenStandard)
                        .Add("where", row.Where).Add("where standard", row.WhereStandard);
                    foreach (var link in row.Links)
                        text.Add("to", $"{link.Field} | {link.Text} | {Target(link)}");
                }
            }
            text.End();
        }
        foreach (var name in Names)
        {
            text.Add("name", name.Name);
            foreach (var candidate in name.Candidates)
                text.Add("candidate", $"{candidate} {_whos[candidate].Name}");
            text.Add("rows", string.Join(", ", name.Rows)).End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, FileName), text.ToString(), ct);
    }

    /// <summary>The tree from the file <see cref="WriteAsync"/> wrote in <paramref name="folder"/>, with no other file.</summary>
    public static RowTree Read(string folder)
    {
        var whos = new List<TreeWho>();
        var rows = new List<RowNode>();
        foreach (var block in NotesText.Blocks(Path.Combine(folder, FileName)).Where(b => b.Has("who")))
        {
            var who = new TreeWho { Id = block.One("who"), Name = block.One("name"), Type = block.One("type"), Names = block.All("also called") };
            whos.Add(who);
            var (paragraph, title) = ("", "");
            RowNode? row = null;
            void Close()
            {
                if (row is not null)
                    rows.Add(row);
                row = null;
            }
            foreach (var (field, value) in block.Lines)
                switch (field)
                {
                    case "about":
                        Close();
                        var at = value.Split(" | ", 2);
                        (paragraph, title) = (at[0], at[1]);
                        break;
                    case "row":
                        Close();
                        var parts = value.Split(" | ", 2);
                        row = new RowNode(parts[0], who.Id, paragraph, title, parts.ElementAtOrDefault(1) ?? "", "", "", "", "", []);
                        break;
                    case "when":
                        row = row! with { When = value };
                        break;
                    case "when standard":
                        row = row! with { WhenStandard = value };
                        break;
                    case "where":
                        row = row! with { Where = value };
                        break;
                    case "where standard":
                        row = row! with { WhereStandard = value };
                        break;
                    case "to":
                        var link = value.Split(" | ");
                        var target = link[^1];
                        IReadOnlyList<string> ids = target == NoWho ? []
                            : target.StartsWith(Several + " ", StringComparison.Ordinal) ? target[(Several.Length + 1)..].Split(' ')
                            : [target.Split(' ', 2)[0]];
                        row = row! with { Links = [.. row.Links, new RowLink(link[0], string.Join(" | ", link[1..^1]), ids)] };
                        break;
                }
            Close();
        }
        return new RowTree(whos, rows);
    }

    /// <summary>A row in one line, its who and links: as the hop walk lists it.</summary>
    public string Line(RowNode row) =>
        $"{row.Id} {row.Who} {_whos[row.Who].Name}: {row.What}{(row.When.Length > 0 ? $" | when: {row.When}" : "")}{(row.Where.Length > 0 ? $" | where: {row.Where}" : "")}"
        + (row.Links.Count == 0 ? "" : $" | to: {string.Join("; ", row.Links.Select(l => $"{l.Field} {l.Text} -> {Target(l)}"))}");

    /// <summary>
    /// The whos and names a paragraph's rows touch, each with how it is first reached: <c>who</c> (a row's own) or the
    /// link's field. A name (<see cref="TreeName"/>) is keyed by its normalized text after <see cref="NameKey"/>.
    /// </summary>
    private Dictionary<string, string> Touched(string paragraph)
    {
        var touched = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in InParagraph(paragraph))
        {
            touched.TryAdd(row.Who, "who");
            foreach (var link in row.Links.Where(l => l.Settled))
                touched.TryAdd(link.Whos[0], link.Field);
            foreach (var link in row.Links.Where(IsName))
                touched.TryAdd(NameKey + Notepad.Normal(link.Text), link.Field);
        }
        return touched;
    }

    private const string NameKey = "name ";

    /// <summary>
    /// The links between a question's hops as MuSiQue states them: hop b is linked to hop a when its question names
    /// <c>#a</c>, once per hop it names, and a hop naming none is linked to no hop; each link with the two hops'
    /// supporting paragraphs, when both have one.
    /// </summary>
    internal static List<(Musique.Question Question, int From, int To, string? FromParagraph, string? ToParagraph)> Links(IEnumerable<Musique.Question> questions)
    {
        var links = new List<(Musique.Question, int, int, string?, string?)>();
        foreach (var question in questions)
        {
            var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
            string? Paragraph(int h) => question.Decomposition[h].SupportIdx is { } idx && byIdx.TryGetValue(idx, out var p) ? Musique.Key(p) : null;
            for (var h = 1; h < question.Decomposition.Count; h++)
                foreach (var from in HopRef().Matches(question.Decomposition[h].Text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1)
                    .Where(j => j >= 0 && j < h).Distinct().Order())
                    links.Add((question, from + 1, h + 1, Paragraph(from), Paragraph(h)));
        }
        return links;
    }

    [GeneratedRegex(@"#(\d+)")]
    private static partial Regex HopRef();

    /// <summary>
    /// MuSiQue's hops walked over the tree, the links as it states them (<see cref="Links"/>): a link between two hops is
    /// joined when a row of one hop's paragraph and a row of the other's touch a who in common, a row's own or one it
    /// leads to, else a name in common that settles on no who or on several (<see cref="TreeName"/>). Counted by how the
    /// who or name in common is reached on each side, and each link joined listed with it; each link not joined is listed
    /// with its two paragraphs' rows and the reason.
    /// </summary>
    public JsonObject Walk(IReadOnlyList<Musique.Question> questions)
    {
        var links = Links(questions);
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var notJoined = new JsonArray();
        var throughName = new JsonArray();
        var through = new JsonArray();
        var joined = 0;
        foreach (var (question, from, to, fromParagraph, toParagraph) in links)
        {
            string? reason = null;
            if (fromParagraph is null || toParagraph is null)
                reason = $"hop {(fromParagraph is null ? from : to)} has no paragraph";
            else if (InParagraph(fromParagraph).Count == 0 || InParagraph(toParagraph).Count == 0)
                reason = $"hop {(InParagraph(fromParagraph).Count == 0 ? from : to)}'s paragraph has no kept rows";
            else
            {
                var (a, b) = (Touched(fromParagraph), Touched(toParagraph));
                var common = a.Keys.Where(b.ContainsKey).ToList();
                if ((common.Where(k => !k.StartsWith(NameKey, StringComparison.Ordinal)).OrderBy(Order).FirstOrDefault()
                    ?? common.Order(StringComparer.Ordinal).FirstOrDefault()) is { } first)
                {
                    joined++;
                    var kind = string.Join(" + ", new[] { a[first], b[first] }.Order(StringComparer.Ordinal));
                    if (first.StartsWith(NameKey, StringComparison.Ordinal))
                    {
                        var name = _names[first[NameKey.Length..]];
                        kind += name.Candidates.Count == 0 ? ", a name with no who" : ", a name of several whos";
                        throughName.Add($"{question.Id} hop {from} -> {to}: {name.Name}");
                    }
                    kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                    through.Add($"{question.Id} hop {from} -> {to}: {(first.StartsWith(NameKey, StringComparison.Ordinal) ? _names[first[NameKey.Length..]].Name : $"{first} {_whos[first].Name}")} ({kind})");
                    continue;
                }
                reason = Unsettled(fromParagraph, b, from) ?? Unsettled(toParagraph, a, to)
                    ?? $"no who in common; hop {from}'s answer '{question.Decomposition[from - 1].Answer}' in hop {from}'s rows: {Answer(fromParagraph, question.Decomposition[from - 1].Answer)}; in hop {to}'s rows: {Answer(toParagraph, question.Decomposition[from - 1].Answer)}";
            }
            notJoined.Add(new JsonObject
            {
                ["question"] = question.Id,
                ["link"] = $"hop {from} -> {to}",
                ["reason"] = reason,
                [$"hop {from} rows"] = new JsonArray([.. (fromParagraph is null ? [] : InParagraph(fromParagraph)).Select(r => (JsonNode)Line(r))]),
                [$"hop {to} rows"] = new JsonArray([.. (toParagraph is null ? [] : InParagraph(toParagraph)).Select(r => (JsonNode)Line(r))]),
            });
        }
        return new JsonObject
        {
            ["links"] = links.Count,
            ["links_with_both_paragraphs"] = links.Count(l => l.FromParagraph is not null && l.ToParagraph is not null),
            ["joined"] = joined,
            ["joined_by_kind"] = new JsonObject(kinds.Select(k => KeyValuePair.Create(k.Key, (JsonNode?)k.Value))),
            ["joined_through_a_name"] = throughName,
            ["joined_through"] = through,
            ["not_joined"] = notJoined,
        };
    }

    /// <summary>
    /// How a paragraph's rows hold a hop's answer: as a who (a row's own or one it leads to) one of whose names is the
    /// answer, as a text of a link that settles on no who or several, only in a row's what, or not at all; each compared
    /// normalized, a text holding the answer or held in it.
    /// </summary>
    private string Answer(string paragraph, string answer)
    {
        var normal = Notepad.Normal(answer);
        bool Holds(string text) => Notepad.Normal(text) is { Length: > 0 } t && (t.Contains(normal, StringComparison.Ordinal) || normal.Contains(t, StringComparison.Ordinal));
        var rows = InParagraph(paragraph);
        var whos = rows.SelectMany(r => LeadsTo(r).Prepend(r.Who)).Distinct(StringComparer.Ordinal)
            .Where(id => _whos[id].Names.Prepend(_whos[id].Name).Any(n => Notepad.Normal(n) == normal)).ToList();
        if (whos.Count > 0)
            return $"the who {string.Join(", ", whos.Select(id => $"{id} {_whos[id].Name}"))}";
        if (rows.SelectMany(r => r.Links).FirstOrDefault(l => !l.Settled && Holds(l.Text)) is { } link)
            return $"'{link.Text}' ({link.Field}), settling on {(link.Whos.Count == 0 ? "no who" : "several whos")}";
        if (rows.SelectMany(r => r.Links).FirstOrDefault(l => Holds(l.Text)) is { } other)
            return $"'{other.Text}' ({other.Field}), settling on {other.Whos[0]} {_whos[other.Whos[0]].Name}";
        if (rows.FirstOrDefault(r => Holds(_whos[r.Who].Name) || _whos[r.Who].Names.Any(Holds)) is { } about)
            return $"the who {about.Who} {_whos[about.Who].Name}, named otherwise";
        return rows.FirstOrDefault(r => Notepad.Normal(r.What).Contains(normal, StringComparison.Ordinal)) is { } what
            ? $"only in the what of {what.Id}" : "not noted";
    }

    /// <summary>Why a link is not joined when a text of one paragraph's rows settles on several whos, one of them touched by the other paragraph's rows.</summary>
    private string? Unsettled(string paragraph, Dictionary<string, string> other, int hop) =>
        InParagraph(paragraph).SelectMany(r => r.Links).FirstOrDefault(l => l.Whos.Count > 1 && l.Whos.Any(other.ContainsKey)) is { } link
            ? $"joined only through '{link.Text}' (hop {hop}, {link.Field}), which settles on several whos: {string.Join(", ", link.Whos)}"
            : null;

    /// <summary>
    /// With no model call: the tree built from the notes text in <paramref name="folder"/> (by entry ids alone under
    /// <paramref name="byId"/>) and written beside it, read
    /// back from its file alone, and MuSiQue's hops of the folder's questions walked over the tree read back; beside it,
    /// the pairs of hops the bench walks (<see cref="NoteBench.Links"/>) that the same rows join by name as the bench's
    /// searches touch whos (<see cref="NoteBench.HopLinks"/>), and how those pairs differ from the links MuSiQue states.
    /// </summary>
    public static async Task<JsonObject> WalkAsync(string folder, CancellationToken ct, bool byId = false)
    {
        var (notepad, questions) = NotesText.Read(folder);
        await Build(notepad, byId).WriteAsync(folder, ct);
        var written = await File.ReadAllTextAsync(Path.Combine(folder, FileName), ct);
        var tree = Read(folder);
        await tree.WriteAsync(folder, ct);
        if (await File.ReadAllTextAsync(Path.Combine(folder, FileName), ct) != written)
            throw new InvalidDataException($"{FileName} read back and written again is not the same");
        return new JsonObject
        {
            ["folder"] = folder,
            ["shape"] = tree.Shape(),
            ["bench_pairs"] = Pairs(questions, NoteBench.HopLinks(questions, new BenchNotes(notepad), null)),
            ["walk"] = tree.Walk(questions),
        };
    }

    /// <summary>The bench's pairs of hops beside the links MuSiQue states: how many, joined by name, and those of each not in the other.</summary>
    private static JsonObject Pairs(IReadOnlyList<Musique.Question> questions, JsonObject byName)
    {
        static HashSet<string> Of(IEnumerable<(Musique.Question Question, int From, int To, string? FromParagraph, string? ToParagraph)> links) =>
            [.. links.Select(l => $"{l.Question.Id} hop {l.From} -> {l.To}")];
        var (pairs, stated) = (Of(NoteBench.Links(questions)), Of(Links(questions)));
        return new JsonObject
        {
            ["pairs"] = pairs.Count,
            ["joined_by_name"] = byName["joined_by_name"]!.DeepClone(),
            ["pairs_not_links"] = new JsonArray([.. pairs.Except(stated).Order(StringComparer.Ordinal).Select(p => (JsonNode)p)]),
            ["links_not_walked"] = new JsonArray([.. stated.Except(pairs).Order(StringComparer.Ordinal).Select(p => (JsonNode)p)]),
        };
    }

    /// <summary>The tree's shape: whos, rows, branches, and the links by field, settled, settling on no who and on several.</summary>
    public JsonObject Shape() => new()
    {
        ["whos"] = _whos.Count,
        ["rows"] = _rows.Count,
        ["branches_about"] = _whos.Values.Sum(w => w.About.Count),
        ["branches_named_in"] = _whos.Values.Sum(w => w.NamedIn.Count),
        ["whos_named_by_a_row"] = _naming.Count,
        ["names_no_who"] = _names.Values.Count(n => n.Candidates.Count == 0),
        ["names_several"] = _names.Values.Count(n => n.Candidates.Count > 0),
        ["rows_with_a_date"] = _dated.Select(d => d.Row).Distinct(StringComparer.Ordinal).Count(),
        ["links"] = new JsonObject(LinkFields.Select(f =>
        {
            var of = _rows.Values.SelectMany(r => r.Links).Where(l => l.Field == f).ToList();
            return KeyValuePair.Create(f, (JsonNode?)new JsonObject
            {
                ["all"] = of.Count,
                ["settled"] = of.Count(l => l.Settled),
                ["no_who"] = of.Count(l => l.Whos.Count == 0),
                ["several"] = of.Count(l => l.Whos.Count > 1),
            });
        })),
    };
}
