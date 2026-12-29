"""Content-bearing operations preserve their results without logging payloads."""

from __future__ import annotations

import json
import logging
import sys
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock

import httpx
import pytest
from agent_framework import Message
from azure.core.exceptions import HttpResponseError, ODataV4Format
from openai import APIStatusError, BadRequestError, NotFoundError
from openai.types.responses import (
    ResponseFunctionToolCall,
    ResponseFunctionToolCallOutputItem,
)
from openai.types.responses.response import IncompleteDetails
from openai.types.responses.response_error import ResponseError
from pydantic import ValidationError
from pydantic_core import PydanticCustomError

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from models.chat import ChatRequest, Message as ChatMessage
from models.conversation import ConversationType
from models.feedback import ChatbotEvolutionAgentResult
from models.knowledge import KnowledgeChunk
from models.knowledge_retrieve import KnowledgeRetrieveRequest
from models.qa_record import FeedbackStatus, QARecord, QAStatus
from services.chat_service import ChatService
from services.chatbot_evolution_agent_service import ChatbotEvolutionAgentService
from services.knowledge_service import KnowledgeService
from services.thread_memory_service import ThreadMemoryService
from tools.knowledge_tools import KnowledgeTools, _resolve_source_filters
from utils.azure_ai_foundry_agent import EmptyAgentResponseError, HostedAgentClient
from utils.azure_ai_search import NON_WIKI_FILTER, SearchClient
from utils.memory_context_provider import MemoryContextProvider
from utils.text_util import preprocess_message

_PRIVATE_TEXT = "private-chat-text"


@pytest.mark.parametrize(
    "message, expected",
    [
        (_PRIVATE_TEXT, _PRIVATE_TEXT),
        (f"<p>[branch:feature/test] {_PRIVATE_TEXT}</p>", _PRIVATE_TEXT),
        ("", ""),
    ],
)
def test_preprocessing_logs_only_metadata(message, expected, caplog) -> None:
    caplog.set_level(logging.DEBUG)

    assert preprocess_message(message) == expected

    assert _PRIVATE_TEXT not in caplog.text
    assert f"output_len={len(expected)}" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("user_text", [_PRIVATE_TEXT, ""])
