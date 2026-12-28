# Ananke.Orchestration.Knowledge

[![NuGet](https://img.shields.io/nuget/v/Ananke.Orchestration.Knowledge.svg)](https://www.nuget.org/packages/Ananke.Orchestration.Knowledge)
[![License](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](https://github.com/sevensamurai/Ananke/blob/main/LICENSE)

Knowledge pipeline for Ananke — vector knowledge stores, document ingestion, chunking, embedding abstractions, knowledge catalogs, and optional cross-document linking.

## Install

```bash
dotnet add package Ananke.Orchestration.Knowledge
```

> **Note:** If you use `Ananke.Orchestration`, this package is already included as a transitive dependency.

## Quick start

### Semantic search

```csharp
using Ananke.Orchestration.Knowledge;

// InMemoryKnowledgeStore for dev/test; QdrantKnowledgeStore for production
var store = new InMemoryKnowledgeStore(embeddingModel);

await store.UpsertAsync([
    new KnowledgeDocument { Id = "doc-1", Text = "Ananke is a .NET agent orchestration library." },
    new KnowledgeDocument { Id = "doc-2", Text = "Workflows are built with a fluent graph-as-code API." },
]);

var results = await store.SearchAsync("how do I build a workflow?");
// results[0].Text => "Workflows are built with a fluent graph-as-code API."
```

### Filters

A `KnowledgeFilter` limits search, listing and delete to documents whose metadata matches. Each entry is one value a
key must hold; a key in `AnyOf` may hold several, and a document matches when its value is any of them. A document
matches when every entry and every `AnyOf` key holds; one value per key works as it always has. `AnyOf` is
experimental (`ANNKEEXP004`).

```csharp
var results = await store.SearchAsync("chip shortage", new SearchOptions
{
    Filter = new KnowledgeFilter
    {
        ["kind"] = "news",
        AnyOf = { ["outlet"] = ["TechCrunch", "The Verge"] },
    },
});
```

The in-memory, Postgres and Qdrant stores apply it in `SearchAsync`, `ListAsync` and `DeleteAsync`;
`EntityScopedKnowledgeStore`, `CatalogAwareKnowledgeStore` and `LinkedKnowledgeStore` pass it on unchanged. A key whose
`AnyOf` list is empty matches no document. On every store, `id` (an entry or in `AnyOf`) matches the chunk's id, not a
metadata key. `DeleteAsync` with an empty filter (no entries, no `AnyOf`) throws `ArgumentException` and deletes
nothing: name what to delete, by `source` for instance.

### Document ingestion pipeline

```csharp
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Documents;

var processor = new DocumentProcessor(
    new HttpClient(),
    [new PdfExtractor(), new MarkdownExtractor()],  // from Ananke.Documents
    new SlidingWindowChunker(),
    knowledgeStore);

await using var stream = File.OpenRead("architecture.pdf");
var result = await processor.ProcessAsync(stream, "application/pdf", sourceId: "arch-doc");
// result.ChunkCount => 42
```

### Knowledge catalog (two-phase discovery)

```csharp
using Ananke.Orchestration.Knowledge.Catalog;

var catalog = new InMemoryKnowledgeCatalog(embeddingModel);

// Wrap any store to auto-update catalog on upsert/delete
var catalogStore = new CatalogAwareKnowledgeStore(innerStore, catalog, enricher);

// Phase 1: discover relevant sources
var sources = await catalog.BrowseAsync(new CatalogBrowseOptions { Query = "deployment" });

// Phase 2: deep-search within matched sources
var chunks = await catalogStore.SearchAsync("kubernetes deployment", new SearchOptions
{
    Filter = new KnowledgeFilter { ["source"] = sources[0].Source }
});
```

### The documents a document links to

```csharp
#pragma warning disable ANNKEEXP004
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Hyperlinks = new HyperlinkOptions(),  // relative links resolve against the document's source id
};

var linked = await new LinkedDocumentReader(store, catalog).ListAsync("plans/oauth.md");
// linked[0].Source => "findings/audit.md", with its EffectiveAt and SupersededBy
```

How they are stored: with `DocumentProcessor.Hyperlinks` set, each hyperlink of a section (`ExtractedSection.Links`)
that `HyperlinkOptions.Resolve` maps to a source id is written into the metadata of every chunk of that section, as
`entity:document:{source id}` = `document:{source id}`. The default, `HyperlinkOptions.ResolveRelative`, resolves a
relative link against the document's own source id and leaves out external URLs and links within the document. The
links go with the document's chunks when it is indexed again, like the rest of their metadata. Off unless set.

How they are read: `LinkedDocumentReader.ListAsync(source)` lists the chunks `DocumentProcessor` wrote for that source
(those carrying `document_chunk: true`) through `IListableKnowledgeStore`, takes the distinct `entity:document:` keys,
and returns each target newest first, with its date and what supersedes it from the catalog when one is given, else
from the target's own chunks. No model call.
`KnowledgeCatalogTools.CreateLinks(reader)` (in `Ananke.Orchestration`) exposes it as the `list_linked_documents` tool.

### A document's entities

```csharp
#pragma warning disable ANNKEEXP004
var index = new EntityIndex(knowledgeGraph);  // any IKnowledgeGraph: InMemoryKnowledgeGraph, Memgraph
var processor = new DocumentProcessor(http, extractors, chunker, store)
{
    Entities = new DocumentEntityOptions(new ModelEntityReader(model), index),
};

await processor.ProcessAsync(stream, ".md", sourceId: "plans/oauth.md");
await index.MergeAliasesAsync(model);  // the alias pass is the caller's, after ingestion
var passages = await index.PassagesOfAsync("Nanjing");
```

Off unless `DocumentProcessor.Entities` is set; unset, ingestion makes no model call. Set, once a document's chunks are
stored, those the index does not hold as read (`EntityIndex.IsReadAsync`) are read into entities, all of the
document's in one `IEntityReader.ReadPassagesAsync` (`ModelEntityReader` reads them in windows of whole chunks), each
with the document's `title` metadata (else its source id) and its text without the header line, and added to the
index as `mentions` edges from `doc:{chunk id}`. A chunk's id comes from its text, so processing an unchanged document
again makes no model call, and a changed one reads only its new chunks; a chunk whose read failed is read again the
next time. The entities of chunks no longer stored stay on the graph: nothing is removed from it yet. The API is
experimental (`ANNKEEXP004`).

### Cross-document linking

```csharp
using Ananke.Orchestration.Knowledge.Linking;

// Opt-in via DI — decorates IKnowledgeStore with graph-expanded search
services.AddKnowledgeLinking(options =>
{
    options.AutoLinkOnIngest = true;       // LLM-based post-ingestion linking
    options.SimilarityThreshold = 0.7f;    // link documents above this score
});
```

`LinkedKnowledgeStore` adds a linked chunk only when the search's filter matches it, and reads it through the inner
store's listing when the inner store lists (`IListableKnowledgeStore`), so the query is embedded once per search. It
lists through its inner store too. Its `DeleteAsync` removes the links of the chunks it deletes before the chunks:
the ids a filter names, and, when the inner store lists, every chunk the filter matches. With an
`EntityScopedKnowledgeStore`, put the `LinkedKnowledgeStore` over the scoped store, not under it: its graph holds the
ids the scoped store gives back, without the entity.

## Key types

| Type | Kind | Purpose |
|------|------|---------|
| `IKnowledgeStore` | Interface | Vector-indexed store — `SearchAsync`, `UpsertAsync`, `DeleteAsync` |
| `InMemoryKnowledgeStore` | Class | In-process implementation for dev/test |
| `IKnowledgeCatalog` | Interface | Document-level metadata catalog for two-phase discovery |
| `InMemoryKnowledgeCatalog` | Class | In-process catalog implementation |
| `CatalogAwareKnowledgeStore` | Class | Decorator — auto-updates catalog on store operations |
| `IDocumentExtractor` | Interface | Extracts structured text from files (PDF, Markdown, etc.) |
| `IDocumentChunker` | Interface | Splits text into embedding-sized chunks |
| `SlidingWindowChunker` | Class | Sliding window chunker with configurable overlap |
| `DocumentProcessor` | Class | Orchestrates the full extract → chunk → embed → store pipeline |
| `DocumentSummarizer` | Class | Uses an LLM to generate knowledge base descriptions |
| `HyperlinkOptions` | Record | How `DocumentProcessor` stores a section's hyperlinks as links to other documents |
| `LinkedDocumentReader` | Class | Lists the documents a document links to, from the stored links |
| `DocumentLinkExtractor` | Class | Discovers semantic links between documents via LLM |
| `LinkedKnowledgeStore` | Class | Decorator — expands search results through document link graph |
| `IEntityReader` | Interface | Reads passages, or a question, into the people, organisations, works, places and dates they name (experimental) |
| `ModelEntityReader` | Class | `IEntityReader` with a model: passages read in calls of whole passages, each entity's quote checked against its passage |
| `DocumentEntityOptions` | Record | How `DocumentProcessor` reads a document's chunks into entities as it stores them (experimental) |
| `EntityIndex` | Class | Keeps passages' entities on an `IKnowledgeGraph` as `mentions` edges, looks them up both ways, and merges names of one thing with a model (`MergeAliasesAsync`) (experimental) |
| `KnowledgeBase` | Class | Combines a store, catalog entry, and description into a named unit |
| `InMemoryEmbedder` | Class | Deterministic character-hash embedder for testing |

## What this package is responsible for

- semantic search over embedded document chunks via `IKnowledgeStore`
- document ingestion via `DocumentProcessor`
- document-level discovery via `IKnowledgeCatalog`
- optional reranking and enrichment through `CatalogAwareKnowledgeStore`
- optional graph-expanded retrieval through `LinkedKnowledgeStore`
- grouping multiple stores plus one catalog through `KnowledgeBase`

This package does **not** depend on the workflow engine. It can be used independently in ingestion services, background jobs, and standalone search applications.

## The pipeline

```
1. IDocumentExtractor.ExtractAsync(stream) → structured text + sections
2. IDocumentChunker.Chunk(text)            → DocumentChunk[]
3. IEmbeddingModel.EmbedBatchAsync(chunks) → float[][] vectors
4. IKnowledgeStore.UpsertAsync(documents)  → indexed in vector store
5. IKnowledgeStore.SearchAsync(query)      → ranked KnowledgeChunk[]
```

Optional enrichment layers compose via decoration:

```
IKnowledgeStore
  └─ CatalogAwareKnowledgeStore  (auto-catalogs on upsert)
      └─ LinkedKnowledgeStore    (graph-expanded search)
```

## Package boundaries

- `Ananke.Orchestration.Knowledge` owns the knowledge, catalog, document, embedding, and linking contracts/implementations.
- `Ananke.Documents` supplies concrete extractors such as `PdfExtractor` and `MarkdownExtractor`.
- `Ananke.Orchestration` depends on this package and contains the bridge types that expose knowledge stores and catalogs as `ToolKit` tools.

This split allows vector-store and ingestion integrations to depend on the knowledge pipeline without pulling in workflow execution.

## Implementations

| Interface | In-memory (this package) | Distributed |
|-----------|------------------------|-------------|
| `IKnowledgeStore` | `InMemoryKnowledgeStore` | `QdrantKnowledgeStore` (`Ananke.Qdrant`), `PostgresKnowledgeStore` (`Ananke.Postgres`) |
| `IKnowledgeCatalog` | `InMemoryKnowledgeCatalog` | `QdrantKnowledgeCatalog` (`Ananke.Qdrant`), `PostgresKnowledgeCatalog` (`Ananke.Postgres`) |
| `IDocumentLinkGraph` | `InMemoryDocumentLinkGraph` | — |
| `IDocumentExtractor` | — | `PdfExtractor`, `MarkdownExtractor` (`Ananke.Documents`) |
| `IEmbeddingModel` | `InMemoryEmbedder` | `OpenAIEmbeddingModel`, `GeminiEmbeddingModel` |

## Dependencies

- `Ananke.Abstractions` — for `IAgentModel`, `IEmbeddingModel`, and shared agent/message contracts
- `Microsoft.Extensions.DependencyInjection.Abstractions` — DI extension support
- `Microsoft.Extensions.Logging.Abstractions` — logging abstractions for processing components

This package has **no dependency on `Ananke.Orchestration`** — it is independent of the workflow engine.

## Related packages

| Package | What it adds |
|---------|-------------|
| `Ananke.Orchestration` | ToolKit bridge — registers knowledge search as agent-callable tools |
| `Ananke.Documents` | `PdfExtractor` and `MarkdownExtractor` for `DocumentProcessor` |
| `Ananke.Qdrant` | Distributed vector store implementations via Qdrant |
| `Ananke.Orchestration.OpenAI` | `OpenAIEmbeddingModel` for production embeddings |
| `Ananke.Orchestration.Google` | `GeminiEmbeddingModel` for production embeddings |

## Documentation

Full docs, demos, and architecture: **[github.com/sevensamurai/Ananke](https://github.com/sevensamurai/Ananke)**

## License

[Apache 2.0](https://github.com/sevensamurai/Ananke/blob/main/LICENSE)
