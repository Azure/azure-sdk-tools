"""Deploy a hosted agent version to Azure AI Foundry.

Builds the container image, pushes to ACR, and deploys as a hosted agent.
All config (project endpoint, ACR login server, etc.) is loaded from
Azure App Configuration. The App Configuration endpoint comes from the
.env file or can be passed as a CLI argument.

Usage:
    python scripts/deploy_hosted_agent.py chat_agent
    python scripts/deploy_hosted_agent.py chat_agent --tag v1.2.3
    python scripts/deploy_hosted_agent.py chat_agent --appconfig-endpoint https://...
"""

import argparse
import asyncio
import os
import re
import subprocess
import sys
import time
from pathlib import Path

os.environ.setdefault("AZURE_CORE_WELCOME_MESSAGE", "false")

import yaml
from dotenv import load_dotenv

_PROJECT_DIR = Path(__file__).resolve().parent.parent

load_dotenv(_PROJECT_DIR / ".env", override=False)

if str(_PROJECT_DIR) not in sys.path:
    sys.path.insert(0, str(_PROJECT_DIR))

from azure.ai.projects import AIProjectClient
from azure.ai.projects.models import (
    AgentProtocol,
    AgentVersionDetails,
    ContainerConfiguration,
    HostedAgentDefinition,
    ProtocolVersionRecord,
    RaiConfig,
)
from azure.core.exceptions import ResourceNotFoundError
from azure.core.pipeline import PipelineRequest
from azure.identity import AzureCliCredential

import config.app_config as app_config
from config.app_config import get as cfg
from utils.azure_credential import close_credential


def _run(cmd: list[str], **kwargs) -> None:
    print(f"  $ {' '.join(cmd)}")
    subprocess.run(cmd, check=True, **kwargs)


def _run_quiet(cmd: list[str], **kwargs) -> subprocess.CompletedProcess:
    """Run a command and return the result without raising on failure."""
    return subprocess.run(cmd, capture_output=True, text=True, **kwargs)


def _git_short_sha() -> str:
    try:
        r = subprocess.run(
            ["git", "rev-parse", "--short", "HEAD"],
            capture_output=True,
            text=True,
            check=True,
        )
        return r.stdout.strip()
    except (subprocess.CalledProcessError, FileNotFoundError):
        return "latest"


def _wait_for_version_active(
    project: "AIProjectClient",
    agent_name: str,
    agent_version: str,
    timeout: int = 600,
    poll_interval: int = 15,
) -> bool:
    """Poll until the hosted agent version reaches 'active' status.

    Uses the SDK (``project.agents.get_version``) instead of raw ``az rest`` so that
    authentication, api-version, and response parsing are handled
    automatically.

    In the refreshed preview, compute lifecycle is automatic — the platform
    provisions compute when a request arrives and deprovisions it after
    inactivity.  Versions go through: creating → active (or failed).
    """
    print(
        f"Waiting for agent {agent_name} version {agent_version} to become active (timeout {timeout}s)..."
    )
    deadline = time.time() + timeout
    while time.time() < deadline:
        info = project.agents.get_version(agent_name=agent_name, agent_version=agent_version)
        status = ""
        for attr in ("provisioning_state", "provisioningState", "status"):
            val = getattr(info, attr, None)
            if val:
                status = str(val).lower().rsplit(".", 1)[-1]
                break
        if status in ("active", "succeeded"):
            print(f"  Version status is '{status}'.")
            return True
        if status in ("failed", "error", "deleting", "deleted", "canceled", "cancelled"):
            print(f"  Version entered terminal state: '{status}'.")
            return False
        print(f"  Status: {status or 'unknown'} — retrying in {poll_interval}s...")

        time.sleep(poll_interval)

    print(f"  Timed out after {timeout}s.")
    return False


def _required_config(key: str) -> str:
    value = cfg(key, "")
    if not value:
        raise RuntimeError(f"{key} is required.")
    return value


def _load_agent_config(path: Path) -> dict:
    raw = yaml.safe_load(path.read_text(encoding="utf-8"))
    if not isinstance(raw, dict):
        raise ValueError(f"{path} must contain a YAML mapping.")

    name = raw.get("name")
    if not isinstance(name, str) or not name:
        raise ValueError(f"{path} must define a nonempty name.")
    return raw


