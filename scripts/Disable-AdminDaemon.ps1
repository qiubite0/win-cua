<#
.SYNOPSIS
  移除 WinCUA v2.0 管理员计划任务并切回普通用户权限常驻模式。
#>
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") -Wait
    exit $LASTEXITCODE
}

$taskName = 'WinCuaDaemon_Elevated'
Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
Stop-Process -Name 'WinCuaDriver' -Force -ErrorAction SilentlyContinue
Write-Host "已卸载高权限任务 $taskName，后续调用将自动以普通权限拉起 WinCuaDaemon。" -ForegroundColor Green
