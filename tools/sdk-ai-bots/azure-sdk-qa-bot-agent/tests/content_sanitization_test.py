"""Unit tests for content sanitization, sensitivity gating, and log redaction."""

from __future__ import annotations

import sys
from pathlib import Path
from types import SimpleNamespace

import pytest

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from middleware.tool_input_security import (
    ToolInputSecurityMiddleware,
    is_target_private_github_repo,
)
from utils.content_sanitization import (
    LogSanitizationFilter,
    SanitizationPolicy,
    install_log_sanitization,
    sanitize_text,
)


def _make_context(tool_name: str, arguments: dict, session=None):
    return SimpleNamespace(
        function=SimpleNamespace(name=tool_name),
        arguments=arguments,
        session=session,
        result=None,
    )


def test_sanitize_text_redacts_secrets_and_ignores_trace_ids():
    out_secret = sanitize_text(
        "token = 'ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD'"
    )
    assert "ghp_" not in out_secret
    assert "1234567890abcdefghijklmnopqrstuvwxyzABCD" not in out_secret
    assert "<CREDENTIAL_OR_SECRET>" in out_secret

    out_sas = sanitize_text(
        "https://acct.blob.core.windows.net/c/b?sv=2023-01-01&sig=AbCdEfGhIjKlMnOpQrStUvWxYz012345"
    )
    assert "AbCdEfGhIjKlMnOpQrStUvWxYz012345" not in out_sas
    assert "<CREDENTIAL_OR_SECRET>" in out_sas

    conn_str = (
        "Endpoint=sb://mybus.servicebus.windows.net/;"
        "SharedAccessKeyName=RootManageSharedAccessKey;"
        "SharedAccessKey=AbCdEfGhIjKlMnOpQrStUvWxYz0123456789ABCDEF="
    )
    out_conn = sanitize_text(conn_str)
    assert "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789ABCDEF=" not in out_conn
    assert "<CREDENTIAL_OR_SECRET>" in out_conn
    assert "Endpoint=sb://mybus.servicebus.windows.net/" in out_conn

    pem_full = (
        "key:\n"
        "-----BEGIN RSA PRIVATE KEY-----\n"
        "MIIEpAIBAAKCAQEAsomeSecretKeyBodyLine1\n"
        "MIIEpAIBAAKCAQEAsomeSecretKeyBodyLine2\n"
        "-----END RSA PRIVATE KEY-----\n"
        "after"
    )
    out_pem = sanitize_text(pem_full)
    assert "someSecretKeyBodyLine1" not in out_pem
    assert "END RSA PRIVATE KEY" not in out_pem
    assert "<CREDENTIAL_OR_SECRET>" in out_pem
    assert "after" in out_pem

    pem_truncated = "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcw"
    out_trunc = sanitize_text(pem_truncated)
    assert "MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcw" not in out_trunc
    assert "<CREDENTIAL_OR_SECRET>" in out_trunc

    # Additional secret formats: api-key, x-functions-key, Basic auth, client_secret (plain/JSON/dict), sk-..., encoded SAS.
    for sample in (
        "api-key: abcdef1234567890abcdef",
        "x-functions-key=funcKey1234567890abcd",
        "Authorization: Basic dXNlcjpwYXNzd29yZDEyMzQ=",
        "client_secret=superSecretValue123456",
        '{"client_secret": "superSecretValue123456"}',
        "{'api_key': 'superSecretValue123456'}",
        "key = sk-proj-1234567890abcdefghijklmnop",
        "https://acct.blob.core.windows.net/c/b%3Fsv%3D2023-01-01%26sig%3DAbCdEfGhIjKlMnOpQrStUvWxYz012345",
    ):
        redacted = sanitize_text(sample)
        assert "<CREDENTIAL_OR_SECRET>" in redacted, sample

    # Normal OTel trace ID and GitHub link must not trigger false positives.
    clean = (
        "**Trace ID:** af58ea288fe9139d441ced9646bc73b2\n"
        "**Source:** https://github.com/Azure/azure-sdk-for-net/blob/main/doc/dev/SDKBreakingChanges.md"
    )
    assert sanitize_text(clean) == clean


