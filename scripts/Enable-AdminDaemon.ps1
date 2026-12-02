<#
.SYNOPSIS
  注册并启动 WinCUA v2.0 管理员级高权限常驻守护进程（穿透 Windows UIPI，可操控管理员版 Revit / AutoCAD / 广联达 / 安装器）。
.DESCRIPTION
  本脚本会按标准 Windows 流程弹出一次 UAC 确认框，注册名为 "WinCuaDaemon_Elevated" 的管理员计划任务并立即启动。
  之后非管理员权限的 Antigravity / Claude Code / Codex / Cursor / wincua CLI 均可通过 Named Pipe 无缝直连高权限守护进程。
#>
$ErrorActionPreference = 'Stop'

# Standard Windows UAC self-elevation if not already running as Administrator
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host '正在请求 Windows 管理员 UAC 授权以注册 WinCuaDaemon 高权限守护任务...' -ForegroundColor Yellow
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") -Wait
    exit $LASTEXITCODE
}

$pluginRoot = Split-Path -Parent $PSScriptRoot
$driverExe  = Join-Path $pluginRoot 'driver\bin\Release\net9.0-windows\WinCuaDriver.exe'
$stateDir   = Join-Path $pluginRoot 'state'
$taskName   = 'WinCuaDaemon_Elevated'

if (-not (Test-Path -LiteralPath $driverExe)) {
    throw "WinCuaDriver.exe not found at $driverExe. Please build driver first."
}

# Stop any non-elevated daemon cleanly before starting elevated instance
Stop-Process -Name 'WinCuaDriver' -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

$action   = New-ScheduledTaskAction -Execute $driverExe -Argument "--daemon `"$stateDir`""
$trigger  = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
$taskPrincipal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Principal $taskPrincipal -Description 'WinCUA v2.0 Elevated Shared Desktop Bus (UIPI-capable)' -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
Start-Sleep -Milliseconds 900

Write-Host ''
Write-Host "已成功注册并启动高权限守护任务: $taskName (RunLevel=Highest)" -ForegroundColor Green
Write-Host '您现在可运行 `wincua status` 确认 "isElevated": true。' -ForegroundColor Cyan
