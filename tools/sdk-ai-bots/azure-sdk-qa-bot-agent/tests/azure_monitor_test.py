"""Hermetic regression tests for trace lookup, KQL hardening, and telemetry privacy."""

from datetime import timedelta
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import pytest
from azure.monitor.query import LogsQueryResult

from tools.monitor_tools import MonitorTools
from utils.azure_monitor import TraceSpan, is_valid_trace_id, query_spans_by_trace_id

_VALID_TRACE_ID = "0123456789abcdef0123456789abcdef"


@pytest.mark.asyncio
@pytest.mark.parametrize("lookback_hours", [None, 24])
async def test_trace_lookup_searches_retained_history_unless_explicitly_bounded(
    lookback_hours,
) -> None:
    columns = [
        "timestamp", "_table", "name", "type", "duration_ms",
        "success", "result_code", "data", "customDimensions",
    ]
    historical_row = [
        "2026-08-10T19:29:41Z", "dependencies", "search_knowledge_base",
        "tool", 10.0, True, "0", "", {},
    ]
    client = SimpleNamespace(
        query_resource=AsyncMock(
            return_value=LogsQueryResult(
                tables=[SimpleNamespace(columns=columns, rows=[historical_row])]
            )
        )
    )

    kwargs = {} if lookback_hours is None else {"lookback_hours": lookback_hours}
    with patch("utils.azure_monitor._get_logs_client", return_value=client):
        spans = await query_spans_by_trace_id(
            _VALID_TRACE_ID.upper(), resource_id="insights-resource",
            **kwargs,
        )

    assert spans[0].timestamp == historical_row[0]
    request = client.query_resource.await_args.kwargs
    assert request["timespan"] == (
        None if lookback_hours is None else timedelta(hours=lookback_hours)
    )
    assert f"let target = '{_VALID_TRACE_ID}'" in request["query"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "malicious_trace_id",
    [
        "historical-trace",
        "0123456789abcdef0123456789abcdef' | union (traces | take 100) //",
        "0123456789abcdef0123456789abcde",  # 31 chars
        "0123456789abcdef0123456789abcdef0",  # 33 chars
        "0123456789abcdef0123456789abcdeg",  # non-hex char
        "'; traces | take 5; //",
        "0123456789abcdef\n0123456789abcdef",
    ],
)
async def test_query_spans_rejects_invalid_or_kql_injection_trace_ids(
    malicious_trace_id: str,
) -> None:
    client = SimpleNamespace(query_resource=AsyncMock())
    assert not is_valid_trace_id(malicious_trace_id)

    with patch("utils.azure_monitor._get_logs_client", return_value=client):
        with pytest.raises(ValueError, match="Invalid trace_id"):
            await query_spans_by_trace_id(
                malicious_trace_id, resource_id="insights-resource"
            )

    client.query_resource.assert_not_awaited()


@pytest.mark.asyncio
async def test_fetch_chat_trace_rejects_kql_injection_without_querying() -> None:
    tools = MonitorTools()
    with patch("tools.monitor_tools.query_spans_by_trace_id", new=AsyncMock()) as query_mock:
        view = await tools.fetch_chat_trace(
            trace_id="abc' | union traces //"
        )

    assert view.found is False
    assert view.error == "invalid_trace_id"
    assert view.calls == []
    query_mock.assert_not_awaited()


async def _fetch_single_span(raw_span: TraceSpan):
    tools = MonitorTools()
    with (
        patch(
            "tools.monitor_tools._get_agent_appinsights_resource_id",
            return_value="/subscriptions/sub/resourceGroups/rg/providers/microsoft.insights/components/ai",
        ),
        patch(
            "tools.monitor_tools.query_spans_by_trace_id",
            new=AsyncMock(return_value=[raw_span]),
        ),
    ):
        view = await tools.fetch_chat_trace(trace_id=_VALID_TRACE_ID)
    assert view.found is True
    assert len(view.calls) == 1
    return view.calls[0]


