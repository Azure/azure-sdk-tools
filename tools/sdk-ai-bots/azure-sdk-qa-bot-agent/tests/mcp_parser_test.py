"""Regression tests for MCP text and embedded resource parsing."""

from __future__ import annotations

import sys
from pathlib import Path

import pytest
from mcp import types as mcp_types

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from tools import bounded_mcp_text_parser, mcp_text_parser  # noqa: E402

_RESOURCE_URI = "https://example.com/docs/guide.md"
_RESOURCE_PREFIX = f"Resource URI: {_RESOURCE_URI}\n"


def _text_resource(text: str) -> mcp_types.EmbeddedResource:
    return mcp_types.EmbeddedResource(
        type="resource",
        resource=mcp_types.TextResourceContents(
            uri=_RESOURCE_URI, mime_type="text/markdown", text=text
        ),
    )


@pytest.fixture
def parser():
    return mcp_text_parser


def test_preserves_acknowledgement_and_embedded_file(parser):
    acknowledgement = "successfully downloaded text file (SHA: abc123)"
    body = "# Recorded Testing\n\nRun the tests in playback mode."
    result = mcp_types.CallToolResult.model_validate(
        {
            "content": [
                {"type": "text", "text": acknowledgement},
                {
                    "type": "resource",
                    "resource": {
                        "uri": _RESOURCE_URI,
                        "mimeType": "text/markdown",
                        "text": body,
                    },
                },
                {"type": "text", "text": "Trailing text"},
            ],
            "isError": False,
        }
    )

    assert parser(result) == f"{acknowledgement}\n{_RESOURCE_PREFIX}{body}\nTrailing text"


def test_preserves_resource_only_result(parser):
    body = "# Guide\n\nThe full document body."

    assert parser(mcp_types.CallToolResult(content=[_text_resource(body)])) == (
        _RESOURCE_PREFIX + body
    )


@pytest.mark.parametrize("embedded", [False, True], ids=["text", "resource"])
def test_preserves_large_output(parser, embedded):
    prefix = _RESOURCE_PREFIX if embedded else ""
    body = "x" * 25000
    content = _text_resource(body) if embedded else mcp_types.TextContent(type="text", text=body)
    expected = prefix + body

    assert parser(mcp_types.CallToolResult(content=[content])) == expected


def test_agent_framework_parser_remains_bounded():
    body = "x" * 25000

    result = bounded_mcp_text_parser(
        mcp_types.CallToolResult(content=[mcp_types.TextContent(type="text", text=body)])
    )

    assert len(result) < len(body)
    assert result.endswith("\n... [truncated]")


@pytest.mark.parametrize("include_text", [False, True])
def test_unsupported_content_preserves_existing_behavior(parser, include_text):
    content = [
        mcp_types.ImageContent(type="image", data="aW1hZ2U=", mime_type="image/png"),
        mcp_types.EmbeddedResource(
            type="resource",
            resource=mcp_types.BlobResourceContents(
                uri="https://example.com/file.bin",  # pyright: ignore[reportCallIssue] -- MCP accepts URI strings
                mime_type="application/octet-stream",
                blob="YmluYXJ5",
            ),
        ),
    ]
    if include_text:
        content.append(mcp_types.TextContent(type="text", text="Supported text"))

    assert parser(mcp_types.CallToolResult(content=content)) == (
        "Supported text" if include_text else "null"
    )


def test_empty_result_preserves_existing_behavior(parser):
    assert parser(mcp_types.CallToolResult(content=[])) == "null"
