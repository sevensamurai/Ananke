<!-- topic: long-term-memory, tags: memory, knowledge, vector, embedding, search, ingestion, knowledge-base, catalog -->
# 06 — Long-Term Memory

Build a knowledge pipeline that extracts, chunks, embeds, and stores documents
for semantic search — with agent-driven ingestion, catalog discovery, and
time-decay reranking.

**Demo:** [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo)

**Measured:** [Knowledge Benchmarks](../benchmarks.md) runs this pipeline's keyword, vector and hybrid search, in memory
and on Postgres, on three public benchmarks. At finding documents, vector search matches the embedder's published
figure and keyword search is level with BM25 or just below it; at answering from several articles, it is at least as
good as Cognee, not shown better; on chains one search cannot follow, it is weak. The page says what the figures do not
show.

---

## The Knowledge Pipeline

Ananke's memory system follows a composable pipeline:

```
Document → Extract → Chunk → Embed → Store → Search
```

| Component | Interface | What it does |
|---|---|---|
| Extractor | `IDocumentExtractor` | Converts raw formats (PDF, Markdown, plain text) to normalized Markdown |
| Chunker | `IDocumentChunker` | Splits documents at heading boundaries with configurable overlap |
| Embedding | `IEmbeddingModel` | Converts text chunks into vector representations |
| Store | `IKnowledgeStore` | Stores chunks and searches them by embedding, by keyword or both, with metadata filters |
| Processor | `DocumentProcessor` | Orchestrates the full pipeline |

---

## Quick Start — Programmatic Ingestion

```csharp
using Ananke.Documents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.OpenAI;

// 1. Set up the pipeline components
var embeddingModel = OpenAIEmbeddingModel.Create(apiKey);
var knowledgeStore = new InMemoryKnowledgeStore(embeddingModel);
var processor = new DocumentProcessor(
    new HttpClient(),
    [new PdfExtractor(), new MarkdownExtractor()],
    new SlidingWindowChunker(),
    knowledgeStore);

// 2. Ingest a PDF
await using var pdf = File.OpenRead("onboarding-policy.pdf");
var result = await processor.ProcessAsync(pdf, ".pdf", "onboarding-policy");
Console.WriteLine($"{result.Sections} sections, {result.Chunks} chunks stored");

// 3. Search
var hits = await knowledgeStore.SearchAsync("onboarding process for new engineers");
foreach (var hit in hits)
    Console.WriteLine($"  [{hit.Score:F2}] {hit.Text[..80]}...");
```

**A chunk's id** is `{source}:chunk:{hash}`: a hash of its text (before the header line, lower-cased, with
punctuation and spacing left out), so editing one passage of a document leaves the ids of the others as they are, and
whatever your code keeps against a chunk id still points at the same passage. A text that occurs twice in a document
gets its occurrence number on the second id (`{hash}-2`).

**Indexing a source again** replaces the chunks the processor wrote for it, and only those: each carries
`document_chunk: true` in its metadata (`DocumentHeaderOptions.DocumentChunkKey`), and only chunks of the source carrying
it are deleted, so anything else your code stores under the same `source` stays. When the store can list
(`IListableKnowledgeStore`: in-memory, Postgres, Qdrant), a chunk whose text didn't change is not written again: metadata
keys your code gave it (`UpdateMetadataAsync`) stay, while those the processor writes (`processor_keys` names them) are
brought up to date; chunks no longer in the document are deleted once the changed ones are written (so a write that
fails keeps the old passages, and a store with a size limit needs room for both), and so are chunks indexed before they carried the
marker (ids `{source}:chunk:0`, `:1`…). A store that can't list has every chunk of the source deleted and written again,
and keeps those older chunks until you delete them once, by their ids or by `source`.
`LinkedDocumentReader`, `AutoDescribeAsync` and `DocumentLinkExtractor` read only the chunks carrying the marker too, so
a note your code stores under a `source` is not read as a passage of the document; chunks indexed without it are not
read by them until their source is indexed again.
`CatalogAwareKnowledgeStore` builds and counts a source's catalog entry from those chunks alone once the source has
any, so upserting or deleting your note leaves the entry as it is; a source with none of them is catalogued from
everything stored under it, as before.

