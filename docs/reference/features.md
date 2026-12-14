<!-- topic: features, tags: feature-index, reference, capabilities -->
# Ananke — Feature Index

A quick-reference of every feature in the framework. Each entry links to the
relevant documentation guide and demo (where available).

→ For a guided walkthrough, see the [Learning Path](../learning-path.md).

---

## Workflow Orchestration

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Fluent graph builder** | Define workflows as code with `.Job()`, `.Then()`, `.Chain()` | [02 — Workflows](../guides/02-workflows.md) | — |
| **Conditional routing** | Route between jobs with lambdas via `Workflow.Decide()` | [02 — Workflows](../guides/02-workflows.md) | — |
| **LLM-driven routing** | Let the model pick the next step via `DecideWithAgent()` | [02 — Workflows](../guides/02-workflows.md) | — |
| **Fork / Join** | Fan-out to parallel branches, fan-in with a merge function | [02 — Workflows](../guides/02-workflows.md) | — |
| **Sub-workflows** | Nest a workflow inside another with `SubFlow()` | [02 — Workflows](../guides/02-workflows.md) | — |
| **Workflow streaming** | Stream workflow events as `IAsyncEnumerable<WorkflowEvent>` | [02 — Workflows](../guides/02-workflows.md) | — |
| **Progress from below a job** | `WorkflowEventReporting` — an ambient `IWorkflowEventSink`; a job reports its own `WorkflowEvent` and it reaches the caller's stream, and a `SubFlow`'s inner events arrive there too | [02 — Workflows](../guides/02-workflows.md) | — |
| **Type-safe state** | Workflow state is generic (`TState`), validated at compile time | [02 — Workflows](../guides/02-workflows.md) | — |
| **Graph validation** | Invalid topologies fail at build time, not at runtime | [02 — Workflows](../guides/02-workflows.md) | — |

## AI Agents

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **AgentJob** | Drop an LLM into a workflow job with tool calling and structured output | [03 — Agents](../guides/03-agents.md) | [BasicAgentDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/01-foundations/BasicAgentDemo) |
| **OpenAI provider** | `OpenAIChatAgentModel` — GPT-4.1, GPT-4o, o-series, and any compatible endpoint | [03 — Agents](../guides/03-agents.md) | [BasicAgentDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/01-foundations/BasicAgentDemo) |
| **Anthropic provider** | `AnthropicAgentModel` — Claude Sonnet, Haiku, Opus, Fable; prompt caching (`promptCaching`) | [03 — Agents](../guides/03-agents.md) | — |
| **Google Gemini provider** | `GeminiAgentModel` — Gemini 2.5 Pro, Flash | [03 — Agents](../guides/03-agents.md) | — |
| **Local / custom endpoints** | Ollama, LM Studio, vLLM, Azure OpenAI, Groq, Deepseek, Together AI | [17 — Local Models](../guides/17-local-models.md) | — |
| **Model classification** | `ModelClassification` — size class, parameter count, weights (API-only / open), licence SPDX and OSI status, family. Queryable via `ModelCatalog.SmallModels` / `.LicensedUnder(...)`, kept out of routing so it can never affect what gets selected | [17 — Local Models](../guides/17-local-models.md) | — |
| **Effective context window** | `LocalDeployment` reports what the server was launched with; `ModelProfile.ContextTokens` reads that instead of the catalogue's `MaxContextTokens`, so routing sees the runtime's actual window rather than the weights' rated one | [17 — Local Models](../guides/17-local-models.md) | — |
| **Amazon Bedrock** | Through the OpenAI and Anthropic adapters, with an SDK client whose authentication you supply. No third wire format, no model catalogue, no AWS authentication in Ananke | [21 — Enterprise Clouds](../guides/21-enterprise-clouds.md) | — |
| **Provider conformance suite** | 28 framework-neutral scenarios every shipped adapter must satisfy, run by Ananke's own tests and not published as a package; a coverage test fails the build if one is added with no fixture | — | — |
| **Structured output** | Typed response deserialization via `AgentJob<TState, TResponse>` | [03 — Agents](../guides/03-agents.md) | — |
| **Token-level streaming** | Stream individual tokens via `IStreamingAgentModel.GenerateStreamAsync` | [05 — Streaming Chat](../guides/05-streaming-chat.md) | [AgenticWebDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/AgenticWebDemo) |
| **StreamingChatWorkflow** | Pre-built workflow for chat UIs with tool calling and SSE | [05 — Streaming Chat](../guides/05-streaming-chat.md) | [AgenticWebDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/AgenticWebDemo) |
| **Model routing** | `CapabilityModelRouter` — route requests to models based on capabilities, cost, context size | [03 — Agents](../guides/03-agents.md) | — |
| **Conversation memory** | `IConversationMemory` — persist and load chat history per conversation | [05 — Streaming Chat](../guides/05-streaming-chat.md) | [AgenticWebDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/AgenticWebDemo) |
| **A2A protocol** | Call remote A2A agents as `IAgentModel`; expose workflows as A2A endpoints | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | — |

