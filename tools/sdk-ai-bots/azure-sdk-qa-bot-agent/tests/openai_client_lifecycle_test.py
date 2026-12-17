"""Offline tests for OpenAI client reuse and cleanup ownership."""

from __future__ import annotations

from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock, call

import pytest
import pytest_asyncio

from models.chat import Message
from models.intention import IntentionRequest
from services import chatbot_evolution_agent_service
from services.chat_service import ChatService
from services.chatbot_evolution_agent_service import ChatbotEvolutionAgentService
from services.intention_service import IntentionService
from services.thread_memory_service import ThreadMemoryService
from utils import azure_ai_foundry


@pytest_asyncio.fixture
async def project(monkeypatch):
    project = MagicMock()
    project.close = AsyncMock()
    project.get_openai_client.side_effect = lambda **kwargs: AsyncMock()
    monkeypatch.setattr(azure_ai_foundry, "_project_client", project)
    monkeypatch.setattr(azure_ai_foundry, "_default_openai_client", None)
    monkeypatch.setattr(azure_ai_foundry, "_openai_clients", {})
    monkeypatch.setattr(azure_ai_foundry, "_embedding_client", None)
    monkeypatch.setattr(azure_ai_foundry, "_agent_client", None)
    monkeypatch.setattr(azure_ai_foundry, "_stateless_session_ids", {})
    yield project
    await azure_ai_foundry.close_clients()


@pytest.mark.asyncio
async def test_default_client_is_lazy_reused_and_distinct_from_agent_clients(project):
    project.get_openai_client.assert_not_called()
    default_client = azure_ai_foundry.get_default_openai_client()
    assert azure_ai_foundry.get_default_openai_client() is default_client
    agent_client = azure_ai_foundry.get_openai_client("chat-agent")
    assert azure_ai_foundry.get_openai_client("chat-agent") is agent_client
    assert default_client is not agent_client
    assert project.get_openai_client.call_args_list == [
        call(), call(agent_name="chat-agent"),
    ]

    await azure_ai_foundry.close_clients()
    await azure_ai_foundry.close_clients()

    default_client.close.assert_awaited_once()
    agent_client.close.assert_awaited_once()
    project.close.assert_awaited_once()
    assert azure_ai_foundry._default_openai_client is None
    assert not azure_ai_foundry._openai_clients
    assert azure_ai_foundry._project_client is None


@pytest.mark.asyncio
async def test_shared_client_can_be_recreated_after_shutdown(project, monkeypatch):
    first = azure_ai_foundry.get_default_openai_client()
    await azure_ai_foundry.close_clients()
    monkeypatch.setattr(azure_ai_foundry, "_project_client", project)

    second = azure_ai_foundry.get_default_openai_client()

    assert second is not first
    first.close.assert_awaited_once()
    second.close.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("service_type", [ChatService, ChatbotEvolutionAgentService])
async def test_explicit_project_clients_are_cached_per_agent_and_instance(
    service_type, monkeypatch,
):
    name = "first-agent"
    settings = lambda key, default=None: name
    monkeypatch.setattr(chatbot_evolution_agent_service, "cfg", settings)
    project = MagicMock()
    project.close = AsyncMock()
    project.get_openai_client.side_effect = lambda **kwargs: AsyncMock()
    service = service_type(project_client=project)
    if isinstance(service, ChatService):
        service._settings = settings
    other_service = service_type(project_client=project)
    if isinstance(other_service, ChatService):
        other_service._settings = settings

    first = service._get_openai_client()
    assert service._get_openai_client() is first
    other = other_service._get_openai_client()
    assert other is not first
    name = "second-agent"
    second = service._get_openai_client()
    assert second is not first
    assert service._get_openai_client() is second
    assert project.get_openai_client.call_args_list == [
        call(agent_name="first-agent"),
        call(agent_name="first-agent"),
        call(agent_name="second-agent"),
    ]

    await service.close()
    await service.close()

    first.close.assert_awaited_once()
    second.close.assert_awaited_once()
    other.close.assert_not_awaited()
    project.close.assert_not_awaited()
    await other_service.close()
    other.close.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("service_type", [ChatService, ChatbotEvolutionAgentService])