def test_sanitize_text_public_and_internal_policies():
    teams_url = (
        "https://teams.microsoft.com/l/message/19%3Aabc%40thread.skype/1793894"
        "?groupId=3e17dcb0-4257-4a30-b843-77f47f1d4121"
        "&tenantId=72f988bf-86f1-41af-91ab-2d7cd011db47"
    )
    body = f"User alice@microsoft.com asked a question.\nSee [thread]({teams_url})."

    public_text = sanitize_text(body, policy=SanitizationPolicy.PUBLIC)
    assert "alice@microsoft.com" not in public_text
    assert "<EMAIL_ADDRESS>" in public_text
    assert "teams.microsoft.com" not in public_text
    assert "[thread](<INTERNAL_URL>)." in public_text

    internal_text = sanitize_text(body, policy=SanitizationPolicy.INTERNAL)
    assert "alice@microsoft.com" in internal_text
    assert teams_url in internal_text

    url_text = sanitize_text(
        "See https://eng.ms/docs/foo., https://dev.azure.com/azure-sdk/internal/_build/1, "
        "https://ms.portal.azure.com/#blade, and https://eng.ms.example.com/public",
        policy=SanitizationPolicy.PUBLIC,
    )
    assert "https://eng.ms/docs/foo" not in url_text
    assert "dev.azure.com/azure-sdk/internal" not in url_text
    assert "ms.portal.azure.com" not in url_text
    assert "https://eng.ms.example.com/public" in url_text
    assert "<INTERNAL_URL>." in url_text


@pytest.mark.parametrize(
    "url",
    [
        "https://contoso.visualstudio.com/PrivateProject/_build/results?buildId=42",
        "https://contoso.visualstudio.com:443/PrivateProject/_git/PrivateRepo",
        "https://user@contoso.visualstudio.com/PrivateProject/_git/PrivateRepo",
        "contoso.visualstudio.com/PrivateProject/_git/PrivateRepo",
        "https://azure-sdk@dev.azure.com/azure-sdk/internal/_git/PrivateRepo",
        "dev.azure.com/azure-sdk/internal/_git/PrivateRepo",
        "git@ssh.dev.azure.com:v3/azure-sdk/internal/PrivateRepo",
        "https://github.com/Azure/azure-sdk-pr/issues/3483",
        "https://github.com:443/Azure/azure-sdk-pr/issues/3483",
        "github.com/Azure/azure-sdk-pr/issues/3483",
        "www.github.com/Azure/azure-sdk-pr/issues/3483",
        "api.github.com/repos/Azure/azure-sdk-pr/issues/3483",
        "raw.githubusercontent.com/Azure/azure-sdk-pr/main/README.md",
        "git@github.com:Azure/azure-sdk-pr.git",
        "https://github.com/Azure/azure-sdk-pr.git",
        "github.com/Azure/typespec-azure-pr/pull/1",
        "github.com/Azure/azure-rest-api-specs-pr/pull/1",
        "github.com/Azure/future-private-service-pr/pull/1",
        "github.com/microsoft/example-pr/pull/1",
        "https://teams.microsoft.com./l/meetup-join/secret",
    ],
)
def test_sanitize_text_public_redacts_known_private_service_urls(url):
    assert sanitize_text(url, policy=SanitizationPolicy.PUBLIC) == "<INTERNAL_URL>"


@pytest.mark.parametrize(
    ("text", "placeholder"),
    [
        (
            "https%3A%2F%2Fteams.microsoft.com%2Fl%2Fmeetup-join%2Fsecret",
            "<INTERNAL_URL>",
        ),
        (
            "https%253A%252F%252Fteams.microsoft.com%252Fl%252Fmeetup-join%252Fsecret",
            "<INTERNAL_URL>",
        ),
        (
            "https%25253A%25252F%25252Fteams.microsoft.com%25252Fl%25252Fmeetup-join%25252Fsecret",
            "<INTERNAL_URL>",
        ),
        ("alice%40microsoft.com", "<EMAIL_ADDRESS>"),
        ("alice%252540microsoft.com", "<EMAIL_ADDRESS>"),
        ("alice%252525252540microsoft.com", "<CREDENTIAL_OR_SECRET>"),
        (
            "https://dev.azure.com/azure-sdk/%69nternal/_git/PrivateRepo",
            "<INTERNAL_URL>",
        ),
    ],
)
def test_sanitize_text_public_redacts_percent_encoded_sensitive_content(
    text, placeholder
):
    assert sanitize_text(text, policy=SanitizationPolicy.PUBLIC) == placeholder


def test_sanitize_text_public_redacts_scheme_less_search_operators():
    sanitized = sanitize_text("site:eng.ms", policy=SanitizationPolicy.PUBLIC)
    assert "eng.ms" not in sanitized
    assert "<INTERNAL_URL>" in sanitized


def test_sanitize_text_public_keeps_harmless_percent_encoding():
    text = "https://example.com/search?q=a%26b Response%3CT%3E"
    assert sanitize_text(text, policy=SanitizationPolicy.PUBLIC) == text


@pytest.mark.parametrize(
    "url",
    [
        "https://marketplace.visualstudio.com/items?itemName=ms-python.python",
        "https://marketplace.visualstudio.com:443/items?itemName=ms-python.python",
        "https://code.visualstudio.com/docs",
        "https://www.visualstudio.com/",
        "https://docs.visualstudio.com/",
        "https://github.com/Azure/azure-sdk-for-python/issues/123",
        "https://github.com:443/Azure/azure-sdk-for-python/issues/123",
        "https://github.com/Azure/azure-sdk-for-python.git",
    ],
)
def test_sanitize_text_public_keeps_public_service_urls(url):
    assert sanitize_text(url, policy=SanitizationPolicy.PUBLIC) == url


