"""Create and connect to a versioned Foundry Toolbox."""

import os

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
TOOLBOX_NAME = "azure-sdk-qa-bot-tools"
TOOLBOX_VERSION_ENV = "AI_FOUNDRY_TOOLBOX_VERSION"


def create_toolbox(
    project: AIProjectClient,
    tools: list[ToolboxTool],
    policy_id: str,
) -> str:
    """Return a verified version, creating one when the required config is absent."""
    policies = ToolboxPolicies(
        rai_config=RaiConfig(rai_policy_name=policy_id),
    )
    try:
        for config in project.toolboxes.list_versions(TOOLBOX_NAME, order="desc"):
            if _matches_toolbox_config(config, tools, policies):
                return str(int(config.version))
    except ResourceNotFoundError:
        pass

    config = project.toolboxes.create_version(
        name=TOOLBOX_NAME,
        tools=tools,
        policies=policies,
        retry_total=0,
    )
    if not _matches_toolbox_config(config, tools, policies):
        raise RuntimeError("Foundry Toolbox does not match the required configuration.")
    return str(int(config.version))


def connect_toolbox() -> MCPStreamableHTTPTool:
    """Connect to the pinned Toolbox version."""
    version = os.environ.get(TOOLBOX_VERSION_ENV)
    if version is None:
        raise RuntimeError(f"{TOOLBOX_VERSION_ENV} is required.")
    if not version.isdigit() or int(version) < 1 or str(int(version)) != version:
        raise ValueError(f"{TOOLBOX_VERSION_ENV} must be a positive integer.")
    project_endpoint = cfg("AI_FOUNDRY_PROJECT_ENDPOINT")
    if not project_endpoint:
        raise RuntimeError("AI_FOUNDRY_PROJECT_ENDPOINT is required.")
    project_endpoint = project_endpoint.rstrip("/")
    url = (
        f"{project_endpoint}/toolboxes/{TOOLBOX_NAME}"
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


def _matches_toolbox_config(
    config: ToolboxVersionObject,
    tools: list[ToolboxTool],
    policies: ToolboxPolicies,
) -> bool:
    return (
        config.name == TOOLBOX_NAME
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
