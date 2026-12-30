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

Describe 'Skill telemetry hook protocol' {
    It 'always emits one continue response for <case> without leaking input' -ForEach @(
        @{ case = 'valid non-telemetry input'; input = '{"tool_name":"apply_patch","tool_input":{"secret":"sentinel"}}' },
        @{ case = 'invalid JSON'; input = '{"secret":"sentinel"' },
        @{ case = 'empty input'; input = '' }
    ) {
        $output = $input | & pwsh -NoLogo -NoProfile -NonInteractive -File $script:Hook 2>&1

        $LASTEXITCODE | Should -Be 0
        @($output | Where-Object { $_ -eq '{"continue":true}' }).Count | Should -Be 1
        $output | Should -Not -Match 'sentinel'
    }
}
