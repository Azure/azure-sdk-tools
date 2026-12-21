"""Unit tests for HostedAgentClient invocation, retry, and stream handling.

Hermetic: the OpenAI client and its response streams are stubbed, so no real
Azure AI Foundry, network, or LLM access is required.
"""

from __future__ import annotations

import asyncio
import sys
from json import JSONDecodeError
from pathlib import Path
from unittest.mock import AsyncMock, call, patch

import httpx
import pytest

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from openai import APIStatusError, BadRequestError, NotFoundError

from utils.azure_ai_foundry_agent import (
    CONTENT_SAFETY_MESSAGE,
    HostedAgentClient,
    ConversationBrokenError,
)


class _FakeResponse:
    """Minimal stand-in for an OpenAI ``Response`` object."""

    def __init__(
        self, output_text: str = "", status: str = "completed", id: str = "resp"
    ):
        self.output_text = output_text
        self.status = status
        self.id = id


class _FakeEvent:
    """Minimal stand-in for a streaming response event."""

    def __init__(self, type: str, response: _FakeResponse | None = None):
        self.type = type
        self.response = response


async def _make_stream(events, item_delay: float = 0.0):
    """Return an async generator yielding the given events."""
    for event in events:
        if item_delay:
            await asyncio.sleep(item_delay)
        yield event


def _completed_stream(response: _FakeResponse):
    """A stream that emits a single ``response.completed`` event."""
    return _make_stream([_FakeEvent("response.completed", response)])


class _StreamWithHeaders:
    """Async-iterable stream stub exposing ``.response.headers`` and ``.close``."""

    def __init__(self, response: _FakeResponse, x_request_id: str = ""):
        self._events = [_FakeEvent("response.completed", response)]
        self.response = type(
            "_Resp", (), {"headers": {"x-request-id": x_request_id}}
        )()
        self.closed = False

    def __aiter__(self):
        return self._iter()

    async def _iter(self):
        for event in self._events:
            yield event

    async def close(self) -> None:
        self.closed = True


def _mock_client(create_side_effect):
    """Build a mock OpenAI client whose ``responses.create`` uses the side effect."""
    client = AsyncMock()
    client.responses.create = AsyncMock(side_effect=create_side_effect)
    return client


@pytest.mark.asyncio
async def test_invoke_returns_trace_id_and_closes_stream_on_success() -> None:
    """A completed response yields its trace id and the stream is closed."""
    resp = _FakeResponse(output_text="hello", status="completed", id="r1")
    stream = _StreamWithHeaders(resp, x_request_id="trace-123, trace-123")
    client = _mock_client([stream])

    trace_id, out = await HostedAgentClient(client, retry_delay=0).invoke(
        conversation_items=[],
        agent_ref={},
    )

    assert out is resp
    assert trace_id == "trace-123"
    assert stream.closed is True
    assert client.responses.create.await_count == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("finished", [True, False])
async def test_branch_timeout_retrieves_known_response_without_reexecuting(finished):
    async def stalled():
        yield _FakeEvent("response.created", _FakeResponse(id="draft"))
        await asyncio.Event().wait()

    client = _mock_client([stalled()])
    retrieved = _FakeResponse(
        id="draft", output_text="Answer" if finished else "",
        status="completed" if finished else "in_progress",
    )
    client.responses.retrieve = AsyncMock(return_value=retrieved)
    invocation = HostedAgentClient(client, max_retries=3, stream_timeout=0.01, retry_delay=0).invoke(
        conversation_items=[], agent_ref={}, previous_response_id="parent", agent_session_id="session",
    )
    if finished:
        _, result = await invocation
        assert result is retrieved
    else:
        with pytest.raises(RuntimeError):
            await invocation
    client.responses.create.assert_awaited_once()
    client.responses.retrieve.assert_awaited_once_with("draft")
    request = client.responses.create.await_args.kwargs
    assert request["previous_response_id"] == "parent"
    assert "conversation" not in request
    assert request["extra_body"]["agent_session_id"] == "session"


@pytest.mark.asyncio
async def test_branch_and_named_conversation_cannot_be_combined():
    client = _mock_client([])
    with pytest.raises(ValueError):
        await HostedAgentClient(client).invoke(
            conversation_items=[], agent_ref={}, previous_response_id="parent", agent_conversation_id="conv",
        )
    client.responses.create.assert_not_awaited()


@pytest.mark.asyncio
async def test_invoke_closes_stream_on_cancellation_without_retry() -> None:
    started = asyncio.Event()

    async def _stalled_stream():
        started.set()
        await asyncio.Event().wait()
        yield _FakeEvent("response.completed")

    stream = _StreamWithHeaders(_FakeResponse(output_text="answer"))
    client = _mock_client([stream])
    with patch.object(stream, "_iter", _stalled_stream):
        task = asyncio.create_task(
            HostedAgentClient(client).invoke(conversation_items=[], agent_ref={})
        )
        await started.wait()
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task

    assert stream.closed is True
    assert client.responses.create.await_count == 1


