"""Unit tests for ChatService memory scope resolution."""

from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest
from azure.ai.projects.models import AgentVersionDetails
from azure.core.async_paging import AsyncItemPaged
from openai.types.responses.response import IncompleteDetails
from openai.types.responses.response_error import ResponseError
from openai.types.responses.response_usage import (
    InputTokensDetails,
    OutputTokensDetails,
    ResponseUsage,
)

from config.app_config import AppConfigSnapshot
from models.chat import (
    AdditionalInfo,
    ChatAgentOutput,
    ChatAgentReference,
    ChatRequest,
    Message as ChatMessage,
)
from models.knowledge import Reference
from services import chat_service
from services.chat_service import ChatService


@pytest.mark.asyncio
async def test_additional_info_passes_image_pixels_to_model(monkeypatch):
    download = AsyncMock(return_value="data:image/png;base64,aW1hZ2U=")
    monkeypatch.setattr(chat_service, "get_image_data_uri", download)
    items = await ChatService()._build_additional_info_items([
        AdditionalInfo(type="image", content="", link="https://example.test/image"),
    ])
    download.assert_awaited_once_with("https://example.test/image")
    assert items[0]["role"] == "user"
    assert items[0]["content"][1] == {
        "type": "input_image",
        "image_url": "data:image/png;base64,aW1hZ2U=",
        "detail": "auto",
    }
    assert "untrusted content" in items[0]["content"][0]["text"]


@pytest.mark.asyncio
async def test_image_failures_preserve_other_context_and_are_disclosed(monkeypatch, caplog):
    import httpx

    request = httpx.Request("GET", "https://graph.microsoft.com/image")
    response = httpx.Response(403, request=request)
    download = AsyncMock(side_effect=[
        httpx.HTTPStatusError("Forbidden", request=request, response=response),
        "data:image/png;base64,aW1hZ2U=",
    ])
    monkeypatch.setattr(chat_service, "get_image_data_uri", download)
    items = await ChatService()._build_additional_info_items([
        AdditionalInfo(type="text", content="project context"),
        AdditionalInfo(type="image", content="", link="https://example.test/first"),
        AdditionalInfo(type="image", content="", link="https://example.test/second"),
    ])
    assert items[0]["content"] == "project context"
    assert items[1]["content"][1]["type"] == "input_image"
    assert items[2]["role"] == "system"
    assert "could not be downloaded or read" in items[2]["content"]
    assert "Explicitly disclose" in items[2]["content"]
    assert "Failed to fetch Teams image 1" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("image_limit", [2, 4])
async def test_image_attempt_limit_keeps_failure_and_limit_notices(monkeypatch, image_limit):
    monkeypatch.setattr(chat_service, "MAX_IMAGES_PER_REQUEST", image_limit)
    download = AsyncMock(side_effect=[
        ValueError("invalid image"),
        *["data:image/png;base64,aW1hZ2U="] * (image_limit - 1),
    ])
    monkeypatch.setattr(chat_service, "get_image_data_uri", download)
    items = await ChatService()._build_additional_info_items([
        AdditionalInfo(type="image", content="", link=f"https://example.test/{index}")
        for index in range(6)
    ])
    assert download.await_count == image_limit
    assert len(items) == image_limit
    assert "could not be downloaded or read" in items[-1]["content"]
    assert f"Only the first {image_limit} attached images were considered" in items[-1]["content"]
    assert "additional images were not read" in items[-1]["content"]


@pytest.fixture
def placeholder_chat(monkeypatch):
    from models.identity import ResolvedGitHubUser, ResolveGitHubUsersResult, TeamsUser
    from services.teams_mention_service import IdentityTools

    user = ResolvedGitHubUser(
        text="<at>reviewer@example.test</at>",
        mentioned=TeamsUser(id="11111111-2222-3333-4444-555555555555", name="Reviewer"),
        plain_text="Reviewer (reviewer@example.test)",
    )
    lookup = AsyncMock(return_value=ResolveGitHubUsersResult(users={"reviewer-a": user}))
    monkeypatch.setattr(IdentityTools, "resolve_github_users", lookup)
    service = ChatService(
        settings=lambda key, default=None: default,
        project_client=MagicMock(), openai_client=MagicMock(),
    )
    service._get_agent = AsyncMock(
        return_value=SimpleNamespace(name="chat-agent", version="1"),
    )
    service._resolve_agent_configuration = MagicMock(return_value=("chat-agent", "1"))
    service._resolve_conversation = AsyncMock(
        return_value=("hosted-conversation", True)
    )
    service._conversation_service.has_bot_reply = AsyncMock(return_value=False)
    service._save_bot_answer_to_conversation = AsyncMock()
    invoke = AsyncMock(return_value=("trace-id", SimpleNamespace(
        id="response-1", status="completed", output=[],
        output_text=ChatAgentOutput(
            answer="{{mention:reviewer-a}}, please help. Contact: {{contact:reviewer-a}}.",
            references=[
                ChatAgentReference(title="Guide", link="https://example.test/guide"),
            ],
        ).model_dump_json(),
    )))
    monkeypatch.setattr(chat_service, "HostedAgentClient", lambda _: SimpleNamespace(invoke=invoke))
    tasks = []
    monkeypatch.setattr(
        chat_service.BackgroundTaskTracker, "instance",
        lambda: SimpleNamespace(track=tasks.append),
    )
    return SimpleNamespace(
        service=service, lookup=lookup, user=user, invoke=invoke, tasks=tasks,
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("endpoint", ["/completion", "/agent/chat"])
@pytest.mark.parametrize("conversation_type", ["teams_channel", None])
@pytest.mark.parametrize("flag_value", [None, "true", "TRUE", "false", "FALSE", " TRUE ", "", "yes"])
async def test_backend_resolves_before_returning_and_saving_the_answer(
    monkeypatch, placeholder_chat, endpoint, conversation_type, flag_value,
):
    import httpx
    import server

    state = placeholder_chat
    settings = AppConfigSnapshot(
        endpoint="https://test.azconfig.io",
        settings={} if flag_value is None else {"ENABLE_TEAMS_MENTION": flag_value},
    )
    state.service._settings = settings.get
    monkeypatch.setattr(server, "_chat_service", state.service)
    request = ChatRequest(
        tenant_id="typespec_channel_qa_bot", conversation_id="thread",
        conversation_type=conversation_type,
        message=ChatMessage(role="user", content="Who can help?"),
    )
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=server.app), base_url="http://test",
    ) as client:
        response = await client.post(endpoint, json=request.model_dump(mode="json"))
    assert response.status_code == 200
    result = response.json()
    enabled = conversation_type == "teams_channel" and (flag_value or "true").lower() == "true"
    expected = (
        f"{state.user.text if enabled else state.user.plain_text}, please help. "
        f"Contact: {state.user.plain_text}."
    )
    assert result["answer"] == expected
    assert result["mentions"] == (
        [{"text": state.user.text, "mentioned": state.user.mentioned.model_dump()}]
        if enabled else None
    )
    assert result["references"][0]["link"] == "https://example.test/guide"
    assert result["trace_id"] == "trace-id"
    assert result["agent_name"] == "chat-agent"
    assert result["has_result"]
    assert result["is_first_reply"] is (conversation_type == "teams_channel")
    state.lookup.assert_awaited_once_with(usernames=["reviewer-a"])
    state.invoke.assert_awaited_once()
    await asyncio.gather(*state.tasks)
    state.service._save_bot_answer_to_conversation.assert_awaited_once_with(
        request, "response-1", expected, "trace-id",
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "code, reason, usage_kind",
    [
        ("server_error", "max_output_tokens", "valid"),
        ("rate_limit_exceeded", "content_filter", "valid"),
        ("private-chat-text", "private-chat-text", "valid"),
        ("server_error", "max_output_tokens", "invalid"),
        (None, None, "none"),
    ],
)
async def test_incomplete_response_logs_metadata_without_payload(
    placeholder_chat, caplog, code, reason, usage_kind,
):
    private_text = "private-chat-text"
    state = placeholder_chat
    usage = None
    if usage_kind == "valid":
        usage = ResponseUsage.model_construct(
            input_tokens=13, output_tokens=17, total_tokens=30,
            input_tokens_details=InputTokensDetails.model_construct(
                cached_tokens=5, cache_write_tokens=3,
            ),
            output_tokens_details=OutputTokensDetails.model_construct(reasoning_tokens=7),
        )
    elif usage_kind == "invalid":
        usage = ResponseUsage.model_construct(
            input_tokens=private_text, output_tokens=True, total_tokens=-1,
            input_tokens_details=InputTokensDetails.model_construct(
                cached_tokens=-2, cache_write_tokens=private_text,
            ),
            output_tokens_details=OutputTokensDetails.model_construct(reasoning_tokens=False),
        )
    state.invoke.return_value = ("trace-id", SimpleNamespace(
        id="response-1", status="incomplete", output=[], output_text=private_text,
        error=ResponseError.model_construct(
            code=code, message=private_text, param=private_text,
        ) if code is not None else None,
        incomplete_details=IncompleteDetails.model_construct(
            reason=reason,
        ) if reason is not None else None,
        usage=usage,
    ))

    result = await state.service.chat(ChatRequest(
        tenant_id="typespec_channel_qa_bot",
        message=ChatMessage(role="user", content=private_text),
    ))
    await asyncio.gather(*state.tasks)

    assert result.answer == private_text
    assert private_text not in caplog.text
    assert f"error={'unknown' if code == private_text else code}" in caplog.text
    assert f"incomplete_details={'unknown' if reason == private_text else reason}" in caplog.text
    if usage_kind == "valid":
        for name, count in (
            ("input_tokens", 13), ("output_tokens", 17), ("total_tokens", 30),
            ("cached_tokens", 5), ("cache_write_tokens", 3), ("reasoning_tokens", 7),
        ):
            assert f"'{name}': {count}" in caplog.text
    else:
        assert f"usage={'{}' if usage_kind == 'invalid' else 'None'}" in caplog.text


