"""Offline wrapper around ghcr.io/potterluo/gpt-zero adding rule-based responses.

The stock gpt-zero image emits deterministic filler prose for benchmarking.
This launcher reuses gpt-zero's FastAPI app (/health, /v1/models, /metrics, auth)
and intercepts POST /v1/chat/completions when a rule in GPTZERO_MOCK_RESPONSES
matches, returning fixed or lightly templated JSON content (or falling back to
the built-in gpt-zero engine when no rule matches).
"""

from __future__ import annotations

import hmac
import json
import os
import sys
import time
import uuid
from pathlib import Path
from typing import Any

import uvicorn
from fastapi import Request
from fastapi.responses import JSONResponse, StreamingResponse

from gptzero import __version__
from gptzero.app import create_app
from gptzero.config import load_config


def _load_rules(path_str: str, inline_json: str) -> tuple[list[dict[str, Any]], dict[str, Any] | None]:
    data = None
    if inline_json:
        try:
            data = json.loads(inline_json)
        except (TypeError, ValueError) as exc:
            print(f"[gptzero_mock] invalid inline rules JSON: {exc}", file=sys.stderr)
            data = None
    elif path_str:
        path = Path(path_str)
        if path.is_file():
            try:
                data = json.loads(path.read_text(encoding="utf-8"))
            except (TypeError, ValueError) as exc:
                print(f"[gptzero_mock] invalid rules file JSON: {exc}", file=sys.stderr)
                data = None
        else:
            print(f"[gptzero_mock] responses file not found: {path}", file=sys.stderr)
    if data is None:
        return [], None
    rules = data.get("rules") or []
    default_rule = data.get("default")
    return rules, default_rule


def _extract_prompt_and_vars(messages: list[dict[str, Any]], model: str) -> tuple[str, dict[str, str]]:
    chunks: list[str] = []
    last_user_text = ""

    for msg in messages:
        content = msg.get("content")
        text = ""
        if isinstance(content, str):
            text = content
        elif isinstance(content, list):
            parts = [
                p.get("text", "")
                for p in content
                if isinstance(p, dict) and isinstance(p.get("text"), str)
            ]
            text = "\n".join(parts)
        chunks.append(text)
        if msg.get("role") == "user":
            last_user_text = text

    variables: dict[str, str] = {
        "model": model,
        "campaign_id": "0",
        "campaign_name": "",
        "target_query": "",
        "source_code": "",
    }
    if last_user_text:
        try:
            payload = json.loads(last_user_text)
        except (TypeError, ValueError):
            payload = None
        if isinstance(payload, dict):
            campaign = payload.get("campaign") or {}
            target = payload.get("target") or {}
            source = payload.get("source") or {}
            if isinstance(campaign, dict):
                if campaign.get("id") is not None:
                    variables["campaign_id"] = str(campaign.get("id"))
                variables["campaign_name"] = str(campaign.get("name") or "")
            if isinstance(target, dict):
                variables["target_query"] = str(target.get("fuzzyQuery") or "")
            if isinstance(source, dict):
                variables["source_code"] = str(
                    source.get("sourceProviderCode") or source.get("code") or ""
                )

    return "\n".join(chunks), variables


def _render_value(value: Any, variables: dict[str, str]) -> Any:
    if isinstance(value, str):
        rendered = value
        for key, val in variables.items():
            rendered = rendered.replace("{{" + key + "}}", val)
        return rendered
    if isinstance(value, list):
        return [_render_value(item, variables) for item in value]
    if isinstance(value, dict):
        return {k: _render_value(v, variables) for k, v in value.items()}
    return value


def _match_rule(
    rules: list[dict[str, Any]],
    default_rule: dict[str, Any] | None,
    model: str,
    prompt_text: str,
) -> dict[str, Any] | None:
    model_lower = model.lower()
    for rule in rules:
        expected_model = rule.get("model")
        if expected_model and str(expected_model).lower() != model_lower:
            continue
        substrings = rule.get("contains") or []
        if all(str(sub) in prompt_text for sub in substrings):
            return rule
    return default_rule


def _check_api_key(request: Request, required_key: str) -> bool:
    if not required_key:
        return True
    auth = request.headers.get("authorization", "")
    supplied = ""
    if auth.lower().startswith("bearer "):
        supplied = auth[7:].strip()
    if not supplied:
        supplied = request.headers.get("x-api-key", "").strip()
    return hmac.compare_digest(supplied, required_key)


