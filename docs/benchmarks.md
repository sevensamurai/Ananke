<!-- topic: benchmarks, tags: benchmarks, knowledge, retrieval, rag, multihop-rag, musique, beir, scifact, cognee -->
# Knowledge Benchmarks

Ananke's knowledge layer measured on three public benchmarks: MultiHop-RAG (news questions that need two to four
articles, with Cognee on the same questions), MuSiQue (questions built so that one paragraph never answers them) and
BEIR's SciFact (finding scientific abstracts). What is measured is what a product gets from the layer: the default
chunker, keyword (`Sparse`), vector (`Dense`) and `Hybrid` search, in memory and on Postgres, and a model answering
from the results.

**What runs where.** Three kinds of work are on this page, and only the last one is paid for:

- **Keyword search (`Sparse`)** uses no model of any kind: it counts words.
- **Vector search (`Dense`), and `Hybrid` with it,** uses a small embedding model, bge-small-en-v1.5, on every
  passage when the index is built and on every question. It runs on the local CPU inside the process: no API call,
  no key, no spend, but it is a model and it takes time.
- **Answers** come from one hosted language model, `openai/gpt-6-luna` through OpenRouter, one paid call per question.

In these runs Ananke called no language model to build its index or to search: its optional steps that do, such as
`CatalogKeywordExtractor` and `DocumentLinkExtractor`, were not used. Where this page says "no language model call",
the embedding model above may still have run.

Every figure on this page comes from a run of the public harness in
[`src/benchmarks/knowledge`](../src/benchmarks/knowledge/) on code of the 0.9.4 release line, as measured. No answer
was corrected, dropped or scored again by hand, and a figure below a published baseline stays on the page.

