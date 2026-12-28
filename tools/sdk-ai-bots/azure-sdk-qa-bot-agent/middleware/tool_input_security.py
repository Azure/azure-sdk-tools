"""Middleware securing outbound tool arguments."""

from __future__ import annotations

import asyncio
import logging
import re
from collections.abc import Awaitable, Callable, Iterable, Mapping, MutableMapping

from agent_framework import (
    FunctionInvocationContext,
    FunctionMiddleware,
    MCPStreamableHTTPTool,
)

from utils.content_sanitization import (
    PUBLIC_REDACTION_PLACEHOLDERS,
    SanitizationPolicy,
    is_private_github_repo,
    sanitize_text,
)

logger = logging.getLogger(__name__)


def is_target_private_github_repo(owner: str | None, repo: str | None) -> bool:
    """Return True for private GitHub repositories with the -pr suffix."""
    return is_private_github_repo(owner, repo)


class ToolInputSecurityMiddleware(FunctionMiddleware):
    """Validate and sanitize arguments before writes and Toolbox calls."""

    _INTERNAL_WRITE_TOOLS = frozenset(
        {
            # Internal targets (ADO work items/comments and internal dev KB storage)
            "create_ado_issue",
            "wit_add_work_item_comment",
            "wit_work_item_comment_write",
            "update_knowledge",
        }
    )
    _DEFAULT_WRITE_TOOLS = _INTERNAL_WRITE_TOOLS | frozenset(
        {
            # GitHub issues, PRs, and comments
            "issue_write",
            "add_issue_comment",
            "create_pull_request",
            "update_pull_request",
            "add_comment_to_pending_review",
            "pull_request_review_write",
        }
    )
    _TEXT_FIELDS = (
        "title",
        "body",
        "comment",
        "description",
        "commentText",
        "replacement_content",
        "text",
    )

    def __init__(
        self,
        extra_write_tools: Iterable[str] = (),
        internal_write_tools: Iterable[str] = (),
        toolboxes: Iterable[MCPStreamableHTTPTool] = (),
    ) -> None:
        self._internal_write_tools = self._INTERNAL_WRITE_TOOLS | frozenset(
            internal_write_tools
        )
        self._write_tools = (
            self._DEFAULT_WRITE_TOOLS
            | frozenset(extra_write_tools)
            | self._internal_write_tools
        )
        self._toolboxes = tuple(toolboxes)

    async def process(
        self,
        context: FunctionInvocationContext,
        call_next: Callable[[], Awaitable[None]],
    ) -> None:
        tool_name = context.function.name
        if any(context.function in toolbox.functions for toolbox in self._toolboxes):
            if await self.prepare_toolbox_call(context):
                await call_next()
            return

        if tool_name not in self._write_tools or not isinstance(
            context.arguments, MutableMapping
        ):
            await call_next()
            return

        # GitHub MCP tools accept either separate owner/repo or a combined repository string.
        owner = context.arguments.get("owner")
        repo = context.arguments.get("repo")
        if (
            not (owner and repo)
            and isinstance(context.arguments.get("repository"), str)
            and "/" in context.arguments["repository"]
        ):
            owner, repo = context.arguments["repository"].split("/", 1)
        is_github_target = bool(
            isinstance(owner, str)
            and isinstance(repo, str)
            and owner.strip()
            and repo.strip()
        )
        is_internal_target = tool_name in self._internal_write_tools or (
            is_github_target and is_target_private_github_repo(owner, repo)
        )

        policy = (
            SanitizationPolicy.INTERNAL
            if is_internal_target
            else SanitizationPolicy.PUBLIC
        )

        # Mutate arguments in-place so the downstream tool receives sanitized text.
        for field in self._TEXT_FIELDS:
            val = context.arguments.get(field)
            if isinstance(val, str) and val:
                context.arguments[field] = sanitize_text(val, policy=policy)

        await call_next()

    @staticmethod
    async def prepare_toolbox_call(context: FunctionInvocationContext) -> bool:
        """Validate and sanitize a known Toolbox invocation before either agent runtime sends it."""
        args = context.arguments
        schema = context.function.parameters()
        properties = schema.get("properties", {})
        required = schema.get("required", ())
        # MCP schemas can permit extra properties. Only send declared fields;
        # FunctionTool validates the sanitized arguments against the schema next.
        if (
            not isinstance(args, Mapping)
            or not isinstance(properties, Mapping)
            or not isinstance(required, (list, tuple))
            or not all(isinstance(field, str) for field in required)
            or not set(args).issubset(properties)
            or not set(required).issubset(args)
            or not all(
                isinstance(value, (str, int, float, bool))
                for value in args.values()
            )
        ):
            context.result = "Toolbox call blocked: invalid arguments."
            return False

        cleaned = dict(args)
        try:
            for key, value in args.items():
                if isinstance(value, str):
                    redacted = await asyncio.to_thread(
                        sanitize_text, value, policy=SanitizationPolicy.PUBLIC
                    )
                    # Presidio emits placeholders even when all text was sensitive.
                    for placeholder in PUBLIC_REDACTION_PLACEHOLDERS:
                        redacted = redacted.replace(placeholder, " ")
                    cleaned[key] = re.sub(r" {2,}", " ", redacted).strip()
                    if not cleaned[key]:
                        context.result = "Toolbox call blocked: no public text remains."
                        return False
        except Exception as exc:
            # Sanitizer exceptions can contain the original input.
            logger.error("Toolbox sanitization failed (%s)", type(exc).__name__)
            context.result = "Toolbox unavailable: sanitization failed."
            return False

        context.arguments = cleaned
        # Agent Framework merges runtime kwargs into MCP tool arguments.
        context.kwargs.clear()
        return True
