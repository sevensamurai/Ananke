"""Cognee on MultiHop-RAG, to compare with Ananke's knowledge layer on the same questions.

    multihop.py build STAMP DATA [--docs N]   add the corpus (each article with its title, source and date, as the
                                              Ananke harness puts them on chunks) and cognify it with the LLM extractor
    multihop.py ask STAMP DATA [--per-type N] [--held-out | --tuned] [--search-type T] [--top-k K] [--no-own]
                                              the same sample as the Ananke harness (every n-th query of each type), two
                                              ways: Cognee's context in the dataset's prompt with the same model, and
                                              Cognee answering itself with the dataset's instructions as its system
                                              prompt (--no-own: only the first); --held-out samples only queries outside
                                              the 50 per type Ananke's search settings were tuned on, --tuned only
                                              queries among them (for tuning Cognee on fewer than 50 per type);
                                              --search-type and --top-k are recall's query_type (default: its router)
                                              and top_k (15)
    multihop.py paired COGNEE ANANKE          question by question, Cognee's context in the dataset's prompt against an
                                              Ananke QA run (bench qa's results file): each right where the other is
                                              wrong, by each rule both carry, and McNemar's exact p

DATA is what fetch.py multihop fetched. Cognee's own graph prompt is used. Every model call is metered by
guard.guard(): the command stops once it spends KNOWLEDGE_BUDGET_USD or once replies keep hitting the output ceiling. Results go to .data/STAMP/results/.
"""

import argparse
import asyncio
import json
import os
import re
import sys
import time
import uuid
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
os.environ.setdefault("GRAPH_PROMPT_PATH", "generate_graph_prompt.txt")
import env  # noqa: E402

env.load()
import guard  # noqa: E402

DATASET = "multihop-rag"
NS = uuid.UUID("0f3c6a52-2b1e-4d7a-9c55-7d2f9a1e4b60")
MAX_BYTES = 64 * 1024 * 1024
PARALLEL = 4
PREFIX = ("Below is a question followed by some context from different sources. Please answer the question based on "
          "the context. The answer to the question is a word or entity. If the provided information is insufficient "
          "to answer the question, respond 'Insufficient Information'. Answer directly without explanation.")
QUOTE = re.compile(r'The answer to the question is "(.*?)"')


def read(path: Path):
    if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_BYTES:
        raise SystemExit(f"{path} is missing, a link, or too large")
    return json.loads(path.read_text(encoding="utf-8"))


def save(base: Path, name: str, payload) -> None:
    out = base / "results"
    out.mkdir(parents=True, exist_ok=True)
    (out / f"{name}.json").write_text(json.dumps(payload, indent=2, default=str))
    print(f"→ {out / name}.json")


def to_text(result) -> str:
    entries = result if isinstance(result, list) else [result]
    return "\n".join(str(getattr(e, "text", None) or getattr(e, "search_result", None) or e) for e in entries)


def text_of(article: dict) -> str:
    return f"{article['title']}\nSource: {article['source']}\nPublished: {article['published_at']}\n\n{article['body']}"


async def build(stamp: str, data: Path, docs: int | None) -> None:
    import cognee
    from cognee.tasks.ingestion.data_item import DataItem

    base = env.configure(stamp)
    articles = read(data / "corpus.json")[:docs]
    items = [DataItem(data=text_of(a), label=a["url"], literal_text=True, data_id=uuid.uuid5(NS, a["url"]),
                      external_metadata={"url": a["url"], "source": a["source"], "published_at": a["published_at"]})
             for a in articles]
    t0 = time.time()
    await cognee.add(items, dataset_name=DATASET)
    t1 = time.time()
    await cognee.cognify(datasets=[DATASET], extractor="llm")
    t2 = time.time()
    await guard.settle()
    save(base, "multihop-build", {"docs": len(items), "llm_model": os.getenv("LLM_MODEL"),
                                      "reasoning_effort": os.getenv("KNOWLEDGE_REASONING_EFFORT") or None,
                                      "add_s": round(t1 - t0, 1), "cognify_s": round(t2 - t1, 1), "usage": dict(guard.USAGE)})


TUNED_PER_TYPE = 50  # queries per type in the sample the 2026-11-03 search settings were tuned on


