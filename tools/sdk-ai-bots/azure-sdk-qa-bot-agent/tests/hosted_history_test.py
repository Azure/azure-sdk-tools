"""Hermetic coverage of isolated drafts, commits, and uncertain append recovery."""

from contextlib import asynccontextmanager
import json
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest

from models.chat import ChatRequest, ProvisionalBand
from models.conversation import ConversationMappingItem, ConversationType
from services import chat_service as chat_module
from services.chat_service import ChatService
from services.hosted_history_service import HostedHistoryService
from services.conversation_service import ConversationService


def mapping(**updates):
    return ConversationMappingItem(
        id="thread", customer_conversation_id="thread", mapping_key="teams_channel:thread",
        agent_conversation_id="conv-existing", conversation_type=ConversationType.teams_channel,
        **updates,
    )


def output_item(kind="message", **fields):
    raw = {"type": kind, **fields}
    return SimpleNamespace(type=kind, model_dump=lambda **_: raw)


def response(response_id="draft-1", *, value="pass", outputs=None):
    aspects = {
        key: {"value": value, "reason": "Evidence."}
        for key in ("support", "fit", "source_quality", "consistency", "coverage")
    }
    return SimpleNamespace(
        id=response_id, status="completed", model_extra={"agent_session_id": "session-1"},
        output=outputs or [output_item(role="assistant", content=[{"type": "output_text", "text": "Answer"}])],
        output_text=json.dumps({"answer": "Answer", "references": [], "aspects": aspects}),
    )


async def items(*rows):
    for row in rows:
        yield row


@pytest.mark.asyncio
async def test_legacy_named_conversation_anchor_keeps_existing_context():
    client = MagicMock()
    client.conversations.items.list.side_effect = lambda *a, **k: items(
        output_item(role="assistant", response_id="latest-native"),
    )
    client.responses.retrieve = AsyncMock(return_value=response("latest-native"))
    history = HostedHistoryService(MagicMock(), client)

    anchor = await history.anchor(mapping())

    assert anchor.agent_conversation_id == "conv-existing"
    assert anchor.last_response_id == "latest-native"
    assert anchor.agent_session_id == "session-1"
    client.conversations.create.assert_not_called()
    client.responses.retrieve.assert_awaited_once_with("latest-native")


@pytest.mark.asyncio
async def test_new_native_turn_overrides_previously_appended_branch_anchor():
    client = MagicMock()
    client.conversations.items.list.side_effect = lambda *a, **k: items(
        output_item(role="assistant", response_id="new-native"),
    )
    client.responses.retrieve = AsyncMock(return_value=response("new-native"))
    history = HostedHistoryService(MagicMock(), client)

    anchor = await history.anchor(mapping(last_response_id="old-branch", agent_session_id="session-1"))

    assert anchor.last_response_id == "new-native"


@pytest.mark.asyncio
async def test_branch_commit_preserves_input_images_and_tool_pairs():
    client = MagicMock()
    client.with_options.return_value = client
    client.conversations.items.create = AsyncMock()
    conversations = SimpleNamespace(save_agent_conversation_mapping=AsyncMock())
    history = HostedHistoryService(conversations, client)
    anchor = mapping(last_response_id="accepted-parent", agent_session_id="session-1")
    outputs = [
        output_item("reasoning", summary=[]),
        output_item("function_call", call_id="call-1", name="search", arguments="{}"),
        output_item("function_call_output", call_id="call-1", output="Tool evidence"),
        output_item(role="assistant", content=[{"type": "output_text", "text": "Answer"}]),
    ]
    inputs = [{"type": "message", "role": "user", "content": [
        {"type": "input_image", "image_url": "data:image/png;base64,abc", "detail": "auto"},
    ]}]

    await history.accept(anchor, response(outputs=outputs), inputs)

    written = client.conversations.items.create.await_args.kwargs
    assert written["conversation_id"] == "conv-existing"
    assert written["items"] == [*inputs, *[item.model_dump() for item in outputs[1:]]]
    writes = conversations.save_agent_conversation_mapping.await_args_list
    assert writes[0].kwargs["response_only"] is True
    assert writes[0].kwargs["last_response_id"] == "accepted-parent"
    assert writes[1].kwargs["response_only"] is False
    assert writes[1].kwargs["last_response_id"] == "draft-1"
    client.with_options.assert_called_once_with(max_retries=0)