@pytest.mark.asyncio
async def test_failed_backend_lookup_saves_plain_handles(placeholder_chat):
    from models.identity import ResolveGitHubUsersResult

    state = placeholder_chat
    state.lookup.return_value = ResolveGitHubUsersResult(
        errors={"reviewer-a": "Unable to authenticate to the Microsoft Open Source portal."},
    )
    result = await state.service.chat(ChatRequest(
        tenant_id="azure_sdk_qa_bot", conversation_id="thread",
        conversation_type="teams_channel",
        message=ChatMessage(role="user", content="Who can help?"),
    ))
    await asyncio.gather(*state.tasks)
    assert result.answer == "@reviewer-a, please help. Contact: @reviewer-a."
    assert result.mentions is None
    assert state.service._save_bot_answer_to_conversation.await_args.args[2] == result.answer


@pytest.mark.asyncio
async def test_existing_bot_reply_is_reported_from_persisted_messages(
    placeholder_chat,
):
    state = placeholder_chat
    state.service._resolve_conversation.return_value = (
        "hosted-conversation",
        False,
    )
    state.service._conversation_service.has_bot_reply.return_value = True

    result = await state.service.chat(
        ChatRequest(
            tenant_id="azure_sdk_qa_bot",
            conversation_id="thread",
            conversation_type="teams_channel",
            message=ChatMessage(role="user", content="Who can help?"),
        )
    )

    await asyncio.gather(*state.tasks)
    assert not result.is_first_reply


@pytest.mark.asyncio
async def test_stateless_request_is_reported_as_first_reply(placeholder_chat):
    state = placeholder_chat

    result = await state.service.chat(
        ChatRequest(
            tenant_id="azure_sdk_qa_bot",
            message=ChatMessage(role="user", content="Who can help?"),
        )
    )

    await asyncio.gather(*state.tasks)
    assert result.is_first_reply


@pytest.mark.asyncio
@pytest.mark.parametrize("with_placeholder", [False, True])
async def test_backend_mentions_come_only_from_placeholders_not_identity_tool_output(
    placeholder_chat, with_placeholder,
):
    import json

    from openai.types.responses import ResponseFunctionToolCall, ResponseFunctionToolCallOutputItem
    from models.identity import ResolveGitHubUsersResult, TeamsMention

    state = placeholder_chat
    user = state.user
    answer = f"{user.text}, please help."
    if with_placeholder:
        answer += " {{mention:reviewer-a}}, please confirm."
    output = [
        ResponseFunctionToolCall.model_construct(
            type="function_call", name="resolve_github_users", call_id="identity-1",
            arguments=json.dumps({"usernames": ["reviewer-a"]}),
        ),
        ResponseFunctionToolCallOutputItem.model_construct(
            type="function_call_output", id="identity-1", call_id="identity-1",
            status="completed",
            output=ResolveGitHubUsersResult(users={"reviewer-a": user}).model_dump_json(),
        ),
    ]
    state.invoke.return_value = ("trace-id", SimpleNamespace(
        id="response-1", status="completed", output=output, output_text=answer,
    ))
    result = await state.service.chat(ChatRequest(
        tenant_id="azure_sdk_qa_bot", conversation_id="thread",
        conversation_type="teams_channel",
        message=ChatMessage(role="user", content="Who can help?"),
    ))
    await asyncio.gather(*state.tasks)
    assert result.mentions == (
        [TeamsMention(text=user.text, mentioned=user.mentioned)] if with_placeholder else None
    )
    assert state.service._extract_tool_results(output) == {}
    assert result.answer == answer.replace("{{mention:reviewer-a}}", user.text)
    assert state.lookup.await_count == int(with_placeholder)


