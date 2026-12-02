Import-Module Pester

Set-StrictMode -Version 3

BeforeAll {
  . (Join-Path $PSScriptRoot '../ServiceApiReadiness-Helpers.ps1')
  . (Join-Path $PSScriptRoot '../../common/scripts/Invoke-GitHubAPI.ps1')
  $entrypoint = Join-Path $PSScriptRoot '../Invoke-ServiceApiReadinessCheck.ps1'
  $ast = [System.Management.Automation.Language.Parser]::ParseFile($entrypoint, [ref]$null, [ref]$null)
  $publisher = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Set-ResultComment' }, $true)
  Invoke-Expression $publisher.Extent.Text
  $script:authToken = 'fixture-token'

  function New-ReadinessResult([string]$Status = 'Passed', [string]$Plane = 'management-plane', [object[]]$MatchedTypes = $null) {
    if ($null -eq $MatchedTypes) {
      $MatchedTypes = @([pscustomobject]@{ resourceType = 'accounts'; regions = @('East US', 'West US') })
    }
    return [pscustomobject]@{
      status = $Status
      plane = $Plane
      headSha = 'a' * 40
      headRepository = 'Azure/azure-sdk-for-net'
      checkedAt = '2026-11-24T23:42:54+00:00'
      detail = 'API versions were read from SDK metadata files.'
      projects = @([pscustomobject]@{
          status = $Status
          namespace = 'Microsoft.CognitiveServices'
          detail = '1 of 2 provider resource types advertise the exact version.'
          source = [pscustomobject]@{
            packagePath = 'sdk/cognitiveservices/Azure.ResourceManager.CognitiveServices'
            commitSha = 'b' * 40
            apiVersion = '2026-11-15-preview'
            metadataFiles = @('sdk/example/metadata/tsp-location.yaml', 'sdk/example/metadata/metadata.json')
          }
          matches = $MatchedTypes
        })
    }
  }
}

Describe 'Get-SdkPullRequest' -Tag 'UnitTest' {
  It 'parses an Azure SDK pull request URL' {
    $pullRequest = Get-SdkPullRequest 'https://github.com/Azure/azure-sdk-for-go/pull/42'
    $pullRequest.Repository | Should -Be 'Azure/azure-sdk-for-go'
    $pullRequest.Number | Should -Be 42
  }

  It 'rejects <Url>' -ForEach @(
    @{ Url = 'https://github.com/Azure/azure-rest-api-specs/pull/1' }
    @{ Url = 'https://github.com/contoso/azure-sdk-for-net/pull/1' }
    @{ Url = 'https://github.com/Azure/azure-sdk-for-net/pull/1; rm -rf /' }
    @{ Url = 'https://github.com/Azure/azure-sdk-for-net/issues/1' }
  ) {
    { Get-SdkPullRequest $Url } | Should -Throw '*Azure SDK pull request URL*'
  }
}

Describe 'Test-ServiceApiReadinessPassed' -Tag 'UnitTest' {
  It 'returns <Expected> for <Status> <Plane>' -ForEach @(
    @{ Status = 'Passed'; Plane = 'management-plane'; Expected = $true }
    @{ Status = 'Passed'; Plane = 'data-plane'; Expected = $false }
    @{ Status = 'Not detected'; Plane = 'management-plane'; Expected = $false }
    @{ Status = 'Inconclusive'; Plane = 'management-plane'; Expected = $false }
  ) {
    Test-ServiceApiReadinessPassed ([pscustomobject]@{ status = $Status; plane = $Plane }) | Should -Be $Expected
  }
}

