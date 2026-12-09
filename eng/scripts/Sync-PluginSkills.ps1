<#
.SYNOPSIS
Synchronizes explicitly mapped plugin skill content without replacing plugin-only assets.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path,
    [string]$MapPath = (Join-Path $RepositoryRoot 'plugins/azure-sdk-tools/skill-sync-map.json')
)

Set-StrictMode -Version 4
$ErrorActionPreference = 'Stop'
Import-Module powershell-yaml -ErrorAction Stop

$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).ProviderPath
$MapPath = (Resolve-Path -LiteralPath $MapPath).ProviderPath

function ConvertTo-PluginSkill {
    param([string]$Content, [string]$Name)

    $frontmatter = [regex]::Match($Content, '\A---\r?\n(?<yaml>.*?)\r?\n---(?:\r?\n|\z)', 'Singleline')
    if (-not $frontmatter.Success) {
        throw 'Skill content must start with YAML frontmatter.'
    }
    $metadata = ConvertFrom-Yaml -Yaml $frontmatter.Groups['yaml'].Value -Ordered
    $metadata['name'] = $Name
    $header = ConvertTo-Yaml -Data $metadata
    return "---`n$($header.TrimEnd().ReplaceLineEndings("`n"))`n---`n" + $Content.Substring($frontmatter.Length)
}

$mapping = Get-Content -LiteralPath $MapPath -Raw | ConvertFrom-Json
$pluginRoot = Join-Path $RepositoryRoot 'plugins/azure-sdk-tools/skills'
foreach ($directory in Get-ChildItem -LiteralPath $pluginRoot -Directory) {
    if ($directory.Name -notin @($mapping.skills.destination) -and $directory.Name -notin $mapping.pluginOnly) {
        throw "Plugin skill '$($directory.Name)' is neither mapped nor declared plugin-only."
    }
}

foreach ($skill in $mapping.skills) {
    if ($skill.source -notmatch '^[a-z0-9][a-z0-9-]*$' -or $skill.destination -notmatch '^[a-z0-9][a-z0-9-]*$') {
        throw 'Mapped skill directory names must be single relative directory names.'
    }
    if ($skill.PSObject.Properties['nameOverride'] -isnot [psnoteproperty] -or [string]::IsNullOrWhiteSpace($skill.nameOverride)) {
        throw "Mapped skill '$($skill.source)' must set nameOverride."
    }
    $sourceRoot = Join-Path $RepositoryRoot ".github/skills/$($skill.source)"
    $destinationRoot = Join-Path $pluginRoot $skill.destination
    foreach ($copyPath in $skill.copyPaths) {
        if ([IO.Path]::IsPathRooted($copyPath) -or ($copyPath -split '[/\\]') -contains '..') {
            throw "Managed path '$copyPath' must stay inside its skill directory."
        }
        $source = Join-Path $sourceRoot $copyPath
        $destination = Join-Path $destinationRoot $copyPath
        $sourceItem = if (Test-Path -LiteralPath $source) {
            Get-Item -LiteralPath $source
        } elseif ($copyPath -eq 'SKILL.md') {
            throw "Required mapped file '$source' does not exist."
        }
        $sourceFiles = if ($null -eq $sourceItem) {
            @()
        } elseif ($sourceItem.PSIsContainer) {
            @(Get-ChildItem -LiteralPath $source -File -Recurse)
        } else {
            @($sourceItem)
        }
        foreach ($file in $sourceFiles) {
            $relativePath = [IO.Path]::GetRelativePath($sourceRoot, $file.FullName)
            $target = Join-Path $destinationRoot $relativePath
            if ($relativePath -eq 'SKILL.md') {
                $content = ConvertTo-PluginSkill -Content (Get-Content -LiteralPath $file.FullName -Raw) -Name $skill.nameOverride
                if ((Test-Path -LiteralPath $target) -and (Get-Content -LiteralPath $target -Raw) -ceq $content) {
                    continue
                }
                if ($PSCmdlet.ShouldProcess($target, 'Sync plugin skill content')) {
                    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
                    [IO.File]::WriteAllText($target, $content, [Text.UTF8Encoding]::new($false))
                }
            } else {
                if ((Test-Path -LiteralPath $target) -and
                    (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) {
                    continue
                }
                if ($PSCmdlet.ShouldProcess($target, 'Copy mapped skill asset')) {
                    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
                    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
                }
            }
        }
        if (($null -eq $sourceItem -or $sourceItem.PSIsContainer) -and (Test-Path -LiteralPath $destination)) {
            foreach ($file in Get-ChildItem -LiteralPath $destination -File -Recurse) {
                $relativePath = [IO.Path]::GetRelativePath($destination, $file.FullName)
                if (-not (Test-Path -LiteralPath (Join-Path $source $relativePath))) {
                    if ($PSCmdlet.ShouldProcess($file.FullName, 'Remove obsolete mapped skill asset')) {
                        Remove-Item -LiteralPath $file.FullName -Force
                    }
                }
            }
        }
    }
}
