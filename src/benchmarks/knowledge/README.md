# Knowledge benchmarks

Public benchmarks run on Ananke's knowledge layer, with the script that puts the same questions to
[Cognee](https://github.com/topoteretes/cognee) for comparison. Nothing here ships: it measures. It is built with
`src/Ananke.slnx` and never packed. Data, vectors and results go to `.data/` in this folder, which git ignores; nothing
fetched is ever executed.

- **Dataset:** [MultiHop-RAG](https://huggingface.co/datasets/yixuantt/MultiHopRAG) at revision `71ac0d0` (ODC-BY):
  609 news articles, 2,556 questions (comparison 856, inference 816, temporal 583, null 301), each answered from 2–4
  articles.
- **Retrieval** (no model call): an evidence article is found when a result in the top k comes from it, an evidence
  fact when a result in the top k contains its text; each query with evidence is scored in each search mode (`Dense`,
  `Sparse`, `Hybrid`).
- **QA** (one model call per question, on a sample): the top results in the dataset's own prompt, scored by the
  dataset's rule (`qa_evaluate.py`: the answer shares a word with the gold answer, after the text in
  `The answer to the question is "…"` is taken out), by the same rule on words with punctuation left out, and strictly
  (normalized answers equal).
- **BEIR** (no model call): SciFact's test queries, scored by nDCG@10 and Recall@100 (below).
- **MuSiQue** (retrieval with no model call, answers on its sample): 300 dev questions, scored by the share of their
  supporting paragraphs found and by MuSiQue's own evaluation script (below).
- **Embeddings:** bge-small-en-v1.5 (quantized ONNX, revision `aa8f8b0`), run locally by `Ananke.Embeddings.Onnx`.
- **Model** for QA and for Cognee: one OpenRouter model, `KNOWLEDGE_MODEL` (default `openai/gpt-6-luna`, Cognee's own
  default model). No temperature, output limit or provider preference is sent, on either side (the model's own
  defaults and OpenRouter's own routing, as Cognee leaves them), and a reasoning effort only when
  `KNOWLEDGE_REASONING_EFFORT` names one.

## What you need

- The .NET SDK that `global.json` at the repository's root names (10.0.302 or a later feature band).
- Python 3.10 to 3.14, for fetching the data and for the Cognee script.
- Docker, only for `--store postgres`.
- For QA and Cognee only: an [OpenRouter](https://openrouter.ai) key in the environment variable
  `OPENROUTER_API_KEY`. It is read from the environment, never printed and never written to a results file.
  Retrieval makes no model call and needs no key.

## From an empty folder to a retrieval result

```bash
git clone https://github.com/sevensamurai/Ananke.git
cd Ananke/src/benchmarks/knowledge

# 1. The dataset and the embedding model, each at a pinned revision, into .data/ (about 80 MB)
python3 -I fetch.py multihop .data/multihop-71ac0d0
python3 -I fetch.py model .data/bge-small-en-v1.5

# 2. Build the harness (it builds the Ananke projects it uses from this checkout)
dotnet build -c Release Knowledge.Bench.csproj

# 3. Retrieval on all 2,255 questions with evidence, in the three search modes, in memory.
#    Arguments: data, fields put on chunks, per-article limit ("3j": up to three passages per article, joined)
dotnet run -c Release --no-build -- retrieval .data/multihop-71ac0d0 title,source,published_at 3j
```

The first run embeds the corpus on the CPU (10 to 20 minutes); vectors are cached in `.data/cache/`, so later
runs take about a minute unless the chunks change. The figures are printed and written to
`.data/results-retrieval-<settings>.json`, with each query's evidence ranks in `…-queries.json`. Keyword search is
the `Sparse` entry; `all_evidence@10` is the share of questions with every evidence article in the top 10.

## Commands

```bash
# Retrieval: [fields] [per-article limit] [Plain|OutletFilter|OutletSplit] [modes, e.g. Sparse,Hybrid]
dotnet run -c Release --no-build -- retrieval .data/multihop-71ac0d0 title,source,published_at 3j

# QA on a sample: fields, per type, top k, mode, spending cap in USD, per-article limit [gold] [--held-out]
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- \
  qa .data/multihop-71ac0d0 title,source,published_at 50 6 Sparse 0.40 3j --held-out

# A QA run's saved answers scored again by every rule, without a call
dotnet run -c Release --no-build -- rescore .data/results-qa-<settings>.json
```

- `--held-out` samples only questions outside the 50 per type the search settings were chosen on (every n-th question
  of each type), so a reported figure was never tuned on. The Cognee script takes the same flag and the same questions.
- `gold` hands the model each question's evidence sentences instead of search results: the most any retrieval could
  give it.
- `--label <text>` adds to the results' file name. QA holds every call to its spending cap, a 2-minute limit and one
  attempt, and stops at the cap.

## BEIR

`beir` scores a [BEIR](https://github.com/beir-cellar/beir) set as BEIR does: nDCG@10 and Recall@100 on its test
queries, in each search mode, with no model call. Each document is indexed under its id with its title on its chunks,
by the same default chunker and embedder as above; a query is searched once for the top 100 documents (one result per
document), whose first 10 are the top 10. nDCG takes each judged grade as the gain, as trec_eval does.

```bash
python3 -I fetch.py beir-scifact .data/beir-scifact     # about 3 MB; needs .data/bge-small-en-v1.5 too
dotnet run -c Release --no-build -- beir .data/beir-scifact [--store postgres]
```

The results go to `.data/results-beir-<set>[-postgres].json`, with the index time and each mode's search time.
`fetch.py` pins each set's revision and checks every file's SHA-256. Only SciFact is fetched: NFCorpus's terms allow
academic use only, and FiQA's data is for non-commercial use only, so `fetch.py beir-nfcorpus` and `beir-fiqa` print
that reason and stop. In Postgres the set's table is `beir_<set>_chunks`, made again on each run.

## MuSiQue

[MuSiQue](https://github.com/StonyBrookNLP/musique) (CC BY 4.0) composes 2 to 4 single-hop questions into one, so that
a question can't be answered from one paragraph. `musique-sample.txt` holds the 300 dev questions sampled, with the seed
and the line that drew them. Each question comes with 20 paragraphs, 2 to 4 of them supporting; the sample's paragraphs
are pooled into one corpus, each paragraph once, under its title.

```bash
python3 -I fetch.py musique .data/musique     # about 90 MB: the -Ans and -Full dev sets, and evaluate_v1.0.py
dotnet run -c Release --no-build -- musique .data/musique retrieval [--store postgres]
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique answers 0.20 [--label run1]
cd .data/musique && python3 evaluate_v1.0.py ../predictions-musique-answers-run1.jsonl ../musique-sample-ans.jsonl
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique unanswerable 0.20
```

- **retrieval** (no model call): the share of each question's supporting paragraphs in the top 5, 10 and 20 (one
  result per paragraph), and the share of questions with all of them there, in each search mode, by hop count.
- **answers**: MuSiQue-Ans's sample, with the MultiHop-RAG setting (`Sparse`, top 6, up to three passages per source
  joined) and prompt, which asks for *Insufficient Information* when the context can't answer; MuSiQue publishes no
  prompt of its own. It writes the predictions and the sample's own lines of the set, unchanged, for MuSiQue's
  `evaluate_v1.0.py` (answer F1 and exact match over the answer and its aliases; its support F1 here counts the
  question's own paragraphs in the context). The script is fetched at a pinned commit with its SHA-256 checked, and
  run as it is: it needs no package.
- **unanswerable**: MuSiQue-Full's unanswerable twin of each sampled question (one to three supporting paragraphs taken
  out, other paragraphs put in), over a corpus pooled from those questions' own paragraphs: the share answered
  *Insufficient Information*. A question whose missing paragraphs other questions brought into the pool, every one of
  them, is counted apart.

The results go to `.data/results-musique-<part>[-postgres][-<label>].json`; retrieval writes each question's
supporting ranks to `…-queries.json`. In Postgres the table is `musique_chunks`, made again on each run.

## On Postgres

`--store postgres` builds the index in the table `multihop_chunks` (emptied first) on the server whose connection
string is in `KNOWLEDGE_BENCH_POSTGRES`. `postgres.sh` runs `pgvector/pgvector:pg17` for it as a Docker Compose
project, `knowledge-bench` on port 55432 unless `COMPOSE_PROJECT_NAME` and `DEVENV_PORT` say otherwise, and keeps
nothing on `down`:

```bash
eval "$(bash postgres.sh up)"     # starts it, waits until it is ready, sets KNOWLEDGE_BENCH_POSTGRES
dotnet run -c Release --no-build -- retrieval .data/multihop-71ac0d0 title,source,published_at 3j --store postgres
bash postgres.sh down             # removes it and its data
```

Run one `--store postgres` command at a time per container: each empties the table first. Take the container down and
up between two Ananke versions, so each builds its table from nothing.

## Cognee

`cognee/multihop.py` builds Cognee's graph from the same corpus (each article with its title, source and date, as the
harness puts them on chunks) and asks it the same sample, two ways: Cognee's retrieved context through the same
prompt and model as the harness (only retrieval differs), and Cognee answering itself with the dataset's instructions
as its system prompt. `paired` sets a Cognee run beside a harness QA run question by question, by each rule, with
McNemar's exact p.

```bash
python3 -m venv .venv && .venv/bin/pip install -r cognee/requirements.txt
export OPENROUTER_API_KEY=…
# The graph, in a new store under .data/<stamp>/ (never reuse an interrupted one). Try --docs 5 first, for its cost:
# with openai/gpt-6-luna, five articles cost $0.043; the 609 cost $5.21 (3,193 calls, about an hour) on 2026-12-09.
KNOWLEDGE_BUDGET_USD=7.00 .venv/bin/python cognee/multihop.py build mh1 .data/multihop-71ac0d0
# The tuning questions, one run per search type and result count to compare (here CHUNKS at 30)
KNOWLEDGE_BUDGET_USD=0.50 .venv/bin/python cognee/multihop.py ask mh1 .data/multihop-71ac0d0 \
  --per-type 25 --tuned --no-own --search-type CHUNKS --top-k 30
# The held-out questions, with the search type and result count chosen on the tuning questions
KNOWLEDGE_BUDGET_USD=0.50 .venv/bin/python cognee/multihop.py ask mh1 .data/multihop-71ac0d0 \
  --per-type 50 --held-out --no-own --search-type CHUNKS --top-k 30
.venv/bin/python cognee/multihop.py paired .data/mh1/results/multihop-ask-50-heldout-CHUNKS-top30.json \
  .data/results-qa-<settings>-heldout.json
```

- **Guards:** a command exits once it spends `KNOWLEDGE_BUDGET_USD` (default 0.50) by the cost OpenRouter reports, or
  once more than 3 replies hit the model's output ceiling; Cognee's own retries and timeouts are left as they are. The
  results count the calls each OpenRouter provider served.
- **Structured output:** litellm lists `openai/gpt-6-luna` as taking a JSON schema, but not under OpenRouter's prefix, so
  the script marks the OpenRouter model as taking one; Cognee then asks for its graph as it would from OpenAI directly,
  rather than falling back to prompted JSON.
- Cognee 1.6.12 pins `ladybug==0.22.3`, which holds the fixes for the database-size accounting
  ([LadybugDB/ladybug#924](https://github.com/LadybugDB/ladybug/issues/924)) and the store left unreadable after a
  refused write ([#1386](https://github.com/LadybugDB/ladybug/issues/1386)) that stopped builds with 1.6.6, so
  `KUZU_MAX_DB_SIZE` is left at Cognee's default.
- **In flight:** at most 32 of Cognee's model calls at once (`LLM_MAX_CONCURRENT_REQUESTS`, Cognee's own setting,
  unlimited by default), the one recommended setting of Cognee's changed for the runs: with no
  output limit, OpenRouter reserves each call's full possible output against the account's credits, and Cognee's
  unbounded extraction ran past them with a 402 (`in_flight_budget_exhausted`). The same requests are sent, only fewer
  at a time.
- Cognee embeds with the same bge-small-en-v1.5 (through fastembed), keeps its stores in `.data/<stamp>/`, and runs with
  telemetry, access control, caching and automatic improve off (`cognee/env.py`).
