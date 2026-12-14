"""Data models for the chat (QA) scenario.

Aligned with the Azure SDK QA Bot Agent TypeSpec definitions.
See: tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tsp/models.tsp
"""

from __future__ import annotations

from enum import Enum
from pydantic import BaseModel, ConfigDict, Field
from config.tenant_config import TenantID
from models.conversation import ConversationType, Role
from models.evidence_assessment import EvidenceAspects, EvidenceAssessment
from models.knowledge import Reference
from models.identity import TeamsMention

# ===== Enumerations =====


class AdditionalInfoType(str, Enum):
    """Types of additional information."""

    Link = "link"
    Image = "image"
    Text = "text"


class ConversationItemType(str, Enum):
    """Item types accepted by the conversations.items.create API."""

    message = "message"


class AgentReferenceType(str, Enum):
    """Type discriminator for an agent_reference body."""

    agent_reference = "agent_reference"


# ===== Message Models =====


class Message(BaseModel):
    """A message in the conversation."""

    id: str | None = None
    role: Role
    content: str
    user_name: str | None = None
    user_id: str | None = None


class ConversationItem(BaseModel):
    """Typed payload for a single conversations.items.create entry."""

    type: ConversationItemType = ConversationItemType.message
    role: Role
    content: str
    user_id: str | None = None
    user_name: str | None = None


class AdditionalInfo(BaseModel):
    """Additional information to provide to the agent."""

    type: AdditionalInfoType
    content: str
    link: str | None = None


# ===== Request/Response Models =====


class ChatRequest(BaseModel):
    """Request for chat completion."""

    tenant_id: TenantID
    channel_name: str | None = None
    conversation_id: str | None = None
    conversation_type: ConversationType | None = None
    message: Message
    with_full_context: bool | None = False
    additional_infos: list[AdditionalInfo] | None = None
    is_direct_mention: bool = False


class ChatResponse(BaseModel):
    """Response from chat completion."""

    id: str
    answer: str
    has_result: bool
    references: list[Reference] | None = None
    full_context: str | None = None
    route_tenant: TenantID | None = Field(
        default=None,
        description="Deprecated: use route_channel_name and route_channel_link instead.",
    )
    route_channel_name: str | None = None
    route_channel_link: str | None = None
    agent_conversation_id: str | None = None
    trace_id: str | None = None
    assessment: EvidenceAssessment | None = None
    suppress_reply: bool = False
    mentions: list[TeamsMention] | None = None
    agent_name: str | None = None


class ChatAgentReference(BaseModel):
    """Reference item in the hosted chat agent's structured output."""

    title: str
    link: str


class ChatAgentOutput(BaseModel):
    """Structured output returned by the hosted chat agent."""

    model_config = ConfigDict(extra="forbid")

    answer: str
    references: list[ChatAgentReference]
    aspects: EvidenceAspects | None = None
