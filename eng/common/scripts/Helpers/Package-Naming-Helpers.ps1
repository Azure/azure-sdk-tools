# Helpers that propose DisplayName and ServiceName for new packages with the pinned
# @azure-tools/brand-keeper tool (see eng/common/brand-keeper/README.md). Requires
# DevOps-WorkItem-Helpers.ps1 to be dot-sourced first.
#
# Naming is best effort: every failure is logged as a warning and the names stay 'unknown', so
# it never fails or noticeably delays the build.

# $Language values from each repo's eng/scripts/Language-Settings.ps1.
$BrandKeeperLanguages = @('dotnet', 'cpp', 'java', 'javascript', 'python')
$BrandKeeperAcceptedConfidence = @('high', 'medium')
$BrandKeeperDirectory = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../brand-keeper'))
$BrandKeeperCli = Join-Path $BrandKeeperDirectory 'node_modules/@azure-tools/brand-keeper/dist/cli.js'
$BrandKeeperMinimumNodeVersion = [version]'22.12.0'
# Time limits: per proposal, for npm ci, and for all naming work in one script run.
$BrandKeeperProposalTimeoutSeconds = 300
$BrandKeeperInstallTimeoutSeconds = 300
$BrandKeeperTotalBudgetSeconds = 900
# $null: not attempted yet; $true/$false: result of the one install attempt per script run.
$script:BrandKeeperInstalled = $null
$script:BrandKeeperDeadline = $null
$script:BrandKeeperNode = $null

<#
.SYNOPSIS
Returns the FilePath and leading arguments that run npm through Invoke-BrandKeeperProcess, or
$null when npm cannot be found.

.DESCRIPTION
On Windows npm is a batch file (npm.cmd) that Process.Start cannot run without a shell, so npm's
JavaScript entry point next to it is run with node instead.
#>
function Get-NpmInvocation {
  param(
    [Parameter(Mandatory = $true)][string]$NodePath,
    [Parameter(Mandatory = $true)][string]$NpmPath,
    [bool]$OnWindows = $IsWindows
  )

  if (!$OnWindows) {
    return @{ FilePath = $NpmPath; Arguments = @() }
  }
  $npmCli = Join-Path (Split-Path $NpmPath -Parent) 'node_modules/npm/bin/npm-cli.js'
  if (!(Test-Path $npmCli)) {
    return $null
  }
  return @{ FilePath = $NodePath; Arguments = @($npmCli) }
}

<#
.SYNOPSIS
Runs a command with a time limit and returns its exit code, or $null when it was killed.
Output goes straight to the console.
#>
function Invoke-BrandKeeperProcess {
  param(
    [Parameter(Mandatory = $true)][string]$FilePath,
    [Parameter(Mandatory = $true)][string[]]$ArgumentList,
    [Parameter(Mandatory = $true)][int]$TimeoutSeconds
  )

  $startInfo = [System.Diagnostics.ProcessStartInfo]::new($FilePath)
  foreach ($argument in $ArgumentList) {
    $startInfo.ArgumentList.Add($argument)
  }
  $startInfo.UseShellExecute = $false
  $process = [System.Diagnostics.Process]::Start($startInfo)
  try {
    if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
      Write-Warning "$FilePath did not finish within $TimeoutSeconds seconds. Stopping it."
      $process.Kill($true)
      $process.WaitForExit()
      return $null
    }
    return $process.ExitCode
  }
  finally {
    $process.Dispose()
  }
}

# Seconds left in the naming budget for this script run. Starts the clock on first use.
function Get-BrandKeeperSecondsRemaining {
  if (!$script:BrandKeeperDeadline) {
    $script:BrandKeeperDeadline = [DateTime]::UtcNow.AddSeconds($BrandKeeperTotalBudgetSeconds)
  }
  return [int][Math]::Floor(($script:BrandKeeperDeadline - [DateTime]::UtcNow).TotalSeconds)
}

