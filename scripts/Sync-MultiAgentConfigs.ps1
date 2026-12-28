<#
.SYNOPSIS
  安全备份并同步接入 WinCUA v8.0 HyperMind 到本机全部多 Agent 生态（Antigravity、Claude Code、Codex、.agents、Cursor 模板 + 全局 wincua CLI PATH）。
#>
$ErrorActionPreference = 'Stop'

$pluginRoot = Split-Path -Parent $PSScriptRoot
$mcpScript  = (Join-Path $pluginRoot 'server\mcp-server.mjs').Replace('\', '/')
$binDir     = Join-Path $pluginRoot 'bin'
$stateDir   = Join-Path $pluginRoot 'state'
$skillSrc   = Join-Path $pluginRoot 'skills\win-cua\SKILL.md'
$stamp      = Get-Date -Format 'yyyyMMdd-HHmmss'

New-Item -ItemType Directory -Force -Path $stateDir | Out-Null

# 1. Add bin\ to User PATH (idempotent)
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($null -eq $userPath) { $userPath = '' }
$parts = $userPath.Split(';', [StringSplitOptions]::RemoveEmptyEntries)
if (-not ($parts | Where-Object { $_.TrimEnd('\') -ieq $binDir.TrimEnd('\') })) {
    $newPath = if ($userPath) { "$userPath;$binDir" } else { $binDir }
    [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
    Write-Host "[PATH] 已将 $binDir 加入用户 PATH（新开终端可直接运行 wincua）" -ForegroundColor Green
} else {
    Write-Host "[PATH] $binDir 已在用户 PATH 中" -ForegroundColor Cyan
}

# 2. Sync Claude Code (~/.claude.json + ~/.claude/skills/win-cua/SKILL.md) with backup
$claudePath = Join-Path $env:USERPROFILE '.claude.json'
if (Test-Path -LiteralPath $claudePath) {
    Copy-Item -LiteralPath $claudePath -Destination "$claudePath.bak.$stamp" -Force
    $json = Get-Content -LiteralPath $claudePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $json.PSObject.Properties['mcpServers']) {
        $json | Add-Member -NotePropertyName 'mcpServers' -NotePropertyValue ([pscustomobject]@{})
    }
    $entry = [pscustomobject]@{
        type    = 'stdio'
        command = 'node'
        args    = @($mcpScript)
        env     = [pscustomobject]@{ WINCUA_AGENT_ID = 'claude-code' }
    }
    if ($json.mcpServers.PSObject.Properties['win-cua']) {
        $json.mcpServers.'win-cua' = $entry
    } else {
        $json.mcpServers | Add-Member -NotePropertyName 'win-cua' -NotePropertyValue $entry
    }
    [IO.File]::WriteAllText($claudePath, ($json | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
    Write-Host "[Claude Code] 已备份并同步接入 win-cua v8.0 MCP -> $claudePath" -ForegroundColor Green
} else {
    Write-Host "[Claude Code] 未检测到 $claudePath，跳过" -ForegroundColor Yellow
}

$claudeSkillsDir = Join-Path $env:USERPROFILE '.claude\skills\win-cua'
if ((Test-Path -LiteralPath $skillSrc) -and (Test-Path -LiteralPath (Join-Path $env:USERPROFILE '.claude'))) {
    New-Item -ItemType Directory -Force -Path $claudeSkillsDir | Out-Null
    Copy-Item -LiteralPath $skillSrc -Destination (Join-Path $claudeSkillsDir 'SKILL.md') -Force
    Write-Host "[Claude Code Skill] 已同步 v8.0 SKILL.md -> $claudeSkillsDir" -ForegroundColor Green
}

# 3. Sync Codex (~/.codex/config.toml + ~/.codex/skills/win-cua/SKILL.md) with backup
$codexPath = Join-Path $env:USERPROFILE '.codex\config.toml'
if (Test-Path -LiteralPath $codexPath) {
    Copy-Item -LiteralPath $codexPath -Destination "$codexPath.bak.$stamp" -Force
    $raw = Get-Content -LiteralPath $codexPath -Raw -Encoding UTF8
    $block = @"

[mcp_servers.win-cua]
command = "node"
args = ["$mcpScript"]

[mcp_servers.win-cua.env]
WINCUA_AGENT_ID = "codex"
"@
    if ($raw -match '(?m)^\[mcp_servers\.win-cua\]') {
        $raw = [regex]::Replace($raw, '(?ms)\r?\n?\[mcp_servers\.win-cua\].*?(?=\r?\n\[(?!(?:mcp_servers\.win-cua\.))|\z)', $block.TrimStart())
    } else {
        $raw = $raw.TrimEnd() + "`r`n" + $block + "`r`n"
    }
    [IO.File]::WriteAllText($codexPath, $raw, [Text.UTF8Encoding]::new($false))
    Write-Host "[Codex] 已备份并同步接入 win-cua v8.0 MCP -> $codexPath" -ForegroundColor Green
} else {
    Write-Host "[Codex] 未检测到 $codexPath，跳过" -ForegroundColor Yellow
}

$codexSkillsDir = Join-Path $env:USERPROFILE '.codex\skills\win-cua'
if ((Test-Path -LiteralPath $skillSrc) -and (Test-Path -LiteralPath (Join-Path $env:USERPROFILE '.codex'))) {
    New-Item -ItemType Directory -Force -Path $codexSkillsDir | Out-Null
    Copy-Item -LiteralPath $skillSrc -Destination (Join-Path $codexSkillsDir 'SKILL.md') -Force
    Write-Host "[Codex Skill] 已同步 v8.0 SKILL.md -> $codexSkillsDir" -ForegroundColor Green
}

# 4. Sync shared ~/.agents/skills/win-cua/SKILL.md if ~/.agents exists
$agentsRoot = Join-Path $env:USERPROFILE '.agents'
if ((Test-Path -LiteralPath $skillSrc) -and (Test-Path -LiteralPath $agentsRoot)) {
    $agentsSkillDir = Join-Path $agentsRoot 'skills\win-cua'
    New-Item -ItemType Directory -Force -Path $agentsSkillDir | Out-Null
    Copy-Item -LiteralPath $skillSrc -Destination (Join-Path $agentsSkillDir 'SKILL.md') -Force
    Write-Host "[Shared .agents Skill] 已同步 v8.0 SKILL.md -> $agentsSkillDir" -ForegroundColor Green
}

# 5. Generate ready-to-drop Cursor / Windsurf snippet
$cursorSnippet = @{
    mcpServers = @{
        'win-cua' = @{
            command = 'node'
            args    = @($mcpScript)
            env     = @{ WINCUA_AGENT_ID = 'cursor' }
        }
    }
}
$snippetPath = Join-Path $stateDir 'cursor-mcp-snippet.json'
[IO.File]::WriteAllText($snippetPath, ($cursorSnippet | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
Write-Host "[Cursor 模板] 已生成 -> $snippetPath" -ForegroundColor Cyan
