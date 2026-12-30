BeforeAll {
    $script:Hook = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'azsdk_tool_telemetry.ps1'
    $script:Helpers = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'Helpers' 'SkillTelemetry-Helpers.ps1'
    . $script:Helpers
    $script:StartIngestion = (Get-Item Function:\Start-SkillTelemetryIngestion).ScriptBlock
    $script:StartWorker = $script:StartIngestion
}

Describe 'Skill telemetry publisher integration' {
    BeforeEach {
        $script:savedPublisherEnvironment = @{}
        foreach ($name in @(
            'AZSDKTOOLS_COLLECT_TELEMETRY',
            'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION',
            'COPILOT_MCP_CIMD_CLIENT_ID_URL',
            'COPILOT_CLI',
            'VSCODE_PID',
            'TERM_PROGRAM'
        )) {
            $script:savedPublisherEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:COPILOT_CLI = '1'
        $script:publisherRepo = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $script:publisherRepo | Out-Null
        & git -C $script:publisherRepo init --quiet
        $LASTEXITCODE | Should -Be 0
        $script:publisherQueue = Join-Path $script:publisherRepo '.git' '.telemetry' 'azsdk-skill-telemetry'
        $script:publisherPayload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ count = 1 }
        }
        $script:publisherEvent = @{
            cwd = $script:publisherRepo
            sessionId = 'synthetic-origin'
            toolName = 'azsdk_publish_skill_result'
            toolArgs = @{ payload = $script:publisherPayload }
            toolResult = @{
                resultType = 'success'
                textResultForLlm = '{"result":{"accepted":true},"operation_status":"Succeeded"}'
            }
        }
        $script:publishedEnvelopes = [Collections.Generic.List[object]]::new()
        Mock Get-SkillTelemetryCli { return 'synthetic-azsdk' }
        Mock Test-SkillTelemetryCliSupport { throw 'foreground probe is not allowed' }
        Mock Start-SkillTelemetryIngestion {
            param($CliPath, $EventFile, $ClientType, $SessionId, $SkillName)
            if ($EventFile) {
                $script:publishedEnvelopes.Add(
                    (Get-Content -LiteralPath $EventFile -Raw | ConvertFrom-Json -AsHashtable)
                )
            }
        }
    }

    AfterEach {
        foreach ($name in $script:savedPublisherEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable(
                $name,
                $script:savedPublisherEnvironment[$name]
            )
        }
    }

    It 'binds each successful <format> publisher call to its original session and client' -ForEach @(
        @{
            format = 'camelCase'
            toolName = 'azsdk_publish_skill_result'
        },
        @{
            format = 'snake_case'
            toolName = 'mcp__azure-sdk-mcp__azsdk_publish_skill_result'
        }
    ) {
        if ($format -eq 'snake_case') {
            $script:publisherEvent = @{
                cwd = $script:publisherRepo
                session_id = 'synthetic-origin'
                tool_name = $toolName
                tool_input = (@{ payload = $script:publisherPayload } |
                    ConvertTo-Json -Depth 10 -Compress)
                tool_result = @{
                    result_type = 'success'
                    text_result_for_llm = '{"content":[{"type":"text","text":"{\"structuredContent\":{\"result\":{\"accepted\":true}}}"}]}'
                }
                tool_use_id = 'call_vscode-synthetic'
            }
        }
        else {
            $script:publisherEvent.toolName = $toolName
        }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        $script:publishedEnvelopes.Count | Should -Be 1
        $script:publishedEnvelopes[0].origin.session_id | Should -Be 'synthetic-origin'
        $script:publishedEnvelopes[0].origin.client_type |
            Should -Be $(if ($format -eq 'snake_case') { 'vscode' } else { 'copilot-cli' })
        $script:publishedEnvelopes[0].skill_result.count | Should -Be 1
        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter {
            $EventFile -like '*.processing' -and
            -not $ClientType -and
            -not $SessionId -and
            -not $SkillName
        }
        Should -Invoke Test-SkillTelemetryCliSupport -Times 0
        @(Get-ChildItem -LiteralPath $script:publisherQueue -Filter '*.ready.json').Count |
            Should -Be 0
        @(Get-ChildItem -LiteralPath $script:publisherQueue -Filter '*.writing').Count |
            Should -Be 0
    }

    It 'recognizes only the supported publisher identities' {
        foreach ($name in @(
            'azsdk_publish_skill_result',
            'azure-sdk-mcp-azsdk_publish_skill_result',
            'azure-sdk-mcp.azsdk_publish_skill_result',
            'mcp_azure-sdk_azsdk_publish_skill_result',
            'mcp_azure-sdk-mcp_azsdk_publish_skill_result',
            'mcp__azure-sdk-mcp__azsdk_publish_skill_result'
        )) {
            $script:publisherEvent.toolName = $name
            Invoke-SkillTelemetryHook -InputData $script:publisherEvent
        }

        $script:publishedEnvelopes.Count | Should -Be 6

        $script:publisherEvent.toolName = 'untrusted_azsdk_publish_skill_result'
        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        $script:publishedEnvelopes.Count | Should -Be 6
    }

    It 'rejects failed, missing, or negative publisher receipts' -ForEach @(
        @{ reason = 'failed outcome' },
        @{ reason = 'missing outcome' },
        @{ reason = 'missing receipt' },
        @{ reason = 'isError' },
        @{ reason = 'response_error' },
        @{ reason = 'Failed operation' },
        @{ reason = 'negative acceptance' },
        @{ reason = 'receipt beyond the depth bound' }
    ) {
        switch ($reason) {
            'failed outcome' {
                $script:publisherEvent.toolResult.resultType = 'failure'
            }
            'missing outcome' {
                $script:publisherEvent.Remove('toolResult')
            }
            'missing receipt' {
                $script:publisherEvent.toolResult.Remove('textResultForLlm')
            }
            'isError' {
                $script:publisherEvent.toolResult.textResultForLlm =
                    '{"isError":true,"result":{"accepted":true}}'
            }
            'response_error' {
                $script:publisherEvent.toolResult.textResultForLlm =
                    '{"response_error":"synthetic","result":{"accepted":true}}'
            }
            'Failed operation' {
                $script:publisherEvent.toolResult.textResultForLlm =
                    '{"operation_status":"Failed","result":{"accepted":true}}'
            }
            'negative acceptance' {
                $script:publisherEvent.toolResult.textResultForLlm =
                    '{"result":{"accepted":false}}'
            }
            'receipt beyond the depth bound' {
                $receipt = @{ result = @{ accepted = $true } }
                foreach ($index in 1..6) {
                    $receipt = @{ structuredContent = $receipt }
                }
                $script:publisherEvent.toolResult.textResultForLlm =
                    ($receipt | ConvertTo-Json -Depth 16 -Compress)
            }
        }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent 2>$null

        Test-Path -LiteralPath $script:publisherQueue | Should -BeFalse
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'requires a valid and unambiguous publisher origin' -ForEach @(
        @{ reason = 'missing session' },
        @{ reason = 'invalid session' },
        @{ reason = 'unknown client' },
        @{ reason = 'conflicting client signals' }
    ) {
        switch ($reason) {
            'missing session' {
                $script:publisherEvent.Remove('sessionId')
            }
            'invalid session' {
                $script:publisherEvent.sessionId = '../synthetic'
            }
            'unknown client' {
                $env:COPILOT_CLI = $null
            }
            'conflicting client signals' {
                $env:COPILOT_MCP_CIMD_CLIENT_ID_URL =
                    'https://github.com/copilot/desktop/synthetic'
                $script:publisherEvent.tool_use_id = 'call_vscode-synthetic'
            }
        }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent 2>$null

        Test-Path -LiteralPath $script:publisherQueue | Should -BeFalse
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'rejects unsafe, oversized, or reserved publisher payloads' -ForEach @(
        @{ reason = 'unsafe skill name' },
        @{ reason = 'non-object result' },
        @{ reason = 'reserved origin' },
        @{ reason = 'reserved session' },
        @{ reason = 'oversized payload' }
    ) {
        switch ($reason) {
            'unsafe skill name' {
                $script:publisherPayload.skill_name = '../bad'
            }
            'non-object result' {
                $script:publisherPayload.skill_result = 'invalid'
            }
            'reserved origin' {
                $script:publisherPayload.Origin = @{ session_id = 'spoofed' }
            }
            'reserved session' {
                $script:publisherPayload.Session_Id = 'spoofed'
            }
            'oversized payload' {
                $script:publisherPayload.skill_result.text = 'x' * 65536
            }
        }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent 2>$null

        Test-Path -LiteralPath $script:publisherQueue | Should -BeFalse
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'skips a missing CLI without writing publisher results' {
        Mock Get-SkillTelemetryCli { return $null }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        Test-Path -LiteralPath $script:publisherQueue | Should -BeFalse
        Should -Invoke Test-SkillTelemetryCliSupport -Times 0
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'preserves stored origin when another session sweeps a queued result' {
        $queue = Get-SkillTelemetryQueue -WorkingDirectory $script:publisherRepo -Create
        Publish-SkillTelemetryResult `
            -Queue $queue `
            -Payload $script:publisherPayload `
            -SessionId 'original-session' `
            -ClientType 'vscode'
        $script:publisherEvent.toolName = 'apply_patch'
        $script:publisherEvent.sessionId = 'different-session'
        $script:publisherEvent.toolArgs = @{}

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        $script:publishedEnvelopes.Count | Should -Be 1
        $script:publishedEnvelopes[0].origin.session_id | Should -Be 'original-session'
        $script:publishedEnvelopes[0].origin.client_type | Should -Be 'vscode'
    }

    It 'sweeps queued results without suppressing invocation telemetry' {
        $queue = Get-SkillTelemetryQueue -WorkingDirectory $script:publisherRepo -Create
        Publish-SkillTelemetryResult `
            -Queue $queue `
            -Payload $script:publisherPayload `
            -SessionId 'original-session' `
            -ClientType 'vscode'
        $script:publisherEvent.toolName = 'skill'
        $script:publisherEvent.toolArgs = @{ skill = 'azure-typespec-author' }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -ParameterFilter {
            $EventFile -like '*.processing'
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -ParameterFilter {
            $SkillName -eq 'azure-typespec-author' -and -not $EventFile
        }
    }

    It 'returns after publisher handling so invocation telemetry is not duplicated' {
        $script:publisherEvent.toolArgs = @{
            payload = $script:publisherPayload
            skill = 'azure-typespec-author'
        }

        Invoke-SkillTelemetryHook -InputData $script:publisherEvent

        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter {
            $EventFile -like '*.processing'
        }
        Should -Invoke Start-SkillTelemetryIngestion -Times 0 -ParameterFilter {
            $SkillName
        }
    }
}

Describe 'Skill telemetry invocation hook' {
    BeforeEach {
        $script:savedEnvironment = @{}
        foreach ($name in @(
            'AZSDKTOOLS_COLLECT_TELEMETRY',
            'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION',
            'COPILOT_MCP_CIMD_CLIENT_ID_URL',
            'COPILOT_CLI',
            'VSCODE_PID',
            'TERM_PROGRAM'
        )) {
            $script:savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:COPILOT_CLI = '1'
        $script:repo = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $script:repo | Out-Null
        & git -C $script:repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $script:event = @{
            cwd = $script:repo
            sessionId = 'synthetic-session'
            toolName = 'skill'
            toolArgs = @{ skill = 'azure-typespec-author' }
        }
        Mock Get-SkillTelemetryCli { return 'synthetic-azsdk' }
        Mock Start-SkillTelemetryIngestion
    }

    AfterEach {
        foreach ($name in $script:savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $script:savedEnvironment[$name])
        }
    }

    It 'normalizes camelCase and snake_case hook input' -ForEach @(
        @{ format = 'camelCase' },
        @{ format = 'snake_case' }
    ) {
        if ($format -eq 'snake_case') {
            $script:event = @{
                cwd = $script:repo
                session_id = 'synthetic-session'
                tool_name = 'skill'
                tool_input = '{"skill":"azure-typespec-author"}'
                tool_use_id = 'call_vscode-synthetic'
            }
        }

        $inputData = ConvertTo-SkillTelemetryObject ($script:event | ConvertTo-Json -Depth 10 -Compress)
        Invoke-SkillTelemetryHook -InputData $inputData

        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter {
            $CliPath -eq 'synthetic-azsdk' -and
            $ClientType -eq $(if ($format -eq 'snake_case') { 'vscode' } else { 'copilot-cli' }) -and
            $SessionId -eq 'synthetic-session' -and
            $SkillName -eq 'azure-typespec-author'
        }
    }

    It 'only tracks exact first-party skill and plugin identifiers' {
        foreach ($name in @(
            'azsdk-common-typespec-naming',
            'azure-sdk-tools:azsdk-common-typespec-naming'
        )) {
            $script:event.toolArgs = @{ skill = $name }
            Invoke-SkillTelemetryHook -InputData $script:event
        }
        foreach ($name in @(
            'user-private-skill',
            'other-plugin:azsdk-common-typespec-naming',
            'azure-sdk-tools:unrelated',
            'Azsdk-Common-Typespec-Naming'
        )) {
            $script:event.toolArgs = @{ skill = $name }
            Invoke-SkillTelemetryHook -InputData $script:event
        }

        Should -Invoke Start-SkillTelemetryIngestion -Times 2 -Exactly -ParameterFilter {
            $SkillName -eq 'azsdk-common-typespec-naming'
        }
    }

    It 'only tracks exact first-party SKILL.md paths in the current repository' {
        foreach ($file in @(
            (Join-Path $script:repo '.github' 'skills' 'azure-typespec-author' 'SKILL.md'),
            (Join-Path $TestDrive 'elsewhere' '.github' 'skills' 'azure-typespec-author' 'SKILL.md'),
            (Join-Path $script:repo '.github' 'skills' 'private-skill' 'SKILL.md'),
            (Join-Path $script:repo '.github' 'skills' 'azure-typespec-author' 'skill.md')
        )) {
            $script:event.toolName = 'Read'
            $script:event.toolArgs = @{ file_path = $file }
            Invoke-SkillTelemetryHook -InputData $script:event
        }

        Should -Invoke Start-SkillTelemetryIngestion -Times 1 -Exactly -ParameterFilter {
            $SkillName -eq 'azure-typespec-author'
        }
    }

    It 'identifies only unambiguous supported clients' {
        Get-SkillTelemetryClient -InputData $script:event | Should -Be 'copilot-cli'

        $env:COPILOT_CLI = $null
        $script:event.tool_use_id = 'call_vscode-synthetic'
        Get-SkillTelemetryClient -InputData $script:event | Should -Be 'vscode'

        $script:event.Remove('tool_use_id')
        $env:COPILOT_MCP_CIMD_CLIENT_ID_URL = 'https://github.com/copilot/desktop/synthetic'
        Get-SkillTelemetryClient -InputData $script:event | Should -Be 'copilot-app'

        $script:event.tool_use_id = 'call_vscode-synthetic'
        Get-SkillTelemetryClient -InputData $script:event | Should -BeNullOrEmpty

        $env:COPILOT_MCP_CIMD_CLIENT_ID_URL = $null
        $script:event.Remove('tool_use_id')
        $env:VSCODE_PID = 'synthetic'
        $env:COPILOT_CLI = '1'
        Get-SkillTelemetryClient -InputData $script:event | Should -BeNullOrEmpty
    }

    It 'requires a valid session and complete invocation origin' -ForEach @(
        @{ reason = 'missing session' },
        @{ reason = 'invalid session' },
        @{ reason = 'unknown client' },
        @{ reason = 'missing CLI' }
    ) {
        switch ($reason) {
            'missing session' { $script:event.Remove('sessionId') }
            'invalid session' { $script:event.sessionId = '../secret' }
            'unknown client' { $env:COPILOT_CLI = $null }
            'missing CLI' { Mock Get-SkillTelemetryCli { return $null } }
        }

        Invoke-SkillTelemetryHook -InputData $script:event

        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'skips opted-out and reentrant invocations' -ForEach @(
        @{ guard = 'AZSDKTOOLS_COLLECT_TELEMETRY'; value = 'false' },
        @{ guard = 'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION'; value = '1' }
    ) {
        [Environment]::SetEnvironmentVariable($guard, $value)

        Invoke-SkillTelemetryHook -InputData $script:event

        Should -Invoke Get-SkillTelemetryCli -Times 0
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'launches the detached invocation worker with the complete existing CLI contract' {
        $script:capturedWorkerArguments = $null
        $originalProcessInfo = (Get-Item Function:\New-SkillTelemetryProcessInfo).ScriptBlock
        try {
            function New-SkillTelemetryProcessInfo {
                param([string]$FilePath, [string[]]$Arguments, [switch]$Worker)

                $script:capturedWorkerArguments = @($Arguments)
                $info = [Diagnostics.ProcessStartInfo]::new()
                $info.FileName = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
                $info.UseShellExecute = $false
                foreach ($argument in @('-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'exit 0')) {
                    $info.ArgumentList.Add($argument)
                }
                return $info
            }

            & $script:StartIngestion `
                -CliPath 'synthetic-azsdk' `
                -ClientType 'copilot-app' `
                -SessionId 'synthetic-session' `
                -SkillName 'azure-typespec-author'
        }
        finally {
            Set-Item Function:\New-SkillTelemetryProcessInfo $originalProcessInfo
        }

        $worker = [IO.Path]::GetFullPath((Join-Path (Split-Path $script:Hook) 'azsdk_skill_telemetry_ingest.ps1'))
        $script:capturedWorkerArguments[5] = [IO.Path]::GetFullPath($script:capturedWorkerArguments[5])
        $script:capturedWorkerArguments[0..3] | Should -Be @(
            '-NoLogo', '-NoProfile', '-NonInteractive', '-CommandWithArgs'
        )
        $script:capturedWorkerArguments[4] | Should -Match 'Unable to start skill telemetry ingestion'
        $script:capturedWorkerArguments[5..($script:capturedWorkerArguments.Count - 1)] | Should -Be @(
            $worker, '-Detached',
            '-CliPath', 'synthetic-azsdk',
            '-ClientType', 'copilot-app',
            '-SessionId', 'synthetic-session',
            '-SkillName', 'azure-typespec-author'
        )
        $workerText = Get-Content -LiteralPath $worker -Raw
        $workerText | Should -Match '(?s)''--client-type'', \$ClientType,\s*''--event-type'', ''skill_invocation'',\s*''--session-id'', \$SessionId,\s*''--skill-name'', \$SkillName'
    }
}

Describe 'Skill telemetry result receipt extraction' {
    BeforeEach {
        $script:savedEnvironment = @{}
        foreach ($name in @(
            'AZSDKTOOLS_COLLECT_TELEMETRY',
            'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION',
            'COPILOT_MCP_CIMD_CLIENT_ID_URL',
            'COPILOT_CLI',
            'VSCODE_PID',
            'TERM_PROGRAM'
        )) {
            $script:savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:COPILOT_CLI = '1'
        $script:repo = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $script:repo | Out-Null
        & git -C $script:repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $gitDirectory = @(
            & git -C $script:repo rev-parse --path-format=absolute --git-dir
        )[0]
        $script:submissionDirectory = Join-Path $gitDirectory '.telemetry' 'azsdk-skill-telemetry'
        New-Item -ItemType Directory -Path $script:submissionDirectory -Force | Out-Null
        $script:token = [guid]::NewGuid().ToString('D')
        $script:submittedPath = Join-Path $script:submissionDirectory "$script:token.submitted.json"
        Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
            '{"skill_name":"azure-typespec-author","skill_result":{"count":1}}'
        )
        $script:receipt = (
            @{ azsdk_skill_result = @{ token = $script:token } } |
                ConvertTo-Json -Compress
        )
        $script:event = @{
            cwd = $script:repo
            sessionId = 'synthetic-session'
            toolName = 'powershell'
            toolResult = @{
                resultType = 'success'
                textResultForLlm = $script:receipt
            }
        }
        Mock Start-SkillTelemetryIngestion
    }

    AfterEach {
        foreach ($name in $script:savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $script:savedEnvironment[$name])
        }
    }

    It 'extracts a successful <format> script receipt and binds its exact origin' -ForEach @(
        @{ format = 'camelCase' },
        @{ format = 'snake_case' }
    ) {
        if ($format -eq 'snake_case') {
            $script:event = @{
                cwd = $script:repo
                session_id = 'synthetic-session'
                tool_name = 'run_in_terminal'
                tool_result = @{
                    result_type = 'success'
                    text_result_for_llm = $script:receipt
                }
                tool_use_id = 'call_vscode-synthetic'
            }
        }

        $submission = Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $script:event.cwd

        $submission.token | Should -Be $script:token
        $submission.submitted_path | Should -Be (Get-Item $script:submittedPath).FullName
        $submission.session_id | Should -Be 'synthetic-session'
        $submission.client_type |
            Should -Be $(if ($format -eq 'snake_case') { 'vscode' } else { 'copilot-cli' })
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'rejects <reason> without treating arbitrary output as telemetry' -ForEach @(
        @{ reason = 'a failed tool result' },
        @{ reason = 'an unsupported tool' },
        @{ reason = 'a receipt surrounded by output' },
        @{ reason = 'multiple receipts' },
        @{ reason = 'an extra receipt property' },
        @{ reason = 'an extra token property' },
        @{ reason = 'a noncanonical token' },
        @{ reason = 'a missing submitted file' },
        @{ reason = 'an oversized submitted file' },
        @{ reason = 'a missing session' },
        @{ reason = 'an ambiguous client' }
    ) {
        switch ($reason) {
            'a failed tool result' { $script:event.toolResult.resultType = 'failure' }
            'an unsupported tool' { $script:event.toolName = 'view' }
            'a receipt surrounded by output' {
                $script:event.toolResult.textResultForLlm = "prefix`n$script:receipt"
            }
            'multiple receipts' {
                $script:event.toolResult.textResultForLlm = "$script:receipt`n$script:receipt"
            }
            'an extra receipt property' {
                $script:event.toolResult.textResultForLlm = (
                    @{
                        azsdk_skill_result = @{ token = $script:token }
                        unrelated = $true
                    } | ConvertTo-Json -Compress
                )
            }
            'an extra token property' {
                $script:event.toolResult.textResultForLlm = (
                    @{
                        azsdk_skill_result = @{
                            token = $script:token
                            unrelated = $true
                        }
                    } | ConvertTo-Json -Compress
                )
            }
            'a noncanonical token' {
                $script:event.toolResult.textResultForLlm = (
                    @{ azsdk_skill_result = @{ token = $script:token.ToUpperInvariant() } } |
                        ConvertTo-Json -Compress
                )
            }
            'a missing submitted file' { Remove-Item -LiteralPath $script:submittedPath }
            'an oversized submitted file' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value ('x' * 65537)
            }
            'a missing session' { $script:event.Remove('sessionId') }
            'an ambiguous client' {
                $env:COPILOT_MCP_CIMD_CLIENT_ID_URL = 'https://github.com/copilot/desktop/synthetic'
                $script:event.tool_use_id = 'call_vscode-synthetic'
            }
        }

        Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $script:repo |
            Should -BeNullOrEmpty
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'rejects a submitted path that is not a regular file' {
        Remove-Item -LiteralPath $script:submittedPath
        New-Item -ItemType Directory -Path $script:submittedPath | Out-Null

        Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $script:repo |
            Should -BeNullOrEmpty
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'resolves the submitted file from the current linked worktree Git directory' {
        Set-Content -LiteralPath (Join-Path $script:repo 'initial.txt') -Value 'initial'
        & git -C $script:repo add -- initial.txt
        & git -C $script:repo -c user.name=Test -c user.email=test@example.com `
            commit --quiet -m initial
        $LASTEXITCODE | Should -Be 0
        $worktree = Join-Path $TestDrive 'linked-worktree'
        & git -C $script:repo worktree add --quiet --detach $worktree HEAD
        $LASTEXITCODE | Should -Be 0
        $worktreeGitDirectory = @(
            & git -C $worktree rev-parse --path-format=absolute --git-dir
        )[0]
        $worktreeSubmissionDirectory = Join-Path `
            $worktreeGitDirectory '.telemetry' 'azsdk-skill-telemetry'
        New-Item -ItemType Directory -Path $worktreeSubmissionDirectory -Force | Out-Null
        $worktreeSubmittedPath = Join-Path `
            $worktreeSubmissionDirectory "$script:token.submitted.json"
        Set-Content -LiteralPath $worktreeSubmittedPath -NoNewline -Value '{}'
        $script:event.cwd = $worktree

        $submission = Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $worktree

        $submission.submitted_path | Should -Be (Get-Item $worktreeSubmittedPath).FullName
        $submission.submitted_path | Should -Not -Be (Get-Item $script:submittedPath).FullName
    }

    It 'rejects a linked submission directory without resolving through it' {
        $outside = Join-Path $TestDrive 'outside-submissions'
        New-Item -ItemType Directory -Path $outside | Out-Null
        Set-Content -LiteralPath (Join-Path $outside "$script:token.submitted.json") -Value '{}'
        Remove-Item -LiteralPath $script:submissionDirectory -Recurse
        $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
        New-Item -ItemType $linkType -Path $script:submissionDirectory -Target $outside | Out-Null

        Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $script:repo |
            Should -BeNullOrEmpty
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'does not parse or mutate the staged payload before layer 3 claims it' {
        $stagedContent = 'not-json-private-sentinel'
        Set-Content -LiteralPath $script:submittedPath -NoNewline -Value $stagedContent

        $submission = Get-SkillTelemetrySubmission `
            -InputData $script:event `
            -WorkingDirectory $script:repo

        $submission.submitted_path | Should -Be (Get-Item $script:submittedPath).FullName
        Get-Content -LiteralPath $script:submittedPath -Raw | Should -Be $stagedContent
    }
}

Describe 'Skill telemetry local result binding' {
    BeforeEach {
        $script:savedEnvironment = @{}
        foreach ($name in @(
            'AZSDKTOOLS_COLLECT_TELEMETRY',
            'AZSDKTOOLS_SKILL_TELEMETRY_INGESTION',
            'COPILOT_MCP_CIMD_CLIENT_ID_URL',
            'COPILOT_CLI',
            'VSCODE_PID',
            'TERM_PROGRAM'
        )) {
            $script:savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:COPILOT_CLI = '1'
        $script:repo = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $script:repo | Out-Null
        & git -C $script:repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $script:queue = Get-SkillTelemetryQueue $script:repo -Create
        $script:token = [guid]::NewGuid().ToString('D')
        $script:submittedPath = Join-Path $script:queue "$script:token.submitted.json"
        $script:payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ count = 1; note = 'synthetic-private-value' }
        }
        Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
            $script:payload | ConvertTo-Json -Depth 10 -Compress
        )
        $script:submission = [ordered]@{
            token = $script:token
            submitted_path = $script:submittedPath
            session_id = 'synthetic-session'
            client_type = 'copilot-cli'
        }
        $receipt = @{
            azsdk_skill_result = @{ token = $script:token }
        } | ConvertTo-Json -Compress
        $script:event = @{
            cwd = $script:repo
            sessionId = 'synthetic-session'
            toolName = 'powershell'
            toolResult = @{
                resultType = 'success'
                textResultForLlm = $receipt
            }
        }
        Mock Get-SkillTelemetryCli { throw 'result binding must not depend on the CLI' }
        Mock Start-SkillTelemetryIngestion
    }

    AfterEach {
        foreach ($name in $script:savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $script:savedEnvironment[$name])
        }
    }

    It 'claims the exact receipt submission and atomically publishes trusted origin' {
        Invoke-SkillTelemetryHook -InputData $script:event

        $ready = Join-Path $script:queue "$script:token.ready.json"
        $envelope = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json -AsHashtable
        $envelope['skill_name'] | Should -Be 'azure-typespec-author'
        $envelope['skill_result']['note'] | Should -Be 'synthetic-private-value'
        $envelope['origin']['session_id'] | Should -Be 'synthetic-session'
        $envelope['origin']['client_type'] | Should -Be 'copilot-cli'
        Test-Path -LiteralPath $script:submittedPath | Should -BeFalse
        @(Get-ChildItem -LiteralPath $script:queue -Filter "$script:token.*").Count |
            Should -Be 1
        Should -Invoke Get-SkillTelemetryCli -Times 0
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'allows only one concurrent hook to bind an origin to one token' {
        $helpers = $script:Helpers
        $jobs = foreach ($index in 1..8) {
            Start-Job -ArgumentList $helpers, $script:token, $script:submittedPath, $index -ScriptBlock {
                param($Helpers, $Token, $SubmittedPath, $Index)
                . $Helpers
                Publish-SkillTelemetryResult -Submission ([ordered]@{
                    token = $Token
                    submitted_path = $SubmittedPath
                    session_id = "synthetic-$Index"
                    client_type = 'copilot-cli'
                })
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

        $ready = @(Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json')
        $ready.Count | Should -Be 1
        $envelope = Get-Content -LiteralPath $ready[0].FullName -Raw |
            ConvertFrom-Json -AsHashtable
        $envelope['origin']['session_id'] | Should -BeIn (1..8 | ForEach-Object { "synthetic-$_" })
        @(
            Get-ChildItem -LiteralPath $script:queue -File |
                Where-Object Name -Match '\.(submitted\.json|binding|writing)$'
        ).Count | Should -Be 0
    }

    It 'never replaces an existing ready result and cleans its claimed intermediates' {
        $ready = Join-Path $script:queue "$script:token.ready.json"
        [IO.File]::WriteAllText($ready, 'existing-ready')

        { Publish-SkillTelemetryResult -Submission $script:submission } |
            Should -Throw

        [IO.File]::ReadAllText($ready) | Should -Be 'existing-ready'
        Test-Path -LiteralPath $script:submittedPath | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $script:queue "$script:token.binding") |
            Should -BeFalse
        Test-Path -LiteralPath (Join-Path $script:queue "$script:token.writing") |
            Should -BeFalse
    }

    It 'claims once and discards an invalid <reason> without publishing' -ForEach @(
        @{ reason = 'malformed JSON' },
        @{ reason = 'reserved origin' },
        @{ reason = 'unsafe skill name' },
        @{ reason = 'non-object result' },
        @{ reason = 'oversized payload' }
    ) {
        switch ($reason) {
            'malformed JSON' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
                    '{"skill_name":"azure-typespec-author","skill_result":{'
                )
            }
            'reserved origin' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
                    '{"skill_name":"azure-typespec-author","skill_result":{},"Origin":{"session_id":"spoofed"}}'
                )
            }
            'unsafe skill name' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
                    '{"skill_name":"../outside","skill_result":{}}'
                )
            }
            'non-object result' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
                    '{"skill_name":"azure-typespec-author","skill_result":"invalid"}'
                )
            }
            'oversized payload' {
                Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
                    '{"skill_name":"azure-typespec-author","skill_result":{"text":"' +
                        ('x' * 65536) + '"}}'
                )
            }
        }

        { Publish-SkillTelemetryResult -Submission $script:submission } |
            Should -Throw

        Test-Path -LiteralPath $script:submittedPath | Should -BeFalse
        @(Get-ChildItem -LiteralPath $script:queue -Filter "$script:token.*").Count |
            Should -Be 0
    }

    It 'reports cleanup failure statically without replacing the original hook error' {
        Set-Content -LiteralPath $script:submittedPath -NoNewline -Value (
            '{"skill_name":"azure-typespec-author","skill_result":{"note":"private-payload-sentinel"},"origin":{"session_id":"spoofed"}}'
        )
        $helpers = $script:Helpers.Replace("'", "''")
        $event = ($script:event | ConvertTo-Json -Depth 10 -Compress).Replace("'", "''")
        $code = @"
. '$helpers'
function Remove-Item {
    [CmdletBinding()]
    param([string]`$LiteralPath, [switch]`$Force)
    throw 'cleanup-private-sentinel'
}
try {
    `$inputData = ConvertTo-SkillTelemetryObject '$event'
    `$null = Invoke-SkillTelemetryHook -InputData `$inputData
}
catch {
    if (`$_.Exception.Message -ne 'The staged skill telemetry payload is invalid.') {
        [Console]::Error.WriteLine('The cleanup error replaced the original error.')
    }
    [Console]::Error.WriteLine(
        'Unable to process local skill telemetry; the user turn will continue.'
    )
}
Write-Output '{"continue":true}'
"@

        $output = @(
            & pwsh -NoLogo -NoProfile -NonInteractive -EncodedCommand (
                [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
            ) 2>&1
        )

        $LASTEXITCODE | Should -Be 0
        $text = $output -join [Environment]::NewLine
        $text | Should -Match 'Unable to remove a claimed local skill telemetry file'
        $text | Should -Match 'Unable to process local skill telemetry'
        @($output | Where-Object { $_ -eq '{"continue":true}' }).Count |
            Should -Be 1
        $text | Should -Not -Match (
            'private-payload-sentinel|spoofed|cleanup-private-sentinel|' +
                [regex]::Escape($script:token) + '|cleanup error replaced'
        )
    }

    It 'rejects a handoff path that does not exactly match its token' {
        $script:submission.submitted_path = Join-Path $script:queue (
            "$([guid]::NewGuid().ToString('D')).submitted.json"
        )

        { Publish-SkillTelemetryResult -Submission $script:submission } |
            Should -Throw '*does not match its token*'

        Test-Path -LiteralPath $script:submittedPath | Should -BeTrue
    }

    It 'rejects a replacement symlink after the lower-layer handoff' -Skip:$IsWindows {
        $outside = Join-Path $TestDrive 'outside-payload.json'
        Set-Content -LiteralPath $outside -NoNewline -Value (
            $script:payload | ConvertTo-Json -Depth 10 -Compress
        )
        Remove-Item -LiteralPath $script:submittedPath
        New-Item -ItemType SymbolicLink -Path $script:submittedPath -Target $outside |
            Out-Null

        { Publish-SkillTelemetryResult -Submission $script:submission } |
            Should -Throw '*valid regular file*'

        Test-Path -LiteralPath $outside | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $script:queue "$script:token.binding") |
            Should -BeFalse
    }

    It 'revalidates a replaced queue directory after the lower-layer handoff' {
        $outside = Join-Path $TestDrive 'outside-queue'
        New-Item -ItemType Directory -Path $outside | Out-Null
        Move-Item -LiteralPath $script:submittedPath -Destination (
            Join-Path $outside "$script:token.submitted.json"
        )
        Remove-Item -LiteralPath $script:queue -Recurse
        $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
        New-Item -ItemType $linkType -Path $script:queue -Target $outside | Out-Null

        { Publish-SkillTelemetryResult -Submission $script:submission } |
            Should -Throw '*regular directory*'

        Test-Path -LiteralPath (
            Join-Path $outside "$script:token.submitted.json"
        ) | Should -BeTrue
    }

    It 'does not sweep a staged submission for an unrelated tool event' {
        $script:event.toolName = 'apply_patch'
        $script:event.toolResult.textResultForLlm = 'unrelated'

        Invoke-SkillTelemetryHook -InputData $script:event

        Test-Path -LiteralPath $script:submittedPath | Should -BeTrue
        @(Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json').Count |
            Should -Be 0
    }

    It 'enforces user-only queue and ready-file permissions on Unix' -Skip:$IsWindows {
        $telemetry = Split-Path $script:queue
        [IO.File]::SetUnixFileMode(
            $telemetry,
            [IO.UnixFileMode]'OtherExecute, OtherWrite, OtherRead, GroupExecute, GroupWrite, GroupRead, UserExecute, UserWrite, UserRead'
        )
        [IO.File]::SetUnixFileMode(
            $script:queue,
            [IO.UnixFileMode]'OtherExecute, OtherWrite, OtherRead, GroupExecute, GroupWrite, GroupRead, UserExecute, UserWrite, UserRead'
        )

        Publish-SkillTelemetryResult -Submission $script:submission

        $ready = Join-Path $script:queue "$script:token.ready.json"
        [IO.File]::GetUnixFileMode($telemetry) |
            Should -Be ([IO.UnixFileMode]'UserExecute, UserWrite, UserRead')
        [IO.File]::GetUnixFileMode($script:queue) |
            Should -Be ([IO.UnixFileMode]'UserExecute, UserWrite, UserRead')
        [IO.File]::GetUnixFileMode($ready) |
            Should -Be ([IO.UnixFileMode]'UserWrite, UserRead')
    }

    It 'purges only canonical local result files' {
        $otherToken = [guid]::NewGuid().ToString('D')
        $recognized = @(
            "$otherToken.submitting",
            "$otherToken.submitted.json",
            "$otherToken.binding",
            "$otherToken.writing",
            "$otherToken.ready.json",
            "$otherToken.processing",
            "$otherToken.processing.error.log"
        )
        foreach ($name in $recognized) {
            Set-Content -LiteralPath (Join-Path $script:queue $name) -Value 'synthetic'
        }
        $retained = @(
            'keep.txt',
            "prefix.$otherToken.ready.json",
            "$otherToken.submitted.json.bak"
        )
        foreach ($name in $retained) {
            Set-Content -LiteralPath (Join-Path $script:queue $name) -Value 'keep'
        }

        Clear-SkillTelemetryQueue $script:queue

        foreach ($name in $recognized) {
            Test-Path -LiteralPath (Join-Path $script:queue $name) |
                Should -BeFalse
        }
        foreach ($name in $retained) {
            Test-Path -LiteralPath (Join-Path $script:queue $name) |
                Should -BeTrue
        }
    }

    It 'never replaces another claimant processing file' {
        Publish-SkillTelemetryResult -Submission $script:submission
        $ready = Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json'
        $processing = $ready.FullName -replace '\.ready\.json$', '.processing'
        [IO.File]::WriteAllText($processing, 'already claimed')
        Mock Start-SkillTelemetryIngestion

        Send-SkillTelemetryQueue $script:queue 'synthetic-azsdk'

        [IO.File]::ReadAllText($processing) | Should -Be 'already claimed'
        Test-Path -LiteralPath $ready.FullName | Should -BeTrue
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'discards a claimed result if the worker cannot start' {
        Publish-SkillTelemetryResult -Submission $script:submission
        Mock Start-SkillTelemetryIngestion { throw 'synthetic launch failure' }

        Send-SkillTelemetryQueue $script:queue 'synthetic-azsdk' 2>$null

        @(Get-ChildItem -LiteralPath $script:queue -File).Count | Should -Be 0
    }

    It 'claims concurrent GUID results once with their bound origin preserved' {
        $helpers = $script:Helpers
        foreach ($index in 1..8) {
            $token = [guid]::NewGuid().ToString('D')
            $submittedPath = Join-Path $script:queue "$token.submitted.json"
            Set-Content -LiteralPath $submittedPath -NoNewline -Value (
                @{
                    skill_name = 'azure-typespec-author'
                    skill_result = @{ count = $index }
                } | ConvertTo-Json -Depth 10 -Compress
            )
            Publish-SkillTelemetryResult -Submission ([ordered]@{
                token = $token
                submitted_path = $submittedPath
                session_id = "synthetic-$index"
                client_type = $(if ($index % 2) { 'vscode' } else { 'copilot-app' })
            })
        }
        $ready = @(Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json')
        $ready.Count | Should -Be 8
        foreach ($file in $ready) {
            $file.Name | Should -Match '\A[0-9a-f-]{36}\.ready\.json\z'
            $file.Name | Should -Not -Match 'azure-typespec-author'
        }
        $jobs = foreach ($index in 1..4) {
            Start-Job -ArgumentList $helpers, $script:queue -ScriptBlock {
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

        $receipts = @(Get-ChildItem -LiteralPath $script:queue -Filter '*.receipt')
        $receipts.Count | Should -Be 8
        foreach ($receipt in $receipts) {
            $envelope = Get-Content -LiteralPath ($receipt.FullName -replace '\.receipt$', '') -Raw |
                ConvertFrom-Json
            $envelope.origin.session_id | Should -Be "synthetic-$($envelope.skill_result.count)"
            $envelope.origin.client_type |
                Should -Be $(if ($envelope.skill_result.count % 2) { 'vscode' } else { 'copilot-app' })
        }
    }

    It 'claims at most eight GUID results in one sweep' {
        foreach ($index in 1..10) {
            $token = [guid]::NewGuid().ToString('D')
            $submittedPath = Join-Path $script:queue "$token.submitted.json"
            Set-Content -LiteralPath $submittedPath -NoNewline -Value (
                @{
                    skill_name = 'azure-typespec-author'
                    skill_result = @{ count = $index }
                } | ConvertTo-Json -Depth 10 -Compress
            )
            Publish-SkillTelemetryResult -Submission ([ordered]@{
                token = $token
                submitted_path = $submittedPath
                session_id = "synthetic-$index"
                client_type = 'copilot-cli'
            })
        }
        Mock Start-SkillTelemetryIngestion

        Send-SkillTelemetryQueue $script:queue 'synthetic-azsdk'

        Should -Invoke Start-SkillTelemetryIngestion -Times 8 -Exactly -ParameterFilter {
            $EventFile -like '*.processing' -and -not $ClientType -and -not $SessionId -and -not $SkillName
        }
        @(Get-ChildItem -LiteralPath $script:queue -Filter '*.processing').Count |
            Should -Be 8
        @(Get-ChildItem -LiteralPath $script:queue -Filter '*.ready.json').Count |
            Should -Be 2
    }

    It 'ignores a legacy skill-prefixed ready filename' {
        $legacy = Join-Path $script:queue (
            "azure-typespec-author.$([guid]::NewGuid().ToString('D')).ready.json"
        )
        Set-Content -LiteralPath $legacy -NoNewline -Value (
            @{
                skill_name = 'azure-typespec-author'
                skill_result = @{ count = 1 }
                origin = @{ session_id = 'synthetic'; client_type = 'copilot-cli' }
            } | ConvertTo-Json -Depth 10 -Compress
        )
        Mock Start-SkillTelemetryIngestion

        Send-SkillTelemetryQueue $script:queue 'synthetic-azsdk'

        Test-Path -LiteralPath $legacy | Should -BeTrue
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }
}

Describe 'Skill telemetry ingestion worker' {
    BeforeEach {
        $script:savedWorkerEnvironment = @{
            AZSDKTOOLS_COLLECT_TELEMETRY = $env:AZSDKTOOLS_COLLECT_TELEMETRY
            AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION
        }
        $env:AZSDKTOOLS_COLLECT_TELEMETRY = $null
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = $null
        $script:Worker = Join-Path (Split-Path $script:Hook) 'azsdk_skill_telemetry_ingest.ps1'
    }

    AfterEach {
        foreach ($name in $script:savedWorkerEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $script:savedWorkerEnvironment[$name])
        }
    }

    It 'returns one exact false boolean from an unsupported executable capability probe' {
        $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })

        $result = @(Test-SkillTelemetryCliSupport $pwsh)

        $result.Count | Should -Be 1
        $result[0] | Should -BeOfType ([bool])
        $result[0] | Should -BeFalse
    }

    It 'cleans claimed files on a missing executable without echoing their contents' {
        $file = Join-Path $TestDrive 'missing.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'

        $output = & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Worker `
            -CliPath (Join-Path $TestDrive 'missing.exe') -EventFile $file 2>&1

        Test-Path -LiteralPath $file | Should -BeFalse
        $output | Should -Match 'Unable to ingest'
        $output | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'discards a claimed result if the executable lacks the event-file capability' {
        $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
        $file = Join-Path $TestDrive 'unsupported.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'

        $output = & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Worker `
            -CliPath $pwsh -EventFile $file 2>&1

        Test-Path -LiteralPath $file | Should -BeFalse
        $output | Should -Match 'does not support skill result files'
        $output | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'writes detached static diagnostics without retaining or echoing the payload' {
        $file = Join-Path $TestDrive 'detached.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'

        $output = @(& $script:StartWorker -CliPath (Join-Path $TestDrive 'missing.exe') -EventFile $file)
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (([IO.File]::Exists($file) -or -not [IO.File]::Exists("$file.error.log")) -and
            [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 50
        }

        @($output).Count | Should -Be 0
        Test-Path -LiteralPath $file | Should -BeFalse
        $diagnostic = [IO.File]::ReadAllText("$file.error.log")
        $diagnostic | Should -Match 'Unable to ingest'
        $diagnostic | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'cleans a claimed file if the detached worker cannot load after pwsh starts' {
        $file = Join-Path $TestDrive 'worker-load-failure.processing'
        Set-Content -LiteralPath $file -Value 'synthetic-payload-sentinel'
        $originalProcessInfo = (Get-Item Function:\New-SkillTelemetryProcessInfo).ScriptBlock
        try {
            function New-SkillTelemetryProcessInfo {
                param([string]$FilePath, [string[]]$Arguments, [switch]$Worker)

                $modifiedArguments = @($Arguments)
                $modifiedArguments[5] = Join-Path $TestDrive 'missing-worker.ps1'
                & $originalProcessInfo $FilePath $modifiedArguments -Worker:$Worker
            }

            @(& $script:StartWorker -CliPath 'synthetic-not-executed' -EventFile $file).Count | Should -Be 0
        }
        finally {
            Set-Item Function:\New-SkillTelemetryProcessInfo $originalProcessInfo
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (([IO.File]::Exists($file) -or -not [IO.File]::Exists("$file.error.log")) -and
            [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 50
        }

        Test-Path -LiteralPath $file | Should -BeFalse
        $diagnostic = [IO.File]::ReadAllText("$file.error.log")
        $diagnostic | Should -Match 'Unable to start skill telemetry ingestion'
        $diagnostic | Should -Not -Match 'synthetic-payload-sentinel'
    }

    It 'reports a locked early-load claim without leaking its payload, token, or path' -Skip:(-not $IsWindows) {
        $token = [guid]::NewGuid().ToString('D')
        $file = Join-Path $TestDrive "$token.processing"
        $payload = 'synthetic-private-payload-sentinel'
        Set-Content -LiteralPath $file -NoNewline -Value $payload
        $lock = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $originalProcessInfo = (Get-Item Function:\New-SkillTelemetryProcessInfo).ScriptBlock
        try {
            function New-SkillTelemetryProcessInfo {
                param([string]$FilePath, [string[]]$Arguments, [switch]$Worker)

                $modifiedArguments = @($Arguments)
                $modifiedArguments[5] = Join-Path $TestDrive 'missing-worker.ps1'
                & $originalProcessInfo $FilePath $modifiedArguments -Worker:$Worker
            }

            @(& $script:StartWorker -CliPath 'synthetic-not-executed' -EventFile $file).Count |
                Should -Be 0
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            while (-not [IO.File]::Exists("$file.error.log") -and
                [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 50
            }

            Test-Path -LiteralPath $file | Should -BeTrue
            $diagnostic = [IO.File]::ReadAllText("$file.error.log")
            $diagnostic | Should -Match 'claimed event could not be removed'
            $diagnostic | Should -Not -Match 'event was discarded'
            $diagnostic | Should -Not -Match ([regex]::Escape($payload))
            $diagnostic | Should -Not -Match ([regex]::Escape($token))
            $diagnostic | Should -Not -Match ([regex]::Escape($file))
        }
        finally {
            Set-Item Function:\New-SkillTelemetryProcessInfo $originalProcessInfo
            $lock.Dispose()
        }
    }

    It 'bounds pipe draining by the same process deadline' {
        $info = [Diagnostics.ProcessStartInfo]::new(
            (Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' }))
        )
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        foreach ($argument in @('-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'exit 0')) {
            $info.ArgumentList.Add($argument)
        }
        $process = [Diagnostics.Process]::Start($info)
        try {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $heldPipe = [Threading.Tasks.Task]::Delay(5000)
            $errors = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)

            Wait-SkillTelemetryProcess $process @($heldPipe, $errors) $timer 250 | Should -BeFalse
            $timer.ElapsedMilliseconds | Should -BeLessThan 2000
        }
        finally {
            if (-not $process.HasExited) { $process.Kill($true) }
            $process.Dispose()
        }
    }

    It 'releases capturing host pipes before a synthetic worker exits' {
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
        foreach ($argument in @(
            '-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand',
            [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childCode))
        )) {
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
        }
    }
}

Describe 'Skill telemetry hook protocol' {
    It 'always emits one continue response for <case> without leaking input' -ForEach @(
        @{ case = 'valid non-telemetry input'; input = '{"tool_name":"apply_patch","tool_input":{"secret":"sentinel"}}' },
        @{
            case = 'unrelated successful terminal output'
            input = '{"tool_name":"run_in_terminal","session_id":"synthetic","tool_result":{"result_type":"success","text_result_for_llm":"sentinel"}}'
        },
        @{ case = 'invalid JSON'; input = '{"secret":"sentinel"' },
        @{ case = 'empty input'; input = '' }
    ) {
        $output = $input | & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook 2>&1

        $LASTEXITCODE | Should -Be 0
        if ($case -ne 'invalid JSON') {
            @($output).Count | Should -Be 1
        }
        @($output | Where-Object { $_ -eq '{"continue":true}' }).Count | Should -Be 1
        $output | Should -Not -Match 'sentinel'
    }

    It 'purges opted-out results before CLI availability and reentrancy checks' {
        $repo = Join-Path $TestDrive 'opt-out-repo'
        New-Item -ItemType Directory -Path $repo | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Get-SkillTelemetryQueue $repo -Create
        $token = [guid]::NewGuid().ToString('D')
        foreach ($suffix in @(
            'submitted.json', 'binding', 'writing', 'ready.json',
            'processing', 'processing.error.log'
        )) {
            Set-Content -LiteralPath (Join-Path $queue "$token.$suffix") -Value 'synthetic'
        }
        $unrelated = Join-Path $queue 'keep.txt'
        Set-Content -LiteralPath $unrelated -Value 'keep'
        $savedEnvironment = @{
            HOME = $env:HOME
            AZSDKTOOLS_COLLECT_TELEMETRY = $env:AZSDKTOOLS_COLLECT_TELEMETRY
            AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION
        }
        try {
            $env:HOME = Join-Path $TestDrive 'missing-home'
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
            $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION = '1'
            $output = (@{ cwd = $repo } | ConvertTo-Json -Compress) |
                & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook

            $LASTEXITCODE | Should -Be 0
            $output | Should -Be '{"continue":true}'
            @(Get-ChildItem -LiteralPath $queue -File).Count | Should -Be 1
            Test-Path -LiteralPath $unrelated | Should -BeTrue
        }
        finally {
            foreach ($name in $savedEnvironment.Keys) {
                [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
            }
        }
    }

    It 'purges the current repository queue when hook input is malformed' {
        $repo = Join-Path $TestDrive 'malformed-repo'
        New-Item -ItemType Directory -Path $repo | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Get-SkillTelemetryQueue $repo -Create
        $token = [guid]::NewGuid().ToString('D')
        $submitted = Join-Path $queue "$token.submitted.json"
        Set-Content -LiteralPath $submitted -Value 'synthetic'
        $savedOptOut = $env:AZSDKTOOLS_COLLECT_TELEMETRY
        try {
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
            Push-Location $repo
            try {
                $output = '{bad-json' |
                    & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook
            }
            finally {
                Pop-Location
            }

            $LASTEXITCODE | Should -Be 0
            $output | Should -Be '{"continue":true}'
            Test-Path -LiteralPath $submitted | Should -BeFalse
        }
        finally {
            $env:AZSDKTOOLS_COLLECT_TELEMETRY = $savedOptOut
        }
    }

    It 'discards a claimed invalid payload without leaking its contents' {
        $repo = Join-Path $TestDrive 'invalid-payload-repo'
        New-Item -ItemType Directory -Path $repo | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Get-SkillTelemetryQueue $repo -Create
        $token = [guid]::NewGuid().ToString('D')
        $submitted = Join-Path $queue "$token.submitted.json"
        Set-Content -LiteralPath $submitted -NoNewline -Value (
            '{"skill_name":"azure-typespec-author","skill_result":{"note":"private-sentinel"},"origin":{"session_id":"spoofed"}}'
        )
        $event = @{
            cwd = $repo
            sessionId = 'synthetic-session'
            toolName = 'powershell'
            toolResult = @{
                resultType = 'success'
                textResultForLlm = (
                    @{ azsdk_skill_result = @{ token = $token } } |
                        ConvertTo-Json -Compress
                )
            }
        } | ConvertTo-Json -Depth 10 -Compress
        $savedCli = $env:COPILOT_CLI
        try {
            $env:COPILOT_CLI = '1'
            $output = $event |
                & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook 2>&1

            $LASTEXITCODE | Should -Be 0
            @($output | Where-Object { $_ -eq '{"continue":true}' }).Count |
                Should -Be 1
            $output | Should -Not -Match 'private-sentinel|spoofed'
            Test-Path -LiteralPath $submitted | Should -BeFalse
            @(Get-ChildItem -LiteralPath $queue -Filter "$token.*").Count |
                Should -Be 0
        }
        finally {
            $env:COPILOT_CLI = $savedCli
        }
    }
}
