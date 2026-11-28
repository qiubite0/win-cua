#Requires -Version 5.1
$ErrorActionPreference = "Stop"

Write-Host "==============================================" -ForegroundColor Cyan
Write-Host "   WinCUA (Windows 原生常驻 Computer Use) 安装" -ForegroundColor Cyan
Write-Host "==============================================" -ForegroundColor Cyan

$SrcRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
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
Write-Host "请选择安装范围（直接回车默认选 3）："
Write-Host "  1) 仅安装到 Antigravity（全局常驻插件）"
Write-Host "  2) 仅挂载到 Codex / GPT（写入 ~/.codex/config.toml）"
Write-Host "  3) 同时安装到 Antigravity + Codex / GPT（推荐）"
$choice = Read-Host "输入数字 [1/2/3]"
if ([string]::IsNullOrWhiteSpace($choice)) { $choice = "3" }

# 3. Copy clean plugin files
Write-Host "`n正在复制插件文件到: $TargetDir" -ForegroundColor Cyan
Get-Process WinCuaDriver -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

$copyItems = @("plugin.json", "mcp_config.json", "README.md", "assets", "rules", "skills", "server", "driver", "state")
foreach ($item in $copyItems) {
    $srcPath = Join-Path $SrcRoot $item
    if (Test-Path $srcPath) {
        $dstPath = Join-Path $TargetDir $item
        if (Test-Path $dstPath) { Remove-Item $dstPath -Recurse -Force }
        Copy-Item $srcPath $dstPath -Recurse -Force
    }
}

# 4. Ensure WinCuaDriver.exe can run on this machine (.NET Desktop Runtime 9 / auto-build for 8/9/10)
$driverDir = Join-Path $TargetDir "driver"
$driverExe9 = Join-Path $driverDir "bin\Release\net9.0-windows\WinCuaDriver.exe"
$needBuild = $true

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
        Write-Host "[INFO] 正在使用本机 .NET SDK ($targetTfm) 自动编译驱动..." -ForegroundColor Yellow
        $csproj = Join-Path $driverDir "WinCuaDriver.csproj"
        $xml = Get-Content $csproj -Raw -Encoding UTF8
        $xml = $xml -replace "<TargetFramework>net\d+\.0-windows</TargetFramework>", "<TargetFramework>$targetTfm</TargetFramework>"
        Set-Content -Path $csproj -Value $xml -Encoding UTF8
        & dotnet build $csproj -c Release --nologo
        if ($LASTEXITCODE -ne 0) {
            Write-Host "[错误] 驱动编译失败，请检查 .NET Desktop SDK 是否完整安装。" -ForegroundColor Red
            exit 1
        }
        if ($targetTfm -ne "net9.0-windows") {
            # Copy compiled output to expected path so mcp-server.mjs finds it seamlessly
            $srcOut = Join-Path $driverDir "bin\Release\$targetTfm"
            $dstOut = Join-Path $driverDir "bin\Release\net9.0-windows"
            if (Test-Path $dstOut) { Remove-Item $dstOut -Recurse -Force }
            Copy-Item $srcOut $dstOut -Recurse -Force
        }
        Write-Host "[OK] 驱动已针对本机编译完成。" -ForegroundColor Green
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

# 5. Configure Codex / GPT if selected
if ($choice -eq "2" -or $choice -eq "3") {
    $codexDir = Join-Path $env:USERPROFILE ".codex"
    $codexToml = Join-Path $codexDir "config.toml"
    if (Test-Path $codexToml) {
        $bak = "$codexToml.bak-win-cua-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        Copy-Item $codexToml $bak -Force
        $raw = Get-Content $codexToml -Raw -Encoding UTF8
        $serverScript = Join-Path $TargetDir "server\mcp-server.mjs"
        if ($raw -notmatch "(?m)^\[mcp_servers\.win-cua\]") {
            $block = @"

[mcp_servers.win-cua]
command = '$nodeExe'
args = ['$serverScript']
startup_timeout_sec = 30.0
tool_timeout_sec = 150.0
"@
            Add-Content -Path $codexToml -Value $block -Encoding UTF8
            Write-Host "[OK] 已挂载到 Codex 配置: $codexToml (已备份至 $bak)" -ForegroundColor Green
        } else {
            Write-Host "[OK] Codex 配置中已存在 [mcp_servers.win-cua]，跳过重复写入。" -ForegroundColor Green
        }
        # Sync Codex skill
        $codexSkillDir = Join-Path $codexDir "skills\win-cua"
        New-Item -ItemType Directory -Path $codexSkillDir -Force | Out-Null
        Copy-Item (Join-Path $TargetDir "skills\win-cua\SKILL.md") (Join-Path $codexSkillDir "SKILL.md") -Force
        Write-Host "[OK] 已同步技能到 Codex: $codexSkillDir" -ForegroundColor Green
    } else {
        Write-Host "[跳过] 未检测到 ~/.codex/config.toml（如未安装 Codex 可忽略）。" -ForegroundColor Yellow
    }
}

# 6. Smoke test MCP server & driver handshake
Write-Host "`n正在执行安装自检（MCP 握手 + 驱动状态）..." -ForegroundColor Cyan
$serverMjs = (Join-Path $TargetDir "server\mcp-server.mjs") -replace "\\", "/"
$smokeJs = @"
import { spawn } from 'node:child_process';
const p = spawn(process.execPath, ['$serverMjs'], { stdio: ['pipe','pipe','pipe'], windowsHide: true });
let buf = '', ok = false;
p.stdout.setEncoding('utf8');
p.stdout.on('data', d => {
  buf += d;
  for (const line of buf.split('\n')) {
    if (!line.trim()) continue;
    try {
      const m = JSON.parse(line);
      if (m.id === 2 && m.result?.content?.[0]?.text) {
        const st = JSON.parse(m.result.content[0].text);
        if (st.ok && st.driverPid) {
          console.log('[PASS] WinCUA 驱动自检通过! driverPid=' + st.driverPid + ', apartment=' + st.apartment + ', requireAuthForWrite=' + st.safety.requireAuthForWrite);
          ok = true;
          p.stdin.end(); p.kill(); process.exit(0);
        }
      }
    } catch {}
  }
});
p.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method:'initialize',params:{protocolVersion:'2024-11-05',clientInfo:{name:'installer',version:'1.0'}}}) + '\n');
p.stdin.write(JSON.stringify({jsonrpc:'2.0',id:2,method:'tools/call',params:{name:'cua_status',arguments:{}}}) + '\n');
setTimeout(() => { if (!ok) { console.error('[FAIL] 自检超时'); p.kill(); process.exit(1); } }, 10000);
"@
& $nodeExe --input-type=module -e $smokeJs
if ($LASTEXITCODE -eq 0) {
    Write-Host "`n🎉 安装全部完成！" -ForegroundColor Green
    if ($choice -eq "1" -or $choice -eq "3") {
        Write-Host "  • Antigravity: 已全局常驻启用，新对话/下一轮即可直接生效。" -ForegroundColor White
    }
    if ($choice -eq "2" -or $choice -eq "3") {
        Write-Host "  • Codex / GPT: 重启 Codex 或新开对话后即可使用 win-cua。" -ForegroundColor White
    }
}
