"""Hermetic coverage for server and hosted-agent resource ownership."""

import asyncio
import importlib
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest

from tools import github_mcp_tools
from utils import (
    azure_ai_foundry,
    azure_ai_search,
    azure_cosmosdb,
    azure_credential,
    azure_keyvault,
    azure_monitor,
    azure_storage,
    client_lifecycle,
    teams_image,
)
from utils.background_tasks import BackgroundTaskTracker


_SINGLETONS = [
    (azure_ai_search, "_client", "close_search_client"),
    (azure_keyvault, "_client", "close_keyvault_client"),
    (azure_monitor, "_logs_client", "close_logs_client"),
    (teams_image, "_bot_credential", "close_bot_credential"),
    (azure_credential, "_credential", "close_credential"),
    (azure_storage, "_blob_service_client", "close_storage_client"),
]


@pytest.mark.asyncio
@pytest.mark.parametrize("module,attribute,closer_name", _SINGLETONS)
@pytest.mark.parametrize("created", [False, True])
@pytest.mark.parametrize("fails", [False, True])
async def test_singleton_cleanup_is_idempotent(
    monkeypatch, module, attribute, closer_name, created, fails
) -> None:
    close = AsyncMock(side_effect=RuntimeError("close failed") if fails else None)
    monkeypatch.setattr(module, attribute, SimpleNamespace(close=close) if created else None)
    closer = getattr(module, closer_name)
    if created and fails:
        with pytest.raises(RuntimeError, match="close failed"):
            await closer()
    else:
        await closer()
    await closer()
    assert getattr(module, attribute) is None
    assert close.await_count == int(created)


@pytest.mark.asyncio
@pytest.mark.parametrize("fails", [False, True])
async def test_cosmos_cleanup_resets_client_and_proxies(monkeypatch, fails) -> None:
    close = AsyncMock(side_effect=RuntimeError("close failed") if fails else None)
    monkeypatch.setattr(azure_cosmosdb, "_client", SimpleNamespace(__aexit__=close))
    proxy_names = (
        "_mapping_container", "_mirror_mapping_container", "_message_container",
        "_episode_container", "_qa_records_container", "_feedback_container",
    )
    for name in proxy_names:
        monkeypatch.setattr(azure_cosmosdb, name, object())
    if fails:
        with pytest.raises(RuntimeError, match="close failed"):
            await azure_cosmosdb.close_cosmos_client()
    else:
        await azure_cosmosdb.close_cosmos_client()
    await azure_cosmosdb.close_cosmos_client()
    close.assert_awaited_once_with(None, None, None)
    assert azure_cosmosdb._client is None
    assert all(getattr(azure_cosmosdb, name) is None for name in proxy_names)


@pytest.mark.asyncio
@pytest.mark.parametrize("failed_client", [None, 0, 1, 2])
async def test_search_closes_all_owned_clients_but_not_credential(
    monkeypatch, failed_client, caplog
) -> None:
    clients = [SimpleNamespace(close=AsyncMock()) for _ in range(3)]
    credential = SimpleNamespace(close=AsyncMock())
    monkeypatch.setattr(azure_ai_search, "get_credential", lambda: credential)
    for constructor, client in zip(
        ("KnowledgeBaseRetrievalClient", "AzureSearchClient", "SearchIndexerClient"),
        clients,
    ):
        monkeypatch.setattr(azure_ai_search, constructor, MagicMock(return_value=client))
    search = azure_ai_search.SearchClient()
    if failed_client is not None:
        clients[failed_client].close.side_effect = RuntimeError("close failed")
    await search.close()
    await search.close()
    for client in clients:
        client.close.assert_awaited_once()
    credential.close.assert_not_awaited()
    if failed_client is not None:
        assert "Shutdown cleanup failed" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("failed_client", [None, 0, 1, 2, 3, 4, 5])
