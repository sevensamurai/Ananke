using System.Diagnostics.CodeAnalysis;
using Ananke.Orchestration.Knowledge.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ananke.Orchestration.Knowledge.Documents;

/// <summary>
/// Orchestrates the full document ingestion pipeline: fetch → extract → chunk → store.
/// Acts as the universal entry point for indexing documents from any context —
/// agent tool calls, admin endpoints, batch scripts, or background jobs.
/// </summary>
public sealed class DocumentProcessor
{
    private readonly HttpClient _http;
    private readonly IReadOnlyList<IDocumentExtractor> _extractors;
    private readonly IDocumentChunker _chunker;
    private readonly IKnowledgeStore _store;
    private readonly long _maxContentLength;
    private readonly ILogger<DocumentProcessor> _logger;

    /// <summary>
    /// Creates a new document processor.
    /// </summary>
    /// <param name="http">
    /// HTTP client for fetching documents. Configure authentication (Bearer tokens, SAS tokens,
    /// signed URLs) on this client via <c>IHttpClientFactory</c>.
    /// </param>
    /// <param name="extractors">Available document extractors, selected by file extension.</param>
    /// <param name="chunker">Chunking strategy for splitting extracted text.</param>
    /// <param name="store">Knowledge store for persisting embedded chunks.</param>
    /// <param name="maxContentLength">Maximum document size in bytes. Default is 50 MB.</param>
    /// <param name="loggerFactory">Optional logger factory for diagnostic output.</param>
    public DocumentProcessor(
        HttpClient http,
        IReadOnlyList<IDocumentExtractor> extractors,
        IDocumentChunker chunker,
        IKnowledgeStore store,
        long maxContentLength = 50 * 1024 * 1024,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(extractors);
        ArgumentNullException.ThrowIfNull(chunker);
        ArgumentNullException.ThrowIfNull(store);

        _http = http;
        _extractors = extractors;
        _chunker = chunker;
        _store = store;
        _maxContentLength = maxContentLength;
        _logger = loggerFactory?.CreateLogger<DocumentProcessor>()
            ?? NullLogger<DocumentProcessor>.Instance;
    }

    /// <summary>
    /// How each document's header is read, if at all. When set, the fields it names go at the top of every chunk's text
    /// and into its metadata, and the date field becomes <see cref="DocumentHeaderOptions.EffectiveAtKey"/>.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public DocumentHeaderOptions? Headers { get; init; }

    /// <summary>
    /// A step run after a document's chunks are stored, that replaces its records with those read from it, if any.
    /// It is given the header's fields, so a record can take the document's date. Several steps, one per record type,
    /// go in a <see cref="CompositeDocumentRecords"/>. The records need a store of their own: in the processor's, a search
    /// would find them among the passages, and a <see cref="Catalog.CatalogAwareKnowledgeStore"/> would take them for the
    /// document's chunks.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The step writes to the processor's store (<see cref="IDocumentRecords.WritesTo"/>), directly or through a
    /// <see cref="Linking.LinkedKnowledgeStore"/>, <see cref="Catalog.CatalogAwareKnowledgeStore"/> or
    /// <see cref="IKnowledgeStoreDecorator"/> on either side, unless the decorators' scopes give one key different values
    /// (stores scoped to different entities).
    /// </exception>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public IDocumentRecords? Records
    {
        get;
        init
        {
            var own = CompositeDocumentRecords.Decorated(_store);
            foreach (var store in value?.WritesTo.Select(CompositeDocumentRecords.Decorated) ?? [])
            {
                if (CompositeDocumentRecords.SameRecords(store, own))
                    throw new ArgumentException(
                        $"The records step ({value!.GetType().Name.Split('`')[0]}) writes to the processor's own store ({CompositeDocumentRecords.Describe(own, store)}), "
                        + "where a search would find them among the passages and a catalog would take them for the document's chunks: "
                        + "give the records a store of their own.", nameof(Records));
            }

            field = value;
        }
    }

