"""Azure SDK QA Bot — Hosted Chatbot Evolution Agent.

Self-contained entrypoint for the hosted chatbot evolution agent container.
Runs as an HTTP server on port 8088 using the Responses protocol.
Deployed to Microsoft Foundry as a container agent.

The agent routes production conversation and failed evaluation case requests
to separate skills.
"""

import asyncio
import logging
import os
import sys
from functools import partial
from pathlib import Path
from typing import Literal

import httpx
import yaml
from dotenv import load_dotenv
from pydantic import TypeAdapter

# sys.path — add the project root so top-level packages resolve.
_project_root = str(Path(__file__).resolve().parent.parent.parent)
if _project_root not in sys.path:
    sys.path.insert(0, _project_root)

# Environment
load_dotenv(override=False)
os.environ.setdefault("ENABLE_SENSITIVE_DATA", "true")

from agent_framework import Agent
from agent_framework import CompactionProvider
from agent_framework import FileSkillsSource
from agent_framework import Skill
from agent_framework import SkillsProvider
from agent_framework import ToolResultCompactionStrategy
from agent_framework_foundry_hosting import ResponsesHostServer
from agent_framework_openai import OpenAIChatOptions

import config.app_config as app_config
from config.app_config import get as cfg
from skills import tenant_skills
from skills.chatbot_evolution_agent.evaluation_cases import (
    EvaluationCasesSkill,
    check_github_history,
    create_judge,
)
from tools.chatagent_tools import ChatAgentTools
from tools.conversation_tools import ConversationTools
from tools.ado_mcp_tools import create_ado_issue, create_evolution_ado_mcp_tool
from tools.github_mcp_tools import create_github_mcp_tool
from tools.identity_tools import IdentityTools
from tools.knowledge_tools import KnowledgeTools
from tools.monitor_tools import MonitorTools
from services.chat_service import ChatService
from services.knowledge_service import KnowledgeService
from utils.azure_ai_search import SearchClient
from utils.azure_ai_foundry import (
    create_project_client,
    create_web_search_tool,
    get_agent_client,
    get_project_client,
)
from middleware.evolution_skill_router import EvolutionSkillRouter
from middleware.evolution_write_policy import EvolutionWritePolicyMiddleware
from middleware.tool_input_sanitization import ToolInputSanitizationMiddleware
from utils.azure_storage import create_blob_service_client
from utils.content_sanitization import install_log_sanitization
from utils.tool_security import ToolOutputSecurityMiddleware

logger = logging.getLogger(__name__)

# -- Agent configuration constants ----------------------------------------
# Feedback workflow is more deliberate than chat: allow more tool-call
# iterations so the agent can fetch trace, fetch conversation, enumerate
# sources, re-search (tenant-scoped and whole-KB), read chat-agent source
# to diagnose system defects, fetch a source URL, and file an issue in one
# turn.
MAX_TOOL_CALLS_PER_TURN = 40
# Reserve a tool-free iteration for the final structured response.
MAX_TOOL_CALL_ITERATIONS = MAX_TOOL_CALLS_PER_TURN + 1


def _get_evolution_skill_dir() -> Path:
    return Path(tenant_skills.__file__).parent / "chatbot_evolution_agent"


def _load_instructions(file_path: Path) -> str:
    if not file_path.exists():
        raise FileNotFoundError(f"Agent instructions file not found: {file_path}")
    return file_path.read_text(encoding="utf-8").strip()


async def _load_evolution_skills() -> tuple[str, str, list[Skill]]:
    skills_dir = _get_evolution_skill_dir()
    skills = {
        skill.frontmatter.name: skill
        for skill in await FileSkillsSource(skills_dir).get_skills()
    }
    if not {"conversation", "evaluation-cases"}.issubset(skills):
        raise RuntimeError("The Evolution Agent requires conversation and evaluation-cases skills")

    conversation = skills.pop("conversation")
    evaluation = skills.pop("evaluation-cases")
    # Workflow rules are trusted container assets, not tool output.
    conversation_instructions = [conversation.content]
    resources = {resource.name.replace("\\", "/"): resource for resource in conversation.resources}
    for name in ("references/issue-routing.md", "references/issue-format.md"):
        if name not in resources:
            raise RuntimeError(f"Conversation skill resource is missing: {name}")
        content = await resources[name].read()
        if not isinstance(content, str) or not content.strip():
            raise RuntimeError(f"Conversation skill resource is not text: {name}")
        conversation_instructions.append(content)
    return "\n\n".join(conversation_instructions), evaluation.content, list(skills.values())


