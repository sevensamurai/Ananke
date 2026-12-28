using System.Globalization;
using System.Text;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// A notepad after the end of reading, and its questions, as plain text a person reads and a bench loads back with no
/// dataset file and no cache: <c>questions.txt</c> (each question, its answers, its hops with the paragraph each needs,
/// and its paragraphs), one file per article title under <c>articles/</c> (each paragraph's text, then its rows) and
/// <c>whos.txt</c> (each who, its names, what the reader noted it is and may be, its look-ups while reading and its
/// share of each title's rows). Every file is
/// blocks of <c>field: value</c> lines, one value a line, a field that holds several written once per value; blocks
/// are apart by an empty line. A row is under the who it is after merges; the reader's own keys are not written.
/// </summary>
internal static class NotesText
{
    public const string QuestionsFile = "questions.txt";

    public const string WhosFile = "whos.txt";

    public const string ArticlesFolder = "articles";

    /// <summary>How much of a title's rows are about a who or name it.</summary>
    internal sealed record Share(string Title, int Rows, int OfRows);

    /// <summary>
    /// Per who after merges, each title it appears in: how many of that title's rows kept are about it or name it (a row's
    /// names holding one of its names), against all that title's rows kept; most rows first.
    /// </summary>
    internal static Dictionary<string, List<Share>> Shares(Notepad notepad)
    {
        var byName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var who in notepad.Whos.Where(w => w.MergedInto is null))
            foreach (var name in who.Names.Select(Notepad.Normal))
                (byName.TryGetValue(name, out var ids) ? ids : byName[name] = new(StringComparer.Ordinal)).Add(who.Id);
        var shares = new Dictionary<string, List<Share>>(StringComparer.Ordinal);
        foreach (var title in notepad.Rows.Where(r => r.Pruned is null).GroupBy(r => r.Title))
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in title)
            {
                var whos = row.Names.Select(Notepad.Normal).SelectMany(n => byName.GetValueOrDefault(n) ?? [])
                    .Append(notepad.Resolve(row.WhoId)).ToHashSet(StringComparer.Ordinal);
                foreach (var who in whos)
                    counts[who] = counts.GetValueOrDefault(who) + 1;
            }
            var of = title.Count();
            foreach (var (who, n) in counts)
                (shares.TryGetValue(who, out var list) ? list : shares[who] = []).Add(new Share(title.Key, n, of));
        }
        foreach (var list in shares.Values)
            list.Sort((a, b) => b.Rows != a.Rows ? b.Rows.CompareTo(a.Rows) : string.CompareOrdinal(a.Title, b.Title));
        return shares;
    }

    /// <summary>The whos after merges that hold rows or that a row names by id, the most looked up first, then in id order.</summary>
    internal static List<NoteWho> Whos(Notepad notepad)
    {
        var holding = notepad.Rows.SelectMany(r => r.EntryIds).Select(notepad.Resolve).ToHashSet(StringComparer.Ordinal);
        return [.. notepad.Whos.Where(w => w.MergedInto is null && holding.Contains(w.Id))
            .OrderByDescending(w => w.LookedUpIn.Count).ThenBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture))];
    }

    /// <summary>A title as a file name: characters a file system may refuse as <c>_</c>, at most 120 of them.</summary>
    internal static string FileName(string title)
    {
        var name = new string([.. title.Select(c => char.IsLetterOrDigit(c) || " -_.,()'&!+".Contains(c) ? c : '_')]).Trim().TrimEnd('.');
        return name.Length == 0 ? "_" : name.Length > 120 ? name[..120] : name;
    }

    /// <summary>The file of each title under <see cref="ArticlesFolder"/>, a number added to a name two titles share.</summary>
    internal static Dictionary<string, string> Files(IEnumerable<string> titles)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var title in titles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var name = FileName(title);
            for (var n = 2; !taken.Add(name); n++)
                name = $"{FileName(title)} ({n})";
            files[title] = $"{ArticlesFolder}/{name}.txt";
        }
        return files;
    }

    /// <summary>A paragraph id's number after its last <c>#</c> (<c>Bulldog.txt#12</c>), so an article's paragraphs are
    /// written in the article's order; an id with none sorts first, by itself.</summary>
    internal static int ParagraphOrder(string id) =>
        id.LastIndexOf('#') is var at and >= 0 && int.TryParse(id.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public static async Task WriteAsync(string folder, Notepad notepad, IReadOnlyList<Musique.Question> questions, CancellationToken ct)
    {
        // Read takes every article file in the folder, so one left by an earlier write would be read as this notepad's.
        var articles = Directory.CreateDirectory(Path.Combine(folder, ArticlesFolder));
        foreach (var stale in articles.GetFiles("*.txt"))
            stale.Delete();
        // A tree is of the rows it was built from: either left by an earlier write would be read with these rows.
        File.Delete(Path.Combine(folder, NoteTree.FileName));
        File.Delete(Path.Combine(folder, RowTree.FileName));
        var paragraphs = notepad.Paragraphs;
        var files = Files(paragraphs.Values.Select(p => p.Title));

        var text = new Block();
        foreach (var question in questions)
        {
            text.Add("id", question.Id).Add("question", question.Text).Add("answer", question.Answer);
            foreach (var alias in question.AnswerAliases)
                text.Add("accepted", alias);
            var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
            for (var h = 0; h < question.Decomposition.Count; h++)
            {
                var hop = question.Decomposition[h];
                text.Add($"hop {h + 1}", hop.Text).Add($"hop {h + 1} answer", hop.Answer);
                if (hop.SupportIdx is { } idx && byIdx.TryGetValue(idx, out var p))
                    text.Add($"hop {h + 1} paragraph", $"{idx} | {Musique.Key(p)} | {p.Title}").Add($"hop {h + 1} file", files[p.Title]);
            }
            foreach (var p in question.Paragraphs)
                text.Add($"paragraph {p.Idx}", $"{Musique.Key(p)} | {(p.IsSupporting ? "supporting" : "other")} | {p.Title}");
            text.End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, QuestionsFile), text.ToString(), ct);

        var rowsOf = notepad.Rows.ToLookup(r => r.Paragraph, StringComparer.Ordinal);
        foreach (var title in paragraphs.GroupBy(p => p.Value.Title))
        {
            var article = new Block().Add("title", title.Key).End();
            foreach (var (id, (_, body)) in title.OrderBy(p => ParagraphOrder(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                article.Add("paragraph", id);
                article.Lines("text", body).End();
                foreach (var row in rowsOf[id])
                {
                    article.Add("row", row.Id).Add("piece", row.Piece.ToString(CultureInfo.InvariantCulture))
                        .Add("who", row.Who).Add("type", row.Type).Add("who id", notepad.Resolve(row.WhoId));
                    foreach (var alias in row.Aliases)
                        article.Add("also called", alias);
                    article.Lines("what", row.What);
                    foreach (var name in row.Names)
                        article.Add("names", name);
                    foreach (var nameId in row.NameIds)
                        article.Add("names who", notepad.Resolve(nameId));
                    string Id(string id) => id.Length > 0 ? notepad.Resolve(id) : "";
                    article.Add("when", row.When).Add("when standard", row.WhenIso).Add("when anchor", row.WhenAnchor).Add("when anchor who", Id(row.WhenAnchorId))
                        .Add("where", row.Where).Add("where standard", row.WherePlace).Add("where standard who", Id(row.WherePlaceId))
                        .Add("where anchor", row.WhereAnchor).Add("where anchor who", Id(row.WhereAnchorId))
                        .Lines("quote", row.Quote);
                    foreach (var other in row.MayBe.Select(notepad.Resolve).Where(m => m != notepad.Resolve(row.WhoId)).Distinct(StringComparer.Ordinal))
                        article.Add("may be", other);
                    article.Add("pruned", row.Pruned ?? "").End();
                }
            }
            await File.WriteAllTextAsync(Path.Combine(folder, files[title.Key]), article.ToString(), ct);
        }

        var shares = Shares(notepad);
        var namedBy = notepad.Rows.SelectMany(r => r.NameIds.Select(notepad.Resolve).Distinct(StringComparer.Ordinal).Select(id => (Who: id, Row: r.Id)))
            .ToLookup(x => x.Who, x => x.Row, StringComparer.Ordinal);
        var whos = new Block();
        foreach (var who in Whos(notepad))
        {
            whos.Add("who", who.Id).Add("name", who.Name).Add("type", who.Type);
            foreach (var name in who.Names.Where(n => n != who.Name).Order(StringComparer.Ordinal))
                whos.Add("also called", name);
            foreach (var note in who.Notes)
                whos.Add("noted as", note.ReplaceLineEndings(" "));
            foreach (var other in who.MayBe.Select(notepad.Resolve).Where(m => m != who.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                whos.Add("may be", other);
            whos.Add("look-ups", who.LookedUpIn.Count.ToString(CultureInfo.InvariantCulture));
            if (who.LookedUpIn.Count > 0)
                whos.Add("looked up in pieces", string.Join(", ", who.LookedUpIn));
            whos.Add("look-ups by name", who.LookedUpByName.Count.ToString(CultureInfo.InvariantCulture));
            if (who.LookedUpByName.Count > 0)
                whos.Add("looked up by name in pieces", string.Join(", ", who.LookedUpByName));
            foreach (var (title, pieces) in who.LookedUpFrom)
                whos.Add("looked up from", $"{title} | {pieces.Count} | pieces {string.Join(", ", pieces)}");
            var its = shares.GetValueOrDefault(who.Id) ?? [];
            whos.Add("in titles", its.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var share in its)
                whos.Add("share of title", $"{share.Title} | {share.Rows} of {share.OfRows} rows");
            whos.Add("rows", string.Join(", ", notepad.Rows.Where(r => notepad.Resolve(r.WhoId) == who.Id).Select(r => r.Id)))
                .Add("named by", string.Join(", ", namedBy[who.Id])).End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, WhosFile), whos.ToString(), ct);
    }

    /// <summary>The notepad and the questions from a folder <see cref="WriteAsync"/> wrote, with no other file.</summary>
    public static (Notepad Notepad, List<Musique.Question> Questions) Read(string folder)
    {
        var notepad = new Notepad();
        var texts = new Dictionary<string, (string Title, string Text)>(StringComparer.Ordinal);
        var rows = new List<NoteRow>();
        foreach (var file in Directory.GetFiles(Path.Combine(folder, ArticlesFolder), "*.txt").Order(StringComparer.Ordinal))
        {
            var blocks = Blocks(file);
            var title = blocks[0].One("title");
            var (paragraph, body) = ("", "");
            foreach (var block in blocks.Skip(1))
            {
                if (block.Has("paragraph"))
                {
                    (paragraph, body) = (block.One("paragraph"), block.Joined("text"));
                    texts[paragraph] = (title, body);
                    notepad.AddParagraph(paragraph, title, body);
                    continue;
                }
                rows.Add(new NoteRow
                {
                    Id = block.One("row"),
                    Paragraph = paragraph,
                    Title = title,
                    Piece = int.Parse(block.One("piece"), CultureInfo.InvariantCulture),
                    Who = block.One("who"),
                    Type = block.One("type"),
                    WhoId = block.One("who id"),
                    Aliases = block.All("also called"),
                    What = block.Joined("what"),
                    Names = block.All("names"),
                    NameIds = block.All("names who"),
                    When = block.One("when"),
                    WhenIso = block.One("when standard"),
                    WhenAnchor = block.One("when anchor"),
                    WhenAnchorId = block.One("when anchor who"),
                    Where = block.One("where"),
                    WherePlace = block.One("where standard"),
                    WherePlaceId = block.One("where standard who"),
                    WhereAnchor = block.One("where anchor"),
                    WhereAnchorId = block.One("where anchor who"),
                    Quote = block.Joined("quote"),
                    QuoteFound = Notepad.QuoteIn(body, block.Joined("quote")),
                    MayBe = block.All("may be"),
                    Pruned = block.Has("pruned") ? block.One("pruned") : null,
                });
            }
        }
        var whos = Blocks(Path.Combine(folder, WhosFile)).Select(block =>
        {
            var who = new NoteWho { Id = block.One("who"), Name = block.One("name"), Type = block.One("type"), Named = block.Has("named by") };
            who.Names.Add(who.Name);
            who.Names.UnionWith(block.All("also called"));
            who.Notes.AddRange(block.All("noted as"));
            who.MayBe.UnionWith(block.All("may be"));
            foreach (var line in block.All("looked up from"))
            {
                var parts = line.Split(" | ");
                var pieces = Pieces(parts[^1]["pieces ".Length..]);
                who.LookedUpFrom[string.Join(" | ", parts[..^2])] = [.. pieces];
            }
            if (block.Has("looked up by name in pieces"))
                who.LookedUpByName.UnionWith(Pieces(block.One("looked up by name in pieces")));
            if (block.Has("looked up in pieces"))
                who.LookedUpIn.UnionWith(Pieces(block.One("looked up in pieces")));
            return who;
        }).ToList();
        notepad.Restore(whos, rows.OrderBy(r => int.Parse(r.Id.AsSpan(1), CultureInfo.InvariantCulture)));

        var questions = Blocks(Path.Combine(folder, QuestionsFile)).Select(block =>
        {
            var paragraphs = block.Lines.Where(l => l.Field.StartsWith("paragraph ", StringComparison.Ordinal)).Select(l =>
            {
                var parts = l.Value.Split(" | ", 3);
                return new Musique.Paragraph(int.Parse(l.Field["paragraph ".Length..], CultureInfo.InvariantCulture), parts[2], texts[parts[0]].Text, parts[1] == "supporting");
            }).ToList();
            var hops = new List<Musique.Hop>();
            for (var h = 1; block.Has($"hop {h}"); h++)
                hops.Add(new Musique.Hop(block.One($"hop {h}"), block.One($"hop {h} answer"),
                    block.Has($"hop {h} paragraph") ? int.Parse(block.One($"hop {h} paragraph").Split(" | ")[0], CultureInfo.InvariantCulture) : null));
            return new Musique.Question(block.One("id"), paragraphs, block.One("question"), block.One("answer"), block.All("accepted"), Answerable: true)
            {
                Decomposition = hops,
            };
        }).ToList();
        return (notepad, questions);
    }

    private static IEnumerable<int> Pieces(string list) =>
        list.Split(", ").Select(p => int.Parse(p, CultureInfo.InvariantCulture));

    /// <summary>A file's blocks, each its <c>field: value</c> lines in order.</summary>
    internal static List<Fields> Blocks(string file)
    {
        var blocks = new List<Fields>();
        var current = new List<(string, string)>();
        foreach (var line in File.ReadLines(file).Append(""))
        {
            if (line.Length == 0)
            {
                if (current.Count > 0)
                    blocks.Add(new Fields(current));
                current = [];
                continue;
            }
            var at = line.IndexOf(": ", StringComparison.Ordinal);
            if (at < 0)
                throw new InvalidDataException($"{file}: '{line}' is not a field: value line");
            current.Add((line[..at], line[(at + 2)..]));
        }
        return blocks;
    }

    internal sealed record Fields(List<(string Field, string Value)> Lines)
    {
        public bool Has(string field) => Lines.Any(l => l.Field == field);

        /// <summary>The field's value, or "" when the block does not hold it (an empty value is not written).</summary>
        public string One(string field) => Lines.FirstOrDefault(l => l.Field == field).Value ?? "";

        public List<string> All(string field) => [.. Lines.Where(l => l.Field == field).Select(l => l.Value)];

        /// <summary>A value <see cref="Block.Lines"/> wrote, its lines joined again.</summary>
        public string Joined(string field) => string.Join('\n', All(field));
    }

    /// <summary>Text written as blocks of <c>field: value</c> lines; an empty value is left out, a value on more than
    /// one line refused, since it could not be read back.</summary>
    internal sealed class Block
    {
        private readonly StringBuilder _text = new();
        private bool _open;

        public Block Add(string field, string value)
        {
            if (value.Length == 0)
                return this;
            if (value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal))
                throw new InvalidDataException($"{field}: a value on more than one line can't be written as a field: value line");
            _text.Append(CultureInfo.InvariantCulture, $"{field}: {value}\n");
            _open = true;
            return this;
        }

        /// <summary>A value that may hold several lines (a paragraph's heading and table rows, a quote of them): a line
        /// each under the same field; a blank line is not kept.</summary>
        public Block Lines(string field, string value)
        {
            foreach (var line in value.ReplaceLineEndings("\n").Split('\n'))
                Add(field, line);
            return this;
        }

        public Block End()
        {
            if (_open)
                _text.Append('\n');
            _open = false;
            return this;
        }

        public override string ToString() => _text.ToString();
    }
}
