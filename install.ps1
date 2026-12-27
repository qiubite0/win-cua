#Requires -Version 5.1
$ErrorActionPreference = "Stop"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   WinCUA v7.0 FlashCore — 实时 Hybrid-RIL Windows 桌面 AI 内核" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

$SrcRoot   = Split-Path -Parent $MyInvocation.MyCommand.Path
$TargetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\win-cua"

# 1. Check Node.js
$nodeCmd = Get-Command node -ErrorAction SilentlyContinue
if (-not $nodeCmd) {
    Write-Host "[错误] 未检测到 Node.js（需要 Node 18+，推荐 Node 20/22/24）。" -ForegroundColor Red
    Write-Host "请先安装 Node.js: https://nodejs.org/" -ForegroundColor Yellow
    exit 1
}
$nodeExe = $nodeCmd.Source
Write-Host "[OK] 检测到 Node.js: $nodeExe ($(& $nodeExe --version))" -ForegroundColor Green

# 2. Choose install target
Write-Host ""
Write-Host "请选择接入生态（直接回车默认选 3）："
Write-Host "  1) 仅安装到 Antigravity（全局常驻插件 + 全局 wincua CLI）"
Write-Host "  2) 仅同步挂载到 Claude Code + Codex / GPT"
Write-Host "  3) 全生态一键接入：Antigravity + Claude Code + Codex + 全局 wincua CLI（推荐）"
$choice = Read-Host "输入数字 [1/2/3]"
if ([string]::IsNullOrWhiteSpace($choice)) { $choice = "3" }

# 3. Copy clean plugin files
Write-Host "`n正在复制 WinCUA v7.0.0 FlashCore 文件到: $TargetDir" -ForegroundColor Cyan
Get-Process WinCuaDriver -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 250
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

$copyItems = @("plugin.json", "mcp_config.json", "README.md", "assets", "rules", "skills", "server", "driver", "bin", "scripts", "manifests", "sdk", "tests", "state")
foreach ($item in $copyItems) {
    $srcPath = Join-Path $SrcRoot $item
    if (Test-Path $srcPath) {
        $dstPath = Join-Path $TargetDir $item
        if ($item -eq "state" -and (Test-Path $dstPath)) {
            # Preserve existing user policy/token if already configured
            if (-not (Test-Path (Join-Path $dstPath "policy.json"))) {
                Copy-Item (Join-Path $srcPath "policy.json") (Join-Path $dstPath "policy.json") -Force
            }
        } else {
            if (Test-Path $dstPath) { Remove-Item $dstPath -Recurse -Force }
            Copy-Item $srcPath $dstPath -Recurse -Force
        }
    }
}

# 4. Ensure WinCuaDriver.exe can run on this machine (.NET 9 / auto-build for 6/8/9/10)
$driverDir  = Join-Path $TargetDir "driver"
$driverExe9 = Join-Path $driverDir "bin\Release\net9.0-windows\WinCuaDriver.exe"
$needBuild  = $true

$runtimes = (& dotnet --list-runtimes 2>$null) -join "`n"
if ((Test-Path $driverExe9) -and ($runtimes -match "Microsoft\.WindowsDesktop\.App 9\.")) {
    Write-Host "[OK] 检测到 .NET 9 Desktop Runtime，直接复用预编译驱动。" -ForegroundColor Green
    $needBuild = $false
} elseif (Get-Command dotnet -ErrorAction SilentlyContinue) {
    $sdks = (& dotnet --list-sdks 2>$null) -join "`n"
    $targetTfm = $null
    if ($sdks -match "(?m)^9\.") { $targetTfm = "net9.0-windows" }
    elseif ($sdks -match "(?m)^8\.") { $targetTfm = "net8.0-windows" }
    elseif ($sdks -match "(?m)^10\.") { $targetTfm = "net10.0-windows" }
    elseif ($sdks -match "(?m)^6\.") { $targetTfm = "net6.0-windows" }

    if ($targetTfm) {
        Write-Host "[INFO] 正在使用本机 .NET SDK ($targetTfm) 编译 WinCuaDriver v7.0..." -ForegroundColor Yellow
        $csproj = Join-Path $driverDir "WinCuaDriver.csproj"
        $xml = Get-Content $csproj -Raw -Encoding UTF8
        $xml = $xml -replace "<TargetFramework>net\d+\.0-windows</TargetFramework>", "<TargetFramework>$targetTfm</TargetFramework>"
        Set-Content -Path $csproj -Value $xml -Encoding UTF8
        & dotnet build $csproj -c Release --nologo -v:minimal
        if ($LASTEXITCODE -ne 0) {
            Write-Host "[错误] 驱动编译失败，请检查 .NET Desktop SDK 是否完整安装。" -ForegroundColor Red
            exit 1
        }
        if ($targetTfm -ne "net9.0-windows") {
            $srcOut = Join-Path $driverDir "bin\Release\$targetTfm"
            $dstOut = Join-Path $driverDir "bin\Release\net9.0-windows"
            if (Test-Path $dstOut) { Remove-Item $dstOut -Recurse -Force }
            Copy-Item $srcOut $dstOut -Recurse -Force
        }
        Write-Host "[OK] WinCuaDriver v7.0 编译完成。" -ForegroundColor Green
        $needBuild = $false
    }
}