    /// <summary>
    /// Patterns, by the kind of thing each finds, whose matches in a chunk's text are written into its metadata as links,
    /// <c>entity:{kind}:{match}</c>, with no model call: <c>card</c> → card keys such as <c>ZEN-6</c>, say. A pattern with
    /// a group named <c>key</c> links what the group matched. <c>DocumentStructureBuilder</c> turns them into
    /// <c>mentions</c> edges.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public IReadOnlyDictionary<string, System.Text.RegularExpressions.Regex>? LinkPatterns { get; init; }

    /// <summary>
    /// How a section's hyperlinks (<see cref="ExtractedSection.Links"/>) are stored as links to other documents, if at
    /// all. When set, each hyperlink <see cref="HyperlinkOptions.Resolve"/> maps to a source id is written into the
    /// metadata of every chunk of its section, as <c>entity:document:{source id}</c>, and the chunker is given one
    /// section at a time so each chunk has one section. Relative links resolve against the document's own source id by
    /// default.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public HyperlinkOptions? Hyperlinks { get; init; }

    /// <summary>
    /// Section headings, compared without case, whose sections are left out of chunks and records: an
    /// <c>Authors' Addresses</c>, an attendee list, a template's checklist. The header is read before they are dropped.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public IReadOnlyList<string>? DropSections { get; init; }

    /// <summary>
    /// Applied to each section's text before chunking and records, after the header is read: page footers, form feeds.
    /// None by default.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public Func<string, string>? CleanText { get; init; }

    /// <summary>
    /// How each document's chunks are read into entities, if at all. When set, once a document's chunks are stored,
    /// those the entity index does not hold as read (<see cref="EntityIndex.IsReadAsync"/>) are read, each with the
    /// document's title (its <c>title</c> metadata, else its source id) and its text without the header line, and added
    /// to the index, after the chunks and records are stored; a chunk whose read failed is read again the next time the
    /// document is processed, and an exception from the reader (a spent limit, a cancellation) leaves all of the
    /// document's unread chunks to be read then. A chunk's id
    /// comes from its text, so a document processed again unchanged is read no more. Entities of chunks no longer in the
    /// document stay on the graph, and no alias pass is run (<see cref="EntityIndex.MergeAliasesAsync"/>). Unset, no
    /// chunk is read.
    /// </summary>
    [Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
    public DocumentEntityOptions? Entities { get; init; }

    /// <summary>
    /// Fetches the document from <paramref name="uri"/>, extracts text, chunks, embeds,
    /// and stores it in the knowledge store. The chunks the source URI was given when it was last indexed are
    /// replaced, those whose text is unchanged kept as they are; anything else stored under it stays (see the stream
    /// overload).
    /// </summary>
    /// <param name="uri">The URL of the document to process.</param>
    /// <param name="description">
    /// A short description of the document's content/domain. Stored in the result and
    /// used downstream to build agent tool descriptions. Pass <see langword="null"/> and
    /// use <see cref="DocumentSummarizer.AutoDescribeAsync"/> afterwards for LLM-generated descriptions.
    /// </param>
    /// <param name="tags">Optional metadata tags to attach to all chunks from this document.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ProcessingResult> ProcessAsync(
        Uri uri,
        string? description = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);

        _logger.LogInformation("Processing document from URI '{Uri}'", uri);

        // 1. Fetch the document
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var contentLength = response.Content.Headers.ContentLength;
        _logger.LogDebug("Fetched '{Uri}' — HTTP {StatusCode}, content-length: {ContentLength}",
            uri, (int)response.StatusCode, contentLength?.ToString() ?? "unknown");

        if (contentLength > _maxContentLength)
            throw new InvalidOperationException(
                $"Document at {uri} exceeds the maximum size of {_maxContentLength:N0} bytes " +
                $"(reported: {contentLength:N0} bytes).");

        var extension = Path.GetExtension(uri.AbsolutePath);
        if (string.IsNullOrEmpty(extension))
            throw new NotSupportedException(
                $"Cannot determine file extension from URI '{uri}'.");

        _logger.LogDebug("Resolved file extension '{Extension}' from URI '{Uri}'", extension, uri);

