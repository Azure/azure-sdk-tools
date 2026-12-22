BeforeAll {
    $script:Hook = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'azsdk_tool_telemetry.ps1'
}

Describe 'Skill telemetry hook' {
    It 'purges queued results when telemetry is opted out even if azsdk is unavailable' {
        $repo = Join-Path $TestDrive 'repo'
        $homeDir = Join-Path $TestDrive 'home'
        New-Item -ItemType Directory -Path $repo, $homeDir | Out-Null
        & git -C $repo init --quiet
        $LASTEXITCODE | Should -Be 0
        $queue = Join-Path $repo '.git' '.telemetry' 'azsdk-skill-telemetry'
        New-Item -ItemType Directory -Path $queue -Force | Out-Null
        $ready = Join-Path $queue 'test.00000000-0000-0000-0000-000000000001.ready.json'
        $processing = Join-Path $queue 'test.00000000-0000-0000-0000-000000000002.processing'
        $writing = Join-Path $queue 'test.00000000-0000-0000-0000-000000000003.writing'
        $unrelated = Join-Path $queue 'keep.txt'
        Set-Content -LiteralPath $ready -Value '{"skill_name":"test","skill_result":{"count":1}}'
        Set-Content -LiteralPath $processing -Value 'synthetic'
        Set-Content -LiteralPath $writing -Value 'synthetic'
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
