# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

BeforeAll {
    . "$PSScriptRoot/../SubConfig-Helpers.ps1"
    . "$PSScriptRoot/../TestResources-Helpers.ps1"
    function Log($Message) {}

    function Get-PlainText([System.Security.SecureString] $secure) {
        return [System.Net.NetworkCredential]::new('', $secure).Password
    }

    function Test-Disposed([System.Security.SecureString] $secure) {
        # PowerShell suppresses property getter exceptions, so probe with a method call.
        try {
            $secure.Copy().Dispose()
            return $false
        }
        catch {
            return $_.Exception.InnerException -is [System.ObjectDisposedException]
        }
    }

    # Run the real provisioner sign-in block of each script against stubbed Az cmdlets.
    $script:provisionerSignIn = @{}
    foreach ($scriptName in 'New-TestResources.ps1', 'Remove-TestResources.ps1') {
        $scriptAst = [System.Management.Automation.Language.Parser]::ParseFile(
            "$PSScriptRoot/../$scriptName", [ref]$null, [ref]$null)
        $signIn = $scriptAst.Find({
            param($node)
            $node -is [System.Management.Automation.Language.IfStatementAst] -and
            $node.Clauses[0].Item1.Extent.Text -eq '$ProvisionerApplicationId -and $ServicePrincipalAuth'
        }, $true)
        $script:provisionerSignIn[$scriptName] = [scriptblock]::Create(@'
[CmdletBinding(SupportsShouldProcess = $true)]
param([string] $ProvisionerApplicationId, [string] $ProvisionerApplicationSecret, [switch] $ServicePrincipalAuth, [hashtable] $State)
$exitActions = @({ if ($State.FailEarlierExitAction) { throw 'earlier exit action failed' } })
try {
'@ + $signIn.Extent.Text + @'

    $exitActions.Invoke()
}
finally {
    $State.Secret = $provisionerSecret
    $State.Credential = $provisionerCredential
    $State.BoundParameters = $PSBoundParameters
}
'@)
    }

    $script:deploymentAst = [System.Management.Automation.Language.Parser]::ParseFile(
        "$PSScriptRoot/../New-TestResources.ps1", [ref]$null, [ref]$null)
    $normalization = $deploymentAst.Find({
        param($node)
        $node -is [System.Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -eq '!$PSBoundParameters.ContainsKey(''ResourceGroupName'')'
    }, $true)
    $script:normalizeName = [scriptblock]::Create(@"
param([string] `$ResourceGroupName, [string] `$GeneratedName)
if (!`$ResourceGroupName) {
    `$ResourceGroupName = `$GeneratedName
}
$($normalization.Extent.Text)
return `$ResourceGroupName
"@)

    $assignments = $deploymentAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -in '$PSBoundParameters[''TenantId'']', '$PSBoundParameters[''Environment'']'
    }, $true)
    $script:hookParameters = [scriptblock]::Create(@"
param([string] `$TenantId = `$resolvedTenantId, [string] `$Environment = 'AzureCloud')
$(($assignments | ForEach-Object { $_.Extent.Text }) -join "`n")
return `$PSBoundParameters
"@)
}

Describe 'Test resource group names' {
    It 'Preserves explicit names including names longer than 90 characters' -ForEach @(
        @{ Name = 'rg-example' }
        @{ Name = ('rg-' + ('a' * 90)) }
    ) {
        $wellKnownTMETenants = @('70a036f6-8e4d-4615-bad6-149c02e7720d')
        $TenantId = $wellKnownTMETenants[0]
        $SubscriptionId = '4d042dc6-fe17-4698-a23f-ec6a8d1e98f4'

        $ResourceGroupName = & $normalizeName -ResourceGroupName $Name

        $ResourceGroupName | Should -BeExactly $Name
    }

    It 'Normalizes only generated names for the selected tenant or subscription' -ForEach @(
        @{ Tenant = '70a036f6-8e4d-4615-bad6-149c02e7720d'; Subscription = ''; Name = 'rg-example'; Expected = 'SSS3PT_rg-example' }
        @{ Tenant = ''; Subscription = '4d042dc6-fe17-4698-a23f-ec6a8d1e98f4'; Name = 'rg-example'; Expected = 'SSS3PT_rg-example' }
        @{ Tenant = ''; Subscription = ''; Name = 'rg-example'; Expected = 'rg-example' }
        @{ Tenant = '70a036f6-8e4d-4615-bad6-149c02e7720d'; Subscription = ''; Name = 'sss3pt_rg-example'; Expected = 'sss3pt_rg-example' }
        @{ Tenant = '70a036f6-8e4d-4615-bad6-149c02e7720d'; Subscription = ''; Name = ('rg-' + ('a' * 90)); Expected = ('SSS3PT_rg-' + ('a' * 80)) }
    ) {
        $wellKnownTMETenants = @('70a036f6-8e4d-4615-bad6-149c02e7720d')
        $TenantId = $Tenant
        $SubscriptionId = $Subscription

        $ResourceGroupName = & $normalizeName -GeneratedName $Name

        $ResourceGroupName | Should -BeExactly $Expected
    }

    It 'Preserves explicit names when resolving update and removal names' {
        $null, $group = GetBaseAndResourceGroupNames -resourceGroupNameDefault 'rg-example' -user 'tester' -CI $false

        $group | Should -BeExactly 'rg-example'
    }
}

Describe 'Deployment hook parameters' {
    It 'Passes resolved tenant and default or explicit environment values' -ForEach @(
        @{ Parameters = @{}; Cloud = 'AzureCloud' }
        @{ Parameters = @{ Environment = 'AzureUSGovernment' }; Cloud = 'AzureUSGovernment' }
    ) {
        $resolvedTenantId = '70a036f6-8e4d-4615-bad6-149c02e7720d'

        $boundParameters = & $hookParameters @Parameters

        $boundParameters['TenantId'] | Should -BeExactly $resolvedTenantId
        $boundParameters['Environment'] | Should -BeExactly $Cloud
    }
}

Describe 'ConvertTo-SecureStringValue' {
    It 'Converts a string to a read-only SecureString' {
        $secure = ConvertTo-SecureStringValue 'test-secret'
        try {
            $secure.IsReadOnly() | Should -BeTrue
            Get-PlainText $secure | Should -BeExactly 'test-secret'
        }
        finally {
            $secure.Dispose()
        }
    }

    It 'Rejects <Description> input' -ForEach @(
        @{ Description = 'null'; Value = $null }
        @{ Description = 'empty'; Value = '' }
        @{ Description = 'non-string'; Value = 42 }
    ) {
        { ConvertTo-SecureStringValue $Value } | Should -Throw 'Expected a non-empty string.'
    }
}

Describe 'Service principal secret' {
    BeforeAll {
        Set-Item -Path function:New-AzADServicePrincipal -Value { [pscustomobject]@{ AppId = 'app-id'; Id = 'object-id'; DisplayName = 'display-name' } }
        Set-Item -Path function:New-AzADSpCredential -Value { [pscustomobject]@{ SecretText = 'generated-secret' } }
    }

    It 'Returns a read-only SecureString for Az.Resources <Version>' -ForEach @(
        @{ Version = '5.1.0' }
        @{ Version = '6.0.0' }
    ) {
        $azResourcesVersion = [version]$Version
        Mock Get-Module { [pscustomobject]@{ Version = $azResourcesVersion } } -ParameterFilter { $Name -eq 'Az.Resources' }
        Mock New-Object { [pscustomobject]@{ DisplayName = $null } } -ParameterFilter { $TypeName -like '*MicrosoftGraphPasswordCredential' }

        $servicePrincipal = NewServicePrincipalWrapper -subscription 'subscription' -resourceGroup 'rg' -displayName 'display-name' 3> $null
        try {
            $servicePrincipal.Secret.IsReadOnly() | Should -BeTrue
            Get-PlainText $servicePrincipal.Secret | Should -BeExactly 'generated-secret'
        }
        finally {
            $servicePrincipal.Secret.Dispose()
        }
    }
}

Describe 'Provisioner sign-in' -ForEach @(
    @{ Script = 'New-TestResources.ps1' }
    @{ Script = 'Remove-TestResources.ps1' }
) {
    BeforeAll {
        $provisionerId = '33333333-3333-3333-3333-333333333333'
        $expectedSecret = 'provisioner-test-secret'

        function Retry([scriptblock] $Action) { & $Action }
        function Disable-AzContextAutosave {}
        function Connect-AzAccount([pscredential] $Credential) {
            if ($State.FailSignIn) {
                throw 'sign-in failed'
            }
            $State.UserMatches = $Credential.UserName -eq $provisionerId
            $State.PasswordMatches = $Credential.GetNetworkCredential().Password -ceq $expectedSecret
            [pscustomobject]@{ Context = [pscustomobject]@{ Account = $Credential.UserName } }
        }
        function Disconnect-AzAccount {
            $State.CredentialUsableAtSignOut = !(Test-Disposed $provisionerCredential.Password)
            $State.Disconnected = $true
        }
    }

    It 'Disposes the secret after sign-in and leaves the Az-owned credential copy usable in <Script>' {
        $state = @{}

        & $provisionerSignIn[$Script] -ProvisionerApplicationId $provisionerId -ProvisionerApplicationSecret $expectedSecret -ServicePrincipalAuth -State $state

        $state.UserMatches | Should -BeTrue
        $state.PasswordMatches | Should -BeTrue
        Test-Disposed $state.Secret | Should -BeTrue
        $state.CredentialUsableAtSignOut | Should -BeTrue
        $state.Disconnected | Should -BeTrue
        Test-Disposed $state.Credential.Password | Should -BeFalse
        $state.BoundParameters.ContainsKey('ProvisionerApplicationSecret') | Should -BeFalse
    }

    It 'Disposes the secret when an earlier exit action fails in <Script>' {
        $state = @{ FailEarlierExitAction = $true }

        { & $provisionerSignIn[$Script] -ProvisionerApplicationId $provisionerId -ProvisionerApplicationSecret $expectedSecret -ServicePrincipalAuth -State $state } |
            Should -Throw '*earlier exit action failed*'

        Test-Disposed $state.Secret | Should -BeTrue
    }

    It 'Disposes the secret and leaves the Az-owned credential copy usable when sign-in fails in <Script>' {
        $state = @{ FailSignIn = $true }

        { & $provisionerSignIn[$Script] -ProvisionerApplicationId $provisionerId -ProvisionerApplicationSecret $expectedSecret -ServicePrincipalAuth -State $state } |
            Should -Throw '*sign-in failed*'

        Test-Disposed $state.Secret | Should -BeTrue
        Test-Disposed $state.Credential.Password | Should -BeFalse
        $state.Disconnected | Should -BeNullOrEmpty
    }
}