async def test_episode_search_logs_only_metadata(user_text, monkeypatch, caplog) -> None:
    monkeypatch.setattr(
        "utils.memory_context_provider.cfg", lambda key, default="": default
    )
    monkeypatch.setattr(
        "utils.memory_context_provider.get_user_store_name", lambda: None
    )
    provider = MemoryContextProvider(SimpleNamespace())
    embed = AsyncMock(return_value=[0.1, 0.2])
    episodes = [{"id": "episode-1", "similarity_score": 0.9}]
    search = AsyncMock(return_value=episodes)
    monkeypatch.setattr(provider, "_generate_query_embedding", embed)
    monkeypatch.setattr("utils.memory_context_provider.search_episodes_by_vector", search)
    context = SimpleNamespace(input_messages=[Message("user", [user_text])])
    caplog.set_level(logging.DEBUG)

    result = await provider._search_episodes(context, "test-tenant")

    if user_text:
        assert result == episodes
        embed.assert_awaited_once_with(user_text)
        search.assert_awaited_once_with("test-tenant", [0.1, 0.2], top_k=2)
    else:
        assert result == []
        embed.assert_not_awaited()
        search.assert_not_awaited()
    assert _PRIVATE_TEXT not in caplog.text
    assert f"user_text_len={len(user_text)}" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "code, reason, expected_code, expected_reason",
    [
        ("server_error", "max_output_tokens", "server_error", "max_output_tokens"),
        ("rate_limit_exceeded", "content_filter", "rate_limit_exceeded", "content_filter"),
        (_PRIVATE_TEXT, _PRIVATE_TEXT, "unknown", "unknown"),
        ([_PRIVATE_TEXT], {"message": _PRIVATE_TEXT}, "unknown", "unknown"),
        (None, None, None, None),
    ],
)
@pytest.mark.parametrize(
    "event_type",
    [
        "response.output_text.delta",
        "response.completed",
        "response.failed",
        "response.incomplete",
    ],
)
async def test_stream_logs_only_metadata(
    event_type, code, reason, expected_code, expected_reason, caplog,
) -> None:
    response = SimpleNamespace(
        output_text=_PRIVATE_TEXT,
        status="completed",
        error=ResponseError.model_construct(
            code=code, message=_PRIVATE_TEXT,
        ) if code is not None else None,
        incomplete_details=IncompleteDetails.model_construct(
            reason=reason,
        ) if reason is not None else None,
    )

    async def stream():
        yield SimpleNamespace(type=event_type, response=response, delta=_PRIVATE_TEXT)
        if event_type != "response.completed":
            yield SimpleNamespace(type="response.completed", response=response)

    caplog.set_level(logging.DEBUG)

    actual = await HostedAgentClient(AsyncMock())._consume_stream(stream(), "test-conv")

    assert actual is response
    assert actual.output_text == _PRIVATE_TEXT
    assert _PRIVATE_TEXT not in caplog.text
    assert f"type={event_type}" in caplog.text
    if event_type in ("response.failed", "response.incomplete"):
        assert f"error={expected_code}" in caplog.text
        assert f"incomplete_details={expected_reason}" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "raw, valid",
    [
        (
            json.dumps(
                {
                    "trigger": _PRIVATE_TEXT,
                    "reasoning_chain": ["Check configuration", "Verify the fix"],
                    "resolution": _PRIVATE_TEXT,
                    "key_insight": _PRIVATE_TEXT,
                }
            ),
            True,
        ),
        (_PRIVATE_TEXT, False),
        (json.dumps({"trigger": _PRIVATE_TEXT}), False),
        ("null", False),
        ('{"episode": null}', False),
        ("", False),
    ],
)
async def test_episode_response_logs_only_metadata(raw, valid, monkeypatch, caplog) -> None:
    create = AsyncMock(
        return_value=SimpleNamespace(
            choices=[SimpleNamespace(message=SimpleNamespace(content=raw))]
        )
    )
    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    monkeypatch.setattr(
        "services.thread_memory_service.get_project_client",
        lambda: SimpleNamespace(get_openai_client=lambda: client),
    )
    monkeypatch.setattr("services.thread_memory_service.cfg", lambda key, default: default)
    service = ThreadMemoryService()
    caplog.set_level(logging.DEBUG)

    episode = await service._call_llm(_PRIVATE_TEXT)

    assert (episode is not None) == valid
    if episode is not None:
        assert episode.trigger == _PRIVATE_TEXT
        assert episode.resolution == _PRIVATE_TEXT
    assert create.await_args.kwargs["messages"][1]["content"] == _PRIVATE_TEXT
    assert _PRIVATE_TEXT not in caplog.text
    assert f"response_len={len(raw)}" in caplog.text
    if valid:
        assert "outcome=episode" in caplog.text
    elif raw in ("null", '{"episode": null}'):
        assert "outcome=no_episode" in caplog.text
    elif raw == json.dumps({"trigger": _PRIVATE_TEXT}):
        assert "outcome=invalid_episode" in caplog.text
        assert "'error_count': 3" in caplog.text
        assert "'field': 'reasoning_chain', 'category': 'missing'" in caplog.text
    else:
        assert "outcome=invalid_json" in caplog.text
        assert "'reason': 'expecting_value'" in caplog.text


@pytest.mark.parametrize(
    "raw, reason",
    [
        (f'{{"trigger":"{_PRIVATE_TEXT}","resolution":}}', "expecting_value"),
        (f'{{"trigger" "{_PRIVATE_TEXT}"}}', "expecting_colon"),
        (f'{{"trigger":"{_PRIVATE_TEXT}" "resolution":"text"}}', "expecting_comma"),
        (f'{{"trigger":"{_PRIVATE_TEXT}', "unterminated_string"),
        (f'{{"trigger":"{_PRIVATE_TEXT}","resolution":"\\q"}}', "invalid_escape"),
        (f'{{"trigger":"{_PRIVATE_TEXT}"}} extra', "extra_data"),
    ],
)
def test_episode_json_failure_retains_reason_and_position(raw, reason, caplog):
    try:
        json.loads(raw)
    except json.JSONDecodeError as error:
        line, column, offset = error.lineno, error.colno, error.pos
    else:
        pytest.fail("Expected invalid JSON")

    assert ThreadMemoryService._parse_episode(raw) is None

    assert f"'reason': '{reason}'" in caplog.text
    assert f"'line': {line}" in caplog.text
    assert f"'column': {column}" in caplog.text
    assert f"'offset': {offset}" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text