async def test_default_service_borrows_shared_client(service_type, project):
    service = service_type()
    assert service._get_project_client() is project
    client = service._get_openai_client()
    assert service._get_openai_client() is client

    await service.close()
    client.close.assert_not_awaited()
    project.close.assert_not_awaited()
    project.get_openai_client.assert_called_once()

    await azure_ai_foundry.close_clients()
    client.close.assert_awaited_once()


@pytest.mark.asyncio
async def test_chat_service_does_not_close_injected_openai_client():
    project = MagicMock()
    client = AsyncMock()
    service = ChatService(project_client=project, openai_client=client)
    assert service._get_openai_client("first") is client
    assert service._get_openai_client("second") is client

    await service.close()
    await service.close()

    client.close.assert_not_awaited()
    project.get_openai_client.assert_not_called()
    project.close.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("service_type", [ChatService, ChatbotEvolutionAgentService])
async def test_unused_service_cleanup_does_not_create_clients(service_type, project):
    await service_type(project_client=project).close()
    await service_type().close()

    project.get_openai_client.assert_not_called()
    project.close.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", ["shared", ChatService, ChatbotEvolutionAgentService])
async def test_failed_creation_is_not_cached(owner, project):
    client = AsyncMock()
    project.get_openai_client.side_effect = [RuntimeError("unavailable"), client]
    service = None if owner == "shared" else owner(project_client=project)
    getter = (
        azure_ai_foundry.get_default_openai_client
        if service is None else service._get_openai_client
    )
    with pytest.raises(RuntimeError, match="unavailable"):
        getter()
    assert getter() is client
    assert getter() is client
    assert project.get_openai_client.call_count == 2
    if service is not None:
        await service.close()
        client.close.assert_awaited_once()


@pytest.mark.asyncio
async def test_intention_and_episode_extraction_share_non_agent_client(project):
    client = AsyncMock()
    project.get_openai_client.return_value = client
    project.get_openai_client.side_effect = None
    client.chat.completions.create.side_effect = [
        SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(
            content='{"should_respond":false,"reason":"out_of_scope"}',
        ))]),
        SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="null"))]),
    ]
    intention = IntentionService()
    request = IntentionRequest(message=Message(role="user", content="A question"))

    result = await intention._classify_with_llm(request)
    episode = await ThreadMemoryService()._call_llm("A thread")

    assert not result.should_respond
    assert result.reason == "out_of_scope"
    assert episode is None
    project.get_openai_client.assert_called_once_with()
    assert client.chat.completions.create.await_count == 2
    intention_call, memory_call = client.chat.completions.create.await_args_list
    assert intention_call.kwargs["model"] == "gpt-4o-mini"
    assert intention_call.kwargs["reasoning_effort"] == "low"
    assert memory_call.kwargs["model"] == "gpt-4.1"
    assert memory_call.kwargs["temperature"] == 0.2
    client.close.assert_not_awaited()
    await azure_ai_foundry.close_clients()
    client.close.assert_awaited_once()


@pytest.mark.asyncio
async def test_llm_failures_preserve_fallbacks_and_keep_shared_client(project):
    client = azure_ai_foundry.get_default_openai_client()
    client.chat.completions.create.side_effect = RuntimeError("unavailable")
    request = IntentionRequest(message=Message(role="user", content="A question"))

    result = await IntentionService()._classify_with_llm(request)
    assert result.should_respond
    assert result.reason == "llm_error_default_respond"
    assert await ThreadMemoryService()._call_llm("A thread") is None
    project.get_openai_client.assert_called_once_with()
    client.close.assert_not_awaited()
