# 静默安装 Visual Studio Build Tools（仅 C++ 工具链），供 HensieyeNative.dll 编译。
# 官方：https://learn.microsoft.com/visualstudio/install/use-command-line-parameters-to-install-visual-studio
$ErrorActionPreference = "Stop"
$installer = Join-Path $env:TEMP "vs_buildtools.exe"
if (-not (Test-Path $installer)) {
    Write-Host "下载 vs_buildtools.exe ..."
    Invoke-WebRequest -Uri "https://aka.ms/vs/17/release/vs_buildtools.exe" -OutFile $installer -UseBasicParsing
}
Write-Host "安装 C++ 构建工具（可能需数分钟）..."
$p = Start-Process -FilePath $installer -ArgumentList @(
    "--quiet", "--wait", "--norestart", "--nocache",
    "--add", "Microsoft.VisualStudio.Workload.VCTools",
    "--includeRecommended"
) -Wait -PassThru
if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) {
    Write-Host "安装退出码 $($p.ExitCode)" -ForegroundColor Yellow
}
exit 0