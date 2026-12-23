"""Exercise the native Activity endpoint without contacting Teams or Foundry."""

import asyncio
from unittest.mock import AsyncMock, Mock

import httpx
import pytest
from microsoft_agents.hosting.core import MemoryStorage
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

    async def post() -> list[str]:
        host = super_agent.build_host(model, "test-deployment")
        transport = httpx.ASGITransport(app=host)
        async with httpx.AsyncClient(transport=transport, base_url="http://localhost") as client:
            response = await client.post("/activity/messages", json=activity)
            response.raise_for_status()
            return [item["text"] for item in response.json()["activities"]]

    return asyncio.run(post())


def test_allowlisted_direct_chat_gets_a_triage_suggestion(model: Mock) -> None:
    assert send(model) == ["Engineering: retest the reported timeout in dev."]
    model.responses.create.assert_awaited_once()
    request = model.responses.create.call_args.kwargs
    assert request["model"] == "test-deployment"
    assert request["input"] == [{"role": "user", "content": "The chatbot timed out."}]
    assert request["store"] is False
    assert "tools" not in request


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
    assert send(model) == [super_agent.MODEL_ERROR]
    assert send(model) == [super_agent.MODEL_ERROR]
    assert "private model error" not in caplog.text


def test_missing_pilot_config_fails_closed(model: Mock, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("TEAMS_PILOT_USER_IDS", "")
    with pytest.raises(ValueError):
        super_agent.build_host(model, "test-deployment")
