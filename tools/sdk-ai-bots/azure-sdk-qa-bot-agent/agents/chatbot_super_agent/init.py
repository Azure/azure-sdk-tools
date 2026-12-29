"""Teams entry point for the Chatbot Super Agent."""

import asyncio
import hashlib
import logging
import os
import re
from contextlib import AsyncExitStack
from dataclasses import dataclass
from datetime import timedelta
from pathlib import Path
from typing import Any, TypedDict
from uuid import UUID

from azure.ai.agentserver.activity import ActivityAgentServerHost, get_hosted_agent_env
from azure.ai.agentserver.core.tasks import (
    TaskCancelled,
    TaskConflictError,
    TaskContext,
    TaskDeferred,
    TaskFailed,
    set_resilient_tasks_enabled,
    task,
)
from azure.ai.projects.aio import AIProjectClient
from azure.core.exceptions import AzureError
from azure.identity.aio import DefaultAzureCredential
from microsoft_agents.activity import Activity, load_configuration_from_env
from microsoft_agents.authentication.msal import MsalConnectionManager
from microsoft_agents.hosting.core import (
    AgentApplication,
    Authorization,
    HttpAdapterBase,
    MemoryStorage,
    RestChannelServiceClientFactory,
    TurnContext,
    TurnState,
)
from microsoft_agents.hosting.core.app import ProactiveOptions
from microsoft_agents.hosting.core.app.proactive import Conversation
from openai import AsyncOpenAI, OpenAIError

if __package__:
    from .evolution_tool import EvolutionAgentTool
else:
    from evolution_tool import EvolutionAgentTool

logger = logging.getLogger(__name__)
MAX_MESSAGE_CHARS = 4000
MODEL_TIMEOUT_SECONDS = 30
FOREGROUND_WAIT_SECONDS = 5
MODEL_ERROR = "I couldn't generate a triage suggestion. Please try again with a short, non-sensitive summary."
TASK_ERROR = "I couldn't complete that request. Please try again."
TASK_ACKNOWLEDGEMENT = "I'm working on this and will reply here when it's ready."
LONG_RUNNING_COMMAND = "long-running-probe"
LONG_RUNNING_PHASE_SECONDS = 25
LONG_RUNNING_PHASES = ("Analyze synthetic case", "Validate synthetic fix", "Summarize result")
_completion_notifications: set[asyncio.Task[None]] = set()


class SuperAgentTaskInput(TypedDict):
    text: str
    conversation: dict[str, object]


class SuperAgentTaskOutput(TypedDict):
    message: str


@dataclass(frozen=True)
class _TaskRuntime:
    client: AsyncOpenAI
    model: str
    instructions: str
    app: AgentApplication[TurnState]
    adapter: HttpAdapterBase
    evolution_tool: EvolutionAgentTool | None = None


# Host startup configures this before the resilient task manager starts recovery.
_task_runtime: _TaskRuntime | None = None

set_resilient_tasks_enabled(True)


async def _run_super_agent_task(
    ctx: TaskContext[SuperAgentTaskInput],
    runtime: _TaskRuntime,
    phase_seconds: int,
) -> SuperAgentTaskOutput:
    text = ctx.input["text"]
    result: SuperAgentTaskOutput
    if text.lower() == LONG_RUNNING_COMMAND:
        for phase in LONG_RUNNING_PHASES:
            for _ in range(phase_seconds):
                if ctx.shutdown.is_set():
                    return await ctx.exit_for_recovery()
                await asyncio.sleep(1)
            logger.info("Long-running task completed phase: %s", phase)
        result = {"message": "All three synthetic phases completed."}
    else:
        if ctx.shutdown.is_set():
            return await ctx.exit_for_recovery()

        result = {"message": MODEL_ERROR}
        try:
            request: dict[str, Any] = {
                "model": runtime.model,
                "instructions": runtime.instructions,
                "input": [{"role": "user", "content": text}],
                "max_output_tokens": 512,
                "store": False,
            }
            if runtime.evolution_tool is not None:
                request["tools"] = [runtime.evolution_tool.definition]
            async with asyncio.timeout(MODEL_TIMEOUT_SECONDS):
                response = await runtime.client.responses.create(**request)
            record_id = (
                runtime.evolution_tool.selected_record_id(response, text)
                if runtime.evolution_tool is not None
                else None
            )
            if record_id is not None and runtime.evolution_tool is not None:
                result = {
                    "message": await runtime.evolution_tool.analyze_chatbot_case(
                        ctx,
                        record_id,
                    )
                }
            elif response.status == "completed" and response.output_text.strip():
                result = {"message": response.output_text.strip()}
            else:
                logger.warning("No complete model reply: %s", response.status)
        except (OpenAIError, AzureError, TimeoutError) as error:
            logger.warning("Triage request failed: %s", type(error).__name__)

    if ctx.shutdown.is_set():
        return await ctx.exit_for_recovery()
    if ctx.entry_mode == "recovered":
        conversation = Conversation.from_json_to_store_item(ctx.input["conversation"])
        conversation.validate()
        await _send_task_result(result, runtime, conversation)
    return result