---

## Agent-Driven Ingestion

Give an agent tools to index documents and search them in the same conversation:

```csharp
using Ananke.Orchestration.Agents;

// KnowledgeTools provides both process_document and search_knowledge
var tools = KnowledgeTools.Create(processor, knowledgeStore,
    searchDescription: "Search indexed engineering reference materials.",
    describeModel: model);  // auto-generate LLM summaries on ingest

await StreamingChatWorkflow.Create("chat", model)
    .WithSystemPrompt("You can index documents and search them for the user.")
    .WithTools(tools)
    .OnTextDelta(async delta => Console.Write(delta))
    .Build()
    .RunAsync(new StreamingChatState
    {
        Messages = [AgentMessage.User(
            "Index https://example.com/design-patterns.pdf and tell me about the factory pattern")]
    });
```

The user says *"index this PDF"*, the agent processes it, and it's immediately
searchable — no admin panel, no batch job.

---

## Search-Only Tool

If documents are pre-indexed, give the agent a search-only tool:

```csharp
var tools = KnowledgeSearchTool.Create("knowledge", knowledgeStore,
    description: "Search the knowledge base for information from indexed documents.");

await StreamingChatWorkflow.Create("chat", model)
    .WithSystemPrompt("Use search_knowledge to find information from indexed documents.")
    .WithTools(tools)
    .OnTextDelta(async delta => Console.Write(delta))
    .Build()
    .RunAsync(new StreamingChatState
    {
        Messages = [AgentMessage.User("What's the onboarding process for new engineers?")]
    });
```

### Questions That Span Documents

A question that compares two documents needs a passage from each, but one long document can fill every result. Limit
how many results come from one document (`source`), and join a document's best passages into one result so the top
results count documents:

```csharp
var tools = KnowledgeSearchTool.Create("knowledge", knowledgeStore, defaultOptions: new SearchOptions
{
    Mode = SearchMode.Sparse,
    TopK = 6,
    MaxPerSource = 3,       // up to three passages from one document…
    JoinPerSource = true,   // …joined into one result, so TopK counts documents
});
```

A store ranks more candidates to fill `TopK` (`SearchResultLimits.Candidates`). Without `JoinPerSource`, each passage
is a result of its own and `MaxPerSource` only caps them.

---

## Document Extractors

### PDF Extractor

Extracts text from PDFs preserving headings, links, and structure as Markdown:

```csharp
using Ananke.Documents;

var extractor = new PdfExtractor();
// Used automatically by DocumentProcessor when content type is ".pdf" or "application/pdf"
```

### Markdown Extractor

Parses Markdown structure into normalized sections:

```csharp
var extractor = new MarkdownExtractor();
// Used for ".md" content types
```

### Plain Text Extractor

```csharp
var extractor = new PlainTextExtractor();
// Used for ".txt" content types
```

### Reading a Document's Header

Most documents say what they are near the top: a title, a status, a date. Give `DocumentProcessor` a header reader
(experimental: `ANNKEEXP004`), name the fields to keep, and each chunk starts with them and carries them in its
metadata, so a passage says where it is from and how current it is:

```csharp
#pragma warning disable ANNKEEXP004
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Headers = new DocumentHeaderOptions
    {
        Read = DocumentHeaders.Combine(DocumentHeaders.FromFrontMatter, DocumentHeaders.FromStatusSection),
        Fields = ["Title", "Status", "Date"],
        DateField = "Date",
    },
};
// Each chunk's text starts "[Title: … · Status: … · Date: 2026-11-02]".
```

Readers for the common shapes, each from the extracted document to fields compared without case:

