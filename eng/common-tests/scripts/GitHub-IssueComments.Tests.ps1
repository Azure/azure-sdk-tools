BeforeAll {
    . (Join-Path $PSScriptRoot '../../common/scripts/Invoke-GitHubAPI.ps1')
}

Describe 'Shared GitHub issue comment client' -Tag 'UnitTest' {
    It 'returns every comment when REST emits paginated arrays as one pipeline object' {
        Mock Invoke-RestMethod {
            param($Uri)
            if ($Uri -match 'page=1$') {
                $comments = @(1..100 | ForEach-Object { [pscustomobject]@{ id = $_; body = 'comment' } })
                return ,$comments
            }
            return ,@([pscustomobject]@{ id = 101; body = 'last comment' })
        }

        $comments = @(Get-GitHubIssueComments -RepoOwner Azure -RepoName azure-sdk-for-net -IssueNumber 42 -AuthToken fixture-token)

        $comments.Count | Should -Be 101
        $comments[-1].id | Should -Be 101
        Should -Invoke Invoke-RestMethod -Times 2 -Exactly
    }

    It 'deletes a comment through the shared authenticated client' {
        Mock Invoke-RestMethod {}

        Remove-GitHubIssueComment -RepoOwner Azure -RepoName azure-sdk-for-net -CommentId 123 -AuthToken fixture-token

        Should -Invoke Invoke-RestMethod -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'DELETE' -and $Uri -eq 'https://api.github.com/repos/Azure/azure-sdk-for-net/issues/comments/123' -and
            $Headers.Authorization -eq 'bearer fixture-token'
        }
    }

    It 'selects only bot comments whose bodies start with the supplied marker' {
        Mock Get-GitHubIssueComments {
            @(
                [pscustomobject]@{ id = 1; user = @{ type = 'Bot' }; body = '<!-- marker --> result' },
                [pscustomobject]@{ id = 2; user = @{ type = 'User' }; body = '<!-- marker --> copied' },
                [pscustomobject]@{ id = 3; user = @{ type = 'Bot' }; body = 'other <!-- marker --> result' }
            )
        }

        $ids = @(Get-GitHubBotIssueCommentIds -RepoOwner Azure -RepoName azure-sdk-for-net -IssueNumber 42 -CommentMarker '<!-- marker -->' -AuthToken fixture-token)

        $ids | Should -Be @(1)
        Should -Invoke Get-GitHubIssueComments -Times 1 -Exactly -ParameterFilter { $AuthToken -eq 'fixture-token' }
    }

    It 'accepts an already deleted comment without hiding other HTTP failures' {
        Mock Invoke-RestMethod { throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Not found', [System.Net.Http.HttpResponseMessage]::new([System.Net.HttpStatusCode]::NotFound)) }

        { Remove-GitHubIssueComment -RepoOwner Azure -RepoName azure-sdk-for-net -CommentId 123 -AuthToken fixture-token } | Should -Not -Throw
    }

    It 'propagates a comment deletion permission failure' {
        Mock Invoke-RestMethod { throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Forbidden', [System.Net.Http.HttpResponseMessage]::new([System.Net.HttpStatusCode]::Forbidden)) }

        { Remove-GitHubIssueComment -RepoOwner Azure -RepoName azure-sdk-for-net -CommentId 123 -AuthToken fixture-token } | Should -Throw '*Forbidden*'
    }
}
