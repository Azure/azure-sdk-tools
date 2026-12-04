# Helpers for Invoke-ServiceApiReadinessCheck.ps1. The request label and comment
# marker match the azure-sdk-automation readiness action.

Set-StrictMode -Version 4

$ServiceApiReadinessRequestedLabel = 'service-api-version-check-requested'
$ServiceApiReadinessPassedLabel = 'service-api-version-check-passed'
$ServiceApiReadinessCommentMarker = '<!-- azsdk-service-api-version-check:v1 -->'

# GitHub rejects issue comments longer than 65,536 characters.
$GitHubCommentLimit = 65536

function Get-SdkPullRequest([string]$PullRequestUrl) {
  if ($PullRequestUrl -cnotmatch '^https://github\.com/Azure/(azure-sdk-for-(?:net|java|js|python|go))/pull/([1-9]\d*)$') {
    throw "PullRequestUrl must be an Azure SDK pull request URL, such as https://github.com/Azure/azure-sdk-for-net/pull/123."
  }
  return [pscustomobject]@{
    Repository = "Azure/$($Matches[1])"
    Number = [int]$Matches[2]
  }
}

function Test-ServiceApiReadinessRequested($PullRequest) {
  return @($PullRequest.labels | Where-Object name -EQ $ServiceApiReadinessRequestedLabel).Count -gt 0
}

function Test-ServiceApiReadinessPassed($Result) {
  return $Result.status -eq 'Passed' -and $Result.plane -eq 'management-plane'
}

function Get-ReadinessDisplayStatus([string]$Status, [string]$Plane) {
  if ($Plane -eq 'data-plane') { return 'Not applicable' }
  switch ($Status) {
    'Passed' { return 'Ready' }
    'Not detected' { return 'Not ready' }
    default { return 'Unknown' }
  }
}

function ConvertTo-MarkdownText([string]$Value) {
  return ($Value -replace '[\r\n]', ' ') -replace '([\\`*_\[\]<>|])', '\$1'
}

function Get-ReadinessSummary([string]$DisplayStatus) {
  switch ($DisplayStatus) {
    'Ready' { return 'The required API version is available in Azure Resource Manager metadata.' }
    'Not ready' { return 'A required API version was not found in Azure Resource Manager metadata. Ask the service owner to confirm the rollout.' }
    'Not applicable' { return 'This is a data-plane SDK, so the Azure Resource Manager check does not apply.' }
    default { return 'The check could not determine readiness. See the check details.' }
  }
}

function Format-CommentHeader([string]$HeadSha, [string]$DisplayStatus) {
  return @(
    $ServiceApiReadinessCommentMarker
    "<!-- checked-head:$HeadSha -->"
    "## Service API-version check: $DisplayStatus"
    ''
    (Get-ReadinessSummary $DisplayStatus)
    ''
  )
}

function Format-ServiceApiReadinessComment($Result, [string]$PipelineRunUrl) {
  $lines = Format-ServiceApiReadinessCommentLines $Result $PipelineRunUrl -IncludeRegions
  $body = $lines -join "`n"
  if ($body.Length -le $GitHubCommentLimit) { return $body }

  $lines = Format-ServiceApiReadinessCommentLines $Result $PipelineRunUrl
  $lines += @('', "Regions are omitted because the full result is longer than a GitHub comment allows. See the [pipeline run]($PipelineRunUrl) for details.")
  $body = $lines -join "`n"
  if ($body.Length -le $GitHubCommentLimit) { return $body }

  $lines = Format-CommentHeader $Result.headSha (Get-ReadinessDisplayStatus $Result.status $Result.plane)
  $detail = ConvertTo-MarkdownText $Result.detail
  $summary = "The result is too large to include in a comment. See the [pipeline run]($PipelineRunUrl) for details."
  $body = ($lines + @($detail, '', $summary)) -join "`n"
  if ($body.Length -le $GitHubCommentLimit) { return $body }

  $available = $GitHubCommentLimit - (($lines + @('...', '', $summary)) -join "`n").Length
  if ($available -gt 0) {
    $start = $detail.Length - $available
    if ([char]::IsLowSurrogate($detail[$start])) { $start++ }
    return ($lines + @("...$($detail.Substring($start))", '', $summary)) -join "`n"
  }
  $lines += $summary
  return $lines -join "`n"
}

