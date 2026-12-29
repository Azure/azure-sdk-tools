# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

BeforeAll {
    . (Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'common.ps1')
    $repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
    $script:HelpersPath = Join-Path $repositoryRoot 'eng' 'common' 'TestResources' 'TestResources-Helpers.ps1'
    $deploymentScript = Join-Path $repositoryRoot 'eng' 'common' 'TestResources' 'New-TestResources.ps1'
    $templatePath = Join-Path $repositoryRoot 'eng' 'common' 'TestResources' 'deploy-test-resources.yml'
    $script:PowerShellPath = (Get-Process -Id $PID).Path

    # Exercise the actual failure gate without loading Az modules or provisioning resources.
    $tokens = $null
    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile(
        $deploymentScript, [ref] $tokens, [ref] $parseErrors
    )
    if ($parseErrors) {
        throw "Could not parse New-TestResources.ps1: $parseErrors"
    }
    $failureGate = $ast.Find({
        param($node)
        return $node -is [System.Management.Automation.Language.IfStatementAst] -and
            $node.Extent.Text -match '\bHandleDeploymentFailure\b'
    }, $true)
    if (!$failureGate) {
        throw 'Could not find the deployment failure gate in New-TestResources.ps1.'
    }
    $script:FailureGate = $failureGate.Extent.Text

    # Run the deploy task's own exit code handling, without the Azure setup before it.
    $template = CompatibleConvertFrom-Yaml -Content (Get-Content -LiteralPath $templatePath -Raw)
    $federatedGuard = '${{ if eq(''true'', parameters.UseFederatedAuth) }}'
    $federatedSteps = @($template.steps | Where-Object { $_.Contains($federatedGuard) })
    if ($federatedSteps.Count -ne 1) {
        throw 'Could not find the federated auth steps in deploy-test-resources.yml.'
    }
    $deployTask = @($federatedSteps[0][$federatedGuard] | Where-Object { $_['task'] -eq 'AzurePowerShell@5' })
    if ($deployTask.Count -ne 1) {
        throw 'Could not find the AzurePowerShell@5 deploy task in deploy-test-resources.yml.'
    }
    $inline = $deployTask[0].inputs.Inline
    $invocationEnd = '-Verbose | Out-Null'
    $invocationEndIndex = $inline.LastIndexOf($invocationEnd)
    if ($invocationEndIndex -lt 0) {
        throw 'Could not find the New-TestResources.ps1 invocation in the deploy task.'
    }
    $script:ExitCodeHandling = $inline.Substring($invocationEndIndex + $invocationEnd.Length)
}

Describe 'Test-resource deployment task result' -Tag 'UnitTest' {
    It 'exits <ExpectedExitCode> after <Case>' -ForEach @(
        @{ Case = 'a failed deployment'; State = 'Failed'; NativeExitCode = 0; ExpectedExitCode = 1 }
        @{ Case = 'a canceled deployment'; State = 'Canceled'; NativeExitCode = 0; ExpectedExitCode = 1 }
        @{ Case = 'a successful deployment'; State = 'Succeeded'; NativeExitCode = 0; ExpectedExitCode = 0 }
        @{ Case = 'a successful deployment with a failed native command'; State = 'Succeeded'; NativeExitCode = 3; ExpectedExitCode = 0 }
    ) {
        $deploymentPath = Join-Path $TestDrive "deployment-$State-$NativeExitCode.ps1"
        $taskPath = Join-Path $TestDrive "task-$State-$NativeExitCode.ps1"
        $postPath = Join-Path $TestDrive "post-$State-$NativeExitCode.ps1"
        $helpersLiteral = $script:HelpersPath.Replace("'", "''")
        $powerShellLiteral = $script:PowerShellPath.Replace("'", "''")
        $deploymentLiteral = $deploymentPath.Replace("'", "''")
        $taskLiteral = $taskPath.Replace("'", "''")
        $postLiteral = $postPath.Replace("'", "''")

        @"
`$ErrorActionPreference = 'Stop'
. '$helpersLiteral'
`$deployment = [pscustomobject]@{
    DeploymentName = 'test-deployment'
    ProvisioningState = '$State'
    CorrelationId = 'test-correlation'
}
try {
    & '$powerShellLiteral' -NoLogo -NoProfile -NonInteractive -Command 'exit $NativeExitCode'
$script:FailureGate
    New-Item -Path '$postLiteral' -ItemType File | Out-Null
} finally {
    Write-Host 'Deployment cleanup completed'
}
"@ | Set-Content -LiteralPath $deploymentPath

        # Mirror how AzurePowerShell@5 runs its generated script.
        @"
`$ErrorActionPreference = 'Stop'
& '$deploymentLiteral' | Out-Null
$script:ExitCodeHandling
Write-Host 'Task continued after deployment'
"@ | Set-Content -LiteralPath $taskPath

        $PSNativeCommandUseErrorActionPreference = $false
        $output = & $script:PowerShellPath -NoLogo -NoProfile -NonInteractive `
            -ExecutionPolicy Unrestricted -Command ". '$taskLiteral'" 2>&1
        $exitCode = $LASTEXITCODE
        $outputText = ($output | ForEach-Object { $_.ToString() }) -join "`n"

        $exitCode | Should -Be $ExpectedExitCode
        $outputText | Should -Match 'Deployment cleanup completed'
        if ($ExpectedExitCode -eq 0) {
            $postPath | Should -Exist
            $outputText | Should -Match 'Task continued after deployment'
        } else {
            $postPath | Should -Not -Exist
            $outputText | Should -Not -Match 'Task continued after deployment'
            $outputText | Should -Match "Deployment 'test-deployment' has state '$State'"
            $outputText | Should -Match 'test-correlation'
        }
    }
}
