"""Verify hosted-agent deployment contracts without contacting Azure."""

from pathlib import Path
from unittest.mock import Mock

from azure.ai.projects.models import (
    ContainerConfiguration,
    HostedAgentDefinition,
    ProtocolVersionRecord,
    RaiConfig,
)

from scripts import deploy_hosted_agent

_AGENTS = Path(__file__).parents[1] / "agents"


def test_super_agent_uses_standard_activity_contract() -> None:
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chatbot_super_agent" / "agent.yaml"
    )
    definition = HostedAgentDefinition(
        cpu="1",
        memory="2Gi",
        container_configuration=ContainerConfiguration(image="image"),
        protocol_versions=[
            ProtocolVersionRecord(
                protocol=config["protocol"],
                version=config["protocolVersion"],
            )
        ],
        environment_variables={},
        rai_config=RaiConfig(rai_policy_name="policy"),
    )
    project = Mock()
    deploy_hosted_agent._create_agent_version(
        project,
        config["name"],
        config,
        definition,
        {"branchname": "feature"},
    )

    assert config["name"] == "chatbot-super-agent-activity-poc"
    assert definition.protocol_versions is not None
    protocol = definition.protocol_versions[0]
    assert protocol.protocol == "activity"
    assert protocol.version == "2.0.0"
    project.agents.create_version.assert_called_once()
    assert project.agents.create_version.call_args is not None
    request = project.agents.create_version.call_args.kwargs
    assert request["definition"] is definition
    assert "body" not in request


def test_digital_worker_config_uses_preview_contract() -> None:
    definition = HostedAgentDefinition(
        cpu="1",
        memory="2Gi",
        container_configuration=ContainerConfiguration(image="image"),
        protocol_versions=[
            ProtocolVersionRecord(protocol="activity", version="2.0.0")
        ],
        environment_variables={},
        rai_config=RaiConfig(rai_policy_name="policy"),
    )
    project = Mock()
    deploy_hosted_agent._create_agent_version(
        project,
        "digital-worker",
        {"digitalWorkerType": "m365"},
        definition,
        {},
    )

    assert project.agents.create_version.call_args is not None
    request = project.agents.create_version.call_args.kwargs
    assert request["body"]["digital_worker_type"] == "m365"
    pipeline_request = Mock()
    pipeline_request.http_request.headers = {
        "Foundry-Features": "HostedAgents=V1Preview"
    }
    request["raw_request_hook"](pipeline_request)
    features = set(
        pipeline_request.http_request.headers["Foundry-Features"].split(",")
    )
    assert features == {"HostedAgents=V1Preview", "DigitalWorker=V1Preview"}


def test_existing_agents_keep_responses_contract() -> None:
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chat_agent" / "agent.yaml"
    )
    definition = HostedAgentDefinition(
        cpu="1",
        memory="2Gi",
        container_configuration=ContainerConfiguration(image="image"),
        protocol_versions=[
            ProtocolVersionRecord(protocol="responses", version="1.0.0")
        ],
        environment_variables={},
        rai_config=RaiConfig(rai_policy_name="policy"),
    )
    project = Mock()
    deploy_hosted_agent._create_agent_version(
        project,
        "azure-sdk-chat-agent",
        config,
        definition,
        {},
    )

    assert config == {"name": "azure-sdk-chat-agent"}
    assert project.agents.create_version.call_args is not None
    request = project.agents.create_version.call_args.kwargs
    assert request["definition"] is definition
    assert "body" not in request