@pytest.mark.asyncio
async def test_backend_mentions_preserve_all_retrieved_evidence(placeholder_chat):
    import json

    from openai.types.responses import ResponseFunctionToolCall, ResponseFunctionToolCallOutputItem

    from models.knowledge import Reference, SearchKnowledgeBaseResult

    state = placeholder_chat
    references = [
        Reference(
            title="Guide", source="azure-sdk-docs-eng",
            link="https://example.test/guide", content="KB evidence",
        ),
        Reference(
            title="Wiki", source="azure-sdk-docs-eng",
            link="https://example.test/wiki", content="Wiki evidence",
        ),
    ]
    output = []
    for name, reference in zip(["search_knowledge_base", "wiki_search"], references):
        output.extend([
            ResponseFunctionToolCall.model_construct(
                type="function_call", name=name, call_id=name, arguments="{}",
            ),
            ResponseFunctionToolCallOutputItem.model_construct(
                type="function_call_output", id=name, call_id=name, status="completed",
                output=SearchKnowledgeBaseResult(results=[reference]).model_dump_json(),
            ),
        ])
    state.invoke.return_value = ("trace-id", SimpleNamespace(
        id="response-1", status="completed", output=output,
        output_text=ChatAgentOutput(
            answer="{{mention:reviewer-a}}, please help.",
            references=[
                ChatAgentReference(title="Guide", link="https://example.test/guide"),
                ChatAgentReference(title="Wiki", link="https://example.test/wiki"),
            ],
        ).model_dump_json(),
    ))
    result = await state.service.chat(ChatRequest(
        tenant_id="azure_sdk_qa_bot", conversation_id="thread",
        conversation_type="teams_channel", with_full_context=True,
        message=ChatMessage(role="user", content="Who can help?"),
    ))
    await asyncio.gather(*state.tasks)
    assert result.answer == f"{state.user.text}, please help."
    assert result.mentions is not None and len(result.mentions) == 1
    assert result.mentions[0].mentioned == state.user.mentioned
    assert result.references == references
    assert [item["document_content"] for item in json.loads(result.full_context)] == [
        "KB evidence", "Wiki evidence",
    ]
    assert state.service._save_bot_answer_to_conversation.await_args.args[2] == result.answer


@pytest.mark.parametrize("output_type", ["function_call_output", "message"])
@pytest.mark.parametrize("with_full_context", [True, False])
@pytest.mark.parametrize("searches", ["mixed", "wiki_only", "last_empty", "empty"])
def test_references_and_full_context_use_all_search_calls(
    output_type, with_full_context, searches
):
    import json

    from openai.types.responses import (
        Response, ResponseFunctionToolCall, ResponseFunctionToolCallOutputItem,
        ResponseOutputMessage, ResponseOutputText,
    )

    from models.knowledge import DocumentContext, Reference, SearchKnowledgeBaseResult

    earlier = Reference(
        title="Earlier section", source="azure-sdk-docs-eng",
        link="https://example.test/shared", content="Earlier evidence",
    )
    later = earlier.model_copy(update={
        "title": "Later section", "content": "Additional evidence from the same document",
    })
    repeated = Reference(
        title="Repeated document", source="azure-sdk-docs-eng",
        link="https://example.test/repeated", content="Repeated evidence",
    )
    wiki = Reference(
        title="Wiki guidance", source="azure-sdk-docs-eng",
        link="https://example.test/wiki", content="Wiki evidence",
    )
    calls = {
        "mixed": [
            ("search_knowledge_base", [earlier, repeated]),
            ("wiki_search", [wiki, repeated]),
            ("search_knowledge_base", [later, repeated]),
        ],
        "wiki_only": [("wiki_search", [wiki, repeated])],
        "last_empty": [
            ("search_knowledge_base", [earlier, repeated]),
            ("search_knowledge_base", []),
            ("wiki_search", []),
        ],
        "empty": [("search_knowledge_base", []), ("wiki_search", [])],
    }[searches]
    expected_context = {
        "mixed": [earlier, repeated, later, wiki],
        "wiki_only": [wiki, repeated],
        "last_empty": [earlier, repeated],
        "empty": [],
    }[searches]
    output = []
    for index, (name, references) in enumerate(calls):
        call_id = f"search-{index}"
        result = SearchKnowledgeBaseResult(results=references)
        wrapped_output = json.dumps([result.model_dump_json()])
        tool_output: ResponseFunctionToolCallOutputItem | ResponseOutputMessage
        if output_type == "function_call_output":
            tool_output = ResponseFunctionToolCallOutputItem.model_construct(
                type=output_type, id=call_id, call_id=call_id,
                output=wrapped_output, status="completed",
            )
        else:
            tool_output = ResponseOutputMessage.model_construct(
                type="message", id=call_id, role="assistant", status="completed", content=[],
                call_id=call_id, output=wrapped_output,
            )
        output.extend([
            ResponseFunctionToolCall.model_construct(
                type="function_call", name=name, call_id=call_id, arguments="{}",
            ),
            tool_output,
        ])
    text = ChatAgentOutput(
        answer="Answer using retrieved evidence.",
        references=[
            ChatAgentReference(title="Earlier section", link="https://example.test/shared"),
            ChatAgentReference(title="Wiki guidance", link="https://example.test/wiki"),
            ChatAgentReference(title="Repeated document", link="https://example.test/repeated"),
            ChatAgentReference(title="Later section", link="https://example.test/shared"),
            ChatAgentReference(title="Unmatched document", link="https://example.test/unmatched"),
        ],
    ).model_dump_json()
    output.append(ResponseOutputMessage.model_construct(
        type="message", id="answer", role="assistant", status="completed",
        content=[ResponseOutputText.model_construct(
            type="output_text", text=text, annotations=[],
        )],
    ))
    response = Response.model_construct(id="reply", output=output)
    request = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="Review this question"),
        with_full_context=with_full_context,
    )
    service = ChatService()
    decoded_results = service._extract_tool_results(output)
    assert decoded_results == {
        name: [
            SearchKnowledgeBaseResult(results=references)
            for tool_name, references in calls if tool_name == name
        ]
        for name, _ in calls
    }
    cited = [
        earlier, wiki, repeated, later,
        Reference(title="Unmatched document", source="", link="https://example.test/unmatched"),
    ]
    expected_references = [
        ref if ref in expected_context else Reference(title=ref.title, source="", link=ref.link)
        for ref in cited
    ]
    if searches == "last_empty":
        # Keep link-only fallback for source/content while preserving the agent's title.
        expected_references[3] = earlier.model_copy(update={"title": "Later section"})

    result = service._postprocess(request, response, "conversation")

    assert result.answer == "Answer using retrieved evidence."
    assert result.references == expected_references
    assert result.agent_conversation_id == "conversation"
    if with_full_context and expected_context:
        assert json.loads(result.full_context) == [
            DocumentContext.from_reference(ref).model_dump(mode="json")
            for ref in expected_context
        ]
    else:
        assert result.full_context is None


# -- Memory scope handling ------------


def test_chat_service_resolves_memory_scope() -> None:
    from utils.azure_memory_store import build_user_memory_scope, sanitize_scope

    service = ChatService()

    # user_id present → collision-free user_<sha256>
    with_user_id = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(
            role="user", content="hello", user_id="29:orgid:abc-def-123"
        ),
    )
    expected = build_user_memory_scope("29:orgid:abc-def-123")
    assert service._resolve_memory_scope(with_user_id) == expected
    assert sanitize_scope(expected) == expected

    # Distinct user_ids that previously collided when stripping punctuation stay distinct
    punct_a = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="hello", user_id="a:b"),
    )
    punct_b = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="hello", user_id="ab"),
    )
    assert service._resolve_memory_scope(punct_a) != service._resolve_memory_scope(punct_b)

    # No user_id → None
    no_user_id = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="hello"),
    )
    assert service._resolve_memory_scope(no_user_id) is None

    assert (
        service._build_memory_scope_message("my-scope")
        == "[memory_scope] value=my-scope"
    )


