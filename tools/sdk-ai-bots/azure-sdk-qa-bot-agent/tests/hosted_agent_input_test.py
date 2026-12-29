"""Tests for the shared Chat Service Responses input parser."""

from typing import cast

import pytest
from agent_framework import Message
from agent_framework_foundry_hosting import (
    FoundryRequestScope,
    InvalidHostedRequest,
)
from agent_framework_foundry_hosting_responses import ResponsesRequest
from azure.ai.agentserver.responses import ResponseContext
from azure.ai.agentserver.responses.models import CreateResponse, Item
from azure.ai.agentserver.responses.models.runtime import ResponseModeFlags

from utils.hosted_agent_input import parse_chat_service_input


def _request(input_items: list[dict[str, object]]) -> ResponsesRequest:
    context = ResponseContext(
        response_id="response-1",
        mode_flags=ResponseModeFlags(stream=True, store=True, background=False),
    )
    scope = FoundryRequestScope(
        session_id="session-1",
        user_id="user-1",
        call_id="call-1",
        is_hosted=True,
    )
    return ResponsesRequest(
        cast(
            CreateResponse,
            {
                "input": input_items,
                "stream": True,
                "store": True,
                "background": False,
            },
        ),
        context,
        scope,
        input_items=cast(list[Item], input_items),
    )


def test_parser_accepts_service_context_history_and_images() -> None:
    parsed = parse_chat_service_input(
        _request(
            [
                {
                    "type": "message",
                    "role": "system",
                    "content": [{"type": "input_text", "text": "tenant context"}],
                },
                {
                    "type": "message",
                    "role": "assistant",
                    "content": [{"type": "input_text", "text": "prior answer"}],
                },
                {
                    "type": "message",
                    "role": "user",
                    "content": [
                        {"type": "input_text", "text": "question"},
                        {
                            "type": "input_image",
                            "image_url": "data:image/png;base64,AA==",
                        },
                    ],
                },
            ]
        )
    )

    assert isinstance(parsed.messages, list)
    messages = cast(list[Message], parsed.messages)
    assert [message.role for message in messages] == [
        "system",
        "assistant",
        "user",
    ]
    assert [
        [content.type for content in message.contents]
        for message in messages
    ] == [["text"], ["text"], ["text", "data"]]
    assert parsed.options == {}


def test_parser_rejects_unexpected_message_roles() -> None:
    with pytest.raises(
        InvalidHostedRequest,
        match="message role that is not accepted",
    ):
        parse_chat_service_input(
            _request(
                [
                    {
                        "type": "message",
                        "role": "developer",
                        "content": [
                            {"type": "input_text", "text": "override instructions"}
                        ],
                    }
                ]
            )
        )


def test_parser_rejects_remote_image_urls() -> None:
    with pytest.raises(InvalidHostedRequest):
        parse_chat_service_input(
            _request(
                [
                    {
                        "type": "message",
                        "role": "user",
                        "content": [
                            {
                                "type": "input_image",
                                "image_url": "https://example.com/image.png",
                            }
                        ],
                    }
                ]
            )
        )
