# Knowledge benchmarks

Public benchmarks run on Ananke's knowledge layer, with the script that puts the same questions to
[Cognee](https://github.com/topoteretes/cognee) for comparison. Nothing here ships: it measures. It is built with
`src/Ananke.slnx` and never packed. Data, vectors and results go to `.data/` in this folder, which git ignores; nothing
fetched is ever executed.

- **Dataset:** [MultiHop-RAG](https://huggingface.co/datasets/yixuantt/MultiHopRAG) at revision `71ac0d0` (ODC-BY):
  609 news articles, 2,556 questions (comparison 856, inference 816, temporal 583, null 301), each answered from 2–4
  articles.
- **Retrieval** (no language model call; `Dense` and `Hybrid` run the local embedding model): an evidence article is
  found when a result in the top k comes from it, an evidence fact when a result in the top k contains its text; each
  query with evidence is scored in each search mode (`Dense`, `Sparse`, `Hybrid`).
- **QA** (one model call per question, on a sample): the top results in the dataset's own prompt, scored by the
  dataset's rule (`qa_evaluate.py`: the answer shares a word with the gold answer, after the text in
  `The answer to the question is "…"` is taken out), by the same rule on words with punctuation left out, and strictly
  (normalized answers equal).
- **BEIR** (no language model call): SciFact's test queries, scored by nDCG@10 and Recall@100 (below).
- **MuSiQue** (retrieval with no language model call, answers on its sample): 300 dev questions, scored by the share of
  their supporting paragraphs found and by MuSiQue's own evaluation script (below).
- **FRAMES** (retrieval with no language model call, answers on 50 questions): full Wikipedia articles, scored by the
  gold articles hybrid finds and by answers matched to the expected answer (below).
- **Embeddings:** bge-small-en-v1.5 (quantized ONNX, revision `aa8f8b0`), run locally by `Ananke.Embeddings.Onnx`.
- **Model** for QA and for Cognee: one OpenRouter model, `KNOWLEDGE_MODEL` (default `openai/gpt-6-luna`, Cognee's own
  default model); the harness can name another provider per role ([A model per role](#a-model-per-role)). No temperature, output limit or provider preference is sent, on either side (the model's own
  defaults and OpenRouter's own routing, as Cognee leaves them), and a reasoning effort only when
  `KNOWLEDGE_REASONING_EFFORT` names one.

## What you need

- The .NET SDK that `global.json` at the repository's root names (10.0.302 or a later feature band).
- Python 3.10 to 3.14, for fetching the data and for the Cognee script.
- Docker, only for `--store postgres`.
- For QA and Cognee only: an [OpenRouter](https://openrouter.ai) key in the environment variable
  `OPENROUTER_API_KEY`. It is read from the environment, never printed and never written to a results file.
  The harness's own runs can name another provider per role, below.
  Retrieval calls no language model and needs no key; its embedding model runs locally.

## A model per role

The harness asks a model in two roles: answering (every run that answers) and the agent (`musique … agent`). Each role
is set from the environment under its prefix, `KNOWLEDGE` for answering and `KNOWLEDGE_AGENT` for the agent:

| Variable | What it sets |
|---|---|
| `<prefix>_PROVIDER` | `openrouter` (the default), `anthropic`, or `openai` for any OpenAI-compatible endpoint |
| `<prefix>_MODEL` | the model id; for OpenRouter the default is `openai/gpt-6-luna`, the others have none |
| `<prefix>_ENDPOINT` | the endpoint of an `openai` provider, such as `http://localhost:11434/v1` for a local server |
| `<prefix>_REASONING_EFFORT` | a reasoning effort sent to OpenRouter; for no other provider |

Each provider has its own key: `OPENROUTER_API_KEY`, `ANTHROPIC_API_KEY`, or `<prefix>_API_KEY` for an `openai`
endpoint (any value for a server that takes none). Keys are read from the environment, never printed or saved; the
results name each role's provider, model and endpoint. With nothing set, both roles are OpenRouter's
`openai/gpt-6-luna`, so every earlier run reproduces. A local or regional model is named as an `openai` endpoint:

```bash
KNOWLEDGE_AGENT_PROVIDER=openai KNOWLEDGE_AGENT_ENDPOINT=http://localhost:11434/v1 KNOWLEDGE_AGENT_MODEL=qwen3:8b \
KNOWLEDGE_AGENT_API_KEY=local OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique agent 1.00
```

A call whose provider reports no cost (Anthropic, most OpenAI-compatible endpoints) is priced, against the spending
cap, at 0.10 and 0.50 USD per million input and output tokens, the list rates of `openai/gpt-6-luna` and
`claude-haiku-5-5`, and a call of more than 100,000 input tokens wholly at 0.50 and 2.50, `claude-haiku-5-5`'s rates
for a longer prompt; a model priced higher spends more than the cap counts.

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
queries, in each search mode, with no language model call. Each document is indexed under its id with its title on
its chunks, by the same default chunker and embedder as above; a query is searched once for the top 100 documents (one
result per document), whose first 10 are the top 10. nDCG takes each judged grade as the gain, as trec_eval does.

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
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique tags 1.50
dotnet run -c Release --no-build -- musique .data/musique spike
dotnet run -c Release --no-build -- musique .data/musique spike-rest
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique spike-answers 0.10 --label run1
cd .data/musique && for arm in hybrid followed_links borrowed_names; do
  python3 evaluate_v1.0.py ../predictions-musique-spike-answers-run1-$arm.jsonl ../musique-spike-sample-ans.jsonl
done
dotnet run -c Release --no-build -- musique .data/musique spike-lanes
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique spike-lanes-answers 0.05 --label run1
OPENROUTER_API_KEY=… ANTHROPIC_API_KEY=… KNOWLEDGE_AGENT_PROVIDER=anthropic KNOWLEDGE_AGENT_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- musique .data/musique agent 3.00 --label run1
OPENROUTER_API_KEY=… ANTHROPIC_API_KEY=… KNOWLEDGE_AGENT_PROVIDER=anthropic KNOWLEDGE_AGENT_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- musique .data/musique agent 1.50 --whole-sample --label 300-run1
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique supporting 0.30
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique entities 2.00 [2000] [--label max2000]
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique entity-search 3.00
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique entity-answers 0.10 --label run1
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes 0.10 probe
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes 0.30 compare
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes 1.00 pool sticky
dotnet run -c Release --no-build -- musique .data/musique notes export .data/notes-text
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes bench .data/notes-text 0.10 probe
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes bench .data/notes-text 1.00
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes linked probe .data/notes-linked-probe 0.10
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes linked pool .data/notes-linked 0.95
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes tree .data/notes-linked 0.10 probe
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes tree .data/notes-linked 0.50
dotnet run -c Release --no-build -- musique .data/musique notes links .data/notes-text .data/notes-linked
dotnet run -c Release --no-build -- musique .data/musique notes row-tree .data/notes-text
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes mentions probe .data/notes-mentions-probe .data/notes-text 0.10
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes mentions ten .data/notes-mentions-ten .data/notes-text 0.45
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes entries probe .data/notes-entries-probe .data/notes-text 0.10
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique notes entries ten .data/notes-entries-ten .data/notes-text 0.80
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 dotnet run -c Release --no-build -- musique .data/musique notes entries forty-probe .data/notes-entries-forty-probe .data/notes-text 0.20
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 dotnet run -c Release --no-build -- musique .data/musique notes entries forty .data/notes-entries-forty .data/notes-text 2.30
cd .data/musique && for arm in hybrid entity_search; do
  python3 evaluate_v1.0.py ../predictions-musique-entity-answers-run1-$arm.jsonl ../musique-entity-sample-ans.jsonl
  python3 evaluate_v1.0.py ../predictions-musique-entity-answers-run1-$arm-answerable.jsonl ../musique-entity-sample-ans-answerable.jsonl
done
OPENROUTER_API_KEY=… dotnet run -c Release --no-build -- musique .data/musique entity-spike 0.50
```

- **retrieval** (no language model call): the share of each question's supporting paragraphs in the top 5, 10 and 20
  (one result per paragraph), and the share of questions with all of them there, in each search mode, by hop count.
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
- **tags**: one call per pooled paragraph, held to a JSON schema, lists the names (people, organisations, titled
  works), places and dates it states, each as its exact text with its kind; a tag whose text is not in its paragraph
  is dropped and counted. A probe of 100 calls prints its spend and the projected spend for the paragraphs not yet
  tagged; above the cap, or when no probe reply can be read as tags, no further call is made.
  Replies are cached per model in `.data/cache/musique-tags-<model>.jsonl`
  (`musique-tags-<model>-effort-<effort>.jsonl` when `KNOWLEDGE_REASONING_EFFORT` names one), so a second run
  makes no call for a paragraph already tagged. The kept tags go to `musique-tags.json` in `.data/`, which a run
  that left more than 100 paragraphs untagged leaves as it was when it covers more paragraphs.
  `musique-spike-sample.txt` holds the 40 questions they are tried on, with the seed and the rule that drew them.
- **spike** (no language model call; reads `musique-tags.json` in `.data/`): on those 40, the first 30 failed by hybrid search and the
  last 10 passed, three arms, each scored apart for the 30 and the 10. *Hybrid* is the retrieval run's search (top 20,
  one result per paragraph). *Followed links*: paragraphs sharing a tag are linked, a rarer tag weighing more and a tag
  in more paragraphs than a cut-off not linked; links are followed from hybrid's first results for up to a number of
  hops, and each paragraph reached has its activation, times a blend, added to its search score, so no hybrid result
  leaves the candidates. *Borrowed names*: each paragraph is indexed with one more header field, `related`, the titles
  of the paragraphs it shares a tag with below a cut-off, and searched by one hybrid search. Each arm's settings are
  chosen on the 40 over a fixed grid; the results file holds the settings chosen, the whole grid, each question's
  supporting ranks per arm, each hop with why hybrid misses its paragraph and its place among all of followed links'
  candidates, and what `LinkedKnowledgeStore` could not do that the harness does. Tuned on its own questions, these
  figures are not for the public benchmarks page.
- **spike-rest** (no language model call; after `spike`, whose results file gives the settings): the three arms on the
  sample's other 260 questions with the settings chosen on the 40, over all of them, apart for those hybrid fails and
  passes, and by hop count.
- **spike-answers** (after `spike`, for the same reason, so `spike` takes no `--label`): the 40 answered over the
  first 6 paragraphs of each arm, with the prompt of **answers**, the three arms under one spending cap. A paragraph is
  given as hybrid's index holds it, so borrowed names only rank it and are never in the context. It writes each arm's
  predictions and the 40's own lines of the set for `evaluate_v1.0.py`. Run it twice, with two labels: answers differ
  between unchanged runs. The same limit as **spike**'s holds: not for the public benchmarks page.
- **spike-lanes** (no language model call; after `spike`, whose results file gives the followed-links settings): the 22
  questions of `musique-lanes-sample.txt`, those of the 40 where blended followed links did poorly, with the rule that
  picked them. Two lanes fill the six paragraphs the answers read: the search lane is hybrid's results in hybrid's
  order; the link lane is the paragraphs reached in one hop from them, other than the search lane's part of the six,
  ranked by activation alone. Three layouts: hybrid's first 4 and the link lane's first 2; 3 and 3; each of hybrid's
  first 3 followed by the paragraph most strongly linked to it. For hybrid, followed links, borrowed names and each
  layout it prints the questions with every supporting paragraph in the six and the supporting paragraphs there, and
  how many of those hybrid had in its first four are missing; the results file adds, for each supporting paragraph a
  layout misses, its rank in the link lane and the linked paragraphs taken instead.
- **spike-lanes-answers** (after `spike`): the 22 answered over hybrid's first six and over the six of the layout with
  the most questions complete, as **spike-answers** asks them; it prints the script's command for each.
- **agent** (`agent <maxCost> [n] [--whole-sample] [--retry-failed]`): the spike's 40, or with `--whole-sample` the 300 of
  `musique-sample.txt`; only the first n of them when n is given, for a probe of the spend. Three arms under one
  spending cap. One search then the answer, on the answering model and on the agent's model: hybrid,
  one result per paragraph, its first six of a top 20 in the prompt of **answers**. The agent: the agent's model holding
  Ananke's `KnowledgeSearchTool` over the same search, searching again with what it read, at most six searches, told to
  use only the question and what its searches return. A question is flagged when a search names a word that stands for
  a name (it starts with a capital letter or holds a digit, other than a word a sentence starts with, such as *Who*)
  that is in neither the question nor a paragraph returned before it, or when the answer's words, in order, are in no
  returned paragraph (*Insufficient Information* aside). Each row holds the answer, each search with its query, the
  paragraphs it returned and the names it brought in, the supporting paragraphs retrieved, the flags, and the
  question's tokens, cost and seconds. Each arm's predictions are written twice for `evaluate_v1.0.py`: as answered,
  and with a flagged question's answer left empty, so the script counts it wrong. With `--retry-failed` and a run's own
  options and `--label`, only the questions that run has no answer for are asked, its answers kept and the spends
  added up. OpenRouter refuses calls (402, `in_flight_budget_exhausted`) once the output it reserves for calls in
  flight passes what the account's credits allow, so have credits well above the run's cost before asking the 300.
- **supporting** (no search): each of the 300 asked twice, under one spending cap, with only its supporting
  paragraphs in the context, each under its title and in the set's order, in the prompt and on the model of
  **answers**. An answer matches when it shares a word with the expected answer or one of its aliases, by QA's rule on
  words (*Insufficient Information* never matches); a question asked in both runs and matched in neither is not
  answerable from its own paragraphs. The strict rule (the normalized answer equal to one of them) is kept beside it.
  The results file lists each question's two answers and whether each matched by either rule, and the questions not
  answerable by each rule, counted and named, over all, by hop count, and for the spike's 30 failing and 10 passing.
- **entities**: the pooled paragraphs read into entities by the library's `ModelEntityReader`, in windows of whole
  paragraphs of at most the given number of tokens (default 2,000; filled from other titles up to half of it), each
  paragraph's title as its source; kept on an in-memory knowledge graph through `EntityIndex`, whose alias pass then
  merges names of one thing. A probe of 5 windows prices the run first; above the cap, or when no probe window can be
  read, no further call is made. Each paragraph's entities are cached per model and window size in
  `.data/cache/musique-entities-max<tokens>-<model>.jsonl`, and the alias pass's replies beside it in `…-aliases.jsonl`,
  so a second run makes no call. The results give the calls and spend, entities kept and dropped by the quote check,
  the share of `musique-tags.json`'s names and places (dates apart) found again (a tag found when an entity of its
  paragraph has its text as quote or name, case aside, the tags not found listed), and the alias pass's pairs proposed,
  judged and merged, every merged pair, 30 of them drawn with a fixed seed, and those naming Nanjing or Kosovo.
- **entity-search** (after `entities` at 2,000 tokens, whose caches give the pool's entities and the alias pass with no
  call, `spike`, whose results file gives the followed-links settings, and `supporting`, whose results file names the
  questions not answerable from their own paragraphs): the library's `EntitySearch` on the spike's 40 and the sample's
  other 260, beside hybrid and followed links. Each chunk holds its paragraph's entities. Entity search starts from
  hybrid's top 20, one result per paragraph, and follows 3 steps of 2 passages. Its ranking at a cut-off k is hybrid's
  first k - k/3 results, then the first k/3 passages followed (the six: 4 + 2; 20: 14 + 6). A probe of 5 questions
  prices the run first; above the cap, or when a probe question fails, no further call is made. The model's replies
  (the question read into entities, each pick) are cached in `.data/cache/musique-entity-search-<model>.jsonl`, so a
  second run reads the same ranks with no call. The results give, for the 40 (30 failing, 10 passing) and the 260
  (failing and passing by hybrid's top 20), each arm's questions with every supporting paragraph at 5, 6, 10 and 20,
  the answerable ones apart, recall there, and model calls, cost and seconds per question; and for each question its
  entities, each step's entities offered, the one picked and the passages added, its six and its 20, and each arm's
  supporting ranks. It takes no `--label`: `entity-answers` reads its results by name.
- **entity-answers** (after `entity-search`): the 40 answered over hybrid's first six and entity search's six, as
  **spike-answers** asks them. Besides each arm's predictions and the 40's lines of the set, the same files with only
  the questions answerable from their own paragraphs (`…-answerable.jsonl`), so the script scores them apart.
- **entity-spike** (after `entity-search`, whose caches it reads): entity search on the 62 questions of
  `musique-entity-spike-selection.jsonl` alone, each with its group, in five runs: the library's steps, each
  pick's schema listing the names offered (the library's lists none, so the cache answers only picks recorded with
  them listed, and any other is a call), then three switches together and each alone: entities by name, names of one key merged
  by code (case, accents, punctuation, a leading *the*, a date's order) with no alias pass; a step that may answer that
  nothing more is needed; a picked entity's passages ranked by the question with the passage it was followed from. A
  probe of 5 questions spread over the groups prices every run first; a run projected above what is left of the cap
  is not run. Each run is scored at no model cost in two layouts, each beside hybrid at its length: the passages
  followed in place of as many of hybrid's last, in 20, and after hybrid's 20. The results give, per group, the
  questions complete in each, steps, entities followed, passages followed and supporting among them, calls made and
  spend per question, and how many of the 17 lost stay lost.
- **notes** (`notes [maxCost] probe|compare|pool cold|sticky`): the spike's 40 over their own paragraphs only (730),
  noted as rows by a reader: one fact per row, its who with a type, what the passage states about it and the other
  entities it names, when and where as worded (a standard form only when the passage settles it, and what a relative
  one is relative to), the paragraph, the quote and keys. The paragraphs, in title order, are cut into pieces of at
  most 800 tokens, read in sessions of consecutive pieces a round at a time; each piece is shown the known whos whose
  keys appear in it, and a sticky session also the pieces it read before (up to 6,000 tokens). At the end of reading
  one name written two ways is merged by code, whos noted as possibly the same or kept apart under one name are
  settled by the model a group at a time, and rows nothing can find are marked. Search reads the question, then picks
  a row per hop from the rows its keys find, until it answers or stops. `probe` reads 30 paragraphs of 5 questions and
  searches them, with the cost projected; `compare` reads the same 120 paragraphs cold and sticky; `pool` reads all 730
  as chosen, ends the reading, searches the 40 and runs hybrid on the same paragraphs (with answers over its six).
  Every reply is cached with its cost in `.data/cache/musique-notes-<model>.jsonl`; the cache's total is the spend so
  far, and no call is made past $1.35 of it. The rows go to `.data/notes-<stage>-rows.tsv`. A row is found by its
  fields only: the reader's own keys are kept from its reply and left out of the lookup, so these stages, run again,
  ask the reader otherwise than the cached reading did.
- **notes export** (`notes export <folder>`, no model call and no key): the pool's sticky reading, end of reading and
  search replayed from the cache with the reader's own keys in the lookup, as they were asked (a request the cache
  does not hold fails the run), each who's look-ups counted as the pieces are read: every piece whose lookup, by the
  rows' fields alone, finds a known who is one look-up of it, by its name when its name is in the piece, from the
  titles of the paragraphs it is found in. The results say what leaving the reader's keys out changes for the
  reading's and the search's look-ups. Then the notepad and the 40 go to the folder as plain `field: value` text:
  `questions.txt` (each question, its answers, its hops with the paragraph and article file each needs, its
  paragraphs), `articles/<title>.txt` (each paragraph's text, then its rows) and `whos.txt` (each who, its names, its
  look-ups, and per title its share of the title's rows); the folder is read back (`NotesText.Read`, with no dataset
  file and no cache) and written again to `.data/notes-text-read-back`, and the results say whether both are the
  same.
- **notes bench** (`notes bench <folder> [maxCost] [probe]`, after **notes export**): the notepad and the 40 loaded
  from that folder alone, and five searches over them, each a question in and at most 20 paragraphs out with the rows
  that led to each: A, hybrid over the paragraphs; B, hybrid over the rows (who, what, when, where); C, a walk from the
  whos the question names along the rows to the whos they touch, no model in the loop; D, a chain the model leads,
  picking a row a hop from a lookup by words and by meaning; E, hybrid's paragraphs with those the notes bridge to put
  after its first ones. B to E run with relevance off and on (a row weighs more when its who is central to its article
  and appears in few). Each is scored the same way: the questions with every supporting paragraph in its 6 and its 20,
  the share of them found, answer F1 and exact over its 6 by the prompt of **answers**, its calls and cost a question,
  and for a question not complete the first hop whose paragraph is missing. `probe` runs 5 of the 40 and projects the
  spend. Replies are cached in `.data/cache/musique-notes-bench-<model>.jsonl`, the notes runs' cache read too and
  never written; the bench's cache total is its spend, and no call is made past $1.35 of it. The results go to
  `.data/results-musique-notes-bench[-probe].json`, each question's trace to `.data/notes-bench[-probe]/<search>/`.
- **notes linked** (`notes linked probe|pool <folder> [maxCost]`): the paragraphs read again as **notes** reads them,
  sticky, with each name a row's what names returned as a who: a known who by its id (the whos shown with the piece,
  as before) or a new one, joined as a row's who is (a who made earlier in the piece with that name and type, or one
  not shown); a who made for a name has no rows of its own and is shown to later pieces by its names. The reader gives
  no keys of its own. The end of reading as for **notes**, with a who made for a name also settled with the whos of
  its name of any type. Then the notepad (each row's names with the who id of each, `names who`) and the tree go to the
  folder: `tree.txt`, a block a who with its own rows and the rows naming it by paragraph (`about`, `named in`), each
  row followed by the whos it names (`to`). The folder is read back and written again, and the results say whether
  both are the same, how each name was linked and how many names lead to a who with rows of its own. `probe` reads the
  probe's 30 paragraphs and projects the pool; `pool` reads the 730. Replies are cached in
  `.data/cache/musique-notes-linked-<model>.jsonl`; its spend and **notes tree**'s together stop at $1.35.
- **notes tree** (`notes tree <folder> [maxCost] [probe]`, after **notes linked**): **notes bench** run with D2 and D on
  the linked folder. D2 browses the tree with no lookup of rows: it enters at the whos the question names, whole (a
  name or other name; else the whos of rows with that exact date or place, else of that type), and each step shows
  the model one who's tree two levels deep (its own rows and the rows naming it by paragraph, at most 30 each, then up
  to 15 whos those rows name with 5 of their own rows and 3 naming them); the model picks the rows that answer the
  hops in view and says which who to open next, or names to enter at again. Results and traces as for **notes
  bench**, under `notes-tree`, with how many links between hops (one a hop after the first) the notes join by id and
  by name; replies cached in `.data/cache/musique-notes-tree-<model>.jsonl`, the notes runs' and the search bench's
  caches read and never written.
- **notes links** (`notes links <folder>...`, no model call): for each notes folder, the names its kept rows give, how
  many name a who with rows of its own by name and, with ids, by id, and the links between hops the rows join.
- **notes row-tree** (`notes row-tree <folder>`, after **notes export**, no model call): the kept rows of the folder as
  a tree, built by code (`RowTree`): each row to its who, its paragraph and title, and each name, place and anchor it
  gives to the who holding rows one of whose names it is, whole (a place on several whos to the one typed a place); a
  text on no who or on several is kept and marked, and a text written as a name is a place of its own (`TreeName`),
  listing every row giving it and its candidates, none picked. Written as `row-tree.txt` beside the notes (a block a
  who, its rows by paragraph, each row's `to` lines: field, text, who; then a block a name), read back from it alone
  and written again, the same. Then MuSiQue's hops of the folder's questions walked over the tree read back, hop b
  linked to each hop a its question names as `#a`: the links joined by how the who or name in common is reached, and
  each link not joined with its two paragraphs' rows and the reason; beside them, the pairs of hops the bench walks
  and how they differ from those links; results in
  `.data/results-musique-notes-row-tree[-<label>].json`. A row's name the reader gave a who by id (a linked reading)
  links to that who, which is in the tree with or without rows of its own.
- **notes mentions** (`notes mentions probe|ten <folder> <before folder> [maxCost]`): the paragraphs of ten questions
  (`MusiqueNotes.MentionQuestions`; `probe`: the first's alone) read sticky in two sessions with every thing a row
  mentions, in its what, where or when, a who of its own with a short note, the known whos it may be and its other
  names, and a when or where worded with a named event or place given that as its anchor; a name the reader gives no
  known id is a new who (none joins a who not shown by its name). The end of reading is one call an article: its whos,
  its rows with their quotes and the may-be pairs in view, the model answers same, different or related with how, and
  code merges what it calls the same and keeps a relation as a row; then the prune. The notes are written as text to
  `<folder>`, and **notes row-tree**'s walk of the questions' links is given beside the same walk over the notes text in
  `<before folder>`, per question; replies cached in `cache/musique-notes-mentions-…jsonl`, at most $0.50 in all;
  results in `.data/results-musique-notes-mentions-<stage>[-<label>].json`.
- **notes entries** (`notes entries probe|ten|forty-probe|forty <folder> <before folder> [maxCost]`): the same
  paragraphs read sticky in two sessions (`forty`: the 40 questions' 730 in eight, eight calls at once in the
  per-article step too; `forty-probe`: `MusiqueNotes.ProbePool`'s 30 of them, in two, with no notes written), shown no
  known who: every name a row writes (its who, each thing its what names, its place, the thing a
  when or where is worded with) is an entry of the reply, with what it is in its article, its paragraph and quote,
  and a row gives them by the reply's ids; an entry is of one piece and one article. The end of reading is the
  model's, in two steps: per article, its entries and rows in one call, the groups it returns made one; then every
  entry left, over all articles (id, name, type, what it is, every article it holds), listed by name then article, in
  one call (split by size alone, in the list's order, past `MusiqueNotes.AllTokens`), the groups made one, asked again
  over the entries left until a pass merges nothing, at most `MusiqueNotes.AllPasses` (five) passes. No name is compared by code and nothing is
  pruned. The notes are written as text to `<folder>` and the row tree is built by entry ids alone (no link by text, no
  name node) and walked beside `<before folder>`; each entry's articles and rows after clustering are counted and
  listed. Replies cached in `cache/musique-notes-entries-…jsonl` (one file per model), at most $1.00 in all (the 40:
  `cache/musique-notes-entries-forty-…jsonl`, at most $2.50); results in `.data/results-musique-notes-entries-<stage>[-<label>].json`, with the links joined over all
  questions and over the ten for the 40.

The results go to `.data/results-musique-<part>[-postgres][-<label>].json`; retrieval writes each question's
supporting ranks to `…-queries.json`. In Postgres the table is `musique_chunks`, made again on each run.

## FRAMES

[FRAMES](https://huggingface.co/datasets/google/frames-benchmark) (Apache 2.0) is 824 questions written by people,
each over 2 to 15 full Wikipedia articles. `frames-sample.tsv` lists the 50 run here with the rule and seed that drew
them: of the questions naming neither tabular nor numerical reasoning, 40 difficult (4 or more articles) and 10 simple
(2 articles, one reasoning type). `fetch.py frames` fetches the questions file at a pinned revision and each article
once, at its last revision before 2024-09-19 (the day FRAMES was published), through Wikipedia's API as that
revision's HTML, kept as plain text with its section headings (references, navigation boxes, images and the sections
of links and sources left out; a table's row on one line, its cells joined by ` | `). Wikipedia's text is CC BY-SA: it
stays in `.data/`. Each article's file starts with its `title`, `link`, `revision` and `date`; `questions.txt` gives
each question's group, answer, reasoning types and article files. `frames-sample.tsv` holds each article's revision and
the SHA-256 of its text: a fetch again takes the same revisions and lists in its `manifest.json` any text that differs,
since an old revision is rendered with today's templates. Nothing is read from the web at run time, and an article not
on disk fails the run.

```bash
python3 -I fetch.py frames .data/frames      # 204 articles, a second apart (about an hour); needs .data/bge-small-en-v1.5 too
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames baseline 1.00
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames probe 0.80
```

- **baseline**: every article of the 50 in one index, its title on its chunks, as MultiHop-RAG's articles are indexed.
  Hybrid's top 10 and 20 (one result per article) are scored per group by the gold articles found and the questions
  with all of them there. Then each question is answered three ways: with no text (what the model knows of
  Wikipedia), over hybrid's first 10 articles (up to three passages of each joined) in the prompt of **QA**, and over
  its gold articles whole. An answer matches when the expected answer, normalized as the strict rule normalizes, is in
  it as whole words; no model judges, and every miss is listed with its question, expected and given answer. Before a
  call, the answers not yet cached are estimated at four characters a token; above what is left of the cap, no call
  is made.
- **probe**: the five articles nearest the set's median length, cut into paragraphs (a heading with the paragraph
  after it) and read into the notepad as **notes entries** reads MuSiQue's (sticky, in two sessions, then the
  per-article step), priced per character and projected over every article of the set; the step over all is not run.

Replies are cached with their cost in `.data/cache/musique-frames-<model>.jsonl`; the cache's total is the spend of
both, and no call is made past $2.00 of it. Results go to `.data/results-frames-<baseline|probe>.json`.

```bash
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames notes probe .data/frames/notes-probe 0.20
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames notes twelve .data/frames/notes 4.40
```

- **notes**: the notepad on full articles. `twelve` reads the 45 articles of twelve questions (nine hybrid answered
  wrong, three simple ones it answered right; `Frames.NotesQuestions`) in eight sessions, `probe` the two of question
  49 in two, as **notes entries** reads MuSiQue (pieces of about 800 tokens, sticky, no known entry shown). The end of
  reading is the model's: per article, then every entry listed by name then article, in up to three passes, split by
  size only when it does not fit one call. The notes are written to the folder as text: `questions.txt` (each question
  with its articles and the facts its answer needs, written by hand in `frames-facts.txt`), `articles/` (each
  paragraph, a line of text each, then its rows), `whos.txt` (the entries) and `row-tree.txt` (the tree by entry ids).
  The results list the paragraphs with no row, the merges drawn for reading by hand, each entry as read, how often
  each entry is named, and per question the pairs of its articles joined through a shared entry id. No search and no
  answer is run. Replies are cached in `.data/cache/musique-frames-notes-<model>.jsonl` (the baseline's are served
  too); no call is made past $4.50 of it. Results go to `.data/results-frames-notes-<probe|twelve>.json`.

- **structure**: the notes of `twelve` as a structure held in memory, built by code from the reading as read
  (replayed from the notes cache, with no call and no merge): a name node per name as written (an entry's name and
  each other name, case ignored and nothing else changed), the things under it (each entry its own thing until
  settled), and the bits (rows), each hanging from every node it touches: its who, each thing it names, its place,
  its anchors and its dates, a tree by year, month and day. Settling asks `claude-haiku-5-5` one name at a time:
  the things of one name inside an article first, then across articles, each with its types, what it is, article,
  quote, years and the neighbours it shares with another candidate; the model says which are one thing and, for
  those kept apart, why in one line, kept as a bit of each. A name is asked again only when its things or the
  neighbours they share changed. Beside each verdict, what code alone would say of each pair (of a type, sharing a
  neighbour, no date conflict) is recorded and never applied. The walks of `frames-walks.txt`, written by hand from
  each question's facts, are checked step by step on the structure as read, with the notes stage's merges and after
  settling. `probe` settles question 49's two articles alone. The structure is written to the folder as text
  (`names.txt`, `things.txt`, `bits.txt`, `when.txt`, `verdicts.txt`). Replies are cached in
  `.data/cache/musique-frames-structure-<model>.jsonl`; no call is made past $1.50 of it. Results go to
  `.data/results-frames-structure-<probe|twelve>.json`.

```bash
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames structure probe .data/frames/structure-probe 0.10
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames structure twelve .data/frames/structure 1.40
```

- **search**: that structure searched, a fixed loop. It is rebuilt with no call: the reading replayed from the notes
  cache, then each thing of `structure/things.txt` made one of its entries and its reasons kept as bits. The model
  reads the question into rows like the notes' rows (who, what, the things it names, when, where), each blank a side
  of a row with its type and whether one or several are expected. Code enters each name the question writes as
  written, case ignored; several things under it, or none and the names holding all its words, are a small question
  with their cards. It picks the row whose blank has the most known sides (on a tie, the known thing with the fewest
  facts) and shows that thing's view: its card (names, types, articles, what it is, years, the things kept apart under
  its names and why), then its facts narrowed only by the row's date, its place or a second known thing, a line per
  neighbour and per fact naming no other thing, ordered by neighbours another known thing reaches, the wanted type,
  the look-up count and how often a thing is named. Over 200 lines a view is an index by type, a type by decade, and
  the model opens a group or a neighbour. The model fills the blank (things, each followed as a branch where a later
  row needs it, or a value), opens, or says it is not here; a fill whose things are no ids of the view is asked once
  more, told so, and a second such fill is read as not here. Then code tries the things kept apart under the same name,
  the view without its date, place or second thing, and the row's other known things. One last call answers from the
  facts used, each with its quote and paragraph. When the rows hold a row with no blank of its own or a name that
  enters nothing (before any view), or a row no branch filled (after the loop), the question is read once more with
  its rows and what failed, and searched again from the new rows; once, whatever fails on the second reading. A
  thing's look-up count goes up when it is entered or chosen and is kept across the questions. `probe` searches questions 41 and 25, `twelve` the twelve; each question's record
  (rows, entries, every view shown, every reply, the facts used) is written to the folder as `q<n>.txt`, with
  `look-ups.txt`. Replies are cached in `.data/cache/musique-frames-search-<model>.jsonl`; no call is made past $1.50
  of it. Results go to `.data/results-frames-search-<probe|twelve>.json`.

```bash
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames search probe .data/frames/search-probe 0.20
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames search twelve .data/frames/search 1.40
```

- **fresh**: ten questions outside the twelve, picked by `FramesFresh.Pick` (a seeded shuffle per group, 8 difficult
  and 2 simple), in one run: their articles read as `notes` reads (eight sessions, no end of reading), the reading built
  into the structure and settled as `structure` settles, then each question searched as `search` searches. `probe`
  reads and settles three of their articles, those nearest their median length, and projects the run's price. The
  notes, the structure and each question's record go to the folder's `notes/`, `structure/` and `search/`. Replies are
  cached in `.data/cache/musique-frames-fresh-<model>.jsonl`; no call is made past $5.00 of it. Results go to
  `.data/results-frames-fresh-<probe|run>.json`.

```bash
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames fresh probe .data/frames/fresh-probe 0.30
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- frames .data/frames fresh run .data/frames/fresh 4.80
```

## The delay of a new schema

`schema-delay` times Claude's reply to a request of entity search the first time and repeated, and counts the replies
that name no entity offered, checked as entity search checks them. The requests are the ones entity
search makes at its first step on MuSiQue's questions (hybrid's top 20, their recorded tags as entities). It needs
`musique-tags.json`, which `musique .data/musique tags` writes. Each question is asked with no schema, with the
schema, twice more, with no schema again, and once more after every question, one call at a time and no call retried. `opened` is when the response's headers arrive, before the model thinks or writes; `first_text` is the first
text of the reply, after any thinking. Entity search's schema is the same for every question, and Anthropic
keeps a compiled schema for 24 hours, so at most a run's first question waits for it to be compiled. The last argument
is how many questions to skip.

```bash
# schema-delay <dir> [maxCost] [questions] [skip]
ANTHROPIC_API_KEY=… KNOWLEDGE_PROVIDER=anthropic KNOWLEDGE_MODEL=claude-haiku-5-5 \
  dotnet run -c Release --no-build -- schema-delay .data/musique 0.30 20 0 --label run1
```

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
