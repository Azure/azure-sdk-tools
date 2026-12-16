# Proposes DisplayName and ServiceName for brand-new packages with the
# @azure-tools/brand-keeper version pinned in the adjacent version.txt (see README.md). Requires
# Node.js, a COPILOT_GITHUB_TOKEN and DevOps-WorkItem-Helpers.ps1 to be dot-sourced first.
#
# Any failure keeps the names 'unknown'; it never fails the build.

# $Language values from each repo's eng/scripts/Language-Settings.ps1.
$BrandKeeperLanguages = @('dotnet', 'cpp', 'java', 'javascript', 'python')
$BrandKeeperInstallPath = Join-Path ([System.IO.Path]::GetTempPath()) 'brand-keeper-tool-path'

# Names can potentially be interpolated into WIQL queries or shell commands so they are checked
# against a list of valid characters that are low risk in those contexts. brand-keeper applies
# the same rule.
#
# "&" is deliberately excluded, even though some existing names use it (e.g. "Weights & Biases"),
# because of the injection risk when names are interpolated into commands.
#
# "." is also excluded as a conservative choice. It isn't known to be unsafe where names are used
# today (always inside double quotes), but it can be meaningful when unquoted (e.g. dot-sourcing).
# Existing names that use it include ".NET Stack", "Web PubSub Socket.IO", "Cosmos Spark 3.5" and
# "OLTP Spark 3.1 Connector".
function Test-SafePackageName($Name, [int]$MaxLength) {
  return $Name -is [string] -and $Name.Length -le $MaxLength -and
    $Name -cmatch '^[A-Za-z0-9](?:[A-Za-z0-9 -]*[A-Za-z0-9])?$'
}

<#
.SYNOPSIS
Returns the DisplayName and ServiceName to pass when creating a package work item.

.DESCRIPTION
Names passed to Update-DevOpsReleaseWorkItem are only used for a brand-new package; a package
with an existing work item copies the names from it. So brand-keeper runs only when the package
has no work item, and its names are used when it exits 0 and they pass Test-SafePackageName.
Otherwise the names are 'unknown'.
#>
function Resolve-PackageWorkItemNames {
  param(
    [Parameter(Mandatory = $true)]$PackageInfo,
    [Parameter(Mandatory = $true)][string]$PackageInfoFile,
    [Parameter(Mandatory = $true)][string]$Language,
    [Parameter(Mandatory = $true)][string]$LanguageDisplayName,
    [string]$RepoRoot
  )

  $unknown = [PSCustomObject]@{ DisplayName = 'unknown'; ServiceName = 'unknown' }
  if ($BrandKeeperLanguages -notcontains $Language) {
    return $unknown
  }

  try {
    if (FindLatestPackageWorkItem -lang $LanguageDisplayName -packageName $PackageInfo.Name -groupId $PackageInfo.Group -outputCommand $false) {
      return $unknown
    }
    # An unresolved pipeline macro means the Copilot login step did not run or failed.
    if (!$env:COPILOT_GITHUB_TOKEN -or $env:COPILOT_GITHUB_TOKEN.StartsWith('$(')) {
      Write-Host "The Copilot token is not available; keeping 'unknown' names."
      return $unknown
    }

    $version = (Get-Content -Raw "$PSScriptRoot/version.txt").Trim()
    New-Item -ItemType Directory -Force -Path $BrandKeeperInstallPath | Out-Null
    Copy-Item -Force "$PSScriptRoot/.npmrc" $BrandKeeperInstallPath
    npm --prefix $BrandKeeperInstallPath install --no-save --no-audit --no-fund "@azure-tools/brand-keeper@$version" | Write-Host
    if ($LASTEXITCODE -ne 0) {
      Write-Host "npm install exited with code $LASTEXITCODE; keeping 'unknown' names."
      return $unknown
    }

    $arguments = @('--prefix', $BrandKeeperInstallPath, 'exec', '--no', '--', 'brand-keeper', 'propose',
      '--package-info', $PackageInfoFile, '--language', $Language, '--verbose')
    if ($RepoRoot) {
      $arguments += '--repo-root', $RepoRoot
    }
    Write-Host "npm $($arguments -join ' ')"
    $output = & npm @arguments
    if ($LASTEXITCODE -ne 0) {
      Write-Host "brand-keeper exited with code $LASTEXITCODE; keeping 'unknown' names."
      return $unknown
    }

    $proposal = ($output -join "`n") | ConvertFrom-Json
    if (!(Test-SafePackageName $proposal.DisplayName 80) -or !(Test-SafePackageName $proposal.ServiceName 60)) {
      Write-Warning "Ignoring brand-keeper names with characters outside the allowed set."
      return $unknown
    }
    Write-Host "Using brand-keeper names ($($proposal.Confidence) confidence): '$($proposal.DisplayName)' / '$($proposal.ServiceName)'."
    return [PSCustomObject]@{ DisplayName = $proposal.DisplayName; ServiceName = $proposal.ServiceName }
  }
  catch {
    Write-Warning "Could not propose package names; keeping 'unknown': $_"
    return $unknown
  }
}