async def main() -> None:
    """Start the hosted Chatbot Evolution Agent as an HTTP server."""
    await app_config.init()
    candidate_endpoint = os.environ.get("CANDIDATE_APPCONFIG_ENDPOINT")
    if not candidate_endpoint:
        raise RuntimeError(
            "CANDIDATE_APPCONFIG_ENDPOINT is required in the agent environment."
        )
    candidate_config = await app_config.load(candidate_endpoint)

    agent_client = get_agent_client()
    agent_client.function_invocation_configuration["max_iterations"] = (
        MAX_TOOL_CALL_ITERATIONS
    )

    agent_dir = Path(__file__).parent
    conversation_instructions, evaluation_instructions, paired_skills = await _load_evolution_skills()
    routing_instructions = _load_instructions(agent_dir / "instruction.md")
    with open(agent_dir / "agent.yaml", encoding="utf-8") as f:
        agent_config = yaml.safe_load(f)
    agent_name = agent_config["name"]

    agent_version = os.environ.get("APP_VERSION")
    agent_id = f"{agent_name}:{agent_version}" if agent_version else agent_name

    # Tools.
    monitor_tools = MonitorTools()
    conversation_tools = ConversationTools()
    candidate_project_client = create_project_client(candidate_config.get)
    candidate_chat_service = ChatService(
        settings=candidate_config.get,
        project_client=candidate_project_client,
    )
    prod_project_client = get_project_client()
    prod_chat_service = ChatService(
        project_client=prod_project_client,
    )
    chatagent_tools = ChatAgentTools(
        candidate_chat_service=candidate_chat_service,
        prod_chat_service=prod_chat_service,
    )
    knowledge_tools = KnowledgeTools(
        settings=candidate_config.get,
        search_client=SearchClient(candidate_config.get),
        blob_client=create_blob_service_client(candidate_config.get),
    )
    identity_tools = IdentityTools()
    web_search_tool = create_web_search_tool(agent_client)

    tools = [
        monitor_tools.fetch_chat_trace,
        conversation_tools.resolve_conversation_by_trace_id,
        conversation_tools.fetch_conversation,
        knowledge_tools.list_knowledge_sources,
        knowledge_tools.resolve_kb_source,
        knowledge_tools.search_knowledge_base,
        knowledge_tools.read_knowledge,
        knowledge_tools.update_knowledge,
        chatagent_tools.chat,
        identity_tools.resolve_microsoft_users,
        web_search_tool,
        create_ado_issue,
    ]

    # GitHub MCP tool with write access for remediation issues and comments.
    try:
        github_mcp_tool = await create_github_mcp_tool(
            readonly=False,
            extra_allowed_tools=("add_issue_comment", "issue_write"),
        )
        tools.append(github_mcp_tool)
    except Exception:
        logger.exception("create_github_mcp_tool failed to initialize, skipped")

    # ADO work-item tools.
    try:
        ado_mcp_tool = await create_evolution_ado_mcp_tool()
        tools.append(ado_mcp_tool)
    except Exception:
        logger.exception(
            "create_evolution_ado_mcp_tool failed to initialize, skipped"
        )

    # Compaction provider — compact history before and after each turn.
    compaction_provider = CompactionProvider(
        before_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=2),
        after_strategy=ToolResultCompactionStrategy(keep_last_tool_call_groups=1),
    )

    context_providers = [SkillsProvider(paired_skills), compaction_provider]

    judge_model = cfg("AZURE_EVALUATION_MODEL_NAME") or cfg("AI_FOUNDRY_AGENT_COMPLETION_MODEL")
    if not judge_model:
        raise ValueError("Configure AZURE_EVALUATION_MODEL_NAME or AI_FOUNDRY_AGENT_COMPLETION_MODEL")
    options: OpenAIChatOptions[None] = {
        "max_tool_calls": MAX_TOOL_CALLS_PER_TURN,
        "include": ["web_search_call.action.sources"],
    }
    reasoning_effort = cfg("AI_FOUNDRY_AGENT_REASONING_EFFORT")
    if reasoning_effort:
        effort = TypeAdapter(Literal["none", "low", "medium", "high", "xhigh"]).validate_python(reasoning_effort)
        options["reasoning"] = {"effort": effort}
    async with (
        httpx.AsyncClient(timeout=5.0) as github,
        prod_project_client.get_openai_client() as judge_client,
    ):
        evaluator = EvaluationCasesSkill(
            KnowledgeService().retrieve,
            create_judge(judge_client, judge_model, evaluation_instructions),
            partial(check_github_history, github),
        )
        agent = Agent(
            agent_client,
            name=agent_name,
            id=agent_id,
            instructions=f"{routing_instructions}\n\n{conversation_instructions}",
            tools=tools,
            context_providers=context_providers,
            middleware=[
                EvolutionSkillRouter(evaluator.evaluate_case),
                ToolInputSanitizationMiddleware(),
                EvolutionWritePolicyMiddleware(),
                ToolOutputSecurityMiddleware(),
            ],
            default_options=options,
        )
        await ResponsesHostServer(agent).run_async()


if __name__ == "__main__":
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        stream=sys.stdout,
    )
    for noisy_logger in [
        "azure.core.pipeline.policies.http_logging_policy",
        "azure.cosmos._cosmos_http_logging_policy",
        "azure.monitor.opentelemetry.exporter",
        "uvicorn.access",
        "uvicorn",
    ]:
        logging.getLogger(noisy_logger).setLevel(logging.WARNING)
    install_log_sanitization()

    # Re-use the project_client init pattern so cold-start failures surface
    # before the server starts accepting traffic.
    _ = get_project_client

    logger.info("Chatbot evolution agent container starting...")
    asyncio.run(main())