@task(
    name="chatbot-super-agent-message",
    timeout=timedelta(minutes=15),
)
async def run_super_agent_task(
    ctx: TaskContext[SuperAgentTaskInput],
) -> SuperAgentTaskOutput:
    """Process an accepted Teams message through the resilient task runtime."""
    if _task_runtime is None:
        raise RuntimeError("The Chatbot Super Agent task runtime is not configured.")
    return await _run_super_agent_task(ctx, _task_runtime, LONG_RUNNING_PHASE_SECONDS)


async def _notify_task_completion(
    completion: asyncio.Task[SuperAgentTaskOutput],
    runtime: _TaskRuntime,
    conversation: Conversation,
) -> None:
    result: SuperAgentTaskOutput
    try:
        result = await completion
    except TaskDeferred:
        logger.info("Task deferred for recovery.")
        return
    except (TaskCancelled, TaskFailed) as error:
        logger.warning("Task ended with %s", type(error).__name__)
        result = {"message": TASK_ERROR}
    except Exception as error:
        logger.error("Task failed unexpectedly: %s", type(error).__name__)
        result = {"message": TASK_ERROR}

    try:
        await _send_task_result(result, runtime, conversation)
    except Exception as error:
        logger.error("Task completion delivery failed: %s", type(error).__name__)


async def _send_task_result(
    result: SuperAgentTaskOutput,
    runtime: _TaskRuntime,
    conversation: Conversation,
) -> None:
    await _send_proactive_message(result["message"], runtime, conversation)


async def _send_proactive_message(
    message: str,
    runtime: _TaskRuntime,
    conversation: Conversation,
) -> None:
    await runtime.app.proactive.send_activity(
        runtime.adapter,
        conversation,
        Activity(
            type="message",
            text=message,
            text_format="plain",
        ),
    )


def _schedule_completion_notification(
    completion: asyncio.Task[SuperAgentTaskOutput],
    runtime: _TaskRuntime,
    conversation: Conversation,
) -> None:
    notification = asyncio.create_task(
        _notify_task_completion(completion, runtime, conversation)
    )
    # asyncio keeps only weak references, so retain the notification until it finishes.
    _completion_notifications.add(notification)
    notification.add_done_callback(_completion_notifications.discard)


def is_pilot_message(activity: Activity, tenant: str, users: set[str]) -> bool:
    """Authorize only allowlisted direct Teams messages."""
    conversation = activity.conversation
    sender = activity.from_property
    recipient = activity.recipient
    return (
        activity.type == "message"
        and activity.channel_id is not None
        and activity.channel_id.channel == "msteams"
        and conversation is not None
        and conversation.conversation_type == "personal"
        and (conversation.tenant_id or "").lower() == tenant
        and sender is not None
        and (sender.aad_object_id or "").lower() in users
        and recipient is not None
        and bool(recipient.id)
        and re.fullmatch(r"https://smba\.trafficmanager\.net/[\w./-]*", activity.service_url or "") is not None
    )