function Install-BrandKeeper {
  if ($null -ne $script:BrandKeeperInstalled) {
    return $script:BrandKeeperInstalled
  }
  $script:BrandKeeperInstalled = $false

  $node = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
  $npm = Get-Command npm -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
  if (!$node -or !$npm) {
    Write-Warning "Node.js and npm are required to propose package names. Skipping."
    return $false
  }
  $nodeVersion = [version]((& $node.Source --version).Trim().TrimStart('v'))
  if ($nodeVersion -lt $BrandKeeperMinimumNodeVersion) {
    Write-Warning "Node.js $BrandKeeperMinimumNodeVersion or newer is required to propose package names; found $nodeVersion. Skipping."
    return $false
  }
  if (!(Test-Path (Join-Path $BrandKeeperDirectory 'package-lock.json'))) {
    Write-Warning "$BrandKeeperDirectory/package-lock.json is missing. Skipping package name proposals."
    return $false
  }

  $npmInvocation = Get-NpmInvocation -NodePath $node.Source -NpmPath $npm.Source
  if (!$npmInvocation) {
    Write-Warning "Could not find npm-cli.js next to $($npm.Source). Skipping package name proposals."
    return $false
  }

  $arguments = @(
    'ci', '--prefix', $BrandKeeperDirectory,
    '--no-audit', '--no-fund', '--loglevel', 'error',
    '--fetch-timeout', '60000', '--fetch-retries', '2'
  )
  Write-Host "npm $($arguments -join ' ')"
  $timeout = [Math]::Min($BrandKeeperInstallTimeoutSeconds, (Get-BrandKeeperSecondsRemaining))
  $exitCode = Invoke-BrandKeeperProcess -FilePath $npmInvocation.FilePath -ArgumentList ($npmInvocation.Arguments + $arguments) -TimeoutSeconds $timeout
  if ($exitCode -ne 0 -or !(Test-Path $BrandKeeperCli)) {
    Write-Warning "Installing brand-keeper failed (exit code $exitCode). Skipping package name proposals."
    return $false
  }
  $script:BrandKeeperNode = $node.Source
  $script:BrandKeeperInstalled = $true
  return $true
}

# Names are interpolated into WIQL queries and az CLI commands run through Invoke-Expression,
# so only allow characters that are safe in both. brand-keeper applies the same rule.
function Test-SafePackageName([string]$Name, [int]$MaxLength) {
  return !(Test-PackageNameIsPlaceholder $Name) -and
    $Name.Length -le $MaxLength -and
    $Name -cmatch '^[\p{L}\p{N}.][\p{L}\p{N} .&+()/#,:_-]*$'
}

# Checks the fields this script relies on, so a malformed proposal is ignored rather than
# throwing under Set-StrictMode.
function Test-BrandKeeperProposal($Proposal) {
  if ($Proposal -isnot [PSCustomObject]) {
    return $false
  }
  $properties = $Proposal.PSObject.Properties.Name
  foreach ($name in 'DisplayName', 'ServiceName', 'Confidence') {
    if ($properties -notcontains $name -or $Proposal.$name -isnot [string]) {
      return $false
    }
  }
  return @('high', 'medium', 'low') -contains $Proposal.Confidence -and
    (Test-SafePackageName $Proposal.DisplayName 80) -and
    (Test-SafePackageName $Proposal.ServiceName 60)
}