def _content_from_rule(rule: dict[str, Any], variables: dict[str, str]) -> str:
    if "content" in rule:
        rendered = _render_value(rule["content"], variables)
        return rendered if isinstance(rendered, str) else json.dumps(rendered)
    if "response" in rule:
        rendered = _render_value(rule["response"], variables)
        return json.dumps(rendered)
    return ""


def build_app():
    cfg = load_config()
    app = create_app(cfg)
    responses_path = os.environ.get("GPTZERO_MOCK_RESPONSES", "")
    inline_json = os.environ.get("GPTZERO_MOCK_RULES_JSON", "")
    rules, default_rule = _load_rules(responses_path, inline_json)
    app.state.mock_rules = rules
    app.state.mock_default_rule = default_rule
    print(
        f"[gptzero_mock] loaded {len(rules)} rule(s) "
        f"(default={'yes' if default_rule else 'no'}) from '{responses_path or 'inline'}'",
        flush=True,
    )

    @app.middleware("http")
    async def mock_chat_completions(request: Request, call_next):
        if request.method != "POST" or request.url.path != "/v1/chat/completions":
            return await call_next(request)

        if not _check_api_key(request, cfg.require_api_key):
            return JSONResponse(
                status_code=401,
                content={"error": {"message": "Invalid API key", "type": "authentication_error"}},
            )

        body_bytes = await request.body()
        try:
            payload = json.loads(body_bytes)
        except Exception:
            return await call_next(request)

        messages = payload.get("messages") or []
        model = str(payload.get("model") or cfg.served_model_name or (cfg.models[0] if cfg.models else "mock"))
        prompt_text, variables = _extract_prompt_and_vars(messages, model)
        rule = _match_rule(app.state.mock_rules, app.state.mock_default_rule, model, prompt_text)
        if rule is None:
            return JSONResponse(
                status_code=400,
                content={"error": {"message": "No mock rule matched request.", "type": "mock_error"}},
            )

        content = _content_from_rule(rule, variables)
        tokenizer = app.state.gptzero.tokenizer
        prompt_tokens = tokenizer.messages_tokens(messages)
        completion_tokens = tokenizer.count(content)
        cid = f"chatcmpl-{uuid.uuid4().hex[:24]}"
        created = int(time.time())
        response_model = cfg.served_model_name or model

        if not payload.get("stream"):
            return JSONResponse(
                {
                    "id": cid,
                    "object": "chat.completion",
                    "created": created,
                    "model": response_model,
                    "system_fingerprint": f"gptzero-{__version__}-mock",
                    "choices": [
                        {
                            "index": 0,
                            "message": {"role": "assistant", "content": content},
                            "finish_reason": "stop",
                        }
                    ],
                    "usage": {
                        "prompt_tokens": prompt_tokens,
                        "completion_tokens": completion_tokens,
                        "total_tokens": prompt_tokens + completion_tokens,
                    },
                }
            )

        async def sse_stream():
            chunk = {
                "id": cid,
                "object": "chat.completion.chunk",
                "created": created,
                "model": response_model,
                "choices": [
                    {
                        "index": 0,
                        "delta": {"role": "assistant", "content": content},
                        "finish_reason": "stop",
                    }
                ],
            }
            yield f"data: {json.dumps(chunk)}\n\n"
            yield "data: [DONE]\n\n"

        return StreamingResponse(sse_stream(), media_type="text/event-stream")

    @app.post("/mock/rules")
    async def replace_mock_rules(request: Request):
        """Replace the active mock rules at runtime (test scenarios)."""
        if not _check_api_key(request, cfg.require_api_key):
            return JSONResponse(
                status_code=401,
                content={"error": {"message": "Invalid API key", "type": "authentication_error"}},
            )
        try:
            data = json.loads(await request.body())
        except (TypeError, ValueError):
            data = None
        if not isinstance(data, dict) or not isinstance(data.get("rules"), list):
            return JSONResponse(
                status_code=400,
                content={"error": {"message": "Expected a JSON object with a 'rules' array.", "type": "mock_error"}},
            )
        app.state.mock_rules = data["rules"]
        app.state.mock_default_rule = data.get("default")
        return {"loaded": len(app.state.mock_rules), "default": app.state.mock_default_rule is not None}

    return cfg, app


def main() -> int:
    cfg, app = build_app()
    uvicorn.run(app, host=cfg.host, port=cfg.port, log_level="info", access_log=False)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
