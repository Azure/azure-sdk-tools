"""Exercise the native Activity endpoint without contacting Teams or Foundry."""

import asyncio
from unittest.mock import AsyncMock, Mock

import httpx
import pytest
from azure.ai.agentserver.activity import ActivityAgentServerHost
from microsoft_agents.activity import Activity
from microsoft_agents.hosting.core import MemoryStorage
from microsoft_agents.hosting.core.app.proactive import Conversation
from openai import AsyncOpenAI, OpenAIError

from agents.chatbot_super_agent import init as super_agent

TENANT = "11111111-1111-1111-1111-111111111111"
USER = "22222222-2222-2222-2222-222222222222"
CHAT = "19:pilot@thread.v2"


@pytest.fixture
def model(monkeypatch: pytest.MonkeyPatch) -> Mock:
    monkeypatch.setenv("TEAMS_TENANT_ID", TENANT)
    monkeypatch.setenv("TEAMS_PILOT_USER_IDS", USER)
    monkeypatch.delenv("FOUNDRY_HOSTING_ENVIRONMENT", raising=False)
    client = Mock(spec=AsyncOpenAI)
    client.responses.create = AsyncMock(return_value=Mock(
        status="completed", output_text="Engineering: retest the reported timeout in dev."
    ))
    return client


def send(model: Mock, **overrides: object) -> list[str]:
    return asyncio.run(post(super_agent.build_host(model, "test-deployment"), **overrides))


def conversation_input() -> dict[str, object]:
    activity = Activity.model_validate({
        "type": "message",
        "channelId": "msteams",
        "serviceUrl": "https://smba.trafficmanager.net/teams/",
        "conversation": {"id": CHAT, "tenantId": TENANT, "conversationType": "personal"},
        "from": {"id": "sender", "aadObjectId": USER},
        "recipient": {"id": "agent", "role": "agenticUser"},
    })
    return Conversation({}, activity.get_conversation_reference()).store_item_to_json()


def task_runtime(model: Mock) -> tuple[super_agent._TaskRuntime, AsyncMock]:
    app = Mock()
    app.proactive = Mock()
    proactive_send = AsyncMock()
    app.proactive.send_activity = proactive_send
    runtime = super_agent._TaskRuntime(
        client=model,
        model="test-deployment",
        instructions="test instructions",
        app=app,
        adapter=Mock(),
    )
    return runtime, proactive_send


async def post(host: ActivityAgentServerHost, **overrides: object) -> list[str]:
    activity = {
        "type": "message",
        "id": "turn-1",
        "channelId": "msteams",
        "serviceUrl": "https://smba.trafficmanager.net/teams/",
        "conversation": {"id": CHAT, "tenantId": TENANT, "conversationType": "personal"},
        "from": {"id": "sender", "aadObjectId": USER},
        "recipient": {"id": "agent", "role": "agenticUser"},
        "text": "The chatbot timed out.",
        "deliveryMode": "expectReplies",
        **overrides,
    }
    transport = httpx.ASGITransport(app=host)
    async with httpx.AsyncClient(transport=transport, base_url="http://localhost") as client:
        response = await client.post("/activity/messages", json=activity)
        response.raise_for_status()
        return [item["text"] for item in response.json()["activities"]]