def test_episode_validation_retains_declared_fields_and_categories(caplog):
    raw = json.dumps({
        "trigger": _PRIVATE_TEXT,
        "reasoning_chain": [_PRIVATE_TEXT],
        "resolution": _PRIVATE_TEXT,
        "key_insight": _PRIVATE_TEXT,
        "confidence": 2,
    })

    assert ThreadMemoryService._parse_episode(raw) is None

    assert "'error_count': 2" in caplog.text
    assert "'field': 'reasoning_chain', 'category': 'too_short'" in caplog.text
    assert "'field': 'confidence', 'category': 'less_than_equal'" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text


def test_episode_validation_excludes_custom_error_details(monkeypatch, caplog):
    from models.episode import Episode

    error = ValidationError.from_exception_data(
        "Episode",
        [{
            "type": PydanticCustomError(_PRIVATE_TEXT, _PRIVATE_TEXT, {"secret": _PRIVATE_TEXT}),
            "loc": (_PRIVATE_TEXT,),
            "input": _PRIVATE_TEXT,
        }],
    )
    monkeypatch.setattr(
        Episode, "model_validate", lambda data: (_ for _ in ()).throw(error),
    )

    assert ThreadMemoryService._parse_episode(json.dumps({"trigger": _PRIVATE_TEXT})) is None

    assert "'field': 'unknown', 'category': 'unknown'" in caplog.text
    assert "'error_count': 1" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text


def test_episode_validation_bounds_details_but_preserves_error_count(caplog):
    raw = json.dumps({
        "trigger": _PRIVATE_TEXT, "symptoms": [42] * 20,
        "reasoning_chain": ["Check", "Verify"], "resolution": _PRIVATE_TEXT,
        "key_insight": _PRIVATE_TEXT,
    })

    assert ThreadMemoryService._parse_episode(raw) is None

    assert "'error_count': 20" in caplog.text
    assert caplog.text.count("'field': 'symptoms', 'category': 'string_type'") == 10
    assert _PRIVATE_TEXT not in caplog.text


def test_episode_json_failure_excludes_unrecognized_decoder_details(monkeypatch, caplog):
    error = json.JSONDecodeError(_PRIVATE_TEXT, _PRIVATE_TEXT, 0)
    error.lineno = _PRIVATE_TEXT
    error.colno = True
    error.pos = -1
    monkeypatch.setattr(
        "services.thread_memory_service.json.loads",
        lambda raw: (_ for _ in ()).throw(error),
    )

    assert ThreadMemoryService._parse_episode(_PRIVATE_TEXT) is None

    assert "'reason': 'unknown'" in caplog.text
    assert "'line': None, 'column': None, 'offset': None" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("valid", [True, False])
async def test_evolution_result_logs_only_metadata(valid, monkeypatch, caplog) -> None:
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="job-1",
        tenant_id="test-tenant",
        conversation_id="test-conv",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.ongoing,
        first_seen_at=now,
        created_at=now,
        updated_at=now,
    )
    raw = json.dumps(
        {"outcome": "no_issue", "reasoning": _PRIVATE_TEXT, "confidence": 0.9}
        if valid else {"reasoning": _PRIVATE_TEXT}
    )
    service = ChatbotEvolutionAgentService()
    monkeypatch.setattr(service, "_load_job", AsyncMock(return_value=record))
    invoke = AsyncMock(return_value=raw)
    monkeypatch.setattr(service, "_invoke_agent", invoke)
    save = AsyncMock()
    monkeypatch.setattr("services.chatbot_evolution_agent_service.upsert_qa_record", save)
    caplog.set_level(logging.DEBUG)

    result = await service.run_job(record.id, record.tenant_id)

    invoke.assert_awaited_once()
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    if valid:
        assert result == ChatbotEvolutionAgentResult.model_validate_json(raw)
        assert persisted.feedback is None
        assert persisted.reasoning == _PRIVATE_TEXT
        assert f"response_len={len(raw)}" in caplog.text
        assert "outcome=no_issue" in caplog.text
    else:
        assert result is None
        assert persisted.feedback is not None
        assert persisted.feedback.status == FeedbackStatus.failed
        assert "error_type=ValidationError" in caplog.text
    assert "job-1" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text


