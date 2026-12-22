# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.
"""Offline source-contract checks for the language-neutral ci/shared provisioning scripts."""

from pathlib import Path

SHARED = Path(__file__).resolve().parents[1] / "ci" / "shared"


def test_provisioning_uses_shared_variant_without_worker_iam_writes():
    shared = SHARED
    source = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    assert source.index("Get-SampleSharedIdentities -Plan $plan") < source.index("$state = @{")
    assert source.index("Set-Content -LiteralPath $StatePath") < source.index("@('deployment', 'sub', 'create')")
    assert "[Parameter(Mandatory)] [string] $StandardTemplatePath" not in source
    helper = (shared / "SampleCiHelpers.ps1").read_text(encoding="utf-8")
    assert "function Get-SampleStandardTemplate" in helper
    assert "SHA256]::HashData($bytes)" in helper
    assert "checksum mismatch" in helper
    assert "infra/main.bicep" in source
    root = (SHARED / "infra/main.bicep").read_text(encoding="utf-8")
    assert "'./standard-shared-identities.bicep'" in root
    for name in ("sample-resources.bicep", "standard-shared-identities.bicep"):
        assert "'Microsoft.Authorization/roleAssignments@" not in (SHARED / "infra" / name).read_text(encoding="utf-8")


def test_subscription_is_not_derived_from_the_service_connection_default():
    shared = SHARED
    source = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    assert "$subscription = [string] $account.id" not in source
    assert "Set-SampleSubscriptionContext -Plan $plan" in source
    assert "$subscription = Get-SampleSubscriptionId" in source
    plan = (shared / "New-ResourceDeploymentPlan.ps1").read_text(encoding="utf-8")
    assert "subscriptionId = $subscription" in plan
    cleanup = (shared / "Remove-SampleResources.ps1").read_text(encoding="utf-8")
    assert "$state['subscriptionId'] -ine $state.plan.subscriptionId" in cleanup
    assert "Set-SampleSubscriptionContext -Plan $state.plan" in cleanup


def test_tenant_is_resolved_from_the_identity_group_id_and_bound_to_plan_and_cleanup():
    shared = SHARED
    plan = (shared / "New-ResourceDeploymentPlan.ps1").read_text(encoding="utf-8")
    assert "Resolve-SampleResourceGroupScope -ResourceGroupId $IdentityResourceGroupId" in plan
    assert "$subscription = $scope.subscriptionId" in plan
    assert "$tenant = $scope.tenantId" in plan
    assert "tenantId = $tenant" in plan
    provisioning = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    assert "tenantId = $runnerIdentity.tenantId" in provisioning
    assert "$state.environment['AZURE_TENANT_ID'] = $runnerIdentity.tenantId" in provisioning
    cleanup = (shared / "Remove-SampleResources.ps1").read_text(encoding="utf-8")
    assert "$state['tenantId'] -ine $state.plan.tenantId" in cleanup


def test_batch_admission_retains_guards_without_querying_ado():
    shared = SHARED
    source = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    admission = source.split("if (-not $ConfirmProvisioning)", 1)[0]
    for guard in (
        "Set-SampleSubscriptionContext",
        "Get-SampleSharedIdentities",
        "Assert-SampleBatchCapacity",
    ):
        assert guard in admission
    assert "Assert-SampleCapacityLock" not in source
    helper = (shared / "SampleCiHelpers.ps1").read_text(encoding="utf-8")
    assert "function Assert-SampleCapacityLock" not in helper
    assert "pipelines/checks/configurations" not in helper