def test_slow_task_acknowledges_then_reports_completion(
    model: Mock,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    async def scenario() -> None:
        started = asyncio.Event()
        finish = asyncio.Event()

        class FakeRun:
            task_id = "teams-test-task"

            async def result(self) -> dict[str, str]:
                started.set()
                await finish.wait()
                return {"message": "Engineering: retest the reported timeout in dev."}

        fake_task = Mock()
        fake_task.start = AsyncMock(return_value=FakeRun())
        monkeypatch.setattr(super_agent, "run_super_agent_task", fake_task)
        monkeypatch.setattr(super_agent, "FOREGROUND_WAIT_SECONDS", 0.01)

        host = super_agent.build_host(model, "test-deployment")
        proactive_send = AsyncMock()
        monkeypatch.setattr(host.agent_app.proactive, "send_activity", proactive_send)

        replies = await post(host)
        assert replies == []
        await asyncio.wait_for(started.wait(), timeout=1)
        model.responses.create.assert_not_called()
        fake_task.start.assert_awaited_once()
        task_input = fake_task.start.call_args.kwargs["input"]
        assert task_input["text"] == "The chatbot timed out."
        persisted_conversation = Conversation.from_json_to_store_item(
            task_input["conversation"]
        )
        assert persisted_conversation.conversation_reference.conversation.id == CHAT
        assert fake_task.start.call_args.kwargs["task_id"].startswith("teams-")
        proactive_send.assert_awaited_once()
        acknowledgement = proactive_send.call_args.args[2]
        assert acknowledgement.text == super_agent.TASK_ACKNOWLEDGEMENT

        finish.set()
        for _ in range(10):
            if proactive_send.await_count == 2:
                break
            await asyncio.sleep(0)

        assert proactive_send.await_count == 2
        activity = proactive_send.await_args_list[1].args[2]
        assert isinstance(activity, Activity)
        assert activity.text == "Engineering: retest the reported timeout in dev."

    asyncio.run(scenario())


def test_cancelled_turn_hands_completion_to_proactive_delivery(
    model: Mock,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    async def scenario() -> None:
        started = asyncio.Event()
        finish = asyncio.Event()

        class FakeRun:
            task_id = "teams-test-task"

            async def result(self) -> dict[str, str]:
                started.set()
                await finish.wait()
                return {"message": "Engineering: retest the reported timeout in dev."}

        fake_task = Mock()
        fake_task.start = AsyncMock(return_value=FakeRun())
        monkeypatch.setattr(super_agent, "run_super_agent_task", fake_task)
        monkeypatch.setattr(super_agent, "FOREGROUND_WAIT_SECONDS", 30)

        host = super_agent.build_host(model, "test-deployment")
        proactive_send = AsyncMock()
        monkeypatch.setattr(host.agent_app.proactive, "send_activity", proactive_send)

        request = asyncio.create_task(post(host))
        await asyncio.wait_for(started.wait(), timeout=1)
        request.cancel()
        with pytest.raises(asyncio.CancelledError):
            await request

        finish.set()
        for _ in range(10):
            if proactive_send.await_count:
                break
            await asyncio.sleep(0)

        proactive_send.assert_awaited_once()
        activity = proactive_send.call_args.args[2]
        assert activity.text == "Engineering: retest the reported timeout in dev."

    asyncio.run(scenario())


def test_quick_task_returns_one_message(
    model: Mock,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    class FakeRun:
        task_id = "teams-test-task"

        async def result(self) -> dict[str, str]:
            return {"message": "Engineering: retest the reported timeout in dev."}

    fake_task = Mock()
    fake_task.start = AsyncMock(return_value=FakeRun())
    monkeypatch.setattr(super_agent, "run_super_agent_task", fake_task)

    async def scenario() -> None:
        host = super_agent.build_host(model, "test-deployment")
        proactive_send = AsyncMock()
        monkeypatch.setattr(host.agent_app.proactive, "send_activity", proactive_send)

        replies = await post(host)

        assert replies == ["Engineering: retest the reported timeout in dev."]
        proactive_send.assert_not_called()

    asyncio.run(scenario())


def test_task_work_returns_model_response(model: Mock) -> None:
    async def scenario() -> None:
        context = Mock()
        context.input = {
            "text": "The chatbot timed out.",
            "conversation": conversation_input(),
        }
        context.shutdown = asyncio.Event()
        context.entry_mode = "fresh"
        runtime, _ = task_runtime(model)

        result = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )

        assert result == {
            "message": "Engineering: retest the reported timeout in dev."
        }

    asyncio.run(scenario())
    model.responses.create.assert_awaited_once()
    request = model.responses.create.call_args.kwargs
    assert request["model"] == "test-deployment"
    assert request["instructions"] == "test instructions"
    assert request["input"] == [
        {"role": "user", "content": "The chatbot timed out."}
    ]
    assert request["store"] is False
    assert "tools" not in request


def test_long_running_probe_work_completes_all_phases(model: Mock) -> None:
    async def scenario() -> None:
        context = Mock()
        context.input = {
            "text": super_agent.LONG_RUNNING_COMMAND,
            "conversation": conversation_input(),
        }
        context.shutdown = asyncio.Event()
        context.entry_mode = "fresh"
        runtime, _ = task_runtime(model)

        result = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )

        assert result == {"message": "All three synthetic phases completed."}

    asyncio.run(scenario())
    model.responses.create.assert_not_called()


def test_recovered_task_sends_completion_proactively(model: Mock) -> None:
    async def scenario() -> None:
        context = Mock()
        context.task_id = "teams-recovered-task"
        context.input = {
            "text": super_agent.LONG_RUNNING_COMMAND,
            "conversation": conversation_input(),
        }
        context.shutdown = asyncio.Event()
        context.entry_mode = "recovered"
        runtime, proactive_send = task_runtime(model)

        result = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )

        assert result == {"message": "All three synthetic phases completed."}
        proactive_send.assert_awaited_once()
        activity = proactive_send.call_args.args[2]
        assert activity.text == "All three synthetic phases completed."

    asyncio.run(scenario())


