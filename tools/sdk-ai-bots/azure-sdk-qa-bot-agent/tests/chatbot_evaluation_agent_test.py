"""Offline tests for the hosted single-case adjudicator."""

import json
import unittest
from datetime import date
from unittest.mock import AsyncMock

import httpx
from agent_framework import Content, Message
from agent_framework_foundry_hosting import ResponsesHostServer
from pydantic import ValidationError

from agents.chatbot_evaluation_agent.adjudication import check_github_history
from agents.chatbot_evaluation_agent.init import ChatbotEvaluationAgent
from config.tenant_config import TenantID
from models.evaluation import DocumentHistory, EvaluationCase, EvaluationResult
from models.knowledge_retrieve import KnowledgeRetrieveResponse

LINK = "https://github.com/Azure/repo/blob/main/docs/guide.md"
QUOTE = "Run pnpm ci, then pnpm test to verify the installation."
SOURCE = f"{LINK} [passage 1]"
DAY = date(2026, 12, 7)
TENANT = TenantID.TYPESPEC_CHANNEL_QA_BOT


def _case(**kwargs):
    return EvaluationCase.model_validate({
        "testcase": "setup", "tenant_id": TENANT, "evaluation_date": DAY,
        "question": "How do I install and verify dependencies?",
        "expected": "Run pnpm ci, then pnpm test.", "actual": "Run pnpm ci.",
        "failed_evaluators": ["response_completeness"], **kwargs,
    })


def _assessment(accuracy, completeness, reason, quote=QUOTE):
    return json.dumps({
        "accuracy": accuracy, "completeness": completeness, "reason": reason,
        "evidence": [{"source": SOURCE, "quote": quote}],
    })


def _message(case):
    return Message("user", [Content.from_text(case.model_dump_json())])


class HostedEvaluationTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        knowledge = KnowledgeRetrieveResponse.model_validate({
            "has_result": True,
            "knowledge_list": [{"title": "Setup", "source": "repo", "link": LINK, "content": QUOTE}],
        })
        self.retrieve = AsyncMock(return_value=knowledge)
        self.history = AsyncMock(return_value=DocumentHistory(status="changed_since_evaluation"))
        self.judge = AsyncMock()
        self.agent = ChatbotEvaluationAgent(self.retrieve, self.judge, self.history)

    async def test_completeness_failure_with_equal_accuracy_and_shared_evidence(self):
        self.judge.side_effect = [
            _assessment("correct", "complete", "Covers installation and testing."),
            _assessment("correct", "incomplete", "Omits verification with pnpm test."),
        ]
        case = _case()
        server = ResponsesHostServer(self.agent)
        async with (
            server.router.lifespan_context(server),
            httpx.AsyncClient(
                transport=httpx.ASGITransport(app=server), base_url="http://localhost",
            ) as client,
        ):
            response = await client.post("/responses", json={
                "input": case.model_dump_json(), "store": False,
            })
        response.raise_for_status()
        text = response.json()["output"][0]["content"][0]["text"]
        result = EvaluationResult.model_validate_json(text)
        self.assertEqual(result.verdict, "true_failure")
        self.assertEqual(result.case_outcome, "failure")
        self.assertFalse(result.expected_answer_invalid)
        self.assertTrue(result.actual_answer_invalid)
        self.assertEqual(result.accuracy_comparison, "tie")
        self.assertEqual(result.actual.evidence[0].quote, QUOTE)
        self.assertIsNone(result.reference_may_be_outdated)
        self.retrieve.assert_awaited_once()
        self.assertEqual(self.retrieve.await_args.args[0].tenant_id, TENANT)
        self.assertEqual(self.retrieve.await_args.args[0].query, case.question)
        expected, actual = [json.loads(call.args[0]) for call in self.judge.await_args_list]
        self.assertEqual(expected.pop("answer"), case.expected)
        self.assertEqual(actual.pop("answer"), case.actual)
        self.assertEqual(expected.pop("answer_role"), "expected")
        self.assertEqual(actual.pop("answer_role"), "actual")
        self.assertEqual(expected, actual)
        self.assertEqual(expected["sources"], {SOURCE: QUOTE})

    async def test_bad_reference_and_later_changed_source(self):
        self.judge.side_effect = [
            _assessment("incorrect", "incomplete", "Recommends the wrong package manager."),
            _assessment("correct", "complete", "Covers both steps."),
        ]
        stream = self.agent.run([_message(_case(expected="Use npm."))], stream=True)
        updates = [update.text async for update in stream]
        result = EvaluationResult.model_validate_json("".join(updates))
        self.assertEqual(result.verdict, "false_failure_bad_reference")
        self.assertEqual(result.case_outcome, "false_positive")
        self.assertTrue(result.expected_answer_invalid)
        self.assertFalse(result.actual_answer_invalid)
        self.assertEqual(result.accuracy_comparison, "actual")
        self.assertTrue(result.reference_may_be_outdated)
        self.history.assert_awaited_once_with(LINK, DAY)

    async def test_optional_missing_point_marks_false_positive_and_recommends_case_update(self):
        self.judge.side_effect = [
            _assessment("correct", "complete", "The expected answer addresses the question."),
            _assessment("correct", "complete", "The omitted command is optional for this question."),
        ]
        result = EvaluationResult.model_validate_json(
            (await self.agent.run([_message(_case())])).text
        )
        self.assertEqual(result.case_outcome, "false_positive")
        self.assertTrue(result.expected_answer_invalid)
        self.assertFalse(result.actual_answer_invalid)
        self.assertIn("revise the case", result.case_update_recommendation)

    async def test_expected_reference_url_is_retrieved_and_used_as_the_only_source(self):
        self.judge.side_effect = [
            _assessment("correct", "complete", "Expected answer is supported."),
            _assessment("correct", "complete", "Actual answer is supported."),
        ]
        result = EvaluationResult.model_validate_json(
            (await self.agent.run([_message(_case(expected_reference_doc=LINK))])).text
        )
        self.assertEqual(result.case_outcome, "false_positive")
        request = self.retrieve.await_args.args[0]
        self.assertIn(LINK, request.query)
        self.assertEqual([document.link for document in result.documents], [LINK])

    async def test_unretrieved_expected_reference_does_not_fall_back_to_other_sources(self):
        reference = "https://github.com/Azure/other/blob/main/docs/guide.md"
        result = EvaluationResult.model_validate_json(
            (await self.agent.run([_message(_case(expected_reference_doc=reference))])).text
        )
        self.assertEqual(result.verdict, "unresolved")
        self.assertEqual(result.case_outcome, "unresolved")
        self.judge.assert_not_awaited()

    async def test_rejects_batch_and_invented_evidence(self):
        with self.assertRaisesRegex(ValueError, "exactly one"):
            await self.agent.run([_message(_case()), _message(_case())])
        with self.assertRaises(ValidationError):
            await self.agent.run([Message("user", [Content.from_text("[]")])])
        self.retrieve.assert_not_awaited()
        self.judge.return_value = _assessment("correct", "complete", "Claim", quote="Invented.")
        with self.assertRaisesRegex(ValueError, "does not match"):
            await self.agent.run([_message(_case())])

    async def test_routing_only_and_empty_retrieval_do_not_use_judge(self):
        response = await self.agent.run([_message(_case(failed_evaluators=["route_channel"]))])
        self.assertEqual(EvaluationResult.model_validate_json(response.text).verdict, "routing_only")
        self.retrieve.assert_not_awaited()
        self.retrieve.return_value = KnowledgeRetrieveResponse(has_result=False)
        response = await self.agent.run([_message(_case())])
        self.assertEqual(EvaluationResult.model_validate_json(response.text).verdict, "unresolved")
        self.judge.assert_not_awaited()

    async def test_history_checks_file_and_distinguishes_same_day(self):
        committed_at = "2026-12-07T22:00:00Z"

        def handler(request):
            self.assertEqual(request.url.params["path"], "docs/guide.md")
            return httpx.Response(200, json=[{
                "html_url": f"{LINK}/commit/abc",
                "commit": {"committer": {"date": committed_at}},
            }])

        async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
            self.assertEqual((await check_github_history(client, LINK, DAY)).status, "unknown")
            self.assertEqual(
                (await check_github_history(client, LINK, date(2026, 12, 6))).status,
                "changed_since_evaluation",
            )
            self.assertEqual((await check_github_history(client, "https://elsewhere.test", DAY)).status, "unknown")