@pytest.mark.asyncio
async def test_knowledge_search_logs_only_metadata(caplog) -> None:
    chunk = KnowledgeChunk(
        chunk_id="chunk-1", source="typespec_docs", title="test.md",
        content="Retrieved evidence", rerank_score=0.9,
    )
    search = SimpleNamespace(
        fused_search=AsyncMock(return_value=[chunk]),
        deduplicate_chunks=SearchClient.deduplicate_chunks,
        top_k=5,
        expand_by_hierarchy=AsyncMock(return_value=chunk),
    )
    queries = [f"{_PRIVATE_TEXT}-{index}" for index in range(4)]
    caplog.set_level(logging.DEBUG)

    result = await KnowledgeTools(search_client=search).search_knowledge_base(
        queries=queries, sources=["typespec_docs"],
    )

    search.fused_search.assert_awaited_once_with(
        queries[:3],
        {"typespec_docs": "context_id eq 'typespec_docs'"},
        extra_filter=NON_WIKI_FILTER,
        use_agentic=False,
    )
    assert len(result.results) == 1
    assert result.results[0].content == chunk.content
    assert _PRIVATE_TEXT not in caplog.text
    assert "query_count=3" in caplog.text


@pytest.mark.asyncio
async def test_retriever_failure_logs_only_metadata(monkeypatch, caplog) -> None:
    client = object.__new__(SearchClient)
    chunk = KnowledgeChunk(chunk_id="chunk-1", title="test.md", content="Evidence")
    vector = AsyncMock(side_effect=RuntimeError(f"Failed query: {_PRIVATE_TEXT}"))
    keyword = AsyncMock(return_value=[chunk])
    monkeypatch.setattr(client, "vector_search", vector)
    monkeypatch.setattr(client, "keyword_search", keyword)
    monkeypatch.setattr(type(client), "candidate_top_k", property(lambda self: 5))
    caplog.set_level(logging.DEBUG)

    results = await client.fused_search([_PRIVATE_TEXT], {"typespec_docs": "filter"})

    assert [result.chunk_id for result in results] == [chunk.chunk_id]
    for retriever in (vector, keyword):
        assert retriever.await_args.kwargs["query"] == _PRIVATE_TEXT
    assert _PRIVATE_TEXT not in caplog.text
    assert f"query_len={len(_PRIVATE_TEXT)}" in caplog.text
    assert "error_type=RuntimeError" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "error_class, status, code",
    [
        (BadRequestError, 400, None),
        (NotFoundError, 404, None),
        (APIStatusError, 500, None),
        (APIStatusError, 500, "server_error"),
        (APIStatusError, 503, "server_error"),
        (APIStatusError, 429, "rate_limit_exceeded"),
        (APIStatusError, 500, _PRIVATE_TEXT),
        (APIStatusError, 424, "session_not_ready"),
        (BadRequestError, 400, "content_filter"),
        (RuntimeError, None, None),
    ],
)
async def test_invocation_error_logs_only_metadata(error_class, status, code, caplog) -> None:
    error = (
        error_class(_PRIVATE_TEXT)
        if status is None else error_class(
            _PRIVATE_TEXT,
            response=httpx.Response(
                status, request=httpx.Request("POST", "https://example.test")
            ),
            body={"code": code, "message": _PRIVATE_TEXT},
        )
    )
    client = SimpleNamespace(responses=SimpleNamespace(create=AsyncMock(side_effect=error)))
    hosted = HostedAgentClient(
        client, max_retries=1, retry_delay=0, session_ready_max_attempts=2,
    )
    caplog.set_level(logging.DEBUG)

    if code == "content_filter":
        _, response = await hosted.invoke(conversation_items=[], agent_ref={})
        assert response.id == "content-filter"
    else:
        with pytest.raises(RuntimeError, match=_PRIVATE_TEXT):
            await hosted.invoke(conversation_items=[], agent_ref={})
    assert _PRIVATE_TEXT not in caplog.text
    assert f"error_type={error_class.__name__}" in caplog.text
    if status is not None:
        assert f"status_code={status}" in caplog.text
        expected_code = "unknown" if code in (None, _PRIVATE_TEXT) else code
        assert f"error_code={expected_code}" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("status", [_PRIVATE_TEXT, True, 700])
