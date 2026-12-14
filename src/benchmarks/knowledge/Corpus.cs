using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ananke.Benchmarks.Knowledge;

internal sealed record Article(string Title, string? Author, string Source, string Published_at, string Category, string Url, string Body);

internal sealed record Evidence(string Title, string Url, string Source, string Published_at, string Fact);

internal sealed record Query(
    [property: JsonPropertyName("query")] string Text,
    string Answer,
    [property: JsonPropertyName("question_type")] string Type,
    [property: JsonPropertyName("evidence_list")] IReadOnlyList<Evidence> Evidence);

/// <summary>The MultiHop-RAG files as fetched by <c>fetch.py multihop</c>, read as data.</summary>
internal static class Corpus
{
    private const long MaxBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static IReadOnlyList<Article> Articles(string directory) => Read<List<Article>>(Path.Combine(directory, "corpus.json"));

    public static IReadOnlyList<Query> Queries(string directory) => Read<List<Query>>(Path.Combine(directory, "MultiHopRAG.json"));

    private static T Read<T>(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"{file} is missing, a link, or over {MaxBytes} bytes");
        return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json)!;
    }
}