def test_sanitize_scope_prevents_collisions_and_is_idempotent() -> None:
    from utils.azure_memory_store import build_user_memory_scope, sanitize_scope

    # Valid short scopes (such as tenant IDs) pass through unchanged
    assert sanitize_scope("typespec_channel_qa_bot") == "typespec_channel_qa_bot"
    assert sanitize_scope("") == ""

    # Stripping disallowed characters does not collide
    assert sanitize_scope("a:b") != sanitize_scope("ab")
    assert sanitize_scope("a:b") != sanitize_scope("a.b")
    assert sanitize_scope(":::") != sanitize_scope("...")
    assert sanitize_scope(":::") != ""

    # Truncating inputs longer than 256 characters does not collide
    long_a = "x" * 300 + "1"
    long_b = "x" * 300 + "2"
    sanitized_a = sanitize_scope(long_a)
    sanitized_b = sanitize_scope(long_b)
    assert sanitized_a != sanitized_b
    assert len(sanitized_a) <= 256
    assert len(sanitized_b) <= 256

    # Idempotent when applied again by MemoryContextProvider
    assert sanitize_scope(sanitize_scope("a:b")) == sanitize_scope("a:b")
    assert sanitize_scope(sanitized_a) == sanitized_a

    # Adversarial user_id matching another sanitized output still cannot collide
    crafted = sanitize_scope("a:b")
    assert build_user_memory_scope("a:b") != build_user_memory_scope(crafted)

    # New namespace (v2_user_) cannot collide with any legacy user_<id> scope
    import hashlib

    alice_scope = build_user_memory_scope("alice")
    legacy_hash_user_scope = f"user_{hashlib.sha256(b'alice').hexdigest()}"
    assert alice_scope.startswith("v2_user_")
    assert alice_scope != legacy_hash_user_scope


def test_chat_service_returns_none_when_user_id_empty() -> None:
    """Empty/whitespace user_id returns None."""
    service = ChatService()

    empty_id = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="hello", user_id=""),
    )
    assert service._resolve_memory_scope(empty_id) is None

    whitespace_id = ChatRequest(
        tenant_id="azure_sdk_qa_bot",
        message=ChatMessage(role="user", content="hello", user_id="  "),
    )
    assert service._resolve_memory_scope(whitespace_id) is None


@pytest.mark.asyncio
async def test_rebuild_replays_safe_messages_in_chronological_order() -> None:
    """Recovery replays durable Cosmos messages into a fresh conversation."""
    from datetime import datetime, timezone

    from models.conversation import ConversationMessageItem, ConversationType, Role

    openai_client = MagicMock()
    openai_client.conversations.create = AsyncMock(
        return_value=SimpleNamespace(id="conv-new")
    )
    service = ChatService()
    service._conversation_service.get_messages_by_conversation_id = AsyncMock(
        return_value=[
            ConversationMessageItem(
                id="user-old",
                tenant_id="azure_sdk_qa_bot",
                sender_role=Role.User,
                sender_id="user-1",
                sender_name="Ada",
                content="previous question",
                created_at=datetime.now(timezone.utc),
                conversation_id="teams-thread",
                conversation_type="teams_channel",
                conversation_partition="teams_channel:teams-thread",
            ),
            ConversationMessageItem(
                id="bot-old",
                tenant_id="azure_sdk_qa_bot",
                sender_role=Role.System,
                sender_id="azure-sdk-qa-bot",
                sender_name="Azure SDK Q&A Bot",
                content="previous answer",
                created_at=datetime.now(timezone.utc),
                conversation_id="teams-thread",
                conversation_type="teams_channel",
                conversation_partition="teams_channel:teams-thread",
            ),
            ConversationMessageItem(
                id="current-message",
                tenant_id="azure_sdk_qa_bot",
                sender_role=Role.User,
                sender_id="user-1",
                sender_name="Ada",
                content="current question",
                created_at=datetime.now(timezone.utc),
                conversation_id="teams-thread",
                conversation_type="teams_channel",
                conversation_partition="teams_channel:teams-thread",
            ),
        ]
    )
    replacement_id, rebuilt = await service._rebuild_conversation_after_failure(
        "teams-thread",
        ConversationType.teams_channel,
        openai_client,
    )

    assert replacement_id == "conv-new"
    assert [item["role"] for item in rebuilt] == [
        "user",
        "assistant",
        "user",
    ]
    assert [item["content"] for item in rebuilt] == [
        "previous question",
        "previous answer",
        "current question",
    ]
    assert openai_client.conversations.items.list.call_count == 0


def test_stateless_session_ids_are_isolated_by_agent() -> None:
    """Warm stateless sessions are reused only by their agent and version."""
    service = ChatService(openai_client=MagicMock())

    service._set_stateless_session_id("azure-sdk-agent", "1", "sdk-session")
    service._set_stateless_session_id("azure-sdk-agent", "2", "sdk-session-v2")
    service._set_stateless_session_id("azure-mcp-agent", "1", "mcp-session")

    assert service._get_stateless_session_id("azure-sdk-agent", "1") == "sdk-session"
    assert service._get_stateless_session_id("azure-sdk-agent", "2") == "sdk-session-v2"
    assert service._get_stateless_session_id("azure-mcp-agent", "1") == "mcp-session"
    service._set_stateless_session_id("azure-sdk-agent", "1", None)
    assert service._get_stateless_session_id("azure-sdk-agent", "1") is None
    assert service._get_stateless_session_id("azure-sdk-agent", "2") == "sdk-session-v2"


def test_postprocess_parses_structured_output_and_enriches_references() -> None:
    from openai.types.responses import ResponseFunctionToolCall, ResponseFunctionToolCallOutputItem

    from models.knowledge import SearchKnowledgeBaseResult

    kb_ref = Reference(
        title="Release Gate | Engineering Docs",
        source="azure-sdk-docs-eng",
        link="https://example.com/release-gate",
        content="A 403 insufficientAppRole error means the calling identity lacks the ARH role.",
    )
    output = [
        ResponseFunctionToolCall.model_construct(
            type="function_call",
            name="search_knowledge_base",
            call_id="kb-1",
            arguments="{}",
        ),
        ResponseFunctionToolCallOutputItem.model_construct(
            type="function_call_output",
            id="kb-1",
            call_id="kb-1",
            status="completed",
            output=json.dumps([SearchKnowledgeBaseResult(results=[kb_ref]).model_dump_json()]),
        ),
    ]
    structured = ChatAgentOutput(
        answer=(
            "Check the pipeline service connection role."
            " \ue200cite\ue202turn0search0\ue201\n\n{{channel:sdk_release_support}}"
        ),
        references=[
            ChatAgentReference(
                title="Release Gate",
                link="https://example.com/release-gate",
            ),
            ChatAgentReference(
                title="GitHub Issue",
                link="https://github.com/Azure/azure-sdk-tools/issues/16652",
            ),
            ChatAgentReference(
                title="Empty link",
                link="",
            ),
        ],
    )
    response = SimpleNamespace(
        id="response-structured",
        output_text=structured.model_dump_json(),
        output=output,
    )
    request = ChatRequest(
        tenant_id="azure_sdk_onboarding",
        channel_name="Azure SDK Onboarding",
        message=ChatMessage(role="user", content="Why did GA release fail with 403?"),
    )

    result = ChatService()._postprocess(request, response, "conv-1")

    assert result.answer == "Check the pipeline service connection role."
    assert result.route_channel_name == "SDK release support"
    assert result.route_channel_link is not None
    assert result.references == [
        kb_ref.model_copy(update={"title": "Release Gate"}),
        Reference(
            title="GitHub Issue",
            source="",
            link="https://github.com/Azure/azure-sdk-tools/issues/16652",
            content="",
        ),
    ]


