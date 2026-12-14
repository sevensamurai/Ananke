using System.Diagnostics;
using Ananke.Documents;
using Ananke.Embeddings.Onnx;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Postgres;
using Npgsql;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>Where the bench keeps the index: in memory, or in Postgres as a product would.</summary>
internal enum BenchStore
{
    Memory,
    Postgres,
}

/// <summary>A document to index: its source id, its text, and the tags it is given.</summary>
internal sealed record BenchDocument(string Source, string Body, IReadOnlyDictionary<string, string> Tags);

/// <summary>
/// The corpus ingested as a product would: each article's metadata given as tags, the fields named put on every chunk
/// (title, source, date — never the author), the date as <c>effective_at</c>, the default chunker, and bge-small-en-v1.5
/// on this host, read from <see cref="ModelDirectory"/> beside the dataset. A chunk's <c>source</c> is its article's
/// URL, so the outlet is also kept as <c>outlet</c>. Vectors are cached, so a rerun embeds only text that changed. In Postgres the index is the table <see cref="PostgresTable"/>,
/// made again before the corpus goes in, on the server named by <see cref="ConnectionVariable"/>.
/// </summary>
internal sealed class BenchIndex : IAsyncDisposable
{
    /// <summary>The embedding model's folder, beside the dataset's, as <c>fetch.py model</c> writes it.</summary>
    public const string ModelDirectory = "bge-small-en-v1.5";

    public const string ConnectionVariable = "KNOWLEDGE_BENCH_POSTGRES";

    public const string PostgresTable = "multihop_chunks";

    private BenchIndex(string dataDirectory, IKnowledgeStore store, NpgsqlDataSource? dataSource, CachedEmbedder embedder, int chunks, int maxChunkChars, TimeSpan took)
    {
        DataDirectory = dataDirectory;
        Store = store;
        DataSource = dataSource;
        Embedder = embedder;
        Chunks = chunks;
        MaxChunkChars = maxChunkChars;
        Took = took;
    }

    public string DataDirectory { get; }

    public IKnowledgeStore Store { get; }

    public CachedEmbedder Embedder { get; }

    /// <summary>The Postgres server the index is in; null in memory.</summary>
    public NpgsqlDataSource? DataSource { get; }

    public int Chunks { get; }

    public int MaxChunkChars { get; }

    public TimeSpan Took { get; }

    /// <summary>MultiHop-RAG's articles, each with its metadata as tags, into <see cref="PostgresTable"/> when in Postgres.</summary>
    public static Task<BenchIndex> BuildAsync(string dataDirectory, IReadOnlyList<string> fields, BenchStore where, CancellationToken ct) =>
        BuildAsync(dataDirectory, [.. Corpus.Articles(dataDirectory).Select(article => new BenchDocument(article.Url, article.Body, new Dictionary<string, string>
        {
            ["title"] = article.Title,
            ["source"] = article.Source,
            ["published_at"] = article.Published_at,
            ["category"] = article.Category,
            ["outlet"] = article.Source,
        }))], fields, "published_at", PostgresTable, where, ct);

    /// <summary>
    /// Any documents, each under its source id with its tags; <paramref name="dateField"/> names the tag read as the
    /// date, and <paramref name="table"/> the Postgres table. Vectors are saved every 1,000 documents, so a long build
    /// that stops keeps what it embedded.
    /// </summary>
    public static async Task<BenchIndex> BuildAsync(
        string dataDirectory, IReadOnlyList<BenchDocument> documents, IReadOnlyList<string> fields, string? dateField, string table,
        BenchStore where, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(dataDirectory)!;
        var onnx = new OnnxEmbeddingModel(new OnnxEmbeddingOptions
        {
            ModelDirectory = Path.Combine(root, ModelDirectory),
            ModelFile = "model_optimized.onnx",
            ModelName = "BAAI/bge-small-en-v1.5",
        });
        var embedder = new CachedEmbedder(onnx, Path.Combine(root, "cache", "bge-small-en-v1.5.bin"));
        NpgsqlDataSource? dataSource = null;
        IKnowledgeStore store;
        if (where == BenchStore.Postgres)
        {
            var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
            if (string.IsNullOrWhiteSpace(connection))
                throw new InvalidOperationException($"--store postgres reads its connection string from {ConnectionVariable}, which is not set");
            dataSource = NpgsqlDataSource.Create(connection);
            // The store checks the table's name, so it is made before the name goes into the drop.
            store = new PostgresKnowledgeStore(dataSource, embedder, new PostgresKnowledgeOptions { Table = table });
            // The store refuses a delete of everything, so the table goes and the store makes it again on first use.
            await using (var drop = dataSource.CreateCommand($"DROP TABLE IF EXISTS {table}"))
                await drop.ExecuteNonQueryAsync(ct);
        }
        else
        {
            store = new InMemoryKnowledgeStore(embedder, maxDocuments: 200_000);
        }
        var processor = new DocumentProcessor(new HttpClient(), [new PlainTextExtractor()], new SlidingWindowChunker(), store)
        {
            Headers = new DocumentHeaderOptions
            {
                Read = _ => new Dictionary<string, string>(),
                Fields = fields,
                DateField = dateField,
            },
        };

        var clock = Stopwatch.StartNew();
        var chunks = 0;
        var done = 0;
        foreach (var document in documents)
        {
            ct.ThrowIfCancellationRequested();
            var result = await processor.ProcessAsync(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(document.Body)), ".txt", document.Source,
                tags: new Dictionary<string, string>(document.Tags), ct: ct);
            chunks += result.Chunks;
            if (++done % 1000 == 0)
                embedder.Save();
        }
        embedder.Save();

        // The longest chunk, from the chunker itself (without the header line), as the embedder would read it.
        var longest = documents
            .Max(d => new SlidingWindowChunker().Chunk(new ExtractedDocument([new ExtractedSection(d.Body.Trim())])).Select(c => c.Text.Length).DefaultIfEmpty().Max());
        return new BenchIndex(dataDirectory, store, dataSource, embedder, chunks, longest, clock.Elapsed);
    }

    public ValueTask DisposeAsync() => DataSource?.DisposeAsync() ?? ValueTask.CompletedTask;
}
