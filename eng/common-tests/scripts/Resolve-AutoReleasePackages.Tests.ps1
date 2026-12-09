Import-Module Pester

Describe "Resolve-AutoReleasePackages" -Tag "UnitTest", "Resolve-AutoReleasePackages" {
    BeforeAll {
        $script:scriptPath = (Resolve-Path "$PSScriptRoot/../../common/scripts/Resolve-AutoReleasePackages.ps1").Path

        & {
            . "$PSScriptRoot/../../common/scripts/AutoRelease-Operations.ps1"
            Set-Item Function:global:New-GitHubPullRequestDiffObject -Value ${function:New-GitHubPullRequestDiffObject}
        }

        # Use the real diff helper, but stub external dependencies so the script never dot-sources
        # common.ps1 / AutoRelease-Operations.ps1 (which need a full language-repo environment). The stubs
        # live in the GLOBAL scope so the script under test - invoked via '&', which runs in a child scope -
        # can see them. They must reference $global:* (never $script:*) because inside a stub that runs while
        # the script under test is executing, $script: resolves to the CALLED script's scope, not the test's.
        function global:Set-PipelineVariable {
            param([string]$Name, $Value = '', [switch]$IsOutput, [switch]$IsSecret)
            $global:AutoReleaseEmittedVars[$Name] = "$Value"
        }
        # logging.ps1 is not loaded in the injected-dependency path, so provide the warning helper it exports.
        function global:LogWarning {
            Write-Host "##[warning]$args"
        }
        function global:Get-GitHubAutoReleasePullRequestForCommit {
            param($RepoId, $CommitSha, $TargetBranch, $RequiredLabel, $AuthToken)
            if ($global:AutoReleaseThrowOnResolve) { throw 'boom resolving PR' }
            $global:AutoReleaseResolveArgs = [pscustomobject]@{
                RepoId = $RepoId; CommitSha = $CommitSha; TargetBranch = $TargetBranch; RequiredLabel = $RequiredLabel; AuthToken = $AuthToken
            }
            return $global:AutoReleaseStubRelease
        }
        function global:Get-GitHubPullRequestFiles {
            param($RepoId, $PullRequestNumber, $AuthToken)
            return $global:AutoReleaseStubFiles
        }
        function global:Get-PrPkgProperties {
            param([string]$InputDiffJson)
            $global:AutoReleaseGetPrPkgCalled = $true
            if ($global:AutoReleaseThrowOnGetPrPkg) { throw 'boom detecting packages' }
            return $global:AutoReleaseStubChangedPackages
        }

        function global:Invoke-AzsdkStub {
            param([Parameter(ValueFromRemainingArguments = $true)][string[]]$CliArgs)
            $global:AutoReleaseAzsdkCalls += ,$CliArgs
            $global:LASTEXITCODE = 0
        }

        function Invoke-ResolveScript {
            param(
                [string]$Artifacts,
                [string]$CommitSha = 'abc123',
                [string]$RepoId = 'Azure/azure-sdk-for-net',
                [string]$AutoReleaseLabel,
                [string]$BaseBranch,
                [string]$PipelineUrl,
                [string]$AzsdkExePath
            )

            $invokeArgs = @{
                CommitSha = $CommitSha
                RepoId = $RepoId
                Artifacts = $Artifacts
                AuthToken = 'fake-token'
            }

            if ($PSBoundParameters.ContainsKey('AutoReleaseLabel')) {
                $invokeArgs['AutoReleaseLabel'] = $AutoReleaseLabel
            }
            if ($PSBoundParameters.ContainsKey('BaseBranch')) {
                $invokeArgs['BaseBranch'] = $BaseBranch
            }
            if ($PSBoundParameters.ContainsKey('PipelineUrl')) {
                $invokeArgs['PipelineUrl'] = $PipelineUrl
            }
            if ($PSBoundParameters.ContainsKey('AzsdkExePath')) {
                $invokeArgs['AzsdkExePath'] = $AzsdkExePath
            }

            & $script:scriptPath @invokeArgs | Out-Null
            return $global:AutoReleaseEmittedVars
        }
    }

    AfterAll {
        Remove-Item function:global:Set-PipelineVariable -ErrorAction SilentlyContinue
        Remove-Item function:global:LogWarning -ErrorAction SilentlyContinue
        Remove-Item function:global:Get-GitHubAutoReleasePullRequestForCommit -ErrorAction SilentlyContinue
        Remove-Item function:global:Get-GitHubPullRequestFiles -ErrorAction SilentlyContinue
        Remove-Item function:global:New-GitHubPullRequestDiffObject -ErrorAction SilentlyContinue
        Remove-Item function:global:Get-PrPkgProperties -ErrorAction SilentlyContinue
        Remove-Item function:global:Invoke-AzsdkStub -ErrorAction SilentlyContinue
        Remove-Variable -Scope Global -ErrorAction SilentlyContinue -Name `
            AutoReleaseEmittedVars, AutoReleaseStubRelease, AutoReleaseStubFiles, AutoReleaseStubChangedPackages, `
            AutoReleaseGetPrPkgCalled, AutoReleaseResolveArgs, AutoReleaseThrowOnResolve, AutoReleaseThrowOnGetPrPkg, `
            AutoReleaseAzsdkCalls, LanguageDisplayName, RepoRoot
    }

    BeforeEach {
        $global:LanguageDisplayName = '.NET'
        $global:RepoRoot = $TestDrive
        $global:AutoReleaseEmittedVars = @{}
        $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = $null; IsEligible = $false; SkipReason = 'default'; PullRequest = $null }
        $global:AutoReleaseStubFiles = @(
            [pscustomobject]@{ filename = 'sdk/test/package/src/client.cs'; status = 'modified' }
        )
        $global:AutoReleaseStubChangedPackages = @()
        $global:AutoReleaseGetPrPkgCalled = $false
        $global:AutoReleaseResolveArgs = $null
        $global:AutoReleaseThrowOnResolve = $false
        $global:AutoReleaseThrowOnGetPrPkg = $false
        $global:AutoReleaseAzsdkCalls = @()
    }

    Context "when no eligible pull request is found" {
        It "emits fail-closed defaults and does not run package detection" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = $null; IsEligible = $false; SkipReason = 'no PR'; PullRequest = $null }

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Azure.Storage.Blobs","safeName":"AzureStorageBlobs"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['AutoReleaseSdkPullRequestUrl'] | Should -Be ''
            $vars['ReleaseArtifact_AzureStorageBlobs'] | Should -Be 'false'
            $global:AutoReleaseGetPrPkgCalled | Should -BeFalse
        }

        It "fails closed when a pull request is resolved but not eligible" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = 321; IsEligible = $false; SkipReason = 'missing label'; PullRequest = [pscustomobject]@{ number = 321 } }

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"pkg","safeName":"pkg"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['ReleaseArtifact_pkg'] | Should -Be 'false'
            $global:AutoReleaseGetPrPkgCalled | Should -BeFalse
        }

        It "forwards commit, repo, branch and label to the resolver with the documented defaults" {
            Invoke-ResolveScript -Artifacts '[]' -CommitSha 'deadbeef' -RepoId 'Azure/azure-sdk-for-java' | Out-Null

            $global:AutoReleaseResolveArgs.CommitSha | Should -Be 'deadbeef'
            $global:AutoReleaseResolveArgs.RepoId | Should -Be 'Azure/azure-sdk-for-java'
            $global:AutoReleaseResolveArgs.TargetBranch | Should -Be 'main'
            $global:AutoReleaseResolveArgs.RequiredLabel | Should -Be 'auto-release'
        }

        It "forwards overridden branch and label parameters to the resolver" {
            Invoke-ResolveScript -Artifacts '[]' -BaseBranch 'release/2026' -AutoReleaseLabel 'ship-it' | Out-Null

            $global:AutoReleaseResolveArgs.TargetBranch | Should -Be 'release/2026'
            $global:AutoReleaseResolveArgs.RequiredLabel | Should -Be 'ship-it'
        }
    }

    Context "when an eligible pull request changes a declared package" {
        BeforeEach {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = 123; IsEligible = $true; SkipReason = ''; PullRequest = [pscustomobject]@{ number = 123 } }
        }

        It "marks the matching artifact releasable and emits it in the JSON payload" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Azure.Storage.Blobs'; ArtifactName = 'Azure.Storage.Blobs'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Azure.Storage.Blobs","safeName":"AzureStorageBlobs"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
            $vars['ReleaseArtifact_AzureStorageBlobs'] | Should -Be 'true'

            # A single match must still serialize as a JSON array, not a bare object.
            $vars['AutoReleaseArtifactsJson'] | Should -Match '^\['
            $payload = @($vars['AutoReleaseArtifactsJson'] | ConvertFrom-Json)
            $payload.Count | Should -Be 1
            $payload[0].name | Should -Be 'Azure.Storage.Blobs'
        }

        It "does not mark an unrelated artifact releasable" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Azure.Storage.Blobs'; ArtifactName = 'Azure.Storage.Blobs'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Azure.Messaging.EventHubs","safeName":"AzureMessagingEventHubs"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['ReleaseArtifact_AzureMessagingEventHubs'] | Should -Be 'false'
        }

        It "excludes packages that were only included for validation" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Azure.Storage.Blobs'; ArtifactName = 'Azure.Storage.Blobs'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $true }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Azure.Storage.Blobs","safeName":"AzureStorageBlobs"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['ReleaseArtifact_AzureStorageBlobs'] | Should -Be 'false'
        }

        It "matches a package by its ArtifactName when it differs from the package name" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'internal-name'; ArtifactName = 'public-artifact'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"public-artifact","safeName":"publicartifact"}]'

            $vars['ReleaseArtifact_publicartifact'] | Should -Be 'true'
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
        }

        It "marks only the changed subset of multiple declared artifacts" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Pkg.A'; ArtifactName = 'Pkg.A'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Pkg.A","safeName":"PkgA"},{"name":"Pkg.B","safeName":"PkgB"}]'

            $vars['ReleaseArtifact_PkgA'] | Should -Be 'true'
            $vars['ReleaseArtifact_PkgB'] | Should -Be 'false'
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'

            $payload = @($vars['AutoReleaseArtifactsJson'] | ConvertFrom-Json)
            $payload.Count | Should -Be 1
            $payload[0].name | Should -Be 'Pkg.A'
        }

        It "classifies provisioning using the canonical package name <Name>" -TestCases @(
            @{ Name = '@azure/provisioning-test'; Expected = $true },
            @{ Name = '@Azure/Provisioning-test'; Expected = $true },
            @{ Name = 'Azure.ProVisioning.Test'; Expected = $true },
            @{ Name = 'Foo.Azure.Provisioning.Test'; Expected = $false },
            @{ Name = 'Azure.ProvisioningTest'; Expected = $false },
            @{ Name = 'azure-test'; Expected = $false },
            @{ Name = 'Azure.ResourceManager.DeviceProvisioningServices'; Expected = $false }
        ) {
            param($Name, $Expected)
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = $Name; ArtifactName = 'public-artifact'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            Invoke-ResolveScript -Artifacts '[{"name":"public-artifact","safeName":"publicartifact"}]' -AzsdkExePath 'Invoke-AzsdkStub' | Out-Null

            $global:AutoReleaseAzsdkCalls.Count | Should -Be 1
            ($global:AutoReleaseAzsdkCalls[0] -contains '--is-provisioning') | Should -Be $Expected
        }

        It "updates release plan status to release in progress for releasable artifacts" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{
                PullRequestNumber = 123
                IsEligible = $true
                SkipReason = ''
                PullRequest = [pscustomobject]@{ number = 123; html_url = 'https://github.com/Azure/azure-sdk-for-net/pull/123' }
            }
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Azure.Storage.Blobs'; ArtifactName = 'Azure.Storage.Blobs'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )

            Invoke-ResolveScript `
                -Artifacts '[{"name":"Azure.Storage.Blobs","safeName":"AzureStorageBlobs"}]' `
                -PipelineUrl 'https://dev.azure.com/fabrikam/project/_build/results?buildId=12345' `
                -AzsdkExePath 'Invoke-AzsdkStub' | Out-Null

            $global:AutoReleaseAzsdkCalls.Count | Should -Be 1

            $callArgs = $global:AutoReleaseAzsdkCalls[0]
            $callArgs[0] | Should -Be 'release-plan'
            $callArgs[1] | Should -Be 'update-release-status'
            $callArgs | Should -Contain '--package-name'
            $callArgs | Should -Contain 'Azure.Storage.Blobs'
            $callArgs | Should -Contain '--status'
            $callArgs | Should -Contain 'Release In Progress'
            $callArgs | Should -Contain '--sdk-pull-request'
            $callArgs | Should -Contain 'https://github.com/Azure/azure-sdk-for-net/pull/123'
            $languageIndex = [Array]::IndexOf($callArgs, '--language')
            $callArgs[$languageIndex + 1] | Should -Be '.NET'
            $callArgs | Should -Contain '--release-pipeline'
            $callArgs | Should -Contain 'https://dev.azure.com/fabrikam/project/_build/results?buildId=12345'
            $callArgs | Should -Not -Contain '--api-version'
            $global:AutoReleaseEmittedVars['AutoReleaseSdkPullRequestUrl'] | Should -Be 'https://github.com/Azure/azure-sdk-for-net/pull/123'
        }
    }

    Context "requiring direct package changes independently of CI triggers" {
        BeforeEach {
            $global:AutoReleaseStubRelease = [pscustomobject]@{
                IsEligible = $true; PullRequest = [pscustomobject]@{ number = 40306 }
            }
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{
                    Name = '@azure/abort-controller'; ArtifactName = 'azure-abort-controller'
                    DirectoryPath = 'sdk/core/abort-controller'; IncludedForValidation = $false
                }
            )
        }

        It "excludes shared-trigger-only candidates with <Scenario>" -TestCases @(
            @{ Scenario = 'only a lockfile'; Files = @('pnpm-lock.yaml') }
            @{ Scenario = 'an unrelated package and shared files'; Files = @(
                'sdk/privatetrafficmanager/arm-privatetrafficmanager/src/index.ts',
                'pnpm-lock.yaml', 'eng/ignore-links.txt'
            ) }
            @{ Scenario = 'a directory prefix collision'; Files = @(
                'sdk/core/abort-controller-extra/src/index.ts', 'pnpm-lock.yaml'
            ) }
            @{ Scenario = 'a path with different casing'; Files = @(
                'sdk/core/Abort-Controller/src/index.ts', 'pnpm-lock.yaml'
            ) }
        ) {
            param($Files)
            $global:AutoReleaseStubFiles = @(
                foreach ($file in $Files) {
                    [pscustomobject]@{ filename = $file; status = 'modified' }
                }
            )

            $log = & $script:scriptPath -CommitSha 'abc123' -RepoId 'Azure/azure-sdk-for-js' `
                -Artifacts '[{"name":"azure-abort-controller","safeName":"azureabortcontroller"}]' `
                -AuthToken 'fake-token' -AzsdkExePath 'Invoke-AzsdkStub' 6>&1 | Out-String

            $global:AutoReleaseEmittedVars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $global:AutoReleaseEmittedVars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $global:AutoReleaseEmittedVars['AutoReleaseSdkPullRequestUrl'] | Should -Be ''
            $global:AutoReleaseEmittedVars['ReleaseArtifact_azureabortcontroller'] | Should -Be 'false'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 0
            $global:AutoReleaseGetPrPkgCalled | Should -BeTrue
            $log | Should -Match 'no changed or deleted files under'
        }

        It "excludes all 17 core artifacts when only an ARM package and shared files change" {
            $global:AutoReleaseStubChangedPackages = @(
                foreach ($index in 1..17) {
                    [pscustomobject]@{
                        Name = "@azure/core-test-$index"; ArtifactName = "azure-core-test-$index"
                        DirectoryPath = "sdk/core/core-test-$index"; IncludedForValidation = $false
                    }
                }
            )
            $artifacts = @(
                foreach ($index in 1..17) {
                    @{ name = "azure-core-test-$index"; safeName = "core$index" }
                }
            ) | ConvertTo-Json -Compress
            $global:AutoReleaseStubFiles = @(
                [pscustomobject]@{ filename = 'pnpm-lock.yaml'; status = 'modified' }
                [pscustomobject]@{ filename = 'eng/ignore-links.txt'; status = 'modified' }
                [pscustomobject]@{ filename = 'sdk/privatetrafficmanager/arm-privatetrafficmanager/src/index.ts'; status = 'added' }
            )

            $vars = Invoke-ResolveScript -Artifacts $artifacts -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['AutoReleaseSdkPullRequestUrl'] | Should -Be ''
            foreach ($index in 1..17) {
                $vars["ReleaseArtifact_core$index"] | Should -Be 'false'
            }
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 0
        }

        It "keeps direct package changes eligible with <Scenario>" -TestCases @(
            @{ Scenario = 'a shared lockfile'; File = 'sdk/core/abort-controller/src/index.ts'; Status = 'modified'; Previous = $null }
            @{ Scenario = 'a deleted file'; File = 'sdk/core/abort-controller/src/deleted.ts'; Status = 'removed'; Previous = $null }
            @{ Scenario = 'a rename out of the package'; File = 'sdk/other/package/src/index.ts'; Status = 'renamed'; Previous = 'sdk/core/abort-controller/src/index.ts' }
            @{ Scenario = 'a rename into the package'; File = 'sdk/core/abort-controller/src/index.ts'; Status = 'renamed'; Previous = 'sdk/other/package/src/index.ts' }
        ) {
            param($File, $Status, $Previous)
            $global:AutoReleaseStubFiles = @(
                [pscustomobject]@{ filename = 'pnpm-lock.yaml'; status = 'modified' }
                [pscustomobject]@{ filename = $File; status = $Status; previous_filename = $Previous }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-abort-controller","safeName":"azureabortcontroller"}]' `
                -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
            $vars['ReleaseArtifact_azureabortcontroller'] | Should -Be 'true'
            $payload = @($vars['AutoReleaseArtifactsJson'] | ConvertFrom-Json)
            $payload.Count | Should -Be 1
            $payload[0].name | Should -Be 'azure-abort-controller'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 1
            $global:AutoReleaseAzsdkCalls[0] | Should -Contain '@azure/abort-controller'
        }

        It "normalizes <Scenario> without requiring files to exist" -TestCases @(
            @{ Scenario = 'absolute package directories'; Directory = 'sdk/core/abort-controller'; Absolute = $true; File = 'sdk/core/abort-controller/src/index.ts' }
            @{ Scenario = 'relative package directories with dot segments'; Directory = './sdk/core/../core/abort-controller/'; Absolute = $false; File = 'sdk/core/abort-controller/src/index.ts' }
            @{ Scenario = 'Windows path separators'; Directory = 'sdk\core\abort-controller\'; Absolute = $false; File = 'sdk\core\abort-controller\src\index.ts' }
            @{ Scenario = 'package names containing wildcard characters'; Directory = 'sdk/core/package[1]'; Absolute = $false; File = 'sdk/core/package[1]/src/index.ts' }
            @{ Scenario = 'service-level package directories'; Directory = 'sdk/core'; Absolute = $false; File = 'sdk/core/client.go' }
        ) {
            param($Directory, $Absolute, $File)
            $global:AutoReleaseStubChangedPackages[0].DirectoryPath = if ($Absolute) {
                Join-Path $global:RepoRoot $Directory
            } else { $Directory }
            $global:AutoReleaseStubFiles = @(
                [pscustomobject]@{ filename = $File; status = 'modified' }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-abort-controller","safeName":"azureabortcontroller"}]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
            $vars['ReleaseArtifact_azureabortcontroller'] | Should -Be 'true'
        }

        It "only releases the directly changed subset of CI candidates" {
            $global:AutoReleaseStubChangedPackages += [pscustomobject]@{
                Name = '@azure/arm-privatetrafficmanager'; ArtifactName = 'azure-arm-privatetrafficmanager'
                DirectoryPath = 'sdk/privatetrafficmanager/arm-privatetrafficmanager'; IncludedForValidation = $false
            }
            $global:AutoReleaseStubFiles = @(
                [pscustomobject]@{ filename = 'pnpm-lock.yaml'; status = 'modified' }
                [pscustomobject]@{ filename = 'sdk/privatetrafficmanager/arm-privatetrafficmanager/src/index.ts'; status = 'added' }
            )

            $vars = Invoke-ResolveScript `
                -Artifacts '[{"name":"azure-abort-controller","safeName":"core"},{"name":"azure-arm-privatetrafficmanager","safeName":"arm"}]' `
                -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
            $vars['ReleaseArtifact_core'] | Should -Be 'false'
            $vars['ReleaseArtifact_arm'] | Should -Be 'true'
            $payload = @($vars['AutoReleaseArtifactsJson'] | ConvertFrom-Json)
            $payload.Count | Should -Be 1
            $payload[0].name | Should -Be 'azure-arm-privatetrafficmanager'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 1
            $global:AutoReleaseAzsdkCalls[0] | Should -Contain '@azure/arm-privatetrafficmanager'
        }

        It "still excludes validation-only packages even with direct changes" {
            $global:AutoReleaseStubChangedPackages[0].IncludedForValidation = $true
            $global:AutoReleaseStubFiles = @(
                [pscustomobject]@{ filename = 'sdk/core/abort-controller/src/index.ts'; status = 'modified' }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-abort-controller","safeName":"core"}]' `
                -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['ReleaseArtifact_core'] | Should -Be 'false'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 0
        }

        It "fails closed for a candidate without a package directory" {
            $global:AutoReleaseStubChangedPackages[0].DirectoryPath = ''

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-abort-controller","safeName":"core"}]' `
                -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['ReleaseArtifact_core'] | Should -Be 'false'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 0
        }
    }

    Context "for group-scoped artifacts (e.g. Java)" {
        BeforeEach {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = 200; IsEligible = $true; SkipReason = ''; PullRequest = [pscustomobject]@{ number = 200 } }
        }

        It "matches when the package group and name match the artifact groupId and name" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'azure-storage-blob'; ArtifactName = 'azure-storage-blob'; DirectoryPath = 'sdk/test/package'; Group = 'com.azure'; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-storage-blob","safeName":"azurestorageblob","groupId":"com.azure"}]'

            $vars['ReleaseArtifact_azurestorageblob'] | Should -Be 'true'
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'

            $payload = @($vars['AutoReleaseArtifactsJson'] | ConvertFrom-Json)
            $payload[0].groupId | Should -Be 'com.azure'
        }

        It "does not match when the package belongs to a different group" {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'azure-storage-blob'; ArtifactName = 'azure-storage-blob'; DirectoryPath = 'sdk/test/package'; Group = 'com.other'; IncludedForValidation = $false }
            )

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"azure-storage-blob","safeName":"azurestorageblob","groupId":"com.azure"}]'

            $vars['ReleaseArtifact_azurestorageblob'] | Should -Be 'false'
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
        }
    }

    Context "pull request link logging" {
        BeforeEach {
            $global:AutoReleaseStubChangedPackages = @(
                [pscustomobject]@{ Name = 'Pkg'; ArtifactName = 'Pkg'; DirectoryPath = 'sdk/test/package'; Group = $null; IncludedForValidation = $false }
            )
        }

        It "logs the pull request's html_url when the payload provides it" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{
                PullRequestNumber = 777; IsEligible = $true; SkipReason = ''
                PullRequest       = [pscustomobject]@{ number = 777; html_url = 'https://github.com/Azure/azure-sdk-for-net/pull/777' }
            }

            $log = & $script:scriptPath -CommitSha 'abc123' -RepoId 'Azure/azure-sdk-for-net' -Artifacts '[{"name":"Pkg","safeName":"Pkg"}]' -AuthToken 'fake-token' 6>&1 | Out-String

            $log | Should -Match 'https://github\.com/Azure/azure-sdk-for-net/pull/777'
            # The bare "PR #<number>" form should no longer appear in the log.
            $log | Should -Not -Match 'PR #777'
        }

        It 'reuses the same PR link in the status call and release-stage output' -TestCases @(
            @{ HtmlUrl = 'https://github.com/Azure/azure-sdk-for-net/pull/777' },
            @{ HtmlUrl = $null }
        ) {
            param($HtmlUrl)
            $pr = [pscustomobject]@{ number = 777 }
            if ($HtmlUrl) {
                $pr | Add-Member -NotePropertyName html_url -NotePropertyValue $HtmlUrl
            }
            $global:AutoReleaseStubRelease = [pscustomobject]@{
                PullRequestNumber = 777; IsEligible = $true; SkipReason = ''; PullRequest = $pr
            }

            $vars = Invoke-ResolveScript -Artifacts '[{"name":"Pkg","safeName":"Pkg"}]' -AzsdkExePath 'Invoke-AzsdkStub'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'true'
            $vars['AutoReleaseSdkPullRequestUrl'] | Should -Be 'https://github.com/Azure/azure-sdk-for-net/pull/777'
            $global:AutoReleaseAzsdkCalls.Count | Should -Be 1
            $call = $global:AutoReleaseAzsdkCalls[0]
            $index = [Array]::IndexOf($call, '--sdk-pull-request')
            $index | Should -BeGreaterThan -1
            $call[$index + 1] | Should -Be $vars['AutoReleaseSdkPullRequestUrl']
        }

        It "constructs a pull request link from the repo id and number when html_url is absent" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{
                PullRequestNumber = 654; IsEligible = $true; SkipReason = ''
                PullRequest       = [pscustomobject]@{ number = 654 }
            }

            $log = & $script:scriptPath -CommitSha 'abc123' -RepoId 'Azure/azure-sdk-for-python' -Artifacts '[{"name":"Pkg","safeName":"Pkg"}]' -AuthToken 'fake-token' 6>&1 | Out-String

            $log | Should -Match 'https://github\.com/Azure/azure-sdk-for-python/pull/654'
        }
    }

    Context "when there is nothing to release" {
        It "releases nothing when an eligible pull request's pipeline declares no artifacts" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = 9; IsEligible = $true; SkipReason = ''; PullRequest = [pscustomobject]@{ number = 9 } }

            $vars = Invoke-ResolveScript -Artifacts '[]'

            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $global:AutoReleaseGetPrPkgCalled | Should -BeFalse
        }

        It "treats invalid artifacts JSON as empty without failing" {
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = $null; IsEligible = $false; SkipReason = 'no PR'; PullRequest = $null }

            { Invoke-ResolveScript -Artifacts 'not-valid-json' } | Should -Not -Throw

            $vars = $global:AutoReleaseEmittedVars
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
        }
    }

    Context "when resolution fails" {
        It "fails closed and does not throw when the resolver raises an error" {
            $global:AutoReleaseThrowOnResolve = $true

            { Invoke-ResolveScript -Artifacts '[{"name":"pkg","safeName":"pkg"}]' } | Should -Not -Throw

            $vars = $global:AutoReleaseEmittedVars
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['ReleaseArtifact_pkg'] | Should -Be 'false'
        }

        It "fails closed when a failure occurs after the PR is deemed eligible" {
            # The PR resolves as eligible but package detection then throws. The catch block must re-emit
            # the fail-closed defaults so no partial release decision leaks downstream.
            $global:AutoReleaseStubRelease = [pscustomobject]@{ PullRequestNumber = 500; IsEligible = $true; SkipReason = ''; PullRequest = [pscustomobject]@{ number = 500 } }
            $global:AutoReleaseThrowOnGetPrPkg = $true

            { Invoke-ResolveScript -Artifacts '[{"name":"pkg","safeName":"pkg"}]' } | Should -Not -Throw

            $vars = $global:AutoReleaseEmittedVars
            $vars['HasAutoReleaseArtifacts'] | Should -Be 'false'
            $vars['AutoReleaseArtifactsJson'] | Should -Be '[]'
            $vars['AutoReleaseSdkPullRequestUrl'] | Should -Be ''
            $vars['ReleaseArtifact_pkg'] | Should -Be 'false'
        }
    }
}