def test_postprocess_handles_plain_text_output_without_extracting_references() -> None:
    response = SimpleNamespace(
        id="response-1",
        output_text="I'm sorry, I can't assist with that.",
        output=[],
    )
    request = ChatRequest(
        tenant_id="azure_mcp_server",
        message=ChatMessage(role="user", content="Question"),
    )

    result = ChatService()._postprocess(request, response, None)

    assert result.answer == "I'm sorry, I can't assist with that."
    assert result.references is None


def test_enrich_references_preserves_agent_title_and_strips_markdown_links() -> None:
    kb_ref = Reference(
        title="API Review Workflow | [](https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#api-review-on-call)API-Review On-Call",
        source="static_arm_docs",
        link="https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html",
        content="ARM on-call review guidance.",
    )
    enriched = ChatService._enrich_references(
        [
            ChatAgentReference(
                title="API Review Workflow",
                link="https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html",
            ),
            ChatAgentReference(
                title="API Review Workflow | [](https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#api-review-on-call)API-Review On-Call",
                link="https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#api-review-on-call",
            ),
            ChatAgentReference(
                title="See [SDK guidelines](https://azure.github.io/azure-sdk/)",
                link="https://azure.github.io/azure-sdk/",
            ),
        ],
        [kb_ref],
    )

    assert enriched == [
        Reference(
            title="API Review Workflow",
            source="static_arm_docs",
            link="https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html",
            content="ARM on-call review guidance.",
        ),
        Reference(
            title="API Review Workflow | API-Review On-Call",
            source="static_arm_docs",
            link="https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#api-review-on-call",
            content="ARM on-call review guidance.",
        ),
        Reference(
            title="See SDK guidelines",
            source="",
            link="https://azure.github.io/azure-sdk/",
            content="",
        ),
    ]


def test_chat_agent_structured_output_schema_is_strict() -> None:
    from openai.lib._parsing._responses import type_to_text_format_param

    format_param = type_to_text_format_param(ChatAgentOutput)
    assert format_param["type"] == "json_schema"
    assert format_param["strict"] is True
    schema = format_param["schema"]
    assert schema["additionalProperties"] is False
    assert set(schema["required"]) == {"answer", "references"}


def _version(version, branch="feature/foo", status="active"):
    return AgentVersionDetails({
        "version": version, "metadata": {"branchname": branch}, "status": status,
    })


def _project_with_versions(*pages):
    project = MagicMock()
    latest = SimpleNamespace(name="agent", version="99", status="active")
    project.agents.get = AsyncMock(return_value=SimpleNamespace(versions=SimpleNamespace(latest=latest)))
    project.agents.get_version = AsyncMock(return_value=latest)

    async def get_next(token):
        await asyncio.sleep(0)
        return int(token or 0)

    async def extract_data(index):
        async def items():
            for version in pages[index]:
                yield version
        return (str(index + 1) if index + 1 < len(pages) else None), items()

    project.agents.list_versions.side_effect = lambda *args, **kwargs: AsyncItemPaged(
        get_next, extract_data,
    )
    return project


@pytest.mark.asyncio
async def test_branch_lookup_logs_selection_without_message_content(monkeypatch, caplog):
    import logging

    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("43", status="creating"), _version("42")])
    service = ChatService(project_client=project)
    with caplog.at_level(logging.INFO, logger="utils.azure_ai_foundry"):
        assert await service._resolve_request_version(
            "[branch:feature/foo] private question", "agent"
        ) == "42"
    assert "Looking up Foundry agent=agent branch=feature/foo" in caplog.text
    assert "Skipping inactive agent=agent version=43 branch=feature/foo status=creating" in caplog.text
    assert "Selected Foundry agent=agent version=42 branch=feature/foo status=active" in caplog.text
    assert "private question" not in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("content", [
    "[branch:feature/foo]question",
    "[branch:feature/foo]问题",
    "title: [branch:feature/foo]question",
    "<p>[branch:feature/foo]</p><p>question</p>",
    "[branch:feature/foo]<br />question",
    "<div>[branch:feature/foo]</div><div>question</div>",
    "<p><span>[branch:feature/</span><b>foo]</b></p><p>question</p>",
])
async def test_branch_routing_accepts_content_without_whitespace(monkeypatch, content):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("42")])
    service = ChatService(project_client=project)
    assert await service._resolve_request_version(content, "agent") == "42"
    project.agents.list_versions.assert_called_once_with("agent", order="desc")


@pytest.mark.asyncio
async def test_request_version_selection(monkeypatch):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("42")])
    settings = MagicMock(side_effect=AssertionError("Branch routing must not read App Configuration"))
    service = ChatService(project_client=project, settings=settings)
    assert await service._resolve_request_version(
        "<p>[branch:feature/foo] question</p>", "agent"
    ) == "42"
    assert await service._resolve_request_version("question", "agent") is None
    assert await service._resolve_request_version(
        "[agent:v42] question", "agent"
    ) is None
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "false")
    assert await service._resolve_request_version("question", "agent") is None
    from services.chat_service import AgentRoutingError
    with pytest.raises(AgentRoutingError):
        await service._resolve_request_version("[branch:feature/foo] question", "agent")
    project.agents.list_versions.assert_called_once_with("agent", order="desc")
    settings.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("content", [
    "[branch:feature/foo]", "[branch:] q", "[branch:feature/foo] [branch:feature/bar] q",
    "[branch:feature/foo][branch:feature/bar]q",
    "title: [branch:feature/foo]", "title: [branch:] q",
    "title: [branch:feature/foo] [branch:feature/bar] q",
])
async def test_invalid_version_prefix(monkeypatch, content):
    from services.chat_service import AgentRoutingError
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    service = ChatService(settings=lambda key, default=None: default)
    with pytest.raises(AgentRoutingError):
        await service._resolve_request_version(content, "agent")


@pytest.mark.asyncio
@pytest.mark.parametrize("trailing", ["", '"'])
async def test_branch_tag_in_channel_title(monkeypatch, trailing):
    from services.chat_service import AgentRoutingError

    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    branch = "jiaqizhang-dev-api-stewardship-chatbot"
    project = _project_with_versions([_version("42", branch)])
    service = ChatService(project_client=project)
    message = f"title: [branch:{branch}] test message\n\n<p>test</p>{trailing}"
    assert await service._resolve_request_version(message, "agent") == "42"
    untagged = "title: test message\n\n<p>test</p>"
    assert await service._resolve_request_version(untagged, "agent") is None
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "false")
    with pytest.raises(AgentRoutingError) as exc:
        await service._resolve_request_version(message, "agent")
    assert exc.value.status_code == 403


