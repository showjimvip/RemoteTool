﻿﻿# ============================================================
#  build.ps1 —— RemoteTool .NET 8 单文件自包含编译
#  用法: powershell -ExecutionPolicy Bypass -File build.ps1
#  输出: publish/ 目录下 Client + RelayServer 的 x64/x86 单文件 exe
#  要求: .NET 8 SDK (dotnet --version 可用)
# ============================================================

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

# 确保 dotnet 在 PATH 里
$env:PATH = [System.Environment]::GetEnvironmentVariable("PATH", "Machine") + ";" + [System.Environment]::GetEnvironmentVariable("PATH", "User")

# 检查 dotnet 是否可用
try {
    $dotnetVer = & dotnet --version 2>&1
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "  RemoteTool Build Script" -ForegroundColor Cyan
    Write-Host "  .NET SDK: $dotnetVer" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Cyan
} catch {
    Write-Host "[错误] 找不到 dotnet SDK，请先安装 .NET 8 SDK" -ForegroundColor Red
    Write-Host "winget install Microsoft.DotNet.SDK.8" -ForegroundColor Yellow
    exit 1
}

Write-Host ""

# 发布配置：单文件自包含 + 压缩
$publishArgs = @(
    "-c", "Release",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true"
)

$outDir = Join-Path $root "publish"
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null

$targets = @(
    @{ Name = "Client";  Csproj = "RemoteTool.Client\RemoteTool.Client.csproj";  RID = "win-x64"; OutName = "Client.exe" },
    @{ Name = "Client32"; Csproj = "RemoteTool.Client\RemoteTool.Client.csproj";  RID = "win-x86"; OutName = "Client.exe" },
    @{ Name = "RelayServer";  Csproj = "RemoteTool.Relay\RemoteTool.Relay.csproj";  RID = "win-x64"; OutName = "RelayServer.exe" },
    @{ Name = "RelayServer32"; Csproj = "RemoteTool.Relay\RemoteTool.Relay.csproj";  RID = "win-x86"; OutName = "RelayServer.exe" }
)

$results = @()
foreach ($t in $targets) {
    $tag = if ($t.RID -eq "win-x64") { "x64" } else { "x86" }
    Write-Host "[发布] $($t.Name) ($tag)..." -ForegroundColor Yellow
    $args = @("publish", $t.Csproj, "-r", $t.RID) + $publishArgs + @("-o", "$outDir\$($t.Name)")
    & dotnet @args
    
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[失败] $($t.Name)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
    
    # 复制到输出根目录，用正确的名字
    $srcExe = Join-Path $outDir "$($t.Name)\$($t.OutName)"
    if (Test-Path $srcExe) {
        $finalName = "$($t.Name).exe"
        $finalPath = Join-Path $outDir $finalName
        Copy-Item $srcExe -Destination $finalPath -Force
        $sz = [math]::Round((Get-Item $finalPath).Length / 1MB, 1)
        Write-Host "  OK -> $finalName ($sz MB)" -ForegroundColor Green
        $results += @{ Name = $finalName; Size = $sz; Dir = "$tag" }
    }
}

# 清理子目录
Get-ChildItem $outDir -Directory | Remove-Item -Recurse -Force

# === 总结 ===
Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "  构建完成！" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
$results | ForEach-Object {
    $fv = try { [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $outDir $_.Name)).FileVersion } catch { "?" }
    Write-Host "  $($_.Name.PadRight(22)) $($_.Size) MB  $($_.Dir.PadRight(6)) v$fv"
}
Write-Host ""
Write-Host "输出目录: $outDir" -ForegroundColor Cyan
Write-Host "这些 exe 是单文件自包含的，双击即可运行，不需要安装 .NET runtime！" -ForegroundColor Cyan
Write-Host ""