        // Inject the original URI for citation/transparency — distinct from sourceId (dedup key)
        Dictionary<string, string> enrichedTags = tags is not null
            ? new Dictionary<string, string>(tags)
            : [];
        enrichedTags.TryAdd("source_uri", uri.ToString());

        // 2. Extract, chunk, store
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        // 5.5: Wrap with a hard byte-cap so the limit applies regardless of whether
        // Content-Length was present or accurate in the response headers.
        await using var capped = new LimitedStream(stream, _maxContentLength, uri.ToString());
        return await ProcessAsync(capped, extension, uri.ToString(), description, enrichedTags, ct);
    }

    /// <summary>
    /// Processes a document from a stream — extracts text, chunks, embeds, and stores it.
    /// Use this overload for local files, in-memory buffers, or any non-HTTP source.
    /// A chunk's id is <c>{source}:chunk:{hash}</c>, the hash taken from its text before the header line, with case,
    /// punctuation and spacing left out, so an edit elsewhere in the document leaves it as it is. The chunks
    /// <paramref name="sourceId"/> was given when it was last indexed are replaced: every chunk carries
    /// <see cref="DocumentHeaderOptions.DocumentChunkKey"/>, and only chunks of the source carrying it are deleted, so
    /// anything else stored under the source stays. On a store that lists (<see cref="IListableKnowledgeStore"/>), a
    /// chunk whose id and text are unchanged is not written again, and keeps the metadata keys something else gave it
    /// (<see cref="IListableKnowledgeStore.UpdateMetadataAsync"/>) while those the processor writes are brought up to
    /// date; chunks written before they carried the marker (ids <c>{source}:chunk:{number}</c>) are deleted too. On one
    /// that doesn't list, every chunk of the source is deleted and written again, and those written before the marker
    /// stay.
    /// </summary>
    /// <param name="data">The document content stream.</param>
    /// <param name="fileExtension">The file extension including the leading dot (e.g. <c>".pdf"</c>, <c>".md"</c>).</param>
    /// <param name="sourceId">
    /// Identifier for this document source — used as the key for deduplication
    /// and as the <c>source</c> metadata value on stored chunks.
    /// Typically a file path, URI, or any stable unique identifier.
    /// </param>
    /// <param name="description">
    /// A short description of the document's content/domain. Stored in the result and
    /// used downstream to build agent tool descriptions. Pass <see langword="null"/> and
    /// use <see cref="DocumentSummarizer.AutoDescribeAsync"/> afterwards for LLM-generated descriptions.
    /// </param>
    /// <param name="tags">Optional metadata tags to attach to all chunks from this document.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ProcessingResult> ProcessAsync(
        Stream data,
        string fileExtension,
        string sourceId,
        string? description = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileExtension);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        _logger.LogInformation("Processing '{SourceId}' (extension: '{FileExtension}')", sourceId, fileExtension);

        // 1. Find the right extractor
        var extractor = _extractors.FirstOrDefault(e => e.CanExtract(fileExtension))
            ?? throw new NotSupportedException(
                $"No document extractor registered for file extension '{fileExtension}'. " +
                $"Registered extractors: [{string.Join(", ", _extractors.Select(e => e.GetType().Name))}].");

        _logger.LogDebug("Selected extractor {ExtractorType} for '{SourceId}'",
            extractor.GetType().Name, sourceId);

        // 2. Extract
        var extracted = await extractor.ExtractAsync(data, ct);

        if (extracted.Sections.Count == 0)
            throw new InvalidOperationException(
                $"Extraction produced 0 sections for '{sourceId}' " +
                $"(extension: '{fileExtension}', extractor: {extractor.GetType().Name}). " +
                "The document may be empty or in an unsupported format.");

        _logger.LogDebug("Extracted {SectionCount} section(s) from '{SourceId}'",
            extracted.Sections.Count, sourceId);

        // 3. Read the header from the document as extracted, then shape what is chunked and handed to records
        var (prefix, headerFields, kept) = ReadHeader(extracted, tags);
        extracted = Shaped(extracted);

        // 4. Chunk, each with the documents its section links to when the host asked for them
        var (chunks, links) = Chunk(extracted, sourceId);

        if (chunks.Count == 0)
            throw new InvalidOperationException(
                $"Chunking produced 0 chunks for '{sourceId}' " +
                $"({extracted.Sections.Count} sections were extracted). " +
                "Check the chunker configuration or document content.");

        _logger.LogDebug("Chunked '{SourceId}' into {ChunkCount} chunk(s)", sourceId, chunks.Count);

        // 5. Build documents with metadata, and the header's fields when the host asked for them
        var ids = ChunkIds(sourceId, chunks);
        var documents = chunks.Select((c, i) =>
        {
            var metadata = new Dictionary<string, string>(c.Metadata) { ["source"] = sourceId };
            foreach (var (key, value) in headerFields)
                metadata.TryAdd(key, value);
#pragma warning disable ANNKEEXP004 // LinkPatterns and the header keys are experimental; using them here is the processor's own business.
            metadata[DocumentHeaderOptions.DocumentChunkKey] = "true";
            if (kept.Count > 0)
                metadata[DocumentHeaderOptions.HeaderFieldsKey] = System.Text.Json.JsonSerializer.Serialize(kept);
            if (LinkPatterns is { Count: > 0 } patterns)
            {
                foreach (var (key, value) in DocumentLinks.Find(patterns, c.Text))
                    metadata.TryAdd(key, value);
            }
            foreach (var target in links[i])
                metadata.TryAdd(HyperlinkOptions.KeyFor(target), $"{HyperlinkOptions.DocumentKind}:{target}");
#pragma warning restore ANNKEEXP004

            if (description is { Length: > 0 })
                metadata["description"] = description;

            if (tags is not null)
            {
                foreach (var (key, value) in tags)
                    metadata.TryAdd(key, value);
            }

#pragma warning disable ANNKEEXP004 // the header keys are experimental; writing them is the processor's own business.
            metadata[DocumentHeaderOptions.ProcessorKeysKey] = System.Text.Json.JsonSerializer.Serialize(
                metadata.Keys.Order(StringComparer.Ordinal));
#pragma warning restore ANNKEEXP004

            return new KnowledgeDocument
            {
                Id = ids[i],
                Text = prefix is null ? c.Text : $"{prefix}\n{c.Text}",
                Metadata = metadata
            };
        }).ToList();

        // 6. Write what changed since the source was last indexed, and delete its chunks no longer in the document
        var written = await WriteAsync(sourceId, documents, ct);

        // 7. Records, when the host asked for them: after the chunks, from the same document and header.
