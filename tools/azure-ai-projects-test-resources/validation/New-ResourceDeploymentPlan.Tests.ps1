# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.
#Requires -Version 7.2

. (Join-Path $PSScriptRoot 'TestResourceGroupScope.ps1')

Describe 'Offline deployment-plan defaults' {
    BeforeEach {
        $script:originalSubscription = $env:AZURE_SUBSCRIPTION_ID
        $script:originalTenant = $env:AZURE_TENANT_ID
        $script:originalQueue = $env:SAMPLE_QUEUE_NAME
        # Ambient Library values must never select the target.
        $env:AZURE_SUBSCRIPTION_ID = '99999999-9999-9999-9999-999999999999'
        $env:AZURE_TENANT_ID = '88888888-8888-8888-8888-888888888888'
        $env:SAMPLE_QUEUE_NAME = 'q1'
        $global:TestScopeAzureCalls = [Collections.Generic.List[string]]::new()
        $script:planDirectory = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $script:planArguments = @{
            OutputDirectory = $script:planDirectory
            QueueName = 'q1'
            DefinitionId = $(if ($env:SYSTEM_DEFINITIONID) { $env:SYSTEM_DEFINITIONID } else { '8392' })
            BuildId = $(if ($env:BUILD_BUILDID) { $env:BUILD_BUILDID } else { '12345' })
            JobAttempt = '1'
            IdentityResourceGroupId = (Get-TestIdentityResourceGroupId)
        }
        $script:planScript = Join-Path $PSScriptRoot '../ci/shared/New-ResourceDeploymentPlan.ps1'
    }
    AfterEach {
        $env:AZURE_SUBSCRIPTION_ID = $script:originalSubscription
        $env:AZURE_TENANT_ID = $script:originalTenant
        $env:SAMPLE_QUEUE_NAME = $script:originalQueue
    }

    It 'defaults to the proven West US 3 GPT-5.2 version with only read-only scope lookups' {
        & {
            function az {
                $global:TestScopeAzureCalls.Add(($args -join ' '))
                $json = Get-TestScopeAzureJson -Arguments $args
                if ($null -eq $json) { throw 'Planning must only make read-only scope lookups.' }
                $json
            }
            & $script:planScript @script:planArguments
        }
        $plan = Get-Content -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $plan.location | Should BeExactly ''
        $plan.identityResolution | Should BeExactly 'Pending'
        $plan.sharedIdentities.Count | Should Be 0
        $plan.identityResourceGroup | Should BeExactly 'rg-azsdk-identities-westus3-102826_164519'
        $plan.ContainsKey('identityNamePattern') | Should Be $false
        $plan.ContainsKey('projectIdentityName') | Should Be $false
        $plan.sampleModel.name | Should Be 'gpt-5.2'
        $plan.sampleModel.version | Should Be '2025-12-11'
        $plan.sampleModel.sku | Should Be 'GlobalStandard'
        $plan.sampleModel.capacity | Should Be 10
        $plan.subscriptionId | Should BeExactly '11111111-1111-1111-1111-111111111111'
        $plan.tenantId | Should BeExactly '22222222-2222-2222-2222-222222222222'
        @($global:TestScopeAzureCalls | Where-Object { $_ -match '^(account show|rest |group show)' }).Count | Should Be 3
    }

    It 'retains auto as an explicit model-version override' {
        & {
            function az { Get-TestScopeAzureJson -Arguments $args }
            & $script:planScript @script:planArguments -ModelVersion auto
        }
        $plan = Get-Content -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $plan.sampleModel.version | Should Be 'auto'
    }

    It 'includes all Function bindings without SDK test metadata or Azure access' {
        & {
            function az {
                $global:TestScopeAzureCalls.Add(($args -join ' '))
                $json = Get-TestScopeAzureJson -Arguments $args
                if ($null -eq $json) { throw 'Planning must only make read-only scope lookups.' }
                $json
            }
            & $script:planScript @script:planArguments
        }
        $plan = Get-Content -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $functionBindings = @('FUNCTION_APP_NAME', 'FUNCTION_APP_URL', 'STORAGE_INPUT_QUEUE_NAME',
            'STORAGE_OUTPUT_QUEUE_NAME', 'STORAGE_QUEUE_SERVICE_ENDPOINT')
        foreach ($name in $functionBindings) {
            $plan.environmentBindings -contains $name | Should Be $true
        }
        $plan.ContainsKey('selectedTests') | Should Be $false
        $plan.ContainsKey('requiredEnvironment') | Should Be $false
    }

    It 'derives the saved bindings from the Bicep output and excludes the validation endpoint' {
        & {
            function az { Get-TestScopeAzureJson -Arguments $args }
            & $script:planScript @script:planArguments
        }
        $plan = Get-Content -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') -Raw | ConvertFrom-Json -AsHashtable
        foreach ($name in @('FOUNDRY_PROJECT_ENDPOINT', 'FOUNDRY_MODEL_NAME', 'FOUNDRY_AGENT_NAME', 'MCP_PROJECT_CONNECTION_ID',
                'AZURE_SUBSCRIPTION_ID', 'AZURE_TENANT_ID', 'AZURE_RESOURCE_GROUP')) {
            @($plan.environmentBindings) -contains $name | Should Be $true
        }
        @($plan.environmentBindings) -contains 'LLM_VALIDATION_PROJECT_ENDPOINT' | Should Be $false
    }

    It 'deploys and publishes the Function App outside sample-selection conditions' {
        $tokens = $null
        $parseErrors = $null
        $path = (Resolve-Path (Join-Path $PSScriptRoot '../ci/shared/Invoke-ResourceProvisioning.ps1')).Path
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref] $tokens, [ref] $parseErrors)
        $parseErrors.Count | Should Be 0
        $commands = @($ast.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and (
                $node.GetCommandName() -eq 'Publish-SampleFunctionApp' -or
                ($node.GetCommandName() -eq 'Invoke-SampleAzure' -and
                    $node.Extent.Text.Contains('-Arguments $bundleArguments'))
            )
        }, $true))
        $commands.Count | Should Be 2
        foreach ($command in $commands) {
            for ($parent = $command.Parent; $null -ne $parent; $parent = $parent.Parent) {
                ($parent -is [System.Management.Automation.Language.IfStatementAst]) | Should Be $false
            }
        }
    }

    It 'requires the identity resource group ID instead of a name pattern' {
        $arguments = @{} + $script:planArguments
        $arguments.Remove('IdentityResourceGroupId')
        { & $script:planScript @arguments -IdentityNamePattern 'mi-azsdk-sample-{resource}-wus3' } | Should Throw
        Test-Path -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') | Should Be $false
    }

    It 'takes the subscription and tenant from the resource group ID without inventing location: <Name>' -TestCases @(
        @{ Name = 'rg-azsdk-identities-uksouth-010126_000000' }, @{ Name = 'Custom_RG.(blue)' }, @{ Name = 'a' }
    ) {
        param($Name)
        $arguments = @{} + $script:planArguments
        $arguments.IdentityResourceGroupId = Get-TestIdentityResourceGroupId -Name $Name `
            -SubscriptionId 'AAAAAAAA-0000-0000-0000-00000000000A'
        & {
            function az { Get-TestScopeAzureJson -Arguments $args }
            & $script:planScript @arguments
        }
        $plan = Get-Content -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $plan.location | Should BeExactly ''
        $plan.identityResolution | Should BeExactly 'Pending'
        $plan.sharedIdentities.Count | Should Be 0
        $plan.identityResourceGroup | Should BeExactly $Name
        $plan.subscriptionId | Should BeExactly 'aaaaaaaa-0000-0000-0000-00000000000a'
        $plan.tenantId | Should BeExactly '22222222-2222-2222-2222-222222222222'
    }

    It 'rejects a malformed resource group ID before contacting Azure: <Label>' -TestCases @(
        @{ Label = 'empty'; Id = '' }, @{ Label = 'whitespace'; Id = ' ' },
        @{ Label = 'bare name'; Id = 'rg-azsdk-identities-westus3-102826_164519' },
        @{ Label = 'macro'; Id = '$(identityResourceGroupId)' },
        @{ Label = 'non-GUID subscription'; Id = '/subscriptions/not-a-guid/resourceGroups/rg-x' },
        @{ Label = 'nested resource'; Id = '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-x/providers/x' },
        @{ Label = 'path'; Id = '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/../rg' },
        @{ Label = 'trailing slash'; Id = '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-x/' },
        @{ Label = 'leading text'; Id = 'x/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-x' }
    ) {
        param($Label, $Id)
        $arguments = @{} + $script:planArguments
        $arguments.IdentityResourceGroupId = $Id
        & {
            function az { $global:TestScopeAzureCalls.Add(($args -join ' ')); throw 'Malformed IDs must not reach Azure.' }
            { & $script:planScript @arguments } | Should Throw '/subscriptions/<subscription-guid>/resourceGroups/<name>'
        }
        $global:TestScopeAzureCalls.Count | Should Be 0
        Test-Path -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') | Should Be $false
    }

    It 'rejects an invalid identity resource group name before contacting Azure: <Label>' -TestCases @(
        @{ Label = 'shell text'; Name = 'rg-x;Write-Host bad' }, @{ Label = 'trailing period'; Name = 'rg-x.' },
        @{ Label = 'newline'; Name = "rg-x`n" }, @{ Label = 'oversized'; Name = ('a' * 91) }
    ) {
        param($Label, $Name)
        $arguments = @{} + $script:planArguments
        $arguments.IdentityResourceGroupId = Get-TestIdentityResourceGroupId -Name $Name
        & {
            function az { $global:TestScopeAzureCalls.Add(($args -join ' ')); throw 'Invalid names must not reach Azure.' }
            { & $script:planScript @arguments } | Should Throw 'Invalid shared identity resource group'
        }
        $global:TestScopeAzureCalls.Count | Should Be 0
        Test-Path -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') | Should Be $false
    }

    It 'refuses to plan when Azure does not confirm the scope: <Label>' -TestCases @(
        @{ Label = 'personal login'; Fault = 'user'; Message = 'service connection application' },
        @{ Label = 'unreadable subscription'; Fault = 'rest'; Message = 'cannot read the identity resource group subscription' },
        @{ Label = 'disabled subscription'; Fault = 'disabled'; Message = 'subscription must be enabled' },
        @{ Label = 'other tenant'; Fault = 'tenant'; Message = 'different tenant' },
        @{ Label = 'missing group'; Fault = 'group'; Message = 'not found or is not readable' },
        @{ Label = 'different group'; Fault = 'groupId'; Message = 'does not match the requested ID' }
    ) {
        param($Label, $Fault, $Message)
        $global:TestScopeFault = $Fault
        & {
            function az {
                $response = Get-TestScopeAzureResponse -Arguments $args
                $global:LASTEXITCODE = 0
                switch ($global:TestScopeFault) {
                    'user' { if ($args[0] -eq 'account') { $response.user.type = 'user' } }
                    'rest' { if ($args[0] -eq 'rest') { $global:LASTEXITCODE = 1; return 'ERROR: (AuthorizationFailed)' } }
                    'disabled' { if ($args[0] -eq 'rest') { $response.state = 'Disabled' } }
                    'tenant' { if ($args[0] -eq 'rest') { $response.tenantId = '88888888-8888-8888-8888-888888888888' } }
                    'group' { if ($args[0] -eq 'group') { $global:LASTEXITCODE = 3; return 'ERROR: (ResourceGroupNotFound)' } }
                    'groupId' { if ($args[0] -eq 'group') { $response.id = Get-TestIdentityResourceGroupId -Name 'elsewhere' } }
                }
                $response | ConvertTo-Json -Depth 5 -Compress
            }
            { & $script:planScript @script:planArguments } | Should Throw $Message
        }
        Test-Path -LiteralPath (Join-Path $script:planDirectory 'deployment-plan.json') | Should Be $false
    }
}