async def test_foundry_cleanup_attempts_every_transport_once(monkeypatch, failed_client) -> None:
    clients = [SimpleNamespace(close=AsyncMock()) for _ in range(6)]
    monkeypatch.setattr(azure_ai_foundry, "_embedding_client", clients[0])
    monkeypatch.setattr(azure_ai_foundry, "_openai_clients", {"one": clients[1], "two": clients[2]})
    monkeypatch.setattr(
        azure_ai_foundry, "_agent_client",
        SimpleNamespace(client=clients[3], project_client=clients[4]),
    )
    monkeypatch.setattr(azure_ai_foundry, "_project_client", clients[5])
    monkeypatch.setattr(azure_ai_foundry, "_stateless_session_ids", {("agent", "v1"): "session"})
    if failed_client is not None:
        clients[failed_client].close.side_effect = RuntimeError("close failed")
    await azure_ai_foundry.close_clients()
    await azure_ai_foundry.close_clients()
    for client in clients:
        client.close.assert_awaited_once()
    assert azure_ai_foundry._embedding_client is None
    assert azure_ai_foundry._agent_client is None
    assert azure_ai_foundry._project_client is None
    assert not azure_ai_foundry._openai_clients
    assert not azure_ai_foundry._stateless_session_ids


@pytest.mark.asyncio
@pytest.mark.parametrize("source", ["scoped", "injected", "shared"])
@pytest.mark.parametrize("exit_mode", ["normal", "error", "cancel"])
async def test_chat_service_closes_only_request_owned_clients(
    monkeypatch, source, exit_mode
) -> None:
    from models.chat import ChatRequest, ChatResponse, Message
    from services import chat_service
    from services.chat_service import ChatService

    clients = [
        SimpleNamespace(close=AsyncMock(side_effect=RuntimeError("close failed")))
        for _ in range(2)
    ]
    client = clients[0]
    project = SimpleNamespace(get_openai_client=MagicMock(side_effect=clients), close=AsyncMock())
    service = ChatService(
        project_client=project if source != "shared" else None,
        openai_client=client if source == "injected" else None,
    )
    monkeypatch.setattr(chat_service, "get_project_client", lambda: project)
    monkeypatch.setattr(chat_service, "get_openai_client", lambda _: client)
    monkeypatch.setattr(service, "_resolve_agent_configuration", lambda _: ("agent", "1"))
    monkeypatch.setattr(service, "_resolve_request_version", AsyncMock(return_value=None))
    agent = SimpleNamespace(name="agent", version="1")
    monkeypatch.setattr(service, "_get_agent", AsyncMock(return_value=agent))
    response = ChatResponse(id="response", answer="answer", has_result=True)
    error = (
        asyncio.CancelledError() if exit_mode == "cancel"
        else ValueError("request failed") if exit_mode == "error"
        else None
    )
    invoke = AsyncMock(return_value=response, side_effect=error)
    monkeypatch.setattr(service, "_chat_with_client", invoke)
    request = ChatRequest(
        tenant_id="typespec_channel_qa_bot",
        message=Message(role="user", content="question"),
    )
    if error is None:
        assert await service.chat(request) is response
        assert await service.chat(request) is response
        assert project.get_openai_client.call_count == (2 if source == "scoped" else 0)
    else:
        with pytest.raises(type(error)) as raised:
            await service.chat(request)
        assert raised.value is error
    assert client.close.await_count == int(source == "scoped")
    assert clients[1].close.await_count == int(source == "scoped" and error is None)
    project.close.assert_not_awaited()
    last_client = clients[1] if source == "scoped" and error is None else client
    invoke.assert_awaited_with(request, agent, last_client)


