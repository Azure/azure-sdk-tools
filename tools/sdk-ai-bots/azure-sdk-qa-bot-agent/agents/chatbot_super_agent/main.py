"""Teams entry point for the Chatbot Super Agent pilot."""

import asyncio
import logging
import os
import re
from functools import partial
from pathlib import Path
from uuid import UUID

from azure.ai.agentserver.activity import ActivityAgentServerHost
from azure.ai.agentserver.core import configure_observability
from azure.ai.projects.aio import AIProjectClient
from azure.core.exceptions import AzureError
from azure.identity.aio import DefaultAzureCredential
from microsoft_agents.activity import Activity
from microsoft_agents.hosting.core import TurnContext, TurnState
from openai import AsyncOpenAI, OpenAIError

logger = logging.getLogger(__name__)
MAX_MESSAGE_CHARS = 4000
MODEL_TIMEOUT_SECONDS = 30
MODEL_ERROR = "I couldn't generate a reply. Please try again with a short, non-sensitive question."


def is_pilot_message(activity: Activity, tenant: str, users: set[str]) -> bool:
    """Authorize the Teams sender and reply destination before any model call."""
    conversation = activity.conversation
    sender = activity.from_property
    recipient = activity.recipient
    if (
        activity.type != "message"
        or not activity.channel_id
        or activity.channel_id.channel != "msteams"
        or not conversation
        or (conversation.tenant_id or "").lower() != tenant
        or not sender
        or (sender.aad_object_id or "").lower() not in users
        or not recipient
        or not recipient.id
        or not re.fullmatch(r"https://smba\.trafficmanager\.net/[\w./-]*", activity.service_url or "")
    ):
        return False

    if conversation.conversation_type == "personal":
        return True
    return conversation.conversation_type in ("groupChat", "channel") and any(
        mention.mentioned and mention.mentioned.id == recipient.id
        for mention in activity.get_mentions()
    )


def build_host(client: AsyncOpenAI, model: str) -> ActivityAgentServerHost:
    tenant = str(UUID(os.environ["TEAMS_TENANT_ID"]))
    users = {str(UUID(value.strip())) for value in os.environ["TEAMS_PILOT_USER_IDS"].split(",")}
    instructions = Path(__file__).with_name("instruction.md").read_text(encoding="utf-8")
    host = ActivityAgentServerHost(
        digital_worker=True,
        configure_observability=partial(
            configure_observability,
            instrumentation_options={"openai_agents": {"enabled": False}},
        ),
    )
    app = host.agent_app
    # The SDK starts typing before evaluating routes, including for ignored messages.
    app.options.start_typing_timer = False

    @app.error
    async def on_error(_context: TurnContext, error: Exception) -> None:
        # Do not retry an ambiguous delivery or expose SDK exception payloads.
        logger.error("Teams turn failed: %s", type(error).__name__)

    async def respond(context: TurnContext, _state: TurnState) -> None:
        if not is_pilot_message(context.activity, tenant, users):
            return

        text = (context.activity.text or "").strip()
        if not text:
            reply = "Please send a text question about the chatbot."
        elif len(text) > MAX_MESSAGE_CHARS:
            reply = f"Please shorten your question to {MAX_MESSAGE_CHARS} characters or fewer."
        else:
            reply = MODEL_ERROR
            try:
                async with asyncio.timeout(MODEL_TIMEOUT_SECONDS):
                    response = await client.responses.create(
                        model=model,
                        instructions=instructions,
                        input=[{"role": "user", "content": text}],
                        max_output_tokens=512,
                        store=False,
                    )
                if response.status == "completed" and response.output_text.strip():
                    reply = response.output_text.strip()
                else:
                    logger.warning("No complete model reply: %s", response.status)
            except (OpenAIError, AzureError, TimeoutError) as error:
                logger.error("Model request failed: %s", type(error).__name__)

        await context.send_activity(Activity(type="message", text=reply, text_format="plain"))

    # The SDK logs the message text if no route matches.
    app.add_route(lambda _context: True, respond)
    return host


async def main() -> None:
    endpoint = os.environ.get("FOUNDRY_PROJECT_ENDPOINT") or os.environ["AZURE_AI_PROJECT_ENDPOINT"]
    model = os.environ["AZURE_AI_MODEL_DEPLOYMENT_NAME"].strip()
    if not model or not re.fullmatch(r"https://[\w-]+\.services\.ai\.azure\.com/api/projects/[\w.-]+/?", endpoint):
        raise ValueError("Configure a valid Foundry project endpoint and model deployment name.")

    async with (
        DefaultAzureCredential() as credential,
        AIProjectClient(endpoint=endpoint, credential=credential) as project,
        project.get_openai_client(max_retries=0) as client,
    ):
        host = build_host(client, model)
        await host.run_async(host="0.0.0.0" if host.config.is_hosted else "127.0.0.1")


if __name__ == "__main__":
    asyncio.run(main())
