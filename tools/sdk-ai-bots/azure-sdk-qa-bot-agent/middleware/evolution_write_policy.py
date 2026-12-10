"""Pre-execution write policy guardrails for the Chatbot Evolution Agent.

Enforces destination allowlists, operation constraints, audit logging, and
AI-generated provenance notices in Python *before* any external write tool
executes, preventing indirect prompt injection from redirecting Evolution
Agent writes to unauthorized GitHub repositories or Azure DevOps projects.
"""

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
_DISALLOWED_ISSUE_WRITE_PARENT_KEYS = (
    "parent_owner",
    "parent_repo",
    "parent_issue_number",
)
_ADO_COMMENT_WRITE_TOOLS = frozenset(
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
    if value:
        return value.strip()
    return os.environ.get(key, default).strip()


def _parse_repo_set(raw: str) -> frozenset[str]:
    return frozenset(item.strip().lower() for item in raw.split(",") if item.strip())


def _append_provenance(text: str) -> str:
    """Idempotently append an AI-generated provenance footer to issue/comment text."""
    if AI_PROVENANCE_MARKER in text:
        return text
    stripped = text.rstrip()
    if not stripped:
        return AI_PROVENANCE_FOOTER
    return f"{stripped}\n\n---\n{AI_PROVENANCE_FOOTER}"


def _deny(
    context: FunctionInvocationContext,
    *,
    tool_name: str,
    destination: str,
    operation: str,
    reason: str,
) -> None:
    """Record a structured policy denial and short-circuit tool execution."""
    logger.warning(
        "Evolution write policy DENIED: tool=%s operation=%s destination=%s reason=%s",
        tool_name,
        operation,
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


def _allow_audit(*, tool_name: str, destination: str, operation: str) -> None:
    logger.info(
        "Evolution write policy ALLOWED: tool=%s operation=%s destination=%s",
        tool_name,
        operation,
        destination,
    )


def _validate_safe_segment(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    cleaned = value.strip()
    if not cleaned or cleaned in {".", ".."} or not _SAFE_SEGMENT_RE.match(cleaned):
        return None
    return cleaned


def _parse_positive_int(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value if value > 0 else None
    if isinstance(value, str) and value.strip().isdigit():
        parsed = int(value.strip())
        return parsed if parsed > 0 else None
    return None


class EvolutionWritePolicyMiddleware(FunctionMiddleware):
    """Code-enforced pre-execution write guardrails for the Evolution Agent."""

    def __init__(
        self,
        *,
        allowed_targets_provider: Callable[[], Awaitable[AllowedIssueTargets]]
        | None = None,
    ) -> None:
        self._get_allowed_targets = (
            allowed_targets_provider or get_allowed_issue_targets
        )

    async def process(
        self,
        context: FunctionInvocationContext,
        call_next: Callable[[], Awaitable[None]],
    ) -> None:
        tool_name = context.function.name
        args = context.arguments

        if tool_name in _GITHUB_WRITE_TOOLS:
            if not await self._check_github_write(context, tool_name, args):
                return
            await call_next()
            return

        if tool_name in _BLOCKED_ADO_WRITE_TOOLS:
            _deny(
                context,
                tool_name=tool_name,
                destination="azure-devops",
                operation=tool_name,
                reason=(
                    f"Direct MCP tool '{tool_name}' is prohibited; use the "
                    "source-bound create_ado_issue tool instead."
                ),
            )
            return

        if tool_name in _ADO_COMMENT_WRITE_TOOLS:
            if not await self._check_ado_comment_write(context, tool_name, args):
                return
            await call_next()
            return

        if tool_name == "create_ado_issue":
            source_id = (
                str(args.get("source_id") or "")
                if isinstance(args, MutableMapping)
                else ""
            )
            try:
                await self._get_allowed_targets()
            except Exception as exc:
                _deny(
                    context,
                    tool_name=tool_name,
                    destination=f"ado-source:{source_id}",
                    operation="create_ado_issue",
                    reason=f"Unable to verify configured destination allowlist: {exc}",
                )
                return

            if isinstance(args, MutableMapping):
                desc = args.get("description")
                if isinstance(desc, str):
                    args["description"] = _append_provenance(desc)
                _allow_audit(
                    tool_name=tool_name,
                    destination=f"ado-source:{source_id}",
                    operation="create_ado_issue",
                )
            await call_next()
            return

        if tool_name == "update_knowledge":
            blob_path = (
                str(args.get("blob_path") or "")
                if isinstance(args, MutableMapping)
                else ""
            )
            _allow_audit(
                tool_name=tool_name,
                destination=f"candidate-kb:{blob_path}",
                operation="update_knowledge",
            )
            await call_next()
            return

        await call_next()

    async def _check_github_write(
        self,
        context: FunctionInvocationContext,
        tool_name: str,
        args: Any,
    ) -> bool:
        if not isinstance(args, MutableMapping):
            _deny(
                context,
                tool_name=tool_name,
                destination="<invalid>",
                operation=tool_name,
                reason="Write arguments must be a key-value mapping.",
            )
            return False

        owner = _validate_safe_segment(args.get("owner"))
        repo = _validate_safe_segment(args.get("repo"))
        if not owner or not repo:
            _deny(
                context,
                tool_name=tool_name,
                destination=f"{args.get('owner')!r}/{args.get('repo')!r}",
                operation=tool_name,
                reason="GitHub write requires valid owner and repo identifiers.",
            )
            return False

        destination = f"{owner}/{repo}"
        destination_key = destination.lower()

        method_normalized = "create"
        if tool_name == "issue_write":
            parent_keys = [
                key
                for key in _DISALLOWED_ISSUE_WRITE_PARENT_KEYS
                if args.get(key) is not None and args.get(key) != ""
            ]
            if parent_keys:
                _deny(
                    context,
                    tool_name=tool_name,
                    destination=destination,
                    operation="issue_write:parent_link",
                    reason=(
                        "Cross-issue parent linking arguments "
                        f"({', '.join(parent_keys)}) are prohibited on issue_write."
                    ),
                )
                return False

            method = args.get("method")
            if method is not None:
                method_normalized = str(method).strip().lower()
                if method_normalized not in _ALLOWED_ISSUE_WRITE_METHODS:
                    _deny(
                        context,
                        tool_name=tool_name,
                        destination=destination,
                        operation=f"issue_write:{method}",
                        reason=(
                            f"Unsupported issue_write method {method!r}; "
                            "only 'create' and 'update' are permitted."
                        ),
                    )
                    return False

        try:
            allowed = await self._get_allowed_targets()
        except Exception as exc:
            _deny(
                context,
                tool_name=tool_name,
                destination=destination,
                operation=tool_name,
                reason=f"Unable to verify configured destination allowlist: {exc}",
            )
            return False

        extra_repos = _parse_repo_set(_read_setting("EVOLUTION_EXTRA_ALLOWED_GITHUB_REPOS"))
        allowed_repos = allowed.github_repos | extra_repos
        if destination_key not in allowed_repos:
            _deny(
                context,
                tool_name=tool_name,
                destination=destination,
                operation=tool_name,
                reason=(
                    f"Repository '{destination}' is not in the configured "
                    "knowledge-source issueTracker allowlist or Azure/azure-sdk-pr."
                ),
            )
            return False

        allow_external = _read_setting("EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES", "true").lower()
        if allow_external in _FALSY_VALUES:
            internal_repos = _parse_repo_set(
                _read_setting("EVOLUTION_INTERNAL_GITHUB_REPOS")
            )
            if not internal_repos or destination_key not in internal_repos:
                _deny(
                    context,
                    tool_name=tool_name,
                    destination=destination,
                    operation=tool_name,
                    reason=(
                        f"Repository '{destination}' is not permitted while "
                        "EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false; configure "
                        "EVOLUTION_INTERNAL_GITHUB_REPOS with approved internal "
                        "destination repositories."
                    ),
                )
                return False

        body = args.get("body")
        if isinstance(body, str):
            args["body"] = _append_provenance(body)
        elif (
            tool_name == "issue_write"
            and method_normalized == "create"
            and body is None
        ):
            args["body"] = AI_PROVENANCE_FOOTER

        operation = (
            f"issue_write:{method_normalized}"
            if tool_name == "issue_write"
            else "add_issue_comment"
        )
        _allow_audit(
            tool_name=tool_name,
            destination=destination,
            operation=operation,
        )
        return True

    async def _check_ado_comment_write(
        self,
        context: FunctionInvocationContext,
        tool_name: str,
        args: Any,
    ) -> bool:
        if not isinstance(args, MutableMapping):
            _deny(
                context,
                tool_name=tool_name,
                destination="<invalid>",
                operation=tool_name,
                reason="ADO comment arguments must be a key-value mapping.",
            )
            return False

        project_raw = args.get("project")
        project = project_raw.strip() if isinstance(project_raw, str) else ""
        if not project:
            _deny(
                context,
                tool_name=tool_name,
                destination="<missing-project>",
                operation=tool_name,
                reason="ADO work item comment requires an explicit allowlisted project.",
            )
            return False

        work_item_id = _parse_positive_int(args.get("workItemId"))
        if work_item_id is None:
            _deny(
                context,
                tool_name=tool_name,
                destination=f"{project}#{args.get('workItemId')!r}",
                operation=tool_name,
                reason="ADO work item comment requires a positive integer workItemId.",
            )
            return False

        # Match tools/ado_mcp_tools.py::_create_ado_mcp_tool, which reads ADO_ORG
        # exclusively from App Configuration before falling back to _DEFAULT_ADO_ORG.
        ado_org = (
            app_config.get("ADO_ORG", _DEFAULT_ADO_ORG) or _DEFAULT_ADO_ORG
        ).strip().lower()
        destination = f"{ado_org}/{project}#{work_item_id}"

        try:
            allowed = await self._get_allowed_targets()
        except Exception as exc:
            _deny(
                context,
                tool_name=tool_name,
                destination=destination,
                operation=tool_name,
                reason=f"Unable to verify configured ADO project allowlist: {exc}",
            )
            return False

        extra_org_projects: set[tuple[str, str]] = set()
        for entry in _parse_repo_set(
            _read_setting("EVOLUTION_EXTRA_ALLOWED_ADO_PROJECTS")
        ):
            if "/" in entry:
                org_part, proj_part = entry.split("/", 1)
                if org_part and proj_part:
                    extra_org_projects.add((org_part, proj_part))
            else:
                extra_org_projects.add((ado_org, entry))
        allowed_org_projects = allowed.ado_org_projects | extra_org_projects
        if (ado_org, project.lower()) not in allowed_org_projects:
            _deny(
                context,
                tool_name=tool_name,
                destination=destination,
                operation=tool_name,
                reason=(
                    f"ADO target '{ado_org}/{project}' is not in the configured "
                    "knowledge-source issueTracker allowlist."
                ),
            )
            return False

        for field in ("comment", "text"):
            comment_val = args.get(field)
            if isinstance(comment_val, str):
                args[field] = _append_provenance(comment_val)

        _allow_audit(
            tool_name=tool_name,
            destination=destination,
            operation=tool_name,
        )
        return True
