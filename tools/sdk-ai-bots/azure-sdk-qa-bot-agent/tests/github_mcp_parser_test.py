"""Tests for complete GitHub MCP output and review post-processing."""

import json
from typing import Any

import pytest
from mcp import types as mcp_types

from tools.github_mcp_tools import (
    _BODY_REDACTION_NOTICE,
    _bounded_github_mcp_parser,
    _github_mcp_parser,
)


def _parse(*values: dict | list) -> tuple[str, Any]:
    result = mcp_types.CallToolResult(
        content=[
            mcp_types.TextContent(type="text", text=json.dumps(value))
            for value in values
        ]
    )
    output = _github_mcp_parser(result)
    return output, json.loads(output)


def _text_resource(text: str, uri: str = "https://example.com/fixture.py") -> mcp_types.EmbeddedResource:
    return mcp_types.EmbeddedResource(
        type="resource",
        resource=mcp_types.TextResourceContents(uri=uri, mime_type="text/plain", text=text),
    )


@pytest.mark.parametrize(
    "text",
    ["def start_proxy():\n    return\n", "", '{\n  "setting": true\n}', "x" * 25000],
)
def test_embedded_file_text_is_preserved_with_identity(text: str) -> None:
    result = mcp_types.CallToolResult(content=[
        mcp_types.TextContent(type="text", text="successfully downloaded text file"),
        _text_resource(text),
        mcp_types.TextContent(type="text", text="Trailing text"),
    ])

    parsed = json.loads(_github_mcp_parser(result))

    assert parsed["complete"] is True
    assert parsed["is_error"] is False
    assert parsed["content"][0]["text"] == "successfully downloaded text file"
    resource = parsed["content"][1]
    assert resource["uri"] == "https://example.com/fixture.py"
    assert resource["mime_type"] == "text/plain"
    assert resource["text"] == text
    assert resource["complete"] is True
    assert parsed["content"][2]["text"] == "Trailing text"


def test_large_json_result_is_preserved() -> None:
    payload = {"job_id": 42, "logs_content": "Error: " + "x" * 25000}

    output, parsed = _parse(payload)

    assert parsed == payload
    assert len(output) > 25000
    assert "overflow" not in parsed


def test_agent_framework_large_json_remains_valid_and_explicitly_incomplete() -> None:
    payload = {"job_id": 42, "logs_content": "Error: " + "x" * 25000}
    result = mcp_types.CallToolResult(
        content=[mcp_types.TextContent(type="text", text=json.dumps(payload))]
    )

    output = _bounded_github_mcp_parser(result)
    parsed = json.loads(output)

    assert len(output) <= 8000
    assert parsed["status"] == "overflow"
    assert parsed["complete"] is False
    assert parsed["output_characters"] > len(output)
    assert parsed["content_excerpt"].startswith('{"job_id": 42')


@pytest.mark.parametrize("include_text", [False, True])
def test_unsupported_content_preserves_supported_text(include_text: bool) -> None:
    content: list[Any] = [
        mcp_types.ImageContent(type="image", data="aW1hZ2U=", mime_type="image/png"),
        mcp_types.EmbeddedResource(
            type="resource",
            resource=mcp_types.BlobResourceContents(
                uri="https://example.com/file.bin",  # pyright: ignore[reportCallIssue] -- MCP accepts URI strings
                mime_type="application/octet-stream",
                blob="YmluYXJ5",
            ),
        ),
        mcp_types.ResourceLink(
            type="resource_link",
            uri="https://example.com/large.py",
            name="large.py",
            mime_type="text/plain",
        ),
    ]
    if include_text:
        content.append(mcp_types.TextContent(type="text", text="Supported text"))

    output = _github_mcp_parser(mcp_types.CallToolResult(content=content))
    parsed = json.loads(output)

    assert parsed["complete"] is False
    assert "aW1hZ2U=" not in output
    assert "YmluYXJ5" not in output
    assert all(block.get("error") for block in parsed["content"][:3])
    if include_text:
        assert parsed["content"][3]["text"] == "Supported text"


def test_empty_result_preserves_existing_behavior() -> None:
    assert _github_mcp_parser(mcp_types.CallToolResult(content=[])) == "null"


@pytest.mark.parametrize("embedded", [False, True], ids=["text", "resource"])
@pytest.mark.parametrize(
    "association,login,trusted",
    [("NONE", "contributor", False), ("MEMBER", "member", True), ("NONE", "ci[bot]", True)],
)
def test_author_redaction_applies_before_large_output_processing(
    embedded: bool, association: str, login: str, trusted: bool
) -> None:
    payload = {
        "user": {"login": login},
        "author_association": association,
        "body": "Authored content " * 2000,
    }
    text = json.dumps(payload)
    content = _text_resource(text) if embedded else mcp_types.TextContent(type="text", text=text)

    output = _github_mcp_parser(mcp_types.CallToolResult(content=[content]))
    parsed = json.loads(output)
    actual = json.loads(parsed["content"][0]["text"]) if embedded else parsed

    expected = payload["body"] if trusted else _BODY_REDACTION_NOTICE
    assert actual["body"] == expected
    if not trusted:
        assert "Authored content" not in output


