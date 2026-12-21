"""Offline coverage of always-on answering-model assessments."""

from __future__ import annotations

import asyncio
import itertools
import json
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import httpx
import pytest
from pydantic import ValidationError

from models.chat import (
    AspectResult,
    AspectValue,
    ChatAgentOutput,
    ChatAgentReference,
    ChatRequest,
    ChatResponse,
    EvidenceAssessment,
    EvidenceAspects,
    ProvisionalBand,
)
from models.conversation import ConversationMappingItem, ConversationMessageItem, ConversationType, Role
from models.knowledge import DocumentContext, Reference, SearchKnowledgeBaseResult
from services.chat_service import ChatService
from services.evidence_assessment_service import provisional_band

ASPECTS = tuple(EvidenceAspects.model_fields)
AGENT_ROOT = Path(__file__).resolve().parents[1]
ASSESSMENT_PROMPT = AGENT_ROOT / "prompts" / "evidence_assessment.md"


def _mapping(conversation_id: str, *, requires_rebuild: bool = False) -> ConversationMappingItem:
    return ConversationMappingItem(
        id=conversation_id,
        customer_conversation_id=conversation_id,
        mapping_key=f"teams_channel:{conversation_id}",
        agent_conversation_id="hosted-conversation",
        conversation_type=ConversationType.teams_channel,
        requires_rebuild=requires_rebuild,
    )


def _saved_message(conversation_id: str, message_id: str, content: str) -> ConversationMessageItem:
    return ConversationMessageItem(
        id=message_id,
        sender_role=Role.User,
        sender_id="author-1",
        sender_name="Author",
        content=content,
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=ConversationType.teams_channel,
        conversation_partition=f"teams_channel:{conversation_id}",
    )


def _criteria(instructions: str) -> dict[str, dict[str, str]]:
    criteria = {}
    for line in instructions.splitlines():
        if line.startswith("| **"):
            heading, *definitions = [cell.strip() for cell in line.strip("|").split("|")]
            aspect = heading.strip("*").lower().replace(" ", "_")
            criteria[aspect] = dict(zip(("pass", "limited", "fail"), definitions, strict=True))
    return criteria


def _aspect(value: AspectValue) -> AspectResult:
    reasons = {
        "pass": "The inspected evidence meets this requirement.",
        "limited": "A disclosed, bounded limitation remains in a non-decisive part.",
        "fail": "An essential requirement remains unmet.",
    }
    return AspectResult(value=value, reason=reasons[value])


def _aspects(value: AspectValue = "pass") -> EvidenceAspects:
    return EvidenceAspects.model_validate({aspect: _aspect(value) for aspect in ASPECTS})


def _generated(
    value: AspectValue | None = "pass",
    *,
    answer: str = "Single answer",
    references: list[ChatAgentReference] | None = None,
) -> ChatAgentOutput:
    return ChatAgentOutput(
        answer=answer,
        references=references or [],
        aspects=_aspects(value) if value is not None else None,
    )