@pytest.mark.asyncio
@pytest.mark.parametrize("construction_fails", [False, True])
async def test_github_mcp_http_client_cleanup(monkeypatch, construction_fails) -> None:
    monkeypatch.setattr(github_mcp_tools, "_mcp_http_clients", set())
    monkeypatch.setattr(
        github_mcp_tools, "_get_github_token", AsyncMock(return_value=("test-token", None))
    )
    monkeypatch.setattr(github_mcp_tools, "_validate_mcp_endpoint", AsyncMock(return_value=True))
    constructor = MagicMock(
        side_effect=RuntimeError("tool failed") if construction_fails else None
    )
    monkeypatch.setattr(github_mcp_tools, "MCPStreamableHTTPTool", constructor)
    if construction_fails:
        with pytest.raises(RuntimeError, match="tool failed"):
            await github_mcp_tools.create_github_mcp_tool()
    else:
        await github_mcp_tools.create_github_mcp_tool()
    client = constructor.call_args.kwargs["http_client"]
    assert not client.is_closed
    await github_mcp_tools.close_github_mcp_clients()
    await github_mcp_tools.close_github_mcp_clients()
    assert client.is_closed
    assert not github_mcp_tools._mcp_http_clients


_SHARED_CLOSERS = [
    (github_mcp_tools, "close_github_mcp_clients"),
    (azure_ai_foundry, "close_clients"),
    (azure_cosmosdb, "close_cosmos_client"),
    (azure_storage, "close_storage_client"),
    (azure_ai_search, "close_search_client"),
    (azure_keyvault, "close_keyvault_client"),
    (azure_monitor, "close_logs_client"),
    (teams_image, "close_bot_credential"),
    (azure_credential, "close_credential"),
]


@pytest.fixture
def shared_cleanup(monkeypatch):
    calls = []
    mocks = {}
    monkeypatch.setattr(BackgroundTaskTracker, "_instance", BackgroundTaskTracker())
    for module, name in _SHARED_CLOSERS:
        async def close(name=name):
            calls.append(name)
        mocks[name] = AsyncMock(side_effect=close)
        monkeypatch.setattr(module, name, mocks[name])
    return calls, mocks


@pytest.mark.asyncio
@pytest.mark.parametrize("failed_name", [name for _, name in _SHARED_CLOSERS] + ["owned", "tasks"])
async def test_shutdown_isolates_each_failure_and_closes_credential_last(
    monkeypatch, shared_cleanup, failed_name, caplog
) -> None:
    calls, mocks = shared_cleanup
    mocks["owned"] = AsyncMock()
    mocks["tasks"] = AsyncMock()
    monkeypatch.setattr(BackgroundTaskTracker.instance(), "shutdown", mocks["tasks"])
    mocks[failed_name].side_effect = RuntimeError("close failed")
    await client_lifecycle.shutdown_clients(mocks["owned"])
    for close in mocks.values():
        close.assert_awaited_once()
    assert calls == [name for _, name in _SHARED_CLOSERS if name != failed_name]
    assert "Shutdown cleanup failed" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("exit_mode", ["normal", "error", "cancel", "startup_error"])
async def test_server_lifespan_always_cleans_up(monkeypatch, shared_cleanup, exit_mode) -> None:
    import server

    calls, mocks = shared_cleanup
    monkeypatch.setattr(server.app_config, "init", AsyncMock())
    mocks["close_clients"].side_effect = RuntimeError("close failed")
    if exit_mode == "startup_error":
        server.app_config.init.side_effect = ValueError("startup failed")

    async def run():
        async with server.lifespan(server.app):
            if exit_mode == "error":
                raise ValueError("request failed")
            if exit_mode == "cancel":
                raise asyncio.CancelledError()

    if exit_mode == "normal":
        await run()
    else:
        with pytest.raises(asyncio.CancelledError if exit_mode == "cancel" else ValueError):
            await run()
    for close in mocks.values():
        close.assert_awaited_once()
    assert calls[-1] == "close_credential"


_AGENTS = ("chat_agent", "azure_mcp_server_agent", "chatbot_evolution_agent")


