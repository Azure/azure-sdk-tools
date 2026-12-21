"""Middleware sanitizing sensitive content in outbound tool arguments."""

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

from utils.content_sanitization import SanitizationPolicy, sanitize_text

logger = logging.getLogger(__name__)
_PRIVATE_GITHUB_REPOS = frozenset({"azure/azure-sdk-pr"})
type _JsonValue = (
    str
    | int
    | float
    | bool
    | None
    | list["_JsonValue"]
    | dict[str, "_JsonValue"]
)


class _NoPublicTextError(ValueError):
    pass


def is_target_private_github_repo(owner: str | None, repo: str | None) -> bool:
    """Return True when the target owner/repo is in the known private GitHub repository set."""
    if not owner or not repo:
        return False
    return f"{owner.strip()}/{repo.strip()}".casefold() in _PRIVATE_GITHUB_REPOS


class ToolInputSanitizationMiddleware(FunctionMiddleware):
    """Sanitize credentials, PII, and internal links before writes and Toolbox calls."""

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
            if await self._prepare_toolbox_call(context):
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

    @classmethod
    async def _prepare_toolbox_call(
        cls, context: FunctionInvocationContext
    ) -> bool:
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
        ):
            context.result = "Toolbox call blocked: invalid arguments."
            return False

        try:
            cleaned = await cls._sanitize_toolbox_value(dict(args))
            if not isinstance(cleaned, dict):
                raise TypeError("Toolbox arguments must be an object.")
        except _NoPublicTextError:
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

    @classmethod
    async def _sanitize_toolbox_value(cls, value: object) -> _JsonValue:
        if isinstance(value, str):
            redacted = await asyncio.to_thread(
                sanitize_text, value, policy=SanitizationPolicy.PUBLIC
            )
            # Presidio emits placeholders even when all text was sensitive.
            cleaned = re.sub(r"<[A-Z_]+>", " ", redacted).strip()
            if not cleaned:
                raise _NoPublicTextError
            return cleaned
        if value is None or isinstance(value, (bool, int, float)):
            return value
        if isinstance(value, list):
            return [await cls._sanitize_toolbox_value(item) for item in value]
        if isinstance(value, Mapping) and all(
            isinstance(key, str) for key in value
        ):
            return {
                key: await cls._sanitize_toolbox_value(item)
                for key, item in value.items()
            }
        raise TypeError("Toolbox arguments must contain JSON values.")
