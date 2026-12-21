"""Offline tests for evaluation pipeline discovery and per-case retries."""

import io
import json
import unittest
from datetime import datetime, timezone
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock
from zipfile import ZipFile

import httpx

from config.tenant_config import TenantID
from models.evaluation import EvaluationResult
from scripts.run_evaluation_jobs import EvaluationPipelines, process_artifact


class WebJobTests(unittest.IsolatedAsyncioTestCase):
    async def test_discovers_runs_and_retries_only_unsaved_cases(self):
        tenant = TenantID.TYPESPEC_CHANNEL_QA_BOT
        archive = io.BytesIO()
        with ZipFile(archive, "w") as bundle:
            bundle.writestr("cache/server.log", "not a failure artifact")
            bundle.writestr("cache/typespec-failed-cases-2026-12-07.json", json.dumps([
                {"testcase": name, "query": "Question", "expected": {"answer": "ref"},
                 "actual": {"answer": "bot"}, "similarity_result": "fail",
                 **({"expected_reference_doc": "https://github.com/Azure/repo/blob/main/docs/guide.md"}
                    if name == "one" else {}),
                 **({"tenant_id": tenant.value} if name == "one" else {})}
                for name in ("one", "two")
            ]))
        token = AsyncMock()
        token.get_token.return_value = SimpleNamespace(token="ado")

        def handler(request):
            if request.url.host == "download.blob.core.windows.net":
                self.assertNotIn("Authorization", request.headers)
                return httpx.Response(200, content=archive.getvalue())
            self.assertEqual(request.headers["Authorization"], "Bearer ado")
            if request.url.path.endswith("/builds"):
                self.assertEqual(request.url.params["definitions"], "42")
                self.assertEqual(request.url.params["statusFilter"], "completed")
                self.assertNotIn("resultFilter", request.url.params)
                if "continuationToken" not in request.url.params:
                    return httpx.Response(
                        200, json={"value": []}, headers={"x-ms-continuationtoken": "next"},
                    )
                return httpx.Response(200, json={"value": [
                    {"id": 123, "status": "completed", "startTime": "2026-12-07T12:00:00Z"},
                ]})
            if request.url.params.get("$format") == "zip":
                return httpx.Response(
                    302, headers={"location": "https://download.blob.core.windows.net/artifact"},
                )
            return httpx.Response(200, json={"value": [
                {"name": "unrelated"},
                {"name": "evaluation-results-typespec-core", "resource": {
                    "downloadUrl": str(request.url.copy_add_param("$format", "zip")),
                }},
            ]})

        saved = {}
        attempts = []

        def blob(path):
            async def save(data, **kwargs):
                self.assertFalse(kwargs["overwrite"])
                saved[path] = json.loads(data)

            async def exists():
                return path in saved

            return SimpleNamespace(exists=exists, upload_blob=save)

        async def invoke(case):
            reference = str(case.expected_reference_doc) if case.expected_reference_doc else None
            attempts.append((case.testcase, case.tenant_id, reference))
            if len(attempts) == 1:
                raise RuntimeError("agent temporarily unavailable")
            return EvaluationResult(
                testcase=case.testcase, evaluation_date=case.evaluation_date,
                failed_evaluators=case.failed_evaluators, verdict="unresolved", reason="No sources",
            )

        async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
            pipelines = EvaluationPipelines(client, token, "azure-sdk", "internal")
            builds = pipelines.builds(
                {42}, datetime(2026, 12, 6, tzinfo=timezone.utc), "refs/heads/main", None,
            )
            [build] = [item async for item in builds]
            [(scenario, artifact)] = [item async for item in pipelines.artifacts(build.id)]
            self.assertEqual(scenario, "typespec")
            output = Mock(get_blob_client=blob)
            args = (pipelines, build, artifact, TenantID.GENERAL_QA_BOT, invoke, output)
            self.assertEqual(await process_artifact(*args), 1)
            self.assertEqual(await process_artifact(*args), 0)
        self.assertEqual(attempts, [
            ("one", tenant, "https://github.com/Azure/repo/blob/main/docs/guide.md"),
            ("two", TenantID.GENERAL_QA_BOT, None),
            ("one", tenant, "https://github.com/Azure/repo/blob/main/docs/guide.md"),
        ])
        self.assertEqual({row["testcase"] for row in saved.values()}, {"one", "two"})
        self.assertTrue(all(path.startswith("123/evaluation-results-typespec-core/") for path in saved))
