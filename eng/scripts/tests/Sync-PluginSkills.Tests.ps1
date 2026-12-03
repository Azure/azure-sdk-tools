BeforeAll {
    $script:entrypoint = Join-Path $PSScriptRoot '../Sync-PluginSkills.ps1'
    . (Join-Path $PSScriptRoot '../../common/scripts/Helpers/Package-Helpers.ps1')
    $null = CompatibleConvertFrom-Yaml -Content 'bootstrap: true'
}

Describe 'Mapped plugin skill synchronization' -Tag 'UnitTest' {
    BeforeEach {
        $script:root = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $script:source = Join-Path $root '.github/skills/azsdk-common-example'
        $script:destination = Join-Path $root 'plugins/azure-sdk-tools/skills/example'
        $null = New-Item -ItemType Directory -Path "$source/references", "$destination/references", "$destination/evals", "$destination/tasks", "$root/plugins/azure-sdk-tools/skills/plugin-only" -Force
        "---`nname: azsdk-common-example`ndescription: Example skill`n---`n# Example`nKeep this body.`n" |
            Set-Content -LiteralPath "$source/SKILL.md" -NoNewline
        'current reference' | Set-Content -LiteralPath "$source/references/current.md" -NoNewline
        'obsolete reference' | Set-Content -LiteralPath "$destination/references/obsolete.md" -NoNewline
        'plugin evaluation' | Set-Content -LiteralPath "$destination/evals/eval.yaml" -NoNewline
        'plugin task' | Set-Content -LiteralPath "$destination/tasks/local.txt" -NoNewline
        'plugin-only skill' | Set-Content -LiteralPath "$root/plugins/azure-sdk-tools/skills/plugin-only/SKILL.md" -NoNewline
        $script:mapPath = Join-Path $root 'map.json'
        @{ skills = @(@{ source = 'azsdk-common-example'; destination = 'example'; nameOverride = 'plugin-example'; copyPaths = @('SKILL.md', 'references') }); pluginOnly = @('plugin-only') } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $mapPath
    }

    It 'copies managed content and preserves plugin identity and local assets' {
        & $entrypoint -RepositoryRoot $root -MapPath $mapPath
        $skill = Get-Content -LiteralPath "$destination/SKILL.md" -Raw
        $skill | Should -Match '(?m)^name: plugin-example\r?$'
        $skill | Should -Match '# Example\nKeep this body\.\n$'
        Get-Content -LiteralPath "$destination/references/current.md" -Raw | Should -BeExactly 'current reference'
        Test-Path -LiteralPath "$destination/references/obsolete.md" | Should -BeFalse
        Get-Content -LiteralPath "$destination/evals/eval.yaml" -Raw | Should -BeExactly 'plugin evaluation'
        Get-Content -LiteralPath "$destination/tasks/local.txt" -Raw | Should -BeExactly 'plugin task'
        Get-Content -LiteralPath "$root/plugins/azure-sdk-tools/skills/plugin-only/SKILL.md" -Raw | Should -BeExactly 'plugin-only skill'
    }

    It 'does not rewrite unchanged content on a second synchronization' {
        & $entrypoint -RepositoryRoot $root -MapPath $mapPath
        $before = (Get-Item -LiteralPath "$destination/SKILL.md").LastWriteTimeUtc
        & $entrypoint -RepositoryRoot $root -MapPath $mapPath
        (Get-Item -LiteralPath "$destination/SKILL.md").LastWriteTimeUtc | Should -Be $before
    }

    It 'resolves a relative repository root independently of the process working directory' {
        $otherDirectory = Join-Path $TestDrive 'other-directory'
        $null = New-Item -ItemType Directory -Path $otherDirectory
        $originalLocation = Get-Location
        $originalDirectory = [Environment]::CurrentDirectory
        try {
            Set-Location -LiteralPath $root
            [Environment]::CurrentDirectory = $otherDirectory
            & $entrypoint -RepositoryRoot . -MapPath map.json
        } finally {
            [Environment]::CurrentDirectory = $originalDirectory
            Set-Location -LiteralPath $originalLocation
        }

        Test-Path -LiteralPath "$destination/SKILL.md" | Should -BeTrue
        Get-Content -LiteralPath "$destination/SKILL.md" -Raw | Should -Match '(?m)^name: plugin-example\r?$'
    }

    It 'treats a missing mapped directory as empty, removes stale files, and continues syncing skills' {
        $secondSource = Join-Path $root '.github/skills/azsdk-common-second'
        $secondDestination = Join-Path $root 'plugins/azure-sdk-tools/skills/second'
        $null = New-Item -ItemType Directory -Path $secondSource
        "---`nname: azsdk-common-second`ndescription: Second skill`n---`n# Second`n" |
            Set-Content -LiteralPath "$secondSource/SKILL.md" -NoNewline
        $map = Get-Content -LiteralPath $mapPath -Raw | ConvertFrom-Json
        $map.skills += @{ source = 'azsdk-common-second'; destination = 'second'; nameOverride = 'plugin-second'; copyPaths = @('SKILL.md') }
        $map | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $mapPath
        Remove-Item -LiteralPath "$source/references" -Recurse -Force

        & $entrypoint -RepositoryRoot $root -MapPath $mapPath

        Test-Path -LiteralPath "$destination/references/obsolete.md" | Should -BeFalse
        Get-Content -LiteralPath "$secondDestination/SKILL.md" -Raw | Should -Match '(?m)^name: plugin-second\r?$'
    }

    It 'rejects a missing required skill file' {
        Remove-Item -LiteralPath "$source/SKILL.md" -Force
        { & $entrypoint -RepositoryRoot $root -MapPath $mapPath } | Should -Throw '*Required mapped file*'
    }

    It 'supports WhatIf without writing or removing files' {
        & $entrypoint -RepositoryRoot $root -MapPath $mapPath -WhatIf
        Test-Path -LiteralPath "$destination/SKILL.md" | Should -BeFalse
        Test-Path -LiteralPath "$destination/references/current.md" | Should -BeFalse
        Get-Content -LiteralPath "$destination/references/obsolete.md" -Raw | Should -BeExactly 'obsolete reference'
    }

    It 'rejects unaccounted plugin directories' {
        $null = New-Item -ItemType Directory -Path "$root/plugins/azure-sdk-tools/skills/unmapped"
        { & $entrypoint -RepositoryRoot $root -MapPath $mapPath } | Should -Throw '*neither mapped nor declared plugin-only*'
    }

    It 'rejects a mapped skill without a plugin name' {
        $map = Get-Content -LiteralPath $mapPath -Raw | ConvertFrom-Json
        $map.skills[0].PSObject.Properties.Remove('nameOverride')
        $map | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $mapPath
        { & $entrypoint -RepositoryRoot $root -MapPath $mapPath } | Should -Throw '*must set nameOverride*'
        Test-Path -LiteralPath "$destination/SKILL.md" | Should -BeFalse
    }

    It 'rejects managed paths outside the skill directory' {
        $map = Get-Content -LiteralPath $mapPath -Raw | ConvertFrom-Json
        $map.skills[0].copyPaths = @('../outside.md')
        $map | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $mapPath
        { & $entrypoint -RepositoryRoot $root -MapPath $mapPath } | Should -Throw '*must stay inside*'
    }

    It 'accounts for the current plugin inventory without changing skill names' {
        $repository = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
        $mapping = Get-Content -LiteralPath "$repository/plugins/azure-sdk-tools/skill-sync-map.json" -Raw | ConvertFrom-Json
        $pluginRoot = Join-Path $repository 'plugins/azure-sdk-tools/skills'
        foreach ($directory in Get-ChildItem -LiteralPath $pluginRoot -Directory) {
            ($directory.Name -in @($mapping.skills.destination) -or $directory.Name -in $mapping.pluginOnly) | Should -BeTrue
        }
        foreach ($skill in $mapping.skills) {
            $content = Get-Content -LiteralPath "$pluginRoot/$($skill.destination)/SKILL.md" -Raw
            $frontmatter = [regex]::Match($content, '\A---\r?\n(?<yaml>.*?)\r?\n---', 'Singleline')
            $name = (ConvertFrom-Yaml -Yaml $frontmatter.Groups['yaml'].Value)['name']
            $skill.nameOverride | Should -BeExactly $name
            foreach ($copyPath in $skill.copyPaths) {
                Test-Path -LiteralPath "$repository/.github/skills/$($skill.source)/$copyPath" | Should -BeTrue
            }
        }
    }
}
