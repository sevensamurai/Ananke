"""Fetch a benchmark's data, or the embedding model, at a pinned Hugging Face revision into an empty directory.

Nothing fetched is executed here; MuSiQue's evaluation script is run by hand, once its SHA-256 here has been checked.
Each file has a size cap and a timeout, and a file with a checksum here is refused when what arrives differs.
usage: python3 -I fetch.py multihop <empty directory>        MultiHop-RAG, corpus and queries (ODC-BY licence)
       python3 -I fetch.py model <empty directory>           bge-small-en-v1.5, quantized ONNX (MIT licence)
       python3 -I fetch.py beir-scifact <empty directory>    BEIR SciFact: corpus, queries, test judgements
                                                             (claims CC BY 4.0, abstracts ODC-By 1.0)
       python3 -I fetch.py musique <empty directory>         MuSiQue-Ans and -Full dev sets, and MuSiQue's own
                                                             evaluate_v1.0.py with its metrics (CC BY 4.0)
       python3 -I fetch.py frames <empty directory>          FRAMES (Apache 2.0): its questions file, the 50 questions
                                                             of frames-sample.tsv and their Wikipedia articles as plain
                                                             text (CC BY-SA), questions.txt beside them
       beir-nfcorpus and beir-fiqa are listed with the reason they are left out.
"""
import ast
import csv
import hashlib
import html.parser
import io
import json
import os
import random
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

