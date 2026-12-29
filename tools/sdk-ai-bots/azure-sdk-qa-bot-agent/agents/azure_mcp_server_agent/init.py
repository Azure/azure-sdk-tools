"""Azure MCP Server hosted agent entrypoint."""

import asyncio
import logging
import os
import sys
from pathlib import Path
from typing import Literal, cast

import yaml
from dotenv import load_dotenv

_project_root = str(Path(__file__).resolve().parent.parent.parent)
if _project_root not in sys.path:
    sys.path.insert(0, _project_root)

load_dotenv(override=False)
os.environ.setdefault("ENABLE_SENSITIVE_DATA", "true")

from agent_framework import Agent
from agent_framework import AggregatingSkillsSource
from agent_framework import CachingSkillsSource
from agent_framework import CompactionProvider
from agent_framework import DeduplicatingSkillsSource
from agent_framework import FileSkillsSource
from agent_framework import InMemorySkillsSource
from agent_framework import SkillsProvider
from agent_framework import ToolResultCompactionStrategy
from agent_framework_foundry_hosting_responses import ResponsesHostServer

import config.app_config as app_config
from config.app_config import get as cfg
from middleware.tool_input_security import ToolInputSecurityMiddleware
from middleware.tool_output_security import ToolOutputSecurityMiddleware
from models.chat import ChatAgentOutput
from skills import tenant_skills
from skills.tenant_skills import create_tenant_skills
from tools.github_mcp_tools import create_github_mcp_tool
from tools.knowledge_tools import KnowledgeTools
from tools.mslearn_mcp_tools import create_mslearn_mcp_tool
from utils.azure_ai_foundry import (
    AgentOptions,
    get_agent_client,
    get_project_client,
)
from utils.content_sanitization import install_log_sanitization
from utils.azure_memory_store import ensure_user_memory_store
from utils.memory_context_provider import MemoryContextProvider
from utils.foundry_toolbox import connect_toolbox
from utils.hosted_agent_input import parse_chat_service_input

logger = logging.getLogger(__name__)

MAX_TOOL_CALL_ITERATIONS = 5
MAX_TOOL_CALLS_PER_TURN = 10
GITHUB_APP_INSTALLATION_OWNER = "Microsoft"
_background_tasks: set[asyncio.Task] = set()


def _load_instructions(file_path: Path) -> str:
    if not file_path.exists():
        raise FileNotFoundError(f"Agent instructions file not found: {file_path}")
    return file_path.read_text(encoding="utf-8").strip()


async def main() -> None:
    """Start the Azure MCP Server hosted agent."""
    await app_config.init()

    agent_client = get_agent_client()
    agent_client.function_invocation_configuration["max_iterations"] = (
        MAX_TOOL_CALL_ITERATIONS
    )

    agent_dir = Path(__file__).parent
    instructions = _load_instructions(agent_dir / "instruction.md")
    with open(agent_dir / "agent.yaml", encoding="utf-8") as config_file:
        agent_config = yaml.safe_load(config_file)
    agent_name = agent_config["name"]
    agent_version = os.environ.get("APP_VERSION")
    agent_id = f"{agent_name}:{agent_version}" if agent_version else agent_name

    project_client = get_project_client()
    knowledge_tools = KnowledgeTools()
    toolbox = connect_toolbox()
    tools = [
        knowledge_tools.search_knowledge_base,
        knowledge_tools.wiki_search,
        toolbox,
    ]

    async def _init_memory() -> None:
        try:
            await ensure_user_memory_store(project_client)
        except Exception:
            logger.exception("Memory store initialization failed, skipped")

    memory_init_task = asyncio.create_task(_init_memory())
    _background_tasks.add(memory_init_task)
    memory_init_task.add_done_callback(_background_tasks.discard)

    async def _init_mcp(factory, **kwargs):
        try:
            return await factory(**kwargs)
        except Exception:
            logger.exception("%s failed to initialize, skipped", factory.__name__)
            return None

    mcp_tools = await asyncio.gather(
        _init_mcp(
            create_github_mcp_tool, installation_owner=GITHUB_APP_INSTALLATION_OWNER
        ),
        _init_mcp(create_mslearn_mcp_tool),
    )
    tools.extend(tool for tool in mcp_tools if tool is not None)

    skills = create_tenant_skills(agent_name)
    if not skills:
        raise RuntimeError(f"No tenant skills configured for agent {agent_name!r}")
    skills_dir = Path(tenant_skills.__file__).parent / "azure_mcp_server"
    skills_source = AggregatingSkillsSource(
        [InMemorySkillsSource(skills), FileSkillsSource(skills_dir)]
    )
    # Auto-approve only repository-owned skill reads; script execution still requires approval.
    skills_provider = SkillsProvider(
        DeduplicatingSkillsSource(CachingSkillsSource(skills_source)),
        disable_load_skill_approval=True,
        disable_read_skill_resource_approval=True,
    )

    memory_provider = MemoryContextProvider(project_client)
    compaction_provider = CompactionProvider(
        before_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=2),
        after_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=1),
    )

    agent = Agent[AgentOptions](
        agent_client,
        name=agent_name,
        id=agent_id,
        instructions=instructions,
        tools=tools,
        context_providers=[
            skills_provider,
            memory_provider,
            compaction_provider,
        ],
        middleware=[
            ToolInputSecurityMiddleware(toolboxes=(toolbox,)),
            ToolOutputSecurityMiddleware(),
        ],
        default_options={
            "reasoning": {
                "effort": cast(
                    Literal["none", "low", "medium", "high", "xhigh"],
                    cfg("AI_FOUNDRY_AGENT_REASONING_EFFORT"),
                )
            },
            "max_tool_calls": MAX_TOOL_CALLS_PER_TURN,
            "response_format": ChatAgentOutput,
        },
    )

    server = ResponsesHostServer(agent, parse_input=parse_chat_service_input)
    await server.run_async()


if __name__ == "__main__":
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        stream=sys.stdout,
    )
    for noisy_logger, level in [
        ("azure.core.pipeline.policies.http_logging_policy", logging.WARNING),
        ("azure.cosmos._cosmos_http_logging_policy", logging.WARNING),
        ("azure.monitor.opentelemetry.exporter", logging.WARNING),
        ("uvicorn.access", logging.WARNING),
        ("uvicorn", logging.WARNING),
        (
            "microsoft.opentelemetry.a365.core.exporters.agent365_exporter",
            logging.CRITICAL,
        ),
        ("microsoft.opentelemetry._distro", logging.ERROR),
    ]:
        logging.getLogger(noisy_logger).setLevel(level)
    install_log_sanitization()

    logger.info("Azure MCP Server agent container starting...")
    asyncio.run(main())
