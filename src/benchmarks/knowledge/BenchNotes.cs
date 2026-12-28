using Ananke.Abstractions.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>A paragraph a search ranked, with the rows that led to it (none for a search over paragraphs).</summary>
internal sealed record RankedParagraph(string Paragraph, IReadOnlyList<string> Rows);

/// <summary>What a search gives for one question: paragraphs best first, and lines saying how it found them.</summary>
internal sealed record Ranking(IReadOnlyList<RankedParagraph> Paragraphs, IReadOnlyList<string> Trace);

/// <summary>
/// One search of the bench (<see cref="NoteBench"/>): a question in, paragraphs best first out, each with the rows that
/// led to it. It never answers the question; every model call it makes goes through the model it is given, so the
/// bench counts and prices them.
/// </summary>
internal interface IParagraphSearch
{
    /// <summary>The name the results and traces give it.</summary>
    string Name { get; }

    Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct);
}

/// <summary>
/// A notepad loaded back from its text (<see cref="NotesText.Read"/>) as the bench's searches read it: the kept rows of
/// each paragraph, about each who and naming each who; each row's words with how rare each is among the rows; whos by
/// their names; and how relevant a row's who is to the row's article. A name is matched only when it is written as a
/// name (a capital letter or a digit in it), so an other name such as <c>it</c> or <c>the city</c> finds nothing.
/// </summary>
internal sealed class BenchNotes
{
    private readonly Dictionary<string, NoteRow> _rows;
    private readonly Dictionary<string, List<NoteRow>> _byParagraph;
    private readonly Dictionary<string, List<NoteRow>> _about;
    private readonly Dictionary<string, List<NoteRow>> _naming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _whosByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _nameWords = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _words;
    private readonly Dictionary<string, double> _idf;
    private readonly double _unseenIdf;
    private readonly Dictionary<(string Who, string Title), double> _local = [];
    private readonly Dictionary<string, int> _titles = new(StringComparer.Ordinal);

