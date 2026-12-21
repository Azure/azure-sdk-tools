"""Data models for the chat (QA) scenario.

Aligned with the Azure SDK QA Bot Agent TypeSpec definitions.
See: tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tsp/models.tsp
"""

from __future__ import annotations

from enum import Enum
from typing import Literal
from pydantic import BaseModel, ConfigDict, Field
from config.tenant_config import TenantID
from models.conversation import ConversationType, Role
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


# ===== Evidence Assessment Models =====

AspectValue = Literal["pass", "limited", "fail"]


class ProvisionalBand(str, Enum):
    """Evidence band derived from five aspect ratings, not a calibrated probability."""

    High = "High"
    Medium = "Medium"
    Low = "Low"


class AspectResult(BaseModel):
    """Single evidence aspect rating paired with a one-line explanation."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    value: AspectValue
    reason: str = Field(
        description="One short, single-line sentence identifying the evidence or gap behind this value.",
    )


class EvidenceAspects(BaseModel):
    """All five evidence assessment aspects for a generated answer."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    support: AspectResult
    fit: AspectResult
    source_quality: AspectResult
    consistency: AspectResult
    coverage: AspectResult

    def items(self) -> tuple[tuple[str, AspectResult], ...]:
        """Return ordered ``(aspect_name, AspectResult)`` pairs."""
        return (
            ("support", self.support),
            ("fit", self.fit),
            ("source_quality", self.source_quality),
            ("consistency", self.consistency),
            ("coverage", self.coverage),
        )


class EvidenceAssessment(BaseModel):
    """Assessment metadata returned alongside the processed chat answer."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    aspects: EvidenceAspects
    provisional_band: ProvisionalBand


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