#pragma warning disable ANNKEEXP004 // Records is experimental; calling it here is the processor's own business.
        var records = Records is null ? (Stored: 0, Refused: 0) : await Records.ExtractAsync(sourceId, extracted, headerFields, ct);
#pragma warning restore ANNKEEXP004

        // 8. Entities, when the host asked for them: of the chunks stored and not read before. Last, so an exception
        // from the reader's model leaves the chunks and records stored.
        var (entitiesRead, entitiesFailed) = await ReadEntitiesAsync(sourceId, extracted, chunks, ids, ct);

        _logger.LogInformation(
            "Processed '{SourceId}': {SectionCount} sections, {ChunkCount} chunks stored ({WrittenCount} written), {EntitiesRead} read into entities ({EntitiesFailed} failed), {RecordCount} records stored, {RecordsRefused} refused",
            sourceId, extracted.Sections.Count, documents.Count, written, entitiesRead, entitiesFailed, records.Stored, records.Refused);

        return new ProcessingResult(
            Sections: extracted.Sections.Count,
            Chunks: documents.Count,
            Source: sourceId,
            Description: description ?? string.Empty,
            Records: records.Stored,
            RecordsRefused: records.Refused);
    }

    /// <summary>
    /// Reads the chunks <see cref="Entities"/>' index does not hold as read into entities and adds them to it; returns
    /// how many were read and how many of those failed. Nothing when <see cref="Entities"/> isn't set.
    /// </summary>