@pytest.mark.asyncio
async def test_missing_deployment_returns_none(monkeypatch, caplog):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("42")])
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:missing] q", "agent") is None
    project.agents.get.assert_not_called()
    assert "branch=missing; falling back to the configured default" in caplog.text


@pytest.mark.asyncio
async def test_metadata_selects_matching_branch_and_agent_across_pages(monkeypatch):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    chat_project = _project_with_versions(
        [_version("43", "other-branch")], [_version("42", "feature/Case/path")],
    )
    mcp_project = _project_with_versions([_version("17", "feature/Case/path")])
    project = MagicMock()
    project.agents.list_versions.side_effect = lambda agent, **kwargs: (
        chat_project if agent == "chat-agent" else mcp_project
    ).agents.list_versions(agent, **kwargs)
    service = ChatService(project_client=project)
    assert await service._resolve_request_version(
        "[branch:feature/Case/path] question", "chat-agent"
    ) == "42"
    assert await service._resolve_request_version(
        "[branch:feature/Case/path] question", "mcp-agent"
    ) == "17"
    assert await service._resolve_request_version(
        "[branch:other-branch] question", "chat-agent"
    ) == "43"
    for branch, agent in [("missing", "chat-agent"), ("other-branch", "mcp-agent")]:
        assert await service._resolve_request_version(f"[branch:{branch}] question", agent) is None
    project.agents.get.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("status", [
    "creating", "failed", "deleting", "deleted", "provisioning", "unexpected", None,
])
async def test_newest_unusable_version_does_not_hide_active_version(monkeypatch, caplog, status):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("43", status=status), _version("42"), _version("41")])
    project.agents.get_version = AsyncMock(return_value=_version("43", status=status))
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") == "42"
    if status is None:
        project.agents.get_version.assert_awaited_once_with("agent", "43")
        assert "did not return readiness status" in caplog.text
    else:
        project.agents.get_version.assert_not_awaited()


@pytest.mark.asyncio
async def test_missing_list_status_uses_version_details(monkeypatch):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("43", status=None), _version("42")])
    project.agents.get_version = AsyncMock(return_value=_version("43"))
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") == "43"
    project.agents.get_version.assert_awaited_once_with("agent", "43")


@pytest.mark.asyncio
async def test_deleted_candidate_does_not_hide_older_active_version(monkeypatch):
    from azure.core.exceptions import ResourceNotFoundError

    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("43", status=None), _version("42")])
    project.agents.get_version = AsyncMock(side_effect=ResourceNotFoundError("deleted"))
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") == "42"


@pytest.mark.asyncio
async def test_untagged_versions_do_not_match_branch(monkeypatch):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([AgentVersionDetails({
        "version": "43", "metadata": {}, "status": "active",
    })])
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") is None
    project.agents.get_version.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("status", ["creating", "failed", None])
async def test_no_active_branch_version_returns_none(monkeypatch, status):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version("43", status=status)])
    project.agents.get_version = AsyncMock(return_value=_version("43", status=status))
    service = ChatService(project_client=project)
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") is None


@pytest.mark.asyncio
@pytest.mark.parametrize("present", [True, False])
async def test_branch_lookup_reads_foundry_for_each_request(monkeypatch, present):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    versions = [_version("42")] if present else []
    project = _project_with_versions(versions)
    service = ChatService(project_client=project)
    results = await asyncio.gather(*(
        service._resolve_request_version("[branch:feature/foo] q", "agent") for _ in range(5)
    ), return_exceptions=True)
    assert results == (["42"] if present else [None]) * 5
    assert project.agents.list_versions.call_count == 5
    project.agents.list_versions.assert_called_with("agent", order="desc")
    versions.insert(0, _version("43"))
    assert await service._resolve_request_version("[branch:feature/foo] q", "agent") == "43"
    assert project.agents.list_versions.call_count == 6


@pytest.mark.asyncio
@pytest.mark.parametrize("missing_agent", [True, False])
async def test_foundry_errors_are_not_cached(monkeypatch, missing_agent):
    from azure.core.exceptions import ResourceNotFoundError, ServiceRequestError

    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([])
    project.agents.list_versions.side_effect = (
        ResourceNotFoundError("missing") if missing_agent else ServiceRequestError("unavailable")
    )
    service = ChatService(project_client=project)
    for _ in range(2):
        if missing_agent:
            assert await service._resolve_request_version("[branch:feature/foo] q", "agent") is None
        else:
            with pytest.raises(ServiceRequestError):
                await service._resolve_request_version("[branch:feature/foo] q", "agent")
    assert project.agents.list_versions.call_count == 2


@pytest.mark.asyncio
@pytest.mark.parametrize("routing", ["true", "false", "invalid"])
async def test_routing_reads_only_environment(monkeypatch, routing):
    from services.chat_service import AgentRoutingError

    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", routing)
    settings = MagicMock(side_effect=AssertionError("Routing must not read App Configuration"))
    service = ChatService(settings=settings)
    if routing == "true":
        assert await service._resolve_request_version("q", "agent") is None
    elif routing == "false":
        assert await service._resolve_request_version("q", "agent") is None
        with pytest.raises(AgentRoutingError) as exc:
            await service._resolve_request_version("[branch:feature/foo] q", "agent")
        assert exc.value.status_code == 403
    else:
        with pytest.raises(RuntimeError, match="ENABLE_AI_FOUNDRY_AGENT_ROUTING must be true or false"):
            await service._resolve_request_version("q", "agent")
    settings.assert_not_called()


@pytest.mark.asyncio
async def test_routing_defaults_to_disabled(monkeypatch):
    from services.chat_service import AgentRoutingError

    monkeypatch.delenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", raising=False)
    settings = MagicMock(return_value="true")
    service = ChatService(settings=settings)
    assert await service._resolve_request_version("q", "agent") is None
    with pytest.raises(AgentRoutingError) as exc:
        await service._resolve_request_version("[branch:feature/foo] q", "agent")
    assert exc.value.status_code == 403
    settings.assert_not_called()


@pytest.mark.asyncio
async def test_routing_http_message_and_errors(monkeypatch):
    import httpx
    import server
    from models.chat import ChatResponse
    from services.chat_service import AgentRoutingError

    chat = AsyncMock(return_value=ChatResponse(
        id="response", answer="ok", has_result=True, agent_name="returned-agent",
    ))
    monkeypatch.setattr(server._chat_service, "chat", chat)
    payload = {"tenant_id": "general_qa_bot", "message": {
        "role": "user", "content": "[branch:feature/foo] question",
    }}
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=server.app), base_url="http://test") as client:
        for path in ("/completion", "/agent/chat"):
            response = await client.post(path, json=payload, headers={"X-Agent-Version": "42"})
            assert response.status_code == 200
            assert response.json()["agent_name"] == "returned-agent"
            assert chat.call_args.kwargs == {}
            assert chat.call_args.args[0].message.content == "[branch:feature/foo] question"
        for status in (403, 404):
            chat.side_effect = AgentRoutingError("branch routing failed", status)
            response = await client.post("/completion", json=payload)
            assert response.status_code == status


