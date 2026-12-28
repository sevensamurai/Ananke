<!-- topic: roadmap, tags: roadmap, versioning, releases, roadmap, open source, Apache-2.0, license, free, commercial -->
## Roadmap

### Where We Are — v0.9.6

**0.9.6 is the current release.**

The core framework is feature-complete. Workflows, agents, state machines, empirical
memory, distributed infrastructure, MCP/A2A interop, observability, design tooling,
work-review gates and async review parking are all in place and covered by tests.

No new functionality is planned before 1.0. The remaining work is:

- **Bug fixes** — anything discovered during wider adoption
- **Minor improvements** — ergonomics, error messages, edge-case handling
- **Stability** — ensuring public APIs are clean and consistent before they are locked

If you are building on Ananke today, 0.9.6 is production-ready for non-critical workloads.
The surface area that matters — `IStreamingAgentModel`, `IJob<T>`, `Workflow<T>`,
`AbstractStateMachine`, `IEmpiricalMemory` — stays, with the same roles, through 1.0, but its
signatures are locked only from 1.0.0: until then a release may still change them, and each change
is listed under *Breaking changes* in that release's notes. 0.9.0 changed what
`Workflow<T>.StreamAsync` yields (`WorkflowEvent`, not `WorkflowEvent<TState>`); 0.9.2 took the
instance state off `AbstractStateMachine` (read `GetStatusAsync(context, ct)`) and moved its store
keys to `{KeyPrefix}:{MachineName}:{context.Id}`.

**One qualification on "no new functionality".** 0.9.0 does add capability, on purpose: small
language models, an audit layer, and the enterprise cloud surfaces. Those are additive and do not
disturb the contracts above. Federation — its CLI, its cloud deployment adapters and the package
itself — is removed in 0.9.1 rather than carried to 1.0: it had never run against the platforms it
targeted. 0.9.4 adds a few options to what is there: a request's reasoning effort, Anthropic prompt
caching and its cache rates, and an interface a knowledge store decorator implements
(`IKnowledgeStoreDecorator`, experimental). These are additive too. 0.9.5 makes those options
reachable where a model call is built (a streaming chat's and a plan step's reasoning effort, prompt
caching from `AnthropicAgentModel.Create`) and adds cache rates to `BudgetConfig` and a tool output
policy to `AgentRouter`: additive as well. 0.9.6 adds an interface a knowledge graph that lists its nodes
implements (`IListableKnowledgeGraph`, experimental), so the centrality scorers work over Memgraph.

---

### The Path to 1.0

