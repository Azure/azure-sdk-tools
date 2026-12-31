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

function Get-SkillTelemetryQueue {
    param([string]$WorkingDirectory, [switch]$Create)

    $gitDirectory = @(
        & git -C $WorkingDirectory rev-parse --path-format=absolute --git-dir 2>$null
    )
    if ($LASTEXITCODE -ne 0 -or $gitDirectory.Count -ne 1) { return $null }
    $current = $gitDirectory[0]
    foreach ($part in @($null, '.telemetry', 'azsdk-skill-telemetry')) {
        if ($part) { $current = Join-Path $current $part }
        if (-not (Test-Path -LiteralPath $current)) {
            if (-not $Create) { return $null }
            [IO.Directory]::CreateDirectory($current) | Out-Null
        }
        $item = Get-Item -LiteralPath $current -Force
        if (-not $item.PSIsContainer -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The local telemetry queue must be a regular directory.'
        }
        if ($part -and -not $IsWindows) {
            [IO.File]::SetUnixFileMode(
                $current,
                [IO.UnixFileMode]::UserRead -bor
                    [IO.UnixFileMode]::UserWrite -bor
                    [IO.UnixFileMode]::UserExecute
            )
        }
    }
    return $current
}

function Assert-SkillTelemetryQueue {
    param([string]$Queue)

    $paths = @((Split-Path (Split-Path $Queue)), (Split-Path $Queue), $Queue)
    for ($index = 0; $index -lt $paths.Count; $index++) {
        $path = $paths[$index]
        $item = Get-Item -LiteralPath $path -Force
        if (-not $item.PSIsContainer -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The local telemetry queue must be a regular directory.'
        }
        if ($index -gt 0 -and -not $IsWindows) {
            [IO.File]::SetUnixFileMode(
                $path,
                [IO.UnixFileMode]::UserRead -bor
                    [IO.UnixFileMode]::UserWrite -bor
                    [IO.UnixFileMode]::UserExecute
            )
        }
    }
}

function Test-SkillTelemetryPayload {
    param(
        [System.Collections.IDictionary]$Payload,
        [string]$RawPayload
    )

    if (-not $Payload -or
        $Payload['skill_name'] -isnot [string] -or
        $Payload['skill_name'] -cnotmatch '\A[a-z0-9][a-z0-9_-]{0,127}\z' -or
        $Payload['skill_result'] -isnot [System.Collections.IDictionary] -or
        [Text.Encoding]::UTF8.GetByteCount($RawPayload) -gt 65536) {
        return $false
    }
    foreach ($key in $Payload.Keys) {
        if ($key -iin @('origin', 'session_id', 'client_type', 'result_id')) {
            return $false
        }
    }
    return $true
}

function Clear-SkillTelemetryQueue {
    [CmdletBinding(SupportsShouldProcess)]
    param([string]$Queue)

    Assert-SkillTelemetryQueue $Queue
    $token = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
    foreach ($file in Get-ChildItem -LiteralPath $Queue -File -Force) {
        if ($file.Name -cmatch "\A$token\.(submitting|submitted\.json|binding|writing|ready\.json|processing|processing\.error\.log)\z" -and
            $PSCmdlet.ShouldProcess('Queued skill telemetry file', 'Delete')) {
            Remove-Item -LiteralPath $file.FullName -Force
        }
    }
}

function Remove-SkillTelemetryClaimFile {
    param([string]$Path)

    try {
        Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
    }
    catch [System.Management.Automation.ItemNotFoundException] {
        return
    }
    catch {
        [Console]::Error.WriteLine(
            'Unable to remove a claimed local skill telemetry file.'
        )
    }
}

