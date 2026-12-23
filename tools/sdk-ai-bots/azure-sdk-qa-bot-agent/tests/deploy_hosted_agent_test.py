"""Verify hosted-agent deployment contracts without contacting Azure."""

from pathlib import Path
from unittest.mock import Mock

import pytest
from azure.ai.projects.models import RaiConfig

from scripts import deploy_hosted_agent

_AGENTS = Path(__file__).parents[1] / "agents"


def test_super_agent_uses_activity_digital_worker_contract(monkeypatch: pytest.MonkeyPatch) -> None:
    settings = {
        "AI_FOUNDRY_AGENT_COMPLETION_MODEL": "gpt-5.4",
        "TEAMS_TENANT_ID": "tenant",
        "CHATBOT_SUPER_AGENT_PILOT_USER_IDS": "user",
    }
    monkeypatch.setattr(deploy_hosted_agent, "cfg", settings.get)
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chatbot_super_agent" / "agent.yaml"
    )

    environment = deploy_hosted_agent._build_runtime_environment(
        config,
        "https://config.example",
        "https://candidate.example",
        "2",
    )
    definition = deploy_hosted_agent._build_agent_definition(
        config,
        "registry.example/chatbot-super-agent:2",
        environment,
        RaiConfig(rai_policy_name="policy"),
    )
    project = Mock()
    deploy_hosted_agent._create_agent_version(
        project,
        "chatbot-super-agent",
        config,
        definition,
        {"branchname": "feature"},
    )

    assert environment == {
        "AZURE_APPCONFIG_ENDPOINT": "https://config.example",
        "ENABLE_INSTRUMENTATION": "true",
        "APP_VERSION": "2",
        "AZURE_AI_MODEL_DEPLOYMENT_NAME": "gpt-5.4",
        "TEAMS_TENANT_ID": "tenant",
        "TEAMS_PILOT_USER_IDS": "user",
        "OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT": "false",
    }
    assert definition.protocol_versions is not None
    protocol = definition.protocol_versions[0]
    assert protocol.protocol == "activity"
    assert protocol.version == "2.0.0"
    project.agents.create_version.assert_called_once()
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


def test_super_agent_requires_pilot_allowlist(monkeypatch: pytest.MonkeyPatch) -> None:
    settings = {
        "AI_FOUNDRY_AGENT_COMPLETION_MODEL": "gpt-5.4",
        "TEAMS_TENANT_ID": "tenant",
    }
    monkeypatch.setattr(deploy_hosted_agent, "cfg", settings.get)
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chatbot_super_agent" / "agent.yaml"
    )

    with pytest.raises(
        RuntimeError,
        match="CHATBOT_SUPER_AGENT_PILOT_USER_IDS is required",
    ):
        deploy_hosted_agent._build_runtime_environment(
            config,
            "https://config.example",
            None,
            "1",
        )


def test_existing_agents_keep_responses_contract() -> None:
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chat_agent" / "agent.yaml"
    )
    environment = deploy_hosted_agent._build_runtime_environment(
        config,
        "https://config.example",
        "https://candidate.example",
        "3",
    )
    definition = deploy_hosted_agent._build_agent_definition(
        config,
        "registry.example/azure-sdk-chat-agent:3",
        environment,
        RaiConfig(rai_policy_name="policy"),
    )
    project = Mock()
    deploy_hosted_agent._create_agent_version(
        project,
        "azure-sdk-chat-agent",
        config,
        definition,
        {},
    )

    assert environment["AZURE_APPCONFIG_ENDPOINT"] == "https://config.example"
    assert environment["CANDIDATE_APPCONFIG_ENDPOINT"] == "https://candidate.example"
    assert definition.protocol_versions is not None
    protocol = definition.protocol_versions[0]
    assert protocol.protocol == "responses"
    assert protocol.version == "1.0.0"
    assert project.agents.create_version.call_args is not None
    request = project.agents.create_version.call_args.kwargs
    assert request["definition"] is definition
    assert "body" not in request


def test_evolution_agent_declares_prod_and_candidate_requirements() -> None:
    config = deploy_hosted_agent._load_agent_config(
        _AGENTS / "chatbot_evolution_agent" / "agent.yaml"
    )

    assert config["environments"] == ["prod"]
    assert config["requireCandidateAppConfigEndpoint"] is True
    with pytest.raises(RuntimeError, match="CANDIDATE_APPCONFIG_ENDPOINT is required"):
        deploy_hosted_agent._build_runtime_environment(
            config,
            "https://config.example",
            None,
            "4",
        )
