"""Create and connect to a versioned Foundry Toolbox."""

import os
import re
from urllib.parse import urlsplit

import httpx
from agent_framework import MCPStreamableHTTPTool
from azure.ai.projects import AIProjectClient
from azure.ai.projects.models import (
    RaiConfig,
    ToolboxPolicies,
    ToolboxTool,
    ToolboxVersionObject,
)
from azure.core.exceptions import ResourceNotFoundError
from mcp.types import CallToolResult

from config.app_config import get as cfg
from tools import truncating_mcp_parser
from utils.azure_credential import get_credential

_TIMEOUT_SECONDS = 90


def create_toolbox(
    project: AIProjectClient,
    name: str,
    tools: list[ToolboxTool],
    policy_id: str,
) -> str:
    """Return a verified version, creating one when the required config is absent."""
    policies = ToolboxPolicies(
        rai_config=RaiConfig(rai_policy_name=policy_id),
    )
    try:
        toolbox = project.toolboxes.get(name)
    except ResourceNotFoundError:
        toolbox = None

    if toolbox is not None:
        version = str(int(toolbox.default_version))
        config = project.toolboxes.get_version(name, version)
        if _matches_toolbox_config(config, name, tools, policies):
            return version

    config = project.toolboxes.create_version(
        name=name,
        tools=tools,
        policies=policies,
        retry_total=0,
    )
    if not _matches_toolbox_config(config, name, tools, policies):
        raise RuntimeError("Foundry Toolbox does not match the required configuration.")
    return str(int(config.version))


def connect_toolbox() -> MCPStreamableHTTPTool:
    """Connect to the pinned Toolbox version."""
    reference = os.environ.get("AI_FOUNDRY_TOOLBOX")
    if reference is None:
        raise RuntimeError("AI_FOUNDRY_TOOLBOX is required.")
    name, _, version = reference.partition(":")
    if not re.fullmatch(r"[1-9][0-9]*", version):
        raise ValueError("AI_FOUNDRY_TOOLBOX must specify name:version.")
    url = (
        f"{_toolbox_url(cfg('AI_FOUNDRY_PROJECT_ENDPOINT', ''), name)}"
        f"/versions/{version}/mcp?api-version=v1"
    )

    async def authenticate(request: httpx.Request) -> None:
        if request.url != httpx.URL(url):
            raise ValueError("Unexpected Toolbox destination.")
        token = await get_credential().get_token("https://ai.azure.com/.default")
        request.headers["Authorization"] = f"Bearer {token.token}"

    return MCPStreamableHTTPTool(
        name="foundry-toolbox",
        url=url,
        approval_mode="never_require",
        load_prompts=False,
        terminate_on_close=False,
        request_timeout=_TIMEOUT_SECONDS,
        http_client=httpx.AsyncClient(
            follow_redirects=False,
            timeout=_TIMEOUT_SECONDS,
            event_hooks={"request": [authenticate]},
        ),
        parse_tool_results=_parse_toolbox_result,
    )


def _toolbox_url(endpoint: str, name: str) -> str:
    parsed = urlsplit(endpoint)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.query
        or parsed.fragment
        or not re.fullmatch(r"[A-Za-z0-9_-]+", name)
    ):
        raise ValueError("Invalid Foundry project endpoint or Toolbox name.")
    return f"{endpoint.rstrip('/')}/toolboxes/{name}"


def _matches_toolbox_config(
    config: ToolboxVersionObject,
    name: str,
    tools: list[ToolboxTool],
    policies: ToolboxPolicies,
) -> bool:
    return (
        config.name == name
        and config.tools == tools
        and not config.skills
        and config.policies == policies
    )


def _parse_toolbox_result(result: CallToolResult) -> str:
    details = result.structuredContent or {}
    pre = details.get("raiPreToolAnnotations") or {}
    post = details.get("raiPostToolAnnotations") or {}
    attack = (post.get("content_filter_results") or {}).get("indirect_attack") or {}
    if (
        result.isError
        or pre.get("blocked") is not False
        or post.get("blocked") is not False
        or attack.get("detected") is not False
        or attack.get("filtered") is not False
    ):
        raise ValueError("Toolbox result blocked or missing required guardrail checks.")
    return truncating_mcp_parser(result)
