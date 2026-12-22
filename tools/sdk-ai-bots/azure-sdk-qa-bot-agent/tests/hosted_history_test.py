"""Hermetic coverage of isolated drafts and best-effort accepted-turn appends."""

import asyncio
from contextlib import asynccontextmanager
from copy import copy
import json
from types import SimpleNamespace
from time import time
from unittest.mock import AsyncMock, MagicMock

import pytest

from models.chat import ChatRequest, ProvisionalBand
from models.conversation import ConversationMappingItem, ConversationType
from services import chat_service as chat_module
from services.chat_service import ChatService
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
    conversations = ConversationService()

    anchor = await conversations.resolve_response_anchor(client, mapping())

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
    conversations = ConversationService()

    anchor = await conversations.resolve_response_anchor(
        client, mapping(last_response_id="old-branch", agent_session_id="session-1"),
    )

    assert anchor.last_response_id == "new-native"


@pytest.mark.asyncio
async def test_branch_commit_preserves_input_images_and_tool_pairs():
    client = MagicMock()
    client.with_options.return_value = client
    client.conversations.items.create = AsyncMock()
    conversations = ConversationService()
    conversations.save_agent_conversation_mapping = AsyncMock()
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

    await conversations.append_accepted_turn(client, anchor, response(outputs=outputs), inputs)

    written = client.conversations.items.create.await_args.kwargs
    assert written["conversation_id"] == "conv-existing"
    assert written["items"] == [*inputs, *[item.model_dump() for item in outputs[1:]]]
    conversations.save_agent_conversation_mapping.assert_awaited_once_with(
        "thread", ConversationType.teams_channel, "conv-existing",
        last_response_id="draft-1", agent_session_id="session-1",
    )
    client.with_options.assert_called_once_with(max_retries=0)


