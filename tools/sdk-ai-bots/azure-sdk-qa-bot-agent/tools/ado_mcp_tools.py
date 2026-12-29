"""Azure DevOps pipeline tools for the Azure SDK QA Bot Agent.

Provides an MCP-based tool that connects to the Azure DevOps MCP server
via stdio (``npx @azure-devops/mcp``).  Exposes read-only pipeline
definition lookup so the agent can help users find release / CI pipeline
links.

Authentication: the MCP server is launched with
``-a env`` and acquires/refreshes ADO tokens itself via
its own Credential; it inherits our environment, so it resolves to
the agent identity in the hosted container and Azure CLI locally. Direct
work-item state polling uses the same shared credential chain.
"""

from __future__ import annotations

import logging
import os
from contextlib import AsyncExitStack
from typing import Annotated
from urllib.parse import quote

import httpx
from agent_framework import MCPStdioTool
from copilot.tools import Tool
from mcp import StdioServerParameters
from pydantic import BaseModel

from config.app_config import get as cfg
from models.feedback import AzureDevOpsIssueReference, parse_issue_reference
from tools import bounded_mcp_text_parser, readonly_stdio_tools, tool
from utils.azure_credential import get_credential
from utils.knowledge_config import get_kb_targets
from utils.runtime_env import build_mcp_subprocess_env

logger = logging.getLogger(__name__)

_DEFAULT_ADO_ORG = "azure-sdk"
# Pinned to match the copy baked into the image (Dockerfile ADO_MCP_VERSION)
_ADO_MCP_PACKAGE = os.environ.get("ADO_MCP_PACKAGE", "@azure-devops/mcp@2.7.0")
_ADO_SCOPE = "499b84ac-1321-427f-aa17-267ca6975798/.default"
_ADO_API_TIMEOUT_SECS = 10.0

# Client-side read-only allow-list: the pipelines domain also exposes write
# tools (pipelines_run_pipeline, ...); restrict to reads.
_ADO_ALLOWED_TOOLS = (
    # core (read-only)
    "core_list_projects",
    "core_list_project_teams",
    "core_get_identity_ids",
    # pipelines / builds (read-only) — pipeline definition & run lookup
    "pipelines_get_build_definitions",
    "pipelines_get_build_definition_revisions",
    "pipelines_get_builds",
    "pipelines_get_build_status",
    "pipelines_get_build_changes",
    "pipelines_get_build_log",
    "pipelines_get_build_log_by_id",
    "pipelines_get_run",
    "pipelines_list_runs",
    "pipelines_list_artifacts",
    "pipelines_download_artifact",
)
_ADO_EVOLUTION_TOOLS = (
    "wit_query_by_wiql",
    "wit_get_work_item",
    "wit_list_work_item_comments",
    "wit_add_work_item_comment",
)


class AzureDevOpsIssueCreateResult(BaseModel):
    """Canonical identity of a newly created Azure Boards issue."""

    issue_url: str


# Additional Node / npx runtime variables forwarded alongside the shared
# base MCP subprocess allowlist in ``utils.runtime_env``.
_ADO_MCP_EXTRA_ENV_VARS: frozenset[str] = frozenset({
    "NODE_OPTIONS",
    "NODE_EXTRA_CA_CERTS",
    "NPM_CONFIG_CACHE",
    "npm_config_cache",
})


def _build_ado_mcp_env(source: dict[str, str] | None = None) -> dict[str, str]:
    """Return a minimal environment dict containing only allowlisted keys."""
    return build_mcp_subprocess_env(_ADO_MCP_EXTRA_ENV_VARS, source)


def ado_mcp_parameters(domains: tuple[str, ...] = ("core", "pipelines")) -> StdioServerParameters:
    org = cfg("ADO_ORG", _DEFAULT_ADO_ORG) or _DEFAULT_ADO_ORG
    logger.info("ADO MCP tool configured (org=%s)", org)
    return StdioServerParameters(
        command="npx",
        args=["-y", _ADO_MCP_PACKAGE, org, "-d", *domains, "-a", "env"],
        env=_build_ado_mcp_env(),
    )


async def create_ado_mcp_tools(stack: AsyncExitStack) -> list[Tool]:
    return await readonly_stdio_tools(stack, ado_mcp_parameters(), _ADO_ALLOWED_TOOLS)


async def create_evolution_ado_mcp_tool() -> MCPStdioTool:
    """Create the issue-only Azure DevOps MCP profile for evolution."""
    params = ado_mcp_parameters(("work-items",))
    return MCPStdioTool(
        name="ado-mcp-tools",
        command=params.command,
        args=params.args,
        env=params.env,
        load_prompts=False,
        allowed_tools=list(_ADO_EVOLUTION_TOOLS),
        approval_mode="never_require",
        parse_tool_results=bounded_mcp_text_parser,
        description=(
            "Azure Boards issue tools for the chatbot evolution workflow. "
            "May query and read work items, list comments, and add comments. "
            "Issue creation is provided separately by a source-bound tool. "
            "Must not access pipelines, project identities, artifacts, tags, "
            "or assignments."
        ),
    )


