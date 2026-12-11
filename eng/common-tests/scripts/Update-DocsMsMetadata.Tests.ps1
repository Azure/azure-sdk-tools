Import-Module Pester

BeforeAll {
    $script:ScriptPath = Join-Path $PSScriptRoot "..\..\common\scripts\Update-DocsMsMetadata.ps1"
    $templatePath = Join-Path $PSScriptRoot "..\..\common\pipelines\templates\steps\docsms-ensure-validation.yml"
    $template = Get-Content $templatePath -Raw
    $script:ValidationStep = [regex]::Match($template, '(?s)- pwsh: \|\r?\n(.*?)  displayName:').Groups[1].Value

    function Validate-Unknown-DocMsPackages($PackageInfos) {
        return $PackageInfos.Name -eq '@azure/valid'
    }

    function Get-Unknown-DocsMsMetadataForPackage($PackageInfo) {
        return @{ LatestReadMeLocation = ''; PreviewReadMeLocation = '' }
    }
}

Describe "Docs metadata validation reporting" -Tag "UnitTest" {
    BeforeEach {
        $script:OriginalTeamProjectId = $env:SYSTEM_TEAMPROJECTID
        $env:SYSTEM_TEAMPROJECTID = 'test-project'
        Mock Invoke-RestMethod { return "Package,Hide,New`n@azure/valid,false,true" }
        $script:PackagePaths = @()
        foreach ($name in @('valid', 'failed-one', 'failed-two')) {
            $path = Join-Path $TestDrive "$name.json"
            @{
                Name = "@azure/$name"
                Version = '1.0.0'
                DevVersion = ''
                Group = ''
                ReadMePath = ''
            } | ConvertTo-Json | Set-Content $path
            $script:PackagePaths += $path
        }
    }

    AfterEach {
        $env:SYSTEM_TEAMPROJECTID = $script:OriginalTeamProjectId
    }

    It "Annotates each failure and reports only failed package identities" {
        $output = (& $script:ScriptPath -PackageInfoJsonLocations $script:PackagePaths -DocRepoLocation $TestDrive 6>&1) -join "`n"

        $output | Should -Match '##vso\[task.LogIssue type=warning;\].*@azure/failed-one@1.0.0'
        $output | Should -Match '##vso\[task.LogIssue type=warning;\].*@azure/failed-two@1.0.0'
        $output | Should -Match '##vso\[task.setvariable variable=DocsMsFailedPackages\]@azure/failed-one@1.0.0,@azure/failed-two@1.0.0'
        $output | Should -Match '##vso\[task.setvariable variable=DocsMsPackagesAllValid\]False'
        Test-Path (Join-Path $TestDrive 'metadata\latest\valid.json') | Should -BeTrue
        Test-Path (Join-Path $TestDrive 'metadata\latest\failed-one.json') | Should -BeFalse
    }

    It "Clears the failed package list when all packages pass" {
        $output = (& $script:ScriptPath -PackageInfoJsonLocations @($script:PackagePaths[0]) -DocRepoLocation $TestDrive 6>&1) -join "`n"

        $output | Should -Match '(?m)^##vso\[task.setvariable variable=DocsMsFailedPackages\]\r?$'
        $output | Should -Match '##vso\[task.setvariable variable=DocsMsPackagesAllValid\]True'
        $output | Should -Not -Match 'task.LogIssue type=warning;\]Package validation failed'
    }
}

Describe "Docs validation pipeline summary" -Tag "UnitTest" {
    BeforeEach {
        $script:OriginalFailedPackages = $env:DOCSMSFAILEDPACKAGES
    }

    AfterEach {
        $env:DOCSMSFAILEDPACKAGES = $script:OriginalFailedPackages
    }

    It "Reports failed packages and points to the earlier log" {
        $env:DOCSMSFAILEDPACKAGES = '@azure/failed-one@1.0.0,@azure/failed-two@2.0.0'
        $command = $script:ValidationStep.Replace('$(DocsMsPackagesAllValid)', 'false')
        $output = (& pwsh -NoProfile -Command $command 2>&1) -join "`n"

        $LASTEXITCODE | Should -Be 1
        $output | Should -Match ([regex]::Escape($env:DOCSMSFAILEDPACKAGES))
        $output | Should -Match 'earlier docs update step log'
    }

    It "Still fails with guidance when the failed package variable is unset" {
        $env:DOCSMSFAILEDPACKAGES = $null
        $command = $script:ValidationStep.Replace('$(DocsMsPackagesAllValid)', 'false')
        $output = (& pwsh -NoProfile -Command $command 2>&1) -join "`n"

        $LASTEXITCODE | Should -Be 1
        $output | Should -Match 'Some packages failed validation'
        $output | Should -Match 'earlier docs update step log'
        $output | Should -Not -Match 'Failed packages:'
    }

    It "Succeeds when all packages passed" {
        $command = $script:ValidationStep.Replace('$(DocsMsPackagesAllValid)', 'true')
        $output = (& pwsh -NoProfile -Command $command 2>&1) -join "`n"

        $LASTEXITCODE | Should -Be 0
        $output | Should -Match 'All packages passed validation'
    }
}
