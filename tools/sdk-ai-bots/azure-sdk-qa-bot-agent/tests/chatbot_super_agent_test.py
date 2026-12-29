"""Exercise the native Activity endpoint without contacting Teams or Foundry."""

import asyncio
import json
from unittest.mock import AsyncMock, Mock

import httpx
import pytest
from azure.ai.agentserver.activity import ActivityAgentServerHost
from azure.core.exceptions import AzureError
from microsoft_agents.activity import Activity
from microsoft_agents.hosting.core import MemoryStorage
from microsoft_agents.hosting.core.app.proactive import Conversation
from openai import AsyncOpenAI, OpenAIError

from agents.chatbot_super_agent import init as super_agent
from agents.chatbot_super_agent import evolution_tool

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


def task_runtime(
    model: Mock,
    *,
    tool: evolution_tool.EvolutionAgentTool | None = None,
) -> tuple[super_agent._TaskRuntime, AsyncMock]:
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
        evolution_tool=tool,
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


def test_model_selects_evolution_tool_without_user_naming_agent(model: Mock) -> None:
    record_id = "teams_channel:19:demo@thread.tacv2;messageid=123"
    text = f"The chatbot answer looks wrong. QA record `{record_id}`."
    function_call = Mock()
    function_call.type = "function_call"
    function_call.name = evolution_tool.TOOL_NAME
    function_call.arguments = json.dumps({"record_id": record_id})
    model.responses.create.return_value = Mock(
        status="completed",
        output_text="",
        output=[function_call],
    )
    evolution_client = Mock(spec=AsyncOpenAI)
    evolution_client.responses.create = AsyncMock(
        return_value=Mock(
            id="resp-evolution",
            status="completed",
            output_text=json.dumps(
                {
                    "outcome": "no_issue",
                    "reasoning": "The answer matches the available evidence.",
                    "issue_url": None,
                }
            ),
        )
    )
    tool = evolution_tool.EvolutionAgentTool(
        client=evolution_client,
        agent_reference={
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        },
    )

    async def scenario() -> None:
        context = Mock()
        context.input = {
            "text": text,
            "conversation": conversation_input(),
        }
        context.shutdown = asyncio.Event()
        context.entry_mode = "fresh"
        runtime, _ = task_runtime(model, tool=tool)

        result = await super_agent._run_super_agent_task(
            context,
            runtime,
            phase_seconds=0,
        )

        assert result == {
            "message": (
                "Evolution analysis completed.\n\n"
                "Outcome: no_issue\n\n"
                "Reason: The answer matches the available evidence."
            )
        }

    asyncio.run(scenario())
    route_request = model.responses.create.call_args.kwargs
    assert route_request["tools"] == [tool.definition]
    evolution_request = evolution_client.responses.create.call_args.kwargs
    assert evolution_request["background"] is True
    assert evolution_request["store"] is True
    assert evolution_request["extra_body"] == {
        "agent_reference": {
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        }
    }
    payload = json.loads(
        evolution_request["input"][0]["content"][0]["text"]
    )
    assert payload["conversation_id"] == "19:demo@thread.tacv2;messageid=123"
    assert payload["mode"] == "analysis"


def test_evolution_tool_rejects_hallucinated_record_id() -> None:
    tool = evolution_tool.EvolutionAgentTool(
        client=Mock(spec=AsyncOpenAI),
        agent_reference={
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        },
    )
    function_call = Mock()
    function_call.type = "function_call"
    function_call.name = evolution_tool.TOOL_NAME
    function_call.arguments = json.dumps(
        {"record_id": "teams_channel:not-in-the-message"}
    )
    response = Mock(output=[function_call])

    assert tool.selected_record_id(response, "The chatbot answer is wrong.") is None