→ To run it again, see [Running it again](benchmarks.md#running-it-again). What the figures leave out is in
[What these numbers do not show](benchmarks.md#what-these-numbers-do-not-show).

---

## Summary

For someone starting to choose retrieval (RAG) or memory for an agent, the three benchmarks test three different
things. SciFact tests finding the right document for a question; MultiHop-RAG, answering one question from several
news articles; MuSiQue, chains one search cannot follow: questions built from two to four steps, where a later step
needs a paragraph about something the question never mentions. On finding documents, Ananke's vector search matches
the embedder's published figure and its keyword search is level with BM25 or just below it. On answering from several
articles, it is at least as good as Cognee on the same questions, not shown better. Both sides embed with the same
small model on the local CPU, at no spend. Ananke's index is that embedding and nothing more: 12.5 minutes. Cognee
also builds a graph with a language model, a step Ananke's runs did not take: 65 minutes and $5.21 of model calls for
its whole build. On chains it is weak: one search finds every paragraph of a chain in its top 20 for 27% to 39% of the
questions (under 4% of the 4-hop ones), and its answers score below MuSiQue's own trained baselines, in a harder
setting. An agent that has to follow a chain needs more than one search, which these runs do not measure.

- **[MultiHop-RAG](benchmarks.md#multihop-rag), against Cognee:** on 200 held-out questions, the same prompt and
  model, Ananke answered 65.5% and 68.5% (in memory, two unchanged runs) and 65.0% (Postgres) by the dataset's rule,
  Cognee's context 62.5% (its `CHUNKS` search at 30 results, chosen by a tuning pass). Ananke is ahead on every run
  and every rule, by 2.5 to 6 points, and no difference is significant (McNemar's exact p 0.07 to 0.57): at least as
  good as Cognee on these questions, not shown better. Cognee's build, graph included, took 65 minutes and $5.21 of
  language-model calls; Ananke's index, 12.5 minutes of local embedding and no spend
  ([what each side cost](benchmarks.md#what-each-side-cost)).
- **[MuSiQue](benchmarks.md#musique):** answer F1 0.375 and 0.385 (two runs), 0.04 to 0.12 below MuSiQue's own
  trained baselines, in a harder setting: one search over 4,465 pooled paragraphs, six results, a model never trained
  on it.
- **[BEIR: SciFact](benchmarks.md#beir-scifact):** vector search reaches nDCG@10 0.7151, matching the model's
  published 0.71275; keyword search in memory, 0.6470, is 0.018 below BM25 in BEIR's setting, and on Postgres,
  0.6660, level with it.
- **The main limits:** Ananke's MultiHop-RAG settings were chosen on 200 other questions, and its per-article limit
  and joined passages on retrieval over all 2,255 questions with evidence, held-out ones among them; answers flip
  between unchanged runs (3 points on MultiHop-RAG), so a difference of a few points between two answer figures is
  not one; English only, one small embedder on the CPU. All of them are in
  [What these numbers do not show](benchmarks.md#what-these-numbers-do-not-show).

---

## How the runs were made

- **Harness:** `src/benchmarks/knowledge`, built with the solution and never packed. Each dataset is downloaded at a
  pinned revision (SciFact's and MuSiQue's files also checked against their SHA-256); no data is in the repository.
- **Embedder:** bge-small-en-v1.5, quantized ONNX (`Qdrant/bge-small-en-v1.5-onnx-Q` at `aa8f8b06`), on the CPU
  through `Ananke.Embeddings.Onnx`, queries embedded as documents are, with no query instruction. Cognee embedded with
  the same model.
- **Answering model:** one model, `openai/gpt-6-luna` through OpenRouter, the default model of Cognee 1.6.12. It
  answered for Ananke and for Cognee, and built Cognee's graph. No temperature, reasoning effort, output limit or
  provider preference was sent, on either side.
- **Prompts:** MultiHop-RAG's answers use the dataset's own prompt, unchanged, on both sides. MuSiQue publishes no
  prompt (its baselines are trained models, not prompted ones), so its answers use the same MultiHop-RAG prompt,
  unchanged; it asks for *Insufficient Information* when the context does not answer.
- **Scoring:** each benchmark's own rule first, with the other rules beside it: MultiHop-RAG's rule as its
  `qa_evaluate.py` computes it; MuSiQue's own `evaluate_v1.0.py`, downloaded at a pinned commit and run as it is;
  SciFact's nDCG@10 and Recall@100 computed as trec_eval and BEIR compute them (a hand-made set in the harness's tests
  checks it).
- **Host:** one i7-7700K (4 cores, 8 threads), no GPU.
- **Commits:** the Ananke commits named below are from development branches before the 0.9.4 release, named for the
  record; they are not in the public repository, which receives each release as one snapshot, so run it again on
  0.9.4 or later.

---

## MultiHop-RAG

[MultiHop-RAG](https://huggingface.co/datasets/yixuantt/MultiHopRAG) at `71ac0d0` (ODC-BY): 609 news articles and
2,556 questions, each answered from 2 to 4 of them: comparisons, inference, time order, and questions with no answer.
Each article is indexed with `title · source · published_at` on every chunk, and up to three passages per article are
joined into one result (`MaxPerSource = 3`, `JoinPerSource`): 4,100 chunks.

**Run:** Ananke `50ecbecc` (the answers' harness at `372beffa`), bge-small-en-v1.5, `openai/gpt-6-luna`, 2026-12-09.

### Finding the evidence (no language model call)

All 2,255 questions that have evidence, top 10 results. `Sparse` runs no model; `Dense` and `Hybrid` embed each
question with the local embedding model:

| Store, mode | All evidence articles in top 10 | Evidence recall@10 | Fact recall@10 | MRR@10 |
|---|---|---|---|---|
| In memory, `Sparse` (keyword) | **68.51%** | 0.8700 | 0.7796 | 0.8583 |
| In memory, `Dense` (vector) | 49.93% | 0.7623 | 0.6292 | 0.7531 |
| In memory, `Hybrid` | 63.59% | 0.8543 | 0.7644 | 0.8329 |
| Postgres, `Sparse` | 67.23% | 0.8626 | 0.7754 | 0.8585 |
| Postgres, `Dense` | 49.93% | 0.7623 | 0.6292 | 0.7531 |
| Postgres, `Hybrid` | 63.19% | 0.8483 | 0.7584 | 0.8314 |

Keyword search leads on this set: the questions name outlets, titles and dates, which it matches word for word.
`Dense` is the same on both stores (the same vectors, exact search); keyword search differs because the two stores
split text into words differently, and `Hybrid` follows it.

### Answers, against Cognee

**The questions:** 200 held out, 50 per type, none of them among the questions Ananke's settings or Cognee's tuning
pass were chosen on. Ananke: keyword search, the top 6 results. Each side's results go into the dataset's prompt for
the same model.

**Cognee 1.6.12**, the latest stable release on PyPI that day (uploaded 2026-12-04), installed fresh and its graph
built from nothing. Its recommended settings were read and written down before any call (2026-12-08, read again
2026-12-09 before the build):

- **Model:** `openai/gpt-6-luna`, the default in its `.env.template` at v1.6.12
  (<https://github.com/topoteretes/cognee/blob/v1.6.12/.env.template>), which
  <https://docs.cognee.ai/setup-configuration/llm-providers> calls the built-in default; through OpenRouter as that
  page describes.
- **Search:** `recall` with its rule-based router, `HYBRID_COMPLETION` where no rule matches, 15 results
  (<https://docs.cognee.ai/core-concepts/main-operations/recall>).
- **Databases:** SQLite, LanceDB and Ladybug, its template's defaults.
- **Ours, each with its reason:** the bge-small-en-v1.5 embeddings Ananke uses (parity; not Cognee's default embedding
  model); telemetry, access control, caching and automatic improve off (no effect on what is built or retrieved);
  the model marked as taking a JSON schema under OpenRouter's prefix, as litellm already lists it without the prefix;
  a spending stop on every command.
- **The one recommended setting changed:** at most 32 model calls at once (`LLM_MAX_CONCURRENT_REQUESTS`, Cognee's
  own setting, unlimited by default). With no output limit, OpenRouter reserves each call's full possible output
  against the account's credits, and the first build stopped there. The same requests are sent, fewer at a time.

**Cognee's tuning pass:** on 100 of the questions Ananke's settings were chosen on, never a held-out one: its search
type at the default 15 results, then the top-scoring one at 10 and 30, chosen by the dataset's rule, a tie going to the
router at 15.

| Cognee, 100 tuning questions | Dataset's rule | Words rule | Strict |
|---|---|---|---|
| Router, 15 results (its default) | 54% | 76% | 73% |
| `HYBRID_COMPLETION`, 15 | 53% | 74% | 72% |
| `GRAPH_COMPLETION`, 15 | 51% | 59% | 58% |
| `CHUNKS`, 15 | 61% | 68% | 67% |
| `CHUNKS`, 10 | 59% | 65% | 65% |
| `CHUNKS`, 30 | **65%** | 71% | 71% |

Held out: `CHUNKS` at 30 results. On the words or the strict rule the router at 15 would have been chosen. With
`CHUNKS`, Cognee returns passages and no answer of its own, so its context goes through the same prompt and model as
Ananke's.

**The scoring rules.** The dataset's rule: the answer shares a word with the gold answer, words split on spaces. The
words rule: the same with punctuation left out. Strict: the normalized answers are equal. They differ because the
dataset's rule marks `Yes.` wrong against `Yes`: of the 19 answers of Ananke's first run right on words but wrong by
the dataset's rule, 17 are `Yes.` or `No.`.

**Results**, the same 200 held-out questions on both sides, none failed. Ananke in memory twice, unchanged, and once
on Postgres; by type on the dataset's rule:

| Held-out 200 | Dataset's rule | Words rule | Strict | Comparison | Inference | No answer | Time order |
|---|---|---|---|---|---|---|---|
| Ananke, in memory, run 1 | **65.5%** | 74.5% | 72.0% | 58% | 98% | 54% | 52% |
| Ananke, in memory, run 2 | **68.5%** | 75.5% | 73.0% | 68% | 98% | 56% | 52% |
| Ananke, Postgres | 65.0% | 74.0% | 70.0% | 56% | 98% | 52% | 54% |
| Cognee's context, same prompt and model | 62.5% | 70.5% | 67.0% | 48% | 98% | 40% | 64% |

Question by question, each Ananke run against Cognee's (answers right; McNemar's exact p):

| Paired | Rule | Ananke | Cognee | Only Ananke right | Only Cognee right | McNemar p |
|---|---|---|---|---|---|---|
| In memory, run 1 | Dataset's rule | 131 | 125 | 22 | 16 | 0.42 |
| | Words rule | 149 | 141 | 19 | 11 | 0.20 |
| | Strict | 144 | 134 | 22 | 12 | 0.12 |
| In memory, run 2 | Dataset's rule | 137 | 125 | 29 | 17 | 0.10 |
| | Words rule | 151 | 141 | 24 | 14 | 0.14 |
| | Strict | 146 | 134 | 25 | 13 | 0.07 |
| Postgres | Dataset's rule | 130 | 125 | 27 | 22 | 0.57 |
| | Words rule | 148 | 141 | 21 | 14 | 0.31 |
| | Strict | 140 | 134 | 23 | 17 | 0.43 |

**What the rules say about the lead:** Ananke is ahead on every run and every rule, by 2.5 to 6 points, and no
difference is significant (p 0.07 to 0.57). Two unchanged Ananke runs differ by 3 points on the dataset's rule, as
much as Ananke's lead in run 1. So Ananke is at least as good as Cognee on these questions, not shown better.
Comparison questions and questions with no answer go to Ananke; time-order questions go to Cognee (64% against 52 to
54%), for a reason not measured. Questions with no answer are low on both sides: the model often answers a question
built on a false premise instead of saying it can't.

### What each side cost

Both sides embedded locally with the same model and paid nothing for it, and both answered with the same hosted
model. The difference in spend before the first question is one step: Cognee builds a graph with a language model,
and Ananke's runs had no such step.

| | Ananke | Cognee 1.6.12 |
|---|---|---|
| Embedding the corpus | bge-small-en-v1.5 on the local CPU: 12.5 minutes, no spend | the same model on the local CPU (fastembed), no spend; not timed apart from the build |
| Building with a language model | none: not used in these runs | its graph: 3,193 calls to `openai/gpt-6-luna`, $5.21 |
| Time before the first question | 12.5 minutes, all of it the embedding | 15 seconds to add, then 65 minutes to build (embedding and graph together) |
| 200 answers | $0.15 to $0.18 | $0.36, on Cognee's longer context |

What the times do and do not compare:

- **The two build times are not the same kind of work.** Ananke's is local computation only. Cognee's is mostly calls
  to a hosted model, at most 32 at once (the one setting changed, above); with more at once it would likely be
  shorter, and it depends on the provider that day. Read it as what the build took in this setup, not as a speed
  comparison of the two libraries.
- **Ananke's embedding time depends on the machine.** It was measured on a 4-core CPU with no GPU.
- **With the vectors already cached,** Ananke's index loads in 16 seconds on Postgres. That is a second run, not a
  first one, and is not the figure to set against Cognee's build.
- **The answers differ in spend because of context length,** not price: the same model answered both sides.

Cognee's held-out context held 78% of the evidence sentences, at a median of 60,800 characters per question. Its
tuning pass cost $0.64.

---

## MuSiQue

[MuSiQue](https://github.com/StonyBrookNLP/musique) v1.0 (CC BY 4.0) composes 2 to 4 single-hop questions into one,
so that a later hop's paragraph names an entity the question never mentions. Dev sets from Hugging Face
`bdsaglam/musique` at `22873a40`; the evaluation script from the authors' repository at `922ac98f`. 300 dev questions
(153 2-hop, 89 3-hop, 58 4-hop), drawn once with seed 20261209; their paragraphs are pooled into one corpus of 4,465,
each paragraph once.

**Run:** Ananke `10aaa213` (library as at `ac284ef4`; the second unanswerable run at `4202ebfd`), bge-small-en-v1.5,
`openai/gpt-6-luna`, 2026-12-09. Default settings, nothing tuned on the sample.

### Finding the supporting paragraphs (no language model call)

805 supporting paragraphs for the 300 questions. Recall@k: the share of a question's supporting paragraphs in its top
k. All@k: the questions with every one of them there.

| Mode | Store | Recall@10 | Recall@20 | All@10 | All@20 |
|---|---|---|---|---|---|
| `Dense` | memory | 0.6222 | 0.7061 | 30.0% | 39.0% |
| `Dense` | Postgres | 0.6222 | 0.7061 | 30.0% | 39.0% |
| `Sparse` | memory | 0.5275 | 0.6300 | 16.0% | 27.3% |
| `Sparse` | Postgres | 0.5292 | 0.6336 | 16.3% | 27.3% |
| `Hybrid` | memory | 0.6253 | 0.7039 | 28.0% | 38.3% |
| `Hybrid` | Postgres | 0.6269 | 0.7067 | 27.7% | 39.3% |

One search finds part of a chain, rarely all of it: for the 4-hop questions every supporting paragraph is in the top
20 for 1.7% to 3.4% of them (in memory). Vector search, and `Hybrid` with it, leads here, unlike on MultiHop-RAG: the
questions are paraphrases that share few words with the paragraphs.

### Answers

MuSiQue-Ans's 300, keyword search, top 6, two unchanged runs. MuSiQue's official score is answer F1 by its own script;
exact match is beside it. They differ because F1 gives credit for the words an answer shares with the gold answer or
an alias, while exact match needs the whole normalized answer.

| Run | Answer F1 | Exact match | *Insufficient Information* | Cost |
|---|---|---|---|---|
| Run 1 | **0.375** | 0.257 | 39.3% | $0.068 |
| Run 2 | **0.385** | 0.270 | 37.0% | $0.062 |

Retrieval bounds it: the six results held every supporting paragraph for 38 of the 300 questions.

**MuSiQue-Full's unanswerable questions** (each sampled question's twin, with one to three supporting paragraphs taken
out): the model declined 49.3% and 53.3% of them (148 and 160 of 300, two runs). Of the 248 with a missing paragraph
nowhere in the pooled corpus, it declined 51.2% and 55.6%; the rest it answered, often with the right answer, which
the corpus can't support. Cost $0.074 and $0.069.

**Beside MuSiQue's own baselines** (answer F1 0.42 to 0.50 on the whole dev set, from the authors' README), these are
0.04 to 0.12 lower, in a harder setting: those models are trained on MuSiQue and read each question's own 20
paragraphs; here one search runs over 4,465 pooled paragraphs and six results reach a model never trained on it.

---

## BEIR: SciFact

[BEIR](https://github.com/beir-cellar/beir) SciFact: 5,183 abstracts and 300 test queries with 339 judgements, from
Hugging Face `BeIR/scifact` at `984eed82` and `BeIR/scifact-qrels` at `2938d17d`. Each abstract is indexed under its
id with its title on its chunks (5,702 chunks); each query is searched once for the top 100, one result per abstract.

**Run:** Ananke `53a2fcc3`, bge-small-en-v1.5, no answering model (retrieval only), 2026-12-08. Default settings,
nothing tuned, run once.

BEIR's official score is nDCG@10; Recall@100 is beside it. They differ because nDCG@10 rewards the right abstracts
near the top of the first ten, while Recall@100 counts the judged abstracts anywhere in the first hundred.

| Mode | Store | nDCG@10 | Recall@100 |
|---|---|---|---|
| `Dense` | memory | **0.7151** | 0.9567 |
| `Dense` | Postgres | **0.7151** | 0.9567 |
| `Sparse` | memory | 0.6470 | 0.8626 |
| `Sparse` | Postgres | 0.6660 | 0.8792 |
| `Hybrid` | memory | 0.6991 | 0.9750 |
| `Hybrid` | Postgres | 0.7106 | 0.9717 |

Beside the published figures, each read on 2026-12-08:

| Published | nDCG@10 | Recall@100 | Source |
|---|---|---|---|
| BM25, BEIR's setting (title and text as two fields) | 0.6647 | 0.9076 | Anserini's BEIR regression (github.com/castorini/anserini at `3debe9b3`), which reproduces the BEIR paper's 0.665 and 0.908 |
| BM25, one field (Anserini flat) | 0.6789 | 0.9253 | the same, its flat regression |
| bge-small-en-v1.5 | 0.71275 | 0.94167 | the model card's MTEB SciFact results (huggingface.co/BAAI/bge-small-en-v1.5 at `5c38ec7c`) |

`Dense` matches the model's published figure. `Hybrid` is not above `Dense` on the first ten, but finds the most
within the first hundred. Keyword search is level with BM25 in BEIR's setting on Postgres and below it in memory (see
below). Indexing took 841 s in memory with the corpus embedded, 40 s on Postgres with the vectors cached.

NFCorpus and FiQA, the other two BEIR sets planned, were not run: NFCorpus's terms allow academic use only, and
FiQA's data is for non-commercial use only.

---

## What these numbers do not show

- **MultiHop-RAG's settings were chosen on half of it.** Ananke's setting (keyword search, three passages per article
  joined, top 6) was chosen on 200 sampled questions, and Cognee's tuning pass ran on 100 of those; the answers above
  are on 200 others. The retrieval table covers all 2,255 questions with evidence, the same set the per-article limit
  and joined passages were measured on when they were chosen. MuSiQue and SciFact ran on default settings.
- **English only.** All three sets are in English.
- **One small embedder.** Every figure uses bge-small-en-v1.5, quantized, on the CPU, with no query instruction. A
  larger embedder, a reranker or a GPU was not measured.
- **Answers flip between runs.** Two unchanged MultiHop-RAG runs differ on 26 of the 200 answers by the dataset's rule
  (14 by words, 16 strict), about 1 in 10, and by 3 points; MuSiQue's two runs differ on 79 of 300, about 1 in 4,
  mostly between declining and a guess. So a difference of a few points between two answer figures is not one.
  Retrieval calls no language model and does not vary: keyword search runs no model, and the local embedding model
  gives the same vectors each time.
- **In memory and Postgres differ, a little.** `Dense` is the same on both. Keyword search, and `Hybrid` with it, is
  not: all evidence in the top 10 on MultiHop-RAG 68.51% in memory against 67.23% on Postgres; nDCG@10 on SciFact
  0.6470 against 0.6660 (0.019 apart); MuSiQue's Recall@20 0.6300 against 0.6336. Answers on MultiHop-RAG: 65.5% in
  memory (run 1) against 65.0% on Postgres, differing on 35 answers, with the context different for 127 of the 200
  questions.
- **Where Ananke is below a published baseline:**
  - SciFact keyword search in memory is 0.018 below BM25 in BEIR's setting and 0.032 below Anserini's flat BM25; on
    Postgres it is level with BEIR's setting and 0.013 below the flat one. The likely reason is the missing stemming:
    neither store stems words or drops stop words, while Anserini's BM25 stems (Porter) and drops them, so a query
    word in another form (`inhibits`, `inhibition`) does not match. The two stores also split words differently,
    which is the likely reason for the 0.019 between them. Both stores are left as they are.
  - SciFact `Hybrid` is below `Dense` on nDCG@10: reciprocal rank fusion with equal weights gives the weaker keyword
    ranking as much say as the vector one.
  - MuSiQue's answer F1 is 0.04 to 0.12 below MuSiQue's own trained baselines, in the harder setting described above.
- **What a single search can't do.** MuSiQue's multi-hop chains are measured with one search per question; an agent
  searching several times, or links between passages, is not measured.
- **Cognee with one model.** Cognee ran on its default model only, its graph built once; how its score depends on a
  stronger graph model is not measured.
- **One host.** Times are from one CPU host, shared with other work during some runs.

---

## Running it again

From [`src/benchmarks/knowledge`](../src/benchmarks/knowledge/), whose README has every command. These produce the first
table on this page, MultiHop-RAG retrieval in each mode and store, with no language model call, no key and no spend (the
embedding model is downloaded and run locally) (Python, the .NET SDK `global.json` names, and Docker for Postgres, as
that README lists):

```bash
git clone https://github.com/sevensamurai/Ananke.git
cd Ananke/src/benchmarks/knowledge

# The dataset and the embedding model, each at a pinned revision, into .data/
python3 -I fetch.py multihop .data/multihop-71ac0d0
python3 -I fetch.py model .data/bge-small-en-v1.5

dotnet build -c Release Knowledge.Bench.csproj

# In memory: the three search modes (the first run embeds the corpus on the CPU)
dotnet run -c Release --no-build -- retrieval .data/multihop-71ac0d0 title,source,published_at 3j

# On Postgres (pgvector, in Docker)
eval "$(bash postgres.sh up)"
dotnet run -c Release --no-build -- retrieval .data/multihop-71ac0d0 title,source,published_at 3j --store postgres
bash postgres.sh down
```

The in-memory keyword figure is the `Sparse` entry's `all_evidence@10`. The answers, Cognee's script, MuSiQue and
SciFact each have their section in that README; the answer runs need an OpenRouter key and spend a few cents to a few
dollars, as the costs above show.

### What running it again costs

What each part cost here, through OpenRouter at its prices on 2026-12-08 and 2026-12-09, on the host above. The
spend is what each run's results file records.

| Part | Time | Spend |
|---|---|---|
| Ananke, retrieval on all three sets | the first run embeds each corpus on the CPU: 12.5 minutes (MultiHop-RAG), 14 minutes (SciFact), 4 minutes (MuSiQue); later runs reuse the cached vectors | none |
| Ananke, MultiHop-RAG answers, 200 questions | not recorded | $0.15 to $0.18 a run; three runs, $0.51 |
| Ananke, MuSiQue answers and unanswerable twins, 300 questions each | not recorded | $0.06 to $0.07 a run; four runs, $0.27 |
| Cognee, build | 65 minutes | $5.21 |
| Cognee, tuning pass and 200 answers | not recorded | $0.64 and $0.36 |

So the Ananke side of this page costs about $0.80 to run again and the Cognee side about $6.20. The answer runs' wall
time was not recorded. Every command that spends takes a spending stop, and prices and the model behind a name
change, so expect other amounts on another day.

Not measured: Ananke with a hosted embedding model in place of the local one. It would add a small spend, take the
embedding off the CPU, and give other scores, since it is another embedder.
