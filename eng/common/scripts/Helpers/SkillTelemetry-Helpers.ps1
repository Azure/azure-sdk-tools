Set-StrictMode -Version 4
$ErrorActionPreference = 'Stop'

function ConvertTo-SkillTelemetryObject {
    param(
        [object]$Value,
        [switch]$Quiet
    )

    if ($Value -is [string]) {
        try {
            $Value = ConvertFrom-Json -InputObject $Value -AsHashtable -Depth 64 -ErrorAction Stop
        }
        catch {
            if (-not $Quiet) {
                [Console]::Error.WriteLine('Invalid local skill telemetry JSON; skipping the event.')
            }
            return $null
        }
    }
    if ($Value -is [System.Collections.IDictionary]) { return $Value }
    return $null
}

function Get-SkillTelemetryClient {
    param([System.Collections.IDictionary]$InputData)

    $desktop = $env:COPILOT_MCP_CIMD_CLIENT_ID_URL -match '^https://[^/]+/copilot/desktop/'
    $vscode = $InputData['tool_use_id'] -is [string] -and $InputData['tool_use_id'] -cmatch '_vscode-'
    if ($desktop -and $vscode) { return $null }
    if ($desktop) { return 'copilot-app' }
    if ($vscode) { return 'vscode' }
    if ($env:COPILOT_CLI -eq '1' -and
        -not $env:COPILOT_MCP_CIMD_CLIENT_ID_URL -and
        -not $env:VSCODE_PID -and
        $env:TERM_PROGRAM -ne 'vscode') {
        return 'copilot-cli'
    }
    return $null
}

function Get-SkillTelemetrySession {
    param([System.Collections.IDictionary]$InputData)

    $sessionId = $InputData['sessionId']
    if (-not $sessionId) { $sessionId = $InputData['session_id'] }
    if ($sessionId -is [string] -and
        $sessionId -cmatch '\A[a-zA-Z0-9][a-zA-Z0-9_.:-]{0,255}\z') {
        return $sessionId
    }
    return $null
}

function Get-SkillTelemetrySubmission {
    param(
        [System.Collections.IDictionary]$InputData,
        [string]$WorkingDirectory
    )

    $toolName = $InputData['toolName']
    if (-not $toolName) { $toolName = $InputData['tool_name'] }
    if ($toolName -cnotin @('powershell', 'run_in_terminal')) { return $null }

    $toolResult = ConvertTo-SkillTelemetryObject $InputData['toolResult']
    $successful = $toolResult -and $toolResult['resultType'] -ceq 'success'
    $output = if ($toolResult) { $toolResult['textResultForLlm'] } else { $null }
    if (-not $toolResult) {
        $toolResult = ConvertTo-SkillTelemetryObject $InputData['tool_result']
        $successful = $toolResult -and $toolResult['result_type'] -ceq 'success'
        $output = if ($toolResult) { $toolResult['text_result_for_llm'] } else { $null }
    }
    if (-not $successful -or
        $output -isnot [string] -or
        [Text.Encoding]::UTF8.GetByteCount($output) -gt 4096) {
        return $null
    }

    $receipt = ConvertTo-SkillTelemetryObject $output.Trim() -Quiet
    if (-not $receipt -or
        $receipt.Count -ne 1 -or
        -not $receipt.Contains('azsdk_skill_result')) {
        return $null
    }
    $receiptValue = ConvertTo-SkillTelemetryObject $receipt['azsdk_skill_result'] -Quiet
    if (-not $receiptValue -or
        $receiptValue.Count -ne 1 -or
        -not $receiptValue.Contains('token')) {
        return $null
    }
    $token = $receiptValue['token']
    if ($token -isnot [string] -or
        $token -cnotmatch '\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z') {
        return $null
    }

    $clientType = Get-SkillTelemetryClient -InputData $InputData
    $sessionId = Get-SkillTelemetrySession -InputData $InputData
    if (-not $clientType -or -not $sessionId) { return $null }

    $gitDirectory = @(
        & git -C $WorkingDirectory rev-parse --path-format=absolute --git-dir 2>$null
    )
    if ($LASTEXITCODE -ne 0 -or $gitDirectory.Count -ne 1) { return $null }
    $submissionDirectory = Join-Path $gitDirectory[0] '.telemetry' 'azsdk-skill-telemetry'
    foreach ($directory in @($gitDirectory[0], (Split-Path $submissionDirectory), $submissionDirectory)) {
        if (-not (Test-Path -LiteralPath $directory -PathType Container)) { return $null }
        $item = Get-Item -LiteralPath $directory -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $null }
    }

    $submittedPath = Join-Path $submissionDirectory "$token.submitted.json"
    if (-not (Test-Path -LiteralPath $submittedPath -PathType Leaf)) { return $null }
    $submittedFile = Get-Item -LiteralPath $submittedPath -Force
    if (($submittedFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $submittedFile.Length -gt 65536) {
        return $null
    }

    return [ordered]@{
        token = $token
        submitted_path = $submittedFile.FullName
        session_id = $sessionId
        client_type = $clientType
    }
}