@pytest.mark.asyncio
@pytest.mark.parametrize("unsupported", [
    output_item("reasoning", encrypted_content="opaque"),
    output_item("reasoning", summary=[{"text": "Substantive summary"}]),
    output_item("web_search_call", status="completed"),
])
async def test_unsupported_output_does_not_mutate_named_history(unsupported):
    client = MagicMock()
    conversations = ConversationService()
    conversations.save_agent_conversation_mapping = AsyncMock()
    with pytest.raises(RuntimeError):
        await conversations.append_accepted_turn(
            client,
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
    async def hold(*_, **_kwargs):
        yield

    async def get_mapping(*_):
        return stored["mapping"]

    async def save_mapping(customer_id, conversation_type, conversation_id, **updates):
        writes.append(updates)
        if stored.get("mapping_failure") == len(writes):
            raise RuntimeError("Cosmos write failed")
        stored["mapping"] = stored["mapping"].model_copy(update=updates)

    conversations = ConversationService()
    conversations.hold_conversation_turn = hold
    conversations.get_agent_conversation_mapping = AsyncMock(side_effect=get_mapping)
    conversations.has_other_user_reply = AsyncMock(return_value=True)
    conversations.save_agent_conversation_mapping = AsyncMock(side_effect=save_mapping)
    conversations.save_conversation = AsyncMock()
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
@pytest.mark.parametrize("failure", ["append_timeout", "mapping_failure"])
@pytest.mark.parametrize("next_direct_mention", [False, True])
async def test_commit_failure_is_silent_and_next_turn_uses_normal_policy(
    hybrid_turn, failure, next_direct_mention, caplog,
):
    state = hybrid_turn
    if failure == "append_timeout":
        state.client.conversations.items.create.side_effect = TimeoutError("Unknown append outcome")
    else:
        state.stored["mapping_failure"] = 1

    result = await state.service.chat(state.request)

    assert result.suppress_reply is True and result.answer == ""
    state.conversations.save_conversation.assert_not_awaited()
    state.client.conversations.items.create.assert_awaited_once()
    state.factory.assert_called_once_with(state.client, max_retries=1)
    assert state.stored["mapping"].last_response_id == "parent"
    assert "Isolated turn failed; no Teams reply" in caplog.text
    assert state.conversations.save_agent_conversation_mapping.await_count == (failure == "mapping_failure")
    state.client.conversations.items.create.side_effect = None
    state.stored["mapping_failure"] = None
    state.invoke.return_value = ("trace-next", response("draft-next"))

    # Do not retry the failed append or force later turns onto a recovery path.
    next_request = state.request.model_copy(update={
        "is_direct_mention": next_direct_mention,
        "message": state.request.message.model_copy(update={"id": "next", "content": "Next question"}),
    })
    second = await state.service.chat(next_request)
    await asyncio.gather(*state.tasks)

    assert second.suppress_reply is False
    assert second.agent_conversation_id == "conv-existing"
    if next_direct_mention:
        assert state.invoke.await_args.kwargs["agent_conversation_id"] == "conv-existing"
        assert "previous_response_id" not in state.invoke.await_args.kwargs
        assert state.client.conversations.items.create.await_count == 1
        state.client.conversations.retrieve.assert_awaited_once_with("conv-existing")
    else:
        assert state.invoke.await_args.kwargs["previous_response_id"] == "parent"
        assert state.client.conversations.items.create.await_count == 2
        assert state.stored["mapping"].last_response_id == "draft-next"
        appended = state.client.conversations.items.create.await_args.kwargs["items"]
        assert [item["content"] for item in appended if item["role"] == "user"] == ["Next question"]
        assistant_items = [item for item in appended if item["role"] == "assistant"]
        assert len(assistant_items) == 1 and assistant_items[0]["type"] == "message"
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


@pytest.fixture
def turn_leases(monkeypatch: pytest.MonkeyPatch) -> SimpleNamespace:
    from azure.cosmos.exceptions import CosmosHttpResponseError
    import services.conversation_service as conversation_module

    documents = {}
    contended = asyncio.Event()
    revision = 0

    class Container:
        async def create_item(self, body):
            nonlocal revision
            key = (body["mapping_key"], body["id"])
            if key in documents:
                raise CosmosHttpResponseError(status_code=409, message="Conflict")
            revision += 1
            documents[key] = {**body, "_etag": str(revision)}
            return copy(documents[key])

        async def read_item(self, item, *, partition_key):
            key = (partition_key, item)
            if key not in documents:
                raise CosmosHttpResponseError(status_code=404, message="Not found")
            document = documents[key]
            if document.get("serialize_turns") and document.get("active_turns"):
                contended.set()
            return copy(document)

        async def replace_item(self, item, body, **kwargs):
            nonlocal revision
            key = (body["mapping_key"], item)
            if key not in documents:
                raise CosmosHttpResponseError(status_code=404, message="Not found")
            if kwargs["etag"] != documents[key]["_etag"]:
                raise CosmosHttpResponseError(status_code=412, message="State changed")
            revision += 1
            documents[key] = {**body, "_etag": str(revision)}
            return copy(documents[key])

    container = Container()
    monkeypatch.setattr(conversation_module, "get_conversation_mapping_container", AsyncMock(return_value=container))
    return SimpleNamespace(documents=documents, contended=contended, container=container)


@pytest.mark.asyncio
@pytest.mark.parametrize("has_other_user", [False, True])
@pytest.mark.parametrize("next_direct_mention", [False, True])
async def test_normal_questions_stay_concurrent_and_multi_human_questions_wait(
    hybrid_turn, turn_leases, has_other_user: bool, next_direct_mention: bool,
) -> None:
    state = hybrid_turn
    del state.conversations.hold_conversation_turn
    state.conversations.has_other_user_reply.return_value = has_other_user
    second_service = copy(state.service)
    second_service._conversation_service = copy(state.conversations)
    first_started = asyncio.Event()
    second_started = asyncio.Event()
    finish_first = asyncio.Event()
    invocations = []

    async def invoke(**kwargs):
        invocations.append(kwargs)
        number = len(invocations)
        if number == 1:
            first_started.set()
            await finish_first.wait()
        else:
            second_started.set()
        return "trace", response(f"answer-{number}")

    state.invoke.side_effect = invoke
    next_request = state.request.model_copy(update={
        "is_direct_mention": next_direct_mention,
        "message": state.request.message.model_copy(update={"id": "next", "content": "Next question"}),
    })
    pending = [asyncio.create_task(state.service.chat(state.request))]
    try:
        async with asyncio.timeout(5):
            await first_started.wait()
            pending.append(asyncio.create_task(second_service.chat(next_request)))
            if has_other_user:
                await turn_leases.contended.wait()
                assert not pending[1].done()
                assert len(invocations) == 1
            else:
                await second_started.wait()
                second = await pending[1]
                assert second.answer == "Answer"
                assert not pending[0].done()
            finish_first.set()
            first, second = await asyncio.gather(*pending)

        assert first.suppress_reply is False and second.suppress_reply is False
        assert first.answer == second.answer == "Answer"
        assert first.id == "answer-1" and second.id == "answer-2"
        assert len(invocations) == 2
        assert all(not row["active_turns"] for row in turn_leases.documents.values())
        if has_other_user:
            assert invocations[0]["previous_response_id"] == "parent"
            if not next_direct_mention:
                assert invocations[1]["previous_response_id"] == "answer-1"
                assert state.stored["mapping"].last_response_id == "answer-2"
        else:
            assert all(call["agent_conversation_id"] == "conv-existing" for call in invocations)
        if next_direct_mention:
            assert invocations[1]["agent_conversation_id"] == "conv-existing"
        assert state.client.conversations.items.create.await_count == (
            int(has_other_user) + int(has_other_user and not next_direct_mention)
        )
    finally:
        finish_first.set()
        for task in pending:
            if not task.done():
                task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)
        await asyncio.gather(*state.tasks)


