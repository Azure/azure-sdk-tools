"""Azure SDK QA Bot — Hosted Chat Agent.

Self-contained entrypoint for the hosted agent container.
Runs as an HTTP server on port 8088 using the Responses protocol.
Deployed to Microsoft Foundry as a container agent.
"""

import asyncio
import logging
import os
import sys
from pathlib import Path
from typing import Literal, cast

import yaml
from dotenv import load_dotenv

# sys.path — add the project root so top-level packages
_project_root = str(Path(__file__).resolve().parent.parent.parent)
if _project_root not in sys.path:
    sys.path.insert(0, _project_root)

# Environment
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
from skills.support_channels import create_support_channels_skill
from skills.tenant_skills import create_tenant_skills
from tools.knowledge_tools import KnowledgeTools
from tools.ado_mcp_tools import create_ado_mcp_tool
from tools.azsdk_mcp_tools import create_azsdk_mcp_tool
from tools.github_mcp_tools import create_github_mcp_tool
from utils.azure_ai_foundry import (
    AgentOptions,
    get_agent_client,
    get_project_client,
)
from utils.azure_memory_store import (
    ensure_user_memory_store,
)
from utils.memory_context_provider import MemoryContextProvider
from utils.content_sanitization import install_log_sanitization
from utils.foundry_toolbox import connect_toolbox
from utils.hosted_agent_input import parse_chat_service_input

logger = logging.getLogger(__name__)

# -- Agent configuration constants ----------------------------------------
MAX_TOOL_CALL_ITERATIONS = 8
MAX_TOOL_CALLS_PER_TURN = 10

# Strong refs to fire-and-forget startup tasks so they aren't GC'd mid-flight.
_background_tasks: set[asyncio.Task] = set()


def _get_chat_skill_dir() -> Path:
    return Path(tenant_skills.__file__).parent / "chat_agent"


def _load_instructions(file_path: Path) -> str:
    """Load agent instructions from the instructions markdown file."""
    if not file_path.exists():
        raise FileNotFoundError(f"Agent instructions file not found: {file_path}")
    return file_path.read_text(encoding="utf-8").strip()


async def main() -> None:
    """Start the hosted Chat Agent as an HTTP server."""
    await app_config.init()

    # NOTE: Do NOT attach a manual OTel LoggingHandler here.
    # ResponsesHostServer already calls configure_azure_monitor() which
    # auto-instruments the root logger.  Adding a second handler causes
    # every log to appear twice in Application Insights.

    agent_client = get_agent_client()
    # Limit tool-call loop iterations to prevent infinite loops.
    agent_client.function_invocation_configuration["max_iterations"] = (
        MAX_TOOL_CALL_ITERATIONS
    )
    agent_dir = Path(__file__).parent
    instructions = _load_instructions(agent_dir / "instruction.md")
    with open(agent_dir / "agent.yaml", encoding="utf-8") as f:
        agent_config = yaml.safe_load(f)
    agent_name = agent_config["name"]

    # Append agent version so Foundry can filter traces per version.
    agent_version = os.environ.get("APP_VERSION")
    agent_id = f"{agent_name}:{agent_version}" if agent_version else agent_name
    project_client = get_project_client()

    # Init Tools (synchronous / instant)
    knowledge_tools = KnowledgeTools()
    toolbox = connect_toolbox()

    tools = [
        knowledge_tools.search_knowledge_base,
        knowledge_tools.wiki_search,
        toolbox,
    ]

    # Parallelise slow async startup tasks to reduce cold-start latency.
    async def _init_memory() -> None:
        try:
            await ensure_user_memory_store(project_client)
        except Exception:
            logger.exception("Memory store initialization failed, skipped")

    async def _init_mcp(factory):
        try:
            return await factory()
        except Exception:
            logger.exception("%s failed to initialize, skipped", factory.__name__)
            return None

    # Ensuring the memory store is idempotent and usually a no-op, so run it in
    # the background instead of gating readiness on it.
    memory_init_task = asyncio.create_task(_init_memory())
    _background_tasks.add(memory_init_task)
    memory_init_task.add_done_callback(_background_tasks.discard)

    # Only the MCP tools must exist before building the agent; create in
    # parallel (connection is lazy).
    ado_task, azsdk_task, github_task = await asyncio.gather(
        _init_mcp(create_ado_mcp_tool),
        _init_mcp(create_azsdk_mcp_tool),
        _init_mcp(create_github_mcp_tool),
    )

    for mcp_tool in (ado_task, azsdk_task, github_task):
        if mcp_tool is not None:
            tools.append(mcp_tool)

    # Memory context provider (memory store initializes in background; may not be ready yet)
    memory_provider = MemoryContextProvider(project_client)

    # Compaction provider — compact history before and after each turn
    compaction_provider = CompactionProvider(
        before_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=2),
        after_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=1),
    )

    # Init Skills
    skills = create_tenant_skills(agent_name)
    skills_dir = _get_chat_skill_dir()
    if support_channels_skill := create_support_channels_skill():
        skills.append(support_channels_skill)
    skills_source = AggregatingSkillsSource(
        [InMemorySkillsSource(skills), FileSkillsSource(skills_dir)]
    )
    # Auto-approve only repository-owned skill reads; script execution still requires approval.
    skills_provider = SkillsProvider(
        DeduplicatingSkillsSource(CachingSkillsSource(skills_source)),
        disable_load_skill_approval=True,
        disable_read_skill_resource_approval=True,
    )

    agent = Agent[AgentOptions](
        agent_client,
        name=agent_name,
        id=agent_id,
        instructions=instructions,
        tools=tools,
        context_providers=[skills_provider, memory_provider, compaction_provider],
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
    # Logging — configure first so every subsequent step is observable.
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        stream=sys.stdout,
    )
    # Silence noisy loggers that flood container logs.
    for noisy_logger, level in [
        ("azure.core.pipeline.policies.http_logging_policy", logging.WARNING),  # HTTP request/response headers
        ("azure.cosmos._cosmos_http_logging_policy", logging.WARNING),  # Cosmos DB request/response logging
        ("azure.monitor.opentelemetry.exporter", logging.WARNING),  # telemetry transmission
        ("uvicorn.access", logging.WARNING),  # health-probe GET /readiness /liveness
        ("uvicorn", logging.WARNING),  # uvicorn root logger (also emits access logs)
        ("microsoft.opentelemetry.a365.core.exporters.agent365_exporter", logging.CRITICAL),  # A365 telemetry export 403s
        ("microsoft.opentelemetry._distro", logging.ERROR),  # benign "No module named 'agents'" (openai-agents SDK unused)
    ]:
        logging.getLogger(noisy_logger).setLevel(level)
    install_log_sanitization()

    logger.info("Agent container starting...")

    asyncio.run(main())
