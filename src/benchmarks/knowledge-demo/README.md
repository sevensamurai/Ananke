# Knowledge demo

A console app over the knowledge benchmarks' MuSiQue pool, for a person to type a question and watch, job by job, how
it is answered. The steps are fixed in code: no model chooses what to search or which name to follow. Nothing here
ships: it is built with `src/Ananke.slnx` and never packed. It reuses the harness in `../knowledge` (loading, index,
embedder cache, tags and the answering model's role) and its data in `../knowledge/.data/`.

## From an empty folder to a first question

```bash
git clone https://github.com/sevensamurai/Ananke.git
cd Ananke/src/benchmarks/knowledge

# 1. The embedding model and MuSiQue, each at a pinned revision, into .data/ (about 170 MB)
python3 -I fetch.py model .data/bge-small-en-v1.5
python3 -I fetch.py musique .data/musique

# 2. The pooled paragraphs' tags, into .data/musique-tags.json: one model call per paragraph (about $0.95 with
#    openai/gpt-6-luna), or a copy of a musique-tags.json made before
OPENROUTER_API_KEY=… dotnet run -c Release -- musique .data/musique tags 1.50

# 3. The demo, from src/
cd ../..
dotnet run --project benchmarks/knowledge-demo -c Release -- benchmarks/knowledge/.data/musique
```

The first run embeds the 4,465 paragraphs on the CPU (a few minutes); the vectors are cached in `.data/cache/`, so
later runs load in seconds. Then it asks for questions until `quit`: type a question, or `#n` for the nth of the
spike's 40 (`../knowledge/musique-spike-sample.txt`; `#1` to `#30` are those one hybrid search fails, `#31` to `#40`
those it passes).

## The jobs

One `Workflow<DemoState>` of named jobs (`QuestionWorkflow.cs`), each printed when it ends, with its time:

- **search**: hybrid search with the question, one result per paragraph, the first 6 (`per-step`) of a top 20. Each
  paragraph with its rank, score, title and the start of its text.
- **pick**: code only. The candidates are the names tagged on the paragraphs found so far (people, organisations,
  works and places; not dates), not followed yet, carried by at least one paragraph not found yet. Rule
  **top-rarest** (the default): from the best-ranked found paragraph that has one, the candidate the question does not
  already contain that the fewest paragraphs carry. Rule **rarest**: the candidate the fewest paragraphs carry. Ties
  by name. It prints every candidate with how many paragraphs carry it and the paragraph it came from, the one picked
  and why, and the next few it passed over.
- **follow**: the paragraphs that carry the picked name and are not found yet, ordered by a hybrid search of the
  question with the name added, the first 6.
- pick and follow repeat up to 3 times (`picks`), or stop when no candidate is left.
- **sources**: the paragraphs of everything found, in the order found.
- **answer** (answers on, with a key): one call of the answering model with the question and the sources, held to a
  JSON schema: the answer, a quote and the title of the paragraph quoted. The prompt forbids what the model knows
  otherwise. It prints the reply, its tokens and cost, and the prompt with `prompt on`.
- **check**: code. The quote must be in a source of the title named and the answer in the quote, compared
  lower-cased, without punctuation or articles; otherwise the result is *not found*, with what failed.

For one of the 40 the found paragraphs that support it are marked `*`, and after the jobs it prints each hop of the
question with its supporting paragraph and the job that found it, or `NOT FOUND`, and the expected answer.

## Options and commands

| At start | Between questions | Default | What it sets |
|---|---|---|---|
| `--rule top-rarest\|rarest` | `:rule …` | `top-rarest` | how pick chooses |
| `--picks <n>` | `:picks <n>` | 3 | at most this many picks and follows; 0 for search alone |
| `--per-step <n>` | `:per-step <n>` | 6 | paragraphs that search and each follow keep |
| `--answers on\|off` | `:answers on\|off` | on | whether answer and check run |
| `--step` | `:step on\|off` | off | stepping: wait for Enter after each job |
| `--prompt` | `:prompt on\|off` | off | print the answering prompt |
| `--max-cost <usd>` | | 0.50 | the most the session spends on answers |

`:settings` prints them, `:help` the commands, `quit` (or end of input) ends.

The answering model is the harness's answering role (`KNOWLEDGE_PROVIDER`, `KNOWLEDGE_MODEL` and its key; see
*A model per role* in `../knowledge/README.md`): OpenRouter's `openai/gpt-6-luna` when nothing is set. With no key
for it, or with answers off, every job but answer and check runs and no model is called.

## Traces

Each question's trace is written as JSON to `.data/demo-traces/<time>-<id or typed>.json`: the question, the
settings, the model's provider and model (never its key), each job's input and output with its time (the paragraphs
found with their scores, the candidates with their counts, the prompt, the reply, tokens and cost, the check), the
result, and for one of the 40 the chain of hops.

## What was awkward in the library

Input for a later library card; nothing here changes the library.

- **Search results depend on the count asked for.** `InMemoryKnowledgeStore` draws a number of candidates per lane
  from `TopK`, so a top 6 can differ from the first 6 of a top 20. The demo asks for 20 and keeps the first n, as the
  harness does.
- **No per-job trace with a job's own data.** `OnEnter` and `OnExit` give the state but not the job's time, and
  `JobCompleted` events carry the time but arrive on a stream the caller reads apart from the run. The demo times each
  job itself between `OnEnter` and `OnExit`, and each job appends its own step to the state.
- **Stepping is a blocking `OnExit`.** `InterruptAfter` stops a run, but resuming needs an `ICheckpointStore`; a
  console that waits for Enter is simpler done by blocking in `OnExit`.
- **A loop with a router out of it.** `Loop` exits on a condition or a count to one target; pick must also leave
  for sources when no candidate is left, so the jobs are joined by `Workflow.Decide` routers, and the count of
  follows is kept in the state.
- **A last job must say it ends once there is a router.** `Workflow.End` is documented as redundant for a job with
  no outgoing edge, but a workflow with a router refuses to build without `.Then("check", Workflow.End)`
  (*Job 'check' has no outgoing connection*).
- **No tags in the store.** The tags and which paragraphs carry each live beside the index (`musique-tags.json`); a
  follow finds a name's paragraphs in that map, then orders them by a search filtered to their source ids
  (`KnowledgeFilter.AnyOf`), which is experimental.
- **A quote check is the caller's.** `AgentJob` holds the reply to a schema; whether a quote is in a source is code
  of the demo's own.
