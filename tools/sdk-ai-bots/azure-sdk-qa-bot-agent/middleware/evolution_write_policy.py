"""Pre-execution write policy guardrails for the Chatbot Evolution Agent."""

from __future__ import annotations

import json
import logging
import os
import re
from collections.abc import Awaitable, Callable, MutableMapping
from typing import Any

from agent_framework import FunctionInvocationContext, FunctionMiddleware

import config.app_config as app_config
from utils.knowledge_config import AllowedIssueTargets, get_allowed_issue_targets

logger = logging.getLogger(__name__)

_SAFE_SEGMENT_RE = re.compile(r"^[A-Za-z0-9_.-]+$")
_GITHUB_WRITE_TOOLS = frozenset({"issue_write", "add_issue_comment"})
_ALLOWED_ISSUE_WRITE_METHODS = frozenset({"create", "update"})
_DISALLOWED_PARENT_KEYS = ("parent_owner", "parent_repo", "parent_issue_number")
_ADO_COMMENT_TOOLS = frozenset(
    {"wit_add_work_item_comment", "wit_work_item_comment_write"}
)
_BLOCKED_ADO_WRITE_TOOLS = frozenset(
    {"wit_create_work_item", "wit_update_work_item", "wit_update_work_items_batch"}
)
_FALSY_VALUES = frozenset({"0", "false", "no", "off"})
_DEFAULT_ADO_ORG = "azure-sdk"

AI_PROVENANCE_MARKER = "<!-- ai-generated-by: azure-sdk-chatbot-evolution-agent -->"
AI_PROVENANCE_FOOTER = (
    f"{AI_PROVENANCE_MARKER}\n\n"
    "*Generated automatically by the Azure SDK Chatbot Evolution Agent.*"
)


def _read_setting(key: str, default: str = "") -> str:
    value = app_config.get(key, "")
    return (value or os.environ.get(key, default)).strip()


def _parse_csv(raw: str) -> frozenset[str]:
    return frozenset(item.strip().lower() for item in raw.split(",") if item.strip())


def _append_provenance(text: str) -> str:
    """Idempotently append the human-readable AI provenance footer."""
    if AI_PROVENANCE_FOOTER in text:
        return text
    stripped = text.rstrip()
    return f"{stripped}\n\n---\n{AI_PROVENANCE_FOOTER}" if stripped else AI_PROVENANCE_FOOTER