@pytest.mark.asyncio
async def test_waiting_turn_can_be_cancelled_without_blocking_other_threads(turn_leases) -> None:
    async def waiting_turn():
        async with ConversationService().hold_conversation_turn("thread", ConversationType.teams_channel):
            pytest.fail("The first turn still holds the lease")

    async with ConversationService().hold_conversation_turn("thread", ConversationType.teams_channel):
        owners = copy(turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"])
        waiter = asyncio.create_task(waiting_turn())
        try:
            async with asyncio.timeout(5):
                await turn_leases.contended.wait()
                async with ConversationService().hold_conversation_turn("other", ConversationType.teams_channel):
                    assert not waiter.done()
        finally:
            waiter.cancel()
            with pytest.raises(asyncio.CancelledError):
                await waiter
        assert turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"] == owners
    assert all(not row["active_turns"] for row in turn_leases.documents.values())


@pytest.mark.asyncio
async def test_serialization_transition_drains_normal_turns_and_closes_admission(turn_leases) -> None:
    key = ("teams_channel:thread", "thread:turn-lease")
    pending = []
    entered = []
    late_started = asyncio.Event()

    async def turn(name: str, *, serialize: bool) -> None:
        if name == "late-normal":
            late_started.set()
        async with ConversationService().hold_conversation_turn(
            "thread", ConversationType.teams_channel, serialize=serialize,
        ):
            assert len(turn_leases.documents[key]["active_turns"]) == 1
            entered.append(name)
            await asyncio.sleep(0)

    try:
        async with asyncio.timeout(5):
            async with ConversationService().hold_conversation_turn(
                "thread", ConversationType.teams_channel, serialize=False,
            ):
                async with ConversationService().hold_conversation_turn(
                    "thread", ConversationType.teams_channel, serialize=False,
                ):
                    assert len(turn_leases.documents[key]["active_turns"]) == 2
                    pending.append(asyncio.create_task(turn("multi-human", serialize=True)))
                    await turn_leases.contended.wait()
                    assert turn_leases.documents[key]["serialize_turns"] is True
                    pending.append(asyncio.create_task(turn("late-normal", serialize=False)))
                    await late_started.wait()
                    assert not entered
                assert len(turn_leases.documents[key]["active_turns"]) == 1
                assert not entered
            await asyncio.gather(*pending)
        assert set(entered) == {"multi-human", "late-normal"}
        assert not turn_leases.documents[key]["active_turns"]
    finally:
        for task in pending:
            if not task.done():
                task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)


@pytest.mark.asyncio
@pytest.mark.parametrize("direct_mention", [False, True])
async def test_human_joining_waits_for_inflight_normal_answer(
    hybrid_turn, turn_leases, direct_mention: bool,
) -> None:
    state = hybrid_turn
    del state.conversations.hold_conversation_turn
    state.conversations.has_other_user_reply.return_value = False
    second_service = copy(state.service)
    second_service._conversation_service = copy(state.conversations)
    first_started = asyncio.Event()
    finish_first = asyncio.Event()
    invocations = []

    async def invoke(**kwargs):
        invocations.append(kwargs)
        number = len(invocations)
        if number == 1:
            first_started.set()
            await finish_first.wait()
            state.client.conversations.items.list.side_effect = lambda *a, **k: items(
                output_item(role="assistant", response_id="answer-1"),
            )
        return "trace", response(f"answer-{number}")

    state.invoke.side_effect = invoke
    state.client.responses.retrieve = AsyncMock(return_value=response("answer-1"))
    pending = [asyncio.create_task(state.service.chat(state.request))]
    try:
        async with asyncio.timeout(5):
            await first_started.wait()
            state.conversations.has_other_user_reply.return_value = True
            next_request = state.request.model_copy(update={
                "is_direct_mention": direct_mention,
                "message": state.request.message.model_copy(update={"id": "next", "content": "Next question"}),
            })
            pending.append(asyncio.create_task(second_service.chat(next_request)))
            await turn_leases.contended.wait()
            assert len(invocations) == 1
            state.client.responses.retrieve.assert_not_awaited()
            finish_first.set()
            results = await asyncio.gather(*pending)
        assert all(not result.suppress_reply and result.answer == "Answer" for result in results)
        assert invocations[0]["agent_conversation_id"] == "conv-existing"
        if direct_mention:
            assert invocations[1]["agent_conversation_id"] == "conv-existing"
            state.client.conversations.items.create.assert_not_awaited()
        else:
            assert invocations[1]["previous_response_id"] == "answer-1"
            state.client.conversations.items.create.assert_awaited_once()
    finally:
        finish_first.set()
        for task in pending:
            if not task.done():
                task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)
        await asyncio.gather(*state.tasks)


