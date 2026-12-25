# 将 TEMP 中的 WinLibs zip 解压到 tools\winlibs，供 build_native.ps1 使用。
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$zip = "$env:TEMP\hensieye-winlibs.zip"
$dest = Join-Path $root "tools\winlibs"
$gpp = Join-Path $dest "mingw64\bin\g++.exe"
if (Test-Path $gpp) { exit 0 }
if (-not (Test-Path $zip)) { exit 1 }
$len = (Get-Item $zip).Length
if ($len -lt 200MB) {
    Write-Host "WinLibs zip 未完成 ($([math]::Round($len/1MB)) MB)，稍后再解压。"
    exit 2
}
Write-Host "解压 WinLibs -> $dest ..."
if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Expand-Archive -Path $zip -DestinationPath $dest -Force
# zip 根目录可能是 mingw64 或带一层文件夹
$found = Get-ChildItem -Path $dest -Filter "g++.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $found) {
    Write-Host "解压后未找到 g++.exe"
    exit 3
}
Write-Host "OK: $($found.FullName)"
exit 0