| Reader | Reads | As written in |
|---|---|---|
| `FromFrontMatter` | YAML front matter (which `MarkdownExtractor` reads into the document's metadata) | Jekyll, Hugo, Docusaurus, Obsidian, MADR |
| `FromFieldBlock` | `Key: value` lines at the very top, indented lines continuing | PEPs, mail-style headers |
| `FromStatusSection` | the first heading, a `## Status` section's first line, a `Date:` line | Nygard-style decision records |
| `FromMarkdown` | the first heading, and `**Key:** value` or `**Key**: value` in the first section, or the second when the first has none | many hand-written notes |

`Combine` tries several, taking each field from the first that has it; `Read` can be any function of your own, for a
layout of its own.

- **Only the fields named are kept.** Every field read counts for the date and superseding, but only those in
  `Fields` go on chunks, into metadata, or to the records step. None by default: headers are often where people are
  named.
- **Metadata kept beside a document** — a `kep.yaml`, a database row — goes in as `ProcessAsync`'s `tags`: a tag
  fills a field the document doesn't give. Tags are also written to every chunk's metadata, whatever `Fields` names,
  so pass only what may be stored: the superseding lists of a `kep.yaml`, not its authors.
- **The date field's first date** is written as `effective_at`: `2026-11-02`, `05-Jul-2001`, `July 5, 2001`, or
  `June 2022` (its first day). `ParseDate` replaces the parser. A `CatalogAwareKnowledgeStore` keeps it as the entry's
  `EffectiveAt`, and time decay ages the document from it. An `effective_at` your own code writes is read the same way
  by every store and reader (listings, the catalog, `LinkedDocumentReader`, `search_knowledge`): a date only in the
  forms Qdrant's datetime index reads, `yyyy-M-d` optionally followed by `T` or a space and a time, an offset, `Z` or
  `UTC` (`2026-03-04`, `2026-03-04 10:00:00`, `2026-03-04T10:00:00+02:00`; `KnowledgeDateOrder` lists them all and
  `KnowledgeDateOrder.ReadDate` reads them). `03/04/2026` or `today` gives a catalog entry no `EffectiveAt`, comes
  after the dated chunks in a listing by date, and `search_knowledge` prints it as written.
- **`DropSections`** leaves sections out by heading (an *Authors' Addresses*, an attendee list, a template's
  checklist), and **`CleanText`** cleans each section's text (page footers) before chunking and records. The header is
  read before either.

### Dated Records

Passages answer "what does this say". A knowledge base about decisions also needs "what was decided, when, and what
did it replace" — which a passage may hold without search finding it. `DatedRecordExtractor<TRecord>`
(experimental: `ANNKEEXP004`) reads typed records from each document with one model call held to your record type's
JSON schema, and keeps them in a store of their own, replaced whenever their document is indexed again:

```csharp
#pragma warning disable ANNKEEXP004
public enum DecisionStatus { Decided, Proposed, Parked, Rejected, Replaced }
public sealed record Decision(string Statement, DecisionStatus Status, string? Date, string? Replaces);

var records = new InMemoryKnowledgeStore(embeddingModel);   // or a second Postgres table
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Headers = new DocumentHeaderOptions { Read = DocumentHeaders.FromMarkdown, DateField = "Date" },
    Records = new DatedRecordExtractor<Decision>(
        extractionModel.WithSpendingLimit(new SpendingLimit(maxCost: 1m, maxCappedReplies: 3)),
        records,
        new DatedRecordOptions<Decision>
        {
            Instructions = "Extract the decisions this document records, one sentence each. Name no people.",
            Text = d => d.Statement,
            Date = d => d.Date,
            Replaces = d => d.Replaces,
        }),
};
```

Each record carries its source, its date (its own, else the document's, as `effective_at`), what it replaces, the
header's fields, and itself as JSON — `DatedRecordExtractor<Decision>.Read(chunk)` returns the typed record. A
`Keep` function applies a rule of yours before anything is stored. A reply that isn't the schema's JSON throws
`RecordExtractionException`, and the source is left with no records rather than stale ones.

**Records need a store of their own**, never the processor's: there a search would find them among the passages, and a
`CatalogAwareKnowledgeStore` would take them for the document's chunks. Setting `Records` to a step that writes to the
processor's store (an extractor or a `DatedRecordWriter`, as its `IDocumentRecords.WritesTo` names them) throws
`ArgumentException`, also when either side reaches it through a `LinkedKnowledgeStore`, `CatalogAwareKnowledgeStore` or
`EntityScopedKnowledgeStore` (any `IKnowledgeStoreDecorator`), unless both are scoped to different entities. Past
those, stores are told apart by reference: two store instances over one table or collection, or a store behind a
decorator of your own, are not told apart, so a second Postgres table means a table of its own, not the same table
twice.

**Several record types on one document.** Each record type has its own extractor, with its own schema, instructions
and model call. To keep them in one store, give each a `RecordType`: its records are stored as
`{source}:record:{type}:{n}` with the type as `record_type` metadata, and indexing the document again replaces only
that type's records. Hand the extractors to the processor together as a `CompositeDocumentRecords`, and read each type
with a reader given the same name. `CompositeDocumentRecords` throws `ArgumentException` for extractors that would
delete each other's records: one with no `RecordType` beside another extractor on its store, or two with the same
`RecordType` on one store. A store reached through a `LinkedKnowledgeStore`, `CatalogAwareKnowledgeStore` or
`EntityScopedKnowledgeStore` counts as the store they decorate, so an extractor on an entity-scoped store beside one of
its `RecordType` on the store it scopes is refused, while two scoped to different entities are not, and each keeps its
own records: an `EntityScopedKnowledgeStore` puts its entity in the ids it writes in the store it scopes
(`{entity}:{source}:record:{type}:{n}`, as for chunks) and gives back the ids without it; past that, stores
are told apart by reference, so two store instances over one table or collection are not told apart: give the
extractors the same instance.

```csharp
public sealed record Question(string Asked, string Owner);

var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Records = new CompositeDocumentRecords(
        new DatedRecordExtractor<Decision>(extractionModel, records, new DatedRecordOptions<Decision>
        {
            Instructions = "Extract the decisions this document records, one sentence each. Name no people.",
            Text = d => d.Statement,
            Date = d => d.Date,
            RecordType = "decision",
        }),
        new DatedRecordExtractor<Question>(extractionModel, records, new DatedRecordOptions<Question>
        {
            Instructions = "Extract the questions this document leaves open, one sentence each.",
            Text = q => q.Asked,
            Fields = q => new Dictionary<string, string> { ["owner"] = q.Owner },
            RecordType = "question",
        })),
};
// …
var decisions = await new DatedRecordReader<Decision>(records, recordType: "decision").SearchAsync("telemetry");
var questions = await new DatedRecordReader<Question>(records, recordType: "question").ListAsync();
```

The steps run in turn. One whose reply can't be read leaves its type with no records and doesn't stop the others; its
`RecordExtractionException` is thrown once they have run (an `AggregateException` when more than one failed). Without
`RecordType` an extractor replaces every extracted record of the source in its store, so each extractor sharing a store needs a
name of its own. An extractor given a `RecordType` doesn't delete the records it stored without one: delete those by
their `source` before indexing again.

**A record cites its passage.** A schema checks a record's shape, not whether its document says it. Ask for a quote
with each record and name it with `Quote`: a record is then stored only when its quote is found in one section of the
document's text (as the records step receives it, after `CleanText`), ignoring case and runs of whitespace. Nothing is
matched by similarity, and a record with no quote isn't stored. A stored record keeps its quote as `quote` metadata and
the title of its section as `section`, and the reader returns both. `ProcessingResult.RecordsRefused` counts the records
read but not stored, for their quote or by `Keep`: without a `Keep`, a count near `Records` or above it says the model
paraphrases.

```csharp
public sealed record Decision(string Statement, string Quote, string? Date);

new DatedRecordOptions<Decision>
{
    Instructions = "Extract the decisions this document records, one sentence each, each with the words of the "
        + "document that say it, copied exactly. Name no people.",
    Text = d => d.Statement,
    Quote = d => d.Quote,
    Date = d => d.Date,
};
// …
foreach (var d in await new DatedRecordReader<Decision>(records).SearchAsync("identity provider"))
    Console.WriteLine($"{d.Text} ({d.Source}, {d.Section}): \"{d.Quote}\"");
```

**Records people write.** Notes and highlights people add to a document go into the same store with a
`DatedRecordWriter<TRecord>` (experimental: `ANNKEEXP004`), with no model call: give it the options its type's
extractor has (it doesn't read `Instructions` or `Keep`) and store each record under an id of your own. It is stored
as an extractor stores a record — its text, its own date, what it replaces, its fields, its quote as `quote`, its
`record_type` — with `written` metadata, and the reader returns it beside the extracted records. An extractor deletes
only what it extracted (`extracted` metadata), so indexing the document again leaves written records alone. Hand the
writer to the processor beside the extractors, and each time the document is indexed again it checks every written
record's quote against the document's text, as an extractor checks quotes: a record whose quote is no longer there is
kept and marked with `passage_gone` metadata, which the reader returns as `PassageGone` (and `list_records` says);
once the quote is back, the mark is cleared. A record with no quote is never marked. An id of the form an extractor
gives (`{source}:record:…`) is refused. What to show or delete is yours: a delete whose filter has
`written` removes written records only, never extracted ones.

```csharp
public sealed record Note(string Text, string? Quote, string? Date, string Subject);

var noteOptions = new DatedRecordOptions<Note>
{
    Text = n => n.Text,
    Quote = n => n.Quote,
    Date = n => n.Date,
    Fields = n => new Dictionary<string, string> { ["subject"] = n.Subject },
    RecordType = "note",
};
var notes = new DatedRecordWriter<Note>(records, noteOptions);
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Records = new CompositeDocumentRecords(decisionExtractor, notes),
};
// …
await notes.WriteAsync("0007.md", noteId, new Note("Ask ops before changing this", "stays on OpenIddict", null, subject));
foreach (var n in await new DatedRecordReader<Note>(records, recordType: "note").ListAsync(new KnowledgeFilter { ["source"] = "0007.md" }))
    Console.WriteLine(n.PassageGone ? $"{n.Text} (its passage is gone)" : $"{n.Text}: \"{n.Quote}\"");
// A person's notes, erased by the product:
await records.DeleteAsync(new KnowledgeFilter { [DatedRecordWriter<Note>.WrittenKey] = "true", ["subject"] = subject });
```

The writer lists a document's written records, so its store must be listable (`IListableKnowledgeStore`), and sets or
clears a mark with the store's `UpdateMetadataAsync`: only the record's metadata changes, its text isn't embedded again,
and only while the record is as it was listed, so a record written again or erased while its document is indexed keeps
that write or stays deleted. Records an
extractor stored before extractors marked theirs as `extracted` aren't deleted by it: delete them by their `source`
before indexing again.

**What is current.** `DatedRecordReader<TRecord>` searches the records and returns them newest first, each with
`ReplacedBy` set when it was replaced — explicitly only, never by similarity:

- its document's header says the document is superseded (`DocumentHeaderOptions.SupersededBy`, a function from the
  header's fields to what supersedes it; the catalog entry's `SupersededBy` is set from it too, so discovery leaves the
  document out), or
- a newer record returned with it names it in its `replaces`: every word of three or more letters there appears in
  the older record.

```csharp
Headers = new DocumentHeaderOptions
{
    Read = DocumentHeaders.FromMarkdown,
    DateField = "Date",
    SupersededBy = f => f.TryGetValue("Status", out var s) && s.StartsWith("Superseded") ? [s] : null,
},
// …
var decisions = await new DatedRecordReader<Decision>(records).SearchAsync("telemetry backend");
var current = decisions.Where(d => d.ReplacedBy is null);
```

**Superseded passages in a search.** `CatalogAwareKnowledgeStore.SearchAsync` writes each result's document date
(`effective_at`) and what supersedes it (`superseded_by`) from the catalog entry when the chunk doesn't carry them, so
a passage of a document only a newer one says it replaces (RFC 7231, replaced by RFC 9110) comes back marked, and
`search_knowledge` prints `Date:` and `Superseded by:` for it. By default that is all: the ranking is the store's.
`SupersededResults` (experimental: `ANNKEEXP004`) changes what happens to them — `Demote` ranks them below the
current results returned with them, `Exclude` leaves them out and asks the store for more until `TopK` current results
are found (asking for at most 16 times `TopK`):

```csharp
var store = new CatalogAwareKnowledgeStore(inner, catalog) { SupersededResults = SupersededResults.Demote };
```

A mark set from a newer document's `replaces_sources` follows that document: deleting it, or indexing it again
without the older source, clears the mark, unless another document still replaces the older one, which then supersedes
it (the newest). A mark the older document's own header gives stays. Over a store that can't list, marks stay as they
are.

**Lists, not searches.** A search returns the closest few, so a roundup ("every decision parked this quarter") can
miss some. A store that implements `IListableKnowledgeStore` — the in-memory, Postgres and Qdrant stores do, and the
scoped, catalog-aware and linked stores pass it through — lists every chunk whose metadata matches a filter. Given a
`KnowledgeDateOrder`, it lists newest first by a date in metadata, with an optional lower bound, ordered and cut at the
limit in the store's own query; chunks without the date, or whose value isn't a date as `KnowledgeDateOrder` says, come last. `UpdateMetadataAsync` gives a listed chunk new
metadata without embedding it again, only while it is still stored as it was listed. Name the record properties to keep as metadata with
`DatedRecordOptions.Fields`, then list by them:

```csharp
Fields = d => new Dictionary<string, string> { ["status"] = d.Status.ToString().ToLowerInvariant() },
// …
var parked = await reader.ListAsync(new KnowledgeFilter { ["status"] = "parked" }, since: quarterStart);
```

The reader lists the newest records first, by their `effective_at`. `DatedRecordTools.Create(reader, ["status"])`
gives agents the same as a `list_records` tool, with an optional parameter for each property named and `since`; when
more records match than it shows, it says so. Both are experimental: `ANNKEEXP004`.

### Links by Pattern

Some links need no model: a ticket key, a document's file name, a standard's number. Give
`DocumentProcessor.LinkPatterns` (and `DatedRecordOptions.LinkPatterns`, for records) patterns by the kind of thing
each finds, experimental: `ANNKEEXP004`. Each match in a chunk's or record's text is written into its metadata as
`entity:{kind}:{match}` = `{kind}:{match}`:

```csharp
#pragma warning disable ANNKEEXP004
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    LinkPatterns = new Dictionary<string, Regex>
    {
        ["card"] = new(@"\bZEN-\d+\b"),            // anchored to your own keys
        ["rfc"] = new(@"\bRFC ?(?<key>\d{3,4})\b"),  // a "key" group links just the number
    },
};

// Everything that mentions ZEN-6:
var mentions = await store.SearchAsync("ZEN-6", new SearchOptions
{
    Mode = SearchMode.Sparse,
    Filter = new KnowledgeFilter { ["entity:card:ZEN-6"] = "card:ZEN-6" },
});
```

Anchor a pattern to what it means in your documents: a loose `[A-Z]+-\d+` finds `UTF-8` and `SHA-256` as readily as
a ticket key. `DocumentStructureBuilder` (in `Ananke.Learning`)
turns the same metadata into `mentions` edges on an `IKnowledgeGraph`, marked `EdgeProvenance.Extracted`.

### Links to Other Documents

A document's own hyperlinks say what it builds on. Set `DocumentProcessor.Hyperlinks` (experimental: `ANNKEEXP004`)
and each hyperlink an extractor found in a section (`ExtractedSection.Links`) that resolves to a source id is written
into the metadata of that section's chunks as `entity:document:{source id}`. Relative links resolve against the
document's own source id by default, as a browser resolves them against the page's address; external URLs are
left out. Give `Resolve` your own mapping when your source ids are named otherwise:

```csharp
#pragma warning disable ANNKEEXP004
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Hyperlinks = new HyperlinkOptions(),   // or: new() { Resolve = (sourceId, uri) => ... }
};

// The documents plans/oauth.md links to, newest first, with their dates and what supersedes them:
var linked = await new LinkedDocumentReader(store, catalog).ListAsync("plans/oauth.md");
```

`LinkedDocumentReader` needs a store that lists (`IListableKnowledgeStore`); the catalog is optional.
`KnowledgeCatalogTools.CreateLinks(reader)` gives agents the same as a `list_linked_documents` tool. The documents
that link *to* one are an exact filter on `entity:document:{source id}`.

---

## Auto-Description

Generate an LLM summary of what the document covers:

```csharp
var result = await processor.ProcessAsync(stream, ".pdf", "design-patterns.pdf");

// Ask the LLM to summarize the document
result = await result.AutoDescribeAsync(model, knowledgeStore);
Console.WriteLine($"Description: {result.Description}");
```

---

## Knowledge Catalog

Wrap any knowledge store with a catalog layer for document-level discovery.
The catalog maintains metadata (keywords, categories, timestamps) automatically
as documents are ingested.

```csharp
// Create a catalog
var catalog = new InMemoryKnowledgeCatalog(embeddingModel);
// Or: new QdrantKnowledgeCatalog(qdrantClient, embeddingModel);

// LLM extracts keywords, category, and summary on ingest
var extractor = new CatalogKeywordExtractor(chatModel);

// Wrap the store — upserts now auto-maintain the catalog
var catalogStore = new CatalogAwareKnowledgeStore(
    knowledgeStore, catalog, extractor,
    new TimeDecayOptions { HalfLifeDays = 90, FloorWeight = 0.3f });
```

### Time-Decay Reranking

Fresher documents score higher. A document's age is counted from its own date (`CatalogEntry.EffectiveAt`, read
from its header) when it has one, and from when it was indexed otherwise, so re-indexing an old document doesn't
make it new. Configure the decay curve:

| Option | Default | Description |
|---|---|---|
| `HalfLifeDays` | 90 | After this many days, a document's weight drops to 50% |
| `FloorWeight` | 0.3 | Minimum weight — old documents never drop below this |

### Catalog Discovery Tools

Give agents tools to browse sources before deep-searching:

```csharp
var tools = KnowledgeSearchTool.Create("knowledge", catalogStore)
    .Merge(KnowledgeCatalogTools.Create(catalog));
```

`list_documents` lists every document whose header field has a value — every plan, with its status — newest first by
the document's own date. It reads the header fields ingestion kept (`DocumentHeaderOptions.Fields`), which a
`CatalogAwareKnowledgeStore` copies into each entry's `Fields`.

### Browsing the Catalog

```csharp
var entries = await catalog.BrowseAsync();
foreach (var entry in entries)
{
    Console.WriteLine($"  Source:   {entry.Source}");
    Console.WriteLine($"  Category: {entry.Category}");
    Console.WriteLine($"  Keywords: {string.Join(", ", entry.Keywords)}");
    Console.WriteLine($"  Summary:  {entry.Summary}");
    Console.WriteLine($"  Chunks:   {entry.ChunkCount}");
}

// Every plan, newest first by its own date:
var plans = await catalog.BrowseAsync(new CatalogBrowseOptions
{
    Field = "Type",
    Value = "plan",
    Order = CatalogBrowseOrder.EffectiveAt,
});
```

---

## Local embedding models

`OpenAIEmbeddingModel` takes an `endpoint`, so an Ollama or vLLM server serves embeddings the same way
it serves chat:

```csharp
var embeddingModel = OpenAIEmbeddingModel.Create(
    apiKey: "no-key-required",
    model: "nomic-embed-text",
    endpoint: new Uri("http://model-host:11434/v1"));
```

For a knowledge base this is often a stronger privacy argument than it is for chat — the documents
you ingest are the private material, and they never leave the host.

With no model server at all, `OnnxEmbeddingModel` (package `Ananke.Embeddings.Onnx`, experimental:
`ANNKEEXP004`) runs a BERT-style ONNX model in the process. Point it at a directory with the model and its
vocabulary; nothing is downloaded:

```csharp
#pragma warning disable ANNKEEXP004
using var embeddingModel = new OnnxEmbeddingModel(new OnnxEmbeddingOptions
{
    ModelDirectory = "/models/bge-small-en-v1.5",
    ModelFile = "model_optimized.onnx",
    Pooling = OnnxPooling.Cls,   // Mean for sentence-transformers models
});
```

Two consequences to plan for before you ingest anything:

- **Vector size must match the model.** Local embedders commonly emit 768 or 1024 dimensions against
  OpenAI's 1536. A Qdrant collection is created with a fixed vector size, so a mismatch is a
  collection you have to recreate, not a setting you can change.
- **Changing embedder invalidates the store.** Vectors produced by different models are not
  comparable, and nothing re-embeds silently on your behalf. Switching embedder means re-ingesting
  the corpus — including switching between a local model and a hosted one. Each embedder's
  `Identity` (an `EmbeddingModelIdentity`: provider, model, dimensions, revision) names the model, so
  a store can record it and refuse another.

See [17 — Local & self-hosted models](17-local-models.md) for the rest of the self-hosting picture.

## Persistent Store — Postgres

A host that already runs Postgres can keep its knowledge there, with pgvector (package `Ananke.Postgres`,
experimental: `ANNKEEXP004`). It does all three search modes: embedding (`Dense`), keyword (`Sparse`, Postgres
full-text search ranked by BM25 from the table's own lexeme counts) and both fused (`Hybrid`):

```csharp
#pragma warning disable ANNKEEXP004
await using var dataSource = NpgsqlDataSource.Create(connectionString);
var store = new PostgresKnowledgeStore(dataSource, embeddingModel, new PostgresKnowledgeOptions { Table = "docs_chunks" });
var catalog = new PostgresKnowledgeCatalog(dataSource, embeddingModel);

var results = await store.SearchAsync(query, new SearchOptions { Mode = SearchMode.Hybrid, TopK = 8 });
```

`Hybrid` fuses the two rankings by reciprocal rank, each with a weight of 1. `SearchOptions.DenseWeight` and
`KeywordWeight` change that: with `KeywordWeight = 2` a keyword match counts twice as much as an embedding match at
the same rank. Which weights rank best depends on the documents, so measure on your own before changing them. A weight of 0 leaves that ranking out; both 0 leaves
nothing to search, and `SearchAsync` throws an `ArgumentException`.

Each table records which embedder wrote it, and a store with a different embedder is refused rather than
returning meaningless matches. See [`Ananke.Postgres`](../../src/Ananke.Postgres/README.md) for the tables and
options.

## Persistent Store — Qdrant

For persistent, distributed vector storage, use Qdrant:

```bash
dotnet add package Ananke.Qdrant
```

```csharp
using Ananke.Qdrant;
using Qdrant.Client;

IKnowledgeStore store = new QdrantKnowledgeStore(
    new QdrantClient("localhost", 6334), embeddingModel);

IKnowledgeCatalog catalog = new QdrantKnowledgeCatalog(
    new QdrantClient("localhost", 6334), embeddingModel);
```

`QdrantKnowledgeStore` searches by embedding only (`Dense`); another `SearchMode` throws `NotSupportedException`.
Keyword and `Hybrid` search need the in-memory or Postgres store.

---

## What's Next

| Next guide | What you'll learn |
|---|---|
| [07 — Human-in-the-Loop](07-human-in-the-loop.md) | Pause workflows for human approval |
| [08 — State Machine](08-state-machine.md) | Production FSM for long-running services |

**Also see:** [EntityMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/EntityMemoryDemo) — per-entity memory isolation using `EntityMemoryProvider`; the same workflow handles multiple customers with fully isolated empirical and knowledge stores.

---

← [Back to Learning Path](../learning-path.md)