#pragma warning disable ANNKEEXP004 // Entities is experimental; reading it here is the processor's own business.
    private async Task<(int Read, int Failed)> ReadEntitiesAsync(
        string sourceId, ExtractedDocument extracted, IReadOnlyList<DocumentChunk> chunks, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (Entities is not { } entities)
            return (0, 0);

        var title = extracted.Metadata?.GetValueOrDefault("title") is { Length: > 0 } t ? t : sourceId;
        var unread = new List<EntityPassage>();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (!await entities.Index.IsReadAsync(ids[i], ct).ConfigureAwait(false))
                unread.Add(new EntityPassage(ids[i], sourceId, title, chunks[i].Text));
        }
        if (unread.Count == 0)
            return (0, 0);

        var read = await entities.Reader.ReadPassagesAsync(unread, ct).ConfigureAwait(false);
        foreach (var passage in read)
            await entities.Index.AddAsync(passage, ct).ConfigureAwait(false);
        return (unread.Count, read.Count(p => p.Error is not null));
    }
#pragma warning restore ANNKEEXP004

    /// <summary>
    /// Each chunk's id, <c>{source}:chunk:{hash}</c>: the first 16 hex digits of the SHA-256 of its text
    /// (<see cref="Normalised"/>), so an edit to case, punctuation or spacing changes no id. A text met again in the
    /// document gets its occurrence number, <c>{hash}-2</c>, <c>-3</c>…
    /// </summary>
    private static IReadOnlyList<string> ChunkIds(string sourceId, IReadOnlyList<DocumentChunk> chunks)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return [.. chunks.Select(c =>
        {
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Normalised(c.Text))))[..16];
            var occurrence = seen[hash] = seen.GetValueOrDefault(hash) + 1;
            return occurrence == 1 ? $"{sourceId}:chunk:{hash}" : $"{sourceId}:chunk:{hash}-{occurrence}";
        })];
    }

    /// <summary>
    /// <paramref name="text"/> composed (Unicode form C, when it is valid Unicode) and lower-cased, read a code point at a
    /// time, with every run of code points that are not letters, digits or combining marks made one space and the
    /// spaces at either end left out.
    /// </summary>
    private static string Normalised(string text)
    {
        string composed;
        try
        {
            composed = text.Normalize(System.Text.NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            composed = text;
        }

        var normalised = new System.Text.StringBuilder(composed.Length);
        Span<char> utf16 = stackalloc char[2];
        var gap = false;
        foreach (var rune in composed.EnumerateRunes())
        {
            if (!System.Text.Rune.IsLetterOrDigit(rune)
                && System.Text.Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.NonSpacingMark
                    or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark))
            {
                gap = normalised.Length > 0;
                continue;
            }

            if (gap)
                normalised.Append(' ');
            gap = false;
            normalised.Append(utf16[..System.Text.Rune.ToLowerInvariant(rune).EncodeToUtf16(utf16)]);
        }

        return normalised.ToString();
    }

    /// <summary>
    /// Stores <paramref name="documents"/> in place of the chunks of <paramref name="sourceId"/> this processor wrote
    /// (those carrying <see cref="DocumentHeaderOptions.DocumentChunkKey"/>), and returns how many were written. On a
    /// store that lists, a chunk stored with the same id and text is not written again: only its metadata is updated,
    /// when what the processor writes changed, keeping keys something else gave it; one whose text changed is written
    /// with those keys too; the source's chunks no longer in the document are deleted once those are written, so a write
    /// that throws leaves every chunk stored before it, and a store with a size limit needs room for both for the
    /// length of the write. On a store that can't list, the source's chunks are deleted and
    /// every document written. Anything else stored under the source stays.
    /// </summary>
