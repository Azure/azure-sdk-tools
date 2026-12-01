"""Offline tests for scheduled evaluation reporting and email delivery."""

import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch
from urllib.error import URLError
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import evaluation_report as report


class EvaluationReportTests(unittest.TestCase):
    def setUp(self):
        self.build = {
            "id": 123,
            "definition": {"id": report.DEFINITION_ID},
            "status": "inProgress",
            "sourceBranch": "refs/heads/main",
        }
        self.timeline = {"records": [
            {"type": "Job", "name": "evaluation (python, core)", "state": "completed"},
            {"type": "Job", "name": "evaluation (go, core)", "state": "completed"},
            {"type": "Job", "name": "Generate and email scheduled evaluation report", "state": "inProgress"},
        ]}
        self.artifacts = {"value": []}

    def generate(self, **kwargs):
        with patch.object(report, "api_json", side_effect=[self.build, self.timeline, self.artifacts]):
            return report.generate_report(123, "test-token", **kwargs)

    def test_pipeline_token_does_not_require_azure_cli(self):
        with patch.dict(os.environ, {"SYSTEM_ACCESSTOKEN": "test-token"}):
            with patch.object(report.shutil, "which") as which:
                self.assertEqual(report.get_token(), "test-token")
                which.assert_not_called()

    def test_local_token_still_uses_azure_cli(self):
        result = MagicMock(returncode=0, stdout="local-token\n")
        with patch.dict(os.environ, {"SYSTEM_ACCESSTOKEN": ""}):
            with patch.object(report.shutil, "which", return_value="az"):
                with patch.object(report.subprocess, "run", return_value=result):
                    self.assertEqual(report.get_token(), "local-token")

    def test_artifact_download_authenticates_with_pipeline_token(self):
        opener = MagicMock()
        opener.open.return_value.__enter__.return_value.read.return_value = b"artifact"
        with patch.object(report, "build_opener", return_value=opener):
            self.assertEqual(report.download("https://dev.azure.com/artifact", "test-token"), b"artifact")
        request = opener.open.call_args.args[0]
        self.assertEqual(request.get_header("Authorization"), "Bearer test-token")

    def test_running_build_is_rejected_by_default(self):
        with self.assertRaisesRegex(ValueError, "has not completed"):
            self.generate()

    def test_running_build_reports_missing_scenarios_without_waiting_for_itself(self):
        text = self.generate(allow_in_progress=True)
        self.assertIn("Build result: pending (run still in progress)", text)
        self.assertEqual(text.count("N/A (results unavailable)"), 2)

    def test_unfinished_evaluation_job_is_rejected(self):
        self.timeline["records"][0]["state"] = "inProgress"
        with self.assertRaisesRegex(ValueError, "Evaluation job .* has not completed"):
            self.generate(allow_in_progress=True)

    def test_completed_build_remains_supported(self):
        self.build.update(status="completed", result="failed")
        self.assertIn("Build result: failed", self.generate())

    def test_results_and_missing_artifacts_are_both_reported(self):
        archive = io.BytesIO()
        with ZipFile(archive, "w") as zipped:
            zipped.writestr("cache/python-result-test.json", json.dumps([
                {"testcase": "passing", "correctness_result": "pass"},
                {"testcase": "failing", "correctness_result": "fail"},
                {"testcase": "missing"},
                {"total_evals": 3, "correctness_pass_rate": 33.3},
            ]))
        self.artifacts["value"].append({
            "name": "evaluation-results-python-core",
            "resource": {"downloadUrl": "https://dev.azure.com/artifact"},
        })
        with patch.object(report, "download", return_value=archive.getvalue()):
            text = self.generate(allow_in_progress=True)
        self.assertIn("Cases: 3; passed: 1; failed: 1; unknown: 1", text)
        self.assertIn("| python | core | 1 | 1 | 1 | 33.3% |", text)
        self.assertIn("| go | core | N/A", text)
        self.assertIn("| failing | Fail | correctness |", text)

    def test_email_payload_contains_report_and_correct_recipient(self):
        opener = MagicMock()
        opener.open.return_value.__enter__.return_value.status = 202
        sender = "non-people-account-for-chatbot <azure-sdk-qa-bot-dm@microsoft.com>"
        with patch.object(report, "get_azure_cli_token", return_value="graph-token") as token:
            with patch.object(report, "build_opener", return_value=opener):
                report.send_report_email(
                    "# Report\n<script>untrusted</script>", 123,
                    "azuresdkqabotproject@service.microsoft.com", sender,
                )
        token.assert_called_once_with("https://graph.microsoft.com/")
        request = opener.open.call_args.args[0]
        self.assertEqual(request.get_method(), "POST")
        self.assertEqual(
            request.full_url,
            "https://graph.microsoft.com/v1.0/users/azure-sdk-qa-bot-dm%40microsoft.com/sendMail",
        )
        self.assertEqual(request.get_header("Authorization"), "Bearer graph-token")
        message = json.loads(request.data)["message"]
        self.assertEqual(message["from"]["emailAddress"], {
            "name": "non-people-account-for-chatbot",
            "address": "azure-sdk-qa-bot-dm@microsoft.com",
        })
        self.assertEqual(message["toRecipients"][0]["emailAddress"]["address"], "azuresdkqabotproject@service.microsoft.com")
        self.assertIn("run 123", message["subject"])
        self.assertEqual(message["body"]["contentType"], "HTML")
        self.assertIn("buildId=123", message["body"]["content"])
        self.assertIn("&lt;script&gt;untrusted&lt;/script&gt;", message["body"]["content"])
        self.assertNotIn("<script>", message["body"]["content"])

    def test_invalid_sender_fails_before_requesting_token(self):
        for value in ("", "not-a-mailbox", "sender@example.test\ninjected"):
            with self.subTest(value=value), patch.object(report, "get_azure_cli_token") as token:
                with self.assertRaisesRegex(ValueError, "sender mailbox"):
                    report.send_report_email("report", 123, "team@example.test", value)
                token.assert_not_called()

    def test_graph_token_never_uses_pipeline_access_token(self):
        result = MagicMock(returncode=0, stdout="graph-token\n")
        with patch.dict(os.environ, {"SYSTEM_ACCESSTOKEN": "devops-token"}):
            with patch.object(report.shutil, "which", return_value="az"):
                with patch.object(report.subprocess, "run", return_value=result) as run:
                    self.assertEqual(report.get_azure_cli_token(report.GRAPH_RESOURCE), "graph-token")
        self.assertIn(report.GRAPH_RESOURCE, run.call_args.args[0])

    def test_graph_token_failure_is_explicit(self):
        result = MagicMock(returncode=1, stdout="", stderr="permission denied")
        with patch.object(report.shutil, "which", return_value="az"):
            with patch.object(report.subprocess, "run", return_value=result):
                with self.assertRaisesRegex(RuntimeError, "permission denied"):
                    report.get_azure_cli_token(report.GRAPH_RESOURCE)

    def test_unexpected_graph_response_fails(self):
        opener = MagicMock()
        opener.open.return_value.__enter__.return_value.status = 200
        with patch.object(report, "get_azure_cli_token", return_value="graph-token"):
            with patch.object(report, "build_opener", return_value=opener):
                with self.assertRaisesRegex(RuntimeError, "unexpected HTTP status 200"):
                    report.send_report_email("report", 123, "team@example.test", "sender@example.test")

    def test_email_options_must_be_provided_together(self):
        for option in ("--email-to", "--email-from"):
            with self.subTest(option=option), patch.object(sys, "stderr", new_callable=io.StringIO):
                with self.assertRaises(SystemExit) as error:
                    report.main(["--build-id", "123", "--output", "report.md", option, "team@example.test"])
                self.assertEqual(error.exception.code, 2)

    def test_main_sends_report_after_writing_it(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "report.md"
            with patch.object(report, "get_token", return_value="token"):
                with patch.object(report, "generate_report", return_value="report") as generate:
                    with patch.object(report, "send_report_email") as send:
                        result = report.main([
                            "--build-id", "123", "--output", str(output),
                            "--allow-in-progress", "--email-to", "team@example.test",
                            "--email-from", "sender@example.test",
                        ])
            self.assertEqual(result, 0)
            self.assertEqual(output.read_text(encoding="utf-8"), "report")
            generate.assert_called_once_with(123, "token", allow_in_progress=True)
            send.assert_called_once_with("report", 123, "team@example.test", "sender@example.test")

    def test_email_failure_fails_command_but_preserves_report(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "report.md"
            with patch.object(report, "get_token", return_value="token"):
                with patch.object(report, "generate_report", return_value="report"):
                    with patch.object(report, "send_report_email", side_effect=URLError("delivery failed")):
                        with patch.object(sys, "stderr", new_callable=io.StringIO) as stderr:
                            result = report.main([
                                "--build-id", "123", "--output", str(output),
                                "--email-to", "team@example.test",
                                "--email-from", "sender@example.test",
                            ])
            self.assertEqual(result, 1)
            self.assertIn("delivery failed", stderr.getvalue())
            self.assertEqual(output.read_text(encoding="utf-8"), "report")


if __name__ == "__main__":
    unittest.main()