function Publish-SkillTelemetryResult {
    param([System.Collections.IDictionary]$Submission)

    $token = $Submission['token']
    $submittedPath = $Submission['submitted_path']
    $sessionId = $Submission['session_id']
    $clientType = $Submission['client_type']
    if ($token -isnot [string] -or
        $token -cnotmatch '\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z' -or
        $submittedPath -isnot [string] -or
        $sessionId -isnot [string] -or
        $sessionId -cnotmatch '\A[a-zA-Z0-9][a-zA-Z0-9_.:-]{0,255}\z' -or
        $clientType -cnotin @('copilot-app', 'copilot-cli', 'vscode')) {
        throw 'The skill telemetry submission handoff is invalid.'
    }

    $queue = Split-Path $submittedPath
    Assert-SkillTelemetryQueue $queue
    $expectedSubmittedPath = Join-Path $queue "$token.submitted.json"
    $comparison = if ($IsWindows) {
        [StringComparison]::OrdinalIgnoreCase
    }
    else {
        [StringComparison]::Ordinal
    }
    if (-not [string]::Equals(
            [IO.Path]::GetFullPath($submittedPath),
            [IO.Path]::GetFullPath($expectedSubmittedPath),
            $comparison
        )) {
        throw 'The skill telemetry submission path does not match its token.'
    }

    $bindingPath = Join-Path $queue "$token.binding"
    $writingPath = Join-Path $queue "$token.writing"
    $readyPath = Join-Path $queue "$token.ready.json"
    $claimed = $false
    $writingCreated = $false
    try {
        try {
            [IO.File]::Move($submittedPath, $bindingPath, $false)
            $claimed = $true
        }
        catch [IO.IOException] {
            if ((Test-Path -LiteralPath $submittedPath) -and
                -not (Test-Path -LiteralPath $bindingPath)) {
                throw
            }
            return
        }

        Assert-SkillTelemetryQueue $queue
        $bindingFile = Get-Item -LiteralPath $bindingPath -Force
        if ($bindingFile.PSIsContainer -or
            ($bindingFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $bindingFile.Length -gt 65536) {
            throw 'The staged skill telemetry payload is not a valid regular file.'
        }

        $stream = [IO.File]::Open(
            $bindingPath,
            [IO.FileMode]::Open,
            [IO.FileAccess]::Read,
            [IO.FileShare]::None
        )
        try {
            if ($stream.Length -gt 65536) {
                throw 'The staged skill telemetry payload is too large.'
            }
            $reader = [IO.StreamReader]::new(
                $stream,
                [Text.UTF8Encoding]::new($false, $true),
                $true,
                1024,
                $true
            )
            try {
                $rawPayload = $reader.ReadToEnd()
            }
            finally {
                $reader.Dispose()
            }
        }
        finally {
            $stream.Dispose()
        }

        $payload = ConvertTo-SkillTelemetryObject $rawPayload -Quiet
        if (-not (Test-SkillTelemetryPayload -Payload $payload -RawPayload $rawPayload)) {
            throw 'The staged skill telemetry payload is invalid.'
        }
        $envelope = [ordered]@{}
        foreach ($key in $payload.Keys) { $envelope[$key] = $payload[$key] }
        $envelope['origin'] = [ordered]@{
            session_id = $sessionId
            client_type = $clientType
        }

        $output = [Text.UTF8Encoding]::new($false).GetBytes(
            (ConvertTo-Json -InputObject $envelope -Depth 64 -Compress)
        )
        $stream = [IO.File]::Open(
            $writingPath,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,
            [IO.FileShare]::None
        )
        $writingCreated = $true
        try {
            if (-not $IsWindows) {
                [IO.File]::SetUnixFileMode(
                    $writingPath,
                    [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite
                )
            }
            $stream.Write($output, 0, $output.Length)
            $stream.Flush($true)
        }
        finally {
            $stream.Dispose()
        }
        if ($env:AZSDKTOOLS_COLLECT_TELEMETRY -eq 'false') { return }
        [IO.File]::Move($writingPath, $readyPath, $false)
        $writingCreated = $false
    }
    finally {
        if ($claimed) {
            Remove-SkillTelemetryClaimFile $bindingPath
        }
        if ($writingCreated) {
            Remove-SkillTelemetryClaimFile $writingPath
        }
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

function New-SkillTelemetryProcessInfo {
    param([string]$FilePath, [string[]]$Arguments, [switch]$Worker)

    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FilePath
    # ShellExecute on Windows avoids inheriting unrelated hook pipe handles.
    $info.UseShellExecute = $Worker -and $IsWindows
    $info.CreateNoWindow = $true
    if ($info.UseShellExecute) {
        $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    }
    else {
        $info.Environment['AZSDKTOOLS_SKILL_TELEMETRY_INGESTION'] = '1'
    }
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return $info
}

function Wait-SkillTelemetryProcess {
    param(
        [Diagnostics.Process]$Process,
        [Threading.Tasks.Task[]]$PipeTasks,
        [Diagnostics.Stopwatch]$Timer,
        [int]$TimeoutMilliseconds
    )

    $remaining = $TimeoutMilliseconds - [int]$Timer.ElapsedMilliseconds
    if (-not $Process.HasExited -and ($remaining -le 0 -or -not $Process.WaitForExit($remaining))) {
        try { $Process.Kill($true) }
        catch [InvalidOperationException] {}
        $Process.StandardOutput.Dispose()
        $Process.StandardError.Dispose()
        return $false
    }

    $remaining = $TimeoutMilliseconds - [int]$Timer.ElapsedMilliseconds
    if ($remaining -le 0) {
        $Process.StandardOutput.Dispose()
        $Process.StandardError.Dispose()
        return $false
    }
    $pipes = [Threading.Tasks.Task]::WhenAll($PipeTasks)
    $completed = [Threading.Tasks.Task]::WhenAny(
        $pipes,
        [Threading.Tasks.Task]::Delay($remaining)
    ).GetAwaiter().GetResult()
    if ($completed -ne $pipes) {
        $Process.StandardOutput.Dispose()
        $Process.StandardError.Dispose()
        return $false
    }
    try {
        $pipes.GetAwaiter().GetResult()
        return $true
    }
    catch {
        return $false
    }
}

function Test-SkillTelemetryCliSupport {
    param([string]$CliPath)

    $info = New-SkillTelemetryProcessInfo $CliPath @('ingest-telemetry', '--help')
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $capabilityTimeoutMs = 2000
        if (-not (Wait-SkillTelemetryProcess $process @($output, $errors) $timer $capabilityTimeoutMs)) { return $false }
        return $process.ExitCode -eq 0 -and $output.GetAwaiter().GetResult() -match '(?m)(?:^|\s)--event-file(?:\s|[=<])'
    }
    finally { $process.Dispose() }
}

function Start-SkillTelemetryIngestion {
    param([string]$CliPath, [string]$EventFile, [string]$ClientType, [string]$SessionId, [string]$SkillName)

    $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
    $worker = Join-Path $PSScriptRoot '..' 'azsdk_skill_telemetry_ingest.ps1'
    $arguments = @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', $worker, '-Detached', '-CliPath', $CliPath)
    if ($EventFile) {
        $arguments += @('-EventFile', $EventFile)
    }
    else {
        $arguments += @('-ClientType', $ClientType, '-SessionId', $SessionId, '-SkillName', $SkillName)
    }
    $bootstrap = @'
$ErrorActionPreference = 'Stop'
$worker = $args[0]
$workerArguments = @($args | Select-Object -Skip 1)
$eventFileIndex = [Array]::IndexOf($workerArguments, '-EventFile')
$eventFile = if ($eventFileIndex -ge 0) { $workerArguments[$eventFileIndex + 1] } else { $null }
$diagnosticFile = if ($eventFile) {
    "$eventFile.error.log"
}
else {
    Join-Path ([IO.Path]::GetTempPath()) "azsdk-skill-invocation-$([guid]::NewGuid().ToString('D')).error.log"
}
try {
    & $worker @workerArguments
}
catch {
    $cleanupFailed = $false
    if ($eventFile -and [IO.File]::Exists($eventFile)) {
        try { [IO.File]::Delete($eventFile) }
        catch { $cleanupFailed = $true }
    }
    $message = if ($cleanupFailed) {
        'Unable to start skill telemetry ingestion; the claimed event could not be removed.'
    }
    else {
        'Unable to start skill telemetry ingestion; the event was discarded.'
    }
    [IO.File]::AppendAllText(
        $diagnosticFile,
        "$([DateTime]::UtcNow.ToString('o')) $message$([Environment]::NewLine)"
    )
}
'@
    $workerArguments = @(
        '-NoLogo', '-NoProfile', '-NonInteractive',
        '-CommandWithArgs', $bootstrap, $worker
    ) + $arguments[5..($arguments.Count - 1)]
    $info = New-SkillTelemetryProcessInfo $pwsh $workerArguments -Worker
    if (-not $info.UseShellExecute) {
        $info.RedirectStandardInput = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
    }
    $process = [Diagnostics.Process]::Start($info)
    if (-not $info.UseShellExecute) {
        $process.StandardInput.Close()
        $process.StandardOutput.Dispose()
        $process.StandardError.Dispose()
    }
    $process.Dispose()
}

function Send-SkillTelemetryQueue {
    param([string]$Queue, [string]$CliPath)

    Assert-SkillTelemetryQueue $Queue
    $maxResultsPerSweep = 8
    $claimedCount = 0
    foreach ($file in Get-ChildItem -LiteralPath $Queue -Filter '*.ready.json' -File -Force) {
        if ($claimedCount -ge $maxResultsPerSweep) { break }
        if ($env:AZSDKTOOLS_COLLECT_TELEMETRY -eq 'false') {
            Clear-SkillTelemetryQueue $Queue
            return
        }
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        if ($file.Name -cnotmatch '\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.ready\.json\z') { continue }
        $processing = $file.FullName -creplace '\.ready\.json$', '.processing'
        $claimed = $false
        try {
            [IO.File]::Move($file.FullName, $processing)
            $claimed = $true
        }
        catch [IO.IOException] {
            if ([IO.File]::Exists($file.FullName) -and -not [IO.File]::Exists($processing)) { throw }
        }
        if (-not $claimed) { continue }
        $claimedCount++
        try {
            # Only the successful claimant launches ingestion; the file retains its own origin.
            Start-SkillTelemetryIngestion -CliPath $CliPath -EventFile $processing
        }
        catch {
            Remove-SkillTelemetryClaimFile $processing
            [Console]::Error.WriteLine('Unable to start skill result ingestion; the claimed result was discarded.')
        }
    }
}

function Invoke-SkillTelemetryQueueSweep {
    param(
        [string]$CliPath,
        [string]$Queue,
        [string]$WorkingDirectory
    )

    try {
        if (-not $Queue -and $WorkingDirectory) {
            $Queue = Get-SkillTelemetryQueue -WorkingDirectory $WorkingDirectory
        }
        if ($Queue) {
            Send-SkillTelemetryQueue -Queue $Queue -CliPath $CliPath
        }
    }
    catch {
        [Console]::Error.WriteLine(
            'Unable to sweep local skill telemetry; queued results remain for a later hook.'
        )
    }
}

function Invoke-SkillTelemetryHook {
    param([System.Collections.IDictionary]$InputData)

    $workingDirectory = (Get-Location).Path
    if ($InputData -and $InputData['cwd'] -is [string] -and $InputData['cwd']) {
        $workingDirectory = $InputData['cwd']
    }
    if ($env:AZSDKTOOLS_COLLECT_TELEMETRY -eq 'false') {
        $queue = Get-SkillTelemetryQueue -WorkingDirectory $workingDirectory
        if ($queue) { Clear-SkillTelemetryQueue $queue }
        return
    }
    if (-not $InputData -or $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION -eq '1') {
        return
    }

    $submission = Get-SkillTelemetrySubmission `
        -InputData $InputData `
        -WorkingDirectory $workingDirectory
    if ($submission) {
        Publish-SkillTelemetryResult -Submission $submission
        $queue = Split-Path $submission['submitted_path']
        $cliPath = Get-SkillTelemetryCli
        if ($cliPath) {
            Invoke-SkillTelemetryQueueSweep -Queue $queue -CliPath $cliPath
        }
        return
    }

    $cliPath = Get-SkillTelemetryCli
    if ($cliPath) {
        Invoke-SkillTelemetryQueueSweep `
            -WorkingDirectory $workingDirectory `
            -CliPath $cliPath
    }

    $skillName = Get-FirstPartyTelemetrySkill -InputData $InputData -WorkingDirectory $workingDirectory
    $clientType = Get-SkillTelemetryClient -InputData $InputData
    $sessionId = Get-SkillTelemetrySession -InputData $InputData
    if (-not $skillName -or
        -not $clientType -or
        -not $sessionId) {
        return
    }

    if (-not $cliPath) { return }
    Start-SkillTelemetryIngestion `
        -CliPath $cliPath `
        -ClientType $clientType `
        -SessionId $sessionId `
        -SkillName $skillName
}