def test_static_instructions_use_rubric_and_request_brief_reasons():
    instructions = ASSESSMENT_PROMPT.read_text(encoding="utf-8").strip()
    criteria = _criteria(instructions)
    assert tuple(criteria) == ASPECTS
    assert instructions.count("## Assessment rules") == 1
    assert instructions.count("## Aspect criteria") == 1
    assert "same final generation" in instructions
    assert "one short, single-line sentence" in instructions
    assert "Teams" not in instructions
    assert all(set(definitions) == {"pass", "limited", "fail"} for definitions in criteria.values())
    assert "Fail before Limited before Pass" in instructions
    assert "all important claims, directly or by sound deduction with supported premises" in criteria["support"]["pass"]
    assert "recent observations of the correct target" in criteria["support"]["pass"]
    assert "all necessary premises are supported" in criteria["support"]["limited"]
    assert "disclosed, evidence-bounded uncertainty is non-decisive" in criteria["support"]["limited"]
    assert "unverified prerequisite that could change the main recommendation" in criteria["support"]["fail"]
    assert "Caveats do not repair it." in criteria["support"]["fail"]
    assert "Unverified claims of live state or completion Fail" in criteria["support"]["fail"]
    assert "documentation alone cannot verify them" in criteria["support"]["fail"]
    assert "at the requested specificity" in criteria["fit"]["pass"]
    assert "supplementary guidance stays in scope" in criteria["fit"]["pass"]
    assert "materially limits only a secondary part" in criteria["fit"]["limited"]
    assert "main recommendation applies" in criteria["fit"]["limited"]
    assert "named applicability condition" in criteria["fit"]["limited"]
    assert "unknown condition prevents judging whether the main recommendation applies" in criteria["fit"]["fail"]
    assert "name that condition, not merely an inaccessible source" in criteria["fit"]["fail"]
    assert "attributable, trustworthy and authoritative for each important claim type" in criteria["source_quality"]["pass"]
    assert "Missing factual support alone is not an authority failure." in criteria["source_quality"]["pass"]
    assert "Minimum authority is met" in criteria["source_quality"]["limited"]
    assert "non-decisive provenance or authority limitation" in criteria["source_quality"]["limited"]
    assert "secondary guidance cannot substitute" in criteria["source_quality"]["fail"]
    assert "evidence-backed reconciliation of scope, time and authority" in criteria["consistency"]["pass"]
    assert "Required/approved labels and different-commit reviews are not inherently conflicting" in criteria["consistency"]["pass"]
    assert "disclosed, separable, non-decisive disagreement" in criteria["consistency"]["limited"]
    assert "all supported interpretations preserve the main diagnosis, recommendation and next step" in criteria["consistency"]["limited"]
    assert "choosing a source alone does not resolve it" in criteria["consistency"]["fail"]
    assert "All main and explicitly required outcomes are resolved" in criteria["coverage"]["pass"]
    assert "optional omissions or relevant extras do not lower the rating" in criteria["coverage"]["pass"]
    assert "main outcome is resolved" in criteria["coverage"]["limited"]
    assert "material secondary requested part remains unresolved and needs follow-up" in criteria["coverage"]["limited"]
    assert "main requested outcome remains unresolved or an essential requested part is missing" in criteria["coverage"]["fail"]
    assert "clarification alone does not resolve the original task" in criteria["coverage"]["fail"]


def test_assessment_rules_preserve_normal_retrieval_and_aspect_specific_thresholds():
    instructions = ASSESSMENT_PROMPT.read_text(encoding="utf-8")
    assert "Use the normal answering and retrieval workflow" in instructions
    assert "do not retrieve additional evidence solely for assessment" in instructions
    assert "do not retrieve or execute anything" not in instructions
    rules = instructions.split("## Assessment rules\n", 1)[1].split("## Aspect criteria\n", 1)[0]
    assert len([line for line in rules.splitlines() if line.startswith("- ")]) == 2
    assert "important claims (those that can change the diagnosis, recommendation, next step or expected result)" in rules
    assert "the full request for Coverage" in rules
    assert "Fail before Limited before Pass without averaging claims" in rules
    assert "Limited requires" not in rules
    assert "Pass means" not in rules
    assert "Fail means" not in rules


def test_generation_schema_requires_all_five_value_reason_pairs():
    schema = ChatAgentOutput.model_json_schema()
    assert list(schema["properties"]) == [
        "answer", "references", "aspects",
    ]
    assert set(schema["required"]) == {"answer", "references"}
    assert set(schema["$defs"]["EvidenceAspects"]["required"]) == set(ASPECTS)
    result_schema = schema["$defs"]["AspectResult"]
    assert set(result_schema["required"]) == {"value", "reason"}
    assert result_schema["additionalProperties"] is False
    assert set(result_schema["properties"]["value"]["enum"]) == {
        "pass", "limited", "fail",
    }


@pytest.mark.parametrize("reason", [None, 1, ["line"]])
def test_aspect_reasons_must_be_strings(reason):
    with pytest.raises(ValidationError):
        AspectResult.model_validate({"value": "pass", "reason": reason})


@pytest.mark.parametrize("value", ["pass", "limited", "fail"])
def test_every_aspect_value_requires_a_reason(value):
    with pytest.raises(ValidationError):
        AspectResult.model_validate({"value": value})
    result = AspectResult(value=value, reason="Observed evidence explains this value.")
    assert result.reason == "Observed evidence explains this value."


@pytest.mark.parametrize("aspect", ASPECTS)
def test_valid_generation_requires_every_aspect(aspect):
    raw = _generated().model_dump()
    del raw["aspects"][aspect]
    with pytest.raises(ValidationError):
        ChatAgentOutput.model_validate(raw)


