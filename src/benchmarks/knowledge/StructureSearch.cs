using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Search over a settled <see cref="NameStructure"/>, a fixed loop. The model reads the question into rows like the
/// notes' rows, with numbered blanks (<see cref="ReadPrompt"/>). Code enters the structure by each name the question
/// writes, as written and case ignored (<see cref="Candidates"/>; several things under it, or none and names holding
/// all its words, are settled by a small question: <see cref="EntryPrompt"/>); picks the row whose blank has the most
/// known sides (<see cref="Pick"/>); and shows one thing's view: its card, then its facts and neighbours one line each,
/// narrowed only by structure, the row's date, its place or the facts shared with a second known thing
/// (<see cref="Build"/>), as an index by type then decade when it is over <see cref="ViewLines"/> lines
/// (<see cref="Render"/>). The model reads the view and fills the blank, opens a group or a neighbour, or says the blank
/// is not here (<see cref="ViewPrompt"/>); code then tries the next way in (<see cref="Ways"/>). One last call answers
/// from the facts used (<see cref="AnswerPrompt"/>). No embedding, no text ranking: text is matched only at entry,
/// and a row's words are never a key. Each question leaves its record as text.
/// </summary>
internal static partial class StructureSearch
{
    /// <summary>The lines a view shows before it is shown as an index; a guess, to be set from a run.</summary>
    public const int ViewLines = 200;

    /// <summary>The facts a neighbour's line shows; the rest are shown when the model opens it.</summary>
    public const int LineFacts = 3;

    /// <summary>The branches a question may have at most, its first included; past it, a thing is not followed and is
    /// named in the record.</summary>
    public const int MaxBranches = 12;

    /// <summary>The reads of one way in: the view, then the groups or neighbours the model opens.</summary>
    public const int ReadsPerWay = 4;

    public const string FactsGroup = "facts";

    public const string Undated = "undated";

    public const string Types = "person, work, place, organisation, group, event, kind, artifact, character";

    public const string ReadPrompt = $$"""
        You read a question into rows like those of a notepad, so that a search can fill in what it asks. A row is one fact between two or more sides: who, what (the relation, a few words), the other things it names, when, where.

        Write in "names" every thing the question names, as the question writes it but without the words that only say what kind of thing it is ("Blue Rooms", not "the album Blue Rooms"), and nothing it does not name: a thing the question only describes is a blank, even when you know what it is. A blank ("?1", "?2", ...) stands for a thing or a value the question asks about or that a step towards the answer needs; give it its type ({{Types}}, or value for a name, a colour, a number or a date) and whether one or several are expected. Every blank is a side of a row: its who, one of its names or its where, never words in its what. A row's who, names and where are each one of the names or a blank. Write the rows in the order a person would find them, each with at most one blank no earlier row finds. "when" is the ISO date (1953, 2024-07-29) the row's fact holds at, when the question gives one; else "".

        For example, "Which instruments did the founder of the band that recorded Blue Rooms in 1982 play?" is
        {"names": ["Blue Rooms"], "blanks": [{"id": "?1", "type": "group", "several": false}, {"id": "?2", "type": "person", "several": false}, {"id": "?3", "type": "kind", "several": true}],
         "rows": [{"who": "Blue Rooms", "what": "album recorded by", "names": ["?1"], "when": "1982", "where": ""},
                  {"who": "?2", "what": "founded", "names": ["?1"], "when": "", "where": ""},
                  {"who": "?2", "what": "played", "names": ["?3"], "when": "", "where": ""}]}
        """;

    public const string EntryPrompt = """
        A question names a thing. The notes hold several things under that name, or under names holding all its words. From each one's card (id | names (type) | articles | what it is | words naming it | years | facts), say which one is the thing the question calls by that name, or none of them. Reply with its id, or "" for none, and one line why.
        """;

    public const string ViewPrompt = """
        You fill one blank of a question's rows from a view of the notes, that blank only: the other rows are searched after it, from what fills it. one thing's card, then its facts and its neighbours, one line each. A neighbour's line gives its id, name, type, how many of the thing's facts name it, and those facts. A view too long to show is an index of groups.

        Reply with one action:
        - "fill": the view says what fills the blank. "things": the ids of the things that fill it (neighbours, or things on the card); or "value": a value (a name, a colour, a number, a date) read on a fact or on the card. "facts": the ids of the facts that say so; none when the card says it.
        - "open": "open" a group of the index as written, or a neighbour's id to see every fact it shares with this thing. A blank that is a thing is filled by its id: when the view names the thing but shows no line for it, open the group that holds it, whatever its type.
        - "not_here": the view does not say what fills the blank.
        When the view names several things in the relation the row asks and does not say which one fills the blank, fill it with all of them: each is followed on its own and the later rows tell them apart. Use only what the view says, not what you know. Add one line why.
        """;

    public const string AnswerPrompt = """
        Answer the question from the facts a search of the notes found: its rows with each blank as filled, each fact with its quote and paragraph, and the cards it read. Count and compare here when the question asks it. When a row the answer needs was not filled, the answer is not in the notes: say so, and name the row where the search stopped. Reply with the answer in a few words and one line on the facts it rests on.
        """;

    private static readonly string ReadSchema = Schema(new JsonObject
    {
        ["names"] = Strings(),
        ["blanks"] = ArrayOf(new JsonObject
        {
            ["id"] = Text(),
            ["type"] = Text(),
            ["several"] = new JsonObject { ["type"] = "boolean" },
        }),
        ["rows"] = ArrayOf(new JsonObject
        {
            ["who"] = Text(),
            ["what"] = Text(),
            ["names"] = Strings(),
            ["when"] = Text(),
            ["where"] = Text(),
        }),
    });

    private static readonly string EntrySchema = Schema(new JsonObject { ["id"] = Text(), ["why"] = Text() });