#pragma warning disable ANNKEEXP004 // the marker key, AnyOf and listing are experimental; using them is the processor's own business.
    private async Task<int> WriteAsync(string sourceId, IReadOnlyList<KnowledgeDocument> documents, CancellationToken ct)
    {
        var own = ChunksOf(sourceId);
        if (await _store.TryListAsync(own, int.MaxValue, ct).ConfigureAwait(false) is not { } stored)
        {
            await _store.DeleteAsync(own, ct).ConfigureAwait(false);
            await _store.UpsertAsync(documents, ct).ConfigureAwait(false);
            return documents.Count;
        }

        var ids = documents.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var gone = stored.Where(c => !ids.Contains(c.Id)).Select(c => c.Id).ToList();
        var byId = stored.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var changed = new List<KnowledgeDocument>();
        var updates = new List<(KnowledgeChunk Stored, Dictionary<string, string> Metadata)>();
        foreach (var document in documents)
        {
            if (!byId.TryGetValue(document.Id, out var old))
            {
                changed.Add(document);
                continue;
            }

            var metadata = Kept(old.Metadata, document.Metadata);
            if (old.Text != document.Text)
                changed.Add(document with { Metadata = metadata });
            else if (metadata.Count != old.Metadata.Count || metadata.Any(m => old.Metadata.GetValueOrDefault(m.Key) != m.Value))
                updates.Add((old, metadata));
        }

        if (changed.Count > 0)
        {
            Catalog.CatalogAwareKnowledgeStore.Deleting.Value = gone.ToHashSet(StringComparer.Ordinal);
            try
            {
                await _store.UpsertAsync(changed, ct).ConfigureAwait(false);
            }
            finally
            {
                Catalog.CatalogAwareKnowledgeStore.Deleting.Value = null;
            }
        }

        if (gone.Count > 0)
        {
            var filter = own.Copy();
            filter.AnyOf["id"] = gone;
            await _store.DeleteAsync(filter, ct).ConfigureAwait(false);
        }
        await DeleteUnmarkedAsync(sourceId, ct).ConfigureAwait(false);

        foreach (var (old, metadata) in updates)
            await ((IListableKnowledgeStore)_store).UpdateMetadataAsync(old, metadata, ct).ConfigureAwait(false);
        return changed.Count;
    }

    /// <summary>
    /// The metadata a chunk stored as <paramref name="stored"/> is given now: <paramref name="written"/>, what the
    /// processor writes, over the keys of <paramref name="stored"/> it did not write itself
    /// (<see cref="DocumentHeaderOptions.ProcessorKeysKey"/>).
    /// </summary>
    private static Dictionary<string, string> Kept(IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string> written)
    {
        string[] processors;
        try
        {
            processors = stored.TryGetValue(DocumentHeaderOptions.ProcessorKeysKey, out var json)
                ? System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? []
                : [];
        }
        catch (System.Text.Json.JsonException)
        {
            processors = [];
        }

        var metadata = new Dictionary<string, string>(stored);
        foreach (var key in processors)
            metadata.Remove(key);
        foreach (var (key, value) in written)
            metadata[key] = value;
        return metadata;
    }

    /// <summary>
    /// Deletes the chunks of <paramref name="sourceId"/> written before chunks carried
    /// <see cref="DocumentHeaderOptions.DocumentChunkKey"/>, whose ids run <c>{source}:chunk:0</c>, <c>:1</c>… from 0 with
    /// no gap. They are looked for by id, a block at a time, until a block has none stored.
    /// </summary>
    private async Task DeleteUnmarkedAsync(string sourceId, CancellationToken ct)
    {
        const int block = 256;
        for (var first = 0; ; first += block)
        {
            var unmarked = new KnowledgeFilter
            {
                ["source"] = sourceId,
                AnyOf = { ["id"] = [.. Enumerable.Range(first, block).Select(i => $"{sourceId}:chunk:{i}")] },
            };
            if (await _store.TryListAsync(unmarked, block, ct).ConfigureAwait(false) is not { Count: > 0 })
                return;
            await _store.DeleteAsync(unmarked, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The chunks of <paramref name="sourceId"/> this processor wrote: those carrying
    /// <see cref="DocumentHeaderOptions.DocumentChunkKey"/>, not anything else stored under the source.
    /// </summary>
    internal static KnowledgeFilter ChunksOf(string sourceId) =>
        new() { ["source"] = sourceId, [DocumentHeaderOptions.DocumentChunkKey] = "true" };
#pragma warning restore ANNKEEXP004

    /// <summary>
    /// The line that goes on top of each chunk (<c>[Title: … · Date: …]</c>), and the fields that go into its metadata
    /// with the date as <see cref="DocumentHeaderOptions.EffectiveAtKey"/>; nothing when <see cref="Headers"/> isn't set.
    /// </summary>
#pragma warning disable ANNKEEXP004 // Headers is experimental; reading it here is the processor's own business.
    private (string? Prefix, IReadOnlyDictionary<string, string> Fields, IReadOnlyList<string> Kept) ReadHeader(
        ExtractedDocument extracted, IReadOnlyDictionary<string, string>? tags)
    {
        if (Headers is not { } headers)
            return (null, new Dictionary<string, string>(), []);

        // What the document says, then what the caller knows about it (metadata kept beside it), compared without case.
        var read = new Dictionary<string, string>(headers.Read(extracted), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in tags ?? new Dictionary<string, string>())
            read.TryAdd(key, value);

        var kept = headers.Fields.Where(read.ContainsKey).ToList();
        var fields = kept.ToDictionary(key => key, key => read[key], StringComparer.Ordinal);
        if (headers.DateField is { } dateField
            && read.TryGetValue(dateField, out var dateText)
            && (headers.ParseDate ?? DocumentHeaders.DateIn)(dateText) is { } date)
        {
            fields[DocumentHeaderOptions.EffectiveAtKey] = date.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (headers.SupersededBy?.Invoke(read) is { Count: > 0 } supersededBy)
            fields[DocumentHeaderOptions.SupersededByKey] = string.Join(", ", supersededBy);

        if (headers.Replaces?.Invoke(read) is { Count: > 0 } replaces)
            fields[DocumentHeaderOptions.ReplacesSourcesKey] = System.Text.Json.JsonSerializer.Serialize(replaces);

        foreach (var updated in headers.Updates?.Invoke(read) ?? [])
            fields[$"{DocumentLinks.Prefix}{DocumentHeaderOptions.UpdatesKind}:{updated}"] = $"{DocumentHeaderOptions.UpdatesKind}:{updated}";

        var shown = kept.Select(key => $"{key}: {read[key]}").ToList();
        return (shown.Count == 0 ? null : $"[{string.Join(" · ", shown)}]", fields, kept);
    }

    /// <summary>
    /// The document's chunks, and for each the source ids of the documents its section links to. Without
    /// <see cref="Hyperlinks"/> the chunker is given the whole document and no chunk has links; with it, one section at a
    /// time, so each chunk's section is known.
    /// </summary>
    private (IReadOnlyList<DocumentChunk> Chunks, IReadOnlyList<IReadOnlyList<string>> Links) Chunk(
        ExtractedDocument extracted, string sourceId)
    {
        if (Hyperlinks is not { } hyperlinks)
        {
            var whole = _chunker.Chunk(extracted);
            return (whole, [.. whole.Select(_ => (IReadOnlyList<string>)[])]);
        }

        var chunks = new List<DocumentChunk>();
        var links = new List<IReadOnlyList<string>>();
        foreach (var section in extracted.Sections)
        {
            var sectionChunks = _chunker.Chunk(extracted with { Sections = [section] });
            IReadOnlyList<string> targets = [.. (section.Links ?? [])
                .Select(link => hyperlinks.Resolve(sourceId, link.Uri))
                .OfType<string>()
                .Where(target => target.Length > 0)
                .Distinct(StringComparer.Ordinal)];
            chunks.AddRange(sectionChunks);
            links.AddRange(sectionChunks.Select(_ => targets));
        }

        return (chunks, links);
    }

    /// <summary>The document with <see cref="DropSections"/> left out and <see cref="CleanText"/> applied.</summary>
    private ExtractedDocument Shaped(ExtractedDocument extracted)
    {
        if (DropSections is not { Count: > 0 } && CleanText is null)
            return extracted;

        var drop = new HashSet<string>(DropSections ?? [], StringComparer.OrdinalIgnoreCase);
        var sections = extracted.Sections
            .Where(s => s.SectionTitle is null || !drop.Contains(s.SectionTitle.Trim()))
            .Select(s => CleanText is null ? s : s with { Text = CleanText(s.Text) })
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .ToList();
        return extracted with { Sections = sections };
    }
#pragma warning restore ANNKEEXP004
}