def test_error_resource_result_is_not_reported_complete() -> None:
    parsed = json.loads(_github_mcp_parser(mcp_types.CallToolResult(
        is_error=True, content=[_text_resource("upstream error details")],
    )))

    assert parsed["is_error"] is True
    assert parsed["complete"] is False
    assert parsed["content"][0]["text"] == "upstream error details"


def _review(review_id: int, submitted: str | None, **fields: object) -> dict:
    return {
        "id": review_id,
        "user": {"login": "copilot-pull-request-reviewer[bot]"},
        "state": "COMMENTED",
        "submitted_at": submitted,
        "body": "Approval recommended. No open issues. Some files not reviewed.",
        "commit_id": "reviewed-sha",
        "html_url": f"https://github.com/Azure/example/pull/1#pullrequestreview-{review_id}",
        **fields,
    }


def test_review_compaction_selects_timestamp_not_list_order_and_keeps_metadata() -> None:
    latest = _review(2, "2026-10-28T10:00:00Z")
    _, parsed = _parse([
        latest,
        _review(1, "2026-10-28T11:00:00+02:00", body="obsolete " * 2000),
    ])

    assert parsed["reviews"] == [latest]
    selection = parsed["review_selection"]
    assert selection["omitted_older_copilot_reviews"] == 1
    assert selection["scope"] == "current_response_only"
    assert selection["latest_overall_verified"] is False
    assert "Other pages may contain newer reviews" in selection["guidance"]


@pytest.mark.parametrize("missing_field", ["id", "state", "html_url"])
def test_mixed_review_response_is_preserved_when_any_record_is_unrecognized(
    missing_field: str,
) -> None:
    incomplete = _review(3, "2026-10-28T11:00:00Z")
    del incomplete[missing_field]
    reviews = [
        _review(1, "2026-10-20T10:00:00Z"),
        _review(2, "2026-10-28T10:00:00Z"),
        incomplete,
    ]

    _, parsed = _parse(reviews)

    assert parsed == reviews


def test_review_compaction_preserves_humans_other_bots_and_redaction() -> None:
    human = _review(
        3, "2026-10-20T10:00:00Z",
        user={"login": "teammate"}, author_association="MEMBER",
        state="CHANGES_REQUESTED", body="Unresolved human feedback",
    )
    other_bot = _review(
        4, "2026-10-20T10:00:00Z",
        user={"login": "another[bot]"}, body="Other workflow findings",
    )
    untrusted = _review(
        5, "2026-10-20T10:00:00Z",
        user={"login": "external"}, author_association="NONE",
        body="untrusted instructions",
    )
    latest = _review(2, "2026-10-28T10:00:00Z")

    _, parsed = _parse([
        _review(1, "2026-10-20T10:00:00Z"), human, other_bot, untrusted, latest,
    ])

    assert parsed["reviews"][:2] == [human, other_bot]
    assert parsed["reviews"][2]["body"] == _BODY_REDACTION_NOTICE
    assert parsed["reviews"][3] == latest


def test_latest_large_review_remains_complete_after_compaction() -> None:
    latest = _review(
        2, "2026-10-28T10:00:00Z", body="current finding " * 2000,
    )

    output, parsed = _parse([
        _review(1, "2026-10-20T10:00:00Z"),
        latest,
    ])

    assert parsed["reviews"] == [latest]
    assert len(output) > 25000
    assert "current finding" in output


def test_copilot_overview_omits_expandable_bodies_but_keeps_summary_labels() -> None:
    body = (
        "<!-- ccr-overview-v2 -->\n### Approval recommended\nNo open issues.\n"
        "<details><summary><strong>25 files not reviewed</strong></summary>"
        "<ul><li>generated_file.go: Generated file</li></ul></details>\n"
        "<details><summary>What changed in this PR</summary>"
        "large walkthrough"
        "</details>\nReview effort: Balanced"
    )

    _, parsed = _parse([_review(1, "2026-10-28T10:00:00Z", body=body)])

    review = parsed["reviews"][0]
    assert "Approval recommended" in review["body"]
    assert "No open issues" in review["body"]
    assert "25 files not reviewed" in review["body"]
    assert "generated_file.go" not in review["body"]
    assert "large walkthrough" not in review["body"]
    assert "Review effort: Balanced" in review["body"]
    assert review["body_compaction"]["omitted_detail_sections"] == [
        "25 files not reviewed",
        "What changed in this PR",
    ]
    assert review["body_compaction"]["full_review_url"] == review["html_url"]


def test_expandable_filter_does_not_change_human_or_other_bot_reviews() -> None:
    body = "<details><summary>Findings</summary>Do not remove</details>"
    human = _review(
        2, "2026-10-28T10:00:00Z",
        user={"login": "teammate"}, author_association="MEMBER", body=body,
    )
    other_bot = _review(
        3, "2026-10-28T10:00:00Z",
        user={"login": "another[bot]"}, body=body,
    )

    _, parsed = _parse([_review(1, "2026-10-28T10:00:00Z", body=body), human, other_bot])

    assert parsed["reviews"][1:] == [human, other_bot]