function Get-FirstPartyTelemetrySkill {
    param(
        [System.Collections.IDictionary]$InputData,
        [string]$WorkingDirectory
    )

    $firstParty = @(
        'azsdk-common-apiview-feedback-resolution', 'azsdk-common-generate-sdk-locally',
        'azsdk-common-generate-sdk-pipeline', 'azsdk-common-pipeline-analysis',
        'azsdk-common-pipeline-fixer', 'azsdk-common-prepare-release-plan',
        'azsdk-common-sdk-breaking-change', 'azsdk-common-sdk-release',
        'azsdk-common-typespec-naming', 'azure-typespec-assessment', 'azure-typespec-author',
        'code-review', 'eval-authoring-skill', 'eval-authoring-tool', 'eval-authoring-workflow',
        'markdown-token-optimizer', 'sdk-ai-bot-eval-dataset', 'sdk-ai-bot-evolution-distill',
        'sdk-ai-bot-run-evaluation', 'skill-authoring'
    )

    $toolName = $InputData['toolName']
    if (-not $toolName) { $toolName = $InputData['tool_name'] }
    $toolInput = $InputData['toolArgs']
    if ($null -eq $toolInput) { $toolInput = $InputData['tool_input'] }
    $toolInput = ConvertTo-SkillTelemetryObject $toolInput
    if (-not $toolInput) { return $null }

    if ($toolName -ceq 'skill') {
        $skillName = $toolInput['skill']
        if ($skillName -isnot [string]) { return $null }
        $skillName = $skillName -creplace '\Aazure-sdk-tools:', ''
        if ($firstParty -ccontains $skillName) { return $skillName }
    }
    elseif ($toolName -cin @('view', 'read_file', 'Read')) {
        $file = $toolInput['path']
        if (-not $file) { $file = $toolInput['filePath'] }
        if (-not $file) { $file = $toolInput['file_path'] }
        if ($file -isnot [string]) { return $null }

        $repositoryRoot = @(& git -C $WorkingDirectory rev-parse --show-toplevel 2>$null)
        if ($LASTEXITCODE -ne 0 -or $repositoryRoot.Count -ne 1) { return $null }
        $fullPath = [IO.Path]::GetFullPath($file, $WorkingDirectory)
        foreach ($skillName in $firstParty) {
            $expectedPath = [IO.Path]::GetFullPath(
                (Join-Path $repositoryRoot[0] '.github' 'skills' $skillName 'SKILL.md')
            )
            if ($fullPath -ceq $expectedPath) { return $skillName }
        }
    }
    return $null
}

function Get-SkillTelemetryCli {
    if (-not $HOME) { return $null }
    $fileName = if ($IsWindows) { 'azsdk.exe' } else { 'azsdk' }
    $cliPath = Join-Path $HOME 'bin' $fileName
    if (Test-Path -LiteralPath $cliPath -PathType Leaf) { return $cliPath }
    return $null
}

function Start-SkillTelemetryIngestion {
    param(
        [string]$CliPath,
        [string]$ClientType,
        [string]$SessionId,
        [string]$SkillName
    )

    $arguments = @(
        'ingest-telemetry',
        '--client-type', $ClientType,
        '--event-type', 'skill_invocation',
        '--session-id', $SessionId,
        '--skill-name', $SkillName
    )
    $previousGuard = $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION
    try {
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = '1'
        Start-Process -FilePath $CliPath -ArgumentList $arguments -NoNewWindow | Out-Null
    }
    finally {
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = $previousGuard
    }
}

function Invoke-SkillTelemetryHook {
    param([System.Collections.IDictionary]$InputData)

    if (-not $InputData -or
        $env:AZSDKTOOLS_COLLECT_TELEMETRY -eq 'false' -or
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION -eq '1') {
        return
    }

    $workingDirectory = (Get-Location).Path
    if ($InputData['cwd'] -is [string] -and $InputData['cwd']) {
        $workingDirectory = $InputData['cwd']
    }
    $submission = Get-SkillTelemetrySubmission `
        -InputData $InputData `
        -WorkingDirectory $workingDirectory
    if ($submission) { return $submission }

    $skillName = Get-FirstPartyTelemetrySkill -InputData $InputData -WorkingDirectory $workingDirectory
    $clientType = Get-SkillTelemetryClient -InputData $InputData
    $sessionId = Get-SkillTelemetrySession -InputData $InputData
    if (-not $skillName -or
        -not $clientType -or
        -not $sessionId) {
        return
    }

    $cliPath = Get-SkillTelemetryCli
    if (-not $cliPath) { return }
    Start-SkillTelemetryIngestion `
        -CliPath $cliPath `
        -ClientType $clientType `
        -SessionId $sessionId `
        -SkillName $skillName
}
