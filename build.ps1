$ErrorActionPreference = "Stop"
$projDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$msbuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"

if (-not (Test-Path $msbuild)) {
    throw "未找到 MSBuild: $msbuild"
}

Write-Host "正在编译 韵律笛手 (AutoInstrumentPlayer)..." -ForegroundColor Cyan
& $msbuild "$projDir\AutoInstrumentPlayer.csproj" /p:Configuration=Release /p:Platform=x64 /verbosity:minimal

if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

$exe = Join-Path $projDir "bin\Release\AutoInstrumentPlayer.exe"
Write-Host "编译成功！可执行文件: $exe" -ForegroundColor Green