@pytest.mark.asyncio
@pytest.mark.parametrize("unsupported", [
    output_item("reasoning", encrypted_content="opaque"),
    output_item("reasoning", summary=[{"text": "Substantive summary"}]),
    output_item("web_search_call", status="completed"),
])
async def test_unsupported_output_does_not_mutate_named_history(unsupported):
    client = MagicMock()
    conversations = SimpleNamespace(save_agent_conversation_mapping=AsyncMock())
    with pytest.raises(RuntimeError):
        await HostedHistoryService(conversations, client).accept(
            mapping(last_response_id="parent", agent_session_id="session"),
            response(outputs=[unsupported]), [],
        )
    conversations.save_agent_conversation_mapping.assert_not_awaited()
    client.conversations.items.create.assert_not_called()


@pytest.fixture
def hybrid_turn(monkeypatch):
    stored = {"mapping": mapping(last_response_id="parent", agent_session_id="session-1")}
    writes = []

    @asynccontextmanager
    async def hold(*_):
        yield

    async def get_mapping(*_):
        return stored["mapping"]

    async def save_mapping(customer_id, conversation_type, conversation_id, **updates):
        writes.append(updates)
        if stored.get("mapping_failure") == len(writes):
            raise RuntimeError("Cosmos write failed")
        stored["mapping"] = stored["mapping"].model_copy(update=updates)

    conversations = SimpleNamespace(
        hold_conversation_turn=hold,
        get_agent_conversation_mapping=AsyncMock(side_effect=get_mapping),
        has_other_user_reply=AsyncMock(return_value=True),
        save_agent_conversation_mapping=AsyncMock(side_effect=save_mapping),
        save_conversation=AsyncMock(),
    )
    client = MagicMock()
    client.with_options.return_value = client
    client.conversations.items.list.side_effect = lambda *a, **k: items(output_item(role="assistant"))
    client.conversations.items.create = AsyncMock()
    client.conversations.retrieve = AsyncMock()
    invoke = AsyncMock(return_value=("trace", response()))
    factory = MagicMock(return_value=SimpleNamespace(invoke=invoke))
    monkeypatch.setattr(chat_module, "HostedAgentClient", factory)
    monkeypatch.setattr(chat_module, "get_tenant_config", lambda _: SimpleNamespace())
    tasks = []
    monkeypatch.setattr(chat_module.BackgroundTaskTracker, "instance", lambda: SimpleNamespace(track=tasks.append))
    service = ChatService(
        project_client=MagicMock(), openai_client=client, settings=lambda key, default=None: default,
    )
    service._conversation_service = conversations
    service._resolve_agent_configuration = MagicMock(return_value=("chat-agent", "397"))
    service._get_agent = AsyncMock(return_value=SimpleNamespace(name="chat-agent", version="397"))
    service._build_tenant_system_message = MagicMock(return_value="Tenant instructions")
    req = ChatRequest(
        tenant_id="api_spec_review_bot", conversation_id="thread", conversation_type="teams_channel",
        message={"id": "reply", "user_id": "author", "role": "user", "content": "Question"},
    )
    return SimpleNamespace(
        service=service, conversations=conversations, client=client, invoke=invoke,
        factory=factory, request=req, tasks=tasks, stored=stored,
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["append_timeout", "final_mapping", "initial_mapping"])
async def test_commit_failure_is_silent_and_does_not_block_next_turn(hybrid_turn, failure):
    import asyncio

    state = hybrid_turn
    if failure == "append_timeout":
        state.client.conversations.items.create.side_effect = TimeoutError("Unknown append outcome")
    elif failure == "initial_mapping":
        state.stored["mapping_failure"] = 1
    else:
        state.stored["mapping_failure"] = 2

    result = await state.service.chat(state.request)

    assert result.suppress_reply is True and result.answer == ""
    state.conversations.save_conversation.assert_not_awaited()
    assert state.client.conversations.items.create.await_count == (failure != "initial_mapping")
    state.factory.assert_called_once_with(state.client, max_retries=1)
    assert state.stored["mapping"].response_only is (failure != "initial_mapping")
    state.client.conversations.items.create.side_effect = None
    state.stored["mapping_failure"] = None
    state.invoke.return_value = ("trace-next", response("draft-next"))

    # A later direct mention continues safely from the confirmed parent, rather
    # than rebuilding or reusing uncertain named history.
    next_request = state.request.model_copy(update={"is_direct_mention": failure != "initial_mapping"})
    second = await state.service.chat(next_request)
    await asyncio.gather(*state.tasks)

    assert second.suppress_reply is False
    assert second.agent_conversation_id == "conv-existing"
    assert state.invoke.await_args.kwargs["previous_response_id"] == "parent"
    assert "agent_conversation_id" not in state.invoke.await_args.kwargs
    if failure != "initial_mapping":
        assert state.client.conversations.items.create.await_count == 1
        assert state.stored["mapping"].response_only is True
    state.client.conversations.create.assert_not_called()


