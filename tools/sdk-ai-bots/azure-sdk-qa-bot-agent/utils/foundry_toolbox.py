"""Create and connect to a versioned Foundry Toolbox."""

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

from config.app_config import get as cfg
from utils.azure_credential import get_credential

_TIMEOUT_SECONDS = 90
TOOLBOX_NAME = "azure-sdk-qa-bot-tools"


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
                version = str(int(config.version))
                project.toolboxes.update(TOOLBOX_NAME, default_version=version)
                return version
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
    version = str(int(config.version))
    project.toolboxes.update(TOOLBOX_NAME, default_version=version)
    return version


def connect_toolbox() -> MCPStreamableHTTPTool:
    """Connect to the Toolbox default version."""
    project_endpoint = cfg("AI_FOUNDRY_PROJECT_ENDPOINT")
    if not project_endpoint:
        raise RuntimeError("AI_FOUNDRY_PROJECT_ENDPOINT is required.")
    project_endpoint = project_endpoint.rstrip("/")
    url = f"{project_endpoint}/toolboxes/{TOOLBOX_NAME}/mcp?api-version=v1"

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
        parse_tool_results=lambda result: result.model_dump_json(
            by_alias=True, exclude_none=True
        ),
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