    private static readonly string ViewSchema = Schema(new JsonObject
    {
        ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("fill", "open", "not_here") },
        ["things"] = Strings(),
        ["value"] = Text(),
        ["facts"] = Strings(),
        ["open"] = Text(),
        ["why"] = Text(),
    });

    private static readonly string AnswerSchema = Schema(new JsonObject { ["answer"] = Text(), ["rests_on"] = Text() });

    private static JsonObject Text() => new() { ["type"] = "string" };

    private static JsonObject Strings() => new() { ["type"] = "array", ["items"] = Text() };

    private static JsonObject ArrayOf(JsonObject properties) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. properties.Select(p => (JsonNode)p.Key)]),
            ["additionalProperties"] = false,
        },
    };

    private static string Schema(JsonObject properties) => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray([.. properties.Select(p => (JsonNode)p.Key)]),
        ["additionalProperties"] = false,
    }.ToJsonString();

    // Step 1: the question read into rows.

    internal sealed record Blank(string Id, string Type, bool Several)
    {
        public override string ToString() => $"{Id} ({(Type.Length > 0 ? Type + ", " : "")}{(Several ? "several" : "one")})";
    }

    /// <summary>A row of the question: who, what, the things it names, when (ISO) and where; each side a name the
    /// question writes or a blank.</summary>
    internal sealed record QuestionRow(int N, string Who, string What, IReadOnlyList<string> Names, string When, string Where)
    {
        public IEnumerable<string> Sides => new[] { Who }.Concat(Names).Append(Where).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal);

        public override string ToString() =>
            $"{N} {Who} | {What}{(Names.Count > 0 ? " | " + string.Join("; ", Names) : "")}{(When.Length > 0 ? $" | when {When}" : "")}{(Where.Length > 0 ? $" | where {Where}" : "")}";
    }

    internal sealed record Reading(IReadOnlyList<string> Names, IReadOnlyList<Blank> Blanks, IReadOnlyList<QuestionRow> Rows)
    {
        public Blank BlankOf(string id) => Blanks.FirstOrDefault(b => b.Id == id) ?? new Blank(id, "", false);
    }

    internal static bool IsBlank(string side) => side.StartsWith('?');

    /// <summary>The reader's reply as rows; null when it holds none. A side that is no blank and not among the names is
    /// added to them, as a name the question writes.</summary>
    internal static Reading? ParseReading(string? reply)
    {
        if (Json(reply, "rows") is not { } root || root["rows"] is not JsonArray rows)
            return null;
        static string S(JsonNode? n) => (n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToString() ?? "").ReplaceLineEndings(" ").Trim();
        static List<string> L(JsonNode? n) => n is JsonArray a ? [.. a.Select(S).Where(s => s.Length > 0)] : S(n) is { Length: > 0 } one ? [one] : [];
        var names = L(root["names"]).Distinct(StringComparer.Ordinal).ToList();
        var blanks = (root["blanks"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(b => new Blank(S(b["id"]), S(b["type"]), b["several"] is JsonValue v && v.TryGetValue<bool>(out var several) && several))
            .Where(b => IsBlank(b.Id)).DistinctBy(b => b.Id).ToList();
        var read = rows.OfType<JsonObject>().Select((r, i) => new QuestionRow(i + 1, S(r["who"]), S(r["what"]), L(r["names"]), S(r["when"]), S(r["where"]))).ToList();
        if (read.Count == 0)
            return null;
        foreach (var side in read.SelectMany(r => r.Sides))
            if (!IsBlank(side) && !names.Contains(side, StringComparer.Ordinal))
                names.Add(side);
        return new Reading(names, blanks, read);
    }

    // Step 2: enter.

    /// <summary>How a name enters: <c>name</c>, the things under its node; <c>words</c>, none, so the things under every
    /// name holding all its words; <c>none</c>, no such name.</summary>
    internal static (string How, List<string> Things) Candidates(NameStructure structure, string name)
    {
        var things = structure.Things(name);
        if (things.Count > 0)
            return ("name", things);
        var words = Words(name).ToHashSet(StringComparer.Ordinal);
        if (words.Count == 0)
            return ("none", []);
        List<string> byWords =
        [
            .. structure.NameKeys.Where(k => words.IsSubsetOf(Words(k))).SelectMany(structure.Things).Distinct(StringComparer.Ordinal).OrderBy(NameStructure.Order),
        ];
        return byWords.Count > 0 ? ("words", byWords) : ("none", []);
    }

    internal static IEnumerable<string> Words(string name) => Word().Matches(name.ToLowerInvariant()).Select(m => m.Value);

    /// <summary>A name entered: its candidates, the thing chosen (null when none) and how.</summary>
    internal sealed record Entry(string Name, string How, IReadOnlyList<string> Candidates, string? Thing, string Why);

    // The look-up count.

    /// <summary>Each thing's look-up count: one up each time it is entered or chosen, kept across questions. It orders a
    /// view's lines and never removes one.</summary>
    internal sealed class LookUps
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public int Of(string thing) => _counts.GetValueOrDefault(thing);

        public void Up(string thing) => _counts[thing] = Of(thing) + 1;

        public IEnumerable<KeyValuePair<string, int>> All => _counts.OrderByDescending(c => c.Value).ThenBy(c => NameStructure.Order(c.Key));
    }

    // Step 3: pick.

    /// <summary>A blank filled: the things or the value, the facts that say so, and the row it was read for. A value read
    /// on a card names that card's thing.</summary>
    internal sealed record Fill(string Blank, IReadOnlyList<string> Things, string Value, IReadOnlyList<string> Facts, string Card, int Row);

    /// <summary>The row to search next: its blank, the thing whose view is shown, how many sides are known, the row's
    /// other known things (fewest facts first), and its date and place.</summary>
    internal sealed record Picked(QuestionRow Row, string Blank, string Anchor, int Known, IReadOnlyList<string> Others, string Date, string Place);

    /// <summary>
    /// The row whose first open blank has the most known sides (a thing entered or a blank filled, and the row's date),
    /// on a tie the one whose known thing has the fewest facts; null when no row is left with a blank and a known thing.
    /// <paramref name="known"/> gives a side's things, empty for a blank filled by a value, null when it is not known.
    /// </summary>
    internal static Picked? Pick(NameStructure structure, IReadOnlyList<QuestionRow> rows, Func<string, IReadOnlyList<string>?> known, IReadOnlySet<int> closed)
    {
        var picks = new List<Picked>();
        foreach (var row in rows.Where(r => !closed.Contains(r.N)))
        {
            var blank = row.Sides.FirstOrDefault(s => IsBlank(s) && known(s) is null);
            if (blank is null)
                continue;
            var sides = row.Sides.Where(s => s != blank && known(s) is not null).ToList();
            var things = sides.SelectMany(s => known(s)!).Distinct(StringComparer.Ordinal).OrderBy(t => FactCount(structure, t)).ThenBy(NameStructure.Order).ToList();
            if (things.Count == 0)
                continue;
            var date = NameStructure.DateKeys(row.When).FirstOrDefault() ?? "";
            var place = row.Where.Length > 0 && known(row.Where) is [var one] && one != things[0] ? one : "";
            picks.Add(new Picked(row, blank, things[0], sides.Count + (date.Length > 0 ? 1 : 0), [.. things.Skip(1).Where(t => t != place)], date, place));
        }
        return picks.OrderByDescending(p => p.Known).ThenBy(p => FactCount(structure, p.Anchor)).ThenBy(p => p.Row.N).FirstOrDefault();
    }

    internal static int FactCount(NameStructure structure, string thing) => structure.BitsOf(thing).Count(b => b.Kind == Bit.Row);

    // Step 4: view.

    /// <summary>What a view is narrowed by: a date (ISO), a place's thing, a second known thing.</summary>
    internal sealed record Narrowing(string Date = "", string Place = "", string Second = "")
    {
        public bool Any => Date.Length > 0 || Place.Length > 0 || Second.Length > 0;

        public override string ToString() => string.Join(", ", new[]
        {
            Date.Length > 0 ? $"date {Date}" : "", Place.Length > 0 ? $"place {Place}" : "", Second.Length > 0 ? $"facts shared with {Second}" : "",
        }.Where(s => s.Length > 0));
    }

    /// <summary>A line of a view: a neighbour (<see cref="Thing"/>) with the thing's facts naming it, or one fact that
    /// names no other thing (group <see cref="FactsGroup"/>). Its group is the neighbour's type, its decade that of the
    /// earliest date of its facts.</summary>
    internal sealed record ViewLine(string Group, string Decade, string? Thing, IReadOnlyList<string> Facts, string Text);

    /// <summary>A thing's view: its card, its facts before and after narrowing, and every line, none cut.</summary>
    internal sealed record View(string Anchor, Narrowing By, string Card, int FactsAll, int FactsKept, IReadOnlyList<ViewLine> Lines, IReadOnlySet<string> Shown)
    {
        public int Neighbours => Lines.Count(l => l.Thing is not null);
    }

    /// <summary>Whether a bit holds on a date: one of its dates is the date, under it or above it in the when tree, or a
    /// range of its dates spans it.</summary>
    internal static bool OnDate(Bit bit, string date)
    {
        static bool Tree(string a, string b) => a == b || a.StartsWith(b + "-", StringComparison.Ordinal) || b.StartsWith(a + "-", StringComparison.Ordinal);
        static int Compare(string a, string b) => string.CompareOrdinal(a[..Math.Min(a.Length, b.Length)], b[..Math.Min(a.Length, b.Length)]);
        foreach (var part in bit.WhenIso.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ends = part.Split('/', StringSplitOptions.TrimEntries).Select(e => NameStructure.DateKeys(e).FirstOrDefault() ?? "").ToList();
            if (ends.Any(e => e.Length > 0 && Tree(e, date)))
                return true;
            if (ends is [{ Length: > 0 } from, { Length: > 0 } to] && !from.StartsWith('-') && Compare(date, from) >= 0 && Compare(date, to) <= 0)
                return true;
        }
        return false;
    }

    /// <summary>The things kept apart from a thing under one of its names.</summary>
    internal static List<string> KeptApart(NameStructure structure, string thing) =>
        [.. structure.Thing(thing).Names.SelectMany(structure.Things).Where(t => t != structure.Resolve(thing)).Distinct(StringComparer.Ordinal).OrderBy(NameStructure.Order)];

    /// <summary>
    /// A thing's card: its names, types, articles, what it is in each, the years its own facts give, its facts; then each
    /// thing kept apart from it under one of its names, with the reasons the settling gave.
    /// </summary>
    internal static string Card(NameStructure structure, string id)
    {
        var thing = structure.Thing(id);
        var years = NameSettling.Of(structure, thing.Id).Years;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{thing.Id} | names: {string.Join("; ", thing.Names)} | type: {string.Join('/', thing.Types)} | articles: {string.Join("; ", thing.Titles)}")
            .Append(years is { } y ? $" | years {(y.From == y.To ? $"{y.From}" : $"{y.From}-{y.To}")}" : "")
            .Append(CultureInfo.InvariantCulture, $" | {FactCount(structure, thing.Id)} facts\n");
        text.Append(CultureInfo.InvariantCulture, $"is: {string.Join("; ", thing.Notes.Select(n => n.ReplaceLineEndings(" ")))}\n");
        foreach (var reason in structure.BitsOf(thing.Id).Where(b => b.Kind == Bit.Reason))
            text.Append(CultureInfo.InvariantCulture, $"kept apart from the others named {reason.Who}: {reason.What}\n");
        foreach (var other in KeptApart(structure, thing.Id))
        {
            var o = structure.Thing(other);
            var why = structure.BitsOf(other).Where(b => b.Kind == Bit.Reason).Select(b => b.What).Distinct(StringComparer.Ordinal);
            text.Append(CultureInfo.InvariantCulture, $"kept apart under the same name: {o.Id} {string.Join("; ", o.Names)} ({string.Join('/', o.Types)}) | {string.Join("; ", o.Titles)} | is: {string.Join("; ", o.Notes.Select(n => n.ReplaceLineEndings(" ")))}")
                .Append(why.Any() ? $" | why: {string.Join(" / ", why)}" : "").Append('\n');
        }
        return text.ToString().TrimEnd('\n');
    }

    internal static string FactLine(Bit bit) => $"{bit.Id}{(bit.When.Length > 0 ? $" [{bit.When}]" : "")} {bit.Who}: {bit.What}".ReplaceLineEndings(" ");

    /// <summary>
    /// A thing's view: its card, then its facts narrowed by <paramref name="by"/> (a fact holding on the date, hanging
    /// from the place, hanging from the second thing), a line per neighbour those facts name and a line per fact naming
    /// no other thing. Facts first, then neighbours: those another known thing also reaches, then those of the wanted
    /// type, then the most looked up and the most named. Nothing is cut.
    /// </summary>
    internal static View Build(NameStructure structure, string anchor, Narrowing by, string wantedType, IReadOnlyCollection<string> known, LookUps lookUps)
    {
        var at = structure.Resolve(anchor);
        var all = structure.BitsOf(at).Where(b => b.Kind == Bit.Row).ToList();
        var kept = all.Where(b => (by.Date.Length == 0 || OnDate(b, by.Date))
            && (by.Place.Length == 0 || structure.Nodes(b).Contains(structure.Resolve(by.Place)))
            && (by.Second.Length == 0 || structure.Nodes(b).Contains(structure.Resolve(by.Second)))).ToList();
        var reached = known.Select(structure.Resolve).Where(k => k != at).SelectMany(structure.Neighbours).ToHashSet(StringComparer.Ordinal);
        var neighbours = kept.SelectMany(b => structure.Nodes(b).Where(n => n != at).Select(n => (Thing: n, Bit: b)))
            .GroupBy(x => x.Thing, StringComparer.Ordinal)
            .Select(g => (Thing: g.Key, Bits: g.Select(x => x.Bit).DistinctBy(b => b.Id).ToList()))
            .OrderByDescending(n => reached.Contains(n.Thing))
            .ThenByDescending(n => wantedType.Length > 0 && structure.Thing(n.Thing).Types.Any(t => t.Contains(wantedType, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(n => lookUps.Of(n.Thing))
            .ThenByDescending(n => FactCount(structure, n.Thing))
            .ThenBy(n => NameStructure.Order(n.Thing)).ToList();
        var lines = new List<ViewLine>();
        foreach (var bit in kept.Where(b => structure.Nodes(b).All(n => n == at)))
            lines.Add(new ViewLine(FactsGroup, Decade([bit]), null, [bit.Id], FactLine(bit)));
        foreach (var (thing, bits) in neighbours)
        {
            var t = structure.Thing(thing);
            var more = bits.Count > LineFacts ? $" / and {bits.Count - LineFacts} more: open {thing}" : "";
            lines.Add(new ViewLine(t.Types[0], Decade(bits), thing, [.. bits.Select(b => b.Id)],
                $"{thing} {t.Names[0]} ({string.Join('/', t.Types)}) · {bits.Count} fact{(bits.Count == 1 ? "" : "s")}: {string.Join(" / ", bits.Take(LineFacts).Select(FactLine))}{more}"));
        }
        var shown = lines.Where(l => l.Thing is not null).Select(l => l.Thing!).Concat(KeptApart(structure, at)).Append(at).ToHashSet(StringComparer.Ordinal);
        return new View(at, by, Card(structure, at), all.Count, kept.Count, lines, shown);
    }

    private static string Decade(IEnumerable<Bit> bits) =>
        NameStructure.Years(bits.SelectMany(b => b.Dates).Where(d => !d.StartsWith('-'))) is { } y ? $"{y.From / 10 * 10}s" : Undated;

    /// <summary>A group of an index as it is opened: a type, or a type and a decade.</summary>
    internal static string GroupKey(ViewLine line, bool byDecade) => byDecade ? $"{line.Group} | {line.Decade}" : line.Group;

    /// <summary>
    /// The view as the model reads it. Its lines, or past <see cref="ViewLines"/> an index by group (type) with each
    /// group's count and first names; a group opened shows its lines, or past the limit an index by decade; a decade
    /// opened shows its lines whatever their number. A neighbour opened (<paramref name="open"/> a thing id) shows every
    /// fact it shares with the thing, and its card.
    /// </summary>
    internal static string Render(NameStructure structure, View view, string? open = null)
    {
        var text = new StringBuilder();
        var thing = structure.Thing(view.Anchor);
        text.Append(CultureInfo.InvariantCulture, $"View of {view.Anchor} {thing.Names[0]}")
            .Append(view.By.Any ? $", narrowed by {Named(structure, view.By)}: {view.FactsAll} facts, {view.FactsKept} kept" : $": {view.FactsAll} facts")
            .Append(CultureInfo.InvariantCulture, $", {view.Neighbours} neighbours, {view.Lines.Count} lines\n\nCard:\n{view.Card}\n\n");
        if (open is not null && view.Lines.FirstOrDefault(l => l.Thing == open) is { } neighbour)
        {
            text.Append(CultureInfo.InvariantCulture, $"Opened {open}: the {neighbour.Facts.Count} facts it shares with {view.Anchor}\n");
            foreach (var bit in neighbour.Facts)
                text.Append(FactLine(structure.Find(bit))).Append('\n');
            text.Append(CultureInfo.InvariantCulture, $"\nIts card:\n{Card(structure, open)}\n\n");
            return Index(text, structure, view.Lines, false, "The view").ToString().TrimEnd('\n');
        }
        // Not opened: an index by type; a type opened: by decade; a decade opened: no index.
        (IReadOnlyList<ViewLine> Lines, bool? ByDecade, string Title) part = open is null
            ? (view.Lines, false, "Lines")
            : view.Lines.Any(l => l.Group == open)
                ? ([.. view.Lines.Where(l => l.Group == open)], true, $"Group {open}")
                : ([.. view.Lines.Where(l => GroupKey(l, true) == open)], null, $"Group {open}");
        var (lines, byDecade, title) = part;
        Index(text, structure, lines, byDecade ?? false, title, whole: byDecade is null);
        // A group opened is followed by the view's other groups, so another can be opened next.
        if (open is not null && view.Lines.Count > ViewLines)
            Index(text.Append('\n'), structure, [.. view.Lines.Where(l => l.Group != lines[0].Group)], false, "Its other groups", whole: false, index: true);
        return text.ToString().TrimEnd('\n');
    }

    /// <summary>Lines, each in full when there are at most <see cref="ViewLines"/> (or <paramref name="whole"/>), else
    /// (or <paramref name="index"/>) an index of their groups by type or by decade, each with its count and first names.</summary>
    private static StringBuilder Index(StringBuilder text, NameStructure structure, IReadOnlyList<ViewLine> lines, bool byDecade, string title, bool whole = false, bool index = false)
    {
        if (lines.Count == 0)
            return text;
        if (!index && (lines.Count <= ViewLines || whole))
        {
            text.Append(CultureInfo.InvariantCulture, $"{title} ({lines.Count}):\n");
            foreach (var line in lines)
                text.Append(line.Text).Append('\n');
            return text;
        }
        text.Append(CultureInfo.InvariantCulture, $"{title}: {lines.Count} lines{(lines.Count > ViewLines ? $", more than {ViewLines}" : "")}, shown as an index by {(byDecade ? "decade" : "type")}: open one group, its name as written between the quotes.\n");
        foreach (var group in lines.GroupBy(l => GroupKey(l, byDecade)))
            text.Append(CultureInfo.InvariantCulture, $"open \"{group.Key}\" ({group.Count()}): {string.Join("; ", group.Take(5).Select(l => l.Thing is { } t ? structure.Thing(t).Names[0] : l.Text.Length > 60 ? l.Text[..60] + "..." : l.Text))}{(group.Count() > 5 ? "; ..." : "")}\n");
        return text;
    }

    /// <summary>Whether <paramref name="open"/> is a group or a neighbour the view can open.</summary>
    internal static bool Opens(View view, string open) =>
        view.Lines.Any(l => l.Thing == open || l.Group == open || GroupKey(l, true) == open);

    private static string Named(NameStructure structure, Narrowing by) => new Narrowing(by.Date,
        by.Place.Length > 0 ? $"{by.Place} {structure.Thing(by.Place).Names[0]}" : "",
        by.Second.Length > 0 ? $"{by.Second} {structure.Thing(by.Second).Names[0]}" : "").ToString();

    // Step 6: the next way in.

    /// <summary>A way into a row: the thing whose view is shown and what narrows it.</summary>
    internal sealed record Way(string Kind, string Anchor, Narrowing By);

    /// <summary>
    /// The ways into a row, in order: the anchor's view as narrowed; the things kept apart under its names, the most
    /// looked up and most named first; the same view without its date, place or second thing; the row from each of its
    /// other known things, with the row's date and place, then without. Each way once.
    /// </summary>
    internal static List<Way> Ways(NameStructure structure, Picked pick, LookUps lookUps)
    {
        var by = new Narrowing(pick.Date, pick.Place, pick.Others.FirstOrDefault() ?? "");
        var ways = new List<Way> { new("first", pick.Anchor, by) };
        ways.AddRange(KeptApart(structure, pick.Anchor).OrderByDescending(lookUps.Of).ThenByDescending(t => FactCount(structure, t)).ThenBy(NameStructure.Order)
            .Select(t => new Way("same name, kept apart", t, by)));
        if (by.Any)
            ways.Add(new("without date, place or second thing", pick.Anchor, new Narrowing()));
        foreach (var other in pick.Others)
            ways.AddRange([new("other side", other, new Narrowing(pick.Date, pick.Place)), new("other side, without date or place", other, new Narrowing())]);
        return [.. ways.DistinctBy(w => (w.Anchor, w.By))];
    }

    // The model calls.

    /// <summary>A call made or served from the cache: its kind, message, reply, tokens and cost.</summary>
    internal sealed record Call(string Kind, string Message, string Reply, int? InputTokens, int? OutputTokens, decimal Cost, bool Made);

    /// <summary>The model behind its cache, and what is left to spend: a call the cache does not hold is estimated first,
    /// and above what is left none is made.</summary>
    internal sealed class Caller(MusiqueNotes.NoteCache model, decimal left)
    {
        public decimal Left { get; private set; } = left;

        public List<Call> Calls { get; } = [];

        public async Task<Call> AskAsync(string kind, AgentRequest request, int output, CancellationToken ct)
        {
            if (!model.Holds(request) && Frames.Estimate(request, output) is var estimate && estimate > Left)
                throw new SpendingLimitExceededException($"a {kind} call is estimated at ${estimate:0.0000}, over the ${Left:0.0000} left: not made");
            var response = await model.GenerateAsync(request, ct);
            var made = response.Usage?.InputTokens > 0;
            var stored = made ? null : model.Stored(request);
            var call = new Call(kind, request.Messages[0].Content ?? "", response.Text ?? "",
                made ? response.Usage!.InputTokens : (int?)stored?["input_tokens"], made ? response.Usage!.OutputTokens : (int?)stored?["output_tokens"],
                response.Usage?.Cost ?? 0, made);
            if (made)
                Left -= call.Cost;
            Calls.Add(call);
            return call;
        }
    }

    private static AgentRequest Request(string system, string message, string name, string schema) => new()
    {
        SystemPrompt = system,
        Messages = [AgentMessage.User(message)],
        ResponseFormat = new AgentResponseFormat(name, schema),
    };

    /// <summary>
    /// The object of a reply that holds <paramref name="field"/>: each JSON object written at the top level of the reply
    /// in turn, or the answer written inside the schema's own shape (<c>properties</c>); a schema written back holds no
    /// answer. Null when none does.
    /// </summary>
    internal static JsonObject? Json(string? reply, string field)
    {
        static bool Answers(JsonNode? node) => node is not null && !(node is JsonObject o && o["type"] is not null);
        foreach (var part in Objects(reply ?? ""))
        {
            JsonObject? root;
            try
            {
                root = JsonNode.Parse(part) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (Answers(root?[field]))
                return root;
            if (root?["properties"] is JsonObject inner && Answers(inner[field]))
                return inner;
        }
        return null;
    }

    /// <summary>The spans of a text that are JSON objects at its top level: braces balanced outside strings.</summary>
    private static IEnumerable<string> Objects(string text)
    {
        var (depth, start, quoted, escaped) = (0, -1, false, false);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                (escaped, quoted) = escaped ? (false, true) : c == '\\' ? (true, true) : (false, c != '"');
                continue;
            }
            if (c == '"' && depth > 0)
                quoted = true;
            else if (c == '{' && depth++ == 0)
                start = i;
            else if (c == '}' && depth > 0 && --depth == 0)
                yield return text[start..(i + 1)];
        }
    }

    private static string Field(JsonNode? root, string name) =>
        (root?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : root?[name]?.ToString() ?? "").ReplaceLineEndings(" ").Trim();

    private static List<string> Items(JsonNode? root, string name) =>
        root?[name] is JsonArray a ? [.. a.Select(x => x?.ToString().Trim() ?? "").Where(x => x.Length > 0)] : Field(root, name) is { Length: > 0 } one ? [one] : [];

    /// <summary>A reply to a view: fill, open or not_here; a reply that is none of them is read as not_here.</summary>
    internal sealed record ViewReply(string Action, IReadOnlyList<string> Things, string Value, IReadOnlyList<string> Facts, string Open, string Why);

    internal static ViewReply ParseView(string? reply)
    {
        var root = Json(reply, "action");
        var action = Field(root, "action").ToLowerInvariant();
        return new ViewReply(action is "fill" or "open" ? action : "not_here", Items(root, "things"), Field(root, "value"), Items(root, "facts"), Field(root, "open"), Field(root, "why"));
    }

    // The loop.

    /// <summary>A branch of the search: the blanks it has filled, the rows it closed (filled or not) and why each was not.</summary>
    internal sealed class Branch(int id, string from)
    {
        public int Id { get; } = id;

        public string From { get; } = from;

        public Dictionary<string, Fill> Fills { get; init; } = new(StringComparer.Ordinal);

        public HashSet<int> Closed { get; init; } = [];

        public Dictionary<int, string> NotFilled { get; init; } = [];

        public Branch Fork(int id, string blank, string thing) => new(id, $"{blank} = {thing}")
        {
            Fills = new(Fills.Select(f => f.Key == blank ? KeyValuePair.Create(f.Key, f.Value with { Things = [thing] }) : f), StringComparer.Ordinal),
            Closed = [.. Closed],
            NotFilled = new(NotFilled),
        };
    }

    /// <summary>A question searched: its reading (the second when it was read again), the first reading and what failed
    /// on it when it was read again, entries, branches, the calls and the record as text.</summary>
    internal sealed record Searched(Reading? Reading, Reading? FirstReading, IReadOnlyList<string> Failed, IReadOnlyList<Entry> Entries, IReadOnlyList<Branch> Branches,
        IReadOnlyList<string> NotFollowed, string Answer, IReadOnlyList<Call> Calls, int LargestViewLines, int LargestViewTokens, IReadOnlyList<string> FactsUsed,
        string? Stopped, string Record);

    /// <summary>
    /// What the reading leaves the search no way to do, before any view: each row with no blank of its own (none, or
    /// only blanks a row the search reaches before it finds), so nothing to fill on it; each name that entered nothing.
    /// </summary>
    internal static List<string> ReadingFailed(Reading reading, IReadOnlyList<Entry> entries)
    {
        var failed = new List<string>();
        var earlier = new HashSet<string>(StringComparer.Ordinal);
        // The rows in the order the search can reach them: each time, the first row left with a name or a blank already
        // found among its sides; the rows it never reaches follow as written.
        var order = new List<QuestionRow>();
        var left = reading.Rows.ToList();
        var reached = new HashSet<string>(StringComparer.Ordinal);
        while (left.FirstOrDefault(r => r.Sides.Any(s => !IsBlank(s) || reached.Contains(s))) is { } next)
        {
            order.Add(next);
            left.Remove(next);
            reached.UnionWith(next.Sides.Where(IsBlank));
        }
        order.AddRange(left);
        foreach (var row in order)
        {
            var blanks = row.Sides.Where(IsBlank).ToList();
            if (blanks.All(earlier.Contains))
                failed.Add(blanks.Count == 0
                    ? $"row {row} has no blank: the search has nothing to fill on it"
                    : $"row {row} has no blank of its own: {string.Join(", ", blanks)} {(blanks.Count == 1 ? "is" : "are")} found by an earlier row, so the search has nothing to fill on it");
            earlier.UnionWith(blanks);
        }
        foreach (var entry in entries.Where(e => e.Thing is null))
            failed.Add(entry.How == "none"
                ? $"the name \"{entry.Name}\" enters nothing: no name in the notes is it or holds all its words"
                : $"the name \"{entry.Name}\" enters nothing: of the {entry.Candidates.Count} things {(entry.How == "name" ? "under it" : "under names holding all its words")}, none is the thing the question names");
        return failed;
    }

    /// <summary>What the search could not do: each row with a blank that no branch filled, tried by every way in, or
    /// never searched, with no known thing to start from.</summary>
    internal static List<string> SearchFailed(Reading reading, IReadOnlyList<Branch> branches)
    {
        var failed = new List<string>();
        foreach (var row in reading.Rows)
        {
            var blanks = row.Sides.Where(IsBlank).ToList();
            if (blanks.Count == 0 || branches.Any(b => blanks.All(b.Fills.ContainsKey)))
                continue;
            failed.Add(branches.Select(b => b.NotFilled.GetValueOrDefault(row.N)).FirstOrDefault(n => n is not null)
                ?? $"row {row}: not searched, no known thing to start from");
        }
        return failed;
    }

    /// <summary>The second reading's message: the question, the rows it was read into and what failed on them.</summary>
    internal static string ReadAgainMessage(string question, Reading reading, IReadOnlyList<string> failed) =>
        $"""
        Question: {question}

        It was read into these rows, and a search of the notes could not go through them:
        {string.Join('\n', reading.Rows)}
        blanks: {string.Join("; ", reading.Blanks)}

        What failed:
        {string.Join('\n', failed.Select(f => "- " + f))}

        Read the question again into rows the search can go through: every step towards the answer a row with a blank of its own, every name as a note would write it.
        """;

    /// <summary>A view's message asked once more after a fill whose things are no ids of the view: the same message, and
    /// what was written.</summary>
    internal static string NoIdsMessage(string message, IReadOnlyList<string> written) =>
        $"""
        {message}

        Your fill gave {string.Join(", ", written.Select(w => $"\"{w}\""))}: none of them is the id of a thing of this view. A fill gives things by their ids, as the view's lines and card begin with them, or a value; when the view shows no line for a thing, open the group that holds it.
        """;

    /// <summary>
    /// Searches one question: read it (step 1), enter its names (2), then, branch by branch, pick a row (3), show its
    /// view (4), read it (5) and try the next ways in (6) until no row is left; then answer from the facts used (7).
    /// When the rows hold a row with no blank of its own or a name that enters nothing (before any view), or a row that
    /// no branch filled (after the loop), the question is read once more with the rows and what failed, and searched
    /// again from the new rows. Paragraph texts are looked up by id for the answer. A call over what is left to spend
    /// stops the question.
    /// </summary>
    public static async Task<Searched> SearchAsync(NameStructure structure, string question, Caller caller, LookUps lookUps,
        IReadOnlyDictionary<string, string> paragraphs, CancellationToken ct)
    {
        var log = new StringBuilder();
        var entries = new List<Entry>();
        var branches = new List<Branch>();
        var notFollowed = new List<string>();
        var (largestLines, largestTokens) = (0, 0);
        var first = caller.Calls.Count;
        Reading? reading = null;
        Reading? firstReading = null;
        List<string> failed = [];
        string answer = "";
        string? stopped = null;
        log.Append(CultureInfo.InvariantCulture, $"question: {question}\n");
        try
        {
            // Step 1.
            var read = await caller.AskAsync("read question", Request(ReadPrompt, $"Question: {question}", "rows", ReadSchema), 400, ct);
            reading = ParseReading(read.Reply);
            log.Append("\n== 1 read\n").Append(read.Reply.Trim()).Append('\n');
            if (reading is null)
            {
                // A question not read is answered by nothing; only a call over what is left stops the run.
                log.Append("not read: no rows\n");
                return Done(null);
            }
            await EnterAsync(reading);
            var lost = ReadingFailed(reading, entries);
            if (lost.Count == 0)
            {
                await LoopAsync(reading);
                lost = SearchFailed(reading, branches);
            }
            if (lost.Count > 0)
            {
                // Once, not a loop: the second reading is searched whatever fails on it.
                var again = await caller.AskAsync("read again", Request(ReadPrompt, ReadAgainMessage(question, reading, lost), "rows", ReadSchema), 400, ct);
                var second = ParseReading(again.Reply);
                log.Append("\n== read again, on what failed:\n").Append(string.Join('\n', lost.Select(f => "  " + f))).Append('\n')
                    .Append(again.Reply.Trim()).Append('\n');
                (firstReading, failed) = (reading, lost);
                if (second is null)
                {
                    log.Append("not read: no rows; the first reading is searched as it was read\n");
                    if (branches.Count == 0)
                        await LoopAsync(reading);
                }
                else
                {
                    reading = second;
                    entries.Clear();
                    branches.Clear();
                    notFollowed.Clear();
                    await EnterAsync(reading);
                    await LoopAsync(reading);
                    if (ReadingFailed(reading, entries).Concat(SearchFailed(reading, branches)).ToList() is { Count: > 0 } still)
                        log.Append("\nstill failed after the second reading:\n").Append(string.Join('\n', still.Select(f => "  " + f))).Append('\n');
                }
            }

            // Step 7.
            var (message, used) = AnswerMessage(structure, question, reading, branches, paragraphs);
            var final = await caller.AskAsync("answer", Request(AnswerPrompt, message, "answer", AnswerSchema), 200, ct);
            var parsed = Json(final.Reply, "answer");
            answer = Field(parsed, "answer") is { Length: > 0 } a ? a : final.Reply.Trim();
            log.Append("\n== 7 answer\n").Append(message).Append("\n\nreply: ").Append(final.Reply.Trim()).Append('\n');
            return Done(null, used);
        }
        catch (SpendingLimitExceededException e)
        {
            log.Append("\nstopped: ").Append(e.Message).Append('\n');
            return Done(e.Message);
        }

        Searched Done(string? why, IReadOnlyList<string>? used = null)
        {
            stopped ??= why;
            var calls = caller.Calls.Skip(first).ToList();
            log.Append(CultureInfo.InvariantCulture, $"\ncalls: {calls.Count} ({string.Join(", ", calls.GroupBy(c => c.Kind).Select(g => $"{g.Count()} {g.Key}"))}), tokens in {calls.Sum(c => c.InputTokens ?? 0)}, out {calls.Sum(c => c.OutputTokens ?? 0)}, cost ${calls.Sum(c => c.Cost):0.0000}\n");
            return new Searched(reading, firstReading, failed, entries, branches, notFollowed, answer, calls, largestLines, largestTokens, used ?? [], stopped, log.ToString());
        }

        async Task EnterAsync(Reading asRead)
        {
            log.Append("rows:\n");
            foreach (var row in asRead.Rows)
                log.Append("  ").Append(row).Append('\n');
            log.Append("blanks: ").Append(string.Join("; ", asRead.Blanks)).Append('\n');

            // Step 2.
            log.Append("\n== 2 enter\n");
            var rowsText = string.Join('\n', asRead.Rows);
            foreach (var name in asRead.Names)
            {
                var (how, candidates) = Candidates(structure, name);
                string? chosen = how == "name" && candidates.Count == 1 ? candidates[0] : null;
                var why = "";
                if (how != "none" && chosen is null)
                {
                    var lines = candidates.Select(t => NameSettling.Line(structure, NameSettling.Of(structure, t, candidates), [], [])).ToList();
                    var call = await caller.AskAsync("settle entry", Request(EntryPrompt,
                        $"Question: {question}\nIts rows:\n{rowsText}\nName: {name}\nThings {(how == "name" ? "under the name" : "under names holding all its words")}:\n{string.Join('\n', lines)}",
                        "entry", EntrySchema), 80, ct);
                    var reply = Json(call.Reply, "id");
                    var id = Field(reply, "id");
                    chosen = candidates.Contains(id, StringComparer.Ordinal) ? id : null;
                    why = Field(reply, "why");
                    log.Append(CultureInfo.InvariantCulture, $"{name} -> {how}, {candidates.Count} things:\n{string.Join('\n', lines.Select(l => "  " + l))}\n  chosen: {id}{(chosen is null && id.Length > 0 ? " (not a candidate: none)" : "")} | {why}\n");
                }
                else
                    log.Append(CultureInfo.InvariantCulture, $"{name} -> {how}{(chosen is null ? "" : $": {Named(structure, chosen)}, {FactCount(structure, chosen)} facts")}\n");
                if (chosen is not null)
                    lookUps.Up(chosen);
                entries.Add(new Entry(name, how, candidates, chosen, why));
            }
            foreach (var row in asRead.Rows.Where(r => NameStructure.DateKeys(r.When).Count > 0))
                log.Append(CultureInfo.InvariantCulture, $"date {row.When} (row {row.N}) -> the when tree: {structure.On(NameStructure.DateKeys(row.When)[0]).Count} facts under it\n");
        }

        async Task LoopAsync(Reading asRead)
        {
            var entered = entries.Where(e => e.Thing is not null).ToDictionary(e => e.Name, e => e.Thing!, StringComparer.Ordinal);
            var queue = new List<Branch> { new(1, "") };
            var made = 1;
            while (queue.Count > 0)
            {
                var branch = queue[0];
                queue.RemoveAt(0);
                branches.Add(branch);
                log.Append(CultureInfo.InvariantCulture, $"\n== branch {branch.Id}{(branch.From.Length > 0 ? $" ({branch.From})" : "")}\n");
                IReadOnlyList<string>? Known(string side) => IsBlank(side)
                    ? branch.Fills.TryGetValue(side, out var fill) ? fill.Things : null
                    : entered.TryGetValue(side, out var thing) ? [thing] : null;
                while (Pick(structure, asRead.Rows, Known, branch.Closed) is { } pick)
                {
                    // A known blank of several things: a branch per thing, this one going on with the first.
                    if (pick.Row.Sides.FirstOrDefault(s => IsBlank(s) && branch.Fills.TryGetValue(s, out var f) && f.Things.Count > 1) is { } several)
                    {
                        var things = branch.Fills[several].Things;
                        var forks = new List<Branch>();
                        foreach (var thing in things.Skip(1))
                            if (made < MaxBranches)
                                forks.Add(branch.Fork(++made, several, thing));
                            else
                                notFollowed.Add($"branch {branch.Id}: {several} = {Named(structure, thing)}, past {MaxBranches} branches");
                        queue.InsertRange(0, forks);
                        branch.Fills[several] = branch.Fills[several] with { Things = [things[0]] };
                        log.Append(CultureInfo.InvariantCulture, $"{several} holds {things.Count} things: this branch goes on with {Named(structure, things[0])}, branches {string.Join(", ", forks.Select(f => $"{f.Id} ({f.From})"))}\n");
                        continue;
                    }
                    var blank = asRead.BlankOf(pick.Blank);
                    log.Append(CultureInfo.InvariantCulture, $"\n-- 3 pick: row {pick.Row} ({pick.Known} known sides), blank {blank}, view of {Named(structure, pick.Anchor)} ({FactCount(structure, pick.Anchor)} facts)\n");
                    var known = branch.Fills.Values.SelectMany(f => f.Things).Concat(entered.Values).ToHashSet(StringComparer.Ordinal);
                    var viewed = new List<string>();
                    var filled = await FillAsync(pick, blank);
                    if (filled is null)
                    {
                        branch.Closed.Add(pick.Row.N);
                        branch.NotFilled[pick.Row.N] = $"row {pick.Row}: no way in filled {blank.Id}"
                            + (viewed.Count > 0 ? $", from the views of {string.Join("; ", viewed.Distinct(StringComparer.Ordinal))}" : ", no view kept a fact");
                        log.Append(CultureInfo.InvariantCulture, $"-- row {pick.Row.N} not filled: no way in is left\n");
                        continue;
                    }
                    branch.Fills[blank.Id] = filled;
                    // A row with another blank still open stays open, to be picked again for it.
                    if (!pick.Row.Sides.Any(s => IsBlank(s) && !branch.Fills.ContainsKey(s)))
                        branch.Closed.Add(pick.Row.N);
                    foreach (var thing in filled.Things)
                        lookUps.Up(thing);
                    log.Append(CultureInfo.InvariantCulture, $"-- {blank.Id} = {string.Join("; ", filled.Things.Select(t => Named(structure, t)))}{(filled.Value.Length > 0 ? $" value \"{filled.Value}\"" : "")} by {(filled.Facts.Count > 0 ? string.Join(", ", filled.Facts) : $"the card of {filled.Card}")}\n");

                    async Task<Fill?> FillAsync(Picked pick, Blank blank)
                    {
                        foreach (var way in Ways(structure, pick, lookUps))
                        {
                            var view = Build(structure, way.Anchor, way.By, blank.Type, known, lookUps);
                            if (way.By.Any && view.FactsKept == 0)
                            {
                                log.Append(CultureInfo.InvariantCulture, $"-- 4 view, {way.Kind}: {Named(structure, way.Anchor)} narrowed by {Named(structure, way.By)}: {view.FactsAll} facts, none kept: not shown\n");
                                continue;
                            }
                            viewed.Add(Named(structure, way.Anchor));
                            string? open = null;
                            var opened = new HashSet<string>(StringComparer.Ordinal);
                            for (var reads = 0; reads < ReadsPerWay; reads++)
                            {
                                var shown = Render(structure, view, open);
                                (largestLines, largestTokens) = (Math.Max(largestLines, shown.Count(c => c == '\n') + 1), Math.Max(largestTokens, shown.Length / 4));
                                log.Append(CultureInfo.InvariantCulture, $"-- 4 view, {way.Kind}{(open is null ? "" : $", opened {open}")}:\n{shown}\n");
                                var message = $"Question: {question}\nIts rows:\n{string.Join('\n', asRead.Rows.Select(r => Filled(r, branch)))}\nFill {blank} of row {Filled(pick.Row, branch)}\n\n{shown}";
                                var call = await caller.AskAsync("read view", Request(ViewPrompt, message, "view", ViewSchema), 150, ct);
                                var reply = ParseView(call.Reply);
                                log.Append("-- 5 read: ").Append(call.Reply.Trim().ReplaceLineEndings(" ")).Append('\n');
                                var things = reply.Things.Select(t => t.Trim()).Where(view.Shown.Contains).Distinct(StringComparer.Ordinal).ToList();
                                if (reply.Action == "fill" && things.Count == 0 && reply.Value.Length == 0 && reply.Things.Count > 0)
                                {
                                    // Things written that are no ids of the view (names, most often): asked once more, told so.
                                    log.Append("   a fill with things that are no ids of the view: asked once more\n");
                                    call = await caller.AskAsync("read view again", Request(ViewPrompt, NoIdsMessage(message, reply.Things), "view", ViewSchema), 150, ct);
                                    reply = ParseView(call.Reply);
                                    log.Append("-- 5 read again: ").Append(call.Reply.Trim().ReplaceLineEndings(" ")).Append('\n');
                                    things = [.. reply.Things.Select(t => t.Trim()).Where(view.Shown.Contains).Distinct(StringComparer.Ordinal)];
                                }
                                if (reply.Action == "fill")
                                {
                                    if (things.Count == 0 && reply.Value.Length == 0)
                                    {
                                        log.Append("   a fill with no thing of the view and no value: read as not here\n");
                                        break;
                                    }
                                    var facts = reply.Facts.Where(f => view.Lines.Any(l => l.Facts.Contains(f))).ToList();
                                    if (facts.Count == 0)
                                        facts = [.. view.Lines.Where(l => l.Thing is not null && things.Contains(l.Thing)).SelectMany(l => l.Facts).Distinct(StringComparer.Ordinal)];
                                    return new Fill(blank.Id, things, reply.Value, facts, facts.Count == 0 ? view.Anchor : "", pick.Row.N);
                                }
                                if (reply.Action == "open" && Opens(view, reply.Open) && opened.Add(reply.Open))
                                {
                                    open = reply.Open;
                                    continue;
                                }
                                if (reply.Action == "open")
                                    log.Append(CultureInfo.InvariantCulture, $"   \"{reply.Open}\" is no group or neighbour left to open: read as not here\n");
                                break;
                            }
                        }
                        return null;
                    }
                }
            }
        }
    }

    private static string Named(NameStructure structure, string thing) => $"{thing} {structure.Thing(thing).Names[0]}";

    /// <summary>A row with each filled blank written beside it.</summary>
    private static string Filled(QuestionRow row, Branch branch) => row + string.Concat(row.Sides.Where(s => IsBlank(s) && branch.Fills.ContainsKey(s))
        .Select(s => $" [{s} = {string.Join("; ", branch.Fills[s].Things.Concat(branch.Fills[s].Value.Length > 0 ? [branch.Fills[s].Value] : []))}]"));

    /// <summary>
    /// The answer's message: the question and its rows; per branch, each blank as filled and each row not filled; the
    /// facts used, each with its article, who, what, when and quote, and their paragraphs, each once; the cards a value
    /// was read on. Returns the facts used too.
    /// </summary>
    internal static (string Message, List<string> Facts) AnswerMessage(NameStructure structure, string question, Reading reading, IReadOnlyList<Branch> branches,
        IReadOnlyDictionary<string, string> paragraphs)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Question: {question}\nIts rows:\n{string.Join('\n', reading.Rows)}\n");
        foreach (var branch in branches)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nBranch {branch.Id}{(branch.From.Length > 0 ? $" ({branch.From})" : "")}:\n");
            foreach (var fill in branch.Fills.Values.OrderBy(f => f.Row))
                text.Append(CultureInfo.InvariantCulture, $"row {fill.Row}: {fill.Blank} = {string.Join("; ", fill.Things.Select(t => $"{t} {structure.Thing(t).Names[0]}").Concat(fill.Value.Length > 0 ? [fill.Value] : []))}, by {(fill.Facts.Count > 0 ? string.Join(", ", fill.Facts) : $"the card of {fill.Card}")}\n");
            foreach (var (_, why) in branch.NotFilled.OrderBy(n => n.Key))
                text.Append("not filled: ").Append(why).Append('\n');
            foreach (var row in reading.Rows.Where(r => !branch.Closed.Contains(r.N) && r.Sides.Any(s => IsBlank(s) && !branch.Fills.ContainsKey(s))))
                text.Append(CultureInfo.InvariantCulture, $"not searched: row {row}: no known thing to start from\n");
        }
        var facts = branches.SelectMany(b => b.Fills.Values).SelectMany(f => f.Facts).Distinct(StringComparer.Ordinal).OrderBy(NameStructure.Order).ToList();
        text.Append("\nFacts used:\n");
        foreach (var bit in facts.Select(structure.Find))
            text.Append($"{bit.Id} | {bit.Title} | {bit.Who}: {bit.What}{(bit.When.Length > 0 ? $" | when {bit.When}" : "")}{(bit.Where.Length > 0 ? $" | where {bit.Where}" : "")} | quote: {bit.Quote} | paragraph {bit.Paragraph}".ReplaceLineEndings(" ")).Append('\n');
        var cards = branches.SelectMany(b => b.Fills.Values).Select(f => f.Card).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (cards.Count > 0)
            text.Append("\nCards read:\n").Append(string.Join("\n", cards.Select(c => Card(structure, c)))).Append('\n');
        text.Append("\nParagraphs:\n");
        foreach (var paragraph in facts.Select(f => structure.Find(f).Paragraph).Distinct(StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"[{paragraph}]\n{paragraphs.GetValueOrDefault(paragraph, "")}\n\n");
        return (text.ToString().TrimEnd('\n'), facts);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex Word();
}