def test_repo_visibility_helper():
    assert is_target_private_github_repo("Azure", "azure-sdk-pr") is True
    assert is_target_private_github_repo("Azure", "typespec-azure-pr") is True
    assert is_target_private_github_repo("microsoft", "example-pr") is True
    assert is_target_private_github_repo("Azure", "azure-sdk-for-net") is False
    assert is_target_private_github_repo("Other", "private-pr") is True


@pytest.mark.asyncio
async def test_middleware_sanitizes_public_issue_and_pr_before_call():
    mw = ToolInputSecurityMiddleware()
    called = 0

    async def call_next():
        nonlocal called
        called += 1

    write_ctx = _make_context(
        "issue_write",
        {
            "owner": "Azure",
            "repo": "azure-sdk-for-net",
            "title": "[Teams Chatbot]: Issue for alice@microsoft.com",
            "body": (
                "### Conversation\n"
                "https://teams.microsoft.com/l/message/19%3Aabc/123\n"
                "https://eng.ms/docs/internal"
            ),
        },
    )
    await mw.process(write_ctx, call_next)

    pr_ctx = _make_context(
        "create_pull_request",
        {
            "owner": "Azure",
            "repo": "azure-sdk-for-net",
            "title": "Fix doc for alice@microsoft.com",
            "body": "See https://teams.microsoft.com/l/message/19%3Aabc/123",
        },
    )
    await mw.process(pr_ctx, call_next)

    assert called == 2
    assert "alice@microsoft.com" not in write_ctx.arguments["title"]
    assert "teams.microsoft.com" not in write_ctx.arguments["body"]
    assert "eng.ms" not in write_ctx.arguments["body"]
    assert write_ctx.arguments["body"].count("<INTERNAL_URL>") == 2
    assert "alice@microsoft.com" not in pr_ctx.arguments["title"]
    assert "<INTERNAL_URL>" in pr_ctx.arguments["body"]


@pytest.mark.asyncio
async def test_middleware_keeps_teams_link_for_private_repo():
    mw = ToolInputSecurityMiddleware()
    called = False

    async def call_next():
        nonlocal called
        called = True

    teams_link = "https://teams.microsoft.com/l/message/19%3Aabc/123"
    priv_ctx = _make_context(
        "issue_write",
        {
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "title": "Issue for alice@microsoft.com",
            "body": f"### Conversation\n{teams_link}",
        },
    )
    await mw.process(priv_ctx, call_next)
    assert called is True
    assert "alice@microsoft.com" in priv_ctx.arguments["title"]
    assert teams_link in priv_ctx.arguments["body"]


@pytest.mark.asyncio
async def test_middleware_sanitizes_update_knowledge_and_ado_comment_write():
    mw = ToolInputSecurityMiddleware()
    called = 0

    async def call_next():
        nonlocal called
        called += 1

    kb_ctx = _make_context(
        "update_knowledge",
        {
            "blob_path": "docs/guide.md",
            "expected_content": "Old passage with api-key=oldSecretValue123456",
            "replacement_content": (
                "Contact azsdk@microsoft.com with api-key=abcdef1234567890abcdef.\n"
                "Channel: https://teams.microsoft.com/l/channel/19%3Asupport/General\n"
                "Thread: https://teams.microsoft.com/l/message/19%3Aabc/123\n"
                "Portal: https://eng.ms/docs/internal"
            ),
            "etag": '"0x8D0000000000000"',
        },
    )
    await mw.process(kb_ctx, call_next)

    ado_ctx = _make_context(
        "wit_work_item_comment_write",
        {
            "workItemId": 123,
            "text": "User alice@microsoft.com shared token ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD",
        },
    )
    await mw.process(ado_ctx, call_next)

    assert called == 2
    assert kb_ctx.arguments["expected_content"] == "Old passage with api-key=oldSecretValue123456"
    assert "azsdk@microsoft.com" in kb_ctx.arguments["replacement_content"]
    assert "abcdef1234567890abcdef" not in kb_ctx.arguments["replacement_content"]
    assert "<CREDENTIAL_OR_SECRET>" in kb_ctx.arguments["replacement_content"]
    assert "https://teams.microsoft.com/l/channel/19%3Asupport/General" in kb_ctx.arguments["replacement_content"]
    assert "https://teams.microsoft.com/l/message/19%3Aabc/123" in kb_ctx.arguments["replacement_content"]
    assert "https://eng.ms/docs/internal" in kb_ctx.arguments["replacement_content"]

    assert "alice@microsoft.com" in ado_ctx.arguments["text"]
    assert "ghp_" not in ado_ctx.arguments["text"]
    assert "<CREDENTIAL_OR_SECRET>" in ado_ctx.arguments["text"]