@pytest.mark.parametrize("raw", [
    {"value": "abstain", "reason": "Unable to assess."},
    {"value": "unknown", "reason": "An unsupported label."},
    {"value": "pass", "reason": "Supported.", "probability": 1.0},
])
def test_aspect_result_rejects_unknown_labels_and_fields(raw):
    with pytest.raises(ValidationError):
        AspectResult.model_validate(raw)


def test_generated_answer_roundtrips_and_forbids_extra_fields():
    generated = _generated()
    raw = generated.model_dump(mode="json")
    assert set(raw.keys()) == {"answer", "references", "aspects"}
    assert ChatAgentOutput.model_validate_json(generated.model_dump_json()) == generated
    assert raw["aspects"]["support"] == {"value": "pass", "reason": _aspect("pass").reason}

    raw["unexpected"] = "value"
    with pytest.raises(ValidationError):
        ChatAgentOutput.model_validate(raw)


def test_bands_are_deterministic_and_use_values_not_explanation_text():
    assert provisional_band(_aspects()) is ProvisionalBand.High
    assert provisional_band(_aspects("limited")) is ProvisionalBand.Medium
    assert provisional_band(_aspects("fail")) is ProvisionalBand.Low
    changed_reasons = EvidenceAspects.model_validate({
        aspect: {"value": "fail", "reason": "Explanation text cannot change the aspect value."}
        for aspect in ASPECTS
    })
    assert provisional_band(changed_reasons) == provisional_band(_aspects("fail"))


def test_all_aspect_combinations_use_existing_confidence_bands():
    for combination in itertools.product(("pass", "limited", "fail"), repeat=5):
        aspects = EvidenceAspects.model_validate({
            aspect: _aspect(value) for aspect, value in zip(ASPECTS, combination)
        })
        if "fail" in combination:
            expected = "Low"
        elif "limited" in combination:
            expected = "Medium"
        else:
            expected = "High"
        assert provisional_band(aspects) == expected


def test_unassessed_chat_agent_output_has_no_band():
    generated = _generated(None)
    assert generated.aspects is None
    assert provisional_band(generated.aspects) is None


@pytest.mark.parametrize("value", ["pass", "limited", "fail"])
def test_normal_postprocessing_returns_plain_answer_and_assessment(value):
    generated = _generated(value)
    response = SimpleNamespace(id="response-1", output=[], output_text=generated.model_dump_json())
    request = ChatRequest(tenant_id="api_spec_review_bot", message={"role": "user", "content": "Question"})
    result = ChatService()._postprocess(request, response, None)
    assert result.answer == generated.answer
    assert not {"confidence", "notify_experts"} & result.model_dump().keys()
    assert result.full_context is None
    expected_band = {"pass": "High", "limited": "Medium", "fail": "Low"}[value]
    expected_assessment = {
        **generated.model_dump(mode="json", exclude={"answer", "references"}),
        "provisional_band": expected_band,
    }
    assert result.assessment is not None
    assert result.assessment.model_dump(mode="json") == expected_assessment
    assert result.model_dump(mode="json")["assessment"] == expected_assessment
    assert ChatResponse.model_validate_json(result.model_dump_json()).assessment == result.assessment


def test_normal_postprocessing_preserves_document_context_for_existing_evaluation():
    reference = Reference(
        title="Guide", link="https://example.com/guide", source="guidelines", content="Source passage",
    )
    generated = _generated(
        answer="Guidance",
        references=[ChatAgentReference(title="Guide", link="https://example.com/guide")],
    )
    service = ChatService()
    service._extract_tool_results = MagicMock(return_value={
        "search_knowledge_base": [SearchKnowledgeBaseResult(results=[reference])],
    })
    request = ChatRequest(
        tenant_id="api_spec_review_bot", message={"role": "user", "content": "Question"},
        with_full_context=True,
    )
    response = SimpleNamespace(id="response-1", output=[], output_text=generated.model_dump_json())
    result = service._postprocess(request, response, "hosted-conversation")
    assert result.answer == "Guidance"
    assert result.agent_conversation_id == "hosted-conversation"
    assert result.references[0].content == "Source passage"
    assert json.loads(result.full_context) == [DocumentContext.from_reference(reference).model_dump(mode="json")]
    assert result.assessment.aspects == generated.aspects
    assert "answer" not in result.assessment.model_dump()


