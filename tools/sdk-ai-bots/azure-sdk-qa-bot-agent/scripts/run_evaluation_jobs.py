"""Discover QA Bot pipeline artifacts and send one failed case per Foundry call."""

import argparse
import asyncio
import io
import json
import logging
import re
from collections.abc import AsyncIterator, Awaitable, Callable, Iterator
from datetime import datetime, timedelta, timezone
from hashlib import sha256
from pathlib import PurePosixPath
from zipfile import BadZipFile, ZipFile

import httpx
from azure.core.credentials_async import AsyncTokenCredential
from azure.core.exceptions import AzureError, ResourceExistsError
from azure.storage.blob import ContentSettings
from azure.storage.blob.aio import ContainerClient
from openai import OpenAIError
from openai.types.responses.response_input_item_param import ResponseInputItemParam
from pydantic import BaseModel, ConfigDict, Field, TypeAdapter

from config.tenant_config import TenantID
from models.evaluation import AGENT_NAME, EvaluationCase, EvaluationResult

logger = logging.getLogger(__name__)
_ADO_SCOPE = "499b84ac-1321-427f-aa17-267ca6975798/.default"
_ARTIFACT = re.compile(r"evaluation-results-(?P<scenario>[a-z0-9]+)-(?:core|full)")
_FAILURES_FILE = re.compile(r".+-failed-cases-.+\.json")
_MAX_ZIP_BYTES = 64 * 1024 * 1024
_MAX_JSON_BYTES = 16 * 1024 * 1024


class Build(BaseModel):
    id: int
    status: str
    start_time: datetime | None = Field(default=None, alias="startTime")


class ArtifactResource(BaseModel):
    download_url: str = Field(alias="downloadUrl")


class Artifact(BaseModel):
    name: str
    resource: ArtifactResource


class FailedAnswer(BaseModel):
    model_config = ConfigDict(hide_input_in_errors=True)
    answer: str


class FailedRow(BaseModel):
    model_config = ConfigDict(extra="allow", hide_input_in_errors=True)
    testcase: str
    query: str
    expected: FailedAnswer
    actual: FailedAnswer
    expected_reference_doc: str | None = None
    tenant_id: TenantID | None = None
    failed_evaluators: list[str] | None = None

    def failed_metrics(self) -> list[str]:
        """Recover evaluator names from legacy rows without explicit metadata."""
        if self.failed_evaluators is not None:
            return self.failed_evaluators
        return sorted(
            key.removesuffix("_result")
            for key, value in (self.model_extra or {}).items()
            if key.endswith("_result") and value == "fail"
        )


def _read_failed_files(archive: bytes) -> Iterator[tuple[str, list[object]]]:
    """Read only failed-case JSON entries; never extract an artifact to disk."""
    with ZipFile(io.BytesIO(archive)) as bundle:
        for member in bundle.infolist():
            if member.is_dir() or not _FAILURES_FILE.fullmatch(PurePosixPath(member.filename).name):
                continue
            if member.file_size > _MAX_JSON_BYTES:
                raise ValueError("Failed-case JSON exceeds the artifact size limit")
            rows = json.loads(bundle.read(member).decode("utf-8-sig"))
            if not isinstance(rows, list):
                raise ValueError("Failed-case JSON must contain a list")
            yield member.filename, rows