@pytest.mark.asyncio
async def test_repeated_suppression_never_resets_or_appends(hybrid_turn):
    state = hybrid_turn
    state.invoke.return_value = ("trace", response(value="fail"))
    for _ in range(2):
        result = await state.service.chat(state.request)
        assert result.suppress_reply is True
        assert result.assessment.provisional_band is ProvisionalBand.Low
    state.client.conversations.items.create.assert_not_awaited()
    state.client.conversations.create.assert_not_called()
    state.conversations.save_agent_conversation_mapping.assert_not_awaited()
    assert state.invoke.await_args.kwargs["previous_response_id"] == "parent"


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["anchor_read", "invoke", "participation"])
async def test_hybrid_precommit_failure_leaves_named_history_untouched(hybrid_turn, failure):
    state = hybrid_turn
    if failure == "anchor_read":
        state.client.conversations.items.list.side_effect = TimeoutError("Read failed")
    elif failure == "invoke":
        state.invoke.side_effect = TimeoutError("Generation outcome unknown")
    else:
        state.conversations.has_other_user_reply.side_effect = RuntimeError("Read failed")
    result = await state.service.chat(state.request)
    assert result.suppress_reply is True and result.answer == ""
    state.client.conversations.items.create.assert_not_awaited()
    state.conversations.save_agent_conversation_mapping.assert_not_awaited()


@pytest.mark.asyncio
async def test_turn_lease_prevents_concurrent_updates_and_expires_after_crash(monkeypatch):
    from azure.cosmos.exceptions import CosmosHttpResponseError
    import services.conversation_service as conversation_module

    documents = {}

    class Container:
        async def create_item(self, body):
            if body["id"] in documents:
                raise CosmosHttpResponseError(status_code=409, message="Conflict")
            documents[body["id"]] = {**body, "_etag": "1"}
            return documents[body["id"]]

        async def read_item(self, item, **kwargs):
            return documents[item]

        async def replace_item(self, item, body, **kwargs):
            assert kwargs["etag"] == documents[item]["_etag"]
            documents[item] = {**body, "_etag": "2"}
            return documents[item]

        async def delete_item(self, item, **kwargs):
            assert kwargs["etag"] == documents[item]["_etag"]
            del documents[item]

    container = Container()
    monkeypatch.setattr(conversation_module, "get_conversation_mapping_container", AsyncMock(return_value=container))
    service = ConversationService()
    async with service.hold_conversation_turn("thread", ConversationType.teams_channel):
        with pytest.raises(RuntimeError, match="already processing"):
            async with ConversationService().hold_conversation_turn("thread", ConversationType.teams_channel):
                pytest.fail("Concurrent history modification")
    assert not documents

    documents["thread:turn-lease"] = {
        "id": "thread:turn-lease", "_etag": "old", "owner": "crashed", "expires_at": 0,
    }
    with pytest.raises(ValueError):
        async with service.hold_conversation_turn("thread", ConversationType.teams_channel):
            assert documents["thread:turn-lease"]["owner"] != "crashed"
            raise ValueError("Turn failed")
    assert not documents


@pytest.mark.asyncio
async def test_postwrite_mapping_timeout_is_reconciled_without_repeating_append(hybrid_turn):
    import asyncio

    state = hybrid_turn
    original_save = state.conversations.save_agent_conversation_mapping.side_effect

    async def uncertain_save(*args, **kwargs):
        await original_save(*args, **kwargs)
        if not kwargs["response_only"]:
            raise TimeoutError("Write applied but acknowledgment lost")

    state.conversations.save_agent_conversation_mapping.side_effect = uncertain_save

    result = await state.service.chat(state.request)
    await asyncio.gather(*state.tasks)

    assert result.suppress_reply is False
    state.client.conversations.items.create.assert_awaited_once()
    assert state.stored["mapping"].response_only is False
    assert state.stored["mapping"].last_response_id == "draft-1"