<#
.SYNOPSIS
Runs brand-keeper for one package and returns its proposal, or $null on any failure.
#>
function Get-ProposedPackageNames {
  param(
    [Parameter(Mandatory = $true)][string]$PackageInfoFile,
    [Parameter(Mandatory = $true)][string]$Language,
    [Parameter(Mandatory = $true)][string]$OutputFile,
    [string]$RepoRoot
  )

  try {
    if ($BrandKeeperLanguages -notcontains $Language) {
      return $null
    }
    # An unresolved pipeline macro means the Copilot login step did not run or failed.
    if (!$env:COPILOT_GITHUB_TOKEN -or $env:COPILOT_GITHUB_TOKEN.StartsWith('$(')) {
      Write-Host "COPILOT_GITHUB_TOKEN is not set. Skipping package name proposal."
      return $null
    }
    if (!(Install-BrandKeeper)) {
      return $null
    }
    # Leave time for the tool to shut down after its own timeout.
    $remaining = Get-BrandKeeperSecondsRemaining
    $toolTimeout = [Math]::Min($BrandKeeperProposalTimeoutSeconds, $remaining - 30)
    if ($toolTimeout -lt 60) {
      Write-Warning "The package naming time budget is used up. Skipping package name proposal."
      return $null
    }

    $arguments = @(
      $BrandKeeperCli, 'propose',
      '--package-info', $PackageInfoFile,
      '--language', $Language,
      '--output', $OutputFile,
      '--timeout-seconds', "$toolTimeout",
      '--verbose'
    )
    if ($RepoRoot) {
      $arguments += '--repo-root', $RepoRoot
    }

    Remove-Item $OutputFile -ErrorAction SilentlyContinue
    Write-Host "node $($arguments -join ' ')"
    $exitCode = Invoke-BrandKeeperProcess -FilePath $script:BrandKeeperNode -ArgumentList $arguments -TimeoutSeconds ($toolTimeout + 30)
    if ($exitCode -ne 0 -or !(Test-Path $OutputFile)) {
      Write-Warning "brand-keeper did not produce a proposal (exit code $exitCode)."
      return $null
    }

    $proposal = Get-Content $OutputFile -Raw | ConvertFrom-Json
    if (!(Test-BrandKeeperProposal $proposal)) {
      Write-Warning "Ignoring brand-keeper proposal that is malformed or has unsafe or placeholder names."
      return $null
    }
    return $proposal
  }
  catch {
    Write-Warning "Could not propose package names: $_"
    return $null
  }
}

<#
.SYNOPSIS
Returns the DisplayName and ServiceName to pass when creating or updating a package work item.

.DESCRIPTION
Uses the names from the package's latest work item when they are real names. Otherwise asks
brand-keeper and uses its proposal when the confidence is accepted. Falls back to 'unknown',
including on any error.
#>
function Resolve-PackageWorkItemNames {
  param(
    [Parameter(Mandatory = $true)]$PackageInfo,
    [Parameter(Mandatory = $true)][string]$PackageInfoFile,
    [Parameter(Mandatory = $true)][string]$Language,
    [Parameter(Mandatory = $true)][string]$LanguageDisplayName,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$RepoRoot
  )

  $names = [PSCustomObject]@{ DisplayName = 'unknown'; ServiceName = 'unknown' }
  if ($BrandKeeperLanguages -notcontains $Language) {
    return $names
  }

  try {
    $latest = FindLatestPackageWorkItem -lang $LanguageDisplayName -packageName $PackageInfo.Name -groupId $PackageInfo.Group -outputCommand $false
    if ($latest) {
      $latestDisplayName = $latest.fields['Custom.PackageDisplayName']
      $latestServiceName = $latest.fields['Custom.ServiceName']
      if (!(Test-PackageNameIsPlaceholder $latestDisplayName) -and !(Test-PackageNameIsPlaceholder $latestServiceName)) {
        Write-Host "Using names from work item [$($latest.id)]: '$latestDisplayName' / '$latestServiceName'."
        return [PSCustomObject]@{ DisplayName = $latestDisplayName; ServiceName = $latestServiceName }
      }
    }

    $outputFile = Join-Path $OutputDirectory "$($PackageInfo.ArtifactName)-Names.json"
    $proposal = Get-ProposedPackageNames -PackageInfoFile $PackageInfoFile -Language $Language -OutputFile $outputFile -RepoRoot $RepoRoot
    if (!$proposal) {
      return $names
    }
    if ($BrandKeeperAcceptedConfidence -notcontains $proposal.Confidence) {
      Write-Host "brand-keeper proposed '$($proposal.DisplayName)' / '$($proposal.ServiceName)' with $($proposal.Confidence) confidence; keeping 'unknown'."
      return $names
    }
    Write-Host "Using brand-keeper names ($($proposal.Confidence) confidence): '$($proposal.DisplayName)' / '$($proposal.ServiceName)'."
    return [PSCustomObject]@{ DisplayName = $proposal.DisplayName; ServiceName = $proposal.ServiceName }
  }
  catch {
    Write-Warning "Could not resolve package names; keeping 'unknown': $_"
    return $names
  }
}