@pytest.mark.parametrize("answer", ["Plain answer.", '{"result": "User-requested JSON"}'])
def test_plain_output_from_older_deployments_is_preserved(answer):
    response = SimpleNamespace(id="plain-response", output=[], output_text=answer)
    request = ChatRequest(tenant_id="api_spec_review_bot", message={"role": "user", "content": "Question"})
    result = ChatService()._postprocess(request, response, None)
    assert result.answer == answer
    assert result.assessment is None
    assert result.model_dump()["assessment"] is None
    assert json.loads(result.model_dump_json())["assessment"] is None
    assert result.model_dump()["full_context"] is None


@pytest.mark.parametrize("assessment_fields", [{}, {"assessment": None}], ids=["omitted", "null"])
def test_assessment_is_optional_without_expert_or_delivery_contract_changes(assessment_fields):
    response = ChatResponse.model_validate({
        "id": "response-1", "answer": "Plain answer.", "has_result": True, **assessment_fields,
    })
    assert response.assessment is None
    assert response.model_dump(mode="json")["assessment"] is None
    assert not {"confidence", "notify_experts"} & ChatResponse.model_fields.keys()
    assert "channel_id" not in ChatRequest.model_fields
    assert "assessment" not in ChatResponse.model_json_schema()["required"]
    assert set(ChatResponse.model_json_schema(mode="serialization")["properties"]) == set(ChatResponse.model_fields)
    schema = EvidenceAssessment.model_json_schema()
    assert set(schema["required"]) == {"aspects", "provisional_band"}
    assert "answer" not in schema["properties"]


@pytest.mark.parametrize("change", ["missing_aspects", "extra_field"])
def test_response_assessment_forbids_null_aspects_and_extra_fields(change):
    raw = {
        **_generated().model_dump(mode="json", exclude={"answer", "references"}),
        "provisional_band": "High",
    }
    if change == "missing_aspects":
        raw["aspects"] = None
    else:
        raw["extra"] = "unexpected"
    with pytest.raises(ValidationError):
        EvidenceAssessment.model_validate(raw)


@pytest.mark.asyncio
@pytest.mark.parametrize("endpoint", ["/completion", "/agent/chat"])
@pytest.mark.parametrize("value", ["pass", "limited", "fail", "legacy"])
async def test_chat_endpoints_serialize_assessment_without_changing_visible_answer(monkeypatch, endpoint, value):
    import server

    request = ChatRequest(
        tenant_id="api_spec_review_bot", message={"role": "user", "content": "Question"},
    )
    output_text = "Plain answer." if value == "legacy" else _generated(value).model_dump_json()
    response = SimpleNamespace(id="response-1", output=[], output_text=output_text)
    expected = ChatService()._postprocess(request, response, None)
    service = SimpleNamespace(chat=AsyncMock(return_value=expected))
    monkeypatch.setattr(server, "_chat_service", service)
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=server.app), base_url="http://test",
    ) as client:
        result = await client.post(endpoint, json=request.model_dump(mode="json"))

    assert result.status_code == 200
    assert result.json() == expected.model_dump(mode="json")
    if value == "legacy":
        assert result.json()["assessment"] is None
    else:
        assert "answer" not in result.json()["assessment"]
    service.chat.assert_awaited_once()


def test_both_chat_routes_document_the_assessment_response():
    import server

    schema = server.app.openapi()
    response_schema = schema["components"]["schemas"]["ChatResponse"]
    assert "assessment" in response_schema["properties"]
    assert "assessment" not in response_schema["required"]
    assert {"type": "null"} in response_schema["properties"]["assessment"]["anyOf"]
    for endpoint in ("/completion", "/agent/chat"):
        documented = schema["paths"][endpoint]["post"]["responses"]["200"]["content"]["application/json"]["schema"]
        assert documented == {"$ref": "#/components/schemas/ChatResponse"}


