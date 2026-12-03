<#
```
Invoke-Pester -Output Detailed $PSScriptRoot/Service-Readme-Generation-Tests.ps1
```
#>

Import-Module Pester
Set-StrictMode -Version Latest

BeforeAll {
    . $PSScriptRoot/../../../common/scripts/Helpers/Service-Level-Readme-Automation-Helpers.ps1
    . $PSScriptRoot/../../../common/scripts/Helpers/Metadata-Helpers.ps1
    . $PSScriptRoot/../../../common/scripts/common.ps1
    . $PSScriptRoot/Service.Readme.Generation.Helpers.ps1

    Mock Get-Date {return "2022-11-01"}

    function Backup-File($targetPath, $backupFolder) {
        if (!(Test-Path $targetPath)) {
            return $null
        }
        $fileName = (Split-Path $targetPath -leaf)
        $backupFile = "$backupFolder/temp-$fileName"
        $null = New-Item $backupFile -ItemType "file" -Force
        $null = Copy-Item $targetPath -Destination $backupFile
        return $backupFile
    }
    function Reset-File($targetPath, $backupFile) {
        if ($backupFile) {
            $null = Copy-Item $backupFile -Destination $targetPath
        }
    }

    if (!(Test-Path "$PSScriptRoot/outputs")) {
        New-Item "$PSScriptRoot/outputs/path-to-readme/preview" -ItemType Directory
        New-Item "$PSScriptRoot/outputs/path-to-readme/latest" -ItemType Directory
    }
}

AfterAll {
    Remove-Item "$PSScriptRoot/backup*" -Recurse
    Remove-Item "$PSScriptRoot/outputs" -Recurse
}