@pytest.mark.asyncio
async def test_invoke_retries_on_empty_response_then_succeeds() -> None:
    """An empty ``output_text`` is retried and a later non-empty response wins."""
    empty = _FakeResponse(output_text="", status="completed", id="r1")
    good = _FakeResponse(output_text="answer", status="completed", id="r2")
    client = _mock_client([_completed_stream(empty), _completed_stream(good)])

    # Keep the empty-text poll fast: return the response unchanged.
    with patch.object(
        HostedAgentClient, "_poll_response", AsyncMock(side_effect=lambda r: r)
    ):
        _, out = await HostedAgentClient(client, retry_delay=0).invoke(
            conversation_items=[],
            agent_ref={},
        )

    assert out is good
    assert client.responses.create.await_count == 2


@pytest.mark.asyncio
async def test_invoke_raises_after_empty_responses_exhaust_retries() -> None:
    """Stateless empty responses exhaust retries without history recovery."""
    client = _mock_client(
        lambda *a, **k: _completed_stream(_FakeResponse(output_text=""))
    )

    with patch.object(
        HostedAgentClient, "_poll_response", AsyncMock(side_effect=lambda r: r)
    ):
        with pytest.raises(RuntimeError):
            await HostedAgentClient(client, max_retries=2, retry_delay=0).invoke(
                conversation_items=[],
                agent_ref={},
            )

    assert client.responses.create.await_count == 2


@pytest.mark.asyncio
async def test_invoke_recovers_thread_after_empty_response_polling_exhausted() -> None:
    """An empty threaded response triggers recovery after polling is exhausted."""
    client = _mock_client(
        lambda *a, **k: _completed_stream(_FakeResponse(output_text=""))
    )

    with patch.object(
        HostedAgentClient, "_poll_response", AsyncMock(side_effect=lambda r: r)
    ):
        with pytest.raises(ConversationBrokenError):
            await HostedAgentClient(client, max_retries=2, retry_delay=0).invoke(
                conversation_items=[],
                agent_ref={},
                agent_conversation_id="conv-broken",
            )

    assert client.responses.create.await_count == 1


@pytest.mark.asyncio
async def test_invoke_retries_when_stream_ends_without_completion() -> None:
    """A stream ending without ``response.completed`` is retryable, not fatal."""

    def _incomplete_stream(*_a, **_k):
        return _make_stream(
            [_FakeEvent("response.created"), _FakeEvent("response.in_progress")]
        )

    good = _FakeResponse(output_text="answer", status="completed", id="r2")
    client = _mock_client([_incomplete_stream(), _completed_stream(good)])

    _, out = await HostedAgentClient(client, retry_delay=0).invoke(
        conversation_items=[],
        agent_ref={},
    )

    assert out is good
    assert client.responses.create.await_count == 2


@pytest.mark.asyncio
async def test_invoke_retries_when_stream_event_contains_malformed_json() -> None:
    """A malformed SSE event is abandoned and retried with a fresh stream."""

    async def _malformed_stream():
        raise JSONDecodeError("Extra data", "{}\n{}", 3)
        yield

    good = _FakeResponse(output_text="answer", status="completed", id="r2")
    malformed = _malformed_stream()
    client = _mock_client([malformed, _completed_stream(good)])

    _, out = await HostedAgentClient(client, retry_delay=0).invoke(
        conversation_items=[],
        agent_ref={},
    )

    assert out is good
    assert client.responses.create.await_count == 2


@pytest.mark.asyncio
async def test_invoke_retries_on_stream_completion_timeout() -> None:
    """A stream that stalls past ``stream_timeout`` is abandoned and retried."""
    good = _FakeResponse(output_text="answer", status="completed", id="r2")

    async def _stalled_stream():
        await asyncio.sleep(5)  # far longer than the tiny timeout below
        yield _FakeEvent("response.completed", good)

    client = _mock_client([_stalled_stream(), _completed_stream(good)])

    _, out = await HostedAgentClient(
        client, retry_delay=0, stream_timeout=0.05
    ).invoke(
        conversation_items=[],
        agent_ref={},
    )

    assert out is good
    assert client.responses.create.await_count == 2


@pytest.mark.asyncio
async def test_consume_stream_returns_completed_response() -> None:
    """``_consume_stream`` returns the response carried by ``response.completed``."""
    resp = _FakeResponse(output_text="x")
    out = await HostedAgentClient(AsyncMock())._consume_stream(
        _completed_stream(resp), "conv"
    )
    assert out is resp


@pytest.mark.asyncio
async def test_consume_stream_raises_without_completed_event() -> None:
    """A stream that never completes raises a RuntimeError."""
    stream = _make_stream(
        [_FakeEvent("response.created"), _FakeEvent("response.in_progress")]
    )
    with pytest.raises(RuntimeError):
        await HostedAgentClient(AsyncMock())._consume_stream(stream, "conv")


