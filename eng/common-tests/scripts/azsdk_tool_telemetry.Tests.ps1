BeforeAll {
    $script:Hook = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'azsdk_tool_telemetry.ps1'
    $script:Helpers = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'Helpers' 'SkillTelemetry-Helpers.ps1'
    . $script:Helpers
    $script:StartIngestion = (Get-Item Function:\Start-SkillTelemetryIngestion).ScriptBlock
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

    It 'preserves the invocation CLI contract and scopes the reentrancy guard to the child' {
        $script:capturedArguments = $null
        $script:guardDuringLaunch = $null
        Mock Start-Process {
            param($FilePath, $ArgumentList, $NoNewWindow)
            $script:capturedArguments = $ArgumentList
            $script:guardDuringLaunch = $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION
        }

        & $script:StartIngestion `
            -CliPath 'synthetic-azsdk' `
            -ClientType 'copilot-app' `
            -SessionId 'synthetic-session' `
            -SkillName 'azure-typespec-author'

        $script:capturedArguments | Should -Be @(
            'ingest-telemetry',
            '--client-type', 'copilot-app',
            '--event-type', 'skill_invocation',
            '--session-id', 'synthetic-session',
            '--skill-name', 'azure-typespec-author'
        )
        $script:guardDuringLaunch | Should -Be '1'
        $env:AZSDKTOOLS_SKILL_TELEMETRY_INGESTION | Should -BeNullOrEmpty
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

        $submission = Invoke-SkillTelemetryHook -InputData $script:event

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

        Invoke-SkillTelemetryHook -InputData $script:event | Should -BeNullOrEmpty
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'rejects a submitted path that is not a regular file' {
        Remove-Item -LiteralPath $script:submittedPath
        New-Item -ItemType Directory -Path $script:submittedPath | Out-Null

        Invoke-SkillTelemetryHook -InputData $script:event | Should -BeNullOrEmpty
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

        $submission = Invoke-SkillTelemetryHook -InputData $script:event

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

        Invoke-SkillTelemetryHook -InputData $script:event | Should -BeNullOrEmpty
        Should -Invoke Start-SkillTelemetryIngestion -Times 0
    }

    It 'does not parse or mutate the staged payload before layer 3 claims it' {
        $stagedContent = 'not-json-private-sentinel'
        Set-Content -LiteralPath $script:submittedPath -NoNewline -Value $stagedContent

        $submission = Invoke-SkillTelemetryHook -InputData $script:event

        $submission.submitted_path | Should -Be (Get-Item $script:submittedPath).FullName
        Get-Content -LiteralPath $script:submittedPath -Raw | Should -Be $stagedContent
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
}