@pytest.mark.asyncio
@pytest.mark.parametrize("agent_name", _AGENTS)
@pytest.mark.parametrize("exit_mode", ["normal", "error", "cancel", "startup_error"])
async def test_hosted_agent_shutdown(
    monkeypatch, shared_cleanup, agent_name, exit_mode
) -> None:
    calls, shared_mocks = shared_cleanup
    monkeypatch.setenv("ENABLE_SENSITIVE_DATA", "true")
    monkeypatch.setenv("CANDIDATE_APPCONFIG_ENDPOINT", "https://candidate.azconfig.io")
    module = importlib.import_module(f"agents.{agent_name}.init")
    monkeypatch.setattr(module.app_config, "init", AsyncMock())
    monkeypatch.setattr(
        module.app_config, "load", AsyncMock(return_value=SimpleNamespace(get={}.get))
    )
    monkeypatch.setattr(module, "cfg", lambda *args: "low")
    monkeypatch.setattr(module, "get_agent_client", MagicMock())
    monkeypatch.setattr(module, "get_project_client", MagicMock())
    monkeypatch.setattr(module, "create_web_search_tool", MagicMock())
    monkeypatch.setattr(module, "Agent", MagicMock())
    if hasattr(module, "MemoryContextProvider"):
        monkeypatch.setattr(module, "MemoryContextProvider", MagicMock())
    skills_source = MagicMock()
    skills_source.return_value.get_skills = AsyncMock(return_value=[])
    monkeypatch.setattr(module, "FileSkillsSource", skills_source)
    if hasattr(module, "create_tenant_skills"):
        monkeypatch.setattr(module, "create_tenant_skills", lambda _: [MagicMock()])
    if hasattr(module, "create_support_channels_skill"):
        monkeypatch.setattr(module, "create_support_channels_skill", lambda: None)

    owned = []

    def resource(name):
        async def close():
            calls.append(name)
            if name == "github":
                raise RuntimeError("tool close failed")
        client = MagicMock()
        client.close = AsyncMock(side_effect=close)
        owned.append(client)
        return client

    if agent_name == "chatbot_evolution_agent":
        for constructor in ("create_project_client", "SearchClient", "create_blob_service_client"):
            monkeypatch.setattr(module, constructor, MagicMock(return_value=resource(constructor)))
        services = [MagicMock(), MagicMock()]
        monkeypatch.setattr(module, "ChatService", MagicMock(side_effect=services))
    monkeypatch.setattr(module, "KnowledgeTools", MagicMock())
    for factory in (
        "create_ado_mcp_tool", "create_azsdk_mcp_tool", "create_github_mcp_tool",
        "create_mslearn_mcp_tool", "create_evolution_ado_mcp_tool",
    ):
        if hasattr(module, factory):
            name = "github" if factory == "create_github_mcp_tool" else factory
            monkeypatch.setattr(module, factory, AsyncMock(return_value=resource(name)))

    memory_cancelled = asyncio.Event()

    async def initialize_memory(*args):
        try:
            await asyncio.Event().wait()
        finally:
            calls.append("memory_cancelled")
            memory_cancelled.set()

    if hasattr(module, "ensure_user_memory_store"):
        monkeypatch.setattr(module, "ensure_user_memory_store", initialize_memory)

    async def serve():
        await asyncio.sleep(0)
        if exit_mode == "error":
            raise ValueError("server failed")
        if exit_mode == "cancel":
            raise asyncio.CancelledError()

    host = MagicMock()
    host.return_value.run_async = AsyncMock(side_effect=serve)
    monkeypatch.setattr(module, "ResponsesHostServer", host)
    if exit_mode == "startup_error":
        skills_source.return_value.get_skills.side_effect = ValueError("skills failed")
    if exit_mode == "normal":
        await module.main()
    else:
        with pytest.raises(asyncio.CancelledError if exit_mode == "cancel" else ValueError):
            await module.main()
    for client in owned:
        client.close.assert_awaited_once()
    for close in shared_mocks.values():
        close.assert_awaited_once()
    assert calls[-1] == "close_credential"
    if agent_name != "chatbot_evolution_agent":
        assert memory_cancelled.is_set()
        assert calls[0] == "memory_cancelled"
    assert not BackgroundTaskTracker.instance()._tasks