def test_embedding_deployment_is_checked_in_admission_and_before_worker_creation():
    helper = (SHARED / "SampleCiHelpers.ps1").read_text(encoding="utf-8")
    assert "function Assert-SampleEmbeddingQuota" in helper
    assert "'text-embedding-3-small' -Version '1'" in helper
    assert "-Sku 'GlobalStandard' -Capacity 10" in helper
    assert "-RequiredCapacity ($QueueCount * $model.capacity)" in helper
    assert "$embeddingModel = Assert-SampleEmbeddingQuota -Catalog $catalog -Usages $usages -QueueCount $Plans.Count" in helper
    provisioning = (SHARED / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    worker_check = provisioning.index("Assert-SampleEmbeddingQuota -Catalog $catalog -Usages $usages -QueueCount 1")
    resource_creation = provisioning.index("@('deployment', 'sub', 'create')")
    assert worker_check < resource_creation
    assert "Get-SampleStateDirectory -StatePath $StatePath" in provisioning


def test_provisioning_metadata_is_passed_directly_not_through_environment_variables():
    shared = SHARED
    parameters = (SHARED / "infra/sample-resources.bicepparam").read_text(encoding="utf-8")
    assert parameters.startswith("using none")
    assert parameters.count("readEnvironmentVariable(") == 2
    assert "param mcpPat = readEnvironmentVariable('MCP_GITHUB_PAT', '')" in parameters
    assert "param openApiKey = readEnvironmentVariable('PROJ_CONN_OPEN_API_KEY', '')" in parameters
    provisioning = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    assert "SAMPLE_CI_" not in provisioning + parameters
    assert "SetEnvironmentVariable" not in provisioning
    assert '"agentName=$($plan.agentName)"' in provisioning
    assert "'sampleModel=' + ($modelParameters | ConvertTo-Json -Compress)" in provisioning
    assert "Invoke-SampleAzure -Arguments $bundleArguments -Sensitive" in provisioning
    root = (SHARED / "infra/main.bicep").read_text(encoding="utf-8")
    assert "accountName: standard.outputs.accountName" in root
    assert "projectName: standard.outputs.projectName" in root


def test_function_infrastructure_is_always_provisioned_using_resolved_inputs():
    shared = SHARED
    provisioning = (shared / "Invoke-ResourceProvisioning.ps1").read_text(encoding="utf-8")
    template = (SHARED / "infra/sample-resources.bicep").read_text(encoding="utf-8")
    parameters = (SHARED / "infra/sample-resources.bicepparam").read_text(encoding="utf-8")
    assert "enableFunctionApp" not in provisioning + template + parameters
    root = (SHARED / "infra/main.bicep").read_text(encoding="utf-8")
    assert "'./function-app.bicep'" in root
    assert "storageAccountName: standard.outputs.storageAccountName" in root
    assert '"sharedFunctionIdentityResourceId=$($identities.function.resourceId)"' in provisioning
    assert "Test-SampleFunctionRequired" not in provisioning
    assert "$requiresFunction" not in provisioning
    assert "requiredEnvironment" not in provisioning
    helper = (shared / "SampleCiHelpers.ps1").read_text(encoding="utf-8")
    assert "Test-SampleFunctionRequired" not in helper
    assert "RequireFunctionAccess" not in helper
    assert "requiredEnvironment" not in helper
    assert provisioning.index("Publish-SampleFunctionApp -Plan $plan") < provisioning.index(
        "$state['status'] = 'Ready'"
    )


def test_shared_provisioning_has_no_language_planning_dependency():
    for name in (
        "New-ResourceDeploymentPlan.ps1",
        "Invoke-ResourceProvisioning.ps1",
        "SampleCiHelpers.ps1",
        "Remove-SampleResources.ps1",
    ):
        source = (SHARED / name).read_text(encoding="utf-8")
        for dependency in (
            "selectedTests",
            "requiredEnvironment",
            "node_id",
            "PackageRoot",
            "PythonSampleCiHelpers.ps1",
        ):
            assert dependency not in source


def test_validator_model_is_absent_from_provisioning_templates():
    parameters = (SHARED / "infra/sample-resources.bicepparam").read_text(encoding="utf-8").lower()
    assert "validationmodel" not in parameters
    assert "validation_model" not in parameters
    template = (SHARED / "infra/sample-resources.bicep").read_text(encoding="utf-8")
    assert "validationDeployment" not in template
    assert "validationModel" not in template
    assert "LLM_VALIDATION_PROJECT_ENDPOINT" not in template


def test_shared_scripts_never_read_library_subscription_or_tenant():
    for path in sorted(SHARED.rglob("*.ps1")):
        source = path.read_text(encoding="utf-8")
        for name in ("AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID", "AZURE_LOCATION"):
            assert f"$env:{name}" not in source, f"{path.name} reads {name} from the environment"