@pytest.mark.asyncio
@pytest.mark.parametrize("value", ["pass", "fail"])
async def test_chat_keeps_normal_conversation_and_persists_only_the_answer(monkeypatch, value):
    import services.chat_service as chat_module

    generated = _generated(value)
    response = SimpleNamespace(
        id="response-1", status="completed", output=[], output_text=generated.model_dump_json(),
    )
    client = SimpleNamespace(invoke=AsyncMock(return_value=("trace-1", response)))
    monkeypatch.setattr(chat_module, "HostedAgentClient", lambda _: client)
    monkeypatch.setattr(chat_module, "get_tenant_config", lambda _: SimpleNamespace())
    tasks = []
    monkeypatch.setattr(
        chat_module.BackgroundTaskTracker, "instance",
        lambda: SimpleNamespace(track=tasks.append),
    )
    openai = MagicMock()
    openai.conversations.retrieve = AsyncMock()
    service = ChatService(
        project_client=MagicMock(), openai_client=openai,
        settings=lambda key, default=None: default,
    )
    service._resolve_agent_configuration = MagicMock(return_value=("chat-agent", "1"))
    service._get_agent = AsyncMock(return_value=SimpleNamespace(name="chat-agent", version="1"))
    service._build_tenant_system_message = MagicMock(return_value="Tenant instructions.")
    service._conversation_service.get_agent_conversation_mapping = AsyncMock(return_value=_mapping("thread-1"))
    service._conversation_service.has_other_user_reply = AsyncMock(return_value=False)
    service._conversation_service.save_conversation = AsyncMock()
    request = ChatRequest(
        tenant_id="api_spec_review_bot", conversation_id="thread-1", conversation_type="teams_channel",
        message={"role": "user", "content": "Question", "user_id": "author-1"},
    )

    result = await service.chat(request)
    await asyncio.gather(*tasks)

    assert result.answer == generated.answer
    assert result.id == response.id and result.trace_id == "trace-1"
    assert result.agent_conversation_id == "hosted-conversation"
    assert result.assessment.aspects == generated.aspects
    assert result.suppress_reply is False
    openai.conversations.retrieve.assert_awaited_once_with("hosted-conversation")
    assert client.invoke.await_args.kwargs["agent_conversation_id"] == "hosted-conversation"
    saved = service._conversation_service.save_conversation.await_args.args[0]
    assert saved.content == generated.answer


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "value, has_other_human, is_direct_mention, message_id, expected_suppressed, expect_query, reset_failure",
    [
        ("fail", True, False, "reply-2", True, True, None),
        ("fail", True, False, "root-1", False, False, None),
        ("fail", False, False, "reply-2", False, True, None),
        ("fail", True, True, "reply-2", False, False, None),
        ("limited", True, False, "reply-2", False, True, None),
        ("pass", True, False, "reply-2", False, True, None),
        (None, True, False, "reply-2", True, True, None),
        (None, True, False, "root-1", False, False, None),
        (None, False, False, "reply-2", False, True, None),
        (None, True, True, "reply-2", False, False, None),
        ("fail", True, False, "reply-2", True, True, "read"),
        ("fail", True, False, "reply-2", True, True, "create"),
        ("fail", True, False, "reply-2", True, True, "seed"),
        ("fail", True, False, "reply-2", True, True, "mapping"),
    ],
)
async def test_chat_suppresses_and_skips_saving_low_band_only_when_third_person_joined(
    monkeypatch, value, has_other_human, is_direct_mention, message_id, expected_suppressed, expect_query,
    reset_failure,
):
    import services.chat_service as chat_module

    generated = _generated(value)
    response = SimpleNamespace(
        id="response-suppress", status="completed", output=[], output_text=generated.model_dump_json(),
    )
    client = SimpleNamespace(invoke=AsyncMock(return_value=("trace-1", response)))
    monkeypatch.setattr(chat_module, "HostedAgentClient", lambda _: client)
    monkeypatch.setattr(chat_module, "get_tenant_config", lambda _: SimpleNamespace())
    tasks = []
    monkeypatch.setattr(
        chat_module.BackgroundTaskTracker, "instance",
        lambda: SimpleNamespace(track=tasks.append),
    )
    openai = MagicMock()
    openai.conversations.retrieve = AsyncMock()
    openai.conversations.create = AsyncMock(return_value=SimpleNamespace(id="replacement-conversation"))
    openai.conversations.items.create = AsyncMock()
    service = ChatService(
        project_client=MagicMock(), openai_client=openai,
        settings=lambda key, default=None: default,
    )
    service._resolve_agent_configuration = MagicMock(return_value=("chat-agent", "1"))
    service._get_agent = AsyncMock(return_value=SimpleNamespace(name="chat-agent", version="1"))
    service._build_tenant_system_message = MagicMock(return_value="Tenant instructions.")
    service._conversation_service.has_other_user_reply = AsyncMock(return_value=has_other_human)
    service._conversation_service.save_conversation = AsyncMock()
    conversation_id = "19:chan@thread.tacv2;messageid=root-1"
    stored_mapping = _mapping(conversation_id)

    async def get_mapping(*_args):
        return stored_mapping

    async def save_mapping(customer_id, conversation_type, agent_conversation_id, *, requires_rebuild=False):
        nonlocal stored_mapping
        if reset_failure == "mapping" and not requires_rebuild:
            raise RuntimeError("Mapping write failed")
        stored_mapping = stored_mapping.model_copy(update={
            "agent_conversation_id": agent_conversation_id,
            "requires_rebuild": requires_rebuild,
        })

    service._conversation_service.get_agent_conversation_mapping = AsyncMock(side_effect=get_mapping)
    service._conversation_service.save_agent_conversation_mapping = AsyncMock(side_effect=save_mapping)
    service._conversation_service.get_messages_by_conversation_id = AsyncMock(return_value=[
        _saved_message(conversation_id, "root-1", "Visible question"),
        _saved_message(conversation_id, message_id, "Follow-up"),
    ])
    if reset_failure == "read":
        service._conversation_service.get_messages_by_conversation_id.side_effect = RuntimeError("Cosmos read failed")
    elif reset_failure == "create":
        openai.conversations.create.side_effect = RuntimeError("Create failed")
    elif reset_failure == "seed":
        openai.conversations.items.create.side_effect = RuntimeError("Seed failed")
    request = ChatRequest(
        tenant_id="api_spec_review_bot",
        conversation_id=conversation_id,
        conversation_type="teams_channel",
        is_direct_mention=is_direct_mention,
        message={"id": message_id, "role": "user", "content": "Follow-up", "user_id": "author-1"},
    )

    result = await service.chat(request)
    await asyncio.gather(*tasks)

    assert result.suppress_reply is expected_suppressed
    if expect_query:
        service._conversation_service.has_other_user_reply.assert_awaited_once_with(
            conversation_id, request.conversation_type, "author-1"
        )
    else:
        service._conversation_service.has_other_user_reply.assert_not_awaited()
    if expected_suppressed:
        service._conversation_service.save_conversation.assert_not_awaited()
        assert service._conversation_service.save_agent_conversation_mapping.await_args_list[0].kwargs == {
            "agent_conversation_id": "hosted-conversation", "requires_rebuild": True,
        }
        assert stored_mapping.requires_rebuild is bool(reset_failure)
        if reset_failure == "read":
            openai.conversations.create.assert_not_awaited()
        if reset_failure:
            openai.conversations.retrieve.reset_mock()
            with pytest.raises(RuntimeError):
                await service._resolve_conversation(openai, request)
            openai.conversations.retrieve.assert_not_awaited()
            assert stored_mapping.requires_rebuild is True
            service._conversation_service.get_messages_by_conversation_id.side_effect = None
            openai.conversations.create.side_effect = None
            openai.conversations.items.create.side_effect = None
            reset_failure = None
            # A new service instance must also honor the persisted rebuild marker.
            retry_service = ChatService(settings=lambda key, default=None: default)
            retry_service._conversation_service = service._conversation_service
            retry_service._build_tenant_system_message = service._build_tenant_system_message
            next_request = request.model_copy(update={
                "message": request.message.model_copy(update={"id": "reply-3", "content": "Next question"}),
            })
            service._conversation_service.get_messages_by_conversation_id.return_value.append(
                _saved_message(conversation_id, "reply-3", "Next question"),
            )
            assert await retry_service._resolve_conversation(openai, next_request) == (
                "replacement-conversation", False,
            )
            openai.conversations.retrieve.assert_not_awaited()
            assert stored_mapping.requires_rebuild is False
            replay = openai.conversations.items.create.await_args.kwargs["items"]
            assert [item["content"] for item in replay] == [
                "Tenant instructions.", "Visible question", "Follow-up",
            ]
        else:
            openai.conversations.create.assert_awaited_once_with()
            replay = openai.conversations.items.create.await_args.kwargs["items"]
            assert [item["content"] for item in replay] == [
                "Tenant instructions.", "Visible question", "Follow-up",
            ]
        assert all(
            generated.answer != item["content"]
            for item in openai.conversations.items.create.await_args.kwargs["items"]
        )
    else:
        service._conversation_service.save_conversation.assert_awaited_once()
        openai.conversations.create.assert_not_awaited()