# Each source is one or more parts, each a Hugging Face repository at a revision and its files (name: SHA-256 or None);
# a part with "base" is fetched from that URL, with {revision} filled in, instead of from Hugging Face.
# The BEIR sets are pinned at the last revision before their conversion to Parquet, which still holds jsonl.gz.
SOURCES = {
    "multihop": {"licence": "odc-by", "parts": [
        {"repo": "datasets/yixuantt/MultiHopRAG", "revision": "71ac0d0bd1f951d2d6b70311f7d2ae404e1ffa82",
         "files": {"corpus.json": None, "MultiHopRAG.json": None}}]},
    "model": {"licence": "mit", "parts": [
        {"repo": "Qdrant/bge-small-en-v1.5-onnx-Q", "revision": "aa8f8b060edb00e03bfdd08813a2949946c8ba55",
         "files": {"model_optimized.onnx": None, "tokenizer.json": None}}]},
    "beir-scifact": {
        "licence": "claims CC BY 4.0, abstracts ODC-By 1.0 (S2ORC)",
        "licence_source": "https://github.com/allenai/scifact/blob/master/LICENSE.md",
        "parts": [
            {"repo": "datasets/BeIR/scifact", "revision": "984eed826375f18d27936c4a32bf0f8491e3f414",
             "files": {"corpus.jsonl.gz": "2f4a2a264485e5b5b95ae9cd5534817447757423991a4767d6da811539c0853e",
                       "queries.jsonl.gz": "c29574b9cb8fdf043df8494f689de15f4604ac4b585eb34bda9b6a389aa6c4d3"}},
            {"repo": "datasets/BeIR/scifact-qrels", "revision": "2938d17dc3b09882fdb8c12bbbe2e2dc0e75a029",
             "files": {"test.tsv": "0864bb985e0ca2367ba217977e72004d549054b2b06666ed9d4825ac7c21284c"}}]},
    # The dev files are byte for byte those of the authors' musique_v1.0.zip (their README's Google Drive link), which
    # is too large to fetch here; this Hugging Face copy serves them alone at a fixed revision. The evaluation script
    # and its metrics come from the authors' repository, at the commit whose LICENSE is CC BY 4.0.
    "musique": {
        "licence": "CC BY 4.0",
        "licence_source": "https://github.com/StonyBrookNLP/musique/blob/922ac98f19a201998dbdae6d7f2887a5258dbdeb/LICENSE",
        "parts": [
            {"repo": "datasets/bdsaglam/musique", "revision": "22873a405dd809893b22ada0b499299fb612d2df",
             "files": {"musique_ans_v1.0_dev.jsonl": "15fa63794d18a94ce12411aca6e2327e65b6e83b0b1490efab3f1962e48abf3b",
                       "musique_full_v1.0_dev.jsonl": "8cab31d56a3a1c4ef491b205a8dab3f1ac9c66e472098c6cf1de4e20294f7a4a"}},
            {"repo": "github.com/StonyBrookNLP/musique", "revision": "922ac98f19a201998dbdae6d7f2887a5258dbdeb",
             "base": "https://raw.githubusercontent.com/StonyBrookNLP/musique/{revision}",
             "files": {"LICENSE": "cce5d01fa4a83b794271bd2c28cffdf99afd43c803e6ddefddae39b591ea7448",
                       "evaluate_v1.0.py": "f5fe66ae61dbea5172cba9d428d9924a5811f3457edc945fc1d81369c30e74b7",
                       "metrics/__init__.py": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                       "metrics/answer.py": "10368f619b4d5ef5d83748c05a96c0afd332a14ab5c010740c98d58dfaefe974",
                       "metrics/metric.py": "c858d1bfda2f0b005065e87a402cd2f82154eb7eed5916845ae130759cc3a299",
                       "metrics/support.py": "ac16c0daf458a6a4d6db97682c2340fe5b5936a947bf32c04dc3bf16406077c6",
                       "metrics/group.py": "b7bff5d19b426a353e50ad07db125fdb6fdd2660a229e1b11752b63e4ebd9087",
                       "metrics/group_answer_sufficiency.py": "6fd72646055b736cfae474eba58f7d4823ee8f539c0746bb87dd5c8208d7abcc",
                       "metrics/group_support_sufficiency.py": "ab6f9aa92243190b891d28a1787781029bd808616e347cbf325526bffcc10820"}}]},
    "beir-nfcorpus": {
        "licence": "free to use for academic purposes; other uses of its NutritionFacts.org data need its author's consent",
        "licence_source": "https://www.cl.uni-heidelberg.de/statnlpgroup/nfcorpus/",
        "left_out": "its terms allow academic use only, and a framework's published benchmark is not academic use",
        "parts": [
            {"repo": "datasets/BeIR/nfcorpus", "revision": "e28763e68d85db0fa71652ba3c4afabf8c5b3bb7",
             "files": {"corpus.jsonl.gz": "ae4d6ab2ab88d880e7e180776c956a09c19c43a703457742cd850d2422035802",
                       "queries.jsonl.gz": "baba3504a2736b0e32265962f04acc4fecfaf9649e0ea08e49ff441246f75364"}},
            {"repo": "datasets/BeIR/nfcorpus-qrels", "revision": "a451b3b26d3ae1358f259c1a3a4dd61fcea35a65",
             "files": {"test.tsv": "f8fba6ef3d4dd9c3a242a8ba4ae38276fc3622fce7dcbae764766d564542fd2a"}}]},
    "beir-fiqa": {
        "licence": "training and test data available only for non-commercial use",
        "licence_source": "https://sites.google.com/view/fiqa/",
        "left_out": "its data is for non-commercial use only, and a framework maintained by a company is not clearly that",
        "parts": [
            {"repo": "datasets/BeIR/fiqa", "revision": "e31855201132ea2a257d7df77c828d7c02427521",
             "files": {"corpus.jsonl.gz": "6d2c7e27aeb8c646791178e3e5591a373813642f38d9c992c0a4f6cbf4092f72",
                       "queries.jsonl.gz": "a683bbedd2fd3b1fcb1a44fbd706daf9aff27291cd99e7a086b3cf7624785acb"}},
            {"repo": "datasets/BeIR/fiqa-qrels", "revision": "252958f2d646e22cab6d0c72dd3f0d5de6d0655a",
             "files": {"test.tsv": "6adc2a640dcdd22bb8b3858f89107adef2a7c3db20a63550dfa7a0f71e379e44"}}]},
}
MAX_BYTES = 128 * 1024 * 1024
TIMEOUT = 60


def fetch(url, target, sha256):
    digest = hashlib.sha256()
    with urllib.request.urlopen(url, timeout=TIMEOUT) as response, open(target, "wb") as out:
        total = 0
        while chunk := response.read(1 << 20):
            total += len(chunk)
            if total > MAX_BYTES:
                raise RuntimeError(f"{url} is over {MAX_BYTES} bytes")
            digest.update(chunk)
            out.write(chunk)
    if sha256 is not None and digest.hexdigest() != sha256:
        os.remove(target)
        raise RuntimeError(f"{url}: SHA-256 {digest.hexdigest()}, expected {sha256}")
    return total


