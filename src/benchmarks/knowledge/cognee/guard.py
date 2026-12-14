"""Guards on every model call Cognee or the script makes: the command stops once it spends KNOWLEDGE_BUDGET_USD, or
once replies keep running into the model's output ceiling (a model that degenerates writes until it hits it)."""

import json
import os
import urllib.request
from collections import Counter

import env

USAGE = {"calls": 0, "prompt_tokens": 0, "completion_tokens": 0, "reasoning_tokens": 0, "cost": 0.0, "capped": 0,
         "providers": Counter()}
BUDGET = float(os.getenv("KNOWLEDGE_BUDGET_USD", "0.5"))
MAX_CAPPED = 3


def guard() -> None:
    """Prices from OpenRouter, the model marked as taking a JSON schema (litellm's table lists OpenAI's models without
    OpenRouter's prefix, so Cognee would otherwise fall back to prompted JSON), and the budget and ceiling checks on
    every reply. Cognee's own retries and timeouts, and OpenRouter's own routing, are left as they are. A reply's cost
    is what OpenRouter reports for it; the list price only when it reports none. A reasoning effort is sent only when
    KNOWLEDGE_REASONING_EFFORT names one."""
    import litellm
    from litellm.integrations.custom_logger import CustomLogger

    with urllib.request.urlopen(f"{env.OPENROUTER}/models", timeout=30) as r:
        catalog = {m["id"]: m["pricing"] for m in json.load(r)["data"]}
    model = env.model()
    if model not in catalog:
        raise SystemExit(f"{model} is not on OpenRouter")
    p_in, p_out = float(catalog[model]["prompt"]), float(catalog[model]["completion"])
    litellm.register_model({"openrouter/" + model: {
        "litellm_provider": "openrouter", "mode": "chat", "supports_response_schema": True}})

    effort = os.getenv("KNOWLEDGE_REASONING_EFFORT")
    if effort:
        complete = litellm.acompletion

        async def acompletion(*args, **kwargs):
            kwargs.setdefault("extra_body", {}).setdefault("reasoning", {"effort": effort})
            return await complete(*args, **kwargs)

        litellm.acompletion = acompletion

    def count(kwargs, response):
        usage = getattr(response, "usage", None)
        if usage is None:
            return
        prompt, completion = (getattr(usage, "prompt_tokens", 0) or 0), (getattr(usage, "completion_tokens", 0) or 0)
        details = getattr(usage, "completion_tokens_details", None)
        USAGE["calls"] += 1
        USAGE["prompt_tokens"] += prompt
        USAGE["completion_tokens"] += completion
        USAGE["reasoning_tokens"] += getattr(details, "reasoning_tokens", 0) or 0
        USAGE["providers"][getattr(response, "provider", None) or "unknown"] += 1
        reported = getattr(usage, "cost", None)
        USAGE["cost"] += reported if isinstance(reported, (int, float)) else prompt * p_in + completion * p_out
        if any(getattr(c, "finish_reason", None) == "length" for c in getattr(response, "choices", [])):
            USAGE["capped"] += 1
        if USAGE["calls"] % 100 == 0:
            # A long build's spend so far, since its results are written only once it finishes.
            print(f"spent: {USAGE}", flush=True)
        if USAGE["cost"] > BUDGET or USAGE["capped"] > MAX_CAPPED:
            print(f"GUARD STOP: {USAGE}", flush=True)
            os._exit(3)

    class Meter(CustomLogger):
        async def async_log_success_event(self, kwargs, response_obj, start_time, end_time):
            count(kwargs, response_obj)

        def log_success_event(self, kwargs, response_obj, start_time, end_time):
            count(kwargs, response_obj)

    litellm.callbacks = [*litellm.callbacks, Meter()]


async def settle() -> None:
    """Waits for litellm's queued success callbacks, so USAGE counts every call made so far: litellm runs them on its
    logging worker after a call returns, so the last calls are otherwise missing from what is saved."""
    from litellm.litellm_core_utils.logging_worker import GLOBAL_LOGGING_WORKER

    await GLOBAL_LOGGING_WORKER.flush()