@pytest.mark.asyncio
async def test_empty_visible_history_is_a_successful_reset():
    service = ChatService(settings=lambda key, default=None: default)
    service._conversation_service.get_messages_by_conversation_id = AsyncMock(return_value=[])
    service._conversation_service.save_agent_conversation_mapping = AsyncMock()
    openai = MagicMock()
    openai.conversations.create = AsyncMock(return_value=SimpleNamespace(id="empty-replacement"))
    openai.conversations.items.create = AsyncMock()
    request = ChatRequest(
        tenant_id="api_spec_review_bot",
        conversation_id="thread",
        conversation_type="teams_channel",
        message={"role": "user", "content": "Question"},
    )
    tenant_item = {"type": "message", "role": "system", "content": "Tenant instructions."}

    replacement_id = await service._reset_hosted_conversation_to_visible_messages(
        request, openai, tenant_item,
    )

    assert replacement_id == "empty-replacement"
    openai.conversations.items.create.assert_awaited_once_with(
        conversation_id="empty-replacement", items=[tenant_item],
    )
    service._conversation_service.save_agent_conversation_mapping.assert_awaited_once_with(
        "thread", request.conversation_type, agent_conversation_id="empty-replacement",
    )


@pytest.mark.parametrize("change", ["missing_reason", "missing_aspect", "extra_field"])
def test_malformed_structured_output_falls_back_without_raising(caplog, change):
    raw = _generated(answer="Useful runtime answer").model_dump()
    if change == "missing_reason":
        del raw["aspects"]["support"]["reason"]
    elif change == "missing_aspect":
        del raw["aspects"]["support"]
    else:
        raw["unexpected"] = "value"
    raw_text = json.dumps(raw)
    response = SimpleNamespace(id="invalid-response", output=[], output_text=raw_text)
    request = ChatRequest(tenant_id="api_spec_review_bot", message={"role": "user", "content": "Question"})
    result = ChatService()._postprocess(request, response, None)
    assert result.answer == raw_text
    assert result.assessment is None
    assert "did not match ChatAgentOutput" in caplog.text