def main():
    if len(sys.argv) == 3 and sys.argv[1] == "frames":
        return frames(sys.argv[2])
    if len(sys.argv) != 3 or sys.argv[1] not in SOURCES:
        raise SystemExit(__doc__)
    source = SOURCES[sys.argv[1]]
    if "left_out" in source:
        raise SystemExit(f"{sys.argv[1]} is left out: {source['left_out']} (licence: {source['licence']}, "
                         f"read from {source['licence_source']})")
    directory = os.path.abspath(sys.argv[2])
    os.makedirs(directory, exist_ok=True)
    if os.listdir(directory):
        raise SystemExit(f"{directory} is not empty")
    sizes = {}
    try:
        for part in source["parts"]:
            base = part.get("base", "https://huggingface.co/{repo}/resolve/{revision}").format(**part)
            for name, sha256 in part["files"].items():
                sizes[name] = None
                os.makedirs(os.path.dirname(os.path.join(directory, name)), exist_ok=True)
                sizes[name] = fetch(f"{base}/{name}", os.path.join(directory, name), sha256)
    except BaseException:
        # The directory is left empty again, so the same command can be run once more.
        for name in sizes:
            if os.path.exists(os.path.join(directory, name)):
                os.remove(os.path.join(directory, name))
        for folder in {os.path.dirname(name) for name in sizes if os.path.dirname(name)}:
            if os.path.isdir(os.path.join(directory, folder)):
                os.rmdir(os.path.join(directory, folder))
        raise
    manifest = {key: value for key, value in source.items() if key != "parts"}
    manifest["parts"] = [{"source": p["repo"], "revision": p["revision"], "sha256": p["files"]} for p in source["parts"]]
    manifest["bytes"] = sizes
    with open(os.path.join(directory, "manifest.json"), "w", encoding="utf-8") as out:
        json.dump(manifest, out, indent=2)
    print(json.dumps(sizes))


# FRAMES: Google's questions, each written by people over 2 to 15 Wikipedia articles. The questions file is pinned at a
# revision with its SHA-256; the 50 questions are drawn from it by FRAMES_RULE with FRAMES_SEED, and each article is
# taken at its last revision before FRAMES_AS_OF (the day the questions were published), read by Wikipedia's API as
# that revision's HTML and kept as plain text with its section headings. frames-sample.tsv, beside this script, lists
# the draw with each article's revision and the SHA-256 of its text; once it is there, the same revisions are fetched
# and a text that differs is reported, since an old revision is rendered with today's templates.
FRAMES = {"repo": "datasets/google/frames-benchmark", "revision": "01448f9500f3a1d19d442c74b5c0f18b63bc7abc",
          "file": "test.tsv", "sha256": "5a793c82a5fd400ffbed7cc1ccd25f5d2214246d8bf6d63a6c8eb82e4b73e92e",
          "licence": "Apache 2.0 (questions); Wikipedia's text CC BY-SA 4.0, kept in .data only"}
FRAMES_SEED = 329
FRAMES_AS_OF = "2024-09-19T00:00:00Z"
FRAMES_DIFFICULT = 40
FRAMES_SIMPLE = 10
FRAMES_RULE = ("questions naming neither Tabular nor Numerical reasoning; difficult: 4 or more articles, "
               f"{FRAMES_DIFFICULT} drawn; simple: 2 articles and one reasoning type, {FRAMES_SIMPLE} drawn; "
               f"random.Random({FRAMES_SEED}).sample over each group in row order, the difficult first; "
               "each group listed in row order")
FRAMES_SAMPLE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "frames-sample.tsv")
FRAMES_COLUMNS = ["group", "row", "link", "title", "revision", "timestamp", "sha256"]
WIKIPEDIA_API = "https://en.wikipedia.org/w/api.php"
# A generic client name: no name, address or other personal detail goes in a request.
USER_AGENT = "ananke-knowledge-bench/1.0 (benchmark data fetch)"


def frames_draw(rows):
    """The rule: FRAMES_DIFFICULT and FRAMES_SIMPLE questions drawn with FRAMES_SEED, as (group, row) in each group's row order."""
    kept = [r for r in rows if "Tabular" not in r["reasoning_types"] and "Numerical" not in r["reasoning_types"]]
    difficult = [r for r in kept if len(r["links"]) >= 4]
    simple = [r for r in kept if len(r["links"]) == 2 and "|" not in r["reasoning_types"]]
    rng = random.Random(FRAMES_SEED)
    drawn = [("difficult", r) for r in sorted(rng.sample(difficult, FRAMES_DIFFICULT), key=lambda r: r["row"])]
    drawn += [("simple", r) for r in sorted(rng.sample(simple, FRAMES_SIMPLE), key=lambda r: r["row"])]
    return drawn


