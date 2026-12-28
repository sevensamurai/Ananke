using System.Globalization;
using System.Text.Json.Nodes;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The notepad and its search on questions of the 50 outside <see cref="Frames.NotesQuestions"/>, in one run: picked by
/// <see cref="Pick"/>, their articles read into rows as the notes stage reads (entries, sticky, eight sessions, no end of
/// reading), the reading built into a <see cref="NameStructure"/> and settled by <see cref="NameSettling"/>, then each
/// question searched by <see cref="StructureSearch"/>. <c>probe</c> reads and settles <see cref="ProbeArticles"/> of
/// their articles, those nearest their median length, and projects the run's price; no search. The notes, the structure
/// and each question's record are written to a folder as text. Replies are cached in their own file
/// (<c>frames-fresh</c>), whose total is the spend: no call is made past <see cref="Cap"/> of it.
/// </summary>
internal static class FramesFresh
{
    public const decimal Cap = 5.00m;

    public const int Seed = 335;

    public const int Difficult = 8;

    public const int Simple = 2;

    public const int ProbeArticles = 3;

    /// <summary>
    /// The questions picked: of those outside <see cref="Frames.NotesQuestions"/>, in question order, each group shuffled
    /// by <c>new Random(Seed)</c> (the difficult first, one generator for both) and its first <see cref="Difficult"/> or
    /// <see cref="Simple"/> taken; listed in question order.
    /// </summary>
    internal static List<Frames.Question> Pick(IReadOnlyList<Frames.Question> all)
    {
        var random = new Random(Seed);
        List<Frames.Question> Take(string group, int count)
        {
            var left = all.Where(q => q.Group == group && !Frames.NotesQuestions.Contains(q.Number)).OrderBy(q => q.Number).ToArray();
            random.Shuffle(left);
            return [.. left.Take(count)];
        }
        return [.. Take("difficult", Difficult).Concat(Take("simple", Simple)).OrderBy(q => q.Number)];
    }

    public static async Task<JsonObject> RunAsync(string directory, string stage, string folder, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "run"))
            throw new ArgumentException($"frames fresh runs probe or run, not '{stage}'");
        var (all, articles) = Frames.Read(directory);
        var questions = Pick(all);
        var ofTheTen = questions.SelectMany(q => q.Articles).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(f => articles[f]).ToList();
        var read = stage == "probe" ? Frames.ProbeSet(ofTheTen, ProbeArticles) : ofTheTen;

        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(Path.GetDirectoryName(directory)!, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames-fresh"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var spentBefore = MusiqueNotes.Ledger(cacheFile);
        var cap = Math.Max(0, Math.Min(maxCost, Cap - spentBefore));
        var limit = Qa.Limit(cap);
        var model = new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile);
        var result = role.Describe();
        result["stage"] = stage;
        result["rule"] = $"of the questions outside the twelve, in question order, each group shuffled by new Random({Seed}) (the difficult first, one generator), its first {Difficult} difficult and {Simple} simple";
        result["questions"] = new JsonArray([.. questions.Select(q => (JsonNode)$"{q.Number} {q.Group}: {q.Articles.Count} articles")]);
        result["articles"] = new JsonArray([.. read.Select(a => (JsonNode)$"{a.Title} ({a.Body.Length:N0} characters)")]);
        result["article_characters"] = read.Sum(a => a.Body.Length);
        result["characters_of_the_ten"] = ofTheTen.Sum(a => a.Body.Length);
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);

        var paragraphs = read.SelectMany(Frames.Paragraphs).ToList();
        var notepad = new Notepad();
        var lanes = MusiqueNotes.Lanes(MusiqueNotes.Pieces(paragraphs), stage == "probe" ? 2 : 8);
        var reading = await MusiqueNotes.ReadAsync(notepad, lanes, sticky: true, model, ct, entries: true);
        result["pieces"] = lanes.Sum(l => l.Count);
        result["read"] = MusiqueNotes.Figures(notepad, reading, paragraphs.Count);
        result["reading_cost"] = Math.Round(reading.Cost, 4);
        Directory.CreateDirectory(folder);
        await NotesText.WriteAsync(Path.Combine(folder, "notes"), notepad, [], ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "notes", NotesText.QuestionsFile), Frames.QuestionsText(questions, articles, new Dictionary<int, List<string>>()), ct);
        if (reading.Stopped is not null || reading.Failed > 0)
        {
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no settling";
            return Done();
        }

        var structure = NameStructure.Build(notepad.Whos, notepad.Rows);
        result["as_read"] = FramesStructure.Shape(structure);
        var verdicts = new List<NameSettling.Verdict>();
        var settling = await NameSettling.SettleAsync(structure, model, cap - limit.Spent, verdicts, ct);
        result["settling"] = settling;
        result["settled"] = FramesStructure.Shape(structure);
        var settlingCost = verdicts.Sum(v => v.Cost);
        result["settling_cost"] = Math.Round(settlingCost, 4);
        await FramesStructure.WriteAsync(Path.Combine(folder, "structure"), structure, verdicts, ct);
        if (settling["stopped"] is { } stop)
        {
            result["stopped"] = stop.DeepClone();
            return Done();
        }

        if (stage == "probe")
        {
            var perCharacter = (reading.Cost + settlingCost) / Math.Max(1, read.Sum(a => a.Body.Length));
            result["projection"] = new JsonObject
            {
                ["reading_and_settling"] = Math.Round(reading.Cost + settlingCost, 4),
                ["per_million_characters"] = Math.Round(perCharacter * 1_000_000, 4),
                ["projected_reading_and_settling"] = Math.Round(perCharacter * ofTheTen.Sum(a => a.Body.Length), 4),
                ["rule"] = "the probe's reading and settling per character x the ten questions' articles; settling across articles is priced only as far as the probe's articles share names",
            };
            return Done();
        }

        var texts = paragraphs.ToDictionary(p => p.Source, p => p.Body, StringComparer.Ordinal);
        var caller = new StructureSearch.Caller(model, cap - limit.Spent);
        var lookUps = new StructureSearch.LookUps();
        var baseline = FramesSearch.BaselineAnswers(Path.Combine(Path.GetDirectoryName(directory)!, "results-frames-baseline.json"));
        result["searched"] = await FramesSearch.SearchAllAsync(structure, questions, texts, caller, lookUps, baseline, Path.Combine(folder, "search"), ct);
        result["search_cost"] = Math.Round(caller.Calls.Sum(c => c.Cost), 4);
        result["look_ups"] = new JsonArray([.. lookUps.All.Select(c => (JsonNode)$"{c.Value} {c.Key} {structure.Thing(c.Key).Names[0]}")]);
        return Done();

        JsonObject Done()
        {
            result["folder"] = folder;
            result["calls"] = limit.Calls;
            result["spent_this_run"] = Math.Round(limit.Spent, 4);
            result["capped_replies"] = limit.CappedReplies;
            result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
            return result;
        }
    }
}