@pytest.mark.asyncio
async def test_fetch_chat_trace_redacts_sensitive_attributes_and_urls() -> None:
    raw_span = TraceSpan(
        timestamp="2026-08-10T19:29:41Z",
        table="dependencies",
        name="call_api Bearer eyJhbGciOiJIUzI1NiJ9.secretpayload",
        type="HTTP",
        duration_ms=42.0,
        success=True,
        result_code="200",
        data=(
            "https://acct.blob.core.windows.net/c/b?sv=2023-01-01"
            "&sig=AbCdEfGhIjKlMnOpQrStUvWxYz012345 "
            "token=ghp_1234567890abcdefghijklmnop1234567890"
        ),
        custom_dimensions={
            "authorization": "Bearer supersecretvalue1234",
            "x_api_key": "top-secret-key",
            "AccountKey": "OpaqueStorageKeyValueABCD",
            "SharedAccessKey": "OpaqueSharedAccessKey1234",
            "SharedAccessSignature": "sv=2023-01-01&sig=OpaqueSig",
            "nested": {"client_secret": "do-not-leak", "safe": "ok"},
            "blob_url": "https://acct.blob.core.windows.net/c/b?sv=2023-01-01&sig=ZzYyXxWwVvUuTtSsRrQqPpOoNnMm1234",
            "query_url": "https://example.invalid/auth?password=query_secret&keep=KEEP_QUERY",
            "events": [
                {"authorization": "list-secret-value", "status": "ok"},
                '{"client_secret": "list-json-secret"}',
            ],
            "tenant_id": "typespec",
        },
    )

    call = await _fetch_single_span(raw_span)
    assert "secretpayload" not in call.name
    assert "ghp_" not in (call.data or "")
    assert "AbCdEfGhIjKlMnOpQrStUvWxYz012345" not in (call.data or "")
    assert call.attributes["authorization"] == "[REDACTED]"
    assert call.attributes["x_api_key"] == "[REDACTED]"
    assert call.attributes["AccountKey"] == "[REDACTED]"
    assert call.attributes["SharedAccessKey"] == "[REDACTED]"
    assert call.attributes["SharedAccessSignature"] == "[REDACTED]"
    assert call.attributes["nested"] == {"client_secret": "[REDACTED]", "safe": "ok"}
    assert "ZzYyXxWwVvUuTtSsRrQqPpOoNnMm1234" not in call.attributes["blob_url"]
    assert "query_secret" not in call.attributes["query_url"]
    assert "keep=KEEP_QUERY" in call.attributes["query_url"]
    assert call.attributes["events"][0] == {"authorization": "[REDACTED]", "status": "ok"}
    assert "list-json-secret" not in call.attributes["events"][1]
    assert call.attributes["tenant_id"] == "typespec"