def build_host(
    client: AsyncOpenAI,
    model: str,
    *,
    evolution_tool: EvolutionAgentTool | None = None,
) -> ActivityAgentServerHost:
    global _task_runtime

    tenant = str(UUID(os.environ["TEAMS_TENANT_ID"]))
    users = {str(UUID(value.strip())) for value in os.environ["TEAMS_PILOT_USER_IDS"].split(",")}
    instructions = Path(__file__).with_name("instruction.md").read_text(encoding="utf-8")
    # The SDK's ingress INFO logs and default traces include Teams identifiers.
    logging.getLogger("azure.ai.agentserver.activity.host").setLevel(logging.WARNING)
    config = load_configuration_from_env(get_hosted_agent_env())
    storage = MemoryStorage()
    connection_manager = MsalConnectionManager(**config)
    adapter = HttpAdapterBase(
        channel_service_client_factory=RestChannelServiceClientFactory(connection_manager)
    )
    authorization = Authorization(storage, connection_manager, **config)
    app = AgentApplication[TurnState](
        storage=storage,
        adapter=adapter,
        authorization=authorization,
        proactive=ProactiveOptions(),
        **config,
    )
    runtime = _TaskRuntime(
        client=client,
        model=model,
        instructions=instructions,
        app=app,
        adapter=adapter,
        evolution_tool=evolution_tool,
    )
    _task_runtime = runtime
    host = ActivityAgentServerHost(
        agent_app=app,
        configure_observability=None,
    )
    # The SDK starts typing before evaluating routes, including for ignored messages.
    app.options.start_typing_timer = False

    @app.error
    async def on_error(_context: TurnContext, error: Exception) -> None:
        # Do not retry an ambiguous delivery or expose SDK exception payloads.
        logger.error("Teams turn failed: %s", type(error).__name__)

    async def respond(context: TurnContext, _state: TurnState) -> None:
        activity = context.activity
        if not is_pilot_message(activity, tenant, users):
            return

        text = (activity.text or "").strip()
        if not text:
            reply = "Please send a short, non-sensitive summary of the chatbot problem."
        elif len(text) > MAX_MESSAGE_CHARS:
            reply = f"Please shorten your message to {MAX_MESSAGE_CHARS} characters or fewer."
        else:
            conversation = Conversation.from_turn_context(context)
            conversation.validate()
            activity_id = activity.id or ""
            task_id = "teams-" + hashlib.sha256(
                f"{conversation.conversation_reference.conversation.id}:{activity_id}".encode("utf-8")
            ).hexdigest()[:32]
            try:
                run = await run_super_agent_task.start(
                    task_id=task_id,
                    input={
                        "text": text,
                        "conversation": conversation.store_item_to_json(),
                    },
                )
            except TaskConflictError:
                reply = "I'm already working on this request."
            else:
                logger.info("Started resilient task: %s", run.task_id)
                completion = asyncio.create_task(run.result())
                try:
                    async with asyncio.timeout(FOREGROUND_WAIT_SECONDS):
                        # The timeout governs this Teams turn, not the resilient task.
                        result = await asyncio.shield(completion)
                    reply = result["message"]
                except TimeoutError:
                    try:
                        await _send_proactive_message(
                            TASK_ACKNOWLEDGEMENT,
                            runtime,
                            conversation,
                        )
                    finally:
                        _schedule_completion_notification(
                            completion,
                            runtime,
                            conversation,
                        )
                    return
                except asyncio.CancelledError:
                    _schedule_completion_notification(
                        completion,
                        runtime,
                        conversation,
                    )
                    raise
                except TaskDeferred:
                    await _send_proactive_message(
                        TASK_ACKNOWLEDGEMENT,
                        runtime,
                        conversation,
                    )
                    return
                except (TaskCancelled, TaskFailed) as error:
                    logger.warning("Task ended with %s", type(error).__name__)
                    reply = TASK_ERROR
        await context.send_activity(Activity(type="message", text=reply, text_format="plain"))

    # The SDK logs the message text if no route matches.
    app.add_route(lambda _context: True, respond)
    return host


async def _resolve_evolution_agent_reference(
    project: AIProjectClient,
    agent_name: str,
    agent_version: str | None,
) -> dict[str, str]:
    if agent_version:
        agent = await project.agents.get_version(agent_name, agent_version)
    else:
        details = await project.agents.get(agent_name)
        agent = details.versions.latest if details else None
    if agent is None:
        raise RuntimeError("The configured Evolution Agent was not found.")
    return {
        "type": "agent_reference",
        "name": agent.name,
        "version": agent.version,
    }


async def main() -> None:
    logging.basicConfig(level=logging.INFO)
    endpoint = os.environ.get("FOUNDRY_PROJECT_ENDPOINT") or os.environ["AZURE_AI_PROJECT_ENDPOINT"]
    model = os.environ["AZURE_AI_MODEL_DEPLOYMENT_NAME"].strip()
    if not model or not re.fullmatch(r"https://[\w-]+\.services\.ai\.azure\.com/api/projects/[\w.-]+/?", endpoint):
        raise ValueError("Configure a valid Foundry project endpoint and model deployment name.")

    evolution_enabled = os.environ.get("EVOLUTION_DEMO_ENABLED", "false").strip().lower() == "true"
    async with DefaultAzureCredential() as credential, AsyncExitStack() as stack:
        project = await stack.enter_async_context(
            AIProjectClient(endpoint=endpoint, credential=credential)
        )
        client = await stack.enter_async_context(
            project.get_openai_client(max_retries=0)
        )
        evolution_tool: EvolutionAgentTool | None = None
        if evolution_enabled:
            evolution_endpoint = os.environ["EVOLUTION_PROJECT_ENDPOINT"].strip()
            evolution_agent_name = os.environ["EVOLUTION_AGENT_NAME"].strip()
            evolution_agent_version = os.environ.get("EVOLUTION_AGENT_VERSION", "").strip() or None
            if (
                not evolution_agent_name
                or not re.fullmatch(
                    r"https://[\w-]+\.services\.ai\.azure\.com/api/projects/[\w.-]+/?",
                    evolution_endpoint,
                )
            ):
                raise ValueError("Configure a valid Evolution Agent project and name.")
            evolution_project = await stack.enter_async_context(
                AIProjectClient(endpoint=evolution_endpoint, credential=credential)
            )
            evolution_agent_reference = await _resolve_evolution_agent_reference(
                evolution_project,
                evolution_agent_name,
                evolution_agent_version,
            )
            evolution_client = await stack.enter_async_context(
                evolution_project.get_openai_client(
                    agent_name=evolution_agent_name,
                    max_retries=0,
                )
            )
            evolution_tool = EvolutionAgentTool(
                client=evolution_client,
                agent_reference=evolution_agent_reference,
            )

        host = build_host(
            client,
            model,
            evolution_tool=evolution_tool,
        )
        await host.run_async(host="0.0.0.0" if host.config.is_hosted else "127.0.0.1")


if __name__ == "__main__":
    asyncio.run(main())
