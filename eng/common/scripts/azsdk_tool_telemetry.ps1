[CmdletBinding()]
param()

Set-StrictMode -Version 4
$ErrorActionPreference = 'Stop'

try {
    . (Join-Path $PSScriptRoot 'Helpers' 'SkillTelemetry-Helpers.ps1')
    $inputData = ConvertTo-SkillTelemetryObject ([Console]::In.ReadToEnd())
    $null = Invoke-SkillTelemetryHook -InputData $inputData
}
catch {
    [Console]::Error.WriteLine('Unable to process local skill telemetry; the user turn will continue.')
}

Write-Output '{"continue":true}'
exit 0
