"""Middleware sanitizing sensitive content in outbound tool arguments."""

from __future__ import annotations

from collections.abc import Awaitable, Callable, Iterable, MutableMapping

from agent_framework import FunctionInvocationContext, FunctionMiddleware

from utils.content_sanitization import SanitizationPolicy, sanitize_text

_PRIVATE_GITHUB_REPOS = frozenset({"azure/azure-sdk-pr"})


def is_target_private_github_repo(owner: str | None, repo: str | None) -> bool:
    """Return True when the target owner/repo is in the known private GitHub repository set."""
    if not owner or not repo:
        return False
    return f"{owner.strip()}/{repo.strip()}".casefold() in _PRIVATE_GITHUB_REPOS


class ToolInputSanitizationMiddleware(FunctionMiddleware):
    """Sanitize credentials, PII, and internal links before outbound tool writes."""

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
    ) -> None:
        self._internal_write_tools = self._INTERNAL_WRITE_TOOLS | frozenset(
            internal_write_tools
        )
        self._write_tools = (
            self._DEFAULT_WRITE_TOOLS
            | frozenset(extra_write_tools)
            | self._internal_write_tools
        )

    async def process(
        self,
        context: FunctionInvocationContext,
        call_next: Callable[[], Awaitable[None]],
    ) -> None:
        tool_name = context.function.name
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
