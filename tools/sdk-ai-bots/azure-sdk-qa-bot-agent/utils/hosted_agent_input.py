"""Shared Responses input parsing for agents invoked by Chat Service."""

from agent_framework_foundry_hosting import ParsedHostedAgentRequest
from agent_framework_foundry_hosting_responses import ResponsesRequest

from utils.azure_ai_foundry import AgentOptions

_ALLOWED_INPUT_ROLES = frozenset({"assistant", "system", "user"})
_ALLOWED_CONTENT_TYPES = frozenset({"data", "text", "uri"})
_ALLOWED_URI_SCHEMES = frozenset({"data", "https"})


def parse_chat_service_input(
    request: ResponsesRequest,
) -> ParsedHostedAgentRequest[AgentOptions]:
    """Accept the service's tenant context, replay history, text, and images."""
    options: AgentOptions = {}
    return ParsedHostedAgentRequest[AgentOptions](
        messages=request.get_input_messages(
            allowed_roles=_ALLOWED_INPUT_ROLES,
            allowed_content_types=_ALLOWED_CONTENT_TYPES,
            allowed_uri_schemes=_ALLOWED_URI_SCHEMES,
        ),
        options=options,
    )
