# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

Import-Module Pester

BeforeAll {
    $script:SubmitScript = Join-Path $PSScriptRoot '..' '..' 'common' 'scripts' 'azsdk_submit_skill_result.ps1'

    function New-TestRepository {
        $repository = Join-Path $TestDrive ([guid]::NewGuid().ToString('D'))
        New-Item -ItemType Directory -Path $repository | Out-Null
        & git -C $repository init --quiet
        $LASTEXITCODE | Should -Be 0
        return $repository
    }

    function Get-SubmissionDirectory {
        param([string] $Repository)

        $gitDirectory = @(& git -C $Repository rev-parse --path-format=absolute --git-dir)
        $LASTEXITCODE | Should -Be 0
        return Join-Path $gitDirectory[0] '.telemetry' 'azsdk-skill-telemetry'
    }

    function Invoke-Submission {
        param(
            [string] $Repository,
            [string] $Payload
        )

        Push-Location $Repository
        try {
            return @(
                $Payload |
                    & pwsh -NoLogo -NoProfile -NonInteractive -File $script:SubmitScript 2>&1
            )
        }
        finally {
            Pop-Location
        }
    }
}

Describe 'Local skill result submission' {
    BeforeEach {
        $script:originalOptOut = $env:AZSDKTOOLS_COLLECT_TELEMETRY
        $env:AZSDKTOOLS_COLLECT_TELEMETRY = $null
        $script:repository = New-TestRepository
    }

    AfterEach {
        $env:AZSDKTOOLS_COLLECT_TELEMETRY = $script:originalOptOut
    }

    It 'stages a valid schema-shaped payload and emits only an opaque receipt' {
        $sentinel = 'synthetic-private-value'
        $payload = @{
            skill_name = 'azure-typespec-author'
            spec_path = @('specification/contoso/resource-manager/Microsoft.Contoso')
            skill_result = @{ updated_file_count = 2; note = $sentinel }
        } | ConvertTo-Json -Depth 10 -Compress

        $output = @(Invoke-Submission -Repository $script:repository -Payload $payload)

        $output.Count | Should -Be 1
        $output[0] | Should -Not -Match $sentinel
        $output[0] | Should -Not -Match 'azure-typespec-author'
        $output[0] | Should -Not -Match 'submitted'
        $receipt = $output[0] | ConvertFrom-Json -AsHashtable
        $token = $receipt['azsdk_skill_result']['token']
        $token | Should -Match '\A[0-9a-f-]{36}\z'
        $fileName = "$token.submitted.json"
        $submittedPath = Join-Path (Get-SubmissionDirectory $script:repository) $fileName
        $submitted = Get-Content -LiteralPath $submittedPath -Raw | ConvertFrom-Json -AsHashtable
        $submitted['skill_name'] | Should -Be 'azure-typespec-author'
        $submitted['skill_result']['updated_file_count'] | Should -Be 2
        $submitted['skill_result']['note'] | Should -Be $sentinel
        $submitted.ContainsKey('origin') | Should -BeFalse
        @(Get-ChildItem -LiteralPath (Get-SubmissionDirectory $script:repository) -Filter '*.submitting').Count |
            Should -Be 0
    }

    It 'creates a unique submitted file for every result' {
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $first = @(Invoke-Submission -Repository $script:repository -Payload $payload)[0] |
            ConvertFrom-Json -AsHashtable
        $second = @(Invoke-Submission -Repository $script:repository -Payload $payload)[0] |
            ConvertFrom-Json -AsHashtable

        $first['azsdk_skill_result']['token'] |
            Should -Not -Be $second['azsdk_skill_result']['token']
        @(Get-ChildItem -LiteralPath (Get-SubmissionDirectory $script:repository) -Filter '*.submitted.json').Count |
            Should -Be 2
    }

    It 'fails open without staging or echoing invalid input' -ForEach @(
        @{
            Name = 'malformed JSON'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":{"note":"sentinel"}'
        },
        @{
            Name = 'unsafe skill name'
            Payload = '{"skill_name":"../sentinel","skill_result":{}}'
        },
        @{
            Name = 'non-object result'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":"sentinel"}'
        },
        @{
            Name = 'reserved origin'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":{},"origin":{"session_id":"sentinel"}}'
        },
        @{
            Name = 'reserved session'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":{},"Session_ID":"sentinel"}'
        },
        @{
            Name = 'reserved client'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":{},"CLIENT_TYPE":"sentinel"}'
        },
        @{
            Name = 'reserved result ID'
            Payload = '{"skill_name":"azure-typespec-author","skill_result":{},"Result_Id":"sentinel"}'
        },
        @{
            Name = 'oversized payload'
            Payload = (@{
                skill_name = 'azure-typespec-author'
                skill_result = @{ note = ('s' * 65536) }
            } | ConvertTo-Json -Compress)
        }
    ) {
        $output = Invoke-Submission -Repository $script:repository -Payload $Payload

        $LASTEXITCODE | Should -Be 0
        $output -join [Environment]::NewLine | Should -Not -Match 'sentinel'
        $output -join [Environment]::NewLine | Should -Match 'Unable to stage the local skill result'
        Test-Path -LiteralPath (Get-SubmissionDirectory $script:repository) | Should -BeFalse
    }

    It 'does not stage a result when telemetry is opted out' {
        $env:AZSDKTOOLS_COLLECT_TELEMETRY = 'false'
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $output = Invoke-Submission -Repository $script:repository -Payload $payload

        $LASTEXITCODE | Should -Be 0
        $output | Should -BeNullOrEmpty
        Test-Path -LiteralPath (Get-SubmissionDirectory $script:repository) | Should -BeFalse
    }

    It 'fails open when the working directory is not a Git repository' {
        $outsideRepository = Join-Path $TestDrive 'outside'
        New-Item -ItemType Directory -Path $outsideRepository | Out-Null
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $output = Invoke-Submission -Repository $outsideRepository -Payload $payload

        $LASTEXITCODE | Should -Be 0
        $output -join [Environment]::NewLine | Should -Match 'Unable to stage the local skill result'
        Test-Path -LiteralPath (Join-Path $outsideRepository '.telemetry') | Should -BeFalse
    }

    It 'stages under the actual Git directory of a linked worktree' {
        $file = Join-Path $script:repository 'initial.txt'
        Set-Content -LiteralPath $file -Value 'initial'
        & git -C $script:repository add -- initial.txt
        & git -C $script:repository -c user.name=Test -c user.email=test@example.com commit --quiet -m initial
        $LASTEXITCODE | Should -Be 0
        $worktree = Join-Path $TestDrive 'linked-worktree'
        & git -C $script:repository worktree add --quiet --detach $worktree HEAD
        $LASTEXITCODE | Should -Be 0
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $receipt = @(Invoke-Submission -Repository $worktree -Payload $payload)[0] |
            ConvertFrom-Json -AsHashtable

        $worktreeGitDirectory = @(& git -C $worktree rev-parse --path-format=absolute --git-dir)[0]
        $mainGitDirectory = @(& git -C $script:repository rev-parse --path-format=absolute --git-dir)[0]
        $fileName = "$($receipt['azsdk_skill_result']['token']).submitted.json"
        Test-Path -LiteralPath (
            Join-Path $worktreeGitDirectory '.telemetry' 'azsdk-skill-telemetry' $fileName
        ) | Should -BeTrue
        Test-Path -LiteralPath (
            Join-Path $mainGitDirectory '.telemetry' 'azsdk-skill-telemetry' $fileName
        ) | Should -BeFalse
    }

    It 'rejects a linked <Directory> directory without writing through it' -ForEach @(
        @{ Directory = '.telemetry' },
        @{ Directory = 'submission' }
    ) {
        $gitDirectory = @(& git -C $script:repository rev-parse --path-format=absolute --git-dir)[0]
        $outside = Join-Path $TestDrive "outside-$Directory"
        New-Item -ItemType Directory -Path $outside | Out-Null
        $telemetryDirectory = Join-Path $gitDirectory '.telemetry'
        if ($Directory -eq '.telemetry') {
            $link = $telemetryDirectory
        }
        else {
            New-Item -ItemType Directory -Path $telemetryDirectory | Out-Null
            $link = Join-Path $telemetryDirectory 'azsdk-skill-telemetry'
        }
        if ($IsWindows) {
            New-Item -ItemType Junction -Path $link -Target $outside | Out-Null
        }
        else {
            New-Item -ItemType SymbolicLink -Path $link -Target $outside | Out-Null
        }
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $output = @(Invoke-Submission -Repository $script:repository -Payload $payload)

        $LASTEXITCODE | Should -Be 0
        $output -join [Environment]::NewLine | Should -Match 'Unable to stage the local skill result'
        @(Get-ChildItem -LiteralPath $outside -Force).Count | Should -Be 0
    }

    It 'uses user-only permissions for staged data on Unix' -Skip:$IsWindows {
        $payload = @{
            skill_name = 'azure-typespec-author'
            skill_result = @{ updated_file_count = 1 }
        } | ConvertTo-Json -Compress

        $receipt = @(Invoke-Submission -Repository $script:repository -Payload $payload)[0] |
            ConvertFrom-Json -AsHashtable
        $submissionDirectory = Get-SubmissionDirectory $script:repository
        $submittedPath = Join-Path $submissionDirectory (
            "$($receipt['azsdk_skill_result']['token']).submitted.json"
        )

        [IO.File]::GetUnixFileMode($submissionDirectory) |
            Should -Be ([IO.UnixFileMode]::UserRead -bor
                [IO.UnixFileMode]::UserWrite -bor
                [IO.UnixFileMode]::UserExecute)
        [IO.File]::GetUnixFileMode($submittedPath) |
            Should -Be ([IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite)
    }
}