@pytest.mark.asyncio
async def test_middleware_redacts_secrets_and_proceeds():
    mw = ToolInputSecurityMiddleware()
    secret_ctx = _make_context(
        "issue_write",
        {
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "title": "Fix auth",
            "body": "token = 'ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD'",
        },
    )
    called = False

    async def call_next():
        nonlocal called
        called = True

    await mw.process(secret_ctx, call_next)
    assert called is True
    assert "ghp_" not in secret_ctx.arguments["body"]
    assert "<CREDENTIAL_OR_SECRET>" in secret_ctx.arguments["body"]


def test_log_sanitization_filter_redacts_logger_records():
    import io
    import logging

    stream = io.StringIO()
    handler = logging.StreamHandler(stream)
    test_logger = logging.getLogger("test_central_log_sanitization")
    test_logger.handlers = [handler]
    test_logger.setLevel(logging.INFO)
    test_logger.propagate = False

    install_log_sanitization("test_central_log_sanitization")
    install_log_sanitization("test_central_log_sanitization")
    assert sum(isinstance(f, LogSanitizationFilter) for f in handler.filters) == 1

    test_logger.info(
        "User %s sent %s from %s",
        "alice@microsoft.com",
        "ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD",
        "https://teams.microsoft.com/l/message/19%3Aabc/123",
    )
    output = stream.getvalue()
    assert "alice@microsoft.com" in output
    assert "ghp_" not in output
    assert "<CREDENTIAL_OR_SECRET>" in output
    assert "https://teams.microsoft.com/l/message/19%3Aabc/123" in output

    stream.truncate(0)
    stream.seek(0)
    try:
        raise RuntimeError(
            "Failed for alice@microsoft.com with ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD"
        )
    except RuntimeError:
        test_logger.exception("Unhandled error")
    exc_output = stream.getvalue()
    assert "RuntimeError" in exc_output
    assert "alice@microsoft.com" in exc_output
    assert "ghp_" not in exc_output
    assert "<CREDENTIAL_OR_SECRET>" in exc_output

    # Version numbers and 10-digit IDs must not be redacted in logs.
    assert (
        sanitize_text(
            "version=1.2.3.4 msg_id=1793894123",
            policy=SanitizationPolicy.INTERNAL,
        )
        == "version=1.2.3.4 msg_id=1793894123"
    )

    # stack_info is also sanitized, and handlers added after install_log_sanitization() still receive sanitized records.
    late_stream = io.StringIO()
    late_handler = logging.StreamHandler(late_stream)
    late_logger = logging.getLogger("test_late_handler_sanitization")
    late_logger.handlers = [late_handler]
    late_logger.setLevel(logging.INFO)
    late_logger.propagate = False
    late_logger.info(
        "Late handler: %s",
        "Authorization: Basic dXNlcjpwYXNzd29yZDEyMzQ=",
        stack_info=True,
    )
    late_output = late_stream.getvalue()
    assert "dXNlcjpwYXNzd29yZDEyMzQ=" not in late_output
    assert "<CREDENTIAL_OR_SECRET>" in late_output


def test_server_configure_logging_after_uvicorn_config_preserves_sanitization():
    import logging
    import uvicorn
    import server

    config = uvicorn.Config(server.app, host="127.0.0.1", port=0)
    assert config is not None
    server._configure_logging()

    for name in ("uvicorn", "uvicorn.error", "uvicorn.access"):
        uv_logger = logging.getLogger(name)
        for handler in uv_logger.handlers:
            assert any(isinstance(f, LogSanitizationFilter) for f in handler.filters)

    # Verify uvicorn.logging.AccessFormatter still formats 5-tuple access records without error.
    from uvicorn.logging import AccessFormatter

    access_formatter = AccessFormatter(fmt='%(client_addr)s - "%(request_line)s" %(status_code)s', use_colors=False)
    access_record = logging.getLogger("uvicorn.access").makeRecord(
        "uvicorn.access",
        logging.INFO,
        __file__,
        0,
        '%s - "%s %s HTTP/%s" %d',
        (
            "127.0.0.1:1234",
            "GET",
            "/ping?url=https%3A%2F%2Facct.blob.core.windows.net%2Fc%2Fb%3Fsv%3D2023%26sig%3DAbCdEfGhIjKlMnOpQrStUvWxYz012345",
            "1.1",
            200,
        ),
        None,
    )
    formatted = access_formatter.format(access_record)
    assert "AbCdEfGhIjKlMnOpQrStUvWxYz012345" not in formatted
    assert "<CREDENTIAL_OR_SECRET>" in formatted
    assert "200" in formatted