def test_hosted_agent_does_not_use_persistent_storage(model: Mock, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("FOUNDRY_HOSTING_ENVIRONMENT", "test")
    host = super_agent.build_host(model, "test-deployment")

    assert host.config.is_hosted
    assert isinstance(host.agent_app.options.storage, MemoryStorage)


@pytest.mark.parametrize("overrides", [
    {"channelId": "emulator"},
    {"type": "typing"},
    {"conversation": {"id": CHAT, "conversationType": "personal", "tenantId": USER}},
    {"conversation": {"id": CHAT, "conversationType": "groupChat", "tenantId": TENANT}},
    {"conversation": {"id": CHAT, "conversationType": "channel", "tenantId": TENANT}},
    {"from": {"id": "unknown"}},
    {"from": {"id": "other", "aadObjectId": TENANT}},
    {"serviceUrl": "https://smba.trafficmanager.net.example.com/"},
])
def test_ignored_activity(model: Mock, overrides: dict[str, object], caplog: pytest.LogCaptureFixture) -> None:
    caplog.set_level("INFO")
    assert send(model, **overrides) == []
    model.responses.create.assert_not_called()
    assert "The chatbot timed out." not in caplog.text
    assert CHAT not in caplog.text


def test_invalid_text_does_not_reach_model(model: Mock) -> None:
    assert send(model, text="   ")[0].startswith("Please send")
    assert send(model, text="x" * (super_agent.MAX_MESSAGE_CHARS + 1))[0].startswith("Please shorten")
    model.responses.create.assert_not_called()


def test_model_errors_and_filtered_output_are_not_disclosed(model: Mock, caplog: pytest.LogCaptureFixture) -> None:
    model.responses.create.side_effect = [
        OpenAIError("private model error"),
        Mock(status="incomplete", output_text="blocked partial content"),
    ]

    async def scenario() -> None:
        context = Mock()
        context.input = {
            "text": "The chatbot timed out.",
            "conversation": conversation_input(),
        }
        context.shutdown = asyncio.Event()
        context.entry_mode = "fresh"
        runtime, _ = task_runtime(model)

        first = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )
        second = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )

        assert first == {"message": super_agent.MODEL_ERROR}
        assert second == {"message": super_agent.MODEL_ERROR}

    asyncio.run(scenario())
    assert "private model error" not in caplog.text


def test_missing_pilot_config_fails_closed(model: Mock, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("TEAMS_PILOT_USER_IDS", "")
    with pytest.raises(ValueError):
        super_agent.build_host(model, "test-deployment")
