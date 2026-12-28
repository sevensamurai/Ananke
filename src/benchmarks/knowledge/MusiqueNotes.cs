using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Entities;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The notepad on MuSiQue's 40 spike questions (<see cref="Musique.SpikeSampleFile"/>), over their own paragraphs
/// only. The paragraphs, in title order, are cut into pieces of whole paragraphs (<see cref="PieceTokens"/>); a reader
/// notes each piece as rows (<see cref="NoteReader"/>) into a <see cref="Notepad"/>, shown the known whos the lookup
/// finds in it. Pieces are read in sessions (lanes) of consecutive pieces, a round being one piece of each lane at once,
/// the rows of a round added in lane order before the next, so a run again asks the same requests. A cold reader gets
/// each piece alone; a sticky one also the pieces its session read before, newest first up to
/// <see cref="HistoryTokens"/>. At the end of reading: merge by code, settle groups with the model, prune. Search
/// connects rows (<see cref="NoteSearch"/>), beside hybrid on the same paragraphs. Every reply is cached by request,
/// with its cost, under <c>cache/</c>; the card's spend is the cache's, and a run stops at <see cref="CardCap"/> of it.
/// </summary>
internal static class MusiqueNotes
{
    /// <summary>A piece holds whole paragraphs up to this many tokens, filled from other titles up to half of it.</summary>
    public const int PieceTokens = 800;

    /// <summary>The most a sticky session carries of the pieces read before, in tokens.</summary>
    public const int HistoryTokens = 6000;

    /// <summary>The card's spend, all runs together, at which no further call is made.</summary>
    public const decimal CardCap = 1.35m;

    /// <summary>Whos settled in one call, at most.</summary>
    public const int GroupSize = 12;

    /// <summary>Paragraphs, at least, read both cold and sticky.</summary>
    public const int CompareParagraphs = 120;

    /// <summary>Merges drawn for reading by hand.</summary>
    public const int MergeSample = 30;

    private const int Seed = 319;

    private const int Parallel = 8;

    /// <summary>The spike's questions searched by the probe, by their place among the 40.</summary>
    public static readonly int[] ProbeQuestions = [0, 8, 16, 24, 32];

    public const int ProbeParagraphs = 30;

    public const string SettlePrompt = """
        You are shown whos noted from encyclopedia passages, each with its id, name, type, other names, the titles of its passages and its facts. Say which of them are one and the same thing. Return groups of two or more ids that are one thing; leave out a who that is on its own. Things that only share a name (the Senate of Rome and the Senate of the United States; two people called Henry; a city and the film named after it) are not one. Judge from the facts and the titles, not from the names alone.
        """;

