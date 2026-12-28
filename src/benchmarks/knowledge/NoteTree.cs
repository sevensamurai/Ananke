using System.Globalization;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>A paragraph's rows under a who: the paragraph, its title and the rows, in the order noted.</summary>
internal sealed record TreeBranch(string Paragraph, string Title, IReadOnlyList<string> Rows);

/// <summary>A row as the tree holds it: the who it is about and the whos it names by id, after merges, its own left out.</summary>
internal sealed record TreeRow(string Id, string Who, IReadOnlyList<string> Names);

/// <summary>A who in the tree: its names and type, its own rows and the rows naming it, each by paragraph.</summary>
internal sealed class TreeWho
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    /// <summary>Its other names, in order.</summary>
    public List<string> Names { get; init; } = [];

    /// <summary>Its own rows, a branch a paragraph, in the order the paragraphs were first noted.</summary>
    public List<TreeBranch> About { get; } = [];

    /// <summary>The rows of other whos naming it by id, a branch a paragraph.</summary>
    public List<TreeBranch> NamedIn { get; } = [];

    public int RowCount => About.Sum(b => b.Rows.Count) + NamedIn.Sum(b => b.Rows.Count);
}

/// <summary>
/// The rows of a linked reading as a tree, built with no model call: per who after merges, its own rows and the rows
/// naming it, each grouped by its paragraph (a row stays a pointer to its paragraph, and a who's rows of one paragraph
/// stay together), and per row the whos it names, so a row leads on to their trees. Only kept rows are in it. Written
/// beside the notes text as <see cref="FileName"/>, blocks of <c>field: value</c> lines a person reads, and read back
/// from it alone.
/// </summary>
internal sealed class NoteTree
{
    public const string FileName = "tree.txt";

    private readonly Dictionary<string, TreeWho> _whos;
    private readonly Dictionary<string, TreeRow> _rows;
    private readonly Dictionary<string, List<string>> _byName = new(StringComparer.Ordinal);

    private NoteTree(Dictionary<string, TreeWho> whos, Dictionary<string, TreeRow> rows)
    {
        (_whos, _rows) = (whos, rows);
        foreach (var who in whos.Values.OrderBy(w => Order(w.Id)))
            foreach (var name in who.Names.Prepend(who.Name).Where(BenchNotes.Proper).Select(Notepad.Normal).Distinct(StringComparer.Ordinal))
                (_byName.TryGetValue(name, out var ids) ? ids : _byName[name] = []).Add(who.Id);
    }

    /// <summary>The whos, in id order.</summary>
    public IEnumerable<TreeWho> Whos => _whos.Values.OrderBy(w => Order(w.Id));

    public IReadOnlyDictionary<string, TreeRow> Rows => _rows;

    public TreeWho? Who(string id) => _whos.GetValueOrDefault(id);

    /// <summary>
    /// The whos one of whose names is <paramref name="name"/>, normalized and whole, the most rows first. A name is
    /// matched only when written as a name (<see cref="BenchNotes.Proper"/>), on both sides, so an other name such as
    /// <c>the city</c> finds nothing.
    /// </summary>
    public List<TreeWho> Named(string name) => !BenchNotes.Proper(name) ? [] :
        [.. (_byName.GetValueOrDefault(Notepad.Normal(name)) ?? []).Select(id => _whos[id]).OrderByDescending(w => w.RowCount).ThenBy(w => Order(w.Id))];

    private static int Order(string id) => int.Parse(id.AsSpan(1), CultureInfo.InvariantCulture);