async def test_invocation_rejects_untrusted_http_metadata(status, caplog) -> None:
    error = APIStatusError(
        _PRIVATE_TEXT,
        response=httpx.Response(
            500, request=httpx.Request("POST", "https://example.test"),
        ),
        body={"code": _PRIVATE_TEXT, "message": _PRIVATE_TEXT},
    )
    error.status_code = status
    create = AsyncMock(side_effect=error)
    client = SimpleNamespace(responses=SimpleNamespace(create=create))
    caplog.set_level(logging.DEBUG)

    with pytest.raises(RuntimeError) as raised:
        await HostedAgentClient(client, max_retries=1, retry_delay=0).invoke(
            conversation_items=[], agent_ref={},
        )

    assert raised.value.__cause__ is error
    create.assert_awaited_once()
    assert _PRIVATE_TEXT not in caplog.text
    assert "status_code=None, error_code=unknown" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("early_error", [False, True])
async def test_empty_response_logs_safe_metadata_and_preserves_retries(
    early_error, monkeypatch, caplog,
) -> None:
    error = EmptyAgentResponseError(_PRIVATE_TEXT)
    response = SimpleNamespace(
        id="empty-response-1", status="completed", output_text="",
        private_message=_PRIVATE_TEXT,
    )

    async def stream():
        yield SimpleNamespace(type="response.completed", response=response)

    create = AsyncMock(
        side_effect=error if early_error else lambda **kwargs: stream()
    )
    client = SimpleNamespace(responses=SimpleNamespace(create=create))
    hosted = HostedAgentClient(client, max_retries=2, retry_delay=0)
    monkeypatch.setattr(hosted, "_poll_response", AsyncMock(return_value=response))
    caplog.set_level(logging.DEBUG)

    with pytest.raises(RuntimeError) as raised:
        await hosted.invoke(conversation_items=[], agent_ref={})

    assert isinstance(raised.value.__cause__, EmptyAgentResponseError)
    assert create.await_count == 2
    assert _PRIVATE_TEXT not in caplog.text
    if early_error:
        assert raised.value.__cause__ is error
        assert "response=None, status=None" in caplog.text
    else:
        assert "response=empty-response-1, status=completed" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["close", "poll"])
async def test_auxiliary_stream_errors_log_only_metadata(operation, caplog) -> None:
    failing = AsyncMock(side_effect=RuntimeError(_PRIVATE_TEXT))
    caplog.set_level(logging.DEBUG)

    if operation == "close":
        await HostedAgentClient(AsyncMock()).close_stream(SimpleNamespace(close=failing))
    else:
        response = SimpleNamespace(id="response-1", output_text="")
        client = SimpleNamespace(responses=SimpleNamespace(retrieve=failing))
        actual = await HostedAgentClient(client)._poll_response(
            response, max_retries=1, retry_delay=0,
        )
        assert actual is response

    failing.assert_awaited_once()
    assert _PRIVATE_TEXT not in caplog.text
    assert "error_type=RuntimeError" in caplog.text


