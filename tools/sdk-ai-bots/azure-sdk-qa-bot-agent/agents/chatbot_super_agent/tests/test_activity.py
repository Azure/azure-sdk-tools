"""Exercise the native Activity endpoint without contacting Teams or Foundry."""

import asyncio
from unittest.mock import AsyncMock, Mock

import httpx
import pytest
from openai import AsyncOpenAI, OpenAIError

import main

TENANT = "11111111-1111-1111-1111-111111111111"
USER = "22222222-2222-2222-2222-222222222222"


@pytest.fixture
def model(monkeypatch: pytest.MonkeyPatch) -> Mock:
    monkeypatch.setenv("TEAMS_TENANT_ID", TENANT)
    monkeypatch.setenv("TEAMS_PILOT_USER_IDS", USER)
    monkeypatch.setattr(main, "configure_observability", Mock())
    client = Mock(spec=AsyncOpenAI)
    client.responses.create = AsyncMock(return_value=Mock(status="completed", output_text="Check the trace ID."))
    return client


def send(model: Mock, surface: str = "personal", /, **overrides: object) -> list[str]:
    activity = {
        "type": "message",
        "id": "turn-1",
        "channelId": "msteams",
        "serviceUrl": "https://smba.trafficmanager.net/teams/",
        "conversation": {"id": "chat", "tenantId": TENANT, "conversationType": surface},
        "from": {"id": "sender", "aadObjectId": USER},
        "recipient": {"id": "agent", "role": "agenticUser"},
        "text": "The chatbot timed out.",
        "deliveryMode": "expectReplies",
        **overrides,
    }

    async def post() -> list[str]:
        host = main.build_host(model, "test-deployment")
        transport = httpx.ASGITransport(app=host)
        async with httpx.AsyncClient(transport=transport, base_url="http://localhost") as client:
            response = await client.post("/activity/messages", json=activity)
            response.raise_for_status()
            return [item["text"] for item in response.json()["activities"]]

    return asyncio.run(post())


def test_direct_message(model: Mock) -> None:
    assert send(model) == ["Check the trace ID."]
    request = model.responses.create.call_args.kwargs
    assert request["model"] == "test-deployment"
    assert request["input"] == [{"role": "user", "content": "The chatbot timed out."}]
    assert request["store"] is False
    assert "tools" not in request


@pytest.mark.parametrize("surface", ["channel", "groupChat"])
def test_shared_chat_requires_recipient_mention(model: Mock, surface: str) -> None:
    mention = {"type": "mention", "text": "<at>Super</at>", "mentioned": {"id": "other"}}
    text = "<at>Super</at> What should I check?"
    assert send(model, surface, text=text) == []
    assert send(model, surface, text=text, entities=[mention]) == []
    model.responses.create.assert_not_called()

    mention["mentioned"] = {"id": "agent"}
    assert send(model, surface, text=text, entities=[mention]) == ["Check the trace ID."]
    assert model.responses.create.call_args.kwargs["input"][0]["content"] == "What should I check?"


@pytest.mark.parametrize("overrides", [
    {"channelId": "emulator"},
    {"type": "typing"},
    {"conversation": {"id": "chat", "conversationType": "personal", "tenantId": USER}},
    {"from": {"id": "unknown"}},
    {"from": {"id": "other", "aadObjectId": TENANT}},
    {"serviceUrl": "https://smba.trafficmanager.net.example.com/"},
])
def test_ignored_activity(model: Mock, overrides: dict[str, object], caplog: pytest.LogCaptureFixture) -> None:
    assert send(model, **overrides) == []
    model.responses.create.assert_not_called()
    assert "The chatbot timed out." not in caplog.text


@pytest.mark.parametrize("text", ["   ", "x" * (main.MAX_MESSAGE_CHARS + 1)])
def test_invalid_text_does_not_reach_model(model: Mock, text: str) -> None:
    assert send(model, text=text)[0].startswith("Please ")
    model.responses.create.assert_not_called()


def test_model_errors_and_filtered_output_are_not_disclosed(model: Mock, caplog: pytest.LogCaptureFixture) -> None:
    model.responses.create.side_effect = [
        OpenAIError("private model error"),
        Mock(status="incomplete", output_text="blocked partial content"),
    ]
    assert send(model) == [main.MODEL_ERROR]
    assert send(model) == [main.MODEL_ERROR]
    assert "private model error" not in caplog.text


def test_missing_pilot_config_fails_closed(model: Mock, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("TEAMS_PILOT_USER_IDS", "")
    with pytest.raises(ValueError):
        main.build_host(model, "test-deployment")