def _build_runtime_environment(
    config: dict,
    appconfig_endpoint: str,
    candidate_appconfig_endpoint: str | None,
    app_version: str,
) -> dict[str, str]:
    environment = config.get("environmentVariables", {})
    appconfig_environment = config.get("appConfigEnvironment", {})
    if not isinstance(environment, dict) or not isinstance(appconfig_environment, dict):
        raise ValueError("Agent environment values must be mappings.")

    env_vars = {
        "AZURE_APPCONFIG_ENDPOINT": appconfig_endpoint,
        "ENABLE_INSTRUMENTATION": "true",
        "APP_VERSION": app_version,
        **environment,
    }
    if config.get("requireCandidateAppConfigEndpoint") and not candidate_appconfig_endpoint:
        raise RuntimeError("CANDIDATE_APPCONFIG_ENDPOINT is required.")
    if config.get("includeCandidateAppConfigEndpoint", True) and candidate_appconfig_endpoint:
        env_vars["CANDIDATE_APPCONFIG_ENDPOINT"] = candidate_appconfig_endpoint
    for environment_name, config_key in appconfig_environment.items():
        if not isinstance(environment_name, str) or not isinstance(config_key, str):
            raise ValueError("appConfigEnvironment must map strings to strings.")
        env_vars[environment_name] = _required_config(config_key)
    return env_vars


def _build_agent_definition(
    config: dict,
    image: str,
    env_vars: dict[str, str],
    rai_config: RaiConfig,
) -> HostedAgentDefinition:
    return HostedAgentDefinition(
        cpu="1",
        memory="2Gi",
        container_configuration=ContainerConfiguration(image=image),
        protocol_versions=[
            ProtocolVersionRecord(
                protocol=config.get("protocol", AgentProtocol.RESPONSES),
                version=config.get("protocolVersion", "1.0.0"),
            )
        ],
        environment_variables=env_vars,
        rai_config=rai_config,
    )


def _enable_digital_worker_preview(request: PipelineRequest) -> None:
    header_name = "Foundry-Features"
    feature = "DigitalWorker=V1Preview"
    existing = request.http_request.headers.get(header_name, "")
    features = {value.strip() for value in existing.split(",") if value.strip()}
    features.add(feature)
    request.http_request.headers[header_name] = ",".join(sorted(features))


