"""Create a Markdown report from an Azure DevOps evaluation pipeline run."""

from __future__ import annotations

import argparse
from collections import Counter
from datetime import datetime
from email.utils import parseaddr
from html import escape
import io
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path, PurePosixPath
from urllib.error import URLError
from urllib.parse import quote, urlparse
from urllib.request import HTTPRedirectHandler, Request, build_opener
from zipfile import BadZipFile, ZipFile

ORGANIZATION = "https://dev.azure.com/azure-sdk"
PROJECT = "internal"
DEFINITION_ID = 7918
RESOURCE = "499b84ac-1321-427f-aa17-267ca6975798"
GRAPH_RESOURCE = "https://graph.microsoft.com/"
OPTIONAL_METRICS = {"groundedness", "route_channel"}
ARTIFACT_PATTERN = re.compile(r"^evaluation-results-(.+)-(core|full)$")
JOB_PATTERN = re.compile(r"^evaluation \((.+), (core|full)\)$")


class SafeRedirectHandler(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if urlparse(newurl).scheme != "https":
            raise ValueError("Refusing non-HTTPS artifact redirect")
        redirected = super().redirect_request(req, fp, code, msg, headers, newurl)
        if redirected and urlparse(req.full_url).hostname != urlparse(newurl).hostname:
            redirected.remove_header("Authorization")
        return redirected


def get_token() -> str:
    if token := os.environ.get("SYSTEM_ACCESSTOKEN"):
        return token
    return get_azure_cli_token(RESOURCE)


def get_azure_cli_token(resource: str) -> str:
    az = shutil.which("az")
    if not az:
        raise RuntimeError("Azure CLI is required; install it and sign in with az login.")
    result = subprocess.run(
        [az, "account", "get-access-token", "--resource", resource, "--query", "accessToken", "-o", "tsv"],
        capture_output=True, text=True, check=False,
    )
    if result.returncode or not result.stdout.strip():
        raise RuntimeError(f"Could not obtain a token for {resource}: {result.stderr.strip()}")
    return result.stdout.strip()


def download(url: str, token: str) -> bytes:
    parsed = urlparse(url)
    host = parsed.hostname or ""
    if parsed.scheme != "https" or not (
        host == "dev.azure.com" or host.endswith(".artifacts.visualstudio.com")
    ):
        raise ValueError(f"Untrusted Azure DevOps URL: {url}")
    request = Request(url, headers={"Authorization": f"Bearer {token}"})
    with build_opener(SafeRedirectHandler()).open(request, timeout=120) as response:
        return response.read()


def api_json(path: str, token: str) -> dict:
    return json.loads(download(f"{ORGANIZATION}/{PROJECT}/_apis/{path}", token))


def read_results(archive: bytes, scenario: str) -> list[dict] | None:
    with ZipFile(io.BytesIO(archive)) as zip_file:
        pattern = re.compile(rf"^{re.escape(scenario)}-result-.+\.json$")
        matches = [
            item for item in zip_file.infolist()
            if pattern.fullmatch(PurePosixPath(item.filename).name)
            and "_manifest" not in PurePosixPath(item.filename).parts
        ]
        if not matches:
            return None
        if len(matches) != 1:
            raise ValueError(f"Expected one result JSON for {scenario}, found {len(matches)}")
        results = json.loads(zip_file.read(matches[0]))
    if not isinstance(results, list) or not results or not isinstance(results[-1], dict):
        raise ValueError(f"Invalid result JSON for {scenario}")
    summary = results[-1]
    if summary.get("total_evals") != len(results) - 1:
        raise ValueError(f"Case count does not match the summary for {scenario}")
    return results


def case_results(results: list[dict]) -> list[tuple[str, str, list[str]]]:
    summary = results[-1]
    metrics = [key[:-10] for key in summary if key.endswith("_pass_rate")]
    if not metrics:
        raise ValueError("Result summary has no evaluators")
    cases = []
    for row in results[:-1]:
        if not isinstance(row, dict) or not isinstance(row.get("testcase"), str):
            raise ValueError("Result contains an invalid test case")
        failed, missing = [], []
        observed = 0
        for metric in metrics:
            value = row.get(f"{metric}_result")
            if value == "fail":
                failed.append(metric)
                observed += 1
            elif value == "pass":
                observed += 1
            elif value is None and metric in OPTIONAL_METRICS:
                continue
            else:
                missing.append(metric)
        status = "Fail" if failed else "Unknown" if missing or not observed else "Pass"
        details = failed + [f"{metric} (missing)" for metric in missing]
        cases.append((row["testcase"], status, details))
    return cases


def escape_cell(value: str) -> str:
    return value.replace("\\", "\\\\").replace("|", "\\|").replace("\r", " ").replace("\n", " ")


def render_report(build: dict, scenarios: dict[tuple[str, str], list[tuple[str, str, list[str]]] | None]) -> str:
    counts = Counter(status for cases in scenarios.values() if cases is not None for _, status, _ in cases)
    total = sum(counts.values())
    rate = f"{100 * counts['Pass'] / total:.1f}%" if total else "N/A"
    run_date = datetime.fromisoformat(build["finishTime"].replace("Z", "+00:00")).date()
    lines = [
        f"# Weekly Chatbot evaluation report - {run_date.strftime('%B')} {run_date.day}, {run_date.year}",
        "",
        f"- [Pipeline run]({ORGANIZATION}/{PROJECT}/_build/results?buildId={build['id']})",
        f"- Build status: {build.get('status', 'unknown')}",
        f"- Build result: {build.get('result', 'pending (run still in progress)' if build.get('status') == 'inProgress' else 'unknown')}",
        f"- Source branch: {escape_cell(build.get('sourceBranch', 'unknown'))}",
        f"- Finished: {build.get('finishTime', 'unknown')}",
        f"- Cases: {total}; passed: {counts['Pass']}; failed: {counts['Fail']}; unknown: {counts['Unknown']}",
        f"- Pass rate: **{rate}** (passed / all reported cases, including unknown)",
        "",
        "A case fails if any recorded evaluator fails. Missing required evaluator results are unknown; "
        "groundedness and route_channel may be omitted. Results are raw and do not apply suppressions. "
        "Missing scenario artifacts are not included in the pass rate.",
        "",
        "| Scenario | Scope | Passed | Failed | Unknown | Pass rate |",
        "| --- | --- | ---: | ---: | ---: | ---: |",
    ]
    for (scenario, scope), cases in sorted(scenarios.items()):
        if cases is None:
            lines.append(f"| {escape_cell(scenario)} | {scope} | N/A | N/A | N/A | N/A (results unavailable) |")
            continue
        scenario_counts = Counter(status for _, status, _ in cases)
        scenario_rate = f"{100 * scenario_counts['Pass'] / len(cases):.1f}%" if cases else "N/A"
        lines.append(
            f"| {escape_cell(scenario)} | {scope} | {scenario_counts['Pass']} | "
            f"{scenario_counts['Fail']} | {scenario_counts['Unknown']} | {scenario_rate} |"
        )
    for (scenario, scope), cases in sorted(scenarios.items()):
        if cases is None:
            continue
        lines.extend(["", f"## {escape_cell(scenario)} ({scope})", "", "| Case | Result | Failed or missing evaluators |", "| --- | --- | --- |"])
        for name, status, details in cases:
            lines.append(f"| {escape_cell(name)} | {status} | {escape_cell(', '.join(details)) or '-'} |")
    return "\n".join(lines) + "\n"


def generate_report(build_id: int, token: str, *, allow_in_progress: bool = False) -> str:
    build = api_json(f"build/builds/{build_id}?api-version=7.1", token)
    if build.get("definition", {}).get("id") != DEFINITION_ID:
        raise ValueError(f"Build {build_id} does not belong to pipeline {DEFINITION_ID}")
    if build.get("status") != "completed" and not (
        allow_in_progress and build.get("status") == "inProgress"
    ):
        raise ValueError(f"Build {build_id} has not completed")
    timeline = api_json(f"build/builds/{build_id}/timeline?api-version=7.1", token)
    scenarios: dict[tuple[str, str], list[tuple[str, str, list[str]]] | None] = {}
    for record in timeline.get("records", []):
        match = JOB_PATTERN.fullmatch(record.get("name", "")) if record.get("type") == "Job" else None
        if match:
            if allow_in_progress and record.get("state") != "completed":
                raise ValueError(f"Evaluation job {record['name']} has not completed")
            scenarios[(match.group(1), match.group(2))] = None
    artifacts = api_json(f"build/builds/{build_id}/artifacts?api-version=7.1", token)
    seen_artifacts = set()
    for artifact in artifacts.get("value", []):
        match = ARTIFACT_PATTERN.fullmatch(artifact.get("name", ""))
        if not match:
            continue
        key = (match.group(1), match.group(2))
        if key in seen_artifacts:
            raise ValueError(f"Duplicate result artifact for {key}")
        seen_artifacts.add(key)
        url = artifact.get("resource", {}).get("downloadUrl")
        if not url:
            raise ValueError(f"Artifact {artifact['name']} has no download URL")
        results = read_results(download(url, token), key[0])
        scenarios[key] = case_results(results) if results is not None else None
    if not scenarios:
        raise ValueError("No evaluation jobs or result artifacts found in this run")
    return render_report(build, scenarios)


def send_report_email(report: str, build_id: int, recipient: str, sender: str) -> None:
    sender_name, sender_address = parseaddr(sender)
    if "@" not in sender_address or any(char in sender for char in "\r\n"):
        raise ValueError("--email-from must identify a Microsoft 365 sender mailbox")
    run_url = f"{ORGANIZATION}/{PROJECT}/_build/results?buildId={build_id}"
    payload = {
        "message": {
            "from": {"emailAddress": {"name": sender_name, "address": sender_address}},
            "toRecipients": [{"emailAddress": {"address": recipient}}],
            "subject": f"Azure SDK QA Bot evaluation report",
            "body": {
                "contentType": "HTML",
                "content": (
                    f'<p><a href="{run_url}">View pipeline run</a></p>'
                    f'<pre style="white-space: pre-wrap">{escape(report)}</pre>'
                ),
            },
        },
    }
    token = get_azure_cli_token(GRAPH_RESOURCE)
    request = Request(
        f"{GRAPH_RESOURCE}v1.0/users/{quote(sender_address, safe='')}/sendMail",
        data=json.dumps(payload).encode("utf-8"),
        headers={
            "Authorization": f"Bearer {token}",
            "Content-Type": "application/json; charset=utf-8",
        },
        method="POST",
    )
    with build_opener(SafeRedirectHandler()).open(request, timeout=120) as response:
        if response.status != 202:
            raise RuntimeError(f"Microsoft Graph sendMail returned unexpected HTTP status {response.status}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-id", type=int, required=True, help="Azure DevOps build ID")
    parser.add_argument("--output", type=Path, required=True, help="Markdown report path")
    parser.add_argument(
        "--allow-in-progress", action="store_true",
        help="Allow a running pipeline after all evaluation jobs have completed",
    )
    parser.add_argument("--email-to", help="Email recipient; requires Microsoft Graph Mail.Send permission")
    parser.add_argument("--email-from", help="Microsoft 365 sender mailbox, optionally with a display name")
    args = parser.parse_args(argv)
    if bool(args.email_to) != bool(args.email_from):
        parser.error("--email-to and --email-from must be specified together")
    try:
        report = generate_report(args.build_id, get_token(), allow_in_progress=args.allow_in_progress)
        args.output.write_text(report, encoding="utf-8")
        print(f"Report written to {args.output}")
        if args.email_to:
            send_report_email(report, args.build_id, args.email_to, args.email_from)
            print(f"Microsoft Graph accepted the report from {args.email_from} for delivery to {args.email_to}")
    except (OSError, ValueError, KeyError, RuntimeError, URLError, BadZipFile) as exc:
        print(f"Could not create or email evaluation report: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