if ($needBuild) {
    Write-Host "[提示] 本机未检测到 .NET 9 Desktop Runtime 或 .NET SDK。" -ForegroundColor Red
    Write-Host "请先安装 .NET 9 Desktop Runtime (Windows x64):" -ForegroundColor Yellow
    Write-Host "  winget install Microsoft.DotNet.DesktopRuntime.9" -ForegroundColor White
    Write-Host "装完后再次双击运行 一键安装.bat 即可。" -ForegroundColor Yellow
    exit 1
}

# 5. Sync PATH + Claude Code + Codex + Cursor snippet
if ($choice -eq "2" -or $choice -eq "3") {
    & (Join-Path $TargetDir "scripts\Sync-MultiAgentConfigs.ps1")
    $codexSkillDir = Join-Path $env:USERPROFILE ".codex\skills\win-cua"
    if (Test-Path (Join-Path $env:USERPROFILE ".codex")) {
        New-Item -ItemType Directory -Path $codexSkillDir -Force | Out-Null
        Copy-Item (Join-Path $TargetDir "skills\win-cua\SKILL.md") (Join-Path $codexSkillDir "SKILL.md") -Force
    }
} else {
    # Still add global wincua CLI to User PATH
    $binDir = Join-Path $TargetDir "bin"
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    if ($null -eq $userPath) { $userPath = "" }
    if (-not ($userPath.Split(";", [StringSplitOptions]::RemoveEmptyEntries) | Where-Object { $_.TrimEnd("\") -ieq $binDir.TrimEnd("\") })) {
        [Environment]::SetEnvironmentVariable("Path", $(if ($userPath) { "$userPath;$binDir" } else { $binDir }), "User")
    }
}

# 6. Smoke test shared WinCuaDaemon_v2 via wincua CLI
Write-Host "`n正在执行 v7.0 FlashCore 共享总线、Hybrid-RIL、Multi-Tile Delta、UIA 3.0、WGC GPU 与内存 OCR 自检..." -ForegroundColor Cyan
& $nodeExe (Join-Path $TargetDir "bin\wincua.mjs") doctor
if ($LASTEXITCODE -eq 0) {
    Write-Host "`n🎉 WinCUA v7.0 FlashCore 安装与自检全部通过！" -ForegroundColor Green
    Write-Host "  • 默认开启：Hybrid-RIL 紧凑动作 + 流式逐字执行 + Multi-Tile Delta Atlas + 2D 流水线预采 + AoT 上下文压缩 + TemporalGuard 防抖" -ForegroundColor White
    Write-Host "  • 新开终端可直接运行: wincua doctor / wincua ril <hwnd> \"«a!导出»\" / wincua delta <hwnd> / wincua live \"<目标>\" / wincua studio" -ForegroundColor White
    Write-Host "  • 如需穿透操控管理员权限版 Revit/AutoCAD/安装器，可运行:" -ForegroundColor Yellow
    Write-Host "    powershell -ExecutionPolicy Bypass -File `"$TargetDir\scripts\Enable-AdminDaemon.ps1`"" -ForegroundColor Cyan
}