Describe 'Format-ServiceApiReadinessComment' -Tag 'UnitTest' {
  It 'starts with the shared marker and checked head' {
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult) 'https://dev.azure.com/run/1'
    $body | Should -BeLike "$ServiceApiReadinessCommentMarker`n<!-- checked-head:$('a' * 40) -->`n*"
  }

  It 'shows <Display> for <Status> <Plane>' -ForEach @(
    @{ Status = 'Passed'; Plane = 'management-plane'; Display = 'Ready' }
    @{ Status = 'Not detected'; Plane = 'management-plane'; Display = 'Not ready' }
    @{ Status = 'Inconclusive'; Plane = 'management-plane'; Display = 'Unknown' }
    @{ Status = 'Inconclusive'; Plane = 'data-plane'; Display = 'Not applicable' }
  ) {
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult $Status $Plane) 'https://dev.azure.com/run/1'
    $body | Should -Match "(?m)^## Service API-version check: $Display$"
    $body | Should -Match "(?m)^- Result: \*\*$Display\*\*$"
  }

  It 'lists matching resource types with regions and links the pipeline run' {
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult) 'https://dev.azure.com/run/1'
    $body | Should -Match '\| accounts \| East US, West US \|'
    $body | Should -Match '<details><summary>Matching resource types \(1\)</summary>'
    $body | Should -Match '\[Pipeline run\]\(https://dev.azure.com/run/1\)'
  }

  It 'links metadata evidence files at the checked SDK head' {
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult) 'https://dev.azure.com/run/1'
    $body | Should -Match '\[sdk/example/metadata/tsp-location\.yaml\]\(https://github\.com/Azure/azure-sdk-for-net/blob/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/sdk/example/metadata/tsp-location\.yaml\)'
  }

  It 'omits the resource-type section when nothing matched' {
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult 'Not detected' -MatchedTypes @()) 'https://dev.azure.com/run/1'
    $body | Should -Not -Match '<details>'
  }

  It 'escapes markdown and HTML in CLI text' {
    $result = New-ReadinessResult
    $result.projects[0].detail = "<script>`n*bold* | pipe"
    $body = Format-ServiceApiReadinessComment $result 'https://dev.azure.com/run/1'
    $body | Should -Match ([regex]::Escape('- \<script\> \*bold\* \| pipe'))
  }

  It 'drops regions when the comment would exceed the GitHub limit' {
    $regions = @(1..60 | ForEach-Object { "Region $_ with a long name" })
    $matched = @(1..100 | ForEach-Object { [pscustomobject]@{ resourceType = "type$_"; regions = $regions } })
    $body = Format-ServiceApiReadinessComment (New-ReadinessResult -MatchedTypes $matched) 'https://dev.azure.com/run/1'

    $body.Length | Should -BeLessOrEqual $GitHubCommentLimit
    $body | Should -Not -Match 'Region 1 with'
    $body | Should -Match '(?m)^- type100$'
    $body | Should -Match 'Regions are omitted'
  }

  It 'uses a bounded summary when omitting regions is not enough' {
    $matched = @(1..1000 | ForEach-Object {
        [pscustomobject]@{ resourceType = ('resource-type-' + ('x' * 100) + $_); regions = @('East US') }
      })
    $result = New-ReadinessResult -MatchedTypes $matched
    $result.detail = 'The result was not recorded: the API version is missing.'
    $body = Format-ServiceApiReadinessComment $result 'https://dev.azure.com/run/1'

    $body.Length | Should -BeLessOrEqual $GitHubCommentLimit
    $body | Should -Match 'The result is too large to include in a comment'
    $body | Should -Match 'The result was not recorded: the API version is missing'
    $body | Should -Match '\[pipeline run\]\(https://dev.azure.com/run/1\)'
    $body | Should -Not -Match 'resource-type-'
  }

  It 'keeps the summary within the GitHub limit when the detail itself is too long' {
    $result = New-ReadinessResult
    $result.detail = ('x' * ($GitHubCommentLimit + 1)) + ' The result was not recorded: the API version is missing.'

    $body = Format-ServiceApiReadinessComment $result 'https://dev.azure.com/run/1'

    $body.Length | Should -BeLessOrEqual $GitHubCommentLimit
    $body | Should -Match 'The result is too large to include in a comment'
    $body | Should -Match 'The result was not recorded: the API version is missing'
  }

  It 'does not split a Unicode character when shortening detail' -ForEach @(
    @{ Padding = '' }
    @{ Padding = 'x' }
  ) {
    $result = New-ReadinessResult
    $result.detail = ([char]::ConvertFromUtf32(0x1F600) * $GitHubCommentLimit) + $Padding + ' The result was not recorded.'

    $body = Format-ServiceApiReadinessComment $result 'https://dev.azure.com/run/1'

    $body.Length | Should -BeLessOrEqual $GitHubCommentLimit
    $body | Should -Match 'The result was not recorded'
    $body | Should -Not -Match '(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])'
  }
}

Describe 'Format-ServiceApiReadinessErrorComment' -Tag 'UnitTest' {
  It 'reports Unknown for the checked head and links the run' {
    $body = Format-ServiceApiReadinessErrorComment ('c' * 40) 'https://dev.azure.com/run/2'
    $body | Should -BeLike "$ServiceApiReadinessCommentMarker`n<!-- checked-head:$('c' * 40) -->`n*"
    $body | Should -Match '(?m)^## Service API-version check: Unknown$'
    $body | Should -Match '\[Pipeline run\]\(https://dev.azure.com/run/2\)'
  }
}

Describe 'Shared-client readiness comment publishing' -Tag 'UnitTest' {
  BeforeEach {
    Mock Invoke-RestMethod { throw 'Unexpected network request in a unit test.' }
    Mock Get-GitHubBotIssueCommentIds { @(10, 11, 12) }
    Mock Add-GitHubIssueComment {}
    Mock Update-GitHubIssueComment {}
    Mock Remove-GitHubIssueComment {}
  }

  It 'updates the original bot comment and removes duplicates through the shared client' {
    Set-ResultComment 'Azure/azure-sdk-for-net' 42 'new result'

    Should -Invoke Get-GitHubBotIssueCommentIds -Times 2 -Exactly -ParameterFilter {
      $RepoOwner -eq 'Azure' -and $RepoName -eq 'azure-sdk-for-net' -and $IssueNumber -eq 42 -and
      $CommentMarker -eq $ServiceApiReadinessCommentMarker -and $AuthToken -eq 'fixture-token'
    }
    Should -Invoke Update-GitHubIssueComment -Times 1 -Exactly -ParameterFilter { $CommentId -eq 10 -and $Comment -eq 'new result' -and $AuthToken -eq 'fixture-token' }
    Should -Invoke Remove-GitHubIssueComment -Times 2 -Exactly -ParameterFilter { $CommentId -in @(11, 12) -and $AuthToken -eq 'fixture-token' }
    Should -Invoke Add-GitHubIssueComment -Times 0
  }

  It 'creates a result only when no matching bot comment exists' {
    $script:commentLookup = 0
    Mock Get-GitHubBotIssueCommentIds {
      $script:commentLookup++
      if ($script:commentLookup -eq 1) { return @() }
      return @(10)
    }

    Set-ResultComment 'Azure/azure-sdk-for-net' 42 'first result'

    Should -Invoke Add-GitHubIssueComment -Times 1 -Exactly -ParameterFilter { $IssueNumber -eq 42 -and $Comment -eq 'first result' -and $AuthToken -eq 'fixture-token' }
    Should -Invoke Update-GitHubIssueComment -Times 0
    Should -Invoke Remove-GitHubIssueComment -Times 0
  }
}