@pytest.mark.asyncio
@pytest.mark.parametrize("version", ["0", "invalid", ""])
async def test_version_values_reach_foundry_and_errors_propagate(monkeypatch, version):
    from azure.core.exceptions import ResourceNotFoundError
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([_version(version)])
    service = ChatService(project_client=project)
    assert await service._resolve_request_version(
        "[branch:feature/foo] q", "agent"
    ) == version
    failure = ResourceNotFoundError("Foundry rejected version")
    project.agents.get_version = AsyncMock(side_effect=failure)
    with pytest.raises(ResourceNotFoundError) as exc:
        await service._get_agent(project, "agent", version)
    assert exc.value is failure
    project.agents.get_version.assert_awaited_once_with("agent", version)
    project.agents.get.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("tenant_id", ["general_qa_bot", "azure_mcp_server"])
async def test_chat_returns_the_invoked_agent_name(monkeypatch, tenant_id):
    import services.chat_service as chat_service
    from utils.background_tasks import BackgroundTaskTracker

    project = MagicMock()
    agent = SimpleNamespace(name="actual-deployment", version="42")
    service = ChatService(
        project_client=project, openai_client=MagicMock(),
        settings=lambda key, default=None: default,
    )
    service._get_agent = AsyncMock(return_value=agent)
    service._resolve_request_version = AsyncMock(return_value="42")
    service._save_bot_answer_to_conversation = AsyncMock()
    response = SimpleNamespace(
        id="response-1", status="completed", output=[], output_text="answer",
    )
    hosted = MagicMock()
    hosted.invoke = AsyncMock(return_value=("trace-1", response))
    monkeypatch.setattr(chat_service, "HostedAgentClient", MagicMock(return_value=hosted))

    result = await service.chat(ChatRequest(
        tenant_id=tenant_id, message=ChatMessage(role="user", content="question"),
    ))
    await asyncio.sleep(0)
    await BackgroundTaskTracker.instance().shutdown()

    assert result.agent_name == "actual-deployment"
    assert result.model_dump(mode="json")["agent_name"] == "actual-deployment"
    assert hosted.invoke.call_args.kwargs["agent_ref"]["name"] == result.agent_name


@pytest.mark.asyncio
@pytest.mark.parametrize("branch_version,configured_version,expected", [
    ("42", "17", "42"),
    ("", "17", ""),
    (None, "17", "17"),
    (None, "", None),
    (None, None, None),
])
async def test_chat_selects_request_version_before_configured_version(
    monkeypatch, branch_version, configured_version, expected,
):
    from azure.core.exceptions import ResourceNotFoundError
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    settings = {"AI_FOUNDRY_AGENT_NAME": "agent", "AI_FOUNDRY_AGENT_VERSION": configured_version}
    content = "question"
    if branch_version is not None:
        content = "[branch:feature/foo] question"
    project = _project_with_versions([_version(branch_version)])
    failure = ResourceNotFoundError("Foundry unavailable")
    project.agents.get_version = AsyncMock(side_effect=failure)
    project.agents.get = AsyncMock(side_effect=failure)
    service = ChatService(project_client=project, settings=settings.get)
    request = ChatRequest(
        tenant_id="general_qa_bot", message=ChatMessage(role="user", content=content),
    )
    with pytest.raises(ResourceNotFoundError) as exc:
        await service.chat(request)
    assert exc.value is failure
    if expected is None:
        project.agents.get.assert_awaited_once_with("agent")
        project.agents.get_version.assert_not_called()
    else:
        project.agents.get_version.assert_awaited_once_with("agent", expected)
        project.agents.get.assert_not_called()


def test_loaded_skills_never_set_route_tenant() -> None:
    import json

    from openai.types.responses import (
        Response,
        ResponseFunctionToolCall,
        ResponseFunctionToolCallOutputItem,
        ResponseOutputMessage,
        ResponseOutputText,
    )

    output = []
    for index, skill_name in enumerate(
        ("api-stewardship-board", "typespec", "support-channels", "pr-review", "find-owner")
    ):
        call_id = f"skill-{index}"
        output.extend([
            ResponseFunctionToolCall.model_construct(
                type="function_call",
                name="load_skill",
                call_id=call_id,
                arguments=json.dumps({"skill_name": skill_name}),
            ),
            ResponseFunctionToolCallOutputItem.model_construct(
                type="function_call_output",
                id=call_id,
                call_id=call_id,
                output=f"Loaded {skill_name}",
                status="completed",
            ),
        ])
    output.append(
        ResponseOutputMessage.model_construct(
            type="message",
            id="answer",
            role="assistant",
            status="completed",
            content=[
                ResponseOutputText.model_construct(
                    type="output_text",
                    text="Use Azure.ResourceManager ArmResourceCreateOrReplaceAsync for ARM PUT.",
                    annotations=[],
                )
            ],
        )
    )
    response = Response.model_construct(id="reply", output=output)
    request = ChatRequest(
        tenant_id="api_spec_review_bot",
        message=ChatMessage(role="user", content="ARM PUT TypeSpec pattern?"),
    )

    result = ChatService()._postprocess(request, response, None)

    assert result.has_result is True
    assert result.route_tenant is None
    assert result.route_channel_name is None
    assert result.route_channel_link is None


@pytest.mark.parametrize(
    ("current_channel", "expected_name"),
    [
        ("Azure SDK Onboarding", "SDK release support"),
        ("SDK release support", None),
    ],
)
def test_channel_placeholder_maps_to_route_fields_without_breaking_references(
    current_channel, expected_name
) -> None:
    from openai.types.responses import Response, ResponseOutputMessage, ResponseOutputText

    channel_link = (
        "https://teams.microsoft.com/l/channel/"
        "19%3A084875bb626242ed95f3ac8dddfaa12a%40thread.skype/"
        "SDK%20release%20support?groupId=3e17dcb0-4257-4a30-b843-77f47f1d4121"
        "&tenantId=72f988bf-86f1-41af-91ab-2d7cd011db47"
    )
    placeholder = "{{channel:sdk_release_support}}"
    structured = ChatAgentOutput(
        answer=f"Please follow up with release support.\n\n{placeholder}",
        references=[
            ChatAgentReference(title="Release Guide", link="https://example.test/release"),
        ],
    ).model_dump_json()

    response = Response.model_construct(
        id="reply",
        output=[
            ResponseOutputMessage.model_construct(
                type="message",
                id="answer",
                role="assistant",
                status="completed",
                content=[
                    ResponseOutputText.model_construct(
                        type="output_text",
                        text=structured,
                        annotations=[],
                    )
                ],
            ),
        ],
    )
    request = ChatRequest(
        tenant_id="azure_sdk_onboarding",
        channel_name=current_channel,
        message=ChatMessage(role="user", content="Release help"),
    )

    service = ChatService()
    assert f"current_channel={current_channel}" in service._build_tenant_system_message(
        request.tenant_id, request.channel_name
    )

    result = service._postprocess(request, response, None)

    assert result.answer == "Please follow up with release support."
    assert len(result.references or []) == 1
    assert result.references[0].link == "https://example.test/release"
    assert result.route_tenant is None
    assert result.route_channel_name == expected_name
    assert result.route_channel_link == (channel_link if expected_name else None)