def frames_rows(text):
    """The questions file's rows: row number, prompt, answer, reasoning types and links, whitespace made single spaces."""
    rows = []
    for line in csv.DictReader(io.StringIO(text), delimiter="\t"):
        links = ast.literal_eval(line["wiki_links"])
        rows.append({"row": int(line[""]), "prompt": " ".join(line["Prompt"].split()), "answer": " ".join(line["Answer"].split()),
                     "reasoning_types": " ".join(line["reasoning_types"].split()), "links": [str(link) for link in links]})
    return rows


def wikipedia_title(link):
    """The article a FRAMES link names: its /wiki/ path, or the title or search of an index.php address."""
    parts = urllib.parse.urlsplit(link if "://" in link else "https://" + link)
    if parts.hostname not in ("en.wikipedia.org", "en.m.wikipedia.org"):
        raise RuntimeError(f"{link} is not an English Wikipedia address")
    query = urllib.parse.parse_qs(parts.query)
    if parts.path.startswith("/wiki/"):
        title = urllib.parse.unquote(parts.path[len("/wiki/"):])
    elif "title" in query and not query["title"][0].startswith("Special:"):
        title = query["title"][0]
    elif "search" in query:
        title = query["search"][0]
    else:
        raise RuntimeError(f"{link} names no article")
    return " ".join(title.replace("_", " ").split())


def article_file(title):
    """An article's file name under articles/: its title, a character no file name should hold replaced by _."""
    return re.sub(r"[^\w .,()'&+!-]", "_", title).strip(". ") + ".txt"


def api(params):
    """One call to Wikipedia's API, its JSON, a second apart; tried up to six times, waiting as a 429 asks (else 10 s,
    doubling), and refused past MAX_BYTES."""
    url = WIKIPEDIA_API + "?" + urllib.parse.urlencode({**params, "format": "json", "formatversion": "2"})
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    for attempt in range(6):
        try:
            time.sleep(1)
            with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
                body = response.read(MAX_BYTES + 1)
            if len(body) > MAX_BYTES:
                raise RuntimeError(f"{url} is over {MAX_BYTES} bytes")
            reply = json.loads(body)
            if "error" in reply:
                raise RuntimeError(f"{url}: {reply['error'].get('info', reply['error'])}")
            return reply
        except (OSError, json.JSONDecodeError) as e:
            if attempt == 5:
                raise
            after = e.headers.get("Retry-After") if isinstance(e, urllib.error.HTTPError) else None
            time.sleep(int(after) if after and after.isdigit() else 10 * 2 ** attempt)


def revision_as_of(title):
    """The article's title after redirects, and its last revision before FRAMES_AS_OF: (title, revision, timestamp)."""
    reply = api({"action": "query", "redirects": "1", "titles": title, "prop": "revisions", "rvprop": "ids|timestamp",
                 "rvlimit": "1", "rvdir": "older", "rvstart": FRAMES_AS_OF})
    page = reply["query"]["pages"][0]
    if page.get("missing") or not page.get("revisions"):
        raise RuntimeError(f"{title}: no revision before {FRAMES_AS_OF}")
    return page["title"], page["revisions"][0]["revid"], page["revisions"][0]["timestamp"]