    public static NoteTree Build(Notepad notepad)
    {
        var whos = new Dictionary<string, TreeWho>(StringComparer.Ordinal);
        var rows = new Dictionary<string, TreeRow>(StringComparer.Ordinal);
        TreeWho Of(string id)
        {
            if (whos.TryGetValue(id, out var who))
                return who;
            var noted = notepad.Who(id);
            return whos[id] = new TreeWho { Id = id, Name = noted.Name, Type = noted.Type, Names = [.. noted.Names.Where(n => n != noted.Name).Order(StringComparer.Ordinal)] };
        }
        static void Branch(List<TreeBranch> branches, NoteRow row)
        {
            var at = branches.FindIndex(b => b.Paragraph == row.Paragraph);
            if (at < 0)
                branches.Add(new TreeBranch(row.Paragraph, row.Title, [row.Id]));
            else
                branches[at] = branches[at] with { Rows = [.. branches[at].Rows, row.Id] };
        }
        foreach (var row in notepad.Rows.Where(r => r.Pruned is null))
        {
            var own = notepad.Resolve(row.WhoId);
            var names = row.NameIds.Select(notepad.Resolve).Where(n => n != own).Distinct(StringComparer.Ordinal).ToList();
            rows[row.Id] = new TreeRow(row.Id, own, names);
            Branch(Of(own).About, row);
            foreach (var name in names)
                Branch(Of(name).NamedIn, row);
        }
        return new NoteTree(whos, rows);
    }

    /// <summary>
    /// The tree as text: a block a who (id order) with its name, type and other names, then each branch of its own rows
    /// (<c>about</c>) and of the rows naming it (<c>named in</c>), each row as a line a person reads followed by a
    /// <c>to</c> line per who it names.
    /// </summary>
    public async Task WriteAsync(string folder, Notepad notepad, CancellationToken ct)
    {
        var noted = notepad.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var text = new NotesText.Block();
        foreach (var who in Whos)
        {
            text.Add("who", who.Id).Add("name", who.Name).Add("type", who.Type);
            foreach (var name in who.Names)
                text.Add("also called", name);
            foreach (var (field, branches) in new[] { ("about", who.About), ("named in", who.NamedIn) })
                foreach (var branch in branches)
                {
                    text.Add(field, $"{branch.Paragraph} | {branch.Title}");
                    foreach (var id in branch.Rows)
                    {
                        var row = noted[id];
                        text.Add("row", $"{id} | {(field == "about" ? "" : $"{_rows[id].Who} {_whos[_rows[id].Who].Name}: ")}{Fact(row)}");
                        foreach (var to in _rows[id].Names)
                            text.Add("to", $"{to} {_whos[to].Name}");
                    }
                }
            text.End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, FileName), text.ToString(), ct);
    }

    /// <summary>A row's what, when and where, in one line.</summary>
    internal static string Fact(NoteRow row) =>
        $"{row.What}{(row.When.Length > 0 ? $" | when: {row.When}" : "")}{(row.Where.Length > 0 ? $" | where: {row.Where}" : "")}";

    /// <summary>The tree from the file <see cref="WriteAsync"/> wrote in <paramref name="folder"/>, with no other file.</summary>
    public static NoteTree Read(string folder)
    {
        var whos = new Dictionary<string, TreeWho>(StringComparer.Ordinal);
        var rows = new Dictionary<string, TreeRow>(StringComparer.Ordinal);
        foreach (var block in NotesText.Blocks(Path.Combine(folder, FileName)))
        {
            var who = new TreeWho { Id = block.One("who"), Name = block.One("name"), Type = block.One("type"), Names = block.All("also called") };
            whos[who.Id] = who;
            List<TreeBranch>? branches = null;
            List<string>? names = null;
            foreach (var (field, value) in block.Lines)
                switch (field)
                {
                    case "about" or "named in":
                        branches = field == "about" ? who.About : who.NamedIn;
                        var parts = value.Split(" | ", 2);
                        branches.Add(new TreeBranch(parts[0], parts[1], []));
                        break;
                    case "row":
                        var id = value.Split(" | ", 2)[0];
                        branches![^1] = branches[^1] with { Rows = [.. branches[^1].Rows, id] };
                        names = [];
                        if (branches == who.About)
                            rows[id] = new TreeRow(id, who.Id, names);
                        break;
                    case "to":
                        if (branches == who.About)
                            names!.Add(value.Split(' ', 2)[0]);
                        break;
                }
        }
        return new NoteTree(whos, rows);
    }
}