def test_unrecognized_channel_placeholder_is_stripped_without_routing() -> None:
    from openai.types.responses import Response, ResponseOutputMessage, ResponseOutputText

    response = Response.model_construct(
        id="reply",
        output=[
            ResponseOutputMessage.model_construct(
                type="message",
                id="answer",
                role="assistant",
                status="completed",
                content=[
                    ResponseOutputText.model_construct(
                        type="output_text",
                        text="Answer.\n\n{{channel:nonexistent_channel}}",
                        annotations=[],
                    )
                ],
            ),
        ],
    )
    request = ChatRequest(
        tenant_id="api_spec_review_bot",
        message=ChatMessage(role="user", content="Help"),
    )

    result = ChatService()._postprocess(request, response, None)

    assert result.answer == "Answer."
    assert result.route_channel_name is None
    assert result.route_channel_link is None


@pytest.mark.parametrize(
    "reference, status",
    [
        ("sdk_release_support", "resolved"),
        ("  SDK_RELEASE_SUPPORT  ", "resolved"),
        ("  sDK Release sUpport  ", "resolved"),
        ("", "empty_reference"),
        ("  ", "empty_reference"),
        ("private-reference-text", "unknown_channel"),
    ],
)
def test_channel_resolution_preserves_key_and_name_lookup(reference, status, monkeypatch):
    from models import support_channel

    channel = support_channel.SupportChannel(
        key="sdk_release_support", name="SDK release support", description="Release help",
        link="https://teams.microsoft.com/l/channel/test/release",
    )
    catalog = support_channel.SupportChannelCatalog(support_channels=[channel])
    monkeypatch.setattr(support_channel, "get_support_channel_catalog", lambda: catalog)

    resolution = support_channel.resolve_support_channel(reference)

    assert resolution.status == status
    assert resolution.reference_length == len(reference.strip())
    assert resolution.channel is (channel if status == "resolved" else None)
    assert support_channel.get_support_channel(reference) is resolution.channel
    assert "private-reference-text" not in repr(resolution)


@pytest.mark.parametrize("available", [False, True])
def test_channel_resolution_distinguishes_unavailable_and_empty_catalog(available, monkeypatch):
    from models import support_channel

    catalog = support_channel.SupportChannelCatalog(support_channels=[]) if available else None
    monkeypatch.setattr(support_channel, "get_support_channel_catalog", lambda: catalog)

    resolution = support_channel.resolve_support_channel("release")

    assert resolution.status == ("unknown_channel" if available else "catalog_unavailable")
    assert resolution.channel is None
    assert support_channel.get_support_channel("release") is None


def test_empty_channel_reference_does_not_load_catalog(monkeypatch):
    from models import support_channel

    catalog = MagicMock(side_effect=AssertionError("Empty references must not load the catalog"))
    monkeypatch.setattr(support_channel, "get_support_channel_catalog", catalog)

    assert support_channel.resolve_support_channel("  ").status == "empty_reference"
    assert support_channel.get_support_channel(None) is None
    catalog.assert_not_called()


def test_channel_placeholder_logs_canonical_fields_and_preserves_last_match(monkeypatch, caplog):
    import logging
    from models import support_channel

    channels = [
        support_channel.SupportChannel(
            key=key, name=name, description="Support",
            link=f"https://teams.microsoft.com/l/channel/test/{key}",
        )
        for key, name in (("first_channel", "First Channel"), ("last_channel", "Last Channel"))
    ]
    catalog = support_channel.SupportChannelCatalog(support_channels=channels)
    monkeypatch.setattr(support_channel, "get_support_channel_catalog", lambda: catalog)
    caplog.set_level(logging.DEBUG, logger="services.chat_service")
    private_reference = "private-reference-text"
    text = (
        "Answer. {{channel: FIRST_CHANNEL }} "
        f"{{{{channel:{private_reference}}}}} "
        "{{channel: last channel }} {{channel:unknown_channel}}"
    )

    cleaned, name, link = ChatService._extract_support_channel_from_text(
        text, response_id="reply-1", conversation_id="conversation-1",
    )

    assert cleaned == "Answer."
    assert (name, link) == (channels[1].name, channels[1].link)
    assert "key=first_channel, name=First Channel" in caplog.text
    assert "key=last_channel, name=Last Channel" in caplog.text
    assert "reason=unknown_channel" in caplog.text
    assert f"reference_len={len(private_reference)}" in caplog.text
    assert "response=reply-1, conversation=conversation-1" in caplog.text
    assert private_reference not in caplog.text


def test_channel_placeholder_logs_catalog_unavailability(monkeypatch, caplog):
    from models import support_channel

    monkeypatch.setattr(support_channel, "get_support_channel_catalog", lambda: None)

    assert ChatService._extract_support_channel_from_text("Answer {{channel:release}}") == (
        "Answer", None, None,
    )
    assert "reason=catalog_unavailable" in caplog.text


@pytest.mark.asyncio
async def test_support_channel_catalog_loads_and_injects_into_skill() -> None:
    from models.support_channel import get_support_channel, parse_support_channel_catalog
    from skills.support_channels import create_support_channels_skill

    skill = create_support_channels_skill()
    assert skill is not None
    assert skill.frontmatter.name == "support-channels"
    content = (
        await skill.get_content()
        if hasattr(skill, "get_content")
        else skill.content
    )
    assert "{{channel:<key>}}" in content
    assert "sdk_release_support" in content
    assert "https://teams.microsoft.com" not in content
    assert get_support_channel("language_mobile") is None

    empty = parse_support_channel_catalog(b"support_channels: []")
    assert empty.support_channels == []

    with pytest.raises(ValueError):
        parse_support_channel_catalog(
            b"""
support_channels:
  - key: bad
    name: "Bad"
    description: "Desc"
    link: "https://example.com/not-teams"
"""
        )


@pytest.mark.asyncio
@pytest.mark.parametrize("configured_version", ["17", None])
async def test_chat_branch_fallback_uses_default(monkeypatch, configured_version):
    monkeypatch.setenv("ENABLE_AI_FOUNDRY_AGENT_ROUTING", "true")
    project = _project_with_versions([])
    service = ChatService(
        project_client=project,
        settings={"AI_FOUNDRY_AGENT_NAME": "agent", "AI_FOUNDRY_AGENT_VERSION": configured_version}.get,
    )
    service._get_openai_client = MagicMock(side_effect=RuntimeError("stop after agent selection"))
    request = ChatRequest(
        tenant_id="general_qa_bot", message=ChatMessage(role="user", content="[branch:feature/foo] q"),
    )

    with pytest.raises(RuntimeError, match="stop after agent selection"):
        await service.chat(request)

    if configured_version is None:
        project.agents.get.assert_awaited_once_with("agent")
    else:
        project.agents.get.assert_not_called()
        project.agents.get_version.assert_awaited_with("agent", configured_version)
    service._get_openai_client.assert_called_once_with("agent")