@pytest.mark.asyncio
async def test_releasing_shared_turn_preserves_concurrent_registration(turn_leases) -> None:
    container = turn_leases.container
    key = ("teams_channel:thread", "thread:turn-lease")
    async with ConversationService().hold_conversation_turn(
        "thread", ConversationType.teams_channel, serialize=False,
    ):
        original_replace = container.replace_item
        raced = False

        async def replace(item, body, **kwargs):
            nonlocal raced
            if not raced:
                raced = True
                current = turn_leases.documents[key]
                await original_replace(
                    item, {**current, "active_turns": {**current["active_turns"], "other-worker": time() + 660}},
                    **kwargs,
                )
            return await original_replace(item, body, **kwargs)

        container.replace_item = AsyncMock(side_effect=replace)
    assert set(turn_leases.documents[key]["active_turns"]) == {"other-worker"}


@pytest.mark.asyncio
@pytest.mark.parametrize("race", ["create_conflict", "replace_missing", "replace_conflict"])
async def test_turn_registration_retries_conditional_write_races(turn_leases, race: str) -> None:
    from azure.cosmos.exceptions import CosmosHttpResponseError

    container = turn_leases.container
    state = {
        "id": "thread:turn-lease", "mapping_key": "teams_channel:thread",
        "active_turns": {}, "serialize_turns": False,
    }
    if race == "create_conflict":
        original_create = container.create_item

        async def create(body):
            await original_create(state)
            raise CosmosHttpResponseError(status_code=409, message="Created by another worker")

        container.create_item = AsyncMock(side_effect=create)
    else:
        await container.create_item(state)
        original_replace = container.replace_item
        raced = False

        async def replace(item, body, **kwargs):
            nonlocal raced
            if not raced:
                raced = True
                if race == "replace_missing":
                    del turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]
                else:
                    await original_replace(item, state, **kwargs)
                raise CosmosHttpResponseError(
                    status_code=404 if race == "replace_missing" else 412, message="State changed",
                )
            return await original_replace(item, body, **kwargs)

        container.replace_item = AsyncMock(side_effect=replace)

    async with asyncio.timeout(5):
        async with ConversationService().hold_conversation_turn("thread", ConversationType.teams_channel):
            assert len(turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"]) == 1
    assert not turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"]


@pytest.mark.asyncio
async def test_turn_lease_expires_after_crash_and_releases_after_failure(turn_leases) -> None:
    service = ConversationService()
    turn_leases.documents[("teams_channel:thread", "thread:turn-lease")] = {
        "id": "thread:turn-lease", "mapping_key": "teams_channel:thread",
        "_etag": "old", "owner": "crashed", "expires_at": 0,
    }
    with pytest.raises(ValueError):
        async with service.hold_conversation_turn("thread", ConversationType.teams_channel):
            assert "crashed" not in turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"]
            raise ValueError("Turn failed")
    assert not turn_leases.documents[("teams_channel:thread", "thread:turn-lease")]["active_turns"]


@pytest.mark.asyncio
async def test_uncertain_metadata_write_stays_silent_without_reconciliation(hybrid_turn):
    state = hybrid_turn
    original_save = state.conversations.save_agent_conversation_mapping.side_effect

    async def uncertain_save(*args, **kwargs):
        await original_save(*args, **kwargs)
        raise TimeoutError("Write applied but acknowledgment lost")

    state.conversations.save_agent_conversation_mapping.side_effect = uncertain_save

    result = await state.service.chat(state.request)
    assert result.suppress_reply is True
    state.client.conversations.items.create.assert_awaited_once()
    state.conversations.get_agent_conversation_mapping.assert_awaited_once()
    state.conversations.save_conversation.assert_not_awaited()
    assert state.stored["mapping"].last_response_id == "draft-1"