class PlainText(html.parser.HTMLParser):
    """A revision's HTML as plain text: headings as == Heading == lines, a list item as "- ", a table row's cells
    joined by " | "; references, edit links, navigation boxes, images and notices left out."""

    SKIP_TAGS = {"style", "script", "figure", "noscript"}
    SKIP_CLASSES = {"reference", "mw-editsection", "navbox", "navbox-styles", "reflist", "references", "mw-references-wrap",
                    "metadata", "ambox", "noprint", "hatnote", "shortdescription", "thumb", "mw-empty-elt", "sistersitebox",
                    "portalbox", "side-box", "sidebar", "printfooter", "catlinks", "mw-cite-backlink", "toc",
                    "mwe-math-mathml-inline", "mwe-math-mathml-display", "mw-ref"}
    VOID = {"br", "img", "hr", "meta", "link", "input", "wbr", "area", "base", "col", "source", "track", "embed"}
    BLOCKS = {"p", "div", "ul", "ol", "dl", "dd", "dt", "table", "caption", "blockquote", "pre", "tr"}
    HEADINGS = {"h2": 2, "h3": 3, "h4": 4, "h5": 5, "h6": 6}

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.stack = []
        self.sections = [[1, "", []]]
        self.heading = None
        self.cells = 0

    def skipping(self):
        return bool(self.stack) and self.stack[-1][1]

    def emit(self, text):
        (self.heading if self.heading is not None else self.sections[-1][2]).append(text)

    def handle_starttag(self, tag, attrs):
        if tag in self.VOID:
            if tag == "br" and not self.skipping():
                self.emit(self.break_(tag))
            return
        classes = set((dict(attrs).get("class") or "").split())
        skip = self.skipping() or tag in self.SKIP_TAGS or bool(classes & self.SKIP_CLASSES)
        self.stack.append((tag, skip))
        if skip:
            return
        if tag in self.HEADINGS:
            self.heading = []
        elif tag == "tr":
            self.emit("\n")
            self.cells = 0
        elif tag in self.BLOCKS or tag == "li":
            self.emit(self.break_(tag))
        elif tag in ("td", "th"):
            if self.cells:
                self.emit(" | ")
            self.cells += 1

    def handle_endtag(self, tag):
        if not any(open_tag == tag for open_tag, _ in self.stack):
            return
        while self.stack:
            open_tag, skip = self.stack.pop()
            if open_tag == tag:
                break
        if skip:
            return
        if tag in self.HEADINGS and self.heading is not None:
            self.sections.append([self.HEADINGS[tag], " ".join("".join(self.heading).split()), []])
            self.heading = None
        elif tag in self.BLOCKS:
            self.emit("\n" if tag == "tr" else self.break_(tag))

    def break_(self, tag):
        """A block's break: a new line, or a space inside a table's cell, so that a row stays one line."""
        if any(open_tag in ("td", "th") for open_tag, _ in self.stack):
            return " - " if tag == "li" else " "
        return "\n- " if tag == "li" else "\n"

    def handle_data(self, data):
        # A line break in the HTML's text is a space: lines come from the tags.
        if not self.skipping():
            self.emit(data.replace("\n", " "))


# Sections of links and sources, with the sections under them, left out of an article's text.
DROPPED_SECTIONS = {"references", "notes", "external links", "further reading", "see also", "citations", "sources",
                    "footnotes", "notes and references", "references and notes", "bibliography and references"}


def plain_text(page_html):
    """An article's HTML as plain text, the sections of DROPPED_SECTIONS left out."""
    parser = PlainText()
    parser.feed(page_html)
    parser.close()
    out, dropping = [], None
    for level, heading, parts in parser.sections:
        if dropping is not None and level > dropping:
            continue
        dropping = level if heading.lower() in DROPPED_SECTIONS else None
        if dropping is not None:
            continue
        if heading:
            out.append(f"\n{'=' * level} {heading} {'=' * level}\n")
        out.append("".join(parts))
    lines = [" ".join(line.replace("\u200b", "").split()) for line in "".join(out).split("\n")]
    text = "\n".join(lines)
    return re.sub(r"\n{3,}", "\n\n", text).strip() + "\n"


def article_text(title, revision, timestamp, body):
    """An article's file: its title, link, revision and date, a blank line, then its text."""
    link = "https://en.wikipedia.org/wiki/" + urllib.parse.quote(title.replace(" ", "_"))
    return f"title: {title}\nlink: {link}\nrevision: {revision}\ndate: {timestamp}\n\n{body}"


def questions_text(drawn, files):
    """questions.txt: each question with its group, FRAMES row, prompt, answer, reasoning types and article files."""
    blocks = []
    for n, (group, row) in enumerate(drawn, 1):
        lines = [f"question: {n}", f"group: {group}", f"row: {row['row']}", f"prompt: {row['prompt']}",
                 f"answer: {row['answer']}", f"reasoning types: {row['reasoning_types']}"]
        lines += [f"article: {name}" for name in dict.fromkeys(files[(row['row'], link)] for link in row["links"])]
        blocks.append("\n".join(lines))
    return "\n\n".join(blocks) + "\n"