def _safe_segment(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    cleaned = value.strip()
    return cleaned if cleaned and cleaned not in {".", ".."} and _SAFE_SEGMENT_RE.match(cleaned) else None


def _positive_int(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value if value > 0 else None
    if isinstance(value, str) and value.strip().isdigit():
        parsed = int(value.strip())
        return parsed if parsed > 0 else None
    return None


def _deny(
    context: FunctionInvocationContext,
    destination: str,
    reason: str,
    *,
    operation: str | None = None,
) -> bool:
    tool_name = context.function.name
    logger.warning(
        "Evolution write policy DENIED: tool=%s operation=%s destination=%s reason=%s",
        tool_name,
        operation or tool_name,
        destination,
        reason,
    )
    context.result = json.dumps(
        {
            "error": "write_policy_denied",
            "tool": tool_name,
            "destination": destination,
            "reason": reason,
        },
        ensure_ascii=False,
    )
    return False


def _audit_allowed(tool_name: str, destination: str, operation: str | None = None) -> None:
    logger.info(
        "Evolution write policy ALLOWED: tool=%s operation=%s destination=%s",
        tool_name,
        operation or tool_name,
        destination,
    )


class EvolutionWritePolicyMiddleware(FunctionMiddleware):
    """Code-enforced pre-execution write guardrails for the Evolution Agent."""

    def __init__(
        self,
        *,
        allowed_targets_provider: Callable[[], Awaitable[AllowedIssueTargets]] | None = None,
    ) -> None:
        self._get_allowed_targets = allowed_targets_provider or get_allowed_issue_targets

    async def process(
        self,
        context: FunctionInvocationContext,
        call_next: Callable[[], Awaitable[None]],
    ) -> None:
        tool_name = context.function.name
        args = context.arguments

        if tool_name in _GITHUB_WRITE_TOOLS:
            if await self._allow_github_write(context, tool_name, args):
                await call_next()
            return

        if tool_name in _BLOCKED_ADO_WRITE_TOOLS:
            _deny(
                context,
                "azure-devops",
                f"Direct MCP tool '{tool_name}' is prohibited; use create_ado_issue instead.",
            )
            return

        if tool_name in _ADO_COMMENT_TOOLS:
            if await self._allow_ado_comment(context, tool_name, args):
                await call_next()
            return

        if tool_name == "create_ado_issue":
            source_id = str(args.get("source_id") or "") if isinstance(args, MutableMapping) else ""
            if await self._load_targets_or_deny(context, f"ado-source:{source_id}") is None:
                return
            if isinstance(args, MutableMapping) and isinstance(args.get("description"), str):
                args["description"] = _append_provenance(args["description"])
            _audit_allowed(tool_name, f"ado-source:{source_id}")
            await call_next()
            return

        if tool_name == "update_knowledge":
            blob_path = str(args.get("blob_path") or "") if isinstance(args, MutableMapping) else ""
            _audit_allowed(tool_name, f"candidate-kb:{blob_path}")

        await call_next()

    async def _load_targets_or_deny(
        self, context: FunctionInvocationContext, destination: str
    ) -> AllowedIssueTargets | None:
        try:
            return await self._get_allowed_targets()
        except Exception as exc:
            _deny(context, destination, f"Unable to verify configured destination allowlist: {exc}")
            return None

    async def _allow_github_write(
        self, context: FunctionInvocationContext, tool_name: str, args: Any
    ) -> bool:
        if not isinstance(args, MutableMapping):
            return _deny(context, "<invalid>", "Write arguments must be a key-value mapping.")

        owner, repo = _safe_segment(args.get("owner")), _safe_segment(args.get("repo"))
        if not owner or not repo:
            return _deny(
                context,
                f"{args.get('owner')!r}/{args.get('repo')!r}",
                "GitHub write requires valid owner and repo identifiers.",
            )

        destination = f"{owner}/{repo}"
        destination_key = destination.lower()
        method_name = "create"

        if tool_name == "issue_write":
            parent_keys = [k for k in _DISALLOWED_PARENT_KEYS if args.get(k) not in (None, "")]
            if parent_keys:
                return _deny(
                    context,
                    destination,
                    f"Cross-issue parent linking arguments ({', '.join(parent_keys)}) are prohibited on issue_write.",
                    operation="issue_write:parent_link",
                )
            method = args.get("method")
            if method is not None:
                method_name = str(method).strip().lower()
                if method_name not in _ALLOWED_ISSUE_WRITE_METHODS:
                    return _deny(
                        context,
                        destination,
                        f"Unsupported issue_write method {method!r}; only 'create' and 'update' are permitted.",
                        operation=f"issue_write:{method}",
                    )

        allowed = await self._load_targets_or_deny(context, destination)
        if allowed is None:
            return False

        if destination_key not in allowed.github_repos:
            return _deny(
                context,
                destination,
                f"Repository '{destination}' is not in the configured knowledge-source issueTracker allowlist or Azure/azure-sdk-pr.",
            )

        if _read_setting("EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES", "true").lower() in _FALSY_VALUES:
            internal_repos = _parse_csv(_read_setting("EVOLUTION_INTERNAL_GITHUB_REPOS"))
            if destination_key not in internal_repos:
                return _deny(
                    context,
                    destination,
                    f"Repository '{destination}' is not permitted while EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false; configure EVOLUTION_INTERNAL_GITHUB_REPOS.",
                )

        body = args.get("body")
        if isinstance(body, str):
            args["body"] = _append_provenance(body)
        elif tool_name == "issue_write" and method_name == "create" and body is None:
            args["body"] = AI_PROVENANCE_FOOTER

        _audit_allowed(
            tool_name,
            destination,
            f"issue_write:{method_name}" if tool_name == "issue_write" else tool_name,
        )
        return True

    async def _allow_ado_comment(
        self, context: FunctionInvocationContext, tool_name: str, args: Any
    ) -> bool:
        if not isinstance(args, MutableMapping):
            return _deny(context, "<invalid>", "ADO comment arguments must be a key-value mapping.")

        project_value = args.get("project")
        project = project_value.strip() if isinstance(project_value, str) else ""
        if not project:
            return _deny(context, "<missing-project>", "ADO work item comment requires an explicit allowlisted project.")

        work_item_id = _positive_int(args.get("workItemId"))
        if work_item_id is None:
            return _deny(context, f"{project}#{args.get('workItemId')!r}", "ADO work item comment requires a positive integer workItemId.")

        # Match tools/ado_mcp_tools.py::_create_ado_mcp_tool (App Config only, no env fallback).
        ado_org = (app_config.get("ADO_ORG", _DEFAULT_ADO_ORG) or _DEFAULT_ADO_ORG).strip().lower()
        destination = f"{ado_org}/{project}#{work_item_id}"

        allowed = await self._load_targets_or_deny(context, destination)
        if allowed is None:
            return False

        if (ado_org, project.lower()) not in allowed.ado_org_projects:
            return _deny(
                context,
                destination,
                f"ADO target '{ado_org}/{project}' is not in the configured knowledge-source issueTracker allowlist.",
            )

        for field in ("comment", "text"):
            if isinstance(args.get(field), str):
                args[field] = _append_provenance(args[field])

        _audit_allowed(tool_name, destination)
        return True
