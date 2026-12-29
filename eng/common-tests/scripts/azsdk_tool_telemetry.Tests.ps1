BeforeAll {
    $script:Hook = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'azsdk_tool_telemetry.ps1'
    $script:Helpers = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'Helpers' 'SkillTelemetry-Helpers.ps1'
    . $script:Helpers
    $script:StartWorker = (Get-Item Function:\Start-SkillTelemetryIngestion).ScriptBlock
}

Describe 'Skill telemetry publisher and queue' {
    BeforeEach {
        $script:savedEnvironment = @{}
        foreach ($name in @('AZSDKTOOLS_COLLECT_TELEMETRY', 'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION',
            'COPILOT_MCP_CIMD_CLIENT_ID_URL', 'COPILOT_CLI', 'VSCODE_PID', 'TERM_PROGRAM')) {
            $script:savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:COPILOT_CLI = '1'
        $script:repo = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $script:repo | Out-Null
        & git -C $script:repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $script:queue = Join-Path $script:repo '.git' '.telemetry' 'azsdk-skill-telemetry'
        $script:payload = @{ skill_name = 'azure-typespec-author'; skill_result = @{ count = 1 } }
        $script:event = @{
            cwd = $script:repo; sessionId = 'synthetic-origin'; toolName = 'azsdk_publish_skill_result'
            toolArgs = @{ payload = $script:payload }
            toolResult = @{ resultType = 'success'; textResultForLlm = '{"result":{"accepted":true},"operation_status":"Succeeded"}' }
        }
        $script:receipts = [Collections.Generic.List[object]]::new()
        Mock Get-SkillTelemetryCli { return 'synthetic-azsdk' }
        Mock Test-SkillTelemetryCliSupport { throw 'foreground probe is not allowed' }
        Mock Start-SkillTelemetryIngestion {
            param($CliPath, $EventFile, $ClientType, $SessionId, $SkillName)
            if ($EventFile) {
                $script:receipts.Add((Get-Content -LiteralPath $EventFile -Raw | ConvertFrom-Json -AsHashtable))
            }
        }
    }

    AfterEach {
        foreach ($name in $script:savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $script:savedEnvironment[$name])
        }
    }

    It 'binds each successful <format> call and never passes the sweeping session as CLI overrides' -ForEach @(
        @{ format = 'camelCase' }, @{ format = 'snake_case' }
    ) {
        if ($format -eq 'snake_case') {
            $script:event = @{
                cwd = $script:repo; session_id = 'synthetic-origin'; tool_name = 'mcp__azure-sdk-mcp__azsdk_publish_skill_result'
                tool_input = (@{ payload = $script:payload } | ConvertTo-Json -Depth 10 -Compress)
                tool_result = @{ result_type = 'success'; text_result_for_llm = '{"content":[{"type":"text","text":"{\"result\":{\"accepted\":true},\"operation_status\":\"Succeeded\"}"}]}' }
                tool_use_id = 'call_vscode-synthetic'
            }
        }
        Invoke-SkillTelemetryHook $script:event
        $script:receipts.Count | Should -Be 1
        $script:receipts[0].origin.session_id | Should -Be 'synthetic-origin'
        $script:receipts[0].origin.client_type | Should -Be $(if ($format -eq 'snake_case') { 'vscode' } else { 'copilot-cli' })
        $script:receipts[0].skill_result.count | Should -Be 1
        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter {
            $EventFile -like '*.processing' -and -not $ClientType -and -not $SessionId
        }
        @(Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json').Count | Should -Be 0
        @(Get-ChildItem -LiteralPath $script:queue -Filter '*.writing').Count | Should -Be 0
    }

    It 'preserves origin when an unrelated tool in another session sweeps a result' {
        $queue = Get-SkillTelemetryQueue $script:repo -Create
        Publish-SkillTelemetryResult $queue $script:payload 'original-session' 'vscode'
        $script:event.toolName = 'apply_patch'
        $script:event.sessionId = 'different-session'
        $script:event.toolArgs = @{}
        Invoke-SkillTelemetryHook $script:event
        $script:receipts.Count | Should -Be 1
        $script:receipts[0].origin.session_id | Should -Be 'original-session'
        $script:receipts[0].origin.client_type | Should -Be 'vscode'
    }

    It 'does not publish <reason>' -ForEach @(
        @{ reason = 'a failed call' }, @{ reason = 'missing outcome' },
        @{ reason = 'a rejected publisher response' }, @{ reason = 'missing publisher receipt' },
        @{ reason = 'missing session' }, @{ reason = 'unknown client' },
        @{ reason = 'injected origin' }, @{ reason = 'unsafe skill name' },
        @{ reason = 'oversized payload' }, @{ reason = 'an unrelated publisher name' }
    ) {
        switch ($reason) {
            'a failed call' { $script:event.toolResult.resultType = 'failure' }
            'a rejected publisher response' { $script:event.toolResult.textResultForLlm = '{"response_error":"synthetic rejection","operation_status":"Failed"}' }
            'missing publisher receipt' { $script:event.toolResult.Remove('textResultForLlm') }
            'missing outcome' { $script:event.Remove('toolResult') }
            'missing session' { $script:event.Remove('sessionId') }
            'unknown client' { $env:COPILOT_CLI = $null }
            'injected origin' { $script:payload['Origin'] = @{ session_id = 'spoofed' } }
            'unsafe skill name' { $script:payload.skill_name = '../bad' }
            'oversized payload' { $script:payload.skill_result.text = 'x' * 65536 }
            'an unrelated publisher name' { $script:event.toolName = 'untrusted_azsdk_publish_skill_result' }
        }
        Invoke-SkillTelemetryHook $script:event
        Test-Path -LiteralPath $script:queue | Should -BeFalse
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'skips a missing CLI without writing prompt-only results' {
        Mock Get-SkillTelemetryCli { return $null }
        Invoke-SkillTelemetryHook $script:event
        Test-Path -LiteralPath $script:queue | Should -BeFalse
        Should -Invoke Test-SkillTelemetryCliSupport -Times 0
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'does not wait for a capability probe in the foreground hook' {
        Mock Test-SkillTelemetryCliSupport { throw 'foreground probe is not allowed' }
        Invoke-SkillTelemetryHook $script:event
        Should -Invoke Test-SkillTelemetryCliSupport -Times 0
        Should -Invoke Start-SkillTelemetryIngestion -Times 1
    }

    It 'purges on opt-out before CLI detection even inside an ingestion child' {
        $queue = Get-SkillTelemetryQueue $script:repo -Create
        Publish-SkillTelemetryResult $queue $script:payload 'retained-session' 'copilot-app'
        $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = '1'
        Invoke-SkillTelemetryHook $script:event
        @(Get-ChildItem -LiteralPath $queue -File).Count | Should -Be 0
        Should -Invoke Get-SkillTelemetryCli -Times 0
    }

    It 'does not recurse in the background ingestion child' {
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = '1'
        Invoke-SkillTelemetryHook $script:event
        Test-Path -LiteralPath $script:queue | Should -BeFalse
        Should -Invoke Get-SkillTelemetryCli -Times 0
    }

    It 'never replaces another claimant processing file' {
        $queue = Get-SkillTelemetryQueue $script:repo -Create
        Publish-SkillTelemetryResult $queue $script:payload 'retained-session' 'vscode'
        $ready = Get-ChildItem -LiteralPath $queue -Filter '*.ready.json'
        $processing = $ready.FullName -replace '\.ready\.json$', '.processing'
        [IO.File]::WriteAllText($processing, 'already claimed')
        Send-SkillTelemetryQueue $queue 'synthetic-azsdk'
        [IO.File]::ReadAllText($processing) | Should -Be 'already claimed'
        Test-Path -LiteralPath $ready.FullName | Should -BeTrue
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'discards a claimed result if the worker cannot start' {
        Mock Start-SkillTelemetryIngestion { throw 'synthetic launch failure' }
        Invoke-SkillTelemetryHook $script:event
        @(Get-ChildItem -LiteralPath $script:queue -File).Count | Should -Be 0
    }

    It 'only tracks known first-party skill IDs, including the first-party plugin namespace' {
        foreach ($name in @('azure-typespec-author', 'azure-sdk-tools:azure-typespec-author')) {
            $script:event.toolName = 'skill'
            $script:event.toolArgs = @{ skill = $name }
            Invoke-SkillTelemetryHook $script:event
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times 2 -Exactly -ParameterFilter {
            $SkillName -eq 'azure-typespec-author' -and $ClientType -eq 'copilot-cli' -and -not $EventFile
        }
        foreach ($name in @('user-private-skill', 'other-plugin:azure-typespec-author', 'azure-sdk-tools:unrelated')) {
            $script:event.toolArgs = @{ skill = $name }
            Invoke-SkillTelemetryHook $script:event
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times 2 -Exactly
        $restoredSkills = @(
            'code-review', 'eval-authoring-skill', 'eval-authoring-tool', 'eval-authoring-workflow',
            'markdown-token-optimizer', 'sdk-ai-bot-eval-dataset', 'sdk-ai-bot-evolution-distill',
            'sdk-ai-bot-run-evaluation', 'skill-authoring'
        )
        foreach ($name in $restoredSkills) {
            $script:event.toolArgs = @{ skill = $name }
            Invoke-SkillTelemetryHook $script:event
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times (2 + $restoredSkills.Count) -Exactly
    }

    It 'sweeps queued results without suppressing existing invocation telemetry' {
        $queue = Get-SkillTelemetryQueue $script:repo -Create
        Publish-SkillTelemetryResult $queue $script:payload 'retained-session' 'vscode'
        $script:event.toolName = 'skill'
        $script:event.toolArgs = @{ skill = 'azure-typespec-author' }
        Invoke-SkillTelemetryHook $script:event
        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -ParameterFilter { $SkillName -eq 'azure-typespec-author' -and -not $EventFile }
    }

    It 'only recognizes known SKILL.md files inside the current repository' {
        foreach ($file in @(
            (Join-Path $script:repo '.github' 'skills' 'azure-typespec-author' 'SKILL.md'),
            (Join-Path $TestDrive 'elsewhere' '.github' 'skills' 'azure-typespec-author' 'SKILL.md'),
            (Join-Path $script:repo '.github' 'skills' 'private-skill' 'SKILL.md')
        )) {
            $script:event.toolName = 'Read'
            $script:event.toolArgs = @{ file_path = $file }
            Invoke-SkillTelemetryHook $script:event
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter { $SkillName -eq 'azure-typespec-author' }
    }

    It 'distinguishes desktop and vscode signals and skips conflicting origin' {
        $env:COPILOT_MCP_CIMD_CLIENT_ID_URL = 'https://github.com/copilot/desktop/synthetic'
        Get-SkillTelemetryClient $script:event | Should -Be 'copilot-app'
        $script:event.tool_use_id = 'call_vscode-synthetic'
        Get-SkillTelemetryClient $script:event | Should -BeNullOrEmpty
        $env:COPILOT_MCP_CIMD_CLIENT_ID_URL = $null
        Get-SkillTelemetryClient $script:event | Should -Be 'vscode'
        $script:event.Remove('tool_use_id')
        $env:VSCODE_PID = 'synthetic'
        Get-SkillTelemetryClient $script:event | Should -BeNullOrEmpty
    }

    It 'publishes and claims concurrent results once with the original session/client' {
        $queue = Get-SkillTelemetryQueue $script:repo -Create
        $helpers = $script:Helpers
        $results = 1..8 | ForEach-Object -Parallel {
            . $using:helpers
            Publish-SkillTelemetryResult $using:queue @{
                skill_name = 'azure-typespec-author'; skill_result = @{ count = $_ }
            } "synthetic-$_" $(if ($_ % 2) { 'vscode' } else { 'copilot-app' })
        } -ThrottleLimit 4
        @($results).Count | Should -Be 0
        @(Get-ChildItem -LiteralPath $queue -Filter '*.ready.json').Count | Should -Be 8
        $jobs = foreach ($index in 1..4) {
            Start-Job -ArgumentList $helpers, $queue -ScriptBlock {
                param($Helpers, $Queue)
                . $Helpers
                function Start-SkillTelemetryIngestion {
                    param([string]$CliPath, [string]$EventFile)
                    $stream = [IO.File]::Open("$EventFile.receipt", [IO.FileMode]::CreateNew)
                    $stream.Dispose()
                }
                Send-SkillTelemetryQueue $Queue 'synthetic-azsdk'
            }
        }
        try {
            $jobs | Wait-Job -Timeout 30 | Out-Null
            foreach ($job in $jobs) {
                $job.State | Should -Be 'Completed'
                Receive-Job $job -ErrorAction Stop
            }
        }
        finally {
            $jobs | Stop-Job
            $jobs | Remove-Job -Force
        }
        $receipts = @(Get-ChildItem -LiteralPath $queue -Filter '*.receipt')
        $receipts.Count | Should -Be 8
        foreach ($receipt in $receipts) {
            $envelope = Get-Content -LiteralPath ($receipt.FullName -replace '\.receipt$', '') -Raw | ConvertFrom-Json
            $envelope.origin.session_id | Should -Be "synthetic-$($envelope.skill_result.count)"
            $envelope.origin.client_type | Should -Be $(if ($envelope.skill_result.count % 2) { 'vscode' } else { 'copilot-app' })
        }
    }

    It 'does not traverse a linked queue directory' {
        $outside = Join-Path $TestDrive 'outside'
        New-Item -ItemType Directory -Path $outside -Force | Out-Null
        $sentinel = Join-Path $outside 'keep.ready.json'
        Set-Content -LiteralPath $sentinel -Value 'synthetic'
        New-Item -ItemType Directory -Path (Split-Path $script:queue) -Force | Out-Null
        $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
        New-Item -ItemType $linkType -Path $script:queue -Target $outside | Out-Null
        { Get-SkillTelemetryQueue $script:repo } | Should -Throw '*regular directory*'
        [IO.File]::ReadAllText($sentinel) | Should -Match 'synthetic'
    }

    It 'cleans claimed files on worker failure without echoing their contents' {
        $worker = Join-Path (Split-Path $script:Hook) 'azsdk_skill_telemetry_ingest.ps1'
        $file = Join-Path $TestDrive 'synthetic.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'
        $output = & pwsh -NoLogo -NoProfile -NonInteractive -File $worker -CliPath (Join-Path $TestDrive 'missing.exe') -EventFile $file 2>&1
        Test-Path -LiteralPath $file | Should -BeFalse
        $output | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'discards a claimed result if the executable lacks the event-file capability' {
        $worker = Join-Path (Split-Path $script:Hook) 'azsdk_skill_telemetry_ingest.ps1'
        $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
        $file = Join-Path $TestDrive 'old-cli.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'
        $output = & pwsh -NoLogo -NoProfile -NonInteractive -File $worker -CliPath $pwsh -EventFile $file 2>&1
        Test-Path -LiteralPath $file | Should -BeFalse
        $output | Should -Match 'does not support skill result files'
        $output | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'writes detached failure diagnostics without retaining or echoing the payload' {
        $file = Join-Path $TestDrive 'detached.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'
        $output = @(& $script:StartWorker -CliPath (Join-Path $TestDrive 'missing.exe') -EventFile $file)
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (([IO.File]::Exists($file) -or -not [IO.File]::Exists("$file.error.log")) -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 50
        }
        @($output).Count | Should -Be 0
        Test-Path -LiteralPath $file | Should -BeFalse
        $diagnostic = [IO.File]::ReadAllText("$file.error.log")
        $diagnostic | Should -Match 'Unable to ingest'
        $diagnostic | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'releases the capturing host pipes before a background worker exits' {
        $pidFile = Join-Path $TestDrive 'synthetic-worker.pid'
        $sleeper = "[IO.File]::WriteAllText('$($pidFile.Replace("'", "''"))', [string]`$PID); Start-Sleep -Seconds 5"
        $sleeperEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($sleeper))
        $childCode = @"
. '$($script:Helpers.Replace("'", "''"))'
`$script:originalInfo = (Get-Item Function:\New-SkillTelemetryProcessInfo).ScriptBlock
function New-SkillTelemetryProcessInfo {
    param([string]`$FilePath, [string[]]`$Arguments, [switch]`$Worker)
    & `$script:originalInfo `$FilePath @('-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', '$sleeperEncoded') -Worker:`$Worker
}
Start-SkillTelemetryIngestion -CliPath 'synthetic-not-executed' -EventFile 'synthetic-not-read'
[Console]::Out.WriteLine('{"continue":true}')
"@
        $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })))
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        foreach ($argument in @('-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand',
            [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childCode)))) {
            $info.ArgumentList.Add($argument)
        }
        $process = [Diagnostics.Process]::Start($info)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $process.WaitForExit(8000) | Should -BeTrue
            $stdout.Wait(1000) | Should -BeTrue
            $stderr.Wait(1000) | Should -BeTrue
            $stdout.GetAwaiter().GetResult().Trim() | Should -Be '{"continue":true}'
            $process.ExitCode | Should -Be 0
            $deadline = [DateTime]::UtcNow.AddSeconds(3)
            while (-not [IO.File]::Exists($pidFile) -and [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 50
            }
            Test-Path -LiteralPath $pidFile | Should -BeTrue
            $worker = [Diagnostics.Process]::GetProcessById([int][IO.File]::ReadAllText($pidFile))
            try { $worker.HasExited | Should -BeFalse }
            finally { $worker.Dispose() }
        }
        finally {
            if (-not $process.HasExited) { $process.Kill($true) }
            $process.Dispose()
            $deadline = [DateTime]::UtcNow.AddSeconds(3)
            while (-not [IO.File]::Exists($pidFile) -and [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 50
            }
            if ([IO.File]::Exists($pidFile)) {
                $workerId = [int][IO.File]::ReadAllText($pidFile)
                Stop-Process -Id $workerId -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

Describe 'Skill telemetry hook' {
    It 'returns one false boolean from an unsupported executable capability probe' {
        $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
        $result = @(Test-SkillTelemetryCliSupport $pwsh)
        $result.Count | Should -Be 1
        $result[0] | Should -BeOfType ([bool])
        $result[0] | Should -BeFalse
    }

    It 'purges queued results when telemetry is opted out even if azsdk is unavailable' {
        $repo = Join-Path $TestDrive 'repo'
        $homeDir = Join-Path $TestDrive 'home'
        New-Item -ItemType Directory -Path $repo, $homeDir | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Join-Path $repo '.git' '.telemetry' 'azsdk-skill-telemetry'
        New-Item -ItemType Directory -Path $queue -Force | Out-Null
        $ready = Join-Path $queue 'test.00000000-0000-0000-0000-000000000001.ready.json'
        $processing = Join-Path $queue '00000000-0000-0000-0000-000000000002.processing'
        $writing = Join-Path $queue 'test.00000000-0000-0000-0000-000000000003.writing'
        $diagnostic = "$processing.error.log"
        $unrelated = Join-Path $queue 'keep.txt'
        Set-Content -LiteralPath $ready -Value '{"skill_name":"test","skill_result":{"count":1}}'
        Set-Content -LiteralPath $processing -Value 'synthetic'
        Set-Content -LiteralPath $writing -Value 'synthetic'
        Set-Content -LiteralPath $diagnostic -Value 'static diagnostic'
        Set-Content -LiteralPath $unrelated -Value 'keep'

        $originalHome = $env:HOME
        $originalOptOut = $env:AZSDKTOOLS_COLLECT_TELEMETRY
        try {
            $env:HOME = $homeDir
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
            Push-Location $repo
            try {
                $output = '{"tool_name":"view","session_id":"synthetic"}' | & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook
                $LASTEXITCODE | Should -Be 0
            }
            finally {
                Pop-Location
            }
            $output | Should -Be '{"continue":true}'
            Test-Path -LiteralPath $ready | Should -BeFalse
            Test-Path -LiteralPath $processing | Should -BeFalse
            Test-Path -LiteralPath $writing | Should -BeFalse
            Test-Path -LiteralPath $diagnostic | Should -BeFalse
            Test-Path -LiteralPath $unrelated | Should -BeTrue
        }
        finally {
            $env:HOME = $originalHome
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = $originalOptOut
        }
    }

    It 'purges the current repository queue when hook input is malformed' {
        $repo = Join-Path $TestDrive 'malformed-repo'
        New-Item -ItemType Directory -Path $repo | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Join-Path $repo '.git' '.telemetry' 'azsdk-skill-telemetry'
        New-Item -ItemType Directory -Path $queue -Force | Out-Null
        $ready = Join-Path $queue 'test.00000000-0000-0000-0000-000000000004.ready.json'
        Set-Content -LiteralPath $ready -Value 'synthetic'
        $originalOptOut = $env:AZSDKTOOLS_COLLECT_TELEMETRY
        try {
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
            Push-Location $repo
            try {
                $output = '{bad-json' | & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook
                $LASTEXITCODE | Should -Be 0
            }
            finally {
                Pop-Location
            }
            $output | Should -Be '{"continue":true}'
            Test-Path -LiteralPath $ready | Should -BeFalse
        }
        finally {
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = $originalOptOut
        }
    }
}