    private static readonly string SettleSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["groups"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["ids"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } } },
                    ["required"] = new JsonArray("ids"),
                    ["additionalProperties"] = false,
                },
            },
        },
        ["required"] = new JsonArray("groups"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    internal sealed record Piece(IReadOnlyList<(string Id, string Title, string Text)> Paragraphs);

    /// <summary>The paragraphs in title order (a title's paragraphs in the pool's order), cut into pieces.</summary>
    internal static List<Piece> Pieces(IEnumerable<BenchDocument> paragraphs)
    {
        var ordered = paragraphs.Select((p, i) => (p, i)).OrderBy(x => x.p.Tags["title"], StringComparer.Ordinal).ThenBy(x => x.i)
            .Select(x => new EntityPassage(x.p.Source, x.p.Tags["title"], x.p.Tags["title"], x.p.Body)).ToList();
        return [.. ModelEntityReader.Windows(ordered, new ModelEntityReaderOptions { MaxTokens = PieceTokens, MinTokens = PieceTokens / 2 })
            .Select(w => new Piece([.. w.Select(p => (p.Id, p.Title, p.Text))]))];
    }

    /// <summary>The pieces cut into <paramref name="lanes"/> runs of consecutive pieces, as even as they go.</summary>
    internal static List<List<Piece>> Lanes(IReadOnlyList<Piece> pieces, int lanes) =>
        [.. Enumerable.Range(0, lanes).Select(l => pieces.Skip(pieces.Count * l / lanes).Take(pieces.Count * (l + 1) / lanes - pieces.Count * l / lanes).ToList()).Where(l => l.Count > 0)];

    /// <summary>The newest exchanges of a session that fit in <see cref="HistoryTokens"/>, oldest first.</summary>
    internal static List<AgentMessage> Recent(IReadOnlyList<(string Passages, string Reply)> session, int tokens = HistoryTokens)
    {
        var kept = new List<(string, string)>();
        var used = 0;
        for (var i = session.Count - 1; i >= 0; i--)
        {
            var size = (session[i].Passages.Length + session[i].Reply.Length) / 4;
            if (used + size > tokens)
                break;
            used += size;
            kept.Insert(0, session[i]);
        }
        return [.. kept.SelectMany(e => new[] { AgentMessage.User(e.Item1), AgentMessage.Assistant(e.Item2) })];
    }

    /// <summary>What a read of pieces cost and gave.</summary>
    internal sealed record Reading(int Pieces, int Failed, decimal Cost, string? Stopped);

    /// <summary>
    /// Reads the lanes into <paramref name="notepad"/> round by round; a sticky reader carries its session. A piece
    /// whose reply can't be read is counted failed and adds no row; a failed piece or a spent limit stops the read after
    /// its round, since the requests of later rounds are made from the rows read before them.
    /// </summary>
    /// <remarks>A reading of entries (<paramref name="entries"/>) shows a piece no known who and adds its reply with
    /// <see cref="Notepad.AddEntries"/>.</remarks>
    internal static async Task<Reading> ReadAsync(Notepad notepad, IReadOnlyList<List<Piece>> lanes, bool sticky, IAgentModel model, CancellationToken ct, bool linked = false, bool mentions = false,
        List<JsonObject>? shownLog = null, bool entries = false)
    {
        foreach (var piece in lanes.SelectMany(l => l))
            foreach (var (id, title, text) in piece.Paragraphs)
                notepad.AddParagraph(id, title, text);
        var sessions = lanes.Select(_ => new List<(string, string)>()).ToList();
        var (failed, cost, read) = (0, 0m, 0);
        string? stopped = null;
        using var gate = new SemaphoreSlim(Parallel);
        for (var round = 0; stopped is null && round < lanes.Max(l => l.Count); round++)
        {
            var asks = lanes.Select((lane, l) => (Lane: l, Piece: round < lane.Count ? lane[round] : null)).Where(a => a.Piece is not null).Select(a =>
            {
                if (entries)
                    return (a.Lane, Piece: a.Piece!, Shown: new List<NoteWho>(), Request: NoteReader.EntriesRequest(a.Piece!.Paragraphs, sticky ? Recent(sessions[a.Lane]) : []));
                var shown = notepad.LookUp(a.Piece!.Paragraphs);
                var message = NoteReader.Message(string.Join('\n', shown.Select(w => notepad.Describe(w))), a.Piece.Paragraphs);
                var request = NoteReader.Request(message, sticky ? Recent(sessions[a.Lane]) : [], a.Piece.Paragraphs.Count, linked, mentions);
                shownLog?.Add(new JsonObject
                {
                    ["round"] = round + 1,
                    ["lane"] = a.Lane + 1,
                    ["titles"] = new JsonArray([.. a.Piece.Paragraphs.Select(p => p.Title).Distinct(StringComparer.Ordinal).Select(t => (JsonNode)t)]),
                    ["shown"] = new JsonArray([.. shown.Select(w => (JsonNode)$"{w.Id} {w.Name}")]),
                });
                return (a.Lane, Piece: a.Piece, Shown: shown, Request: request);
            }).ToList();
            var replies = await Task.WhenAll(asks.Select(async a =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    return (Response: await model.GenerateAsync(a.Request, ct), Stopped: (string?)null);
                }
                catch (SpendingLimitExceededException e)
                {
                    return (Response: (AgentResponse?)null, Stopped: e.Message);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    return (Response: (AgentResponse?)null, Stopped: (string?)null);
                }
                finally
                {
                    gate.Release();
                }
            }));
            for (var i = 0; i < asks.Count; i++)
            {
                var (response, why) = replies[i];
                stopped ??= why;
                cost += response?.Usage?.Cost ?? 0;
                var reply = entries ? NoteReader.ParseEntries(response?.Text) : null;
                var rows = entries ? reply?.Rows : NoteReader.Parse(response?.Text);
                if (rows is null)
                {
                    failed++;
                    continue;
                }
                read++;
                if (entries)
                    notepad.AddEntries(reply!.Value.Entries, rows, asks[i].Piece.Paragraphs);
                else
                    notepad.Add(rows, asks[i].Piece.Paragraphs, asks[i].Shown);
                sessions[asks[i].Lane].Add((NoteReader.Passages(asks[i].Piece.Paragraphs), response!.Text!));
            }
            if (failed > 0)
                stopped ??= $"{failed} pieces could not be read in round {round + 1}: no later round is read";
        }
        return new Reading(read, failed, cost, stopped);
    }

    /// <summary>What the end of reading did: whos at each stage, merges by code and by the model, the calls and their cost.</summary>
    internal static async Task<JsonObject> EndOfReadingAsync(Notepad notepad, IAgentModel model, CancellationToken ct)
    {
        var result = new JsonObject { ["whos_read"] = notepad.WhoCount() };
        result["merged_by_code"] = notepad.MergeByCode();
        result["whos_after_code"] = notepad.WhoCount();
        var groups = notepad.Groups(GroupSize);
        var settled = await Qa.AskAllAsync(groups, model, Parallel, g => new JsonObject { ["whos"] = g.Count }, async (m, group) =>
        {
            var text = string.Join('\n', group.Select(id => notepad.Describe(notepad.Who(id), rows: 5)));
            var response = await m.GenerateAsync(new AgentRequest
            {
                SystemPrompt = SettlePrompt,
                Messages = [AgentMessage.User($"Whos:\n{text}")],
                ResponseFormat = new AgentResponseFormat("groups", SettleSchema),
            }, ct);
            var reply = response.Text ?? "";
            var (start, end) = (reply.IndexOf('{', StringComparison.Ordinal), reply.LastIndexOf('}'));
            var same = start >= 0 && end > start && JsonNode.Parse(reply[start..(end + 1)])?["groups"] is JsonArray found
                ? found.Select(g => (IReadOnlyList<string>)[.. (g?["ids"]?.AsArray() ?? []).Select(x => x?.ToString() ?? "").Where(group.Contains)]).Where(s => s.Count > 1).ToList()
                : null;
            return new JsonObject
            {
                ["same"] = same is null ? null : new JsonArray([.. same.Select(s => (JsonNode)new JsonArray([.. s.Select(x => (JsonNode)x)]))]),
                ["cost"] = response.Usage?.Cost ?? 0,
            };
        }, ct);
        var before = notepad.Merges.Count;
        foreach (var row in settled.Where(r => r?["same"] is JsonArray))
            notepad.Settle(row!["same"]!.AsArray().Select(s => (IReadOnlyList<string>)[.. s!.AsArray().Select(x => (string)x!)]));
        result["groups_settled"] = groups.Count;
        result["groups_not_read"] = settled.Count(r => r?["same"] is not JsonArray);
        result["whos_in_groups"] = groups.Sum(g => g.Count);
        result["merged_by_model"] = notepad.Merges.Count - before;
        result["settle_cost"] = settled.Sum(r => (decimal?)r?["cost"] ?? 0);
        result["stopped"] = settled.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null);
        result["whos_after_settle"] = notepad.WhoCount();
        notepad.Prune();
        result["rows"] = notepad.Rows.Count;
        result["rows_pruned"] = new JsonObject(notepad.Rows.Where(r => r.Pruned is not null).GroupBy(r => r.Pruned!).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        result["whos_kept"] = notepad.WhoCount(keptOnly: true);
        return result;
    }

    public const string ReviewPrompt = """
        You are shown the entries noted from one encyclopedia article, each with its id, name, type, other names and what the reader noted it is; then the article's rows, each a fact with the entry it is about, the entries it names by id and the passage's words; then the pairs the reader noted may be one thing, with the entries of those pairs from other articles and their rows.

        Say which entries are one thing. Give a judgement for each pair the reader noted, and for each other two entries that a reader could take for one thing: one written another way or in short, or one a part of the other or named for it. Give none for other pairs: a fact the rows state between two things that no one would confuse (a person and the place they were born) is not asked.
        - first, second: the two ids.
        - relation: same (one thing named two ways), different (two things), or related (two things, the first a part of the second, named for it, or otherwise standing for it).
        - how: for related, the words that go between the first's name and the second's (part of; named for; the daytime schedule of); else "".

        Judge from the rows and the passage's words, not from the names alone: things that only share a name (the Senate of Rome and the Senate of the United States; two people called Henry; a city and the film named after it) are not the same.
        """;

    private static readonly string ReviewSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["judgements"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["first"] = new JsonObject { ["type"] = "string" },
                        ["second"] = new JsonObject { ["type"] = "string" },
                        ["relation"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("same", "different", "related") },
                        ["how"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("first", "second", "relation", "how"),
                    ["additionalProperties"] = false,
                },
            },
        },
        ["required"] = new JsonArray("judgements"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    /// <summary>A judgement of the end of reading's review: two whos and what the model settled they are.</summary>
    internal sealed record Judgement(string First, string Second, string Relation, string How);

    /// <summary>The judgements of a review's reply, those naming a who it was not shown or the same who twice left out; null when it holds none to read.</summary>
    internal static List<Judgement>? Judgements(string? reply, IReadOnlySet<string> shown)
    {
        var text = reply ?? "";
        var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
        try
        {
            if (start < 0 || end <= start || JsonNode.Parse(text[start..(end + 1)])?["judgements"] is not JsonArray found)
                return null;
            static string S(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
            return [.. found.Select(j => new Judgement(S(j, "first"), S(j, "second"), S(j, "relation"), S(j, "how")))
                .Where(j => shown.Contains(j.First) && shown.Contains(j.Second) && j.First != j.Second && j.Relation is "same" or "different" or "related")];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The end of reading of mentions: each article's whos reviewed by the model in one call, with the article's rows
    /// and quotes and the may-be pairs in view (<see cref="Notepad.ReviewText"/>), a pair noted in more than one article
    /// asked in the first only; an article with fewer than two whos and no pair is not asked. The replies are carried
    /// out in title order: <c>same</c> merges the two whos, <c>related</c> keeps them apart and adds the relation as a
    /// row (<see cref="Notepad.Relate"/>), <c>different</c> keeps them apart. No name is compared by code.
    /// </summary>
    internal static async Task<JsonObject> ReviewAsync(Notepad notepad, IAgentModel model, CancellationToken ct)
    {
        var titles = notepad.Paragraphs.Values.Select(p => p.Title).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var asked = new HashSet<(string, string)>();
        var reviews = new List<(string Title, HashSet<string> Shown, List<(string, string)> MayBe, string Text)>();
        foreach (var title in titles)
        {
            var (whos, mayBe) = notepad.Article(title);
            mayBe = [.. mayBe.Where(p => asked.Add(string.CompareOrdinal(p.Item1, p.Item2) < 0 ? p : (p.Item2, p.Item1)))];
            if (whos.Count < 2 && mayBe.Count == 0)
                continue;
            reviews.Add((title, [.. whos.Concat(mayBe.Select(p => p.Item2))], mayBe, notepad.ReviewText(title, whos, mayBe)));
        }
        var replies = await Qa.AskAllAsync(reviews, model, Parallel, r => new JsonObject { ["title"] = r.Title }, async (m, r) =>
        {
            var response = await m.GenerateAsync(new AgentRequest
            {
                SystemPrompt = ReviewPrompt,
                Messages = [AgentMessage.User(r.Text)],
                ResponseFormat = new AgentResponseFormat("judgements", ReviewSchema),
            }, ct);
            return new JsonObject { ["title"] = r.Title, ["reply"] = response.Text, ["cost"] = response.Usage?.Cost ?? 0 };
        }, ct);
        var (merged, related, different, notRead) = (0, 0, 0, 0);
        var log = new JsonArray();
        for (var i = 0; i < reviews.Count; i++)
        {
            var review = reviews[i];
            var judgements = Judgements((string?)replies[i]?["reply"], review.Shown);
            if (judgements is null)
                notRead++;
            var done = new JsonArray();
            foreach (var j in judgements ?? [])
            {
                var (a, b) = (notepad.Resolve(j.First), notepad.Resolve(j.Second));
                string outcome;
                if (j.Relation == "same")
                {
                    var before = notepad.Merges.Count;
                    notepad.Settle([[a, b]]);
                    merged += notepad.Merges.Count - before;
                    outcome = notepad.Merges.Count > before ? "merged" : "already one";
                }
                else if (j.Relation == "related" && notepad.Relate(a, b, j.How.Length > 0 ? j.How : "related to", review.Title) is { } row)
                {
                    related++;
                    outcome = $"kept apart, {row.Id}: {row.Who}: {row.What}";
                }
                else
                {
                    different += j.Relation == "different" ? 1 : 0;
                    outcome = "kept apart";
                }
                done.Add($"{j.First} {notepad.Who(j.First).Name} / {j.Second} {notepad.Who(j.Second).Name}: {j.Relation}{(j.How.Length > 0 ? $" ({j.How})" : "")} -> {outcome}");
            }
            log.Add(new JsonObject
            {
                ["title"] = review.Title,
                ["whos"] = review.Shown.Count,
                ["may_be"] = new JsonArray([.. review.MayBe.Select(p => (JsonNode)$"{p.Item1} / {p.Item2}")]),
                ["shown"] = review.Text,
                ["judgements"] = done,
                ["error"] = replies[i]?["error"]?.DeepClone(),
            });
        }
        return new JsonObject
        {
            ["articles"] = titles.Count,
            ["articles_reviewed"] = reviews.Count,
            ["replies_not_read"] = notRead,
            ["pairs_noted_may_be"] = asked.Count,
            ["merged"] = merged,
            ["related_kept_as_rows"] = related,
            ["different"] = different,
            ["cost"] = replies.Sum(r => (decimal?)r?["cost"] ?? 0),
            ["stopped"] = replies.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null),
            ["reviews"] = log,
        };
    }

    /// <summary>
    /// How often one thing is named one way: whos (as read, before merges) of one type are linked when their names
    /// are one name written two ways or one's words are part of the other's; for each linked set whose rows come from
    /// more than one paragraph, whether one who holds them all, and the share of its rows under its largest who.
    /// </summary>
    internal static JsonObject Naming(Notepad notepad)
    {
        var whos = notepad.Whos.Where(w => notepad.Rows.Any(r => r.WhoId == w.Id)).OrderBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture)).ToList();
        var parent = whos.ToDictionary(w => w.Id, w => w.Id, StringComparer.Ordinal);
        string Root(string id) => parent[id] == id ? id : parent[id] = Root(parent[id]);
        for (var i = 0; i < whos.Count; i++)
            for (var j = i + 1; j < whos.Count; j++)
                if (whos[i].Type == whos[j].Type && Notepad.PartOf(whos[i].Name, whos[j].Name))
                    parent[Root(whos[j].Id)] = Root(whos[i].Id);
        var sets = whos.GroupBy(w => Root(w.Id)).Select(g => g.Select(w => w.Id).ToHashSet(StringComparer.Ordinal))
            .Select(ids => notepad.Rows.Where(r => ids.Contains(r.WhoId)).ToList())
            .Where(rows => rows.Select(r => r.Paragraph).Distinct(StringComparer.Ordinal).Count() > 1).ToList();
        var oneWho = sets.Count(rows => rows.Select(r => r.WhoId).Distinct(StringComparer.Ordinal).Count() == 1);
        var rowsIn = sets.Sum(rows => rows.Count);
        var underLargest = sets.Sum(rows => rows.GroupBy(r => r.WhoId).Max(g => g.Count()));
        var split = sets.Where(rows => rows.Select(r => r.WhoId).Distinct(StringComparer.Ordinal).Count() > 1).Take(10)
            .Select(rows => (JsonNode)new JsonArray([.. rows.GroupBy(r => r.WhoId).Select(g => (JsonNode)$"{g.Key} {g.First().Who} ({g.First().Type}): {g.Count()} rows, {string.Join("; ", g.Select(r => r.Title).Distinct(StringComparer.Ordinal).Take(3))}")]));
        return new JsonObject
        {
            ["things_in_more_than_one_paragraph"] = sets.Count,
            ["held_by_one_who"] = oneWho,
            ["share_held_by_one_who"] = sets.Count == 0 ? 0 : Math.Round((double)oneWho / sets.Count, 4),
            ["rows_in_them"] = rowsIn,
            ["share_of_rows_under_the_largest_who"] = rowsIn == 0 ? 0 : Math.Round((double)underLargest / rowsIn, 4),
            ["split_examples"] = new JsonArray([.. split]),
        };
    }

    /// <summary>A read's figures: pieces, rows, whos, known whos named by id, possible matches, cost, naming.</summary>
    internal static JsonObject Figures(Notepad notepad, Reading reading, int paragraphs)
    {
        var rows = notepad.Rows;
        var firstPiece = rows.GroupBy(r => r.WhoId).ToDictionary(g => g.Key, g => g.First().Piece, StringComparer.Ordinal);
        return new JsonObject
        {
            ["paragraphs"] = paragraphs,
            ["pieces_read"] = reading.Pieces,
            ["pieces_failed"] = reading.Failed,
            ["rows"] = rows.Count,
            ["rows_per_paragraph"] = paragraphs == 0 ? 0 : Math.Round((double)rows.Count / paragraphs, 2),
            ["paragraphs_with_no_row"] = notepad.Rows.Select(r => r.Paragraph).Distinct(StringComparer.Ordinal).Count() is var with ? paragraphs - with : 0,
            ["whos"] = notepad.Whos.Count,
            ["rows_of_a_who_made_in_an_earlier_piece"] = rows.Count(r => firstPiece[r.WhoId] < r.Piece),
            ["rows_with_a_possible_match"] = rows.Count(r => r.MayBe.Count > 0),
            ["quotes_not_in_their_paragraph"] = rows.Count(r => !r.QuoteFound),
            ["cost"] = Math.Round(reading.Cost, 4),
            ["cost_per_paragraph"] = paragraphs == 0 ? 0 : Math.Round(reading.Cost / paragraphs, 6),
            ["naming"] = Naming(notepad),
        };
    }

    /// <summary>The rows as a tab-separated file a spreadsheet opens, one row per line, with the who each is after merges.</summary>
    internal static async Task WriteRowsAsync(Notepad notepad, string file, CancellationToken ct)
    {
        static string Cell(string text) => text.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
        var lines = new List<string> { "row\twho\ttype\twho_id\twho_after_merge\tname_after_merge\twhat\tnames\twhen\twhen_iso\twhen_anchor\twhere\twhere_place\twhere_anchor\ttitle\tparagraph\tquote\tkeys\taliases\tmay_be\tpruned\treader_keys" };
        lines.AddRange(notepad.Rows.Select(r => string.Join('\t', new[]
        {
            r.Id, r.Who, r.Type, r.WhoId, notepad.Resolve(r.WhoId), notepad.Who(r.WhoId).Name, r.What, string.Join("; ", r.Names),
            r.When, r.WhenIso, r.WhenAnchor, r.Where, r.WherePlace, r.WhereAnchor, r.Title, r.Paragraph, r.Quote,
            string.Join("; ", r.Keys), string.Join("; ", r.Aliases), string.Join("; ", r.MayBe), r.Pruned ?? "", string.Join("; ", r.Extra),
        }.Select(Cell))));
        await File.WriteAllLinesAsync(file, lines, ct);
    }

    /// <summary>Merges drawn with a fixed seed, each with both sides' names, titles and first facts, for reading by hand.</summary>
    internal static JsonArray MergesToRead(Notepad notepad, int take)
    {
        var merges = notepad.Merges.ToArray();
        new Random(Seed).Shuffle(merges);
        JsonObject Side(string id)
        {
            var own = notepad.Rows.Where(r => r.WhoId == id).Take(3).ToList();
            return new JsonObject
            {
                ["id"] = id,
                ["names"] = new JsonArray([.. notepad.Rows.Where(r => r.WhoId == id).Select(r => r.Who).Distinct(StringComparer.Ordinal).Select(n => (JsonNode)n)]),
                ["rows"] = new JsonArray([.. own.Select(r => (JsonNode)r.Line())]),
            };
        }
        return new JsonArray([.. merges.Take(take).Select(m => (JsonNode)new JsonObject { ["how"] = m.How, ["into"] = Side(m.Into), ["from"] = Side(m.From) })]);
    }

    /// <summary>The names, as read, that the most whos still hold after merges, with how many each.</summary>
    internal static JsonArray MostSplit(Notepad notepad, int take = 10) =>
        new([.. notepad.Rows.GroupBy(r => Notepad.Normal(r.Who)).Select(g => (Name: g.First().Who, Whos: g.Select(r => notepad.Resolve(r.WhoId)).Distinct(StringComparer.Ordinal).Count(), Rows: g.Count()))
            .Where(n => n.Whos > 1).OrderByDescending(n => n.Whos).ThenByDescending(n => n.Rows).ThenBy(n => n.Name, StringComparer.Ordinal).Take(take)
            .Select(n => (JsonNode)new JsonObject { ["name"] = n.Name, ["whos"] = n.Whos, ["rows"] = n.Rows })]);

    /// <summary>Rows whose when or where is relative (it names an anchor) or worded without a standard form, as read.</summary>
    internal static JsonObject Relative(Notepad notepad, int take = 15)
    {
        static JsonNode Show(NoteRow r, bool when) => when
            ? $"{r.Id}: when \"{r.When}\" iso \"{r.WhenIso}\" anchor \"{r.WhenAnchor}\" | {r.Who}: {r.What} | {r.Title}"
            : $"{r.Id}: where \"{r.Where}\" place \"{r.WherePlace}\" anchor \"{r.WhereAnchor}\" | {r.Who}: {r.What} | {r.Title}";
        var rows = notepad.Rows;
        return new JsonObject
        {
            ["rows_with_when"] = rows.Count(r => r.When.Length > 0),
            ["when_with_iso"] = rows.Count(r => r.WhenIso.Length > 0),
            ["when_relative"] = rows.Count(r => r.WhenAnchor.Length > 0),
            ["when_worded_only"] = rows.Count(r => r.When.Length > 0 && r.WhenIso.Length == 0 && r.WhenAnchor.Length == 0),
            ["rows_with_where"] = rows.Count(r => r.Where.Length > 0),
            ["where_with_place"] = rows.Count(r => r.WherePlace.Length > 0),
            ["where_relative"] = rows.Count(r => r.WhereAnchor.Length > 0),
            ["where_worded_only"] = rows.Count(r => r.Where.Length > 0 && r.WherePlace.Length == 0 && r.WhereAnchor.Length == 0),
            ["iso_not_iso"] = rows.Count(r => r.WhenIso.Length > 0 && !IsIso(r.WhenIso)),
            ["when_relative_examples"] = new JsonArray([.. rows.Where(r => r.WhenAnchor.Length > 0).Take(take).Select(r => Show(r, true))]),
            ["when_worded_only_examples"] = new JsonArray([.. rows.Where(r => r.When.Length > 0 && r.WhenIso.Length == 0 && r.WhenAnchor.Length == 0).Take(take).Select(r => Show(r, true))]),
            ["where_relative_examples"] = new JsonArray([.. rows.Where(r => r.WhereAnchor.Length > 0).Take(take).Select(r => Show(r, false))]),
            ["where_worded_only_examples"] = new JsonArray([.. rows.Where(r => r.Where.Length > 0 && r.WherePlace.Length == 0 && r.WhereAnchor.Length == 0).Take(take).Select(r => Show(r, false))]),
        };
    }

    /// <summary>Whether a when's standard form is ISO 8601 as the reader is asked for it: a year, year and month, a day, or two of them as a range.</summary>
    internal static bool IsIso(string iso) =>
        iso.Split('/').All(p => System.Text.RegularExpressions.Regex.IsMatch(p.Trim(), @"^-?\d{4}(-\d{2}(-\d{2})?)?$"));

    /// <summary>Whether a row states <paramref name="answer"/> in its fields (not its quote): every word of it, or the whole of it.</summary>
    internal static bool States(NoteRow row, string answer)
    {
        var text = Notepad.Normal($"{row.Who} {string.Join(' ', row.Aliases)} {row.What} {string.Join(' ', row.Names)} {row.When} {row.WhenIso} {row.Where} {row.WherePlace}");
        var words = text.Split(' ').ToHashSet(StringComparer.Ordinal);
        var normal = Notepad.Normal(answer);
        return normal.Length > 0 && (text.Contains(normal, StringComparison.Ordinal) || normal.Split(' ').All(words.Contains));
    }

    /// <summary>MuSiQue's answer normalization: lower case, no punctuation, no articles, single spaces.</summary>
    internal static string AnswerNormal(string text)
    {
        var lower = new string([.. text.ToLowerInvariant().Where(c => !char.IsPunctuation(c) && !char.IsSymbol(c))]);
        return string.Join(' ', lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w is not ("a" or "an" or "the")));
    }

    /// <summary>Token F1 of an answer against the gold answer and its aliases, the best of them, as MuSiQue's script scores it.</summary>
    internal static double F1(string predicted, IEnumerable<string> golds) => golds.Max(gold =>
    {
        var (p, g) = (AnswerNormal(predicted).Split(' ', StringSplitOptions.RemoveEmptyEntries), AnswerNormal(gold).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var common = p.GroupBy(w => w).Sum(w => Math.Min(w.Count(), g.Count(x => x == w.Key)));
        if (common == 0)
            return 0;
        var (precision, recall) = ((double)common / p.Length, (double)common / g.Length);
        return 2 * precision * recall / (precision + recall);
    });

    internal static bool Exact(string predicted, IEnumerable<string> golds) => golds.Any(g => AnswerNormal(g) == AnswerNormal(predicted));

    /// <summary>
    /// Why a search's path misses a supporting paragraph, for the first hop (in the question's order) whose paragraph is
    /// not on it: no row of that paragraph kept states the hop's answer; one did and was shown and not picked; the search
    /// answered before reaching it; or it was never shown.
    /// </summary>
    internal static string Cause(Musique.Question question, NoteSearch.Found found, Notepad notepad)
    {
        var onPath = found.Path.Select(r => r.Paragraph).ToHashSet(StringComparer.Ordinal);
        var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
        var hop = question.Decomposition.FirstOrDefault(h => h.SupportIdx is { } idx && byIdx.ContainsKey(idx) && !onPath.Contains(Musique.Key(byIdx[idx])));
        if (hop is null)
            return "a supporting paragraph no hop names";
        var paragraph = Musique.Key(byIdx[hop.SupportIdx!.Value]);
        var fact = notepad.Rows.Where(r => r.Pruned is null && r.Paragraph == paragraph && States(r, hop.Answer)).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        if (fact.Count == 0)
            return "no row for the fact";
        if (found.Steps.Any(s => s.Shown.Any(fact.Contains)))
            return "a wrong row picked";
        return found.Stop == "answer" ? "stopped early" : "the row not found by the lookup";
    }

    /// <summary>The card's spend so far: the recorded cost of every reply in the cache.</summary>
    internal static decimal Ledger(string cacheFile) => MusiqueTags.ReadCache(cacheFile).Values.Sum(o => (decimal?)o["cost"] ?? 0);

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, string stage, string? mode, CancellationToken ct)
    {
        if (stage is not ("probe" or "compare" or "pool"))
            throw new ArgumentException($"notes runs probe, compare or pool <cold|sticky>, not '{stage}'");
        if (stage == "pool" && mode is not ("cold" or "sticky"))
            throw new ArgumentException("notes pool takes the reading chosen by compare: cold or sticky");
        var root = Path.GetDirectoryName(directory)!;
        var ids = Musique.SampleIds(Musique.SpikeSampleFile);
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), ids, answerable: true);
        var pool = Musique.Pool(questions);
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "notes"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var before = Ledger(cacheFile);
        var cap = Math.Min(maxCost, CardCap - before);
        var limit = Qa.Limit(Math.Max(cap, 0));
        var model = new NoteCache(role.Create(limit), cacheFile);
        var titles = pool.GroupBy(p => p.Tags["title"]).ToList();
        var result = role.Describe();
        result["stage"] = stage;
        result["max_cost"] = maxCost;
        result["card_spend_before"] = Math.Round(before, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["pool"] = new JsonObject
        {
            ["questions"] = questions.Count,
            ["paragraphs"] = pool.Count,
            ["titles"] = titles.Count,
            ["titles_with_more_than_one_paragraph"] = titles.Count(t => t.Count() > 1),
            ["paragraphs_under_such_titles"] = titles.Where(t => t.Count() > 1).Sum(t => t.Count()),
            ["piece_tokens"] = PieceTokens,
            ["pieces"] = Pieces(pool).Count,
            ["history_tokens"] = HistoryTokens,
        };

        if (stage == "compare")
        {
            var many = titles.Where(t => t.Count() > 1).SelectMany(t => t).ToList();
            var single = titles.Where(t => t.Count() == 1).SelectMany(t => t).OrderBy(p => p.Tags["title"], StringComparer.Ordinal).ToList();
            var slice = many.Concat(single.Take(Math.Max(0, CompareParagraphs - many.Count))).ToList();
            var lanes = Lanes(Pieces(slice), 4);
            result["slice"] = new JsonObject { ["paragraphs"] = slice.Count, ["of_titles_with_more_than_one"] = many.Count, ["pieces"] = lanes.Sum(l => l.Count), ["lanes"] = lanes.Count };
            foreach (var sticky in new[] { false, true })
            {
                var notepad = new Notepad();
                var reading = await ReadAsync(notepad, lanes, sticky, model, ct);
                result[sticky ? "sticky" : "cold"] = Figures(notepad, reading, slice.Count);
                if (reading.Stopped is not null)
                    result["stopped"] = reading.Stopped;
                await WriteRowsAsync(notepad, Path.Combine(root, $"notes-compare-{(sticky ? "sticky" : "cold")}-rows.tsv"), ct);
                if (reading.Stopped is not null)
                    break;
            }
        }
        else
        {
            var searched = stage == "probe" ? [.. ProbeQuestions.Select(i => questions[i])] : questions;
            var paragraphs = pool;
            if (stage == "probe")
                paragraphs = ProbePool(pool, searched);
            var sticky = stage == "probe" || mode == "sticky";
            var lanes = Lanes(Pieces(paragraphs), stage == "probe" ? 2 : 8);
            var notepad = new Notepad();
            var reading = await ReadAsync(notepad, lanes, sticky, model, ct);
            result["reading"] = sticky ? "sticky" : "cold";
            result["read"] = Figures(notepad, reading, paragraphs.Count);
            if (reading.Stopped is not null || reading.Failed > 0)
                result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no end of reading or search";
            else
            {
                result["end_of_reading"] = await EndOfReadingAsync(notepad, model, ct);
                result["merges_to_read"] = MergesToRead(notepad, MergeSample);
                result["most_split_names"] = MostSplit(notepad);
                result["relative"] = Relative(notepad);
                if (result["end_of_reading"]!["stopped"] is null)
                    result["search"] = await SearchAsync(directory, searched, ids.Take(MusiqueSpike.Failing).ToHashSet(StringComparer.Ordinal), paragraphs, notepad, model, stage == "pool", ct);
            }
            await WriteRowsAsync(notepad, Path.Combine(root, $"notes-{stage}-rows.tsv"), ct);
            if (stage == "probe")
            {
                var readPer = reading.Cost / paragraphs.Count;
                var settlePer = ((decimal?)result["end_of_reading"]?["settle_cost"] ?? 0) / paragraphs.Count;
                var searchPer = ((decimal?)result["search"]?["notes"]?["cost"] ?? 0) / searched.Count;
                var projected = readPer * (pool.Count + 2 * CompareParagraphs) + settlePer * pool.Count + searchPer * ids.Count + 0.02m;
                result["projection"] = new JsonObject
                {
                    ["read_per_paragraph"] = Math.Round(readPer, 6),
                    ["settle_per_paragraph"] = Math.Round(settlePer, 6),
                    ["search_per_question"] = Math.Round(searchPer, 6),
                    ["projected_rest_of_card"] = Math.Round(projected, 4),
                    ["rule"] = "reading per paragraph x (the pool + the slice twice) + settling per paragraph x the pool + search per question x 40 + 0.02 for hybrid's answers",
                };
            }
        }
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(Ledger(cacheFile), 4);
        return result;
    }

    /// <summary>
    /// The pool's reading, end of reading and search replayed from the cache with the reader's own keys in the lookup,
    /// as they were asked (no call is made: a request not in the cache fails), each who's look-ups counted as it is
    /// read; then what leaving those keys out changes for the reading's and the search's look-ups; then the notepad and
    /// the 40 written as text to <paramref name="folder"/> (<see cref="NotesText"/>), read back and written again to
    /// check both writes are the same.
    /// </summary>
    public static async Task<JsonObject> ExportAsync(string directory, string folder, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var ids = Musique.SampleIds(Musique.SpikeSampleFile);
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), ids, answerable: true);
        var pool = Musique.Pool(questions);
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "notes"));
        var missed = new CacheOnly();
        var model = new NoteCache(missed, cacheFile);
        var notepad = new Notepad { ReaderKeys = true };
        var reading = await ReadAsync(notepad, Lanes(Pieces(pool), 8), sticky: true, model, ct);
        var result = new JsonObject { ["cache"] = Path.GetFileName(cacheFile), ["read"] = Figures(notepad, reading, pool.Count) };
        if (reading.Failed > 0 || missed.Misses > 0)
            throw new InvalidOperationException($"the reading asked {missed.Misses} requests the cache does not hold: it is not the cached reading");
        result["end_of_reading"] = await EndOfReadingAsync(notepad, model, ct);
        if (missed.Misses > 0)
            throw new InvalidOperationException($"the end of reading asked {missed.Misses} requests the cache does not hold");

        var found = new List<NoteSearch.Found>();
        foreach (var question in questions)
            found.Add(await new NoteSearch(notepad, model).SearchAsync(question.Text, ct));
        if (missed.Misses > 0)
            throw new InvalidOperationException($"the search asked {missed.Misses} requests the cache does not hold");
        var search = new NoteSearch(notepad, model);
        var (lookUps, otherRows, lost, gained, stepsOtherwise, picksNotShown) = (0, 0, 0, 0, 0, 0);
        var changedKeys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var f in found)
        {
            var path = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in f.Steps)
            {
                foreach (var key in step.Keys)
                {
                    lookUps++;
                    var (with, without) = (notepad.Find(key, readerKeys: true).Select(r => r.Id).ToHashSet(StringComparer.Ordinal), notepad.Find(key, readerKeys: false).Select(r => r.Id).ToHashSet(StringComparer.Ordinal));
                    if (with.SetEquals(without))
                        continue;
                    otherRows++;
                    changedKeys.Add(Notepad.Normal(key));
                    lost += with.Except(without).Count();
                    gained += without.Except(with).Count();
                }
                notepad.ReaderKeys = false;
                var shown = search.Rank(step.Keys, step.Hop, path).Select(r => r.Id).ToList();
                notepad.ReaderKeys = true;
                if (!shown.SequenceEqual(step.Shown))
                    stepsOtherwise++;
                if (step.Pick.Length > 0 && !shown.Contains(step.Pick))
                    picksNotShown++;
                if (step.Pick.Length > 0)
                    path.Add(step.Pick);
            }
        }
        notepad.ReaderKeys = false;
        result["search_replayed"] = new JsonObject
        {
            ["questions"] = found.Count,
            ["requests_not_in_the_cache"] = missed.Misses,
            ["complete"] = questions.Select((q, i) => q.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).All(found[i].Path.Select(r => r.Paragraph).Contains)).Count(c => c),
            ["steps"] = found.Sum(f => f.Steps.Count),
        };
        result["without_reader_keys"] = new JsonObject
        {
            ["rows_with_reader_keys"] = notepad.Rows.Count(r => r.Extra.Count > 0),
            ["reader_keys_not_among_the_fields"] = notepad.Rows.Sum(r => r.KeysWithExtra.Count - r.Keys.Count),
            ["pieces_read"] = reading.Pieces,
            ["pieces_shown_other_whos"] = notepad.PiecesShownOtherwise,
            ["search_look_ups"] = lookUps,
            ["search_look_ups_finding_other_rows"] = otherRows,
            ["rows_no_longer_found"] = lost,
            ["rows_found_instead"] = gained,
            ["keys_finding_other_rows"] = changedKeys.Count,
            ["steps_shown_other_rows"] = stepsOtherwise,
            ["steps"] = found.Sum(f => f.Steps.Count),
            ["picks_no_longer_shown"] = picksNotShown,
            ["picks"] = found.Sum(f => f.Steps.Count(s => s.Pick.Length > 0)),
            ["keys_examples"] = new JsonArray([.. changedKeys.Take(20).Select(k => (JsonNode)k)]),
        };

        await NotesText.WriteAsync(folder, notepad, questions, ct);
        var (back, backQuestions) = NotesText.Read(folder);
        var again = Path.Combine(root, "notes-text-read-back");
        if (Directory.Exists(again))
            Directory.Delete(again, recursive: true);
        await NotesText.WriteAsync(again, back, backQuestions, ct);
        var files = Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal).ToList();
        var differ = files.Where(f => !File.Exists(Path.Combine(again, f)) || File.ReadAllText(Path.Combine(folder, f)) != File.ReadAllText(Path.Combine(again, f))).ToList();
        var onlyAgain = Directory.GetFiles(again, "*.txt", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(again, f)).Count(f => !files.Contains(f));
        result["text"] = new JsonObject
        {
            ["folder"] = folder,
            ["files"] = files.Count,
            ["articles"] = files.Count(f => f.StartsWith(NotesText.ArticlesFolder, StringComparison.Ordinal)),
            ["rows"] = back.Rows.Count,
            ["whos"] = NotesText.Whos(back).Count,
            ["questions"] = backQuestions.Count,
            ["files_written_otherwise_after_reading_back"] = differ.Count + onlyAgain,
            ["questions_read_back_the_same"] = JsonSerializer.Serialize(backQuestions) == JsonSerializer.Serialize(questions),
        };

        var shares = NotesText.Shares(notepad);
        JsonNode Who(NoteWho w)
        {
            var its = shares.GetValueOrDefault(w.Id) ?? [];
            return new JsonObject
            {
                ["who"] = $"{w.Id} {w.Name} ({w.Type})",
                ["look_ups"] = w.LookedUpIn.Count,
                ["look_ups_by_name"] = w.LookedUpByName.Count,
                ["looked_up_from_titles"] = w.LookedUpFrom.Count,
                ["in_titles"] = its.Count,
                ["top_shares"] = new JsonArray([.. its.Take(3).Select(s => (JsonNode)$"{s.Title}: {s.Rows} of {s.OfRows}")]),
            };
        }
        var whos = NotesText.Whos(notepad);
        result["most_looked_up"] = new JsonArray([.. whos.Take(10).Select(Who)]);
        result["most_looked_up_by_name"] = new JsonArray([.. whos.OrderByDescending(w => w.LookedUpByName.Count).Take(10).Select(Who)]);
        result["in_most_titles"] = new JsonArray([.. whos.OrderByDescending(w => shares.GetValueOrDefault(w.Id)?.Count ?? 0).Take(10).Select(Who)]);
        return result;
    }

    /// <summary>The probe's paragraphs: the supporting paragraphs of <see cref="ProbeQuestions"/>, then their others in turn, up to <see cref="ProbeParagraphs"/>.</summary>
    internal static List<BenchDocument> ProbePool(IReadOnlyList<BenchDocument> pool, IReadOnlyList<Musique.Question> searched)
    {
        var byKey = pool.ToDictionary(p => p.Source, StringComparer.Ordinal);
        var keys = searched.SelectMany(q => q.Paragraphs.Where(p => p.IsSupporting)).Select(Musique.Key).Distinct(StringComparer.Ordinal).ToList();
        var others = searched.Select(q => q.Paragraphs.Where(p => !p.IsSupporting).Select(Musique.Key).ToList()).ToList();
        for (var i = 0; keys.Count < ProbeParagraphs && i < 20; i++)
            foreach (var list in others)
                if (i < list.Count && keys.Count < ProbeParagraphs && !keys.Contains(list[i]))
                    keys.Add(list[i]);
        return [.. keys.Select(k => byKey[k])];
    }

    /// <summary>
    /// A linked reading (<see cref="NoteReader.LinkedPrompt"/>): each name a row gives is returned as a who, a known one
    /// by its id or a new one, so a row names whos by id. Read sticky as the pool was (<c>probe</c>: the probe's 30
    /// paragraphs in two sessions; <c>pool</c>: the 730 in eight), the end of reading as for the notes, then the notepad,
    /// the questions and the tree (<see cref="NoteTree"/>) written to <paramref name="folder"/>, read back and written
    /// again to check both writes are the same. Replies are cached in their own file (<c>notes-linked</c>), whose spend
    /// counts with the tree bench's towards <see cref="CardCap"/>; the notes runs' cache is not read.
    /// </summary>
    public static async Task<JsonObject> LinkedAsync(string directory, string stage, string folder, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "pool"))
            throw new ArgumentException($"notes linked runs probe or pool, not '{stage}'");
        var root = Path.GetDirectoryName(directory)!;
        var ids = Musique.SampleIds(Musique.SpikeSampleFile);
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), ids, answerable: true);
        var pool = Musique.Pool(questions);
        var role = ModelRole.Read(ModelRole.Answering);
        string Cache(string name) => Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, name));
        var cacheFile = Cache("notes-linked");
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        decimal Spent() => Ledger(cacheFile) + Ledger(Cache("notes-tree"));
        var before = Spent();
        var cap = Math.Min(maxCost, CardCap - before);
        var limit = Qa.Limit(Math.Max(cap, 0));
        var model = new NoteCache(role.Create(limit), cacheFile);
        var searched = stage == "probe" ? [.. ProbeQuestions.Select(i => questions[i])] : questions;
        var paragraphs = stage == "probe" ? ProbePool(pool, searched) : pool;
        var notepad = new Notepad();
        var reading = await ReadAsync(notepad, Lanes(Pieces(paragraphs), stage == "probe" ? 2 : 8), sticky: true, model, ct, linked: true);
        var result = role.Describe();
        result["stage"] = stage;
        result["card_spend_before"] = Math.Round(before, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["read"] = Figures(notepad, reading, paragraphs.Count);
        result["names_as_read"] = new JsonObject
        {
            ["names"] = notepad.Rows.Sum(r => r.Names.Count),
            ["linked"] = new JsonObject(notepad.NameLinks.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))),
            ["whos_made_for_a_name"] = notepad.Whos.Count(w => w.Named && notepad.Rows.All(r => r.WhoId != w.Id)),
        };
        if (reading.Stopped is not null || reading.Failed > 0)
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no end of reading";
        else
        {
            result["end_of_reading"] = await EndOfReadingAsync(notepad, model, ct);
            result["merges_to_read"] = MergesToRead(notepad, MergeSample);
            // The probe's questions are not written: their paragraphs are not all read.
            await NotesText.WriteAsync(folder, notepad, stage == "probe" ? [] : questions, ct);
            await NoteTree.Build(notepad).WriteAsync(folder, notepad, ct);
            var (back, backQuestions) = NotesText.Read(folder);
            var again = Path.Combine(root, $"{Path.GetFileName(folder)}-read-back");
            if (Directory.Exists(again))
                Directory.Delete(again, recursive: true);
            await NotesText.WriteAsync(again, back, backQuestions, ct);
            await NoteTree.Read(folder).WriteAsync(again, back, ct);
            var files = Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).ToList();
            result["text"] = new JsonObject
            {
                ["folder"] = folder,
                ["files"] = files.Count,
                ["files_written_otherwise_after_reading_back"] = files.Count(f => !File.Exists(Path.Combine(again, f)) || File.ReadAllText(Path.Combine(folder, f)) != File.ReadAllText(Path.Combine(again, f))),
                ["tree_whos"] = NoteTree.Read(folder).Whos.Count(),
            };
            result["links"] = NoteBench.LinksOf(folder);
        }
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(Spent(), 4);
        if (stage == "probe")
        {
            var readPer = reading.Cost / paragraphs.Count;
            var settlePer = ((decimal?)result["end_of_reading"]?["settle_cost"] ?? 0) / paragraphs.Count;
            result["projection"] = new JsonObject
            {
                ["read_per_paragraph"] = Math.Round(readPer, 6),
                ["settle_per_paragraph"] = Math.Round(settlePer, 6),
                ["projected_pool"] = Math.Round((readPer + settlePer) * pool.Count, 4),
                ["rule"] = "reading and settling per paragraph x the pool's 730",
            };
        }
        return result;
    }

    /// <summary>
    /// The questions a reading of mentions is tried on: six whose links the notes did not join for a thing written two
    /// ways or a mention that was no who, two whose two things of one name stay apart, and two whose links are all joined.
    /// </summary>
    public static readonly string[] MentionQuestions =
    [
        "2hop__16581_16569", "2hop__2299_1783", "2hop__278022_71701", "2hop__822113_91104", "3hop1__140786_2053_5289", "2hop__286621_84856",
        "3hop1__390673_228453_86925", "4hop1__93601_46196_497223_15840",
        "3hop1__857_846_7794", "4hop1__842143_153080_159767_81096",
    ];

    /// <summary>The spend of a reading of mentions, all its runs together, at which no further call is made.</summary>
    public const decimal MentionsCap = 0.50m;

    /// <summary>
    /// A reading of mentions (<see cref="NoteReader.MentionsPrompt"/>) of the paragraphs of <see cref="MentionQuestions"/>
    /// (<c>probe</c>: the first question's alone), sticky in two sessions, no who joined by its name alone
    /// (<see cref="Notepad.JoinsWhosNotShown"/>); the end of reading is the review of each article
    /// (<see cref="ReviewAsync"/>) and the prune; the notes written as text to <paramref name="folder"/>, and the row
    /// tree's walk of the questions' links (<see cref="RowTree.WalkAsync"/>) beside the same walk over the notes text
    /// in <paramref name="before"/>. Replies are cached in their own file (<c>notes-mentions</c>), whose spend counts
    /// towards <see cref="MentionsCap"/>.
    /// </summary>
    public static async Task<JsonObject> MentionsAsync(string directory, string stage, string folder, string before, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "ten"))
            throw new ArgumentException($"notes mentions runs probe or ten, not '{stage}'");
        var root = Path.GetDirectoryName(directory)!;
        var ids = stage == "probe" ? MentionQuestions[..1] : MentionQuestions;
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), ids, answerable: true);
        var pool = Musique.Pool(questions);
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "notes-mentions"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var spentBefore = Ledger(cacheFile);
        var cap = Math.Min(maxCost, MentionsCap - spentBefore);
        var limit = Qa.Limit(Math.Max(cap, 0));
        var model = new NoteCache(role.Create(limit), cacheFile);
        var notepad = new Notepad { JoinsWhosNotShown = false };
        var pieces = new List<JsonObject>();
        var lanes = Lanes(Pieces(pool), 2);
        var reading = await ReadAsync(notepad, lanes, sticky: true, model, ct, mentions: true, shownLog: pieces);
        var result = role.Describe();
        result["stage"] = stage;
        result["questions"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["pieces"] = lanes.Sum(l => l.Count);
        result["read"] = Figures(notepad, reading, pool.Count);
        result["names_as_read"] = new JsonObject
        {
            ["names"] = notepad.Rows.Sum(r => r.Names.Count),
            ["linked"] = new JsonObject(notepad.NameLinks.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))),
            ["whos_made_for_a_name"] = notepad.Whos.Count(w => w.Named && notepad.Rows.All(r => r.WhoId != w.Id)),
            ["whos_with_a_note"] = notepad.Whos.Count(w => w.Notes.Count > 0),
            ["whos_noted_may_be_another"] = notepad.Whos.Count(w => w.MayBe.Count > 0),
        };
        result["relative"] = Relative(notepad);
        if (reading.Stopped is not null || reading.Failed > 0)
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no end of reading";
        else
        {
            var review = await ReviewAsync(notepad, model, ct);
            notepad.Prune();
            review["rows_pruned"] = notepad.Rows.Count(r => r.Pruned is not null);
            // A relation's row is added before the prune, which can mark it as it marks any row.
            review["related_kept_as_rows"] = notepad.Rows.Count(r => r.Piece == 0 && r.Pruned is null);
            review["whos_kept"] = notepad.WhoCount(keptOnly: true);
            result["end_of_reading"] = review;
            if (review["stopped"] is null)
            {
                await NotesText.WriteAsync(folder, notepad, questions, ct);
                var after = await RowTree.WalkAsync(folder, ct);
                var walkedBefore = NotesText.Read(before).Questions.Where(q => ids.Contains(q.Id)).ToList();
                var earlier = RowTree.Build(before).Walk(walkedBefore);
                result["walk_before"] = earlier;
                result["walk_after"] = after["walk"]!.DeepClone();
                result["tree_after"] = after["shape"]!.DeepClone();
                result["per_question"] = PerQuestion(questions, earlier, after["walk"]!.AsObject(), walkedBefore.Select(q => q.Id).ToHashSet(StringComparer.Ordinal));
            }
        }
        result["reading_pieces"] = new JsonArray([.. pieces]);
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(Ledger(cacheFile), 4);
        if (stage == "probe")
        {
            var all = Musique.Pool(Musique.Read(Path.Combine(directory, Musique.AnswerableFile), MentionQuestions, answerable: true)).Count;
            var per = (reading.Cost + ((decimal?)result["end_of_reading"]?["cost"] ?? 0)) / pool.Count;
            result["projection"] = new JsonObject
            {
                ["per_paragraph"] = Math.Round(per, 6),
                ["paragraphs_of_the_ten"] = all,
                ["projected_ten"] = Math.Round(per * all, 4),
                ["rule"] = "reading and review per paragraph x the ten questions' paragraphs",
            };
        }
        return result;
    }

    public const string ArticlePrompt = """
        You are shown the entries noted from one encyclopedia article, each a thing its rows name: its id, name, type, other names, what it is in this article, the paragraph and the words naming it, and the entries the reader noted it may be; then the article's rows, each a fact about an entry, naming other entries by id.

        Say which entries are one and the same thing: return groups of two or more ids that are one thing (Mu'awiyah and Muawiyah; Dario Mwangi, the police officer and Captain Dario when the rows show they are one man); leave out an entry that is on its own. Two things that are only related are not one: a show and its host, a company and the drink named for it, a city and the state of the same name, a part and the whole. Judge from what each is and from the rows, not from the names alone.
        """;

    public const string AllPrompt = """
        You are shown entries noted from encyclopedia articles, each a thing the article's rows name, after the entries of each article that are one thing were made one: each with its id, name, type, other names, what it is in its article, and the article.

        The same thing is often an entry of several articles (the United States; a television network; a person written two ways). One name can also be two things in two articles (NBA, the basketball league, in one; NBA, the Northcote Business Association, in another). Return the groups of two or more ids that are one and the same thing; leave out an entry that is on its own. Things that only share a name or are only related are not one: a show and its host, a company and the drink named for it, a city and the state of the same name, a league and a game named for it. Judge from what each is and its article, not from the names alone.
        """;

    /// <summary>The entries over all articles shown in one call, at most, in tokens (four characters a token), well within
    /// claude-haiku-5-5's window of a million; more are split by size alone, in the list's order.</summary>
    public const int AllTokens = 400_000;

    /// <summary>The output a call of the step over all may give, at most: its groups, and the thinking before them.</summary>
    public const int AllOutputTokens = 64_000;

    /// <summary>The ids of a reply's groups of two or more ids among <paramref name="shown"/>; null when it holds none to read.</summary>
    /// <remarks>An id written without its letter (<c>3944</c> for <c>w3944</c>) is the shown id it numbers.</remarks>
    internal static List<IReadOnlyList<string>>? SameGroups(string? reply, IReadOnlySet<string> shown)
    {
        string Shown(string id) => !shown.Contains(id) && id.Length > 0 && id.All(char.IsAsciiDigit) && shown.Contains($"w{id}") ? $"w{id}" : id;
        var text = reply ?? "";
        var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
        try
        {
            return start >= 0 && end > start && JsonNode.Parse(text[start..(end + 1)])?["groups"] is JsonArray found
                ? [.. found.Select(g => (IReadOnlyList<string>)[.. (g?["ids"] as JsonArray ?? []).Select(x => Shown(x?.ToString().Trim() ?? "")).Where(shown.Contains).Distinct(StringComparer.Ordinal)]).Where(g => g.Count > 1)]
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A reading of entries' figures: entries with what they are and their quotes, those no row gives, and the
    /// rows' places and anchors.</summary>
    internal static JsonObject EntriesAsRead(Notepad notepad, IReadOnlyList<NoteWho> asRead) => new()
    {
        ["entries"] = asRead.Count,
        ["entries_with_what_it_is"] = asRead.Count(w => w.Notes.Count > 0),
        ["entries_with_a_quote"] = asRead.Count(w => w.Quote.Length > 0),
        ["quotes_not_in_their_paragraph"] = asRead.Count(w => w.Quote.Length > 0 && !Notepad.QuoteIn(notepad.Paragraphs[w.Paragraph].Text, w.Quote)),
        ["entries_no_row_gives"] = asRead.Count(w => !notepad.Rows.Any(r => r.EntryIds.Contains(w.Id))),
        ["entries_noted_may_be_another"] = asRead.Count(w => w.MayBe.Count > 0),
        ["ids_not_among_the_entries"] = notepad.EntriesNotGiven,
        ["rows_with_a_place"] = notepad.Rows.Count(r => r.WherePlaceId.Length > 0),
        ["rows_with_a_where_anchor"] = notepad.Rows.Count(r => r.WhereAnchorId.Length > 0),
        ["rows_with_a_when_anchor"] = notepad.Rows.Count(r => r.WhenAnchorId.Length > 0),
    };

    /// <summary>The live whos, after merges: entries left.</summary>
    internal static int Entries(Notepad notepad) => notepad.Whos.Count(w => w.MergedInto is null);

    /// <summary>
    /// The first step of the end of reading of entries: each article's entries, with its rows, shown to the model in one
    /// call (<see cref="Notepad.ArticleText"/>), and each group it returns made one who (<c>article</c>). An article with
    /// fewer than two entries is not asked. No name is compared by code.
    /// </summary>
    /// <remarks><paramref name="outputTokens"/>: what a reply may write, at most, when not the model's default.</remarks>
    internal static async Task<JsonObject> ClusterArticlesAsync(Notepad notepad, IAgentModel model, CancellationToken ct, int parallel = Parallel, int? outputTokens = null)
    {
        var before = (Entries(notepad), notepad.Merges.Count);
        var articles = notepad.Whos.Where(w => w.MergedInto is null && w.Title.Length > 0).GroupBy(w => w.Title)
            .Where(g => g.Count() > 1).Select(g => (Title: g.Key, Shown: g.Select(w => w.Id).ToHashSet(StringComparer.Ordinal)))
            .OrderBy(a => a.Title, StringComparer.Ordinal).ToList();
        var replies = await Qa.AskAllAsync(articles, model, parallel, a => new JsonObject { ["title"] = a.Title }, async (m, a) =>
        {
            var response = await m.GenerateAsync(new AgentRequest
            {
                SystemPrompt = ArticlePrompt,
                Messages = [AgentMessage.User(notepad.ArticleText(a.Title))],
                ResponseFormat = new AgentResponseFormat("groups", SettleSchema),
                MaxOutputTokens = outputTokens,
            }, ct);
            return new JsonObject { ["title"] = a.Title, ["reply"] = response.Text, ["cost"] = response.Usage?.Cost ?? 0 };
        }, ct);
        var log = new JsonArray();
        var notRead = 0;
        for (var i = 0; i < articles.Count; i++)
        {
            var groups = SameGroups((string?)replies[i]?["reply"], articles[i].Shown);
            if (groups is null)
                notRead++;
            notepad.Settle(groups ?? [], "article");
            if (groups is { Count: > 0 } || replies[i]?["error"] is not null)
                log.Add(new JsonObject
                {
                    ["title"] = articles[i].Title,
                    ["entries"] = articles[i].Shown.Count,
                    ["groups"] = new JsonArray([.. (groups ?? []).Select(g => (JsonNode)string.Join(" + ", g.Select(id => $"{id} {notepad.Who(id).Name}")))]),
                    ["error"] = replies[i]?["error"]?.DeepClone(),
                    ["error_message"] = replies[i]?["error_message"]?.DeepClone(),
                });
        }
        return new JsonObject
        {
            ["articles"] = notepad.Whos.Select(w => w.Title).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Count(),
            ["articles_asked"] = articles.Count,
            ["replies_not_read"] = notRead,
            ["entries_before"] = before.Item1,
            ["merged"] = notepad.Merges.Count - before.Item2,
            ["entries_after"] = Entries(notepad),
            ["calls_failed"] = replies.Count(r => r?["error"] is not null),
            ["cost"] = replies.Sum(r => (decimal?)r?["cost"] ?? 0),
            ["stopped"] = replies.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null),
            ["articles_merged"] = log,
        };
    }

    /// <summary>The passes of the step over all, at most: each asked over the entries the passes before left.</summary>
    public const int AllPasses = 5;

    /// <summary>The merges a pass of the step over all records: <c>all</c> for the first, <c>all 2</c>, <c>all 3</c> after it.</summary>
    internal static string AllHow(int pass) => pass == 1 ? "all" : $"all {pass}";

    /// <summary>
    /// The second step of the end of reading of entries: every entry left, over all articles (<see cref="Notepad.EntryLine"/>),
    /// listed by name then article, so entries of one name sit together; the model returns the groups that are one thing,
    /// each made one who (<see cref="AllHow"/>). Asked again over the entries left until a pass merges nothing, at most
    /// <paramref name="passes"/> passes, or until a pass stops or a call fails. A pass is one call when its entries fit
    /// in <paramref name="tokens"/>; else they are split by size alone, in the same order, said in the result. Code only
    /// orders the list: no name is compared, proposed or cut by code.
    /// </summary>
    internal static async Task<JsonObject> ClusterAllAsync(Notepad notepad, IAgentModel model, CancellationToken ct, int tokens = AllTokens, int passes = AllPasses)
    {
        var before = (Entries(notepad), notepad.Merges.Count);
        var log = new JsonArray();
        var (calls, notRead, cost) = (0, 0, 0m);
        var (errors, groups) = (new JsonArray(), new JsonArray());
        string? stopped = null;
        for (var pass = 1; pass <= passes; pass++)
        {
            var one = await ClusterAllPassAsync(notepad, model, AllHow(pass), tokens, ct);
            one["pass"] = pass;
            log.Add(one);
            calls += (int)one["calls"]!;
            notRead += (int)one["replies_not_read"]!;
            cost += (decimal)one["cost"]!;
            foreach (var error in one["errors"]!.AsArray())
                errors.Add(error?.DeepClone());
            foreach (var group in one["groups_returned"]!.AsArray())
                groups.Add($"pass {pass}: {group}");
            stopped = (string?)one["stopped"];
            if (stopped is not null || one["errors"]!.AsArray().Count > 0 || (int)one["merged"]! == 0)
                break;
        }
        return new JsonObject
        {
            ["passes"] = log.Count,
            ["calls"] = calls,
            ["replies_not_read"] = notRead,
            ["errors"] = errors,
            ["entries_before"] = before.Item1,
            ["groups"] = groups.Count,
            ["merged"] = notepad.Merges.Count - before.Item2,
            ["entries_after"] = Entries(notepad),
            ["cost"] = cost,
            ["stopped"] = stopped,
            ["groups_returned"] = groups,
            ["per_pass"] = log,
        };
    }

    /// <summary>One pass of <see cref="ClusterAllAsync"/>: the entries left by name then article, its groups made one as <paramref name="how"/>.</summary>
    private static async Task<JsonObject> ClusterAllPassAsync(Notepad notepad, IAgentModel model, string how, int tokens, CancellationToken ct)
    {
        var before = (Entries(notepad), notepad.Merges.Count);
        var lines = notepad.Whos.Where(w => w.MergedInto is null)
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Title, StringComparer.Ordinal).ThenBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture))
            .Select(w => (w.Id, Line: notepad.EntryLine(w))).ToList();
        var calls = new List<List<(string Id, string Line)>>();
        foreach (var line in lines)
        {
            if (calls.Count == 0 || calls[^1].Sum(l => l.Line.Length + 1) / 4 + (line.Line.Length + 1) / 4 > tokens)
                calls.Add([]);
            calls[^1].Add(line);
        }
        var replies = await Qa.AskAllAsync(calls, model, Parallel, c => new JsonObject { ["entries"] = c.Count }, async (m, c) =>
        {
            var response = await m.GenerateAsync(new AgentRequest
            {
                SystemPrompt = AllPrompt,
                Messages = [AgentMessage.User($"Entries (id | name (type) | other names | what it is | article):\n{string.Join('\n', c.Select(l => l.Line))}")],
                ResponseFormat = new AgentResponseFormat("groups", SettleSchema),
                MaxOutputTokens = AllOutputTokens,
            }, ct);
            return new JsonObject
            {
                ["reply"] = response.Text,
                ["cost"] = response.Usage?.Cost ?? 0,
                ["input_tokens"] = response.Usage?.InputTokens,
                ["output_tokens"] = response.Usage?.OutputTokens,
                ["stop"] = response.StopReason.ToString(),
            };
        }, ct);
        var groups = new JsonArray();
        var notRead = 0;
        for (var i = 0; i < calls.Count; i++)
        {
            var same = SameGroups((string?)replies[i]?["reply"], calls[i].Select(l => l.Id).ToHashSet(StringComparer.Ordinal));
            if (same is null)
                notRead++;
            foreach (var group in same ?? [])
                groups.Add(string.Join(" + ", group.Select(id => $"{id} {notepad.Who(id).Name} ({notepad.Who(id).Title})")));
            notepad.Settle(same ?? [], how);
        }
        return new JsonObject
        {
            ["calls"] = calls.Count,
            ["split_by_size"] = calls.Count > 1,
            ["entries_per_call"] = new JsonArray([.. calls.Select(c => (JsonNode)c.Count)]),
            ["tokens_shown_per_call"] = new JsonArray([.. calls.Select(c => (JsonNode)(c.Sum(l => l.Line.Length + 1) / 4))]),
            ["input_tokens_per_call"] = new JsonArray([.. replies.Select(r => r?["input_tokens"]?.DeepClone())]),
            ["output_tokens_per_call"] = new JsonArray([.. replies.Select(r => r?["output_tokens"]?.DeepClone())]),
            ["stop_per_call"] = new JsonArray([.. replies.Select(r => r?["stop"]?.DeepClone())]),
            ["replies_not_read"] = notRead,
            ["errors"] = new JsonArray([.. replies.Select(r => r?["error"]?.DeepClone()).Where(e => e is not null)]),
            ["entries_before"] = before.Item1,
            ["groups"] = groups.Count,
            ["merged"] = notepad.Merges.Count - before.Item2,
            ["entries_after"] = Entries(notepad),
            ["cost"] = replies.Sum(r => (decimal?)r?["cost"] ?? 0),
            ["stopped"] = replies.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null),
            ["groups_returned"] = groups,
        };
    }

    /// <summary>An entry as read, as a merge is read by hand: id, name, type, what it is (its first note), article and quote.</summary>
    internal static string AsRead(NoteWho who) =>
        $"{who.Id} {who.Name} ({who.Type}) | {who.Notes.FirstOrDefault() ?? ""} | {who.Title}{(who.Quote.Length > 0 ? $" | \"{who.Quote}\"" : "")}";

    /// <summary>Merges of the steps <paramref name="hows"/> drawn with a fixed seed, each with its two entries as read.</summary>
    internal static JsonArray EntryMergesToRead(Notepad notepad, int take, params IReadOnlyList<string> hows)
    {
        var merges = notepad.Merges.Where(m => hows.Contains(m.How)).ToArray();
        new Random(Seed).Shuffle(merges);
        return new JsonArray([.. merges.Take(take).Select(m => (JsonNode)$"{AsRead(notepad.Whos.Single(w => w.Id == m.Into))}  <=  {AsRead(notepad.Whos.Single(w => w.Id == m.From))}")]);
    }

    /// <summary>
    /// How often each entry after the end of reading is named: the kept rows about it or giving it as a name, place or
    /// anchor, and the articles they are of. Counted and listed, most articles first; nothing is chosen by it.
    /// </summary>
    internal static List<(NoteWho Who, int Rows, int Articles)> Relevance(Notepad notepad) =>
    [
        .. notepad.Rows.Where(r => r.Pruned is null).SelectMany(r => r.EntryIds.Select(notepad.Resolve).Distinct(StringComparer.Ordinal).Select(id => (Id: id, r.Title)))
            .GroupBy(x => x.Id).Select(g => (Who: notepad.Who(g.Key), Rows: g.Count(), Articles: g.Select(x => x.Title).Distinct(StringComparer.Ordinal).Count()))
            .OrderByDescending(x => x.Articles).ThenByDescending(x => x.Rows).ThenBy(x => int.Parse(x.Who.Id.AsSpan(1), CultureInfo.InvariantCulture)),
    ];

    /// <summary>The things the card follows by name, for the results only: each who after merges one of whose names holds the text, with the entries it holds as read.</summary>
    internal static JsonObject Cases(Notepad notepad, IEnumerable<string> names) => new(names.Select(name =>
    {
        var normal = Notepad.Normal(name);
        var members = notepad.Whos.ToLookup(w => notepad.Resolve(w.Id), StringComparer.Ordinal);
        var whos = notepad.Whos.Where(w => w.MergedInto is null && w.Names.Any(n => $" {Notepad.Normal(n)} ".Contains($" {normal} ", StringComparison.Ordinal)))
            .OrderBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture));
        return KeyValuePair.Create(name, (JsonNode?)new JsonArray([.. whos.Select(w => (JsonNode)new JsonObject
        {
            ["who"] = $"{w.Id} {w.Name} ({w.Type})",
            ["entries"] = new JsonArray([.. members[w.Id].Select(m => (JsonNode)AsRead(m))]),
        })]));
    }));

    /// <summary>The spend of a reading of entries, all its runs together, at which no further call is made.</summary>
    public const decimal EntriesCap = 1.00m;

    /// <summary>The spend of a reading of entries of the 40 questions (<c>forty-probe</c> and <c>forty</c>), all its runs
    /// together, at which no further call is made.</summary>
    public const decimal FortyCap = 2.50m;

    /// <summary>Merges of each step drawn for reading by hand on the 40 questions.</summary>
    public const int FortyMergeSample = 50;

    /// <summary>The things whose ends the results of a reading of entries name.</summary>
    public static readonly string[] EntryCases = ["CBS", "ABC", "NBC", "New York", "Sazerac", "NFL", "Mu'awiyah", "Muawiyah", "ISRO", "Indian Space Research Organisation"];

    /// <summary>
    /// A reading of entries (<see cref="NoteReader.EntriesPrompt"/>) of the paragraphs of <see cref="MentionQuestions"/>
    /// (<c>probe</c>: the first question's alone), sticky in two sessions, or of the 40 questions' (<c>forty</c>: the 730
    /// in eight sessions; <c>forty-probe</c>: <see cref="ProbePool"/>'s 30, in two, whose notes are not written as no
    /// question's paragraphs are all read), no known who shown; the end of reading is the
    /// model's, per article (<see cref="ClusterArticlesAsync"/>) then over all articles (<see cref="ClusterAllAsync"/>,
    /// in passes), with no prune; the notes written as text to <paramref name="folder"/>, and the row tree's walk by entry ids
    /// (<see cref="RowTree.WalkAsync"/>) beside the walk over the notes text in <paramref name="before"/>. Replies are
    /// cached in their own file (<c>notes-entries</c>), whose spend counts towards <see cref="EntriesCap"/>; the 40's
    /// in theirs (<c>notes-entries-forty</c>), towards <see cref="FortyCap"/>.
    /// </summary>
    public static async Task<JsonObject> EntriesAsync(string directory, string stage, string folder, string before, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "ten" or "forty-probe" or "forty"))
            throw new ArgumentException($"notes entries runs probe, ten, forty-probe or forty, not '{stage}'");
        var root = Path.GetDirectoryName(directory)!;
        var forty = stage.StartsWith("forty", StringComparison.Ordinal);
        var ids = forty ? Musique.SampleIds(Musique.SpikeSampleFile) : stage == "probe" ? MentionQuestions[..1] : MentionQuestions;
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), ids, answerable: true);
        var pool = Musique.Pool(questions);
        var allParagraphs = pool.Count;
        if (stage == "forty-probe")
        {
            pool = ProbePool(pool, [.. ProbeQuestions.Select(i => questions[i])]);
            questions = [];
        }
        var (cardCap, sample, parallel) = forty ? (FortyCap, FortyMergeSample, stage == "forty" ? Parallel : 2) : (EntriesCap, MergeSample, 2);
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, forty ? "notes-entries-forty" : "notes-entries"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var spentBefore = Ledger(cacheFile);
        var cap = Math.Min(maxCost, cardCap - spentBefore);
        var limit = Qa.Limit(Math.Max(cap, 0));
        // A piece's reply may write up to NoteReader.EntriesOutputTokens: given more time than the default call.
        var model = new NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile);
        var notepad = new Notepad();
        var lanes = Lanes(Pieces(pool), parallel);
        var reading = await ReadAsync(notepad, lanes, sticky: true, model, ct, entries: true);
        var result = role.Describe();
        result["stage"] = stage;
        result["questions"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["pieces"] = lanes.Sum(l => l.Count);
        result["paragraphs"] = pool.Count;
        result["read"] = Figures(notepad, reading, pool.Count);
        var asRead = notepad.Whos.OrderBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture)).ToList();
        result["entries_as_read"] = EntriesAsRead(notepad, asRead);
        result["relative"] = Relative(notepad);
        if (reading.Stopped is not null || reading.Failed > 0)
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no end of reading";
        else
        {
            // As many calls at once as the reading reads pieces at once.
            var articles = await ClusterArticlesAsync(notepad, model, ct, parallel);
            result["per_article"] = articles;
            if (articles["stopped"] is null && (int)articles["calls_failed"]! > 0)
                articles["stopped"] = $"{(int)articles["calls_failed"]!} calls of the per-article step failed: no step over all";
            if (articles["stopped"] is null)
            {
                // A call of a pass shows every entry left and may write up to AllOutputTokens: thirty minutes, the time
                // the Anthropic SDK allows for that output limit, so a long reply is not cut and paid for unrecorded.
                var all = await ClusterAllAsync(notepad, new NoteCache(role.Create(limit, TimeSpan.FromMinutes(30)), cacheFile), ct);
                result["over_all"] = all;
                if (all["stopped"] is null && all["errors"]!.AsArray().Count > 0)
                    all["stopped"] = $"{all["errors"]!.AsArray().Count} calls of the step over all failed: the notes are not written";
                result["stopped"] = all["stopped"]?.DeepClone();
            }
            else
                result["stopped"] = articles["stopped"]!.DeepClone();
            result["merges_to_read"] = new JsonObject
            {
                ["per_article"] = EntryMergesToRead(notepad, sample, "article"),
                ["over_all"] = EntryMergesToRead(notepad, sample, AllHow(1)),
                ["later_passes"] = EntryMergesToRead(notepad, sample, [.. Enumerable.Range(2, AllPasses - 1).Select(AllHow)]),
            };
            var relevance = Relevance(notepad);
            result["named_in_most_articles"] = new JsonArray([.. relevance.Take(10).Select(x => (JsonNode)$"{x.Who.Id} {x.Who.Name} ({x.Who.Type}): {x.Articles} articles, {x.Rows} rows")]);
            result["relevance"] = new JsonArray([.. relevance.Where(x => x.Articles > 1).Select(x => (JsonNode)$"{x.Who.Id} {x.Who.Name}: {x.Articles} articles, {x.Rows} rows")]);
            result["cases"] = Cases(notepad, EntryCases);
            if (result["stopped"] is null && stage != "forty-probe")
            {
                await NotesText.WriteAsync(folder, notepad, questions, ct);
                var after = await RowTree.WalkAsync(folder, ct, byId: true);
                var walkedBefore = NotesText.Read(before).Questions.Where(q => ids.Contains(q.Id)).ToList();
                var earlier = RowTree.Build(before).Walk(walkedBefore);
                result["walk_before"] = earlier;
                result["walk_after"] = after["walk"]!.DeepClone();
                result["tree_after"] = after["shape"]!.DeepClone();
                var perQuestion = PerQuestion(questions, earlier, after["walk"]!.AsObject(), walkedBefore.Select(q => q.Id).ToHashSet(StringComparer.Ordinal));
                result["per_question"] = perQuestion;
                if (forty)
                {
                    result["links_joined"] = LinksJoined(perQuestion);
                    result["links_joined_of_the_ten"] = LinksJoined([.. perQuestion.Where(q => MentionQuestions.Contains((string)q!["id"]!))]);
                }
            }
        }
        result["entries"] = new JsonArray([.. asRead.Select(w => (JsonNode)$"{AsRead(w)} | {w.Paragraph}{(w.MergedInto is null ? "" : $" | into {notepad.Resolve(w.Id)}")}")]);
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(Ledger(cacheFile), 4);
        if (stage == "probe")
        {
            var all = Musique.Pool(Musique.Read(Path.Combine(directory, Musique.AnswerableFile), MentionQuestions, answerable: true)).Count;
            var spent = reading.Cost + ((decimal?)result["per_article"]?["cost"] ?? 0) + ((decimal?)result["over_all"]?["cost"] ?? 0);
            result["projection"] = new JsonObject
            {
                ["per_paragraph"] = Math.Round(spent / pool.Count, 6),
                ["paragraphs_of_the_ten"] = all,
                ["projected_ten"] = Math.Round(spent / pool.Count * all, 4),
                ["rule"] = "reading and both steps of the end of reading per paragraph x the ten questions' paragraphs",
            };
        }
        if (stage == "forty-probe")
        {
            var perParagraph = (reading.Cost + ((decimal?)result["per_article"]?["cost"] ?? 0)) / pool.Count;
            result["projection"] = new JsonObject
            {
                ["reading_and_per_article_per_paragraph"] = Math.Round(perParagraph, 6),
                ["paragraphs_of_the_forty"] = allParagraphs,
                ["projected_reading_and_per_article"] = Math.Round(perParagraph * allParagraphs, 4),
                ["rule"] = "reading and the per-article step per paragraph x the 40 questions' paragraphs; the step over all, a list of every entry, is not in proportion to the paragraphs and is priced from its own calls",
            };
        }
        return result;
    }

    /// <summary>The links of <paramref name="perQuestion"/>'s questions, and how many of them were joined before and after.</summary>
    internal static JsonObject LinksJoined(IEnumerable<JsonNode?> perQuestion)
    {
        var questions = perQuestion.ToList();
        return new JsonObject
        {
            ["questions"] = questions.Count,
            ["links"] = questions.Sum(q => (int)q!["links"]!),
            ["joined_before"] = questions.Sum(q => (int?)q!["joined_before"] ?? 0),
            ["joined_after"] = questions.Sum(q => (int)q!["joined_after"]!),
        };
    }

    /// <summary>Per question, its links (as MuSiQue states them) joined before and after, and each one not joined with its
    /// reason; a question not in <paramref name="walkedBefore"/> has no figures before.</summary>
    internal static JsonArray PerQuestion(IReadOnlyList<Musique.Question> questions, JsonObject before, JsonObject after, IReadOnlySet<string> walkedBefore)
    {
        var links = RowTree.Links(questions);
        static Dictionary<string, string> NotJoined(JsonObject walk) => walk["not_joined"]!.AsArray()
            .ToDictionary(n => $"{(string)n!["question"]!} {(string)n["link"]!}", n => (string)n!["reason"]!, StringComparer.Ordinal);
        var (was, now) = (NotJoined(before), NotJoined(after));
        return new JsonArray([.. questions.Select(q =>
        {
            var its = links.Where(l => l.Question.Id == q.Id).Select(l => $"{q.Id} hop {l.From} -> {l.To}").ToList();
            return (JsonNode)new JsonObject
            {
                ["id"] = q.Id,
                ["links"] = its.Count,
                ["joined_before"] = walkedBefore.Contains(q.Id) ? its.Count(l => !was.ContainsKey(l)) : null,
                ["joined_after"] = its.Count(l => !now.ContainsKey(l)),
                ["not_joined_before"] = walkedBefore.Contains(q.Id)
                    ? new JsonArray([.. its.Where(was.ContainsKey).Select(l => (JsonNode)$"{l[(q.Id.Length + 1)..]}: {was[l]}")])
                    : null,
                ["not_joined_after"] = new JsonArray([.. its.Where(now.ContainsKey).Select(l => (JsonNode)$"{l[(q.Id.Length + 1)..]}: {now[l]}")]),
            };
        })]);
    }

    /// <summary>A model with nothing behind the cache: a request the cache does not hold is counted and fails.</summary>
    internal sealed class CacheOnly : IAgentModel
    {
        private int _misses;

        public int Misses => _misses;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _misses);
            throw new InvalidOperationException("not in the cache: this run makes no call");
        }
    }

    /// <summary>
    /// Search by connecting rows on <paramref name="questions"/>, and hybrid on the same paragraphs (top 20, one
    /// result per paragraph) with, on the pool, its answers over its first six; each question's path, answer, calls,
    /// cost and, when not complete, its cause.
    /// </summary>
    private static async Task<JsonObject> SearchAsync(string directory, IReadOnlyList<Musique.Question> questions, IReadOnlySet<string> failing, IReadOnlyList<BenchDocument> paragraphs,
        Notepad notepad, NoteCache model, bool answers, CancellationToken ct)
    {
        await using var index = await BenchIndex.BuildAsync(directory, [.. paragraphs], ["title"], dateField: null, "musique_notes_chunks", BenchStore.Memory, ct);
        var options = new SearchOptions { Mode = SearchMode.Hybrid, TopK = Musique.Cutoffs[^1], MaxPerSource = 1 };
        var hybrid = new List<IReadOnlyList<KnowledgeChunk>>();
        foreach (var question in questions)
            hybrid.Add(await index.Store.SearchAsync(question.Text, options, ct));
        index.Embedder.Save();

        var rows = await Qa.AskAllAsync(Enumerable.Range(0, questions.Count).ToList(), model, Parallel, i => new JsonObject { ["id"] = questions[i].Id }, async (m, i) =>
        {
            var question = questions[i];
            var priced = new Priced(m);
            var found = await new NoteSearch(notepad, priced).SearchAsync(question.Text, ct);
            var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal).ToList();
            var pathParagraphs = found.Path.Select(r => r.Paragraph).Distinct(StringComparer.Ordinal).ToList();
            var complete = supporting.All(pathParagraphs.Contains);
            var golds = question.AnswerAliases.Prepend(question.Answer).ToList();
            var ranked = hybrid[i].Select(Retrieval.Source).ToList();
            bool HybridAll(int k) => supporting.All(ranked.Take(k).Contains);
            return new JsonObject
            {
                ["id"] = question.Id,
                ["question"] = question.Text,
                ["gold"] = question.Answer,
                ["answer"] = found.Answer,
                ["f1"] = Math.Round(F1(found.Answer, golds), 4),
                ["exact"] = Exact(found.Answer, golds),
                ["stop"] = found.Stop,
                ["error"] = found.Error,
                ["complete"] = complete,
                ["supporting_on_path"] = supporting.Count(pathParagraphs.Contains),
                ["supporting"] = supporting.Count,
                ["cause"] = complete ? null : found.Error is null ? Cause(question, found, notepad) : "error",
                ["calls"] = found.Calls,
                ["calls_made"] = priced.Made,
                ["cost"] = priced.Cost,
                ["path"] = new JsonArray([.. found.Path.Select(r => (JsonNode)$"{r.Line(notepad.Who(r.WhoId).Name)} | {(supporting.Contains(r.Paragraph) ? "supporting" : "not supporting")}")]),
                ["path_paragraphs"] = pathParagraphs.Count,
                ["asks"] = found.Asks,
                ["gives"] = new JsonArray([.. found.Gives.Select(g => (JsonNode)g)]),
                ["steps"] = new JsonArray([.. found.Steps.Select(s => (JsonNode)new JsonObject
                {
                    ["hop"] = s.Hop,
                    ["keys"] = new JsonArray([.. s.Keys.Select(k => (JsonNode)k)]),
                    ["shown"] = s.Shown.Count,
                    ["pick"] = s.Pick,
                    ["hop_answer"] = s.HopAnswer,
                    ["stop"] = s.Stop,
                })]),
                ["hops"] = new JsonArray([.. question.Decomposition.Select(h => (JsonNode)$"{h.Text} -> {h.Answer}")]),
                ["hybrid_supporting_ranks"] = new JsonArray([.. supporting.Select(s => ranked.IndexOf(s) is var at and >= 0 ? (JsonNode)(at + 1) : null)]),
                ["hybrid_all_at_path_length"] = HybridAll(Math.Max(1, pathParagraphs.Count)),
                ["hybrid_all@6"] = HybridAll(6),
                ["hybrid_all@20"] = HybridAll(20),
            };
        }, ct);

        var done = rows.OfType<JsonObject>().Where(r => r.ContainsKey("complete")).ToList();
        JsonObject Part(Func<JsonObject, bool> which)
        {
            var part = done.Where(which).ToList();
            return new JsonObject
            {
                ["questions"] = part.Count,
                ["complete"] = part.Count(r => (bool)r["complete"]!),
                ["hybrid_all_at_path_length"] = part.Count(r => (bool)r["hybrid_all_at_path_length"]!),
                ["hybrid_all@6"] = part.Count(r => (bool)r["hybrid_all@6"]!),
                ["hybrid_all@20"] = part.Count(r => (bool)r["hybrid_all@20"]!),
                ["answer_f1"] = part.Count == 0 ? 0 : Math.Round(part.Average(r => (double)r["f1"]!), 4),
                ["answer_exact"] = part.Count(r => (bool)r["exact"]!),
                ["causes"] = new JsonObject(part.Where(r => r["cause"] is not null).GroupBy(r => (string)r["cause"]!).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
                ["stops"] = new JsonObject(part.GroupBy(r => (string)r["stop"]!).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
            };
        }
        var notes = new JsonObject
        {
            ["searched"] = done.Count,
            ["not_searched"] = questions.Count - done.Count,
            ["stopped"] = rows.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null),
            ["all"] = Part(_ => true),
            ["failing"] = Part(r => failing.Contains((string)r["id"]!)),
            ["passing"] = Part(r => !failing.Contains((string)r["id"]!)),
            ["calls"] = done.Sum(r => (int)r["calls"]!),
            ["calls_per_question"] = done.Count == 0 ? 0 : Math.Round(done.Average(r => (int)r["calls"]!), 2),
            ["cost"] = done.Sum(r => (decimal)r["cost"]!),
            ["cost_per_question"] = done.Count == 0 ? 0 : Math.Round(done.Average(r => (decimal)r["cost"]!), 5),
        };

        var hybridFigures = new JsonObject();
        foreach (var k in new[] { 5, 6, 10, 20 })
        {
            var all = questions.Select((q, i) => q.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).All(hybrid[i].Take(k).Select(Retrieval.Source).Contains)).ToList();
            hybridFigures[$"all_supporting@{k}"] = all.Count(a => a);
            hybridFigures[$"all_supporting@{k}_failing"] = all.Where((_, i) => failing.Contains(questions[i].Id)).Count(a => a);
            hybridFigures[$"all_supporting@{k}_passing"] = all.Where((_, i) => !failing.Contains(questions[i].Id)).Count(a => a);
        }
        if (answers)
        {
            var asked = await Qa.AskAllAsync(Enumerable.Range(0, questions.Count).ToList(), model, Parallel, i => new JsonObject { ["id"] = questions[i].Id },
                (m, i) => Musique.AnswerAsync(m, questions[i], [.. hybrid[i].Take(MusiqueSpike.AnswerTop)], ct), ct);
            var answered = asked.OfType<JsonObject>().Where(r => r.ContainsKey("answer")).ToList();
            var f1 = questions.Select((q, i) => asked[i]?["answer"] is { } a ? F1((string)a!, q.AnswerAliases.Prepend(q.Answer)) : 0).ToList();
            hybridFigures["answers"] = new JsonObject
            {
                ["answered"] = answered.Count,
                ["answer_f1"] = Math.Round(f1.Average(), 4),
                ["answer_f1_failing"] = Math.Round(f1.Where((_, i) => failing.Contains(questions[i].Id)).DefaultIfEmpty().Average(), 4),
                ["answer_f1_passing"] = Math.Round(f1.Where((_, i) => !failing.Contains(questions[i].Id)).DefaultIfEmpty().Average(), 4),
                ["answer_exact"] = questions.Where((q, i) => asked[i]?["answer"] is { } a && Exact((string)a!, q.AnswerAliases.Prepend(q.Answer))).Count(),
                ["insufficient"] = answered.Count(r => (bool)r["insufficient"]!),
                ["rows"] = new JsonArray([.. asked.Select(r => (JsonNode?)(r is null ? null : new JsonObject { ["id"] = r["id"]?.DeepClone(), ["answer"] = r["answer"]?.DeepClone() }))]),
            };
        }
        return new JsonObject { ["notes"] = notes, ["hybrid_same_pool"] = hybridFigures, ["questions"] = new JsonArray([.. rows.Select(r => r?.DeepClone())]) };
    }

    /// <summary>The model, adding up the cost of each reply (recorded or paid) and counting the calls asked and those
    /// made, replies from the cache aside.</summary>
    internal sealed class Priced(IAgentModel inner) : IAgentModel
    {
        private decimal _cost;
        private int _made;
        private int _calls;

        public decimal Cost => _cost;

        public int Made => _made;

        public int Calls => _calls;

        public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var response = await inner.GenerateAsync(request, ct);
            lock (this)
            {
                _calls++;
                _cost += response.Usage?.Cost ?? 0;
                if (response.Usage?.InputTokens > 0)
                    _made++;
            }
            return response;
        }
    }

    /// <summary>
    /// The model, its replies that ended normally kept in a file by a hash of the request, with the cost paid, and
    /// served from there with that cost and no tokens, so a read prices the same whether paid now or before. Calls
    /// may come several at once: the file is written under one lock. The replies of <paramref name="earlier"/> files
    /// are served too, and those files never written.
    /// </summary>
    internal sealed class NoteCache(IAgentModel inner, string file, params IReadOnlyList<string> earlier) : IAgentModel
    {
        private readonly Dictionary<string, JsonObject> _replies = Read([.. earlier, file]);
        private readonly Lock _gate = new();

        private static Dictionary<string, JsonObject> Read(IEnumerable<string> files)
        {
            var replies = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var file in files)
                foreach (var (key, reply) in MusiqueTags.ReadCache(file))
                    replies[key] = reply;
            return replies;
        }

        internal static string Key(AgentRequest request) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                request.SystemPrompt,
                Messages = request.Messages.Select(m => new { Role = m.Role.ToString(), m.Content }),
                request.ResponseFormat,
            }))));

        /// <summary>Whether the file holds a reply to <paramref name="request"/>, served with no call.</summary>
        public bool Holds(AgentRequest request)
        {
            lock (_gate)
                return _replies.ContainsKey(Key(request));
        }

        /// <summary>The line the file holds for <paramref name="request"/>: its reply, its cost and, when the call was made
        /// since tokens were kept, its input and output tokens; null when it holds none.</summary>
        public JsonObject? Stored(AgentRequest request)
        {
            lock (_gate)
                return _replies.GetValueOrDefault(Key(request));
        }

        public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var key = Key(request);
            JsonObject? hit;
            lock (_gate)
                _replies.TryGetValue(key, out hit);
            if (hit is not null)
                return new AgentResponse { Text = (string)hit["reply"]!, StopReason = AgentStopReason.EndTurn, Usage = new TokenUsage { Cost = (decimal?)hit["cost"] ?? 0 } };
            var response = await inner.GenerateAsync(request, ct);
            // A provider that reports no cost is priced at the list rates, so the ledger counts its calls.
            if (response.Usage is { Cost: null } usage)
                response = response with { Usage = usage with { Cost = Qa.ListCost(usage) } };
            if (response.StopReason == AgentStopReason.EndTurn && response.Text is { Length: > 0 } text && Keeps(request, text))
            {
                var line = new JsonObject
                {
                    ["source"] = key,
                    ["cost"] = response.Usage?.Cost,
                    ["input_tokens"] = response.Usage?.InputTokens,
                    ["output_tokens"] = response.Usage?.OutputTokens,
                    ["reply"] = text,
                };
                lock (_gate)
                {
                    MusiqueTags.Append(file, line.ToJsonString());
                    _replies[key] = line;
                }
            }
            return response;
        }

        /// <summary>Whether a reply is kept: a reader's parses into rows, any other asked for a schema holds a JSON
        /// object, a plain one is kept as it is; a reply that can't be read is asked again on the next run.</summary>
        internal static bool Keeps(AgentRequest request, string reply)
        {
            if (request.ResponseFormat is null)
                return true;
            if (request.ResponseFormat.SchemaName == "rows")
                return NoteReader.Readable(request, reply);
            if (request.ResponseFormat.SchemaName == "entries")
                return NoteReader.ParseEntries(reply) is not null;
            var (start, end) = (reply.IndexOf('{', StringComparison.Ordinal), reply.LastIndexOf('}'));
            try
            {
                return start >= 0 && end > start && JsonNode.Parse(reply[start..(end + 1)]) is JsonObject;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
