"""Azure Monitor / App Insights tools for the Azure SDK QA Bot Agent."""

from __future__ import annotations

import json
import logging
import re
from typing import Annotated, Any

from pydantic import BaseModel, Field

from config.app_config import get as cfg
from tools import tool
from utils.azure_monitor import is_valid_trace_id, query_spans_by_trace_id
from utils.content_sanitization import SanitizationPolicy, sanitize_text

logger = logging.getLogger(__name__)

# App Configuration key holding the ARM resource id of the chat agent's
# Application Insights resource (the traces we reconstruct feedback from).
_AGENT_APPINSIGHTS_RESOURCE_ID_KEY = "AGENT_APPLICATIONINSIGHTS_RESOURCE_ID"

# Caps to keep tool output token-bounded.
_MAX_TRACE_SPANS = 80
_MAX_TRACE_FIELD_CHARS = 400

_SENSITIVE_ATTR_KEY_RE = re.compile(
    r"(?:^|[._-])("
    r"authorization|cookie|set-cookie|token|secret|password|passwd|pwd|"
    r"api[_-]?key|x-functions-key|connection[_-]?string|private[_-]?key|"
    r"client[_-]?secret|credential|account[_-]?key|shared[_-]?access[_-]?(?:key|signature)|"
    r"sas|sig"
    r")(?:$|[._-])",
    re.IGNORECASE,
)


def _redact_text(text: str | None) -> str | None:
    if text is None:
        return None
    return sanitize_text(text, policy=SanitizationPolicy.INTERNAL)


def _redact_value(value: Any, *, _depth: int = 0) -> Any:
    if isinstance(value, str):
        if _depth < 2 and value.lstrip().startswith(("{", "[", '"')):
            try:
                parsed = json.loads(value)
            except ValueError:
                parsed = None
            if isinstance(parsed, (dict, list, str)):
                return json.dumps(
                    _redact_value(parsed, _depth=_depth + 1), ensure_ascii=False
                )
        return _redact_text(value)
    if isinstance(value, dict):
        return _redact_attributes(value)
    if isinstance(value, (list, tuple)):
        return [_redact_value(item, _depth=_depth) for item in value]
    return value


def _redact_attributes(attrs: dict[str, Any]) -> dict[str, Any]:
    sanitized: dict[str, Any] = {}
    for key, value in attrs.items():
        if _SENSITIVE_ATTR_KEY_RE.search(str(key)):
            sanitized[key] = "[REDACTED]"
        else:
            sanitized[key] = _redact_value(value)
    return sanitized


def _get_agent_appinsights_resource_id() -> str:
    rid = (cfg(_AGENT_APPINSIGHTS_RESOURCE_ID_KEY, "") or "").strip()
    if not rid:
        raise RuntimeError(
            f"App Configuration key '{_AGENT_APPINSIGHTS_RESOURCE_ID_KEY}' is not set; "
            "cannot query App Insights for chat-agent traces."
        )
    return rid


def _truncate(s: str | None, limit: int) -> str | None:
    if s is None:
        return None
    if len(s) <= limit:
        return s
    return s[:limit] + " …[truncated]"


class TraceCall(BaseModel):
    timestamp: str
    table: str
    name: str
    type: str
    duration_ms: float | None = None
    success: bool | None = None
    result_code: str | None = None
    data: str | None = None
    attributes: dict[str, Any] = Field(default_factory=dict)


class ChatTraceView(BaseModel):
    trace_id: str
    found: bool
    span_count: int
    truncated: bool = False
    error: str | None = None
    calls: list[TraceCall] = Field(default_factory=list)


class MonitorTools:
    """App Insights trace tools"""

    @tool
    async def fetch_chat_trace(
        self,
        *,
        trace_id: Annotated[
            str,
            "The OTel trace id of the chat turn (visible in the Foundry "
            "Tracing tab). Used to look up matching App Insights spans "
            "emitted by the chat agent.",
        ],
    ) -> ChatTraceView:
        """Fetch normalized chat-agent spans for a given ``trace_id``.

        Returns an ordered list of tool calls / requests / log records.
        On App Insights ingestion lag or empty results, ``found=False`` and
        the agent should return a structured ``trace_unavailable`` outcome.
        """
        if not trace_id:
            return ChatTraceView(
                trace_id="",
                found=False,
                span_count=0,
                error="trace_id is empty",
            )
        if not is_valid_trace_id(trace_id):
            logger.warning(
                "fetch_chat_trace rejected invalid trace_id (len=%d)",
                len(trace_id),
            )
            return ChatTraceView(
                trace_id="",
                found=False,
                span_count=0,
                error="invalid_trace_id",
            )
        normalized_trace_id = trace_id.strip().lower()
        try:
            resource_id = _get_agent_appinsights_resource_id()
            spans = await query_spans_by_trace_id(
                normalized_trace_id, resource_id=resource_id
            )
        except Exception as exc:  # defensive — query_spans already handles
            logger.exception("fetch_chat_trace failed for %s", normalized_trace_id)
            return ChatTraceView(
                trace_id=normalized_trace_id,
                found=False,
                span_count=0,
                error=f"query_failed: {exc}",
            )

        if not spans:
            return ChatTraceView(
                trace_id=normalized_trace_id,
                found=False,
                span_count=0,
                error="no_spans_found",
            )

        truncated = len(spans) > _MAX_TRACE_SPANS
        clipped = spans[:_MAX_TRACE_SPANS]
        calls = [
            TraceCall(
                timestamp=s.timestamp,
                table=s.table,
                name=_redact_text(s.name) or "",
                type=s.type,
                duration_ms=s.duration_ms,
                success=s.success,
                result_code=s.result_code,
                data=_truncate(_redact_text(s.data), _MAX_TRACE_FIELD_CHARS),
                attributes=_redact_attributes(s.custom_dimensions),
            )
            for s in clipped
        ]
        return ChatTraceView(
            trace_id=normalized_trace_id,
            found=True,
            span_count=len(spans),
            truncated=truncated,
            calls=calls,
        )


__all__ = ["MonitorTools", "TraceCall", "ChatTraceView"]
