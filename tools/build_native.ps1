# 编译 HensieyeNative.dll（C++）。优先 MSVC，其次 WinLibs g++。
# 官方命令行构建：https://learn.microsoft.com/cpp/build/building-on-the-command-line
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "native-bin"
$srcDir = Join-Path $root "native\HensieyeNative"
$src = Join-Path $srcDir "HensieyeNative.cpp"
if (-not (Test-Path $src)) {
    Write-Host "[HensieyeNative] 找不到源文件: $src" -ForegroundColor Yellow
    exit 0
}
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$dll = Join-Path $outDir "HensieyeNative.dll"

function Try-VcVarsCl {
    $install = $null
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
    }
    if (-not $install) {
        $candidates = @(
            "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools",
            "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community",
            "${env:ProgramFiles}\Microsoft Visual Studio\2022\BuildTools"
        )
        foreach ($c in $candidates) {
            if (Test-Path (Join-Path $c "VC\Auxiliary\Build\vcvars64.bat")) { $install = $c; break }
        }
    }
    if (-not $install) { return $false }
    $vcvars = Join-Path $install "VC\Auxiliary\Build\vcvars64.bat"
    if (-not (Test-Path $vcvars)) { return $false }
    $buildCmd = Join-Path $srcDir "build.cmd"
    $cmd = "`"$vcvars`" && `"$buildCmd`""
    cmd /c $cmd
    if ($LASTEXITCODE -eq 0 -and (Test-Path $dll)) {
        Write-Host "[HensieyeNative] MSVC -> $dll"
        return $true
    }
    return $false
}

function Try-Gpp {
    $names = @("g++", "x86_64-w64-mingw32-g++")
    foreach ($name in $names) {
        $gpp = Get-Command $name -ErrorAction SilentlyContinue
        if (-not $gpp) { continue }
        & $gpp.Source @('-shared', '-O2', '-o', $dll, $src, '-static-libgcc', '-static-libstdc++')
        if ($LASTEXITCODE -eq 0 -and (Test-Path $dll)) {
            Write-Host "[HensieyeNative] $name -> $dll"
            return $true
        }
    }
    $winLibs = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Filter "g++.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($winLibs) {
        & $winLibs.FullName @('-shared', '-O2', '-o', $dll, $src, '-static-libgcc', '-static-libstdc++')
        if (Test-Path $dll) {
            Write-Host "[HensieyeNative] WinGet WinLibs -> $dll"
            return $true
        }
    }
    $localGpp = Join-Path (Split-Path -Parent $PSScriptRoot) "tools\winlibs"
    $found = Get-ChildItem -Path $localGpp -Filter "g++.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) {
        & $found.FullName @('-shared', '-O2', '-o', $dll, $src, '-static-libgcc', '-static-libstdc++')
        if (Test-Path $dll) {
            Write-Host "[HensieyeNative] tools\winlibs -> $dll"
            return $true
        }
    }
    return $false
}

if (Try-VcVarsCl) { exit 0 }
if (Try-Gpp) { exit 0 }

Write-Host "[HensieyeNative] 跳过：未检测到 MSVC 或 MinGW g++（可选安装「使用 C++ 的桌面开发」或 WinLibs LLVM）。" -ForegroundColor Yellow
exit 0