def test_rejected_model_identifiers_log_only_metadata(caplog) -> None:
    caplog.set_level(logging.DEBUG)

    filters = _resolve_source_filters([_PRIVATE_TEXT])
    cleaned, name, link = ChatService._extract_support_channel_from_text(
        f"Answer {{{{channel:{_PRIVATE_TEXT}}}}}"
    )

    assert filters == {_PRIVATE_TEXT: f"context_id eq '{_PRIVATE_TEXT}'"}
    assert cleaned == "Answer"
    assert name is None and link is None
    assert _PRIVATE_TEXT not in caplog.text
    assert f"source_name_len={len(_PRIVATE_TEXT)}" in caplog.text
    assert f"reference_len={len(_PRIVATE_TEXT)}" in caplog.text
    assert "reason=unknown_channel" in caplog.text


def test_tool_output_validation_logs_only_metadata(caplog) -> None:
    items = [
        ResponseFunctionToolCall.model_construct(
            id="call-1", call_id="call-1", type="function_call",
            name="search_knowledge_base", arguments="{}",
        ),
        ResponseFunctionToolCallOutputItem.model_construct(
            id="output-1", call_id="call-1", type="function_call_output",
            output=json.dumps({"results": _PRIVATE_TEXT}),
        ),
    ]
    caplog.set_level(logging.DEBUG)

    assert ChatService()._extract_tool_results(items) == {}

    assert _PRIVATE_TEXT not in caplog.text
    assert "error_type=ValidationError" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["chat", "knowledge", "knowledge-service"])
async def test_propagated_errors_log_only_metadata(operation, monkeypatch, caplog) -> None:
    import server

    error = RuntimeError(_PRIVATE_TEXT)
    failing = AsyncMock(side_effect=error)
    knowledge_request = KnowledgeRetrieveRequest(
        tenant_id="typespec_channel_qa_bot", query=_PRIVATE_TEXT,
    )
    if operation == "chat":
        monkeypatch.setattr(server._chat_service, "chat", failing)
        invocation = server.handle_chat(ChatRequest(
            tenant_id="typespec_channel_qa_bot",
            message=ChatMessage(role="user", content=_PRIVATE_TEXT),
        ))
    elif operation == "knowledge":
        monkeypatch.setattr(server._knowledge_service, "retrieve", failing)
        invocation = server.retrieve_knowledge(knowledge_request)
    else:
        service = KnowledgeService()
        monkeypatch.setattr(service._knowledge_tools, "search_knowledge_base", failing)
        invocation = service.retrieve(knowledge_request)
    caplog.set_level(logging.DEBUG)

    with pytest.raises(RuntimeError) as raised:
        await invocation

    assert raised.value is error
    assert _PRIVATE_TEXT not in caplog.text
    assert "error_type=RuntimeError" in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["search_knowledge_base", "wiki_search"])
@pytest.mark.parametrize("code", ["server_error", _PRIVATE_TEXT])
async def test_knowledge_error_retains_safe_sdk_diagnostics(operation, code, monkeypatch, caplog):
    error = HttpResponseError(_PRIVATE_TEXT)
    error.status_code = 503
    error.error = ODataV4Format({"code": code, "message": _PRIVATE_TEXT, "target": _PRIVATE_TEXT})
    service = KnowledgeService()
    if operation == "wiki_search":
        monkeypatch.setattr(
            service._knowledge_tools, "search_knowledge_base",
            AsyncMock(return_value=SimpleNamespace(results=[])),
        )
    failing = AsyncMock(side_effect=error)
    monkeypatch.setattr(service._knowledge_tools, operation, failing)
    request = KnowledgeRetrieveRequest(
        tenant_id="typespec_channel_qa_bot", query=_PRIVATE_TEXT,
        with_wiki_search=operation == "wiki_search",
    )

    with pytest.raises(HttpResponseError) as raised:
        await service.retrieve(request)

    assert raised.value is error
    failing.assert_awaited_once()
    assert failing.await_args.kwargs["queries"] == [_PRIVATE_TEXT]
    assert f"operation={operation}" in caplog.text
    assert "tenant=typespec_channel_qa_bot" in caplog.text
    assert "error_type=HttpResponseError, status_code=503" in caplog.text
    assert f"error_code={'server_error' if code == 'server_error' else 'unknown'}" in caplog.text
    assert _PRIVATE_TEXT not in caplog.text