def spread(group: list, take: int) -> list:
    """Every n-th query, so the sample spreads across the file."""
    step = max(1, len(group) // max(1, take))
    return [group[i * step] for i in range(min(take, len(group)))]


def sample(queries: list, per_type: int, held_out: bool = False, tuned: bool = False) -> list:
    """Every n-th query of each type, as the Ananke harness takes them; held out, only among those the tuned sample
    leaves out; tuned, only among those in it."""
    by_type = defaultdict(list)
    for q in queries:
        by_type[q["question_type"]].append(q)
    picked = []
    for kind in sorted(by_type):
        group = by_type[kind]
        if held_out:
            in_tuned = {id(q) for q in spread(group, TUNED_PER_TYPE)}
            group = [q for q in group if id(q) not in in_tuned]
        elif tuned:
            group = spread(group, TUNED_PER_TYPE)
        picked += spread(group, per_type)
    return picked


def extract(text: str) -> str:
    m = QUOTE.search(text)
    return m.group(1) if m else text.strip()


def official(answer: str, gold: str) -> bool:
    return bool(set(answer.lower().split()) & set(gold.lower().split()))


def official_words(answer: str, gold: str) -> bool:
    """The dataset's rule on words: letters and digits only, so punctuation never decides a match ("Yes." is "Yes")."""
    return bool(set(re.findall(r"[^\W_]+", answer.lower())) & set(re.findall(r"[^\W_]+", gold.lower())))


def normal(text: str) -> str:
    return " ".join(w for w in re.findall(r"[^\W_]+", text.lower()) if w not in ("a", "an", "the"))


def strict(answer: str, gold: str) -> bool:
    return normal(answer) == normal(gold)


def facts_in(context: str, query: dict) -> float | None:
    if not query["evidence_list"]:
        return None
    flat = " ".join(context.split()).lower()
    found = sum(1 for e in query["evidence_list"] if " ".join(e["fact"].split()).lower() in flat)
    return round(found / len(query["evidence_list"]), 3)


async def answer_with_context(question: str, context: str) -> str:
    import litellm

    response = await litellm.acompletion(
        model="openrouter/" + env.model(), api_base=env.OPENROUTER, api_key=os.environ["LLM_API_KEY"],
        messages=[{"role": "user", "content": f"{PREFIX}\n\nQuestion: {question}\n\nContext:\n\n{context}"}])
    return response.choices[0].message.content or ""


async def ask(stamp: str, data: Path, per_type: int, held_out: bool, tuned: bool, search_type: str | None, top_k: int,
              own_too: bool) -> None:
    import cognee
    from cognee import SearchType

    base = env.configure(stamp)
    picked = sample(read(data / "MultiHopRAG.json"), per_type, held_out, tuned)
    gate = asyncio.Semaphore(PARALLEL)
    how = {"datasets": [DATASET], "top_k": top_k, **({"query_type": SearchType[search_type]} if search_type else {})}

    async def one(q: dict) -> dict:
        async with gate:
            row = {"type": q["question_type"], "query": q["query"], "gold": q["answer"]}
            try:
                context = to_text(await cognee.recall(q["query"], only_context=True, **how))
                with_prompt = extract(await answer_with_context(q["query"], context))
                own = extract(to_text(await cognee.recall(q["query"], system_prompt=PREFIX, **how))) if own_too else None
            except Exception as e:  # noqa: BLE001 - one failed question is recorded, not retried
                return row | {"error": f"{type(e).__name__}: {str(e)[:200]}"}
            return row | {"answer_with_prompt": with_prompt,
                          "official_with_prompt": official(with_prompt, q["answer"]),
                          "official_words_with_prompt": official_words(with_prompt, q["answer"]),
                          "strict_with_prompt": strict(with_prompt, q["answer"]),
                          **({"answer_own": own[:300], "official_own": official(own, q["answer"]),
                              "official_words_own": official_words(own, q["answer"]), "strict_own": strict(own, q["answer"])}
                             if own_too else {}),
                          "facts_in_context": facts_in(context, q), "context_chars": len(context)}

    rows = await asyncio.gather(*(one(q) for q in picked))
    await guard.settle()
    answered = [r for r in rows if "error" not in r]

    def scores(group: list) -> dict:
        n = len(group) or 1
        return {"answered": len(group),
                **{f"{rule}_{side}": round(sum(r[f"{rule}_{side}"] for r in group) / n, 4)
                   for side in ("with_prompt", "own")[:2 if own_too else 1]
                   for rule in ("official", "official_words", "strict")}}

    result = scores(answered) | {
        "llm_model": os.getenv("LLM_MODEL"), "reasoning_effort": os.getenv("KNOWLEDGE_REASONING_EFFORT") or None,
        "held_out": held_out, "tuned": tuned, "search_type": search_type or "router", "top_k": top_k,
        "asked": len(rows), "failed": len(rows) - len(answered),
        "by_type": {t: scores([r for r in answered if r["type"] == t]) for t in sorted({r["type"] for r in answered})},
        "facts_in_context": round(sum(r["facts_in_context"] for r in answered if r["facts_in_context"] is not None)
                                  / max(1, sum(1 for r in answered if r["facts_in_context"] is not None)), 4),
        "usage": dict(guard.USAGE), "rows": rows}
    name = f"multihop-ask-{per_type}{'-heldout' if held_out else '-tuned' if tuned else ''}{f'-{search_type}' if search_type else ''}-top{top_k}"
    save(base, name, result)
    print(json.dumps({k: v for k, v in result.items() if k != "rows"}, indent=2))


def paired(cognee_file: Path, ananke_file: Path) -> None:
    """Both runs' answers to the same questions, by each rule both carry (the dataset's, the same on words, strict):
    right in both, each right where the other is wrong, and McNemar's exact p (two-sided binomial on the discordant
    pairs)."""
    from math import comb

    cognee_run, ananke_run = read(cognee_file), read(ananke_file)["qa"]
    cognee_rows = {r["query"]: r for r in cognee_run["rows"] if "official_with_prompt" in r}
    ananke_rows = {r["query"]: r for r in ananke_run["rows"] if "official" in r}
    # A question one side failed (or never asked) is left out; more left out than both sides failed is another sample.
    both = cognee_rows.keys() & ananke_rows.keys()
    unanswered = cognee_run["failed"] + ananke_run["failed"] + ananke_run.get("not_asked", 0)
    if not both or len(cognee_rows.keys() ^ ananke_rows.keys()) > unanswered:
        raise SystemExit(f"not the same questions: {len(cognee_rows.keys() ^ ananke_rows.keys())} answered in only one of"
                         f" the two, {unanswered} failed or not asked")
    out = {"questions": len(both), "left_out": len(cognee_rows.keys() ^ ananke_rows.keys())}
    for rule in ("official", "official_words", "strict"):
        if any(rule + "_with_prompt" not in cognee_rows[q] or rule not in ananke_rows[q] for q in both):
            continue
        cognee = {q: cognee_rows[q][rule + "_with_prompt"] for q in both}
        ananke = {q: ananke_rows[q][rule] for q in both}
        only_ananke = sum(1 for q in ananke if ananke[q] and not cognee[q])
        only_cognee = sum(1 for q in ananke if cognee[q] and not ananke[q])
        n, k = only_ananke + only_cognee, min(only_ananke, only_cognee)
        p = min(1.0, 2 * sum(comb(n, i) for i in range(k + 1)) / 2 ** n) if n else 1.0
        out[rule] = {"both_right": sum(1 for q in ananke if ananke[q] and cognee[q]),
                     "ananke_right": sum(ananke.values()), "cognee_right": sum(cognee.values()),
                     "only_ananke_right": only_ananke, "only_cognee_right": only_cognee, "mcnemar_exact_p": round(p, 4)}
    print(json.dumps(out, indent=2))


def main() -> None:
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("build"); s.add_argument("stamp"); s.add_argument("data", type=Path); s.add_argument("--docs", type=int)
    s = sub.add_parser("ask"); s.add_argument("stamp"); s.add_argument("data", type=Path); s.add_argument("--per-type", type=int, default=50)
    which = s.add_mutually_exclusive_group(); which.add_argument("--held-out", action="store_true"); which.add_argument("--tuned", action="store_true")
    s.add_argument("--search-type"); s.add_argument("--top-k", type=int, default=15)
    s.add_argument("--no-own", action="store_true")
    s = sub.add_parser("paired"); s.add_argument("cognee", type=Path); s.add_argument("ananke", type=Path)
    a = p.parse_args()
    if a.cmd == "paired":
        return paired(a.cognee.resolve(), a.ananke.resolve())
    if not env.has_llm():
        raise SystemExit(f"needs the OpenRouter key in {env.KEY}")
    guard.guard()
    if a.cmd == "build":
        asyncio.run(build(a.stamp, a.data.resolve(), a.docs))
    else:
        asyncio.run(ask(a.stamp, a.data.resolve(), a.per_type, a.held_out, a.tuned, a.search_type, a.top_k, not a.no_own))


if __name__ == "__main__":
    main()