class EvaluationPipelines:
    """Read completed runs and their evaluation artifacts from Azure DevOps."""

    def __init__(
        self, http: httpx.AsyncClient, credential: AsyncTokenCredential, org: str, project: str,
    ) -> None:
        if not re.fullmatch(r"[a-zA-Z0-9-]+", org) or not re.fullmatch(r"[\w .-]+", project):
            raise ValueError("Invalid Azure DevOps organization or project")
        if project in {".", ".."}:
            raise ValueError("Invalid Azure DevOps project")
        self._http = http
        self._credential = credential
        self._org = org.lower()
        self._base = f"https://dev.azure.com/{org}/{project}/_apis/build"

    async def _headers(self) -> dict[str, str]:
        token = await self._credential.get_token(_ADO_SCOPE)
        return {"Authorization": f"Bearer {token.token}"}

    async def _get(
        self, path: str, params: dict[str, str],
    ) -> httpx.Response:
        response = await self._http.get(
            self._base + path, params={"api-version": "7.1", **params},
            headers=await self._headers(), follow_redirects=False,
        )
        response.raise_for_status()
        return response

    async def builds(
        self, definitions: set[int], since: datetime, branch: str, build_id: int | None,
    ) -> AsyncIterator[Build]:
        if build_id is not None:
            data = (await self._get(f"/builds/{build_id}", {})).json()
            if data["definition"]["id"] not in definitions or data["status"] != "completed":
                raise ValueError("Requested build is not completed or is outside configured definitions")
            yield Build.model_validate(data)
            return
        params = {
            "definitions": ",".join(str(item) for item in sorted(definitions)),
            "statusFilter": "completed", "branchName": branch,
            "queryOrder": "finishTimeAscending", "minTime": since.isoformat(), "$top": "100",
        }
        while True:
            page = await self._get("/builds", params)
            for item in page.json()["value"]:
                yield Build.model_validate(item)
            continuation = page.headers.get("x-ms-continuationtoken")
            if not continuation:
                return
            if params.get("continuationToken") == continuation:
                raise ValueError("Azure DevOps repeated the build continuation token")
            params["continuationToken"] = continuation

    async def artifacts(self, build_id: int) -> AsyncIterator[tuple[str, Artifact]]:
        response = await self._get(f"/builds/{build_id}/artifacts", {})
        for item in response.json()["value"]:
            match = _ARTIFACT.fullmatch(item["name"])
            if match:
                yield match["scenario"], Artifact.model_validate(item)

    async def download(self, artifact: Artifact) -> bytes:
        url = httpx.URL(artifact.resource.download_url)
        ado_headers: dict[str, str] | None = None
        for _ in range(6):
            if not self._trusted_download(url):
                raise ValueError("Untrusted Azure DevOps artifact download URL")
            headers: dict[str, str] = {}
            if (
                url.host == f"{self._org}.visualstudio.com"
                or (url.host == "dev.azure.com" and url.path.lower().startswith(f"/{self._org}/"))
            ):
                if ado_headers is None:
                    ado_headers = await self._headers()
                headers = ado_headers
            async with self._http.stream(
                "GET", url, headers=headers, follow_redirects=False,
            ) as response:
                if response.has_redirect_location:
                    url = response.url.join(response.headers["location"])
                    continue
                response.raise_for_status()
                archive = bytearray()
                async for chunk in response.aiter_bytes(chunk_size=65536):
                    archive.extend(chunk)
                    if len(archive) > _MAX_ZIP_BYTES:
                        raise ValueError("Artifact ZIP exceeds the download size limit")
                return bytes(archive)
        raise ValueError("Too many Azure DevOps artifact download redirects")

    @staticmethod
    def _trusted_download(url: httpx.URL) -> bool:
        return (
            url.scheme == "https" and url.port is None and not url.userinfo
            and (
                url.host == "dev.azure.com"
                or url.host.endswith((".visualstudio.com", ".dev.azure.com", ".blob.core.windows.net"))
            )
        )


async def process_artifact(
    pipelines: EvaluationPipelines, build: Build, artifact: Artifact, fallback_tenant: TenantID | None,
    invoke: Callable[[EvaluationCase], Awaitable[EvaluationResult]],
    output: ContainerClient,
) -> int:
    """Process each exported row independently, retaining successes across retries."""
    if build.start_time is None or build.start_time.utcoffset() is None:
        raise ValueError("Artifact build has no timezone-aware start time")
    evaluation_date = build.start_time.astimezone(timezone.utc).date()
    failures = 0
    archive = await pipelines.download(artifact)
    for member, rows in _read_failed_files(archive):
        for index, row in enumerate(rows):
            digest = sha256(f"{member}\n{index}".encode()).hexdigest()
            path = f"{build.id}/{artifact.name}/{digest}.json"
            blob = output.get_blob_client(path)
            try:
                if await blob.exists():
                    continue
                entry = FailedRow.model_validate(row)
                tenant = entry.tenant_id or fallback_tenant
                if tenant is None:
                    failures += 1
                    logger.error("Build %d artifact %s row %d has no tenant; configure EVALUATION_PIPELINE_TENANTS",
                                 build.id, artifact.name, index)
                    continue
                case = EvaluationCase(
                    testcase=entry.testcase, question=entry.query, tenant_id=tenant,
                    expected=entry.expected.answer, actual=entry.actual.answer,
                    expected_reference_doc=entry.expected_reference_doc,
                    failed_evaluators=entry.failed_metrics(),
                    evaluation_date=evaluation_date,
                )
                result = await invoke(case)
                record = {
                    "build_id": build.id, "artifact": artifact.name, "file": member,
                    "row": index, "tenant_id": tenant.value, **result.model_dump(mode="json"),
                }
                await blob.upload_blob(
                    json.dumps(record), overwrite=False,
                    content_settings=ContentSettings(content_type="application/json"),
                )
            except ResourceExistsError:
                logger.info("Evaluation report already created: %s", path)
            except (AzureError, OpenAIError, RuntimeError, ValueError, TimeoutError) as exc:
                failures += 1
                logger.error("Build %d artifact %s row %d failed (%s)",
                             build.id, artifact.name, index, type(exc).__name__)
    return failures


