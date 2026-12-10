Import-Module Pester

Describe "Package-Naming-Helpers.ps1" -Tag "UnitTest" {
    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/Package-Naming-Helpers.ps1")

        function New-PackageWorkItem($displayName, $serviceName) {
            return @{
                id = 42
                fields = @{
                    "Custom.Package" = "azure-mgmt-widgets"
                    "Custom.GroupId" = $null
                    "Custom.PackageDisplayName" = $displayName
                    "Custom.ServiceName" = $serviceName
                    "Custom.PackageRepoPath" = "widgets"
                    "Custom.PackageType" = "mgmt"
                    "Custom.PackageTypeNewLibrary" = $true
                    "Custom.PackageVersionMajorMinor" = "1.0"
                }
            }
        }
    }

    Context "Test-PackageNameIsPlaceholder" {
        It "treats '<Name>' as a placeholder: <Expected>" -TestCases @(
            @{ Name = "unknown"; Expected = $true }
            @{ Name = " Unknown "; Expected = $true }
            @{ Name = ""; Expected = $true }
            @{ Name = $null; Expected = $true }
            @{ Name = "Key Vault"; Expected = $false }
        ) {
            param($Name, $Expected)
            Test-PackageNameIsPlaceholder $Name | Should -Be $Expected
        }
    }

    Context "Update-PackageWorkItemNames" {
        BeforeEach {
            $script:current = $null
            $script:patches = @()
            function Get-DevOpsRestHeaders { return @{} }
            function Invoke-RestMethod {
                param($Method, $Uri, $Headers, $Body, $ContentType, $MaximumRetryCount)
                if ($Method -eq "GET") { return $script:current }
                $script:patches += ,$Body
                return @{ id = 42; rev = 8; fields = @{ "System.Parent" = 7 } }
            }
            function FindOrCreatePackageGroupParent($serviceName, $packageDisplayName) {
                $script:parentLookup = "$serviceName|$packageDisplayName"
                return @{ id = 99 }
            }
            function UpdateWorkItemParent { throw "Reparenting must be part of the names update." }
            $pkg = [PSCustomObject]@{ DisplayName = "Resource Management - Widgets"; ServiceName = "Widgets" }
        }

        It "patches only the placeholder names, default title and parent in one revision-guarded update" {
            $script:current = New-PackageWorkItem "unknown" "unknown"
            $script:current.rev = 7
            $script:current.fields["System.Title"] = "Python - unknown - 1.0"
            $script:current.fields["System.Parent"] = 5
            $script:current.relations = @(
                @{ rel = "System.LinkTypes.Related"; url = "https://dev.azure.com/azure-sdk/_apis/wit/workItems/3" }
                @{ rel = "System.LinkTypes.Hierarchy-Reverse"; url = "https://dev.azure.com/azure-sdk/_apis/wit/workItems/5" }
            )
            $result = Update-PackageWorkItemNames "Python" (New-PackageWorkItem "unknown" "unknown") $pkg "1.0"

            $result.rev | Should -Be 8
            $script:patches.Count | Should -Be 1
            $operations = $script:patches[0] | ConvertFrom-Json
            $operations[0].op | Should -Be "test"
            $operations[0].path | Should -Be "/rev"
            $operations[0].value | Should -Be 7
            ($operations | Where-Object path -eq "/fields/Custom.PackageDisplayName").value | Should -Be "Resource Management - Widgets"
            ($operations | Where-Object path -eq "/fields/Custom.ServiceName").value | Should -Be "Widgets"
            ($operations | Where-Object path -eq "/fields/System.Title").value | Should -Be "Python - Resource Management - Widgets - 1.0"
            $operations.path | Should -Not -Contain "/fields/System.State"
            $operations.path | Should -Contain "/relations/1"
            $operations.path | Should -Not -Contain "/relations/0"
            ($operations | Where-Object path -eq "/relations/-").value.url | Should -Be "https://dev.azure.com/azure-sdk/_apis/wit/workItems/99"
            $script:parentLookup | Should -Be "Widgets|Resource Management - Widgets"
        }

        It "does not touch relations when the parent is already correct" {
            $script:current = New-PackageWorkItem "unknown" "unknown"
            $script:current.rev = 7
            $script:current.fields["System.Parent"] = 99
            Update-PackageWorkItemNames "Python" (New-PackageWorkItem "unknown" "unknown") $pkg "1.0" | Out-Null

            ($script:patches[0] | ConvertFrom-Json).path | Where-Object { $_ -like "/relations*" } | Should -Be $null
        }

        It "keeps a title that was edited by hand" {
            $script:current = New-PackageWorkItem "unknown" "unknown"
            $script:current.rev = 7
            $script:current.fields["System.Title"] = "Widgets preview"
            Update-PackageWorkItemNames "Python" (New-PackageWorkItem "unknown" "unknown") $pkg "1.0" | Out-Null

            ($script:patches[0] | ConvertFrom-Json).path | Should -Not -Contain "/fields/System.Title"
        }

        It "does not patch when the names were set since the work item was read" {
            $script:current = New-PackageWorkItem "Someone Else - Widgets" "Other"
            $script:current.rev = 9
            $workItem = New-PackageWorkItem "unknown" "unknown"
            $result = Update-PackageWorkItemNames "Python" $workItem $pkg "1.0"

            $script:patches.Count | Should -Be 0
            $result | Should -Be $workItem
        }

        It "never touches names that are already set" {
            $workItem = New-PackageWorkItem "Resource Management - Widgets" "Widgets"
            Update-PackageWorkItemNames "Python" $workItem ([PSCustomObject]@{ DisplayName = "Other"; ServiceName = "Other" }) "1.0" | Out-Null
            $script:patches.Count | Should -Be 0
        }

        It "does nothing when no real names are passed" {
            $placeholders = [PSCustomObject]@{ DisplayName = "unknown"; ServiceName = "unknown" }
            Update-PackageWorkItemNames "Python" (New-PackageWorkItem "unknown" "unknown") $placeholders "1.0" | Out-Null
            $script:patches.Count | Should -Be 0
        }

        It "returns the original work item when the update fails" {
            function Invoke-RestMethod { throw "TF26071: This work item has been changed by someone else" }
            $workItem = New-PackageWorkItem "unknown" "unknown"
            $result = Update-PackageWorkItemNames "Python" $workItem $pkg "1.0" -WarningAction SilentlyContinue
            $result | Should -Be $workItem
        }
    }

    Context "FindOrCreateClonePackageWorkItem" {
        BeforeEach {
            $script:createdPkg = $null
            $script:latest = $null
            function FindPackageWorkItem { return $null }
            function FindLatestPackageWorkItem { return $script:latest }
            function GetWorkItemRelatedLinkIds { return @() }
            function CreateOrUpdatePackageWorkItem($lang, $pkg) {
                $script:createdPkg = $pkg
                return @{ id = 1 }
            }
        }

        It "keeps passed names when the latest work item only has placeholders" {
            $script:latest = New-PackageWorkItem "unknown" "unknown"
            $pkg = [PSCustomObject]@{ Package = "azure-mgmt-widgets"; DisplayName = "Resource Management - Widgets"; ServiceName = "Widgets"; RepoPath = "widgets" }
            FindOrCreateClonePackageWorkItem "Python" $pkg "2.0" | Out-Null

            $script:createdPkg.DisplayName | Should -Be "Resource Management - Widgets"
            $script:createdPkg.ServiceName | Should -Be "Widgets"
        }

        It "copies real names from the latest work item" {
            $script:latest = New-PackageWorkItem "Resource Management - Widgets" "Widgets"
            $pkg = [PSCustomObject]@{ Package = "azure-mgmt-widgets"; DisplayName = "unknown"; ServiceName = "unknown"; RepoPath = "widgets" }
            FindOrCreateClonePackageWorkItem "Python" $pkg "2.0" | Out-Null

            $script:createdPkg.DisplayName | Should -Be "Resource Management - Widgets"
            $script:createdPkg.ServiceName | Should -Be "Widgets"
        }
    }

    Context "Resolve-PackageWorkItemNames" {
        BeforeEach {
            $script:latest = $null
            $script:proposal = $null
            $script:proposalCalls = 0
            $script:lookupLanguage = $null
            $script:toolLanguage = $null
            function FindLatestPackageWorkItem($lang) {
                $script:lookupLanguage = $lang
                return $script:latest
            }
            function Get-ProposedPackageNames($Language) {
                $script:proposalCalls++
                $script:toolLanguage = $Language
                return $script:proposal
            }
            $packageInfo = [PSCustomObject]@{ Name = "azure-mgmt-widgets"; Group = ""; ArtifactName = "azure-mgmt-widgets" }
            $resolveArgs = @{ PackageInfo = $packageInfo; PackageInfoFile = "pkg.json"; Language = "python"; LanguageDisplayName = "Python"; OutputDirectory = $TestDrive }
        }

        It "uses real names from the latest work item without running brand-keeper" {
            $script:latest = New-PackageWorkItem "Resource Management - Widgets" "Widgets"
            $names = Resolve-PackageWorkItemNames @resolveArgs

            $names.DisplayName | Should -Be "Resource Management - Widgets"
            $script:proposalCalls | Should -Be 0
        }

        It "uses a proposal with <Confidence> confidence: <Accepted>" -TestCases @(
            @{ Confidence = "high"; Accepted = $true }
            @{ Confidence = "medium"; Accepted = $true }
            @{ Confidence = "low"; Accepted = $false }
        ) {
            param($Confidence, $Accepted)
            $script:latest = New-PackageWorkItem "unknown" "unknown"
            $script:proposal = [PSCustomObject]@{ DisplayName = "Resource Management - Widgets"; ServiceName = "Widgets"; Confidence = $Confidence }
            $names = Resolve-PackageWorkItemNames @resolveArgs

            $expected = if ($Accepted) { "Widgets" } else { "unknown" }
            $names.ServiceName | Should -Be $expected
        }

        It "looks up work items by display name and runs brand-keeper with `$Language" {
            Resolve-PackageWorkItemNames @resolveArgs | Out-Null

            $script:lookupLanguage | Should -Be "Python"
            $script:toolLanguage | Should -Be "python"
        }

        It "keeps 'unknown' when looking up work items fails" {
            function FindLatestPackageWorkItem { throw "az boards failed" }
            $names = Resolve-PackageWorkItemNames @resolveArgs -WarningAction SilentlyContinue

            $names.DisplayName | Should -Be "unknown"
            $names.ServiceName | Should -Be "unknown"
        }

        It "keeps 'unknown' for unsupported languages" {
            $resolveArgs.Language = "go"
            $resolveArgs.LanguageDisplayName = "Go"
            $names = Resolve-PackageWorkItemNames @resolveArgs

            $names.DisplayName | Should -Be "unknown"
            $script:proposalCalls | Should -Be 0
        }
    }

    Context "Get-ProposedPackageNames" {
        BeforeEach {
            $script:savedToken = $env:COPILOT_GITHUB_TOKEN
            $env:COPILOT_GITHUB_TOKEN = "token"
            $script:BrandKeeperInstalled = $true
            $script:BrandKeeperNode = "node"
            $script:BrandKeeperDeadline = $null
            $script:toolOutput = $null
            $script:toolExitCode = 0
            $script:toolCalls = @()
            function Invoke-BrandKeeperProcess($FilePath, $ArgumentList, $TimeoutSeconds) {
                $script:toolCalls += ,@{ Arguments = $ArgumentList; Timeout = $TimeoutSeconds }
                if ($null -ne $script:toolOutput) {
                    $outputFile = $ArgumentList[[array]::IndexOf($ArgumentList, '--output') + 1]
                    $script:toolOutput | Set-Content $outputFile
                }
                return $script:toolExitCode
            }
            $outputFile = Join-Path $TestDrive "names.json"
            Remove-Item $outputFile -ErrorAction SilentlyContinue
        }

        AfterEach {
            $env:COPILOT_GITHUB_TOKEN = $script:savedToken
        }

        It "returns the proposal written by brand-keeper" {
            $script:toolOutput = '{"DisplayName":"Resource Management - Widgets","ServiceName":"Widgets","Confidence":"high"}'
            $proposal = Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile

            $proposal.ServiceName | Should -Be "Widgets"
            $arguments = $script:toolCalls[0].Arguments
            $arguments[[array]::IndexOf($arguments, '--timeout-seconds') + 1] | Should -Be "300"
            $script:toolCalls[0].Timeout | Should -Be 330
        }

        It "rejects names that are unsafe for WIQL or Invoke-Expression: <DisplayName>" -TestCases @(
            @{ DisplayName = "Widgets' OR 1=1" }
            @{ DisplayName = 'Widgets $(Remove-Item x)' }
            @{ DisplayName = 'Widgets "quoted"' }
            @{ DisplayName = "unknown" }
        ) {
            param($DisplayName)
            $script:toolOutput = @{ DisplayName = $DisplayName; ServiceName = "Widgets"; Confidence = "high" } | ConvertTo-Json
            Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile -WarningAction SilentlyContinue | Should -Be $null
        }

        It "ignores malformed output under strict mode: <Output>" -TestCases @(
            @{ Output = '{"DisplayName":"Widgets","ServiceName":"Widgets"}' }
            @{ Output = '{"DisplayName":"Widgets","ServiceName":"Widgets","Confidence":"certain"}' }
            @{ Output = '{"DisplayName":["Widgets"],"ServiceName":"Widgets","Confidence":"high"}' }
            @{ Output = '[1, 2]' }
            @{ Output = 'not json' }
        ) {
            param($Output)
            Set-StrictMode -Version 3
            $script:toolOutput = $Output
            Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile -WarningAction SilentlyContinue | Should -Be $null
        }

        It "returns nothing when brand-keeper fails or is stopped: <ExitCode>" -TestCases @(
            @{ ExitCode = 1 }
            @{ ExitCode = $null }
        ) {
            param($ExitCode)
            $script:toolOutput = '{"DisplayName":"Widgets","ServiceName":"Widgets","Confidence":"high"}'
            $script:toolExitCode = $ExitCode
            Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile -WarningAction SilentlyContinue | Should -Be $null
        }

        It "skips once the naming time budget is used up" {
            $script:BrandKeeperDeadline = [DateTime]::UtcNow.AddSeconds(45)
            Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile -WarningAction SilentlyContinue | Should -Be $null
            $script:toolCalls.Count | Should -Be 0
        }

        It "skips when the Copilot token is missing or an unresolved pipeline macro" -TestCases @(
            @{ Token = "" }
            @{ Token = '$(COPILOT_GITHUB_TOKEN)' }
        ) {
            param($Token)
            $env:COPILOT_GITHUB_TOKEN = $Token
            Get-ProposedPackageNames -PackageInfoFile "pkg.json" -Language "python" -OutputFile $outputFile | Should -Be $null
            $script:toolCalls.Count | Should -Be 0
        }
    }

    Context "Get-NpmInvocation" {
        It "runs npm directly outside Windows" {
            $invocation = Get-NpmInvocation -NodePath "/usr/bin/node" -NpmPath "/usr/bin/npm" -OnWindows $false
            $invocation.FilePath | Should -Be "/usr/bin/npm"
            $invocation.Arguments.Count | Should -Be 0
        }

        It "runs npm-cli.js with node on Windows, since npm.cmd needs a shell" {
            $nodeDir = Join-Path $TestDrive "nodejs"
            New-Item -ItemType Directory (Join-Path $nodeDir "node_modules/npm/bin") -Force | Out-Null
            Set-Content (Join-Path $nodeDir "node_modules/npm/bin/npm-cli.js") ""
            $invocation = Get-NpmInvocation -NodePath (Join-Path $nodeDir "node.exe") -NpmPath (Join-Path $nodeDir "npm.cmd") -OnWindows $true

            $invocation.FilePath | Should -Be (Join-Path $nodeDir "node.exe")
            $invocation.Arguments[0] | Should -Be (Join-Path $nodeDir "node_modules/npm/bin/npm-cli.js")
        }

        It "returns nothing on Windows when npm-cli.js is missing" {
            Get-NpmInvocation -NodePath "C:/node/node.exe" -NpmPath (Join-Path $TestDrive "missing/npm.cmd") -OnWindows $true | Should -Be $null
        }
    }

    Context "Invoke-BrandKeeperProcess" {
        It "returns the exit code" {
            $pwsh = (Get-Process -Id $PID).Path
            Invoke-BrandKeeperProcess -FilePath $pwsh -ArgumentList @('-NoProfile', '-Command', 'exit 3') -TimeoutSeconds 30 | Should -Be 3
        }

        It "stops a process that runs past the time limit" {
            $pwsh = (Get-Process -Id $PID).Path
            $elapsed = Measure-Command {
                $result = Invoke-BrandKeeperProcess -FilePath $pwsh -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep 60') -TimeoutSeconds 2 -WarningAction SilentlyContinue
            }
            $result | Should -Be $null
            $elapsed.TotalSeconds | Should -BeLessThan 20
        }
    }
}