# Test plan:
# 1. Tests on no service readme with single package. Expect to generate one with metadata and one table.
# 2. Tests on no service readme with multiple packages. Expect to generate one with metadata and one table and sorted by type(client, mgmt).
# 3. Tests on existing service readme with real content. Expect to update metadata only.
# 4. Tests on the generated service readme with different mgmt/client packages. Expect no updates.
# 5. Tests on the generated service readme with the same mgmt/client packages. Expect no updates.
Describe "generate-service-level-readme" -Tag "UnitTest" {
    # Passed cases
    It "Generate service readme if readme not exist" -TestCases @(
        @{ packageInfoFile = "$PSScriptRoot/inputs/package1.json"; serviceName = "service name 1"; moniker = "preview"}
        @{ packageInfoFile = "$PSScriptRoot/inputs/package2.json"; serviceName = "service name 2"; moniker = "latest"}
        @{ packageInfoFile = "$PSScriptRoot/inputs/package3.json"; serviceName = "service name 3"; moniker = "preview"}
    ) {
        $packageInfos = Get-Content $packageInfoFile -Raw | ConvertFrom-Json
        $normalizedServiceName = ServiceLevelReadmeNameStyle -serviceName $serviceName
        generate-service-level-readme -docRepoLocation "$PSScriptRoot/outputs/" -readmeBaseName $normalizedServiceName -pathPrefix "path-to-readme" -packageInfos $packageInfos `
            -serviceName $serviceName -moniker $moniker -author "github-alias" -msAuthor "msalias" -msService "ms-service"
        $indexReadme = "$PSScriptRoot/outputs/path-to-readme/$moniker/$normalizedServiceName-index.md"
        $serviceReadme = "$PSScriptRoot/outputs/path-to-readme/$moniker/$normalizedServiceName.md"
        (Get-Content $indexReadme) | Should -Be (Get-Content "$PSScriptRoot/inputs/expected/$moniker/$normalizedServiceName-index.md")
        (Get-Content $serviceReadme) | Should -Be (Get-Content "$PSScriptRoot/inputs/expected/$moniker/$normalizedServiceName.md")
    }
    # Failed cases
    It "No packages passed to generate service readme function" -TestCases @(
        @{ serviceName = "Not exist"; moniker = "preview"}
    ) {
        generate-service-level-readme -docRepoLocation "$PSScriptRoot/outputs/" -readmeBaseName "not-exist" -pathPrefix "path-to-readme" -packageInfos @() `
            -serviceName $serviceName -moniker $moniker -author "github-alias" -msAuthor "msalias" -msService "ms-service" 2>$null
        $indexReadme = "$PSScriptRoot/outputs/path-to-readme/preview/$normalizedServiceName-index.md"
        $serviceReadme = "$PSScriptRoot/outputs/path-to-readme/preview/$normalizedServiceName.md"
        (Test-Path $indexReadme) | Should -BeFalse
        (Test-Path $serviceReadme) | Should -BeFalse
    }

    # Passed cases
    It "Generate service readme when readme exsits" -TestCases @(
        @{ packageInfoFile = "$PSScriptRoot/inputs/package4.json"; serviceName = "service name 4"; moniker = "latest"}
        @{ packageInfoFile = "$PSScriptRoot/inputs/package4.json"; serviceName = "service name 5"; moniker = "preview"}
        @{ packageInfoFile = "$PSScriptRoot/inputs/package4.json"; serviceName = "service name 6"; moniker = "preview"}
    ) {
        $normalizedServiceName = ServiceLevelReadmeNameStyle -serviceName $serviceName
        $expectedIndexReadme = "$PSScriptRoot/inputs/expected/$moniker/$normalizedServiceName-index.md"
        $expectedServiceReadme = "$PSScriptRoot/inputs/expected/$moniker/$normalizedServiceName.md"
        $actualIndexReadme = "$PSScriptRoot/inputs/actual/$moniker/$normalizedServiceName-index.md"
        $actualServiceReadme = "$PSScriptRoot/inputs/actual/$moniker/$normalizedServiceName.md"
        Backup-File $actualIndexReadme "$PSScriptRoot/backup"
        Backup-File $actualServiceReadme "$PSScriptRoot/backup"
        $packageInfos = Get-Content $packageInfoFile -Raw | ConvertFrom-Json
        generate-service-level-readme -docRepoLocation "$PSScriptRoot/inputs/" -readmeBaseName $normalizedServiceName -pathPrefix "actual" -packageInfos $packageInfos `
            -serviceName $serviceName -moniker $moniker -author "github-alias" -msAuthor "msalias" -msService "ms-service"
        (Get-Content $actualIndexReadme) | Should -Be (Get-Content $expectedIndexReadme)
        (Get-Content $actualServiceReadme) | Should -Be (Get-Content $expectedServiceReadme)
        $backupIndexFile = "$PSScriptRoot/backup/temp-$normalizedServiceName-index.md"
        $backupServiceFile = "$PSScriptRoot/backup/temp-$normalizedServiceName.md"
        Reset-File $actualIndexReadme $backupIndexFile
        Reset-File $actualServiceReadme $backupServiceFile
    }

    # Failed cases
    It "No packages passed to service readme function" -TestCases @(
        @{ serviceName = "service name 7"; moniker = "latest"}
    ) {
        $normalizedServiceName = ServiceLevelReadmeNameStyle -serviceName $serviceName
        $serviceReadme = "$PSScriptRoot/inputs/actual/latest/$normalizedServiceName.md"
        $indexReadme = "$PSScriptRoot/inputs/actual/latest/$normalizedServiceName-index.md"
        Backup-File $serviceReadme "$PSScriptRoot/backup"
        $errorThrown = $false
        generate-service-level-readme -docRepoLocation "$PSScriptRoot/inputs" -readmeBaseName "not-exist" -pathPrefix "actual" -packageInfos @() `
            -serviceName $serviceName -moniker $moniker -author "github-alias" -msAuthor "msalias" -msService "ms-service" 2>$null
        
        $expectedServiceName = "$PSScriptRoot/inputs/actual/latest/$normalizedServiceName.md"
        (Test-Path $indexReadme) | Should -BeFalse
        (Get-Content $serviceReadme -Raw) | Should -Be (Get-Content $expectedServiceName -Raw)
        $backupServiceFile = "$PSScriptRoot/backup/temp-$normalizedServiceName.md"
        Reset-File $serviceReadme $backupServiceFile
    }
}

