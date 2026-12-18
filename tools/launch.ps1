#Requires -Version 7.4
# APAP NEXT 的构建与启动入口，由仓库根目录的 start.bat 和 build.bat 调用。
#   默认        启动 artifacts 下最新的一次构建，没有构建时先构建
#   -Build      强制重新构建后再启动
#   -BuildOnly  只构建（前端与后端全量，见 build.ps1）不启动，结束时等待回车
[CmdletBinding()]
param([switch]$Build, [switch]$BuildOnly)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$oldPath = $env:PATH

function Find-Latest {
    # 构建目录名是时间戳，按名称倒序即从新到旧。
    foreach ($build in (Get-ChildItem -LiteralPath (Join-Path $root 'artifacts') -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending)) {
        $candidate = Join-Path $build.FullName 'APAP-NEXT/APAP-NEXT.exe'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
}

try {
    $exe = Find-Latest
    if ($BuildOnly -or $Build -or !$exe) {
        if ($exe) { Write-Host '开始重新构建。' } else { Write-Host '没有找到已构建的程序，先进行构建。' }
        # 优先使用仓库内锁定的 Node 版本，不改动全局 Node。
        $node = Join-Path $root '.work/node/node-v24.18.1-win-x64'
        if (Test-Path -LiteralPath "$node/node.exe") { $env:PATH = "$node;$env:PATH" }
        Push-Location -LiteralPath $root
        try { & (Join-Path $PSScriptRoot 'build.ps1') }
        finally {
            Pop-Location
            $env:PATH = $oldPath
        }
        $exe = Find-Latest
        if (!$exe) { throw '构建结束，但没有找到 APAP-NEXT.exe' }
    }
    if ($BuildOnly) {
        Write-Host "构建完成：$exe"
        # 双击运行时窗口不会自动关闭，方便看完构建结果。
        if (![Console]::IsInputRedirected) { [void](Read-Host '按回车键关闭') }
        exit 0
    }
    Write-Host "启动 $exe"
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe)
    exit 0
}
catch {
    Write-Host "启动失败：$($_.Exception.Message)" -ForegroundColor Red
    if (![Console]::IsInputRedirected) { [void](Read-Host '按回车键关闭') }
    exit 1
}