function Format-ServiceApiReadinessCommentLines($Result, [string]$PipelineRunUrl, [switch]$IncludeRegions) {
  $lines = Format-CommentHeader $Result.headSha (Get-ReadinessDisplayStatus $Result.status $Result.plane)
  $projects = @($Result.projects)
  if ($projects.Count -gt 0) {
    $lines += @('| SDK package | API version | Provider | Result |', '| --- | --- | --- | --- |')
    foreach ($project in $projects) {
      $source = $project.source
      $lines += "| $(ConvertTo-MarkdownText $source.packagePath) | $(ConvertTo-MarkdownText ($source.apiVersion ? $source.apiVersion : 'missing')) | $(ConvertTo-MarkdownText ($project.namespace ? $project.namespace : 'unresolved')) | **$(Get-ReadinessDisplayStatus $project.status $Result.plane)** |"
    }
    $lines += ''
  }

  $lines += @(
    '<details><summary>Check details</summary>'
    ''
    "- PR head: ``$($Result.headSha)``"
    "- Checked: $($Result.checkedAt)"
    '- Cloud: Azure public'
    "- Pipeline run: [link]($PipelineRunUrl)"
    "- CLI result: $(ConvertTo-MarkdownText $Result.detail)"
  )

  foreach ($project in $projects) {
    $source = $project.source
    $lines += @(
      ''
      "#### $(ConvertTo-MarkdownText $source.packagePath)"
      "- Spec commit: $(ConvertTo-MarkdownText ($source.commitSha ? $source.commitSha : 'missing'))"
      "- SDK metadata files: $(Format-MetadataFileLinks $source.metadataFiles $Result.headRepository $Result.headSha)"
      "- $(ConvertTo-MarkdownText $project.detail)"
    )

    $matchedTypes = @($project.matches)
    if ($matchedTypes.Count -eq 0) { continue }
    $lines += @('', "Matching resource types ($($matchedTypes.Count)):", '')
    if ($IncludeRegions) {
      $lines += @('| Resource type | Advertised regions |', '| --- | --- |')
      foreach ($match in $matchedTypes) {
        $regions = @($match.regions) -join ', '
        $lines += "| $(ConvertTo-MarkdownText $match.resourceType) | $(ConvertTo-MarkdownText ($regions ? $regions : 'Not listed')) |"
      }
    }
    else {
      $lines += @($matchedTypes | ForEach-Object { "- $(ConvertTo-MarkdownText $_.resourceType)" })
    }
  }

  $lines += @('', '</details>')
  return $lines
}

function Format-MetadataFileLinks([string[]]$Paths, [string]$Repository, [string]$CommitSha) {
  if ($Paths.Count -eq 0) { return 'not listed' }

  return ($Paths | ForEach-Object {
      $path = $_
      $displayPath = ConvertTo-MarkdownText $path
      if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$' -or $CommitSha -notmatch '^[a-fA-F0-9]{40,64}$') {
        return $displayPath
      }

      $encodedPath = ($path -split '/' | ForEach-Object { [uri]::EscapeDataString($_) }) -join '/'
      return "[$displayPath](https://github.com/$Repository/blob/$CommitSha/$encodedPath)"
    }) -join ', '
}

function Format-ServiceApiReadinessErrorComment([string]$HeadSha, [string]$PipelineRunUrl) {
  $lines = Format-CommentHeader $HeadSha 'Unknown'
  $lines += @(
    "The azsdk readiness command did not complete. See the [pipeline run]($PipelineRunUrl), then remove and re-add ``$ServiceApiReadinessRequestedLabel`` to retry."
    ''
    "PR head: ``$HeadSha``"
  )
  return $lines -join "`n"
}
