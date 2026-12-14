"""Fetch a benchmark's data, or the embedding model, at a pinned Hugging Face revision into an empty directory.

Nothing fetched is executed here; MuSiQue's evaluation script is run by hand, once its SHA-256 here has been checked.
Each file has a size cap and a timeout, and a file with a checksum here is refused when what arrives differs.
usage: python3 -I fetch.py multihop <empty directory>        MultiHop-RAG, corpus and queries (ODC-BY licence)
       python3 -I fetch.py model <empty directory>           bge-small-en-v1.5, quantized ONNX (MIT licence)
       python3 -I fetch.py beir-scifact <empty directory>    BEIR SciFact: corpus, queries, test judgements
                                                             (claims CC BY 4.0, abstracts ODC-By 1.0)
       python3 -I fetch.py musique <empty directory>         MuSiQue-Ans and -Full dev sets, and MuSiQue's own
                                                             evaluate_v1.0.py with its metrics (CC BY 4.0)
       beir-nfcorpus and beir-fiqa are listed with the reason they are left out.
"""
import hashlib
import json
import os
import sys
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


if __name__ == "__main__":
    main()