def _create_agent_version(
    project: "AIProjectClient",
    agent_name: str,
    config: dict,
    definition: HostedAgentDefinition,
    metadata: dict[str, str],
) -> AgentVersionDetails:
    digital_worker_type = config.get("digitalWorkerType")
    if digital_worker_type:
        if not isinstance(digital_worker_type, str):
            raise ValueError("digitalWorkerType must be a string.")
        # Foundry keeps this classification immutable across agent versions.
        return project.agents.create_version(
            agent_name=agent_name,
            body={
                "definition": definition,
                "metadata": metadata,
                "digital_worker_type": digital_worker_type,
            },
            raw_request_hook=_enable_digital_worker_preview,
        )
    return project.agents.create_version(
        agent_name=agent_name,
        definition=definition,
        metadata=metadata,
    )


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Build, push, and deploy a hosted agent."
    )
    parser.add_argument(
        "agent_name", help="Agent directory name under agents/, e.g. chat_agent"
    )
    parser.add_argument(
        "--tag", default=None, help="Image tag (default: git short SHA)"
    )
    parser.add_argument(
        "--appconfig-endpoint",
        default=os.environ.get("AZURE_APPCONFIG_ENDPOINT"),
        help="Override App Configuration endpoint",
    )
    args = parser.parse_args()

    branch = None
    if os.environ.get("ENABLE_AI_FOUNDRY_AGENT_ROUTING") == "true":
        branch = os.environ["BUILD_SOURCEBRANCH"].removeprefix("refs/heads/")

    asyncio.run(app_config.init())

    # Consume Azure CLI welcome banner before real commands.
    _run_quiet(["az", "version"])

    # Show current subscription context
    sub_result = _run_quiet(["az", "account", "show", "--query", "id", "-o", "tsv"])
    sub_id = ""
    if sub_result.returncode == 0:
        uuid_match = re.search(
            r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            sub_result.stdout,
            re.IGNORECASE,
        )
        if uuid_match:
            sub_id = uuid_match.group(0)
    if sub_id:
        print(f"Current subscription: {sub_id}")
    else:
        print(
            "WARNING: Could not determine current subscription. Ensure you are logged in: az login"
        )

    registry = cfg("ACR_LOGIN_SERVER")
    project_endpoint = cfg("AI_FOUNDRY_PROJECT_ENDPOINT")
    appconfig_endpoint = args.appconfig_endpoint
    candidate_appconfig_endpoint = os.environ.get("CANDIDATE_APPCONFIG_ENDPOINT")

    if not registry:
        sys.exit("ERROR: ACR_LOGIN_SERVER not found in App Configuration")
    if not project_endpoint:
        sys.exit("ERROR: AI_FOUNDRY_PROJECT_ENDPOINT not found in App Configuration")
    if not appconfig_endpoint:
        sys.exit(
            "ERROR: AZURE_APPCONFIG_ENDPOINT not set in .env or --appconfig-endpoint"
        )
    print(f"Deployment config:")
    print(f"  Registry: {registry}")

    agent_metadata = _PROJECT_DIR / "agents" / args.agent_name / "agent.yaml"
    if not agent_metadata.exists():
        sys.exit(f"ERROR: {agent_metadata} not found")
    agent_config = _load_agent_config(agent_metadata)
    deployment_environment = os.environ.get("DEPLOYMENT_ENVIRONMENT")
    allowed_environments = agent_config.get("environments", [])
    if allowed_environments and deployment_environment not in allowed_environments:
        allowed = ", ".join(allowed_environments)
        sys.exit(
            f"ERROR: {agent_config['name']} can only deploy to: {allowed}. "
            "Set DEPLOYMENT_ENVIRONMENT to the selected pipeline environment."
        )
    image_name = agent_config["name"]

    tag = args.tag or _git_short_sha()
    image = f"{registry}/{image_name}:{tag}"
    dockerfile = _PROJECT_DIR / "agents" / args.agent_name / "Dockerfile"

    acr_name = registry.split(".")[0]

    # Check if the image tag already exists in ACR
    tag_check = _run_quiet(
        [
            "az",
            "acr",
            "repository",
            "show-tags",
            "--name",
            acr_name,
            "--repository",
            image_name,
            "--output",
            "tsv",
        ],
    )
    existing_tags = (
        tag_check.stdout.strip().splitlines() if tag_check.returncode == 0 else []
    )
    if tag in existing_tags:
        print(f"Image {image} already exists in ACR — skipping build.")
    else:
        print(f"Building: {image}")
        _run(
            [
                "az",
                "acr",
                "build",
                "--registry",
                acr_name,
                "--image",
                f"{image_name}:{tag}",
                "--file",
                str(dockerfile),
                str(_PROJECT_DIR),
            ],
        )
        print(f"Image pushed: {image}")

    # ── Deploy ──
    print(f"Deploying: {image_name}")
    credential = AzureCliCredential()
    project = AIProjectClient(
        endpoint=project_endpoint,
        credential=credential,
        allow_preview=True,
    )
    try:
        # Predict the next version number so the container can include it
        # in telemetry (gen_ai.agent.id = "name:version").

        try:
            existing = project.agents.get(image_name)
            latest_version = int(existing.versions.latest.version)
        except ResourceNotFoundError:
            latest_version = 0
        next_version = str(latest_version + 1)

        env_vars = _build_runtime_environment(
            agent_config,
            appconfig_endpoint,
            candidate_appconfig_endpoint,
            next_version,
        )

        # Ensure Content-safety guardrail.
        rai_policy_id = os.environ.get("AI_FOUNDRY_RAI_POLICY_ID", "")
        if not rai_policy_id:
            raise RuntimeError(
                "Cannot apply guardrail because AI_FOUNDRY_RAI_POLICY_ID is not set."
            )
        rai_config = RaiConfig(rai_policy_name=rai_policy_id)
        print(f"  Guardrail: {rai_policy_id}")

        metadata = {"enableVnextExperience": "true"}
        if branch is not None:
            metadata["branchname"] = branch

        definition = _build_agent_definition(
            agent_config,
            image,
            env_vars,
            rai_config,
        )
        agent = _create_agent_version(
            project,
            image_name,
            agent_config,
            definition,
            metadata,
        )
        print(f"Created — agent: {agent.name}, version: {agent.version}")
        if str(agent.version) != next_version:
            print(
                f"  WARNING: Predicted version {next_version} but got {agent.version}. "
                "Traces will use the predicted version in gen_ai.agent.id."
            )

        # ── Wait for version to become active ──
        # In the refreshed preview, compute lifecycle is automatic — no manual
        # start/stop needed. The platform provisions compute on first request
        # and deprovisions after 15 min of inactivity.
        agent_version = str(agent.version)
        if _wait_for_version_active(project, agent.name, agent_version):
            print(f"Done — agent {agent.name} v{agent_version} is active.")
        else:
            raise RuntimeError(
                f"Agent {agent.name} v{agent_version} did not reach active status. "
                "Check the Azure portal or run: az rest --method GET "
                f'--url "{project_endpoint}/agents/{agent.name}/versions/{agent_version}" '
                '--resource "https://ai.azure.com"'
            )
    finally:
        project.close()
        credential.close()


if __name__ == "__main__":
    try:
        main()
    finally:
        asyncio.run(close_credential())
