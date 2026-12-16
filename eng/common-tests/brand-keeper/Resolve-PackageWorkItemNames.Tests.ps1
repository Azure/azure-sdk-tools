Import-Module Pester

Describe "Resolve-PackageWorkItemNames.ps1" -Tag "UnitTest" {
    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")
        . (Join-Path $PSScriptRoot "../../common/brand-keeper/Resolve-PackageWorkItemNames.ps1")
    }

    Context "Test-SafePackageName" {
        It "accepts '<Name>'" -TestCases @(
            @{ Name = "Key Vault - Secrets" }
            @{ Name = "Resource Management - Edge Operator" }
            @{ Name = "Cosmos Spark 3" }
        ) {
            param($Name)
            Test-SafePackageName $Name 80 | Should -BeTrue
        }

        It "rejects <Case>" -TestCases @(
            @{ Case = "an ampersand"; Name = "Weights & Biases" }
            @{ Case = "a period"; Name = "Cosmos Spark 3.5" }
            @{ Case = "a quote"; Name = 'Contoso "Pwned"' }
            @{ Case = "an apostrophe"; Name = "Widgets' OR 1=1" }
            @{ Case = "a subexpression"; Name = '$(Invoke-Thing)' }
            @{ Case = "a backtick"; Name = 'Widgets`n' }
            @{ Case = "a newline"; Name = "Key Vault`nSecrets" }
            @{ Case = "a non-ASCII letter"; Name = "Wídgets" }
            @{ Case = "a leading hyphen"; Name = "-Widgets" }
            @{ Case = "a name over the limit"; Name = "A" * 81 }
            @{ Case = "a non-string"; Name = @("Widgets") }
        ) {
            param($Name)
            Test-SafePackageName $Name 80 | Should -BeFalse
        }
    }

    Context "Resolve-PackageWorkItemNames" {
        BeforeAll {
            $script:pkg = [PSCustomObject]@{ Name = "azure-mgmt-widgets"; Group = $null }
            $BrandKeeperInstallPath = Join-Path $TestDrive "brand-keeper-tool-path"

            function Resolve-TestNames($Language = "python") {
                return Resolve-PackageWorkItemNames -PackageInfo $script:pkg -PackageInfoFile "pkg.json" `
                    -Language $Language -LanguageDisplayName "Python" -RepoRoot "/repo" -WarningAction SilentlyContinue
            }
        }

        BeforeEach {
            $env:COPILOT_GITHUB_TOKEN = "token"
            $script:latest = $null
            $script:installExit = 0
            $script:installArgs = $null
            $script:execArgs = $null
            $script:execExit = 0
            $script:execOutput = '{"DisplayName":"Resource Management - Widgets","ServiceName":"Widgets","Confidence":"low"}'
            function FindLatestPackageWorkItem { return $script:latest }
            function npm {
                if ($args -contains "install") {
                    $script:installArgs = $args
                    $global:LASTEXITCODE = $script:installExit
                    return
                }
                $script:execArgs = $args
                $global:LASTEXITCODE = $script:execExit
                return $script:execOutput
            }
        }

        AfterAll {
            Remove-Item Env:COPILOT_GITHUB_TOKEN -ErrorAction SilentlyContinue
        }

        It "uses the names when brand-keeper exits 0, whatever the confidence" {
            $names = Resolve-TestNames
            $names.DisplayName | Should -Be "Resource Management - Widgets"
            $names.ServiceName | Should -Be "Widgets"
            $version = (Get-Content -Raw (Join-Path $PSScriptRoot "../../common/brand-keeper/version.txt")).Trim()
            ($script:installArgs -join " ") | Should -Be "--prefix $BrandKeeperInstallPath install --no-save --no-audit --no-fund @azure-tools/brand-keeper@$version"
            Join-Path $BrandKeeperInstallPath ".npmrc" | Should -Exist
            ($script:execArgs -join " ") | Should -Match "^--prefix .+ exec --no -- brand-keeper propose .*--language python .*--repo-root /repo"
        }

        It "does not run brand-keeper when npm install fails" {
            $script:installExit = 1
            (Resolve-TestNames).DisplayName | Should -Be "unknown"
            $script:execArgs | Should -BeNullOrEmpty
        }

        It "does not run brand-keeper when the package already has a work item" {
            $script:latest = @{ id = 1 }
            (Resolve-TestNames).DisplayName | Should -Be "unknown"
            $script:installArgs | Should -BeNullOrEmpty
            $script:execArgs | Should -BeNullOrEmpty
        }

        It "keeps 'unknown' for <Case>" -TestCases @(
            @{ Case = "a non-zero exit code"; Exit = 1; Output = "" }
            @{ Case = "output that isn't JSON"; Exit = 0; Output = "not json" }
            @{ Case = "missing names"; Exit = 0; Output = '{"Confidence":"high"}' }
            @{ Case = "names with an ampersand"; Exit = 0; Output = '{"DisplayName":"Weights & Biases","ServiceName":"Weights & Biases"}' }
            @{ Case = "names with a period"; Exit = 0; Output = '{"DisplayName":"Spark 3.5","ServiceName":"Spark"}' }
        ) {
            param($Exit, $Output)
            $script:execExit = $Exit
            $script:execOutput = $Output
            $names = Resolve-TestNames
            $names.DisplayName | Should -Be "unknown"
            $names.ServiceName | Should -Be "unknown"
        }

        It "does not run brand-keeper when the Copilot token is <Case>" -TestCases @(
            @{ Case = "missing"; Token = "" }
            @{ Case = "an unresolved pipeline macro"; Token = '$(COPILOT_GITHUB_TOKEN)' }
        ) {
            param($Token)
            $env:COPILOT_GITHUB_TOKEN = $Token
            (Resolve-TestNames).DisplayName | Should -Be "unknown"
            $script:execArgs | Should -BeNullOrEmpty
        }

        It "does not run brand-keeper for unsupported languages" {
            (Resolve-TestNames -Language "go").DisplayName | Should -Be "unknown"
            $script:execArgs | Should -BeNullOrEmpty
        }

        It "keeps 'unknown' when looking up work items fails" {
            function FindLatestPackageWorkItem { throw "az boards failed" }
            (Resolve-TestNames).DisplayName | Should -Be "unknown"
        }
    }
}
