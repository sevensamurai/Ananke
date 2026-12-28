using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;

namespace Ananke.Orchestration.Knowledge.Entities;

/// <summary>
/// An <see cref="IEntityReader"/> that asks a model, its reply held to a JSON schema, for the people, organisations,
/// titled works, places and dates a text names (<see cref="Kinds"/>), each with its name, kind and quote.
/// </summary>
/// <remarks>
/// <para>
/// Passages are read in calls of whole passages (<see cref="Windows"/>), each passage shown with its id and its
/// source's title, and every entity credited to one passage of the call. An entity whose quote is not in the title or
/// the text of the passage it is credited to, or whose name or kind is missing, is dropped and listed in
/// <see cref="TextEntities.Dropped"/>.
/// </para>
/// <para>
/// A call whose reply cannot be read (not the schema's JSON, cut off, or crediting a passage the call did not hold) is
/// split in two and each half asked again; a single passage that still fails gets its
/// <see cref="TextEntities.Error"/>. An exception from the model itself, a spent limit or a cancellation, is not
/// caught.
/// </para>
/// </remarks>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed class ModelEntityReader(IAgentModel model, ModelEntityReaderOptions? options = null) : IEntityReader
{
    /// <summary>The kinds of entity the model is asked for.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["person", "organisation", "work", "place", "date"];

    private const string KindsAndRules =
        """
        - kind, one of:
          - person: a person
          - organisation: an organisation (a company, band, team, party, school, army, government body)
          - work: a titled work (a book, film, song, album, series, game, painting, newspaper)
          - place: a place (a country, city, region, building, river, mountain)
          - date: a date or a year
        Only what is written out: no pronoun or description standing for a name, no relation between entities. Each
        entity once.
        """;

    private const string PassagesPrompt =
        """
        List the people, organisations, titled works, places and dates each passage below names. For each one give:
        - passage: the id of the passage that names it; an entity two passages name is listed for each
        - quote: how that passage writes it, its exact text character for character, from the passage's title or text
        - name: what the thing is called, the name it would be looked up by; the passage's title helps tell (a passage
          titled Nanjing that writes "the City of Nanjing" names Nanjing, quoted as "City of Nanjing")

        """ + KindsAndRules;

    private const string TextPrompt =
        """
        List the people, organisations, titled works, places and dates the text below names. For each one give:
        - quote: how the text writes it, its exact text character for character
        - name: what the thing is called, the name it would be looked up by

        """ + KindsAndRules;

    private static readonly string TextSchema = Schema(0);

    private readonly IAgentModel _model = model ?? throw new ArgumentNullException(nameof(model));
    private readonly ModelEntityReaderOptions _options = Checked(options ?? new ModelEntityReaderOptions());

    /// <inheritdoc />
    public async Task<IReadOnlyList<TextEntities>> ReadPassagesAsync(IReadOnlyList<EntityPassage> passages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(passages);
        var results = new TextEntities[passages.Count];
        foreach (var window in Pack(passages, _options))
            await ReadWindowAsync(passages, window, results, ct).ConfigureAwait(false);
        return results;
    }

    /// <inheritdoc />
    public async Task<TextEntities> ReadTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
            return new TextEntities(null, [], []);
        var (found, error) = await AskAsync(TextPrompt, text, TextSchema, 0, ct).ConfigureAwait(false);
        return found is null ? new TextEntities(null, [], [], error) : Check(null, "", text, found[0]);
    }

    /// <summary>
    /// The calls <paramref name="passages"/> are read in, each a list of whole passages. A source's passages come
    /// together, in the order given, sources in the order they first appear; a call takes passages while it stays
    /// within <see cref="ModelEntityReaderOptions.MaxTokens"/>, and the next source's only while it is below
    /// <see cref="ModelEntityReaderOptions.MinTokens"/>. A passage larger than the maximum is a call of its own.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<EntityPassage>> Windows(IReadOnlyList<EntityPassage> passages, ModelEntityReaderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(passages);
        return [.. Pack(passages, Checked(options ?? new ModelEntityReaderOptions())).Select(w => (IReadOnlyList<EntityPassage>)[.. w.Select(i => passages[i])])];
    }

    private static List<int[]> Pack(IReadOnlyList<EntityPassage> passages, ModelEntityReaderOptions options)
    {
        var bySource = passages.Select((passage, index) => (passage, index))
            .GroupBy(p => p.passage.Source, StringComparer.Ordinal)
            .SelectMany(g => g.Select(p => p.index));
        var windows = new List<int[]>();
        var (window, tokens) = (new List<int>(), 0);
        foreach (var index in bySource)
        {
            var passage = passages[index];
            var size = (passage.Title.Length + passage.Text.Length + 3) / 4;
            if (window.Count > 0 && (tokens + size > options.MaxTokens
                || (tokens >= options.MinTokens && !string.Equals(passage.Source, passages[window[^1]].Source, StringComparison.Ordinal))))
            {
                windows.Add([.. window]);
                (window, tokens) = ([], 0);
            }
            window.Add(index);
            tokens += size;
        }
        if (window.Count > 0)
            windows.Add([.. window]);
        return windows;
    }

    private static ModelEntityReaderOptions Checked(ModelEntityReaderOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxTokens, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(options.MinTokens, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MinTokens, options.MaxTokens, nameof(options));
        return options;
    }

    private async Task ReadWindowAsync(IReadOnlyList<EntityPassage> passages, int[] window, TextEntities[] results, CancellationToken ct)
    {
        var (found, error) = await AskAsync(PassagesPrompt, Render(passages, window), Schema(window.Length), window.Length, ct).ConfigureAwait(false);
        if (found is not null)
        {
            for (var k = 0; k < window.Length; k++)
            {
                var passage = passages[window[k]];
                results[window[k]] = Check(passage.Id, passage.Title, passage.Text, found[k]);
            }
            return;
        }
        if (window.Length == 1)
        {
            results[window[0]] = new TextEntities(passages[window[0]].Id, [], [], error);
            return;
        }
        var half = (window.Length + 1) / 2;
        await ReadWindowAsync(passages, window[..half], results, ct).ConfigureAwait(false);
        await ReadWindowAsync(passages, window[half..], results, ct).ConfigureAwait(false);
    }

    private static string Render(IReadOnlyList<EntityPassage> passages, int[] window)
    {
        var text = new StringBuilder();
        for (var k = 0; k < window.Length; k++)
        {
            var passage = passages[window[k]];
            text.Append(CultureInfo.InvariantCulture, $"<passage id=\"{k + 1}\">\nTitle: {passage.Title}\n\n{passage.Text}\n</passage>\n\n");
        }
        return text.ToString();
    }

    /// <summary>
    /// The entities of a reply, one list per passage of the call (one list for a text read on its own, when
    /// <paramref name="passages"/> is <c>0</c>), or why the reply could not be read.
    /// </summary>
    private async Task<(List<Entity>[]? Found, string? Error)> AskAsync(string prompt, string text, string schema, int passages, CancellationToken ct)
    {
        var response = await _model.GenerateAsync(new AgentRequest
        {
            SystemPrompt = prompt,
            Messages = [AgentMessage.User(text)],
            ResponseFormat = new AgentResponseFormat("entities", schema),
        }, ct).ConfigureAwait(false);
        try
        {
            return (Parse(response.Text, passages), null);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            return (null, response.StopReason == AgentStopReason.MaxTokens
                ? $"the reply was cut off at the output-token limit: {e.Message}"
                : $"the reply could not be read: {e.Message}");
        }
    }

    private static List<Entity>[] Parse(string? reply, int passages)
    {
        var entities = (JsonNode.Parse(JsonOf(reply ?? throw new JsonException("the reply is empty")))?["entities"]
            ?? throw new JsonException("the reply has no entities")).AsArray();
        var found = new List<Entity>[Math.Max(passages, 1)];
        for (var k = 0; k < found.Length; k++)
            found[k] = [];
        foreach (var item in entities)
        {
            var slot = 0;
            if (passages > 0)
            {
                // A string's value or a number's digits: a provider that doesn't enforce the schema may write a number.
                var id = item?["passage"]?.ToString() ?? throw new JsonException("an entity has no passage");
                if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > passages)
                    throw new JsonException($"an entity is credited to passage '{id}', which the call did not hold");
                slot = n - 1;
            }
            found[slot].Add(new Entity(Field(item, "name"), Field(item, "kind"), Field(item, "quote")));
        }
        return found;
    }

    /// <summary>
    /// The JSON object of a reply from a provider that was only asked for the schema: without a Markdown code fence
    /// around it or a sentence before or after it.
    /// </summary>
    internal static string JsonOf(string reply)
    {
        var text = reply.Trim();
        var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    private static string Field(JsonNode? item, string name) =>
        item?[name]?.GetValue<string>() ?? throw new JsonException($"an entity has no {name}");

    private static TextEntities Check(string? passageId, string title, string text, List<Entity> entities)
    {
        var (kept, dropped) = (new List<Entity>(), new List<Entity>());
        foreach (var entity in entities.Select(e => e with { Name = e.Name.Trim(), Quote = e.Quote.Trim() }).Distinct())
        {
            var holds = entity.Name.Length > 0 && entity.Quote.Length > 0 && Kinds.Contains(entity.Kind)
                && (text.Contains(entity.Quote, StringComparison.Ordinal) || title.Contains(entity.Quote, StringComparison.Ordinal));
            (holds ? kept : dropped).Add(entity);
        }
        return new TextEntities(passageId, kept, dropped);
    }

    private static string Schema(int passages)
    {
        var properties = new JsonObject();
        if (passages > 0)
            properties["passage"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray([.. Enumerable.Range(1, passages).Select(n => (JsonNode?)n.ToString(CultureInfo.InvariantCulture))]),
                ["description"] = "The id of the passage that names it",
            };
        properties["quote"] = new JsonObject { ["type"] = "string", ["description"] = "How the text writes it, character for character" };
        properties["name"] = new JsonObject { ["type"] = "string", ["description"] = "What the thing is called" };
        properties["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. Kinds.Select(k => (JsonNode?)k)]) };
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entities"] = new JsonObject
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
            ["required"] = new JsonArray("entities"),
            ["additionalProperties"] = false,
        }.ToJsonString();
    }
}
