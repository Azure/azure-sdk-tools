[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version
)

Set-StrictMode -Version 4
$ErrorActionPreference = 'Stop'

npm install --global "@github/copilot@$Version"
if ($LASTEXITCODE -ne 0) {
    throw "Failed to install GitHub Copilot CLI $Version (exit code $LASTEXITCODE)."
}

$npmRoot = npm root --global
if ($LASTEXITCODE -ne 0) {
    throw "Failed to locate the global npm directory (exit code $LASTEXITCODE)."
}

# The SDK can launch the npm entry point with Node on all platforms, unlike the Windows npm shims.
$launcher = Join-Path $npmRoot -ChildPath '@github' -AdditionalChildPath 'copilot', 'npm-loader.js'
$launcher = (Resolve-Path -LiteralPath $launcher).ProviderPath
node $launcher --no-auto-update --version
if ($LASTEXITCODE -ne 0) {
    throw "Failed to start GitHub Copilot CLI $Version (exit code $LASTEXITCODE)."
}

Write-Host "##vso[task.setvariable variable=AZSDK_COPILOT_CLI_PATH]$launcher"
Write-Host "##vso[task.setvariable variable=COPILOT_CLI_PATH]$launcher"