@pytest.mark.asyncio
async def test_fetch_chat_trace_redacts_json_and_connection_string_secrets() -> None:
    raw_span = TraceSpan(
        timestamp="2026-08-10T19:29:41Z",
        table="dependencies",
        name='{"password": "span-name-secret", "AccountKey": "SpanNameAcctKey99", "safe": "KEEP_NAME"}',
        type="HTTP",
        duration_ms=42.0,
        success=True,
        result_code="200",
        data='{"password": "data-secret-val", "SharedAccessKey": "DataSharedKey99", "safe": "KEEP_DATA"}',
        custom_dimensions={
            "conn_str": "SharedAccessKey=abcd1234efgh5678;EntityPath=q;password=abcdefgh!suffix;Password=prefix&EXPOSED_AMP,EXPOSED_COMMA;Encrypt=true",
            "conn_str_spaces": 'Password=correct horse battery staple;Encrypt=true',
            "conn_str_doubled_quote": 'Password="head""TAIL_SECRET";Encrypt=true',
            "truncated_json": '{"password":"TruncatedSecretValue99',
            "truncated_escaped_json": r'{\"password\":\"TruncatedEscaped99\\',
            "payload": '{"password":"P@ssw0rd!","other":{"password":"short"},"AccountKey":"JsonOpaqueStorageKey1234","SharedAccessKey":"JsonOpaqueSharedKey5678","safe":"KEEP_JSON"}',
            "escaped_payload": r'{\"password\":\"short\",\"safe\":\"KEEP_SUFFIX\"}',
            "double_json_quote": '"{\\"password\\": \\"head\\\\\\"TAIL_SECRET\\", \\"safe\\": \\"KEEP_QUOTE_SUFFIX\\"}"',
            "double_json_backslash": '"{\\"password\\": \\"trail\\\\\\\\\\", \\"safe\\": \\"KEEP_SLASH_SUFFIX\\"}"',
            "double_json_azure": '"{\\"AccountKey\\": \\"DoubleAcctKey99\\", \\"SharedAccessSignature\\": \\"DoubleSasSig99\\", \\"safe\\": \\"KEEP_AZURE_SUFFIX\\"}"',
        },
    )

    call = await _fetch_single_span(raw_span)
    assert "span-name-secret" not in call.name
    assert "SpanNameAcctKey99" not in call.name
    assert "KEEP_NAME" in call.name
    assert "data-secret-val" not in (call.data or "")
    assert "DataSharedKey99" not in (call.data or "")
    assert "KEEP_DATA" in (call.data or "")

    conn = call.attributes["conn_str"]
    for leaked in ("abcd1234efgh5678", "abcdefgh!suffix", "EXPOSED_AMP", "EXPOSED_COMMA"):
        assert leaked not in conn
    assert "Encrypt=true" in conn

    for leaked in ("correct", "horse", "battery", "staple"):
        assert leaked not in call.attributes["conn_str_spaces"]
    assert "Encrypt=true" in call.attributes["conn_str_spaces"]

    assert "head" not in call.attributes["conn_str_doubled_quote"]
    assert "TAIL_SECRET" not in call.attributes["conn_str_doubled_quote"]
    assert "Encrypt=true" in call.attributes["conn_str_doubled_quote"]

    assert "TruncatedSecretValue99" not in call.attributes["truncated_json"]
    assert "TruncatedEscaped99" not in call.attributes["truncated_escaped_json"]

    payload = call.attributes["payload"]
    assert isinstance(payload, str)
    for leaked in ("P@ssw0rd!", "short", "JsonOpaqueStorageKey1234", "JsonOpaqueSharedKey5678"):
        assert leaked not in payload
    assert "KEEP_JSON" in payload

    assert "short" not in call.attributes["escaped_payload"]
    assert "KEEP_SUFFIX" in call.attributes["escaped_payload"]
    assert "head" not in call.attributes["double_json_quote"]
    assert "TAIL_SECRET" not in call.attributes["double_json_quote"]
    assert "KEEP_QUOTE_SUFFIX" in call.attributes["double_json_quote"]
    assert "trail" not in call.attributes["double_json_backslash"]
    assert "KEEP_SLASH_SUFFIX" in call.attributes["double_json_backslash"]
    assert "DoubleAcctKey99" not in call.attributes["double_json_azure"]
    assert "DoubleSasSig99" not in call.attributes["double_json_azure"]
    assert "KEEP_AZURE_SUFFIX" in call.attributes["double_json_azure"]


@pytest.mark.asyncio
async def test_handle_chat_logs_metadata_only_without_prompt_or_answer(
    caplog: pytest.LogCaptureFixture,
) -> None:
    import logging

    import server
    from config.tenant_config import TenantID
    from models.chat import ChatRequest, ChatResponse, Message
    from models.conversation import Role

    secret_prompt = "TOP_SECRET_USER_PROMPT_VALUE"
    secret_answer = "TOP_SECRET_BOT_ANSWER_VALUE"
    fake_resp = ChatResponse(
        id="resp-1",
        answer=secret_answer,
        has_result=True,
        references=[],
        trace_id=_VALID_TRACE_ID,
    )
    req = ChatRequest(
        tenant_id=TenantID.TYPESPEC_CHANNEL_QA_BOT,
        conversation_id="conv-123",
        message=Message(
            role=Role.User,
            content=secret_prompt,
            user_name="Sensitive Person",
        ),
    )

    with (
        patch.object(server._chat_service, "chat", new=AsyncMock(return_value=fake_resp)),
        caplog.at_level(logging.INFO, logger="server"),
    ):
        resp = await server.handle_chat(req)

    assert resp.answer == secret_answer
    assert secret_prompt not in caplog.text
    assert secret_answer not in caplog.text
    assert "Sensitive Person" not in caplog.text
    assert "message_length=" in caplog.text
    assert "answer_len=" in caplog.text