def _api_error(
    error_cls,
    status_code: int,
    message: str = "rejected",
    body=None,
):
    """Build a real OpenAI ``APIStatusError`` subclass instance for tests."""
    request = httpx.Request("POST", "https://example.test/v1/responses")
    response = httpx.Response(status_code, request=request)
    return error_cls(message, response=response, body=body)


@pytest.mark.asyncio
async def test_readiness_retries_do_not_enable_invocation_retries() -> None:
    error = _api_error(
        APIStatusError, 424,
        body={"code": "session_not_ready"},
    )
    good = _FakeResponse(output_text="answer")
    client = _mock_client([error, error, _completed_stream(good)])

    with patch("utils.azure_ai_foundry_agent.asyncio.sleep", new_callable=AsyncMock) as sleep:
        _, response = await HostedAgentClient(
            client, max_retries=1, retry_delay=10, session_ready_max_attempts=3,
        ).invoke(conversation_items=[], agent_ref={})

    assert response is good
    assert client.responses.create.await_count == 3
    assert sleep.await_args_list == [call(10), call(20)]


@pytest.mark.asyncio
async def test_readiness_retries_are_bounded_and_preserve_the_failure() -> None:
    error = _api_error(
        APIStatusError, 424, message="session_not_ready: request-id-123",
        body={"code": "session_not_ready"},
    )
    client = _mock_client([error, error, error])

    with pytest.raises(RuntimeError, match="session_not_ready: request-id-123"):
        await HostedAgentClient(
            client, max_retries=1, retry_delay=0, session_ready_max_attempts=3,
        ).invoke(conversation_items=[], agent_ref={})

    assert client.responses.create.await_count == 3


@pytest.mark.asyncio
async def test_readiness_retry_never_replays_an_accepted_stream() -> None:
    error = _api_error(
        APIStatusError, 424, message="failure after acceptance",
        body={"code": "session_not_ready"},
    )

    async def accepted_stream():
        yield _FakeEvent("response.created")
        raise error

    client = _mock_client([accepted_stream()])
    with pytest.raises(RuntimeError, match="failure after acceptance"):
        await HostedAgentClient(
            client, max_retries=1, retry_delay=0, session_ready_max_attempts=3,
        ).invoke(conversation_items=[], agent_ref={})

    assert client.responses.create.await_count == 1


@pytest.mark.parametrize(
    "error_cls, status_code",
    [(NotFoundError, 404), (BadRequestError, 400)],
)
@pytest.mark.asyncio
async def test_invoke_drops_rejected_session_and_retries_without_it(
    error_cls, status_code
) -> None:
    """A cached session rejected with 404/400 is dropped; the retry omits it."""
    good = _FakeResponse(output_text="answer", status="completed", id="r2")
    captured_extra_bodies: list[dict] = []

    def _create(*_a, **kwargs):
        captured_extra_bodies.append(kwargs.get("extra_body", {}))
        if len(captured_extra_bodies) == 1:
            raise _api_error(error_cls, status_code)
        return _completed_stream(good)

    client = _mock_client(_create)

    with patch(
        "utils.azure_ai_foundry_agent.set_stateless_session_id"
    ) as mock_set:
        _, out = await HostedAgentClient(client, retry_delay=0).invoke(
            conversation_items=[],
            agent_ref={"name": "azure-mcp-agent", "version": "42"},
            agent_session_id="stale-session",
        )

    assert out is good
    assert client.responses.create.await_count == 2
    # The rejected session is cleared so a fresh one is created next time.
    mock_set.assert_called_once_with("azure-mcp-agent", "42", None)
    # First attempt carried the stale session; the retry dropped it.
    assert captured_extra_bodies[0].get("agent_session_id") == "stale-session"
    assert "agent_session_id" not in captured_extra_bodies[1]


def _content_filter_error() -> BadRequestError:
    """Build a ``BadRequestError`` shaped like a content-safety block."""
    request = httpx.Request("POST", "https://example.test/v1/responses")
    response = httpx.Response(400, request=request)
    body = {
        "error": {
            "code": "content_filter",
            "message": "blocked at input stage",
            "type": "content_safety_error",
        }
    }
    return BadRequestError("blocked", response=response, body=body)


@pytest.mark.asyncio
async def test_invoke_returns_content_safety_response_without_retry() -> None:
    """A content-filter block returns a safe message and is not retried."""
    client = _mock_client(lambda *_a, **_k: (_ for _ in ()).throw(
        _content_filter_error()
    ))

    trace_id, out = await HostedAgentClient(client, retry_delay=0).invoke(
        conversation_items=[],
        agent_ref={},
    )

    assert trace_id is None
    assert out.output_text == CONTENT_SAFETY_MESSAGE
    # No retry: the deterministic content-safety block fails fast.
    assert client.responses.create.await_count == 1
