"""Select safe response diagnostics without logging content-bearing objects."""

from __future__ import annotations

_ERROR_CODES = frozenset({
    "server_error",
    "rate_limit_exceeded",
    "invalid_prompt",
    "data_residency_mismatch",
    "bio_policy",
    "misalignment_policy_violation",
    "vector_store_timeout",
    "invalid_image",
    "invalid_image_format",
    "invalid_base64_image",
    "invalid_image_url",
    "image_too_large",
    "image_too_small",
    "image_parse_error",
    "image_content_policy_violation",
    "invalid_image_mode",
    "image_file_too_large",
    "unsupported_image_media_type",
    "empty_image_file",
    "failed_to_download_image",
    "image_file_not_found",
    "content_filter",
    "content_safety_error",
    "session_not_ready",
})
_INCOMPLETE_REASONS = frozenset({
    "max_output_tokens",
    "max_messages",
    "content_filter",
    "steered",
    "reasoning_deadline_exceeded",
})
_TOKEN_FIELDS = ("input_tokens", "output_tokens", "total_tokens")
_TOKEN_DETAIL_FIELDS = (
    ("input_tokens_details", ("cached_tokens", "cache_write_tokens")),
    ("output_tokens_details", ("reasoning_tokens",)),
)
_UNKNOWN = "unknown"


def safe_error_code(error: object | None) -> str | None:
    if error is None:
        return None
    code = getattr(error, "code", None)
    return code if type(code) is str and code in _ERROR_CODES else _UNKNOWN


def safe_incomplete_reason(details: object | None) -> str | None:
    if details is None:
        return None
    reason = getattr(details, "reason", None)
    return reason if type(reason) is str and reason in _INCOMPLETE_REASONS else _UNKNOWN


def _token_counts(value: object, names: tuple[str, ...]) -> dict[str, int]:
    counts = {}
    for name in names:
        count = getattr(value, name, None)
        if type(count) is int and count >= 0:
            counts[name] = count
    return counts


def safe_token_usage(usage: object | None) -> dict[str, int | dict[str, int]] | None:
    if usage is None:
        return None
    counts: dict[str, int | dict[str, int]] = dict(_token_counts(usage, _TOKEN_FIELDS))
    for name, fields in _TOKEN_DETAIL_FIELDS:
        details = _token_counts(getattr(usage, name, None), fields)
        if details:
            counts[name] = details
    return counts


def safe_http_status(error: object) -> int | None:
    status = getattr(error, "status_code", None)
    return status if type(status) is int and 100 <= status <= 599 else None
