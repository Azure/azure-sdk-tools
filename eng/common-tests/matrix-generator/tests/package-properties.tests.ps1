BeforeAll {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..' '..')).ProviderPath
    . (Join-Path $repoRoot 'eng' 'common' 'scripts' 'Package-Properties.ps1')
}

Describe 'Package triggering paths' -Tag 'UnitTest' {
    It 'keeps each wildcard match as a separate path under a dot-folder' {
        $fixtureRoot = Resolve-Path -LiteralPath $TestDrive
        $configPath = Join-Path $TestDrive '.config'
        $servicePath = Join-Path $TestDrive 'sdk' 'example'
        New-Item -ItemType Directory -Path $configPath, $servicePath | Out-Null
        New-Item -ItemType File -Path @(
            (Join-Path $configPath 'first.yml')
            (Join-Path $configPath 'second file.yml')
            (Join-Path $servicePath 'ci.yml')
        ) | Out-Null

        Mock Resolve-Path { $fixtureRoot } -ParameterFilter {
            $Path -and [System.IO.Path]::GetFullPath($Path[0]) -eq $repoRoot
        }
        Mock LoadFrom-Yaml {
            @{ extends = @{ parameters = @{ TriggeringPaths = @('/.config/*.yml', '/.config/missing.yml') } } }
        }

        $previousGitHubActions = $env:GITHUB_ACTIONS
        try {
            $env:GITHUB_ACTIONS = 'true'
            $package = [PackageProps]::new('example', '1.0.0', $servicePath, 'example')
        }
        finally {
            $env:GITHUB_ACTIONS = $previousGitHubActions
        }

        $triggeringPaths = $package.ArtifactDetails['triggeringPaths']
        $triggeringPaths.Count | Should -Be 3
        $triggeringPaths | Should -Contain '/.config/first.yml'
        $triggeringPaths | Should -Contain '/.config/second file.yml'
        $triggeringPaths | Should -Contain '/sdk/example/ci.yml'
    }
}