@pytest.mark.asyncio
async def test_agent_startup_always_enables_assessment_and_keeps_normal_runtime(monkeypatch):
    from agents.chat_agent import init as entrypoint
    from utils.tool_security import ToolOutputSecurityMiddleware

    monkeypatch.setenv("LOCAL_AGENT_ENDPOINT", "http://unused.invalid:8088")
    monkeypatch.setattr(entrypoint.app_config, "init", AsyncMock())
    monkeypatch.setattr(entrypoint, "cfg", lambda key, default=None: "medium")
    monkeypatch.setattr(entrypoint, "install_log_sanitization", MagicMock())
    client, project = MagicMock(), MagicMock()
    monkeypatch.setattr(entrypoint, "get_agent_client", lambda: client)
    monkeypatch.setattr(entrypoint, "get_project_client", lambda: project)
    web_search = object()
    web_search_factory = MagicMock(return_value=web_search)
    monkeypatch.setattr(entrypoint, "create_web_search_tool", web_search_factory)
    monkeypatch.setattr(entrypoint, "KnowledgeTools", MagicMock())
    monkeypatch.setattr(entrypoint, "create_ado_mcp_tool", AsyncMock(return_value=None))
    azsdk_tool = object()
    azsdk_factory = AsyncMock(return_value=azsdk_tool)
    monkeypatch.setattr(entrypoint, "create_azsdk_mcp_tool", azsdk_factory)
    monkeypatch.setattr(entrypoint, "create_github_mcp_tool", AsyncMock(return_value=None))
    monkeypatch.setattr(entrypoint, "create_tenant_skills", MagicMock(return_value=[]))
    monkeypatch.setattr(entrypoint, "create_support_channels_skill", MagicMock(return_value=None))
    file_skills = SimpleNamespace(get_skills=AsyncMock(return_value=[]))
    monkeypatch.setattr(entrypoint, "FileSkillsSource", MagicMock(return_value=file_skills))
    skills, memory, compaction = object(), object(), object()
    monkeypatch.setattr(entrypoint, "SkillsProvider", MagicMock(return_value=skills))
    memory_factory = MagicMock(return_value=memory)
    monkeypatch.setattr(entrypoint, "MemoryContextProvider", memory_factory)
    monkeypatch.setattr(entrypoint, "CompactionProvider", MagicMock(return_value=compaction))
    ensure_memory = AsyncMock()
    monkeypatch.setattr(entrypoint, "ensure_user_memory_store", ensure_memory)
    agent_factory = MagicMock()
    monkeypatch.setattr(entrypoint, "Agent", agent_factory)
    server = SimpleNamespace(run_async=AsyncMock())
    server_factory = MagicMock(return_value=server)
    monkeypatch.setattr(entrypoint, "ResponsesHostServer", server_factory)

    await entrypoint.main()
    await asyncio.gather(*list(entrypoint._background_tasks))

    options = agent_factory.call_args.kwargs
    original = (AGENT_ROOT / "agents" / "chat_agent" / "instruction.md").read_text(encoding="utf-8").strip()
    assessment = ASSESSMENT_PROMPT.read_text(encoding="utf-8").strip()
    assert options["instructions"] == original + "\n\n" + assessment
    assert options["default_options"]["response_format"] is ChatAgentOutput
    assert options["default_options"]["include"] == ["web_search_call.action.sources"]
    assert options["context_providers"] == [skills, memory, compaction]
    assert len(options["middleware"]) == 1
    assert isinstance(options["middleware"][0], ToolOutputSecurityMiddleware)
    assert azsdk_tool in options["tools"]
    azsdk_factory.assert_awaited_once_with()
    assert web_search in options["tools"]
    web_search_factory.assert_called_once_with(client)
    memory_factory.assert_called_once_with(project)
    ensure_memory.assert_awaited_once_with(project)
    server_factory.assert_called_once_with(agent_factory.return_value)
    server.run_async.assert_awaited_once_with()