| Milestone | Summary |
|---|---|
| **0.1.0** | Initial release of Ananke as a vendor-agnostic workflow orchestration framework for .NET. |
| **0.2.0** | Tool metadata and a reorganized documentation set improved tool-calling accuracy and discoverability. |
| **0.3.0** | Learning and memory capabilities landed alongside more fluid communication patterns. |
| **0.4.0** | Dedicated learning and skills packages formalized portable memory, exploration, and community skill resolution. |
| **0.5.0** | Developer experience and API usability improved with type-safe workflow graphs, analyzers, and multi-model cost tracking. |
| **0.6.0** | The public docs site, messaging platform adapters, and external knowledge ingestion became first-class parts of the stack. |
| **0.7.0** | `nnke` expanded into an agent-friendly CLI and MCP companion for design-time inspection, docs, and patterns. |
| **0.8.0** | Release candidate: pluggable organics, federation, a federation CLI and the Smart Tool Router completed the feature surface for 1.0. |
| **0.8.4** | Platform review loops and studio scaffolding: richer Slack integrations (slash commands, interactivity, assistant pane, modals, approval blocks), work-review and budget gates in Organics, async review parking, a roles package, an OTel budget meter, a review notifier, and a Slack-backed agency demo. |
| **0.8.5** | Agent trajectory observability and resilience (`TrajectorySnapshot`, `IAdaptiveHarnessPolicy`, `IHallucinationObserver`), Organics division governance (`IDivisionApprovalGate` with concrete gates, `IDivisionOutcomeTracker`), and Federation platform-fit scoring (`PlatformRecommender`). |
| **0.8.6** | Declarative loops and conversational interview workflows (`loop()`/`ask()` DSL, `AgenticPattern.Interview`), multi-label knowledge graph nodes (`GraphNode.EffectiveLabels`), and a documentation drift guard (`scripts/check-docs.ps1`, `MAP.md`) that found and fixed real stale-doc drift across the repo. |
| **0.8.7** | Composition-boundary fixes and a model lifecycle system: `Models` moved to `Ananke.Abstractions.Agents`, all three provider lineups refreshed, and deprecated or retired model ids became build-time diagnostics (`ANNKE001`–`ANNKE003`). No new features. |
| **0.8.8** | Reasoning-content correctness (`ReasoningPart`, so provider thinking blocks no longer leak into `.Text`), a safer completion-logging default, and Anthropic adapter parity. No new features. |
| **0.8.9** | The quality release: spend budgets with usage accounting (`WithBudget`), fork branches that report their outcome, and roughly two dozen fixes from the code-quality review. |
| **0.9.0** | Enterprise cloud surfaces — Amazon Bedrock and Microsoft Foundry reached through the existing adapters, with a conformance suite every adapter is subject to — plus the gaps found by stressing the framework for small, self-hosted models: model classification and licence policy, catalogue coverage for the open-weight families, and honest handling of local context windows and zero-cost routing. |
| **0.9.1** | Fewer packages and a marked plan tier. The Bedrock adapter, the federation packages with their vendor adapters, emulators and `nnke-platform`, the chat platform adapters and `Ananke.Roles` are removed; the plan tier is `[Experimental]` (`ANNKEEXP001`); an agent reply reports why it stopped (`AgentResponse.StopReason`); and the code backlog is fixed. |
| **0.9.2** | Reliable across servers: state machines, locks and stored values stay correct when several servers share Redis and MQTT and through an outage of either; secure Redis and MQTT connections; `Ananke.Redis` without the AI packages (its checkpoint store is the new `KeyValueCheckpointStore`); better document search on Postgres and Qdrant; GPT-6 and Gemini 4; every package tested as it is installed. |
| **0.9.3** | Knowledge stores behave the same: the in-memory, Postgres and Qdrant stores read dates, filters, ids and deletes alike, and a delete with an empty filter is refused; weights for the two halves of hybrid search; records that cite their passage, several record types in one store, and records people write kept beside extracted ones; linked knowledge on every store; superseded marks that follow the documents that replace them. |
| **0.9.4** | Calls checked and charged as they should be, and re-indexes that keep what is stored against a passage: every call of an agent job held to its context limit; cache hits, routed and streamed calls charged what they cost; Claude Haiku 5.5 and Fable 5.2, reasoning effort on a request and Anthropic prompt caching; state machines, workflow hosts, channels and locks that end cleanly; the knowledge stores agreeing on dates, conditional updates and Memgraph edges; chunk ids from a chunk's text, a re-index replacing only its own chunks; published benchmarks of the knowledge layer. |
| **0.9.5** | Fixes found in the 0.9.4 reviews: a cached reply never lost, thrown on, or served to a request it doesn't fit; budgets and usage that count cache and reasoning tokens, and a nested router once; `AgentRouter` and the tool loops sending a model only what it can accept; state machines, channel readers, workflow hosts and resume that say and do the right thing when something throws or is disposed; reasoning effort and prompt caching settable wherever a model call is built. |
| **0.9.6** | Knowledge graphs that answer alike and stores that keep what they hold: the in-memory and Memgraph graphs agreeing on relation case, expansion, self-loops and reserved property names, with centrality scorers over any graph that lists its nodes; a re-index that fails keeping the old passages, entity-scoped stores that don't overwrite each other, and Qdrant updating old points and listing by date with a read-only key; a benchmarks page that says what runs where. |
| **0.9.\*** | Bug fixes and minor improvements. Most likely the last line before 1.0. |
| **1.0.0** | API lock — semantic versioning honoured from this point forward. |

After 1.0, breaking changes to established interfaces will require a major version bump
and a formal migration guide.

---

### License & Commercial Use

Ananke is and will remain **free and open source under the [Apache 2.0 License](https://opensource.org/licenses/Apache-2.0)**.

That means:

- **Use it commercially.** Build products, charge customers, deploy to production — the
  license places no restrictions on how you use the framework.
- **No usage fees, no tiers, no open-core.** The full framework — every package — is
  free of charge. There is no paid version with more features.
- **Fork it, extend it, redistribute it.** The Apache 2.0 license is intentionally permissive.
  You are not required to open-source your own application.

**What may be offered separately** — at some future point, consulting, custom integration
work, or tailored extensions *on top of* the framework could be offered as a paid
professional service. That would never affect the framework itself. The core remains Apache 2.0,
maintained in the open, free forever.

If you want the framework to stay healthy: contribute, report issues, and share what you
build with it. The goal is systems that don't just run — but learn from what they do and
grow into the complexity they accumulate. Building that in the open, with people who care
about the same problems, is the point.