    public BenchNotes(Notepad notepad)
    {
        Notepad = notepad;
        Kept = [.. notepad.Rows.Where(r => r.Pruned is null)];
        _rows = Kept.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var who in notepad.Whos.Where(w => w.MergedInto is null))
            foreach (var name in who.Names.Where(Proper))
            {
                var normal = Notepad.Normal(name);
                (_whosByName.TryGetValue(normal, out var ids) ? ids : _whosByName[normal] = new(StringComparer.Ordinal)).Add(who.Id);
                _nameWords.TryAdd(normal, Words(name));
            }
        _byParagraph = Kept.GroupBy(r => r.Paragraph, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        _about = Kept.GroupBy(WhoOf, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var row in Kept)
            foreach (var who in row.Names.SelectMany(Named).Distinct(StringComparer.Ordinal).Where(w => w != WhoOf(row)))
                (_naming.TryGetValue(who, out var rows) ? rows : _naming[who] = []).Add(row);
        _words = Kept.ToDictionary(r => r.Id, r => Words(Text(r)), StringComparer.Ordinal);
        var df = _words.Values.SelectMany(w => w).GroupBy(w => w, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        _idf = df.ToDictionary(d => d.Key, d => Math.Log(1 + (double)Kept.Count / d.Value), StringComparer.Ordinal);
        _unseenIdf = Math.Log(1 + Kept.Count);
        foreach (var (who, shares) in NotesText.Shares(notepad))
        {
            _titles[who] = shares.Count;
            foreach (var share in shares)
                _local[(who, share.Title)] = (double)share.Rows / share.OfRows;
        }
    }

    public Notepad Notepad { get; }

    /// <summary>The rows not pruned, in the order noted.</summary>
    public IReadOnlyList<NoteRow> Kept { get; }

    public NoteRow? Row(string id) => _rows.GetValueOrDefault(id);

    /// <summary>The who a row is about, after merges.</summary>
    public string WhoOf(NoteRow row) => Notepad.Resolve(row.WhoId);

    /// <summary>A paragraph's kept rows, in the order noted.</summary>
    public IReadOnlyList<NoteRow> Rows(string paragraph) => _byParagraph.GetValueOrDefault(paragraph) ?? [];

    /// <summary>The rows about a who, then those naming it.</summary>
    public IEnumerable<NoteRow> Around(string who) =>
        (_about.GetValueOrDefault(who) ?? []).Concat(_naming.GetValueOrDefault(who) ?? []);

    /// <summary>The whos a name written as a name is a name of.</summary>
    public IEnumerable<string> Named(string name) =>
        Proper(name) && _whosByName.TryGetValue(Notepad.Normal(name), out var ids) ? ids : [];

    /// <summary>The whos a row touches: its own, and those its names name.</summary>
    public IReadOnlyList<string> Touched(NoteRow row) => [.. row.Names.SelectMany(Named).Prepend(WhoOf(row)).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The whos one of whose names and <paramref name="text"/> hold one the other's words (<c>Obama</c> and <c>Barack
    /// Obama</c>), best first by the rare words they share against those either holds, then by rows about them.
    /// </summary>
    public List<(string Who, double Score)> WhosIn(string text, int take)
    {
        var words = Words(text);
        if (words.Count == 0)
            return [];
        var best = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (name, ids) in _whosByName)
        {
            var named = _nameWords[name];
            if (named.Count == 0 || !(named.IsSubsetOf(words) || words.IsSubsetOf(named)))
                continue;
            var score = Weight(named.Intersect(words)) / Weight(named.Union(words));
            foreach (var id in ids)
                if (score > best.GetValueOrDefault(id))
                    best[id] = score;
        }
        return [.. best.OrderByDescending(b => b.Value).ThenByDescending(b => _about.GetValueOrDefault(b.Key)?.Count ?? 0)
            .ThenBy(b => b.Key, StringComparer.Ordinal).Take(take).Select(b => (b.Key, b.Value))];
    }

    /// <summary>The kept rows whose words hold every one of <paramref name="words"/>.</summary>
    public IEnumerable<NoteRow> Holding(IReadOnlySet<string> words) =>
        words.Count == 0 ? [] : Kept.Where(r => words.All(_words[r.Id].Contains));

    /// <summary>The share of <paramref name="words"/>, each weighed by how rare it is among the rows, that the rows' words hold.</summary>
    public double Match(IEnumerable<NoteRow> rows, IReadOnlySet<string> words)
    {
        var all = Weight(words);
        if (all == 0)
            return 0;
        var held = rows.SelectMany(r => _words[r.Id]).ToHashSet(StringComparer.Ordinal);
        return Weight(words.Where(held.Contains)) / all;
    }

    public double Match(NoteRow row, IReadOnlySet<string> words) => Match([row], words);

    private double Weight(IEnumerable<string> words) => words.Sum(w => _idf.GetValueOrDefault(w, _unseenIdf));

    /// <summary>Local relevance: the share of the row's article's rows about its who or naming it (central to the article).</summary>
    public double Local(NoteRow row) => _local.GetValueOrDefault((WhoOf(row), row.Title));

    /// <summary>Global relevance: 1 for a who in one article, less the more articles it appears in (a hub).</summary>
    public double Spread(string who) => 1 / Math.Log2(1 + Math.Max(1, _titles.GetValueOrDefault(who)));

    /// <summary>A row's weight with relevance on, 1 to 2: more when its who is central to its article and appears in few.</summary>
    public double Weight(NoteRow row) => 1 + Local(row) * Spread(WhoOf(row));

    /// <summary>Whether a name is written as a name: a capital letter or a digit in it.</summary>
    internal static bool Proper(string name) => name.Any(c => char.IsUpper(c) || char.IsDigit(c));

    /// <summary>A text's words as the bench compares them: normalized, stop words and single letters out, digits kept.</summary>
    internal static HashSet<string> Words(string text) =>
        [.. NoteSearch.Words(text).Where(w => w.Length > 1 || char.IsAsciiDigit(w[0]))];

    /// <summary>A row's fields as words are read from them: who and other names, what, names, when, where, title.</summary>
    internal static string Text(NoteRow row) =>
        $"{row.Who} {string.Join(' ', row.Aliases)} {row.What} {string.Join(' ', row.Names)} {row.When} {row.WhenIso} {row.Where} {row.WherePlace} {row.Title}";

    /// <summary>A row as the row index holds it: who, what, when and where.</summary>
    internal static string IndexText(NoteRow row) =>
        $"{row.Who}: {row.What}{(row.When.Length > 0 ? $" | when: {row.When}" : "")}{(row.Where.Length > 0 ? $" | where: {row.Where}" : "")}";
}