## Tools

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **ToolKit** | Register tools with names, descriptions, and typed parameters for LLM function calling | [04 — Tools](../guides/04-tools.md) | [BasicAgentDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/01-foundations/BasicAgentDemo) |
| **Typed parameters** | `AddTool<T>` overloads — JSON Schema `type` inferred from `int`, `bool`, `double`, etc. | [04 — Tools](../guides/04-tools.md) | — |
| **ToolResult.Ok / Error** | Explicit success/failure signaling with framework observability | [04 — Tools](../guides/04-tools.md) | — |
| **Async tools** | Tool lambdas can be `async` — `Task<ToolResult>` return type | [04 — Tools](../guides/04-tools.md) | — |
| **MCP tool import** | `AddMcpServerToolsAsync` — import tools from any MCP server into a `ToolKit` | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | [McpServerDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/06-interop-and-channels/McpServerDemo) |
| **MCP tool export** | `WithAnankeTools` — expose any `ToolKit` as MCP server capabilities | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | [McpServerDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/06-interop-and-channels/McpServerDemo) |
| **Smart Tool Router** | Narrow the tools a call sees with a multi-stage router: pinned tools, heuristic tags, affinity reranking | [16 — Agentic Patterns](../guides/16-agentic-patterns.md#smart-tool-router) | — |

## Long-Term Memory & Knowledge

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Document processor** | Extract → chunk → embed → store pipeline for any document format; chunk ids come from each chunk's text, and indexing a source again replaces only the processor's own chunks | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **PDF extractor** | Extract text from PDFs preserving headings, links, and structure as Markdown | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **Markdown extractor** | Parse Markdown structure into normalized sections for chunking | [06 — Memory](../guides/06-memory.md) | — |
| **Sliding window chunker** | Heading-aware chunking with configurable overlap | [06 — Memory](../guides/06-memory.md) | — |
| **Knowledge store** | `IKnowledgeStore` — chunk storage searched by embedding, keyword or both (`SearchMode`), with metadata filtering | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **In-memory knowledge store** | Zero-config store with embedding, keyword and hybrid search | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **Postgres knowledge store** | `PostgresKnowledgeStore` — persistent store on Postgres with pgvector: embedding, keyword (BM25) and hybrid search | [06 — Memory](../guides/06-memory.md) | — |
| **Qdrant knowledge store** | Persistent, distributed vector store via Qdrant, embedding search only | [06 — Memory](../guides/06-memory.md) | — |
| **Knowledge catalog** | Document-level metadata with LLM-enriched keywords, categories, and summaries | [06 — Memory](../guides/06-memory.md) | — |
| **Time-decay reranking** | Configurable half-life + floor weight to deprioritize older documents | [06 — Memory](../guides/06-memory.md) | — |
| **Agent-driven ingestion** | `KnowledgeTools` — agents can index documents and search them in the same chat | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **Knowledge search tool** | `KnowledgeSearchTool` — auto-generated search tool for agent integration | [06 — Memory](../guides/06-memory.md) | [LongTermMemoryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LongTermMemoryDemo) |
| **Catalog discovery tools** | `KnowledgeCatalogTools` — agent tools for browsing sources in the catalog | [06 — Memory](../guides/06-memory.md) | — |
| **Embedding model** | `IEmbeddingModel` abstraction: OpenAI (text-embedding-3-*) or any OpenAI-compatible endpoint, `GeminiEmbeddingModel`, and `OnnxEmbeddingModel` in the process | [06 — Memory](../guides/06-memory.md) | — |
| **Knowledge benchmarks** | The knowledge layer measured on MultiHop-RAG, MuSiQue and BEIR's SciFact, with the harness to run it again: at finding documents, vector search matches the embedder's published figure and keyword search is level with BM25 or just below it; at answering from several articles, at least as good as Cognee, not shown better; weak on chains one search cannot follow | [Knowledge Benchmarks](../benchmarks.md) | — |

## Human-in-the-Loop

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Interrupt before / after** | Pause workflow execution at any job for human review | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | [AgenticWebDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/AgenticWebDemo) |
| **Resume with state** | Resume a paused workflow with optionally modified state | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | [AgenticWebDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/AgenticWebDemo) |
| **Checkpointing** | `ICheckpointStore` — persist full workflow state for resume across restarts | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |
| **Work-review gates** | `IWorkReviewGate` with built-in `AutoWorkReviewGate`, `CallbackWorkReviewGate`, `LlmWorkReviewGate`, and `QuorumWorkReviewGate` — policy-driven review without hard-coding approval logic | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |
| **Async review parking** | `ParkingCallbackWorkReviewGate` — park a review request, return `Pending` immediately, and resume when a decision arrives hours later via `ResumeAsync` | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |
| **Budget gates** | `IBudgetMeter` + `BudgetApprovalGate` — rolling-window token/cost cap enforcement; in-memory default, OTel-backed option | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |

## State Machine

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **AbstractStateMachine** | Distributed FSM with typed states, transitions, and events | [08 — State Machine](../guides/08-state-machine.md) | [StateMachineDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/01-foundations/StateMachineDemo) |
| **Distributed locking** | Safe coordination across instances via `IDistributedLock` | [08 — State Machine](../guides/08-state-machine.md) | — |
| **Middleware pipeline** | `ITransitionMiddleware<TContext, TState, TTransition>` — intercept every transition for logging, metrics, validation | [08 — State Machine](../guides/08-state-machine.md) | — |
| **Guard conditions** | Block transitions based on runtime state | [08 — State Machine](../guides/08-state-machine.md) | — |
| **Circuit breaking** | `FaultAsync` refuses one context's transitions, on every node, until `ResetAsync` | [08 — State Machine](../guides/08-state-machine.md) | — |
| **Lifecycle hooks** | `OnEnter` / `OnExit` per state | [08 — State Machine](../guides/08-state-machine.md) | — |

## Production Resilience

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **ResilientAgentModel** | Automatic 429 retry with exponential backoff, jitter, and OTel event reporting | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **CachingAgentModel** | LLM response caching via any `IKeyValueDataAdapter` (e.g. Redis) | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **Decorator composition** | Stack resilience + caching (or any `IStreamingAgentModel` decorator) | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **Polly integration** | Pass custom `ResiliencePipeline` for circuit breaker, timeout, etc. | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **Agent job retry** | `AgentJobFactory.Create(...).WithRetry(maxAttempts, baseDelay)` — retry built into agent jobs specifically, not plain delegate jobs | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **Job timeout** | Per-job `TimeSpan` timeout via `Workflow<TState>.Timeout(jobName, ts)` | [02 — Workflows](../guides/02-workflows.md) | — |

## Infrastructure & Integration

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Redis distributed lock** | `RedisDistributedLock` via RedLock.net | [09 — Distributed](../guides/09-distributed.md) | — |
| **Redis key-value store** | `RedisDataAdapter` — `IKeyValueDataAdapter` for caching, state, etc. | [09 — Distributed](../guides/09-distributed.md) | — |
| **MQTT pub/sub** | `IChannelReader` / `IChannelWriter` via MQTTnet with MessagePack serialization | [09 — Distributed](../guides/09-distributed.md) | — |
| **Agent handoff** | `HandoffJob` — request/response handoff between agents across processes | [09 — Distributed](../guides/09-distributed.md) | — |
| **MCP server** | Expose `ToolKit` and `Workflow` as MCP server capabilities (stdio + HTTP) | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | [McpServerDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/06-interop-and-channels/McpServerDemo) |
| **MCP client** | Import tools from external MCP servers into `ToolKit` | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | [McpServerDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/06-interop-and-channels/McpServerDemo) |
| **McpToolInvoker** | Rotate a tool's calls across replicas of one MCP server, skipping one after repeated failures — what `AddMcpPoolAsync` runs on | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | — |
| **A2A client** | Call remote A2A agents as `IAgentModel` | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | — |
| **A2A server** | Expose Ananke workflows as A2A-compliant endpoints | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | — |
| **SkillCatalogMemorySync** | Sync discovered skill catalog entries into `IToolMemory` so the smart router can score and recall them across sessions | [12 — MCP & Interop](../guides/12-mcp-and-interop.md) | — |

## Observability

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **OpenTelemetry tracing** | Distributed tracing with OTLP export (BetterStack, Jaeger, Grafana Tempo) | [10 — Observability](../guides/10-observability.md) | — |
| **Workflow spans** | `IWorkflowTracer` — automatic spans for job start/end and state transitions | [10 — Observability](../guides/10-observability.md) | — |
| **State machine spans** | Built-in `ActivitySource` for transition spans | [10 — Observability](../guides/10-observability.md) | — |
| **Retry event reporting** | `llm.rate_limit_retry` events with attempt count and delay on the active span | [11 — Advanced Agents](../guides/11-advanced-agents.md) | — |
| **Tool span attributes** | `output_length` and `tool.error` on tool execution spans | [04 — Tools](../guides/04-tools.md) | — |
| **OpenTelemetry budget meter** | `OpenTelemetryBudgetMeter` — reads the usage every model call publishes (`ananke.usage.tokens.in/out`, `ananke.usage.cost` on the `Ananke.Orchestration.Usage` meter), per workflow, over a rolling window with per-workflow caps; registered via `TracingExtensions.AddBudgetMeter(...)` | [10 — Observability](../guides/10-observability.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |

## Design Tooling

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Text DSL** | Define workflow topology in plain text, parse with `WorkflowScaffold.Parse` | [13 — Design Tooling](../guides/13-design-tooling.md) | [PetAdoptionDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/PetAdoptionDemo) |
| **YAML manifests** | Declare models, agent jobs, and connections in `.ananke.yml` files | [13 — Design Tooling](../guides/13-design-tooling.md) | [PetAdoptionDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/PetAdoptionDemo) |
| **ModelResolver** | Resolve model instances from YAML manifest + configuration | [13 — Design Tooling](../guides/13-design-tooling.md) | — |
| **Runtime binding** | `Bind()` job implementations to a scaffold at runtime | [13 — Design Tooling](../guides/13-design-tooling.md) | [PetAdoptionDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/05-applications/PetAdoptionDemo) |
| **Mermaid export** | `workflow.ToMermaid()` — generate diagrams from any validated workflow | [13 — Design Tooling](../guides/13-design-tooling.md) | — |
| **WorkflowToolResolver** | Resolve manifest-declared tools into per-job `ToolKit` instances — wires tools from YAML to the scaffolded workflow | [13 — Design Tooling](../guides/13-design-tooling.md) | — |
| **InMemoryToolBindingResolver** | In-memory `IToolBindingResolver` for tests and local scaffolding without external registries | [13 — Design Tooling](../guides/13-design-tooling.md) | — |
| **RouterStageDescriptor / RouterStageFactory** | Declare smart-router stages in YAML manifests; `RouterStageFactory` constructs the pipeline at bind time | [13 — Design Tooling](../guides/13-design-tooling.md) | — |

## Testing

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Simulated agent model** | `SimulatedAgentModel` — an `IStreamingAgentModel` that answers from a script: fixed, JSON, sequenced, computed from the request, or read from a file. Records every request it was sent | [14 — Testing](../guides/14-testing.md) | [AgenticDesignPatternsDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/AgenticDesignPatternsDemo) |
| **Scripted runs as files** | `SimulatedScript` — matched on what the model was *sent*, scoped with `SimulatedRequestPart`, successive replies per entry for work that fails and is then fixed | [14 — Testing](../guides/14-testing.md) | [AgenticDesignPatternsDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/AgenticDesignPatternsDemo) |
| **In-memory distributed lock** | `InMemoryDistributedLock` — zero-config replacement for Redis in tests | [14 — Testing](../guides/14-testing.md) | — |
| **In-memory knowledge store** | `InMemoryKnowledgeStore` — vector store that runs without external services | [14 — Testing](../guides/14-testing.md) | — |
| **In-memory handoff channel** | `InMemoryHandoffChannel` — test agent handoff without MQTT | [14 — Testing](../guides/14-testing.md) | — |
| **In-memory checkpoint store** | `InMemoryCheckpointStore` — test checkpointing without a filesystem | [14 — Testing](../guides/14-testing.md) | — |
| **In-memory embedder** | `InMemoryEmbedder` — deterministic character-hash embedder; run full RAG and empirical memory pipelines without a real embedding model | [14 — Testing](../guides/14-testing.md) | — |
| **In-memory review parking store** | `InMemoryWorkReviewParkingStore` — test async review parking without external state | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |
| **In-memory budget meter** | `InMemoryBudgetMeter` — test rolling-window budget enforcement without OpenTelemetry | [07 — Human-in-the-Loop](../guides/07-human-in-the-loop.md) | — |

## Empirical Memory & Agent Learning

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **IEmpiricalMemory** | Three-kind memory store: Pattern, Skill, Heuristic — each with a confidence score | [15 — Empirical Memory](../guides/15-empirical-memory.md) | [Connect4Demo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/04-organics-and-emergence/Connect4Demo) |
| **EmpiricalMemoryTools** | Agent tools: `recall_empirical`, `commit_insight`, `reinforce_empirical`, `contradict_empirical` | [15 — Empirical Memory](../guides/15-empirical-memory.md) | [LearningPrimitivesDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LearningPrimitivesDemo) |
| **Confidence tracking** | Scores increase on reinforcement and decrease on contradiction — without deleting entries | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **InMemoryEmpiricalMemory** | Zero-config in-memory implementation for dev/test | [15 — Empirical Memory](../guides/15-empirical-memory.md) | [LearningPrimitivesDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LearningPrimitivesDemo) |
| **QdrantEmpiricalMemory** | Persistent, distributed empirical memory via Qdrant | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **IOfflineLearner** | Background learning cycles: decay, curiosity exploration, consolidation | [15 — Empirical Memory](../guides/15-empirical-memory.md) | [LearningPrimitivesDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/03-memory-and-knowledge/LearningPrimitivesDemo) |
| **IConsolidationSummarizer** | Promote confident entries into `IKnowledgeStore` as permanent knowledge | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **Skill packages** | Export validated skills as portable packages; import across deployments | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **External knowledge ingestion** | `IExternalKnowledgeSource` + `ExternalKnowledgeSyncer<TEvent>` — pre-materialise domain context from external APIs into `IKnowledgeStore` on an event-driven schedule | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **Knowledge graph projections** | `DocumentStructureBuilder`, `EpisodeTrajectoryBuilder`, `TagCoOccurrenceBuilder` — project learning data into an `IKnowledgeGraph` for graph-based analytics | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **Graph-expanded prediction** | `GraphExpandedPredictionSource` — `IPredictionSource` that expands recall by traversing graph neighbourhood beyond direct tag matches | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **Community consolidation** | `CommunityConsolidator` — detects concept communities in the knowledge graph and merges related empirical entries | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |
| **Knowledge report export** | `KnowledgeReportExporter` — serialise graph analytics (community summaries, tag importance maps) to portable report formats | [15 — Empirical Memory](../guides/15-empirical-memory.md) | — |

## Agentic Patterns

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **AgenticPattern builder** | Pre-wired workflow builders for recognized orchestration patterns; validates at `Build()` | [16 — Agentic Patterns](../guides/16-agentic-patterns.md) | [AgenticDesignPatternsDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/AgenticDesignPatternsDemo) |
| **Review & Critique** | Generator → critic loop until approval or max iterations | [16 — Agentic Patterns](../guides/16-agentic-patterns.md) | [AgenticDesignPatternsDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/AgenticDesignPatternsDemo) |
| **Iterative Refinement** | Single-agent refinement loop until quality threshold | [16 — Agentic Patterns](../guides/16-agentic-patterns.md) | [AgenticDesignPatternsDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/AgenticDesignPatternsDemo) |

## Plans & Contracts

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Pinned contracts** | `AgentContract` — goal, acceptance and quality criteria, constraints; re-rendered into every assembly so compaction cannot evict them | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Versioned plan tree** | `PlanTree` — a decomposition plus every version it has been through, with the reason each change was made | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Derived status** | `NodeLifecycle` and `ContractOutcome` computed from verdicts and children via `LifecycleOf` / `OutcomeOf`; nothing is stored but the in-flight mark a running attempt needs | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Re-ruling, not cancelling** | `Rerule` mints a new `PlanVersion`; dropped work stays fully readable in earlier versions | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Durable plan stores** | `IPlanTreeStore` with `InMemoryPlanTreeStore` and `FilePlanTreeStore` — a run that dies mid-plan is resumable | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |
| **Post-order execution** | `PlanExecutor` runs children in order, then the node that decomposed them, reloading the tree around every node | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **A plan as data** | `PlanManifest` — YAML beside `WorkflowManifest`: the decomposition, the contracts, and `revisions:` with the reason each change was made. No conditions, no expressions; an unknown key is an error | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **A plan as a job** | `Supervise` — registers a plan as an ordinary workflow job that runs it to completion; the same shape as `SubFlow`, with no consumer-written control loop | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Bounded run to completion** | `ExecuteToCompletionAsync` repeats passes while the tree is still changing and stops when it is not — no retry ceiling to tune, and oscillating work is caught too | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **A readable account of a run** | `SessionTrace` joins the plan's events with the spans below them — jobs, model calls, tool calls — into one local transcript that explains rather than dumps | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |
| **External verification** | `IVerifier` / `DeterministicVerifier` — nobody rules on their own work, abstention is reported rather than guessed, and a change of plan reports which of its new criteria nothing can decide |
| **A model as reviewer** | `AgentVerifier` on the `reviewer` role rules from the record on what no check could decide — never overturning a check, never passing what it cannot tell, and recording the grounds for what it does rule | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |
| **Provider-stated retry delays** | `ProviderRetryDelay` — a 429 that says `Retry-After` or `retryDelay` is waited out as asked rather than on an exponential curve, capped at two minutes so a daily quota fails fast instead of hanging | [14 — Testing](../guides/14-testing.md) | — |
| **Deterministic checks** | `IDeterministicCheck` — gates that decide without judgement, named by their `Oracle`. `ProcessCheck` runs a command and reads its exit code, `PredicateCheck` evaluates a predicate; both refuse criteria they were not given, and a check that could not run throws rather than reporting a verdict | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |
| **Contract disputes** | `PlanViolation` — a node that finds its contract wrong returns rather than routing around it | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |
| **Agent-run nodes** | `PlanNodeAgentRunner` — runs a node as an agent job with its contract pinned and its report mapped to verdicts | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Plan progress as workflow events** | `PlanNodeStarted`, `PlanNodeReported`, `PlanNodeDisputed`, `PlanNodeFailed`, `PlanNodeVerified`, `PlanPassCompleted`, `PlanDecisionTaken`, `PlanVersionMinted` — read through `StreamAsync`, no observer to implement | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Plan progress as text** | `PlanNarrator` / `.Narrate()` — the switch over plan events, shipped once: a node's start folded into what it reported, steps and passes numbered, silence for a ruling that simply passed | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **A plan rendered for a person** | `PlanReportExporter` — `ToOutline()` for the tree as it stands, `ToLineage()` for what each version changed, added and dropped, and why. Derived from the versions, nothing elided | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | [ItineraryDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/02-workflow-patterns/ItineraryDemo) |
| **Budgeted tree projection** | `PlanTreeProjection` renders the tree for one node and records what it had to omit in `NodeReading` | [18 — Plans and Contracts](../guides/18-plans-and-contracts.md) | — |

## Organics

> These features are working and demonstrable. Multi-generation lineage and closed-loop learning (division outcomes driving the next policy decision end-to-end) are structurally wired but not yet exercised end-to-end. See the [Roadmap](../about/roadmap.md).

| Feature | Description | Guide | Demo |
|---|---|---|---|
| **Cell division** | A generalist workflow detects structural tension, proposes a split, spawns two specialised peers, kills the parent, and records the outcome into empirical memory | — | [OrganicKernelDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/04-organics-and-emergence/OrganicKernelDemo) |
| **Complexity monitors** | Detect generalist ceiling via tool count and routing entropy signals | — | [OrganicKernelDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/04-organics-and-emergence/OrganicKernelDemo) |
| **Division proposal & approval** | Human-gated or automatic approval of proposed splits before execution | — | [OrganicKernelDemo](https://github.com/sevensamurai/Ananke/tree/main/src/demos/04-organics-and-emergence/OrganicKernelDemo) |
| **Organic mesh inspection** | `nnke mesh` — inspect local Organics mesh snapshots from the CLI | [CLI Overview](../cli/overview.md) | — |

---

← [Demos](../demos.md) · [Learning Path](../learning-path.md)
