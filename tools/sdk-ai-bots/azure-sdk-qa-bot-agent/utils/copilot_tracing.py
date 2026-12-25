"""Project native Copilot operations onto the current host trace without message content."""

import json
import logging
from pathlib import Path

from opentelemetry import trace

logger = logging.getLogger(__name__)
tracer = trace.get_tracer(__name__)
_ATTRIBUTES = {
    "gen_ai.operation.name",
    "gen_ai.request.model",
    "gen_ai.response.model",
    "gen_ai.provider.name",
    "gen_ai.tool.name",
    "gen_ai.usage.input_tokens",
    "gen_ai.usage.output_tokens",
}


def _nanoseconds(timestamp: list[int]) -> int:
    seconds, nanos = timestamp
    return seconds * 1_000_000_000 + nanos


def export_runtime_spans(path: Path) -> None:
    """Replay timing and allowlisted metadata through the host's configured exporter."""
    if not trace.get_current_span().is_recording():
        return
    try:
        with path.open(encoding="utf-8") as stream:
            records = {}
            for line in stream:
                record = json.loads(line)
                if record.get("type") != "span":
                    continue
                attrs = record["attributes"]
                if attrs.get("gen_ai.operation.name") in ("invoke_agent", "chat", "execute_tool"):
                    records[record["spanId"]] = record

        # Native spans arrive in completion order, with children before their parent.
        contexts = {}
        for record in sorted(records.values(), key=lambda r: (r["startTime"], "parentSpanId" in r)):
            attrs = {k: v for k, v in record["attributes"].items() if k in _ATTRIBUTES}
            operation = attrs["gen_ai.operation.name"]
            label = attrs.get("gen_ai.request.model") if operation == "chat" else attrs.get("gen_ai.tool.name")
            span = tracer.start_span(
                f"{operation} {label or 'copilot'}",
                context=contexts.get(record.get("parentSpanId")),
                kind=trace.SpanKind.CLIENT if operation == "chat" else trace.SpanKind.INTERNAL,
                attributes=attrs,
                start_time=_nanoseconds(record["startTime"]),
            )
            contexts[record["spanId"]] = trace.set_span_in_context(span)
            if record["status"]["code"] == 2:
                span.set_status(trace.StatusCode.ERROR)
            span.end(end_time=_nanoseconds(record["endTime"]))
    except (OSError, ValueError, KeyError, TypeError) as exc:
        logger.warning("Cannot export Copilot runtime spans: %s", type(exc).__name__)