async def run(build_id: int | None) -> None:
    from config import app_config
    from models.feedback import FoundryAgentReference
    from utils.azure_ai_foundry import get_openai_client, get_project_client
    from utils.azure_ai_foundry_agent import EmptyAgentResponseError, HostedAgentClient
    from utils.azure_credential import get_credential

    await app_config.init()
    cfg = app_config.get
    definitions = {int(value) for value in cfg("EVALUATION_PIPELINE_DEFINITION_IDS", "").split(",") if value.strip()}
    if not definitions or min(definitions) <= 0:
        raise ValueError("Set EVALUATION_PIPELINE_DEFINITION_IDS to positive pipeline definition IDs")
    lookback = int(cfg("EVALUATION_PIPELINE_LOOKBACK_DAYS", "7"))
    if lookback <= 0:
        raise ValueError("EVALUATION_PIPELINE_LOOKBACK_DAYS must be positive")
    since = datetime.now(timezone.utc) - timedelta(days=lookback)
    fallback = TypeAdapter(dict[str, TenantID]).validate_json(
        cfg("EVALUATION_PIPELINE_TENANTS", "{}")
    )

    storage_url = cfg("EVALUATION_REPORT_STORAGE_URL")
    if not storage_url:
        raise ValueError("EVALUATION_REPORT_STORAGE_URL is required")
    credential = get_credential()
    project = get_project_client()
    agent_version = cfg("EVALUATION_AGENT_VERSION")
    if not agent_version:
        details = await project.agents.get(AGENT_NAME)
        latest = details.versions.latest if details else None
        if latest is None:
            raise RuntimeError(f"No deployed version found for {AGENT_NAME}")
        agent_version = latest.version
    reference = FoundryAgentReference(name=AGENT_NAME, version=agent_version)
    hosted = HostedAgentClient(
        get_openai_client(AGENT_NAME).with_options(max_retries=0, timeout=240),
        max_retries=1, session_ready_max_attempts=3, stream_timeout=240,
    )

    async def invoke(case: EvaluationCase) -> EvaluationResult:
        messages: list[ResponseInputItemParam] = [{
            "type": "message", "role": "user",
            "content": [{"type": "input_text", "text": case.model_dump_json()}],
        }]
        try:
            _, response = await hosted.invoke(messages, reference.to_extra_body())
        except EmptyAgentResponseError as exc:
            raise RuntimeError("The evaluation agent returned no output") from exc
        if response.status != "completed" or not response.output_text:
            raise RuntimeError(f"Evaluation agent did not complete (status={response.status})")
        result = EvaluationResult.model_validate_json(response.output_text)
        if (
            result.testcase != case.testcase or result.evaluation_date != case.evaluation_date
            or result.failed_evaluators != case.failed_evaluators
        ):
            raise ValueError("Evaluation agent returned a result for a different case")
        return result

    failures = 0
    async with (
        httpx.AsyncClient(timeout=60) as http,
        ContainerClient(
            account_url=storage_url,
            container_name=cfg("EVALUATION_REPORT_CONTAINER", "chatbot-evaluation-reports"),
            credential=credential,
        ) as output,
    ):
        pipelines = EvaluationPipelines(
            http, credential, cfg("EVALUATION_PIPELINE_ORG", "azure-sdk"),
            cfg("EVALUATION_PIPELINE_PROJECT", "internal"),
        )
        async for build in pipelines.builds(
            definitions, since, cfg("EVALUATION_PIPELINE_BRANCH", "refs/heads/main"), build_id,
        ):
            found = False
            async for scenario, artifact in pipelines.artifacts(build.id):
                found = True
                try:
                    failures += await process_artifact(
                        pipelines, build, artifact, fallback.get(scenario), invoke, output,
                    )
                except (httpx.HTTPError, BadZipFile, UnicodeError, ValueError) as exc:
                    failures += 1
                    logger.error("Build %d artifact %s could not be processed (%s)",
                                 build.id, artifact.name, type(exc).__name__)
            if not found:
                logger.warning("Build %d has no published evaluation artifacts", build.id)
                if build_id is not None:
                    failures += 1
    if failures:
        raise RuntimeError(f"Evaluation job had {failures} failed case(s) or artifact(s)")
    logger.info("Evaluation job completed")


async def main() -> None:
    from utils.azure_ai_foundry import close_clients
    from utils.azure_credential import close_credential

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-id", type=int, help="Process one completed build from a configured pipeline")
    args = parser.parse_args()
    try:
        await run(args.build_id)
    finally:
        await close_clients()
        await close_credential()


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO)
    logging.getLogger("httpx").setLevel(logging.WARNING)
    logging.getLogger("azure.core.pipeline.policies.http_logging_policy").setLevel(logging.WARNING)
    asyncio.run(main())
