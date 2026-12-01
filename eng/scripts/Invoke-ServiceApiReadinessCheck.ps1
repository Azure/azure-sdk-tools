<#
.SYNOPSIS
Runs the service API-version readiness check for one SDK pull request and
publishes the result on that pull request.

.DESCRIPTION
The SDK pull request is read through the GitHub API; its code is never checked
out or run. The script:
1. Runs `azsdk pkg validate-service-api-readiness --record-release-plan`.
2. Creates or updates one result comment on the pull request.
3. Adds `service-api-version-check-passed` only when the result is Passed, and
   removes it otherwise.
Nothing is published when the pull request is closed or its head changed during
the check. The script fails when the CLI fails, after publishing an Unknown result.

GITHUB_TOKEN must allow writing comments and labels on the SDK repository.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)]
  [string]$PullRequestUrl,

  [Parameter(Mandatory)]
  [string]$PipelineRunUrl
)

Set-StrictMode -Version 4
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServiceApiReadiness-Helpers.ps1')
. (Join-Path $PSScriptRoot '..\common\scripts\Invoke-GitHubAPI.ps1')

$authToken = $env:GITHUB_TOKEN
if ([string]::IsNullOrWhiteSpace($authToken)) {
  throw 'GITHUB_TOKEN is required to read and update the SDK pull request.'
}

function Get-PullRequestState([string]$Repository, [int]$Number) {
  $owner, $name = $Repository.Split('/', 2)
  return Get-GitHubPullRequest -RepoOwner $owner -RepoName $name -PullRequestNumber $Number -AuthToken $authToken
}

function Get-ResultCommentIds([string]$Repository, [int]$Number) {
  $query = '.[] | select(.user.type == "Bot" and (.body | startswith("{0}"))) | .id' -f $ServiceApiReadinessCommentMarker
  $commentIds = gh api --paginate "repos/$Repository/issues/$Number/comments" --jq $query
  if ($LASTEXITCODE -ne 0) { throw "Failed to list result comments for $Repository#$Number (gh exit code $LASTEXITCODE)." }
  return $commentIds
}

function Remove-ResultComment([string]$Repository, [string]$CommentId) {
  $output = gh api -X DELETE "repos/$Repository/issues/comments/$CommentId" 2>&1
  $exitCode = $LASTEXITCODE
  if ($exitCode -eq 0) {
    return
  }

  if (($output -join "`n") -match 'HTTP 404') {
    Write-Host "Duplicate result comment $CommentId was already removed."
    return
  }

  throw "Failed to remove duplicate result comment $CommentId (gh api exit code $exitCode): $($output -join ' ')"
}

function Set-ResultComment([string]$Repository, [int]$Number, [string]$Body) {
  $owner, $name = $Repository.Split('/', 2)
  $commentIds = @(Get-ResultCommentIds $Repository $Number)
  if ($commentIds.Count -gt 0) {
    $commentId = $commentIds[0]
    Update-GitHubIssueComment -RepoOwner $owner -RepoName $name -CommentId $commentId -Comment $Body -AuthToken $authToken | Out-Null
    Write-Host "Updated result comment $commentId."
  }
  else {
    Add-GitHubIssueComment -RepoOwner $owner -RepoName $name -IssueNumber $Number -Comment $Body -AuthToken $authToken | Out-Null
    Write-Host 'Created result comment.'
  }

  $commentIds = @(Get-ResultCommentIds $Repository $Number)
  foreach ($duplicateId in $commentIds | Select-Object -Skip 1) {
    Remove-ResultComment $Repository $duplicateId
  }
}

$pullRequest = Get-SdkPullRequest $PullRequestUrl
$repository = $pullRequest.Repository
$number = $pullRequest.Number

$before = Get-PullRequestState $repository $number
if ($before.state -ne 'open') {
  Write-Host "$PullRequestUrl is $($before.state). No check was run."
  return
}

Write-Host "Checking $PullRequestUrl at head $($before.head.sha)."
if ([string]::IsNullOrWhiteSpace($env:AZSDK)) {
  throw 'AZSDK must be set by the shared azsdk CLI installer.'
}
$output = & $env:AZSDK pkg validate-service-api-readiness --pull-request-url $PullRequestUrl --record-release-plan --output json
$cliExitCode = $LASTEXITCODE

if ($cliExitCode -eq 0) {
  $result = ($output -join "`n") | ConvertFrom-Json
  Write-Host "Readiness status: $($result.status) ($($result.plane))."
  Write-Host "Readiness details: $(ConvertTo-MarkdownText $result.detail)"
  $headSha = $result.headSha
  $body = Format-ServiceApiReadinessComment $result $PipelineRunUrl
  $passed = Test-ServiceApiReadinessPassed $result
}
else {
  Write-Host "##vso[task.logissue type=error]The azsdk readiness command failed with exit code $cliExitCode."
  $headSha = $before.head.sha
  $body = Format-ServiceApiReadinessErrorComment $headSha $PipelineRunUrl
  $passed = $false
}

$after = Get-PullRequestState $repository $number
if ($after.state -ne 'open' -or $after.head.sha -ne $headSha) {
  Write-Host "The pull request closed or changed during the check (checked $headSha, now $($after.head.sha)). The result was not published."
}
else {
  Set-ResultComment $repository $number $body

  $hasPassedLabel = @($after.labels | Where-Object name -EQ $ServiceApiReadinessPassedLabel).Count -gt 0
  $owner, $name = $repository.Split('/', 2)
  if ($passed -and -not $hasPassedLabel) {
    Add-GitHubIssueLabels -RepoOwner $owner -RepoName $name -IssueNumber $number -Labels $ServiceApiReadinessPassedLabel -AuthToken $authToken | Out-Null
    Write-Host "Added $ServiceApiReadinessPassedLabel."
  }
  elseif (-not $passed -and $hasPassedLabel) {
    Remove-GitHubIssueLabel -RepoOwner $owner -RepoName $name -IssueNumber $number -LabelName $ServiceApiReadinessPassedLabel -AuthToken $authToken | Out-Null
    Write-Host "Removed $ServiceApiReadinessPassedLabel."
  }
}

if ($cliExitCode -ne 0) {
  exit 1
}