@tool
async def create_ado_issue(
    *,
    source_id: Annotated[
        str,
        "Exact knowledge-source folder returned by resolve_kb_source.",
    ],
    source_url: Annotated[
        str,
        "Exact authoritative source URL returned by resolve_kb_source.",
    ],
    title: Annotated[str, "Concise Azure Boards issue title."],
    description: Annotated[
        str,
        "Complete issue description with the stable evolution marker and evidence.",
    ],
) -> AzureDevOpsIssueCreateResult:
    """Create an Issue in the ADO project configured for a knowledge source."""
    title = title.strip()
    description = description.strip()
    if not source_id.strip() or not source_url.strip():
        raise ValueError("source_id and source_url must not be empty")
    if not title:
        raise ValueError("title must not be empty")
    if not description:
        raise ValueError("description must not be empty")

    matching_targets = tuple(
        target
        for target in await get_kb_targets(source_id)
        if target.source_url == source_url
    )
    issue_targets = {target.issue_target for target in matching_targets}
    if len(issue_targets) != 1:
        raise ValueError(
            "source_id and source_url do not resolve to one configured issue target"
        )
    issue_target = issue_targets.pop()
    if (
        issue_target is None
        or issue_target.provider != "azure-devops"
        or not issue_target.organization
        or not issue_target.project
        or not issue_target.area_path
    ):
        raise ValueError("knowledge source is not configured for Azure DevOps issues")

    organization = quote(issue_target.organization, safe="")
    project = quote(issue_target.project, safe="")
    api_url = (
        f"https://dev.azure.com/{organization}/{project}"
        "/_apis/wit/workitems/$Issue?api-version=7.1"
    )
    access_token = await get_credential().get_token(_ADO_SCOPE)
    headers = {
        "Authorization": "Bearer " + access_token.token,
        "Accept": "application/json",
        "Content-Type": "application/json-patch+json",
    }
    body = [
        {
            "op": "add",
            "path": "/fields/System.Title",
            "value": title,
        },
        {
            # The agent identity may only create work items under the
            # configured area path.
            "op": "add",
            "path": "/fields/System.AreaPath",
            "value": issue_target.area_path,
        },
        {
            "op": "add",
            "path": "/fields/System.Description",
            "value": description,
        },
        {
            "op": "add",
            "path": "/multilineFieldsFormat/System.Description",
            "value": "Markdown",
        },
    ]
    async with httpx.AsyncClient(timeout=_ADO_API_TIMEOUT_SECS) as client:
        response = await client.post(api_url, headers=headers, json=body)
        response.raise_for_status()
    payload = response.json()
    work_item_id = payload.get("id")
    if not isinstance(work_item_id, int) or work_item_id <= 0:
        raise RuntimeError("ADO returned no valid work-item ID")

    return AzureDevOpsIssueCreateResult(
        issue_url=(
            f"https://dev.azure.com/{organization}/{project}"
            f"/_workitems/edit/{work_item_id}"
        ),
    )


async def get_ado_work_item_state(issue_url: str) -> str:
    """Return ``open`` or ``closed`` for a canonical Azure Boards work item."""
    reference = parse_issue_reference(issue_url)
    if not isinstance(reference, AzureDevOpsIssueReference):
        raise ValueError(f"Not an Azure Boards work item URL: {issue_url}")

    access_token = await get_credential().get_token(_ADO_SCOPE)
    api_url = (
        f"https://dev.azure.com/{quote(reference.organization, safe='')}/"
        f"{quote(reference.project, safe='')}"
        f"/_apis/wit/workitems/{reference.work_item_id}"
        "?fields=System.State&api-version=7.1"
    )
    headers = {
        "Authorization": "Bearer " + access_token.token,
        "Accept": "application/json",
    }
    async with httpx.AsyncClient(timeout=_ADO_API_TIMEOUT_SECS) as client:
        response = await client.get(api_url, headers=headers)
        response.raise_for_status()
    payload = response.json()
    state = payload.get("fields", {}).get("System.State")
    if not isinstance(state, str) or not state:
        raise RuntimeError(f"ADO returned no state for {issue_url}")

    closed_state = cfg("ADO_ISSUE_CLOSED_STATE", "Closed") or "Closed"
    return "closed" if state.casefold() == closed_state.casefold() else "open"


async def reopen_ado_work_item(issue_url: str) -> None:
    """Reopen an Azure Boards work item by setting ``System.State``."""
    reference = parse_issue_reference(issue_url)
    if not isinstance(reference, AzureDevOpsIssueReference):
        raise ValueError(f"Not an Azure Boards work item URL: {issue_url}")

    access_token = await get_credential().get_token(_ADO_SCOPE)
    api_url = (
        f"https://dev.azure.com/{quote(reference.organization, safe='')}/"
        f"{quote(reference.project, safe='')}"
        f"/_apis/wit/workitems/{reference.work_item_id}?api-version=7.1"
    )
    reopen_state = cfg("ADO_ISSUE_REOPEN_STATE", "Active") or "Active"
    headers = {
        "Authorization": "Bearer " + access_token.token,
        "Content-Type": "application/json-patch+json",
        "Accept": "application/json",
    }
    async with httpx.AsyncClient(timeout=_ADO_API_TIMEOUT_SECS) as client:
        response = await client.patch(
            api_url,
            headers=headers,
            json=[{"op": "add", "path": "/fields/System.State", "value": reopen_state}],
        )
        response.raise_for_status()