def read_sample(path):
    """frames-sample.tsv: (group, row, link) -> its line, the comment lines aside."""
    with open(path, encoding="utf-8") as f:
        lines = [line for line in f if not line.startswith("#")]
    return {(r["group"], int(r["row"]), r["link"]): r for r in csv.DictReader(lines, delimiter="\t")}


def frames(target):
    directory = os.path.abspath(target)
    os.makedirs(directory, exist_ok=True)
    if os.listdir(directory):
        raise SystemExit(f"{directory} is not empty")
    tsv = os.path.join(directory, FRAMES["file"])
    fetch(f"https://huggingface.co/{FRAMES['repo']}/resolve/{FRAMES['revision']}/{FRAMES['file']}", tsv, FRAMES["sha256"])
    with open(tsv, encoding="utf-8") as f:
        drawn = frames_draw(frames_rows(f.read()))
    committed = read_sample(FRAMES_SAMPLE) if os.path.exists(FRAMES_SAMPLE) else None
    wanted = {(group, row["row"], link) for group, row in drawn for link in row["links"]}
    if committed is not None and set(committed) != wanted:
        raise SystemExit(f"{FRAMES_SAMPLE} does not list the questions and links the rule draws")
    os.makedirs(os.path.join(directory, "articles"))
    files, lines, fetched, differing = {}, [], {}, []
    for group, row in drawn:
        for link in row["links"]:
            if committed is not None:
                line = committed[(group, row["row"], link)]
                key = int(line["revision"])
            else:
                title, revision, timestamp = revision_as_of(wikipedia_title(link))
                key = revision
            if key not in fetched:
                if committed is not None:
                    title, revision, timestamp = line["title"], int(line["revision"]), line["timestamp"]
                page = api({"action": "parse", "oldid": str(revision), "prop": "text", "disableeditsection": "1",
                            "disablelimitreport": "1", "disabletoc": "1"})
                text = article_text(title, revision, timestamp, plain_text(page["parse"]["text"]))
                name = article_file(title)
                if any(other[0] == name for other in fetched.values()):
                    raise RuntimeError(f"two articles would be written as {name}")
                with open(os.path.join(directory, "articles", name), "w", encoding="utf-8") as out:
                    out.write(text)
                sha256 = hashlib.sha256(text.encode("utf-8")).hexdigest()
                fetched[key] = (name, title, revision, timestamp, sha256)
                print(f"{len(fetched)}: {title} ({revision}, {len(text):,} characters)", flush=True)
            name, title, revision, timestamp, sha256 = fetched[key]
            files[(row["row"], link)] = name
            if committed is not None and committed[(group, row["row"], link)]["sha256"] != sha256:
                differing.append(name)
            lines.append({"group": group, "row": row["row"], "link": link, "title": title, "revision": revision,
                          "timestamp": timestamp, "sha256": sha256})
    with open(os.path.join(directory, "questions.txt"), "w", encoding="utf-8") as out:
        out.write(questions_text(drawn, files))
    sample = os.path.join(directory, "frames-sample.tsv")
    with open(sample, "w", encoding="utf-8", newline="") as out:
        out.write(f"# FRAMES {FRAMES['repo']} at {FRAMES['revision']}; {FRAMES_RULE}\n")
        out.write(f"# Each article at its last revision before {FRAMES_AS_OF}; sha256 is that of its text file.\n")
        writer = csv.DictWriter(out, FRAMES_COLUMNS, delimiter="\t", lineterminator="\n")
        writer.writeheader()
        writer.writerows(lines)
    manifest = {"source": FRAMES["repo"], "revision": FRAMES["revision"], "licence": FRAMES["licence"], "rule": FRAMES_RULE,
                "as_of": FRAMES_AS_OF, "questions": len(drawn), "articles": len(fetched),
                "texts_differing_from_frames_sample": sorted(set(differing))}
    with open(os.path.join(directory, "manifest.json"), "w", encoding="utf-8") as out:
        json.dump(manifest, out, indent=2)
    if committed is None:
        print(f"No {FRAMES_SAMPLE}: the draw and its revisions are in {sample}, to be committed beside this script")
    elif differing:
        print(f"{len(set(differing))} texts differ from {FRAMES_SAMPLE}'s: listed in manifest.json")
    print(json.dumps({"questions": len(drawn), "articles": len(fetched)}))


if __name__ == "__main__":
    main()
