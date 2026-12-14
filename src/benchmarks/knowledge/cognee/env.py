"""Settings loaded before cognee is imported: local stores under .data/, no telemetry, no access control, no session
memory, no automatic improve, local embeddings (bge-small-en-v1.5, the model the Ananke harness embeds with), and
the model through OpenRouter with the key in OPENROUTER_API_KEY (never printed). A variable already set wins, except
cognee's LLM key, provider, endpoint and model, which always name OpenRouter's KNOWLEDGE_MODEL with that key, so no
other key in the environment is ever sent to OpenRouter."""

import os
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DATA = ROOT / ".data"
OPENROUTER = "https://openrouter.ai/api/v1"
KEY = "OPENROUTER_API_KEY"

DEFAULTS = {
    "TELEMETRY_DISABLED": "1",
    # litellm otherwise loads the first .env above its package: other tools' keys, and AWS ones that turn cognee's
    # ingestion to S3.
    "LITELLM_MODE": "PRODUCTION",
    "ENABLE_BACKEND_ACCESS_CONTROL": "false",
    "CACHING": "false",
    "IMPROVE_AUTO_ENABLED": "false",
    "COGNEE_LOGS_DIR": str(DATA / "logs"),
    "LOG_LEVEL": "WARNING",
    "EMBEDDING_PROVIDER": "fastembed",
    "EMBEDDING_MODEL": "BAAI/bge-small-en-v1.5",
    "EMBEDDING_DIMENSIONS": "384",
    # Off Cognee's default (unset: unlimited). With no output limit sent, OpenRouter reserves each in-flight call's full
    # possible output against the account's credits, so unbounded extraction can exhaust them and get a 402.
    "LLM_MAX_CONCURRENT_REQUESTS": "32",
}


def load() -> None:
    """The key and the model for cognee's LLM settings, then the defaults."""
    if os.getenv(KEY):
        os.environ["LLM_API_KEY"] = os.environ[KEY]
        os.environ["LLM_PROVIDER"] = "custom"
        os.environ["LLM_ENDPOINT"] = OPENROUTER
        os.environ["LLM_MODEL"] = "openrouter/" + model()
    else:
        os.environ.pop("LLM_API_KEY", None)
    for key, value in DEFAULTS.items():
        os.environ.setdefault(key, value)


def model() -> str:
    """The one model that builds Cognee's graph and answers: KNOWLEDGE_MODEL, an OpenRouter model id."""
    return os.getenv("KNOWLEDGE_MODEL", "openai/gpt-6-luna")


def has_llm() -> bool:
    return bool(os.getenv("LLM_API_KEY"))


def configure(stamp: str) -> Path:
    """Point cognee's stores at .data/<stamp>, so each run starts from its own store."""
    import cognee

    base = DATA / stamp
    cognee.config.system_root_directory(str(base / "system"))
    cognee.config.data_root_directory(str(base / "data"))
    return base