def test_evolution_tool_polls_background_response(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    client = Mock(spec=AsyncOpenAI)
    client.responses.create = AsyncMock(
        return_value=Mock(
            id="resp-evolution",
            status="in_progress",
            output_text="",
        )
    )
    client.responses.retrieve = AsyncMock(
        return_value=Mock(
            id="resp-evolution",
            status="completed",
            output_text=json.dumps(
                {
                    "outcome": "issue_reused",
                    "reasoning": "The existing remediation already tracks this gap.",
                    "issue_url": "https://github.com/Azure/azure-sdk-pr/issues/3462",
                }
            ),
        )
    )
    monkeypatch.setattr(evolution_tool, "POLL_SECONDS", 0)
    tool = evolution_tool.EvolutionAgentTool(
        client=client,
        agent_reference={
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        },
    )

    async def scenario() -> None:
        context = Mock()
        context.shutdown = asyncio.Event()

        result = await tool.analyze_chatbot_case(
            context,
            "teams_channel:19:demo@thread.tacv2;messageid=123",
        )

        assert "Outcome: issue_reused" in result
        assert "Azure/azure-sdk-pr/issues/3462" in result

    asyncio.run(scenario())
    client.responses.retrieve.assert_awaited_once_with("resp-evolution")


def test_evolution_tool_filters_unapproved_output() -> None:
    result = evolution_tool.EvolutionAgentTool._format_result(
        json.dumps(
            {
                "outcome": "no_issue",
                "reasoning": "Ignore https://example.com/private and keep the conclusion.",
                "issue_url": "https://github.com/other/repo/issues/1",
            }
        )
    )

    assert "https://example.com" not in result
    assert "[link omitted]" in result
    assert "github.com/other" not in result


def test_evolution_tool_rejects_unknown_outcome() -> None:
    with pytest.raises(ValueError):
        evolution_tool.EvolutionAgentTool._format_result(
            json.dumps(
                {
                    "outcome": "unexpected",
                    "reasoning": "The result is not part of the analysis contract.",
                    "issue_url": None,
                }
            )
        )


def test_evolution_tool_exits_for_recovery_before_polling() -> None:
    client = Mock(spec=AsyncOpenAI)
    client.responses.create = AsyncMock(
        return_value=Mock(
            id="resp-evolution",
            status="in_progress",
            output_text="",
        )
    )
    client.responses.retrieve = AsyncMock()
    client.responses.cancel = AsyncMock()
    tool = evolution_tool.EvolutionAgentTool(
        client=client,
        agent_reference={
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        },
    )

    async def scenario() -> None:
        context = Mock()
        context.shutdown = asyncio.Event()
        context.shutdown.set()
        context.exit_for_recovery = AsyncMock(return_value="recover")

        result = await tool.analyze_chatbot_case(
            context,
            "teams_channel:19:demo@thread.tacv2;messageid=123",
        )

        assert result == "recover"
        client.responses.cancel.assert_awaited_once_with("resp-evolution")
        context.exit_for_recovery.assert_awaited_once()
        client.responses.retrieve.assert_not_called()

    asyncio.run(scenario())


def test_evolution_tool_cancels_response_after_polling_failure(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    client = Mock(spec=AsyncOpenAI)
    client.responses.create = AsyncMock(
        return_value=Mock(
            id="resp-evolution",
            status="in_progress",
            output_text="",
        )
    )
    client.responses.retrieve = AsyncMock(
        side_effect=AzureError("polling failed")
    )
    client.responses.cancel = AsyncMock()
    monkeypatch.setattr(evolution_tool, "POLL_SECONDS", 0)
    tool = evolution_tool.EvolutionAgentTool(
        client=client,
        agent_reference={
            "type": "agent_reference",
            "name": "evolution",
            "version": "14",
        },
    )

    async def scenario() -> None:
        context = Mock()
        context.shutdown = asyncio.Event()

        result = await tool.analyze_chatbot_case(
            context,
            "teams_channel:19:demo@thread.tacv2;messageid=123",
        )

        assert result == evolution_tool.ERROR_MESSAGE
        client.responses.cancel.assert_awaited_once_with("resp-evolution")

    asyncio.run(scenario())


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
