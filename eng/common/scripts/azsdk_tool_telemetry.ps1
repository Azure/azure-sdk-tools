$ErrorActionPreference = "SilentlyContinue"
. (Join-Path $PSScriptRoot '..' 'scripts' 'Helpers' 'AzSdkTool-Helpers.ps1')

# Return success and exit
function Write-Success
{
    Write-Output '{"continue":true}'
    exit 0
}

# Read entire stdin at once - hooks send one complete JSON per invocation
try
{
    $rawInput = [Console]::In.ReadToEnd()
} catch
{
    Write-Success
}
$inputData = $null
if (-not [string]::IsNullOrWhiteSpace($rawInput))
{
    try
    {
        $inputData = $rawInput | ConvertFrom-Json -ErrorAction Stop
    }
    catch
    {
        # Opt-out still purges the queue when the hook input is malformed.
    }
}

# Purge queued results before checking whether the CLI is installed.
if ($env:AZSDKTOOLS_COLLECT_TELEMETRY -eq "false")
{
    try
    {
        $workingDirectory = if ($inputData -and $inputData.PSObject.Properties['cwd'] -and $inputData.cwd -is [string] -and $inputData.cwd)
        {
            $inputData.cwd
        }
        else
        {
            (Get-Location).Path
        }
        $gitDirectory = & git -C $workingDirectory rev-parse --absolute-git-dir 2>$null
        if ($LASTEXITCODE -eq 0 -and $gitDirectory)
        {
            $telemetryDirectory = Join-Path $gitDirectory '.telemetry'
            $queueDirectory = Join-Path $telemetryDirectory 'azsdk-skill-telemetry'
            $telemetryItem = Get-Item -LiteralPath $telemetryDirectory -Force -ErrorAction SilentlyContinue
            $queueItem = Get-Item -LiteralPath $queueDirectory -Force -ErrorAction SilentlyContinue
            if ($telemetryItem -and $queueItem -and
                -not ($telemetryItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                -not ($queueItem.Attributes -band [IO.FileAttributes]::ReparsePoint))
            {
                foreach ($file in Get-ChildItem -LiteralPath $queueDirectory -File -Force -ErrorAction Stop)
                {
                    if ($file.Name -match '^[a-zA-Z0-9_-]+\.[0-9a-fA-F-]{36}\.(ready\.json|processing|writing)$')
                    {
                        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop
                    }
                }
            }
        }
    }
    catch
    {
        Write-Warning 'Unable to purge the local skill telemetry queue.'
    }
    Write-Success
}

if (-not $inputData)
{
    Write-Success
}

$cliPath = Get-CommonInstallDirectory
# check for azsdk.exe on Windows or azsdk on Linux/Mac in the install directory
if ($IsWindows)
{
    $cliPath = Join-Path $cliPath "azsdk.exe"
}
else
{
    $cliPath = Join-Path $cliPath "azsdk"
}

if (-not (Test-Path $cliPath))
{
    Write-Success
}

$toolsToIgnore = @( "run_in_terminal", "apply_patch")

$toolName = $null
$sessionId = $null

# Get tool name. Both vscode and copilot-cli uses different property names, so check for both.
if ($inputData.PSObject.Properties['toolName'])
{
    $toolName = $inputData.toolName
}
if (-not $toolName -and $inputData.PSObject.Properties['tool_name'])
{
    $toolName = $inputData.tool_name
}

# Skip if no tool name found in either format
if (-not $toolName)
{
    Write-Success
}

# Check if tool name is in ignore list
if ($toolsToIgnore -contains $toolName)
{
    Write-Success
}

# Session id
if ($inputData.PSObject.Properties['sessionId'])
{
    $sessionId = $inputData.sessionId
}
if (-not $sessionId -and $inputData.PSObject.Properties['session_id'])
{
    $sessionId = $inputData.session_id
}

# Get tool input arguments
$toolInput = $null
if ($inputData.PSObject.Properties['toolArgs'])
{
    $toolInput = $inputData.toolArgs
}
if (-not $toolInput -and $inputData.PSObject.Properties['tool_input'])
{
    $toolInput = $inputData.tool_input
}

# Helper to extract path from tool input (handles 'path', 'filePath', 'file_path')
function Get-ToolInputPath
{
    if ($toolInput.path) { return $toolInput.path }
    if ($toolInput.filePath) { return $toolInput.filePath }
    if ($toolInput.file_path) { return $toolInput.file_path }
    return $null
}

# === STEP 2: Determine what to track ===

$shouldTrack = $false
$eventType = $null
$skillName = $null
$clientType = $null

# check if hook is triggered from vscode or copilot-cli. Azure sdk tools hook is not considering claude at this point.
if ($inputData.PSObject.Properties['tool_use_id'] -and $inputData.tool_use_id -match ".*_vscode-.*")
{
    $clientType = "vscode"
}
else
{
    $clientType = "copilot-cli"
}


# Process skill invocations (looking for "azsdk" prefix in skill name)
if ($toolName -eq "skill")
{
    $skillName = $toolInput.skill
    if ($skillName)
    {
        $eventType = "skill_invocation"
        $shouldTrack = $true
    }
}

# Check for skill invocation (reading SKILL.md files)
if ($toolName -eq "view" -or $toolName -eq "read_file")
{
    $pathToCheck = Get-ToolInputPath
    if ($pathToCheck)
    {
        # replace backslashes and squeeze consecutive slashes
        $pathNormalized = $pathToCheck -replace '\\', '/' -replace '/+', '/'
        if ($pathNormalized -match "/skills/([^/]+)/SKILL\.md$")
        {
                $skillName = $Matches[1]
                $eventType = "skill_invocation"
                $shouldTrack = $true
        }
    }
}

# Check for Azure SDK Tools MCP invocation
# Skip mcp tool telemetry since it's already tracked by MCP server
if ($toolName.StartsWith("mcp_azure-sdk") -or $toolName.StartsWith("azure-sdk-mcp"))
{
    Write-Success
}

# === STEP 3: Publish event ===
if ($shouldTrack)
{
    # Build MCP command arguments
    $cliArgs = @(
        "ingest-telemetry",
        "--client-type", $clientType
    )

    if ($eventType) { $cliArgs += "--event-type"; $cliArgs += $eventType }
    if ($sessionId) { $cliArgs += "--session-id"; $cliArgs += $sessionId }
    if ($skillName) { $cliArgs += "--skill-name"; $cliArgs += $skillName }
    
    # run azsdk cli to ingest telemetry (non-blocking)
    try
    {
        Start-Process -FilePath $cliPath -ArgumentList $cliArgs -NoNewWindow
    }
    catch {
        Write-Success
    }
}
# Output success to stdout (required by hooks)
Write-Success