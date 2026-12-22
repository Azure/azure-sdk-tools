"""Conversation models for Cosmos DB mapping."""

from __future__ import annotations

from datetime import datetime
from enum import Enum

from pydantic import BaseModel, Field


class Role(str, Enum):
    """Message roles in the conversation."""

    User = "user"
    Assistant = "assistant"
    System = "system"
    Developer = "developer"


class ConversationType(str, Enum):
    teams_channel = "teams_channel"


class ConversationDocumentType(str, Enum):
    mapping = "conversation_mapping"
    message = "conversation_message"
    turn_state = "conversation_turn_state"


class ConversationPartitionPrefix(str, Enum):
    channel = "channel"


class ConversationMessage(BaseModel):
    id: str  # Message ID from Teams
    tenant_id: str | None = None  # Tenant ID
    sender_role: Role  # Message sender role
    sender_id: str  # User ID
    sender_name: str  # Display name
    content: str  # Message content
    created_at: datetime  # UTC datetime
    conversation_id: str | None = None  # Customer Conversation ID
    conversation_type: ConversationType | None = None  # Customer Conversation Type
    trace_id: str | None = None  # OTel trace id of the turn (bot messages only)
    should_reply: bool | None = (
        None  # Whether the message passed intention recognition (in bot scope)
    )
    is_trusted_team_member: bool = False
    extra_info: ConversationMessageExtraInfo | None = (
        None  # Any additional info(channel_id, etc.)
    )


class ConversationMessageExtraInfo(BaseModel):
    channel_id: str | None = None
    message_link: str | None = None


class ConversationMappingItem(BaseModel):
    id: str
    customer_conversation_id: str
    mapping_key: str
    agent_conversation_id: str
    last_response_id: str | None = None
    agent_session_id: str | None = None
    conversation_type: ConversationType | None = None
    document_type: ConversationDocumentType = Field(
        default=ConversationDocumentType.mapping
    )


class ConversationMessageItem(ConversationMessage):
    conversation_partition: str
    document_type: ConversationDocumentType = Field(
        default=ConversationDocumentType.message
    )


class ConversationTurnState(BaseModel):
    """Track concurrent turns and the transition to serialized hosted history."""

    id: str
    mapping_key: str
    serialize_turns: bool = False
    active_turns: dict[str, float] = Field(default_factory=dict)
    etag: str | None = Field(default=None, alias="_etag", exclude=True)
    document_type: ConversationDocumentType = ConversationDocumentType.turn_state


class SaveConversationMessageResponse(BaseModel):
    pass


class BotAnswerVerdict(str, Enum):
    """The LLM's judgement of a bot answer's correctness."""

    Correct = "correct"
    Incorrect = "incorrect"
    Unknown = "unknown"