Describe "generate-markdown-table" -Tag "UnitTest" {
    It "Links external packages to their RepoPath repository and in-repo packages to DirectoryPath" {
        $packageInfos = @(
            # External packages have no DirectoryPath; existing Functions entries were already linked to the language repo root
            [PSCustomObject]@{ Package = "@azure/connectors"; DisplayName = "Connectors"; Type = "client"; RepoPath = "https://github.com/Azure/Connectors-NodeJS-SDK"; DirectoryPath = "" }
            [PSCustomObject]@{ Package = "@azure/functions-extensions-connectors"; DisplayName = "Functions Extensions Connectors"; Type = "client"; RepoPath = "https://github.com/Azure/azure-functions-nodejs-extensions/" }
            [PSCustomObject]@{ Package = "@azure/functions"; DisplayName = "Azure Functions"; Type = "client"; RepoPath = "https://github.com/Azure/azure-functions-nodejs-library"; DirectoryPath = "" }
            [PSCustomObject]@{ Package = "durable-functions"; DisplayName = "Durable Functions"; Type = "client"; RepoPath = "https://github.com/Azure/azure-functions-durable-js"; DirectoryPath = "" }
            [PSCustomObject]@{ Package = "@azure/microsoft-org"; DisplayName = "Microsoft Org"; Type = "client"; RepoPath = "https://github.com/microsoft/some-repo/tree/@scope/pkg_1.0.0+build/sub"; DirectoryPath = "" }
            # In-repo packages keep the DirectoryPath link even when RepoPath is a valid monorepo URL
            [PSCustomObject]@{ Package = "@azure/storage-blob"; DisplayName = "Storage Blob"; Type = "client"; RepoPath = "storage"; DirectoryPath = "sdk/storage/storage-blob" }
            [PSCustomObject]@{ Package = "@azure/monorepo"; DisplayName = "Monorepo"; Type = "client"; RepoPath = "https://github.com/Azure/azure-sdk-for-js/tree/main/sdk/monorepo"; DirectoryPath = "sdk/other/monorepo" }
            [PSCustomObject]@{ Package = "@azure/tag-ref"; DisplayName = "Tag Ref"; Type = "client"; RepoPath = "https://github.com/Azure/azure-sdk-for-js/tree/@azure-rest/ai-anomaly-detector_1.0.0-beta.1/sdk/x"; DirectoryPath = "sdk/other/tag-ref" }
            [PSCustomObject]@{ Package = "@azure/no-directory"; DisplayName = "No Directory"; Type = "client"; RepoPath = "NA" }
        )
        # Untrusted or malformed RepoPath values must fall back to the DirectoryPath link
        $fallbackRepoPaths = @{
            "other-org" = "https://github.com/contoso/some-repo"
            "lookalike-org" = "https://github.com/Azure1/repo"
            "org-only" = "https://github.com/Azure/"
            "markdown-injection" = "https://github.com/Azure/x)[a](https://evil.test)"
            "table-break" = "https://github.com/Azure/x|extra"
            "query" = "https://github.com/Azure/repo?x=1"
            "fragment" = "https://github.com/Azure/repo#x"
            "query-and-fragment" = "https://github.com/Azure/x?q=1#f"
            "port" = "https://github.com:8443/Azure/repo"
            "dot-segment" = "https://github.com/Azure/../evil/x"
            "non-source-path" = "https://github.com/Azure/x/issues"
        }
        foreach ($name in $fallbackRepoPaths.Keys) {
            $packageInfos += [PSCustomObject]@{ Package = "@azure/$name"; DisplayName = $name; Type = "client"; RepoPath = $fallbackRepoPaths[$name]; DirectoryPath = "sdk/fallback/$name" }
            $packageInfos += [PSCustomObject]@{ Package = "@azure/$name-empty"; DisplayName = "$name-empty"; Type = "client"; RepoPath = $fallbackRepoPaths[$name]; DirectoryPath = "" }
        }
        generate-markdown-table -readmeFolder $TestDrive -readmeName "table.md" -packageInfos $packageInfos -moniker "latest"
        $content = Get-Content (Join-Path $TestDrive "table.md") -Raw

        $content | Should -Match ([regex]::Escape("[@azure/connectors](@azure/connectors/test)|[GitHub](https://github.com/Azure/Connectors-NodeJS-SDK)|"))
        $content | Should -Match ([regex]::Escape("[@azure/functions-extensions-connectors](@azure/functions-extensions-connectors/test)|[GitHub](https://github.com/Azure/azure-functions-nodejs-extensions)|"))
        $content | Should -Match ([regex]::Escape("[@azure/functions](@azure/functions/test)|[GitHub](https://github.com/Azure/azure-functions-nodejs-library)|"))
        $content | Should -Match ([regex]::Escape("[durable-functions](durable-functions/test)|[GitHub](https://github.com/Azure/azure-functions-durable-js)|"))
        $content | Should -Match ([regex]::Escape("[@azure/microsoft-org](@azure/microsoft-org/test)|[GitHub](https://github.com/microsoft/some-repo/tree/@scope/pkg_1.0.0+build/sub)|"))
        $content | Should -Match ([regex]::Escape("[GitHub](github.com/blob/main/sdk/storage/storage-blob)|"))
        $content | Should -Match ([regex]::Escape("[@azure/monorepo](@azure/monorepo/test)|[GitHub](github.com/blob/main/sdk/other/monorepo)|"))
        $content | Should -Match ([regex]::Escape("[@azure/tag-ref](@azure/tag-ref/test)|[GitHub](github.com/blob/main/sdk/other/tag-ref)|"))
        $content | Should -Match ([regex]::Escape("[@azure/no-directory](@azure/no-directory/test)|[GitHub](github.com)|"))
        foreach ($name in $fallbackRepoPaths.Keys) {
            $content | Should -Match ([regex]::Escape("[@azure/$name](@azure/$name/test)|[GitHub](github.com/blob/main/sdk/fallback/$name)|"))
            $content | Should -Match ([regex]::Escape("[@azure/$name-empty](@azure/$name-empty/test)|[GitHub](github.com/blob/main/)|"))
        }
        $content | Should -Not -Match ([regex]::Escape("evil"))
    }
}