@pytest.mark.asyncio
async def test_mcp_server_agent_startup_enables_assessment(monkeypatch):
    from agents.azure_mcp_server_agent import init as entrypoint

    monkeypatch.setattr(entrypoint.app_config, "init", AsyncMock())
    monkeypatch.setattr(entrypoint, "cfg", lambda key, default=None: "medium")
    client, project = MagicMock(), MagicMock()
    monkeypatch.setattr(entrypoint, "get_agent_client", lambda: client)
    monkeypatch.setattr(entrypoint, "get_project_client", lambda: project)
    monkeypatch.setattr(entrypoint, "create_web_search_tool", MagicMock(return_value=object()))
    monkeypatch.setattr(entrypoint, "KnowledgeTools", MagicMock())
    monkeypatch.setattr(entrypoint, "create_github_mcp_tool", AsyncMock(return_value=None))
    monkeypatch.setattr(entrypoint, "create_mslearn_mcp_tool", AsyncMock(return_value=None))
    monkeypatch.setattr(entrypoint, "create_tenant_skills", MagicMock(return_value=[object()]))
    file_skills = SimpleNamespace(get_skills=AsyncMock(return_value=[]))
    monkeypatch.setattr(entrypoint, "FileSkillsSource", MagicMock(return_value=file_skills))
    monkeypatch.setattr(entrypoint, "SkillsProvider", MagicMock())
    monkeypatch.setattr(entrypoint, "MemoryContextProvider", MagicMock())
    monkeypatch.setattr(entrypoint, "CompactionProvider", MagicMock())
    monkeypatch.setattr(entrypoint, "ensure_user_memory_store", AsyncMock())
    agent_factory = MagicMock()
    monkeypatch.setattr(entrypoint, "Agent", agent_factory)
    server = SimpleNamespace(run_async=AsyncMock())
    monkeypatch.setattr(entrypoint, "ResponsesHostServer", MagicMock(return_value=server))

    await entrypoint.main()
    await asyncio.gather(*list(entrypoint._background_tasks))

    options = agent_factory.call_args.kwargs
    original = (
        AGENT_ROOT / "agents" / "azure_mcp_server_agent" / "instruction.md"
    ).read_text(encoding="utf-8").strip()
    assessment = ASSESSMENT_PROMPT.read_text(encoding="utf-8").strip()
    assert options["instructions"] == original + "\n\n" + assessment
    assert options["default_options"]["response_format"] is ChatAgentOutput
