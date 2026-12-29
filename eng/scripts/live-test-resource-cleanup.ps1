#!/usr/bin/env pwsh

# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

# This script implements the resource management guidelines documented at https://github.com/Azure/azure-sdk-tools/blob/main/doc/engsys_resource_management.md

#Requires -Version 6.0
#Requires -PSEdition Core
#Requires -Modules @{ModuleName='Az.Accounts'; ModuleVersion='1.6.4'}
#Requires -Modules @{ModuleName='Az.Resources'; ModuleVersion='1.8.0'}

[CmdletBinding(DefaultParameterSetName = 'Interactive', SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param (
  [Parameter(ParameterSetName = 'Provisioner', Mandatory = $true)]
  [ValidatePattern('^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$')]
  [string] $ProvisionerApplicationId,

  [Parameter(ParameterSetName = 'Provisioner', Mandatory = $false)]
  [string] $ProvisionerApplicationSecret,

  [Parameter(ParameterSetName = 'Provisioner', Mandatory = $true)]
  [ValidateNotNullOrEmpty()]
  [string] $OpensourceApiApplicationToken,

  [Parameter(ParameterSetName = 'Provisioner', Mandatory = $true)]
  [Parameter(ParameterSetName = 'Interactive')]
  [ValidatePattern('^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$')]
  [string] $TenantId,

  [Parameter(ParameterSetName = 'Provisioner', Mandatory = $true)]
  [Parameter(ParameterSetName = 'Interactive')]
  [ValidatePattern('^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$')]
  [string] $SubscriptionId,

  [Parameter(ParameterSetName = 'Provisioner')]
  [string] $GithubAliasCachePath,

  [Parameter()]
  [ValidateNotNullOrEmpty()]
  [string] $Environment = "AzureCloud",

  [Parameter()]
  [switch] $DeleteNonCompliantGroups,

  [Parameter()]
  [switch] $DeleteArmDeployments,

  [Parameter()]
  [Double] $DeleteAfterHours = 24,

  [Parameter()]
  [Double] $MaxLifespanDeleteAfterHours,

  [Parameter()]
  [string] $AllowListPath = "$PSScriptRoot/cleanup-allowlist.txt",

  [string] $GroupFilter = '*',

  [Parameter()]
  [switch] $Force,

  [Parameter(ParameterSetName = 'Interactive')]
  [switch] $Login,

  [switch] $UseExistingAzContext,

  [Parameter()]
  [bool] $CheckPrefix = $true,

  [Parameter(ValueFromRemainingArguments = $true)]
  $IgnoreUnusedArguments
)

Set-StrictMode -Version 3

# Import resource management helpers and override its Log function.
. (Join-Path $PSScriptRoot .. common scripts Helpers Resource-Helpers.ps1)
# Import helpers for querying repos.opensource.microsoft.com API
. (Join-Path $PSScriptRoot .. common scripts Helpers Metadata-Helpers.ps1)

$OwnerAliasCache = @{}
$IsProvisionerApp = $PSCmdlet.ParameterSetName -eq "Provisioner"
$Exceptions = [System.Collections.Generic.HashSet[String]]@()

function Retry([scriptblock] $Action, [int] $Attempts = 5) {
    $attempt = 0
    $sleep = 5

    while ($attempt -lt $Attempts) {
        try {
            $attempt++
            return $Action.Invoke()
        } catch {
            if ($attempt -lt $Attempts) {
                Write-Warning "Attempt $attempt failed: $_. Trying again in $sleep seconds..."
                Start-Sleep -Seconds $sleep
            } else {
                Write-Error -ErrorRecord $_
            }
        }
    }
}

function LoadAllowList() {
  if (!(Test-Path $AllowListPath)) {
    return
  }
  $lines = Get-Content $AllowListPath
  foreach ($line in $lines) {
    if ($line -and !$line.StartsWith("#")) {
      $null = $Exceptions.Add($line.Trim())
    }
  }
}

function Log($Message) {
  Write-Host $Message
}

function IsValidAlias([string]$Alias)
{
  if (!$Alias) { 
    return $false 
  }
  
  if ($OwnerAliasCache.ContainsKey($Alias)) {
    return $OwnerAliasCache[$Alias]
  }

  # AAD apps require a higher level of permission requiring admin consent to query the MS Graph list API
  # https://docs.microsoft.com/en-us/graph/api/user-list?view=graph-rest-1.0&tabs=http#permissions
  # The Get-AzAdUser call uses the list API under the hood (`/users/$filter=<alias>`)
  # and for some reason the Get API (`/user/<id or user principal name>`) also returns 401
  # with User.Read and User.ReadBasic.All permissions when called with an AAD app.
  # For this reason, skip trying to query MS Graph directly in provisioner mode.
  # The owner alias cache should already be pre-populated with all user records from the
  # github -> ms alias mapping retrieved via the repos.opensource.microsoft.com API, however
  # this will not include any security groups, in the case an owner tag does not contain
  # individual user aliases.
  if ($IsProvisionerApp) {
    Write-Host "Skipping MS Graph alias lookup for '$Alias' due to permissions. Owner aliases not registered with github will be treated as invalid."
    $OwnerAliasCache[$Alias] = $false
    return $false
  }

  $domains = @("microsoft.com", "ntdev.microsoft.com")

  foreach ($domain in $domains) {
    if (Get-AzAdUser -UserPrincipalName "$Alias@$domain") {
      $OwnerAliasCache[$Alias] = $true
      return $true;
    }
  }

  $OwnerAliasCache[$Alias] = $false

  return $false;
}

function AddGithubUsersToAliasCache() {
  if ($GithubAliasCachePath -and (Test-Path $GithubAliasCachePath)) {
    Write-Host "Loading github -> microsoft alias mappings from filesystem cache '$GithubAliasCachePath'."
    $users = Get-Content $GithubAliasCachePath | ConvertFrom-Json -AsHashtable
  } else {
    Write-Host "Retrieving github -> microsoft alias mappings from opensource API."
    $users = GetAllGithubUsers -Token $OpensourceApiApplicationToken
  }
  if (!$users) {
    Write-Error "Failed to retrieve github -> microsoft alias mappings from opensource api."
    exit 1
  }
  Write-Host "Found $($users.Count) users"
  foreach ($user in $users) {
    if ($user -and $user.aad.alias) {
      $OwnerAliasCache[$user.aad.alias] = $true
    }
    if ($user -and $user.aad.userPrincipalName) {
      $OwnerAliasCache[$user.aad.userPrincipalName] = $true
    }
    if ($user -and $user.github.login) {
      $OwnerAliasCache[$user.github.login] = $true
    }
  }
  Write-Host "Found $($OwnerAliasCache.Count) valid github or microsoft aliases."
  if ($GithubAliasCachePath -and !(Test-Path $GithubAliasCachePath)) {
      $cacheDir = Split-Path $GithubAliasCachePath
      if ($cacheDir -and $cacheDir -ne '.') {
          New-Item -Type Directory -Force $cacheDir -WhatIf:$false
      }
      Write-Host "Caching github -> microsoft alias mappings to '$GithubAliasCachePath'"
      $users | ConvertTo-Json -Depth 4 | Out-File $GithubAliasCachePath -WhatIf:$false
  }
}

function GetTag([object]$ResourceGroup, [string]$Key) {
  if (!$ResourceGroup.Tags) {
    return $null
  }

  foreach ($tagKey in $ResourceGroup.Tags.Keys) {
    # Compare case-insensitive
    if ($tagKey -ieq $Key) {
      return $ResourceGroup.Tags[$tagKey]
    }
  }

  return $null
}

function HasValidOwnerTag([object]$ResourceGroup) {
  $ownerTag = GetTag $ResourceGroup "Owners"
  if (!$ownerTag) {
    return $false
  }
  $owners = $ownerTag -split "[;, ]"
  $hasValidOwner = $false
  $invalidOwners = @()
  foreach ($owner in $owners) {
    if (IsValidAlias -Alias $owner) {
      $hasValidOwner = $true
    } else {
      $invalidOwners += $owner
    }
  }
  if ($invalidOwners) {
    Write-Warning " Resource group '$($ResourceGroup.ResourceGroupName)' has invalid owner tags: $($invalidOwners -join ',')"
  }
  if ($hasValidOwner) {
    Write-Host " Found tagged resource group '$($ResourceGroup.ResourceGroupName)' with owners '$owners'"
    return $true
  }
  return $false
}

function HasValidAliasInName([object]$ResourceGroup) {
    # check compliance (formatting first, then validate alias) and skip if compliant
    if ($ResourceGroup.ResourceGroupName `
      -match '^(SSS3PT_)?(rg-)?(?<alias>(t-|a-|v-)?[a-z,A-Z]+)([-_].*)?$' `
      -and (IsValidAlias -Alias $matches['alias']))
    {
      Write-Host " Found resource group '$($ResourceGroup.ResourceGroupName)' starting with valid alias '$($matches['alias'])'"
      return $true
    }
    return $false
}

function GetDeleteAfterTag([object]$ResourceGroup) {
  return GetTag $ResourceGroup "DeleteAfter"
}

function HasExpiredDeleteAfterTag([string]$DeleteAfter) {
  if ($DeleteAfter) {
    $deleteDate = $deleteAfter -as [DateTime]
    return $deleteDate -and [datetime]::UtcNow -gt $deleteDate
  }
  return $false
}

function HasException([object]$ResourceGroup) {
  foreach ($ex in $Exceptions) {
    if ($ResourceGroup.ResourceGroupName -like $ex) {
      Write-Host " Skipping allowed resource group '$($ResourceGroup.ResourceGroupName)' because it matches pattern '$ex' in the allow list '$AllowListPath'"
      return $true
    }
  }
  return $false
}

function FindOrCreateDeleteAfterTag {
  [CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
  param(
    [object]$ResourceGroup,
    [Double]$HoursToDelete
  )

  if (!$DeleteNonCompliantGroups -or !$ResourceGroup) {
      return
  }

  # Possible states are Canceled, Deleting, Failed, InProgress, Succeeded
  # https://learn.microsoft.com/dotnet/api/microsoft.azure.management.websites.models.provisioningstate
  if ($ResourceGroup.ProvisioningState -in @('Deleting', 'InProgress')) {
      Write-Host "Skipping tag query/update for group '$($ResourceGroup.ResourceGroupName)' as it is in '$($ResourceGroup.ProvisioningState)' state"
      return
  }

  $deleteAfter = GetTag $ResourceGroup "DeleteAfter"
  if (!$deleteAfter -or !($deleteAfter -as [datetime])) {
    $deleteAfter = [datetime]::UtcNow.AddHours($HoursToDelete)
    if ($Force -or $PSCmdlet.ShouldProcess("$($ResourceGroup.ResourceGroupName) [DeleteAfter (UTC): $deleteAfter]", "Adding DeleteAfter Tag to Group")) {
      # A ReadOnly lock (at the group, subscription, or management group scope) blocks tag writes on the group.
      # Skip the update in that case to avoid a terminating error under $ErrorActionPreference = 'Stop'.
      if (HasDeleteLock $ResourceGroup) {
        return
      }
      Write-Host "Adding DeleteAfter tag with value '$deleteAfter' to group '$($ResourceGroup.ResourceGroupName)'"
      try {
        $result = $ResourceGroup | Update-AzTag -Operation Merge -Tag @{ DeleteAfter = $deleteAfter } -ErrorAction Stop
        $result
      } catch {
        $msg = $_.Exception.Message
        # Handle race conditions where the group starts deleting after we get its info, in order to avoid pipeline warning/failure emails
        # "The resource group '<group name>' is in deprovisioning state and cannot perform this operation"
        if ($msg -like '*is in deprovisioning state*') {
          Write-Host "Skipping '$($ResourceGroup.ResourceGroupName)' as it is in a deprovisioning state"
        } elseif ($msg -like '*scope(s) are locked*') {
          # A ReadOnly lock was applied between our HasDeleteLock check and the tag update, or the lock exists at an ancestor scope.
          Write-Warning "Skipping tag update for '$($ResourceGroup.ResourceGroupName)' due to a ReadOnly lock: $msg"
        } else {
          Write-Error $msg
        }
      }
    }
  }
}

function HasDoNotDeleteTag([object]$ResourceGroup) {
  $doNotDelete = GetTag $ResourceGroup "DoNotDelete"
  if ($null -ne $doNotDelete) {
    Write-Host " Skipping resource group '$($ResourceGroup.ResourceGroupName)' because it has a 'DoNotDelete' tag"
  }
  return $null -ne $doNotDelete
}

function IsChildResource([object]$ResourceGroup) {
  if ($ResourceGroup.ManagedBy) {
    Write-Host " Skipping resource group '$($ResourceGroup.ResourceGroupName)' because it is managed by '$($ResourceGroup.ManagedBy)'"
    return $true
  }
  return $false
}

function HasDeleteLock([object]$ResourceGroup) {
  $lock = Get-AzResourceLock -ResourceGroupName $ResourceGroup.ResourceGroupName -AtScope |
    Where-Object { $_.Properties.level -eq 'ReadOnly' }
  if ($lock) {
    Write-Host " Skipping locked resource group '$($ResourceGroup.ResourceGroupName)'"
    return $true
  }
  return $false
}

function DeleteArmDeployments([object]$ResourceGroup) {
  if (!$DeleteArmDeployments -or !$ResourceGroup) {
    return
  }
  $deployments = @()
  try {
    $deployments = @(Get-AzResourceGroupDeployment -ResourceGroupName $ResourceGroup.ResourceGroupName)
  } catch {}

  $sensitiveDeployments = @($deployments | Where-Object { $_ -and ($_.Outputs?.Count -or $_.Parameters?.ContainsKey('testApplicationSecret')) })
  $oldestDeployments = @($deployments | Where-Object { $_ } | Sort-Object Timestamp | Select-Object -First 50)
  $toDelete = @(($sensitiveDeployments + $oldestDeployments) | Sort-Object DeploymentName -Unique)
  if (!$toDelete -or !$toDelete.Count) {
    return
  }
  Write-Host "Deleting $($toDelete.Count) ARM deployments for group $($ResourceGroup.ResourceGroupName), including the oldest $($oldestDeployments.Count) and any that may contain output secrets. Deployed resources will not be affected."
  $null = $toDelete | Remove-AzResourceGroupDeployment
}

function DeleteSubscriptionDeployments() {
  param(
    [System.Collections.Generic.List[string]]$DeleteErrors,
    [int]$BatchSize = 50,
    [int]$BatchTimeoutSeconds = 900
  )

  $subDeployments = @(Get-AzSubscriptionDeployment)
  if (!$subDeployments) {
    return
  }
  Write-Host "Removing $($subDeployments.Count) subscription scoped deployments async in batches of $BatchSize"

  # Starting hundreds of deletes at once exhausts agent connections, so delete in batches and
  # wait for each batch to finish (jobs still running when the script exits are discarded).
  $failedJobs = @()
  for ($i = 0; $i -lt $subDeployments.Count; $i += $BatchSize) {
    $batch = @($subDeployments[$i..([Math]::Min($i + $BatchSize, $subDeployments.Count) - 1)])
    $jobs = @($batch | Remove-AzSubscriptionDeployment -AsJob)
    if (!$jobs) {
      continue
    }
    $null = Wait-Job -Job $jobs -Timeout $BatchTimeoutSeconds
    # Stop jobs that outlived the timeout so the next batch never overlaps with this one.
    $unfinished = @($jobs | Where-Object { $_.State -notin @('Completed', 'Failed', 'Stopped') })
    if ($unfinished) {
      $unfinished | Stop-Job
      $null = Wait-Job -Job $unfinished
    }
    $failedJobs += @($jobs | Where-Object { $_.State -ne 'Completed' })
    $jobs | Where-Object { $_.State -eq 'Completed' } | Remove-Job -Force -ErrorAction SilentlyContinue
  }
  Write-Host "Removed $($subDeployments.Count - $failedJobs.Count) of $($subDeployments.Count) subscription scoped deployments"

  if ($failedJobs) {
    $reasons = @($failedJobs | Select-Object -First 5 | ForEach-Object {
      $jobErrors = @()
      $null = Receive-Job -Job $_ -Keep -ErrorVariable +jobErrors -ErrorAction SilentlyContinue
      $messages = @(@($_.ChildJobs | ForEach-Object { $_.JobStateInfo.Reason.Message }) + @($jobErrors | ForEach-Object { $_.ToString() })) | Where-Object { $_ } | Select-Object -Unique
      if (!$messages -and $_.State -eq 'Stopped') {
        $messages = @("did not finish within $BatchTimeoutSeconds seconds")
      }
      "$($_.Name) [$($_.State)]: $($messages -join ' | ')"
    })
    $DeleteErrors.Add("Failed to remove $($failedJobs.Count) subscription scoped deployment(s). First failures:`n    $($reasons -join "`n    ")")
  }
  $failedJobs | Remove-Job -Force -ErrorAction SilentlyContinue
}

function Wait-DeleteJob() {
  param(
    [Parameter(Mandatory = $true)]
    $Job,

    [Parameter(Mandatory = $true)]
    [string]$DisplayName,

    [Parameter()]
    [scriptblock]$VerifyDeleted,

    [Parameter()]
    [ValidateRange(1, [int]::MaxValue)]
    [int]$TimeoutSeconds = 900
  )

  $null = Wait-Job -Job $Job -Timeout $TimeoutSeconds

  if ($Job.State -notin @('Completed', 'Failed', 'Stopped')) {
    if ($VerifyDeleted -and (& $VerifyDeleted)) {
      return $null
    }

    return "$DisplayName delete job did not complete within $TimeoutSeconds seconds."
  }

  $jobErrors = @()
  $jobFailureMessages = @(
    $Job.ChildJobs |
      Where-Object { $_.JobStateInfo.State -eq 'Failed' -and $_.JobStateInfo.Reason } |
      ForEach-Object { $_.JobStateInfo.Reason.Message }
  )
  $null = Receive-Job -Job $Job -Keep -ErrorVariable +jobErrors -ErrorAction SilentlyContinue

  if ($Job.State -ne 'Completed') {
    $allMessages = @($jobFailureMessages + ($jobErrors | ForEach-Object { $_.ToString() })) | Where-Object { $_ }
    if ($allMessages) {
      return "$DisplayName delete job ended in state '$($Job.State)': $($allMessages -join ' | ')"
    }

    return "$DisplayName delete job ended in state '$($Job.State)'."
  }

  if ($jobErrors) {
    return "$DisplayName delete job reported errors: $((@($jobErrors | ForEach-Object { $_.ToString() }) | Where-Object { $_ }) -join ' | ')"
  }

  if ($VerifyDeleted -and -not (& $VerifyDeleted)) {
    return "$DisplayName delete job completed but the resource still exists."
  }

  return $null
}

function Wait-AsrJob() {
  param(
    [Parameter(Mandatory = $true)]
    $Job,

    [Parameter(Mandatory = $true)]
    [string]$DisplayName,

    [Parameter()]
    [ValidateRange(1, [int]::MaxValue)]
    [int]$TimeoutSeconds = 900
  )

  $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
  $currentJob = $Job
  while ($currentJob.State -in @('NotStarted', 'InProgress')) {
    if ([DateTime]::UtcNow -ge $deadline) {
      return "$DisplayName did not complete within $TimeoutSeconds seconds."
    }

    Start-Sleep -Seconds 5
    $currentJob = Get-AzRecoveryServicesAsrJob -Job $currentJob -ErrorAction Stop
  }

  if ($currentJob.State -ne 'Succeeded') {
    return "$DisplayName ended in state '$($currentJob.State)'."
  }

  return $null
}

function Remove-DependencyResources() {
  param(
    [Parameter(Mandatory = $true)]
    [string]$ResourceGroupName,

    [Parameter(Mandatory = $true)]
    [string]$ResourceType,

    [Parameter(Mandatory = $true)]
    [string]$Description
  )

  $errors = @()
  $resources = @(
    Get-AzResource -ResourceGroupName $ResourceGroupName -ErrorAction SilentlyContinue |
      Where-Object { $_.ResourceType -ieq $ResourceType } |
      Sort-Object ResourceId -Descending
  )

  foreach ($resource in $resources) {
    Write-Host "Deleting $Description '$($resource.Name)' in resource group '$ResourceGroupName'"
    $verifyDeleted = {
      $null -eq (Get-AzResource -ResourceId $resource.ResourceId -ErrorAction SilentlyContinue)
    }.GetNewClosure()

    $job = Remove-AzResource -ResourceId $resource.ResourceId -Force -AsJob
    $deleteError = Wait-DeleteJob -Job $job -DisplayName "$Description '$($resource.Name)'" -VerifyDeleted $verifyDeleted
    if ($deleteError) {
      $errors += $deleteError
    }
  }

  return $errors
}

function Disable-EventHubGeoDisasterRecoveryPairs() {
  param(
    [Parameter(Mandatory = $true)]
    [string]$ResourceGroupName
  )

  $errors = @()
  $apiVersion = '2024-01-01'
  try {
    $aliases = @(
      Get-AzResource -ResourceGroupName $ResourceGroupName -ErrorAction Stop |
        Where-Object { $_.ResourceType -ieq 'Microsoft.EventHub/namespaces/disasterRecoveryConfigs' }
    )
  } catch {
    return @("Failed enumerating Event Hubs GeoDR pairings in '$ResourceGroupName': $($_.Exception.Message)")
  }

  foreach ($alias in $aliases) {
    Write-Host "Breaking Event Hubs GeoDR pairing '$($alias.Name)' in resource group '$ResourceGroupName'"
    try {
      $response = Invoke-AzRestMethod -Method POST -Path "$($alias.ResourceId)/breakPairing?api-version=$apiVersion" -ErrorAction Stop
      if ($response.StatusCode -ge 400) {
        throw "Request failed with status $($response.StatusCode): $($response.Content)"
      }
    } catch {
      $errors += "Failed breaking Event Hubs GeoDR pairing '$($alias.Name)' in '$ResourceGroupName': $($_.Exception.Message)"
    }
  }

  return $errors
}

function Remove-RecoveryServicesVaults() {
  param(
    [Parameter(Mandatory = $true)]
    [string]$ResourceGroupName
  )

  $errors = @()

  if (!(Get-Command Get-AzRecoveryServicesVault -ErrorAction SilentlyContinue)) {
    $errors += "Skipping Recovery Services vault teardown in '$ResourceGroupName' because the Az.RecoveryServices module is not installed."
    return $errors
  }

  $vaults = @()
  try {
    $vaults = @(Get-AzRecoveryServicesVault -ResourceGroupName $ResourceGroupName -ErrorAction Stop)
  } catch {
    $errors += "Failed enumerating Recovery Services vaults in '$ResourceGroupName': $($_.Exception.Message)"
    return $errors
  }

  if (!$vaults) {
    return $errors
  }

  foreach ($vault in $vaults) {
    $vaultErrors = @()
    Write-Host "Tearing down Recovery Services vault '$($vault.Name)' in resource group '$ResourceGroupName'"

    # Try to unlock vault-level immutability (best-effort; a 'Locked' state cannot be reversed).
    # Changing immutability on vaults with immutability enabled requires api-version 2026-05-01 or later.
    try {
      $vaultPatchPath = "$($vault.ID)?api-version=2026-05-01"
      $vaultPatchBody = @{
        properties = @{
          securitySettings = @{
            immutabilitySettings = @{ state = 'Disabled' }
          }
        }
      } | ConvertTo-Json -Depth 6 -Compress
      $vaultPatchResp = Invoke-AzRestMethod -Method PATCH -Path $vaultPatchPath -Payload $vaultPatchBody -ErrorAction Stop
      if ($vaultPatchResp.StatusCode -ge 400) {
        Write-Warning "Non-terminal: could not relax immutability on vault '$($vault.Name)' (status $($vaultPatchResp.StatusCode)): $($vaultPatchResp.Content)"
      }
    } catch {
      Write-Warning "Non-terminal: could not relax immutability on vault '$($vault.Name)': $($_.Exception.Message)"
    }

    # Unregister storage account backup infrastructure first, as this must be done before
    # attempting to disable soft delete or enhanced security on the vault.
    try {
      $storageContainers = @()
      try {
        $storageContainers = @(Get-AzRecoveryServicesBackupContainer -VaultId $vault.ID -ContainerType 'AzureStorage' -ErrorAction Stop)
      } catch {
        # Skip if vault doesn't support storage containers.
      }
      foreach ($container in $storageContainers) {
        Write-Host "Unregistering storage account backup container '$($container.Name)' in vault '$($vault.Name)'"
        try {
          Unregister-AzRecoveryServicesBackupContainer -Container $container -VaultId $vault.ID -Confirm:$false -Force -ErrorAction Stop | Out-Null
        } catch {
          Write-Warning "Failed unregistering storage account container '$($container.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
        }
      }
    } catch {
      Write-Warning "Error during storage account backup infrastructure unregistration in vault '$($vault.Name)': $($_.Exception.Message)"
    }

    # Best-effort: attempt to disable soft delete + enhanced (hybrid) security.
    # This is best-effort only and should not block vault deletion if it fails.
    try {
      $vaultConfigPath = "$($vault.ID)/backupconfig/vaultconfig?api-version=2024-04-01"
      $vaultConfigBody = @{
        properties = @{
          enhancedSecurityState  = 'Disabled'
          softDeleteFeatureState = 'Disabled'
        }
      } | ConvertTo-Json -Depth 5 -Compress
      $null = Invoke-AzRestMethod -Method PATCH -Path $vaultConfigPath -Payload $vaultConfigBody -ErrorAction SilentlyContinue
    } catch {
      # Best-effort only; proceed regardless of success or failure
    }

    # If soft delete is still on (e.g. SecureByDefault vaults), undeleting and deleting an item only
    # restarts its soft-delete retention, so leave soft-deleted items for the service to purge.
    $softDeleteEnabled = $true
    try {
      $vaultConfigResp = Invoke-AzRestMethod -Method GET -Path $vaultConfigPath -ErrorAction Stop
      if ($vaultConfigResp.StatusCode -lt 400) {
        $softDeleteEnabled = ($vaultConfigResp.Content | ConvertFrom-Json).properties.softDeleteFeatureState -ne 'Disabled'
      }
    } catch { }

    # Undelete any soft-deleted items and stop protection with recovery-point removal.
    $backupConfigurations = @(
      @{ BackupManagementType = 'AzureVM';       ContainerType = 'AzureVM';             WorkloadTypes = @('AzureVM') }
      @{ BackupManagementType = 'AzureStorage';  ContainerType = 'AzureStorage';        WorkloadTypes = @('AzureFiles') }
      @{ BackupManagementType = 'AzureWorkload'; ContainerType = 'AzureVMAppContainer'; WorkloadTypes = @('MSSQL', 'SAPHanaDatabase') }
      @{ BackupManagementType = 'MAB';           ContainerType = 'Windows';             WorkloadTypes = @('FileFolder') }
    )
    foreach ($backupConfiguration in $backupConfigurations) {
      $backupManagementType = $backupConfiguration.BackupManagementType
      $containerType = $backupConfiguration.ContainerType
      $workloadTypes = $backupConfiguration.WorkloadTypes
      $containers = @()
      try {
        $containers = @(Get-AzRecoveryServicesBackupContainer -VaultId $vault.ID -ContainerType $containerType -BackupManagementType $backupManagementType -ErrorAction Stop)
      } catch {
        $vaultErrors += "Failed enumerating $backupManagementType backup containers in vault '$($vault.Name)': $($_.Exception.Message)"
        continue
      }
      foreach ($container in $containers) {
        $containerErrors = @()
        foreach ($workloadType in $workloadTypes) {
          $items = @()
          try {
            $items = @(Get-AzRecoveryServicesBackupItem -Container $container -WorkloadType $workloadType -VaultId $vault.ID -ErrorAction Stop)
          } catch {
            $containerErrors += "Failed enumerating $workloadType backup items in container '$($container.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
            continue
          }
          foreach ($item in $items) {
            try {
              if ($item.PSObject.Properties.Name -contains 'DeleteState' -and $item.DeleteState -eq 'ToBeDeleted') {
                if ($softDeleteEnabled) {
                  $purgeDate = if ($item.PSObject.Properties.Name -contains 'DateOfPurge') { " (purge date $($item.DateOfPurge) UTC)" } else { '' }
                  $containerErrors += "Backup item '$($item.Name)' in vault '$($vault.Name)' is soft-deleted and soft delete cannot be disabled; it will be purged by the service after retention$purgeDate."
                  continue
                }
                Write-Host "Undeleting soft-deleted backup item '$($item.Name)' in Recovery Services vault '$($vault.Name)'"
                $undoJob = Undo-AzRecoveryServicesBackupItemDeletion -Item $item -VaultId $vault.ID -Force -ErrorAction Stop
                $completedUndoJob = Wait-AzRecoveryServicesBackupJob -Job $undoJob -Timeout 900 -VaultId $vault.ID -ErrorAction Stop
                if ($completedUndoJob.Status -and $completedUndoJob.Status -notin @('Completed', 'CompletedWithWarnings')) {
                  throw "Backup item undo-deletion job ended in state '$($completedUndoJob.Status)'."
                }
              }
              Write-Host "Deleting backup item '$($item.Name)' from Recovery Services vault '$($vault.Name)'"
              $job = Disable-AzRecoveryServicesBackupProtection -Item $item -VaultId $vault.ID -RemoveRecoveryPoints -Force -ErrorAction Stop
              $completedJob = Wait-AzRecoveryServicesBackupJob -Job $job -Timeout 900 -VaultId $vault.ID -ErrorAction Stop
              if ($completedJob.Status -and $completedJob.Status -notin @('Completed', 'CompletedWithWarnings')) {
                throw "Backup item delete job ended in state '$($completedJob.Status)'."
              }
            } catch {
              $containerErrors += "Failed removing backup item '$($item.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
            }
          }

          if ($containerErrors.Count -eq 0) {
            try {
              $remainingItems = @(Get-AzRecoveryServicesBackupItem -Container $container -WorkloadType $workloadType -VaultId $vault.ID -ErrorAction Stop)
              if ($remainingItems) {
                $remainingItemNames = $remainingItems | ForEach-Object { $_.Name }
                $containerErrors += "Backup items still remain in container '$($container.Name)' in vault '$($vault.Name)': $($remainingItemNames -join ', ')"
              }
            } catch {
              $containerErrors += "Failed verifying backup item deletion in container '$($container.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
            }
          }
        }

        $vaultErrors += $containerErrors
        if ($containerErrors.Count -ne 0) {
          continue
        }

        try {
          Unregister-AzRecoveryServicesBackupContainer -Container $container -VaultId $vault.ID -Confirm:$false -ErrorAction Stop | Out-Null
        } catch {
          # Best-effort; the vault delete will surface any remaining registration issues.
        }
      }
    }

    if ($vaultErrors.Count -ne 0) {
      $errors += $vaultErrors
      continue
    }

    # Remove backup protection policies.
    $policies = @()
    try {
      $policies = @(Get-AzRecoveryServicesBackupProtectionPolicy -VaultId $vault.ID -ErrorAction Stop)
    } catch {
      # No policies or module doesn't support the call.
    }
    foreach ($policy in $policies) {
      try {
        Remove-AzRecoveryServicesBackupProtectionPolicy -Policy $policy -VaultId $vault.ID -Force -ErrorAction Stop | Out-Null
      } catch {
        $vaultErrors += "Failed removing backup policy '$($policy.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
      }
    }

    if ($vaultErrors.Count -ne 0) {
      $errors += $vaultErrors
      continue
    }

    # Set vault context for ASR cmdlets which are context-scoped rather than -VaultId scoped.
    $asrContextSet = $false
    try {
      Set-AzRecoveryServicesAsrVaultContext -Vault $vault -ErrorAction Stop | Out-Null
      $asrContextSet = $true
    } catch {
      # Vaults that never used Site Recovery can fail here (e.g. null reference); the vault delete
      # below will still fail with a clear error if any ASR resources remain.
      Write-Warning "Non-terminal: skipping ASR cleanup because setting ASR context for vault '$($vault.Name)' failed: $($_.Exception.Message)"
    }

    # Remove Site Recovery (ASR) fabrics first (cascades to protected items, containers, and mappings) then policies.
    if ($asrContextSet) {
      $fabricCleanupFailed = $false
      $fabrics = @()
      try {
        $fabrics = @(Get-AzRecoveryServicesAsrFabric -ErrorAction Stop)
      } catch { }
      foreach ($fabric in $fabrics) {
        try {
          $job = Remove-AzRecoveryServicesAsrFabric -Fabric $fabric -Force -ErrorAction Stop
          $deleteError = Wait-AsrJob -Job $job -DisplayName "ASR fabric '$($fabric.Name)' delete job"
          if ($deleteError) {
            $vaultErrors += $deleteError
            $fabricCleanupFailed = $true
          }
        } catch {
          $vaultErrors += "Failed removing ASR fabric '$($fabric.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
          $fabricCleanupFailed = $true
        }
      }

      if (!$fabricCleanupFailed) {
        $asrPolicies = @()
        try {
          $asrPolicies = @(Get-AzRecoveryServicesAsrPolicy -ErrorAction Stop)
        } catch { }
        foreach ($asrPolicy in $asrPolicies) {
          try {
            $job = Remove-AzRecoveryServicesAsrPolicy -Policy $asrPolicy -ErrorAction Stop
            $deleteError = Wait-AsrJob -Job $job -DisplayName "ASR policy '$($asrPolicy.Name)' delete job"
            if ($deleteError) {
              $vaultErrors += $deleteError
            }
          } catch {
            $vaultErrors += "Failed removing ASR policy '$($asrPolicy.Name)' in vault '$($vault.Name)': $($_.Exception.Message)"
          }
        }
      }
    }

    # Remove private endpoint connections that would otherwise block the vault delete.
    # Get-AzResource does not list vault private endpoint connections, so read them from the vault.
    $pecIds = @()
    try {
      $vaultResp = Invoke-AzRestMethod -Method GET -Path "$($vault.ID)?api-version=2026-05-01" -ErrorAction Stop
      if ($vaultResp.StatusCode -lt 400) {
        $pecIds = @(($vaultResp.Content | ConvertFrom-Json).properties.privateEndpointConnections | Where-Object { $_ } | ForEach-Object { $_.id })
      }
    } catch { }
    foreach ($pecId in $pecIds) {
      $pecName = $pecId.Split('/')[-1]
      Write-Host "Removing private endpoint connection '$pecName' from Recovery Services vault '$($vault.Name)'"
      try {
        $pecResp = Invoke-AzRestMethod -Method DELETE -Path "$($pecId)?api-version=2026-05-01" -ErrorAction Stop
        if ($pecResp.StatusCode -ge 400) {
          throw "Request failed with status $($pecResp.StatusCode): $($pecResp.Content)"
        }
        $pecDeleted = $false
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
          if ((Invoke-AzRestMethod -Method GET -Path "$($pecId)?api-version=2026-05-01" -ErrorAction Stop).StatusCode -eq 404) {
            $pecDeleted = $true
            break
          }
          Start-Sleep -Seconds 5
        }
        if (!$pecDeleted) {
          throw 'Timed out waiting for the private endpoint connection to be deleted.'
        }
      } catch {
        $vaultErrors += "Failed removing private endpoint connection '$pecName' from vault '$($vault.Name)': $($_.Exception.Message)"
      }
    }

    if ($vaultErrors.Count -ne 0) {
      $errors += $vaultErrors
      continue
    }

    # Finally delete the vault itself.
    try {
      Remove-AzRecoveryServicesVault -Vault $vault -ErrorAction Stop | Out-Null
      $vaultDeleted = $false
      for ($attempt = 0; $attempt -lt 60; $attempt++) {
        if ($null -eq (Get-AzResource -ResourceId $vault.ID -ErrorAction SilentlyContinue)) {
          $vaultDeleted = $true
          break
        }
        Start-Sleep -Seconds 5
      }
      if (!$vaultDeleted) {
        throw 'Timed out waiting for the vault to be deleted.'
      }
    } catch {
      $vaultErrors += "Failed deleting Recovery Services vault '$($vault.Name)' in '$ResourceGroupName': $($_.Exception.Message)"
    }
    $errors += $vaultErrors
  }

  return $errors
}

function Remove-DataProtectionBackupVaults() {
  param(
    [Parameter(Mandatory = $true)]
    [string]$ResourceGroupName
  )

  $errors = @()
  $apiVersion = '2025-07-01'
  $vaults = @(
    Get-AzResource -ResourceGroupName $ResourceGroupName -ErrorAction SilentlyContinue |
      Where-Object { $_.ResourceType -ieq 'Microsoft.DataProtection/backupVaults' }
  )

  foreach ($vault in $vaults) {
    $vaultErrors = @()
    Write-Host "Tearing down Backup Vault '$($vault.Name)' in resource group '$ResourceGroupName'"
    $vaultPath = "$($vault.ResourceId)?api-version=$apiVersion"

    try {
      $softDeleteBody = @{
        properties = @{
          securitySettings = @{
            softDeleteSettings = @{ state = 'Off' }
          }
        }
      } | ConvertTo-Json -Depth 5 -Compress
      $response = Invoke-AzRestMethod -Method PATCH -Path $vaultPath -Payload $softDeleteBody -ErrorAction Stop
      if ($response.StatusCode -ge 400) {
        throw "Request failed with status $($response.StatusCode): $($response.Content)"
      }

      $softDeleteDisabled = $false
      for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $vaultResponse = Invoke-AzRestMethod -Method GET -Path $vaultPath -ErrorAction Stop
        $vaultState = $vaultResponse.Content | ConvertFrom-Json
        if ($vaultState.properties.securitySettings.softDeleteSettings.state -eq 'Off' -and
            $vaultState.properties.provisioningState -notin @('Provisioning', 'Updating')) {
          $softDeleteDisabled = $true
          break
        }
        Start-Sleep -Seconds 5
      }
      if (!$softDeleteDisabled) {
        throw 'Timed out waiting for soft delete to be disabled.'
      }
    } catch {
      $vaultErrors += "Failed disabling soft delete for Backup Vault '$($vault.Name)' in '$ResourceGroupName': $($_.Exception.Message)"
      $errors += $vaultErrors
      continue
    }

    foreach ($childType in @('backupInstances', 'backupPolicies')) {
      $description = if ($childType -eq 'backupInstances') { 'backup instance' } else { 'backup policy' }
      $children = @(
        Get-AzResource -ResourceGroupName $ResourceGroupName -ErrorAction SilentlyContinue |
          Where-Object {
            $_.ResourceType -ieq "Microsoft.DataProtection/backupVaults/$childType" -and
            $_.ResourceId -like "$($vault.ResourceId)/*"
          } |
          Sort-Object ResourceId -Descending
      )

      foreach ($child in $children) {
        Write-Host "Deleting $description '$($child.Name)' from Backup Vault '$($vault.Name)'"
        $childResourceId = $child.ResourceId
        $verifyChildDeleted = {
          $null -eq (Get-AzResource -ResourceId $childResourceId -ErrorAction SilentlyContinue)
        }.GetNewClosure()
        try {
          $job = Remove-AzResource -ResourceId $childResourceId -Force -AsJob
          $deleteError = Wait-DeleteJob -Job $job -DisplayName "$description '$($child.Name)'" -VerifyDeleted $verifyChildDeleted
          if ($deleteError) {
            $vaultErrors += $deleteError
          }
        } catch {
          $vaultErrors += "Failed deleting $description '$($child.Name)' from Backup Vault '$($vault.Name)': $($_.Exception.Message)"
        }
      }

      if ($vaultErrors.Count -ne 0) {
        break
      }
    }

    if ($vaultErrors.Count -ne 0) {
      $errors += $vaultErrors
      continue
    }

    Write-Host "Deleting Backup Vault '$($vault.Name)' from resource group '$ResourceGroupName'"
    $vaultResourceId = $vault.ResourceId
    $verifyVaultDeleted = {
      $null -eq (Get-AzResource -ResourceId $vaultResourceId -ErrorAction SilentlyContinue)
    }.GetNewClosure()
    try {
      $job = Remove-AzResource -ResourceId $vaultResourceId -Force -AsJob
      $deleteError = Wait-DeleteJob -Job $job -DisplayName "Backup Vault '$($vault.Name)'" -VerifyDeleted $verifyVaultDeleted
      if ($deleteError) {
        $vaultErrors += $deleteError
      }
    } catch {
      $vaultErrors += "Failed deleting Backup Vault '$($vault.Name)' from '$ResourceGroupName': $($_.Exception.Message)"
    }
    $errors += $vaultErrors
  }

  return $errors
}

function Invoke-PreDeleteResourceCleanup() {
  param(
    [Parameter(Mandatory = $true)]
    [object]$ResourceGroup
  )

  $errors = @()
  $resourceGroupName = $ResourceGroup.ResourceGroupName

  $resourceGroupId = $ResourceGroup.ResourceId.TrimEnd('/')
  try {
    $locks = @(
      Get-AzResourceLock -ResourceGroupName $resourceGroupName -ErrorAction Stop |
        Where-Object { $_.LockId.StartsWith("$resourceGroupId/", [System.StringComparison]::OrdinalIgnoreCase) } |
        Sort-Object { $_.LockId.Length } -Descending
    )
  } catch {
    $errors += "Failed enumerating locks in resource group '$resourceGroupName': $($_.Exception.Message)"
    return $errors
  }

  foreach ($lock in $locks) {
    Write-Host "Removing resource lock '$($lock.Name)' from '$($lock.LockId)'"
    try {
      Remove-AzResourceLock -LockId $lock.LockId -Force -ErrorAction Stop
    } catch {
      $errors += "Failed removing lock '$($lock.Name)' from '$($lock.LockId)': $($_.Exception.Message)"
    }
  }

  $resources = @(Get-AzResource -ResourceGroupName $resourceGroupName -ErrorAction SilentlyContinue)

  if (!$resources) {
    return $errors
  }

  if ($errors.Count -ne 0) {
    return $errors
  }

  $errors += @(Remove-DependencyResources -ResourceGroupName $resourceGroupName -ResourceType 'Microsoft.Search/searchServices/sharedPrivateLinkResources' -Description 'Azure AI Search shared private link resource')
  $errors += @(Remove-DependencyResources -ResourceGroupName $resourceGroupName -ResourceType 'Microsoft.Cache/Redis/linkedServers' -Description 'Azure Cache for Redis linked server')
  $errors += @(Remove-DependencyResources -ResourceGroupName $resourceGroupName -ResourceType 'Microsoft.DevCenter/projects' -Description 'DevCenter project')
  $errors += @(Disable-EventHubGeoDisasterRecoveryPairs -ResourceGroupName $resourceGroupName)

  if ($resources | Where-Object { $_.ResourceType -ieq 'Microsoft.RecoveryServices/vaults' }) {
    $errors += @(Remove-RecoveryServicesVaults -ResourceGroupName $resourceGroupName)
  }

  if ($resources | Where-Object { $_.ResourceType -ieq 'Microsoft.DataProtection/backupVaults' }) {
    $errors += @(Remove-DataProtectionBackupVaults -ResourceGroupName $resourceGroupName)
  }

  $knownBlockers = @(
    @{
      ResourceType = 'Microsoft.Migrate/moveCollections'
      Message = 'contains Azure Resource Mover collections that must be cleaned up before the resource group can be deleted'
    },
    @{
      ResourceType = 'microsoft.visualstudio/account'
      Message = 'contains Azure DevOps organization resources that must have billing removed before the resource group can be deleted'
    },
    @{
      ResourceType = 'Microsoft.VirtualMachineImages/imageTemplates'
      Message = 'contains VM image templates that may require active runs or dependent artifacts to be removed before the resource group can be deleted'
    }
  )

  foreach ($blocker in $knownBlockers) {
    $matchedResources = @($resources | Where-Object { $_.ResourceType -ieq $blocker.ResourceType })
    if ($matchedResources) {
      $resourceIds = $matchedResources | ForEach-Object { $_.ResourceId }
      $errors += "Skipping group '$resourceGroupName' because it $($blocker.Message). Resources: $($resourceIds -join ', ')"
    }
  }

  return $errors
}

# Emits a single structured line per subscription per run. Azure DevOps build logs are
# ingested into the Pipelines Kusto database by pipeline-witness, where this line is parsed to
# drive the live test resource cleanup dashboard. Keep the marker and property names in sync with
# tools/pipeline-witness/infrastructure/kusto/views/LiveTestResourceGroupSnapshot.kql
function WriteCleanupMetrics() {
  [CmdletBinding()]
  param(
    [int] $TotalGroups,
    [int] $ToDelete,
    [int] $ToClean,
    [int] $ToDeleteSoon,
    [int] $ToDeleteLater
  )

  try {
    $subscription = (Get-AzContext).Subscription
    $metrics = [ordered]@{
      timestamp        = [DateTime]::UtcNow.ToString('o')
      subscriptionId   = $subscription.Id
      subscriptionName = $subscription.Name
      environment      = $Environment
      groupFilter      = $GroupFilter
      totalGroups      = $TotalGroups
      toDelete         = $ToDelete
      toClean          = $ToClean
      toDeleteSoon     = $ToDeleteSoon
      toDeleteLater    = $ToDeleteLater
    }
    Write-Host "CLEANUP_METRICS $($metrics | ConvertTo-Json -Compress)"
  } catch {
    # Telemetry must never interfere with cleanup.
    Write-Warning "Failed to emit cleanup metrics: $($_.Exception.Message)"
  }
}

function DeleteOrUpdateResourceGroups() {
  [CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
  param(
    [System.Collections.Generic.List[string]]$DeleteErrors
  )

  if ($IsProvisionerApp) {
    AddGithubUsersToAliasCache
  }

  Write-Verbose "Fetching groups"
  [Array]$allGroups = Retry { Get-AzResourceGroup } | Where-Object { $_.ResourceGroupName -like $GroupFilter }
  if (!$allGroups) {
    Write-Warning "No resource groups found"
    WriteCleanupMetrics `
      -TotalGroups 0 `
      -ToDelete 0 `
      -ToClean 0 `
      -ToDeleteSoon 0 `
      -ToDeleteLater 0
    return
  }
  if ($allGroups.Count -gt 1) {
    $allGroups = @($allGroups | Get-Random -Count $allGroups.Count)
  }
  $toDelete = @()
  $toClean = @()
  $toDeleteSoon = @()
  $toDeleteLater = @()
  Write-Host "Total Resource Groups: $($allGroups.Count)"

  foreach ($rg in $allGroups) {
    if (HasException $rg) {
      continue
    }
    if (IsChildResource $rg) {
      continue
    }
    $deleteAfter = GetDeleteAfterTag $rg
    if ($deleteAfter) {
      if (HasExpiredDeleteAfterTag $deleteAfter) {
        $toDelete += $rg
      } else {
        $toClean += $rg
      }
      continue
    }
    if (HasDoNotDeleteTag $rg) {
      $toClean += $rg
      continue
    }
    if ((HasValidAliasInName $rg) -or (HasValidOwnerTag $rg)) {
      $toClean += $rg
      $toDeleteLater += $rg
      continue
    }

    $toDeleteSoon += $rg
  }

  WriteCleanupMetrics `
    -TotalGroups $allGroups.Count `
    -ToDelete $toDelete.Count `
    -ToClean $toClean.Count `
    -ToDeleteSoon $toDeleteSoon.Count `
    -ToDeleteLater $toDeleteLater.Count

  foreach ($rg in $toDeleteSoon) {
    FindOrCreateDeleteAfterTag -ResourceGroup $rg -HoursToDelete $DeleteAfterHours
  }

  if ($MaxLifespanDeleteAfterHours) {
    foreach ($rg in $toDeleteLater) {
      FindOrCreateDeleteAfterTag -ResourceGroup $rg -HoursToDelete $MaxLifespanDeleteAfterHours
    }
  }

  DeleteAndPurgeGroups -ToDelete $toDelete -DeleteErrors $DeleteErrors

  foreach ($rg in $toClean) {
    try {
      DeleteArmDeployments $rg
    } catch {
      Write-Warning "Error deleting deployments for group '$($rg.ResourceGroupName)'"
      Write-Warning $_
    }
  }
}

function DeleteAndPurgeGroups {
  [CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
  param(
    [array]$toDelete,
    [System.Collections.Generic.List[string]]$DeleteErrors
  )

  # Get purgeable resources already in a deleted state.
  $purgeableResources = @(Get-PurgeableResources)

  if ($toDelete) {
    Write-Host "Total Resource Groups To Delete: $($toDelete.Count)"
  }
  foreach ($rg in $toDelete) {
    try {
      $deleteAfter = GetTag $rg "DeleteAfter"
      if ($Force -or $PSCmdlet.ShouldProcess("$($rg.ResourceGroupName) [DeleteAfter (UTC): $deleteAfter]", "Delete Group")) {
        $preDeleteErrors = @(Invoke-PreDeleteResourceCleanup -ResourceGroup $rg)
        if ($preDeleteErrors.Count -ne 0) {
          foreach ($preDeleteError in $preDeleteErrors) {
            $DeleteErrors.Add($preDeleteError)
          }
          continue
        }

        # Add purgeable resources that will be deleted with the resource group to the collection.
        $purgeableResourcesFromRG = @(Get-PurgeableGroupResources $rg.ResourceGroupName)

        if ($purgeableResourcesFromRG) {
          $purgeableResources += $purgeableResourcesFromRG
          Write-Verbose "Found $($purgeableResourcesFromRG.Count) potentially purgeable resources in resource group $($rg.ResourceGroupName)"
        }

        Write-Verbose "Deleting group: $($rg.ResourceGroupName)"
        Write-Verbose "  tags $($rg.Tags | ConvertTo-Json -Compress)"

        # For storage tests specifically, if they are aborted then blobs with immutability policies
        # can be left around which prevent deletion.
        # These helpers throw in CI when the group prefix doesn't start with 'rg-' or 'SSS3PT_'
        # (a safety guard against wildcard-matching non-live-test resources). We still want the
        # resource group delete to be attempted even if the helpers fail/throw for that reason,
        # so wrap each call in its own try/catch and continue.
        $ci = $null -ne $env:SYSTEM_TEAMPROJECTID
        if ($rg.Tags?.ContainsKey('ServiceDirectory') -and $rg.Tags.ServiceDirectory -like '*storage*') {
          try { SetStorageNetworkAccessRules -ResourceGroupName $rg.ResourceGroupName -SetFirewall -CI:$ci }
          catch { Write-Warning "SetStorageNetworkAccessRules failed for '$($rg.ResourceGroupName)': $($_.Exception.Message). Continuing with group delete." }

          try { Remove-WormStorageAccounts -GroupPrefix $rg.ResourceGroupName -CI:$ci -CheckPrefix:$CheckPrefix }
          catch { Write-Warning "Remove-WormStorageAccounts failed for '$($rg.ResourceGroupName)': $($_.Exception.Message). Continuing with group delete." }
        }
        try { Remove-StorageSyncServices -GroupPrefix $rg.ResourceGroupName -CI:$ci -CheckPrefix:$CheckPrefix }
        catch { Write-Warning "Remove-StorageSyncServices failed for '$($rg.ResourceGroupName)': $($_.Exception.Message). Continuing with group delete." }

        $verifyDeleted = {
          $null -eq (Get-AzResourceGroup -Name $rg.ResourceGroupName -ErrorAction SilentlyContinue)
        }.GetNewClosure()
        $job = $rg | Remove-AzResourceGroup -Force -AsJob -ErrorAction Stop
        Write-Host $job.Name

        $deleteError = Wait-DeleteJob -Job $job -DisplayName "Resource group '$($rg.ResourceGroupName)'" -VerifyDeleted $verifyDeleted
        if ($deleteError) {
          $DeleteErrors.Add($deleteError)
        }
      }
    } catch {
      $errorMsg = "ERROR: Failure deleting/purging group $($rg.ResourceGroupName): `n $($_.ToString())"
      Write-Warning $errorMsg
      $DeleteErrors.Add($errorMsg)
    }
  }

  if (!$purgeableResources.Count) {
    return
  }
  if ($Force -or $PSCmdlet.ShouldProcess("Purgable Resources", "Delete Purgeable Resources")) {
    # Purge all the purgeable resources and get a list of resources (as a collection) we need to follow-up on.
    Write-Host "Attempting to purge $($purgeableResources.Count) resources."
    $failedResources = @(Remove-PurgeableResources $purgeableResources -PassThru)
    if ($failedResources) {
      Write-Warning "Timed out deleting the following $($failedResources.Count) resources. Please file an IcM ticket per resource type."
      $failedResources | Sort-Object AzsdkResourceType, AzsdkName | Format-Table -Property @{l='Type'; e={$_.AzsdkResourceType}}, @{l='Name'; e={$_.AzsdkName}}
    }
  }
}

function Login() {
  if ($UseExistingAzContext -and (Get-AzContext)) {
    Write-Verbose "Using existing account"
  } elseif ($PSCmdlet.ParameterSetName -eq "Provisioner" -and $ProvisionerApplicationSecret) {
    Write-Verbose "Logging in with provisioner"
    $provisionerSecret = ConvertTo-SecureString -String $ProvisionerApplicationSecret -AsPlainText -Force
    $provisionerCredential = [System.Management.Automation.PSCredential]::new($ProvisionerApplicationId, $provisionerSecret)
    Retry {
        Connect-AzAccount -Force -Tenant $TenantId -Credential $provisionerCredential -ServicePrincipal -Environment $Environment -WhatIf:$false
    }
    Select-AzSubscription -Subscription $SubscriptionId -Confirm:$false -WhatIf:$false
  } elseif ($Login) {
    Write-Verbose "Logging in with interactive user"
    $cmd = "Connect-AzAccount"
    if ($TenantId) {
      $cmd += " -TenantId $TenantId"
    }
    if ($SubscriptionId) {
      $cmd += " -SubscriptionId $SubscriptionId"
    }
    Invoke-Expression $cmd
  } elseif (Get-AzContext) {
    Write-Verbose "Using existing account"
  } else {
    $errMsg = 'User context not found. Please re-run script with "-Login" to login, ' +
              'or run "Connect-AzAccount -UseDeviceAuthentication" if interactive login is not available.'
    Write-Error $errMsg
    exit 1
  }
}

LoadAllowList
Login

$originalSubscription = (Get-AzContext).Subscription.Id
if ($SubscriptionId -and ($originalSubscription -ne $SubscriptionId)) {
  Select-AzSubscription -Subscription $SubscriptionId -Confirm:$false -WhatIf:$false
}

$deleteErrors = [System.Collections.Generic.List[string]]::new()
try {
  DeleteOrUpdateResourceGroups -DeleteErrors $deleteErrors
  DeleteSubscriptionDeployments -DeleteErrors $deleteErrors
} finally {
  if ($deleteErrors.Count -ne 0) {
    Write-Host "Encountered errors during cleanup:"
    $deleteErrors | ForEach-Object { Write-Host "  $_" }
  }
  if ($SubscriptionId -and ($originalSubscription -ne $SubscriptionId)) {
    Select-AzSubscription -Subscription $originalSubscription -Confirm:$false -WhatIf:$false
  }
}

if ($deleteErrors.Count -ne 0) {
  throw "Cleanup failed with $($deleteErrors.Count) error(s)."
}
