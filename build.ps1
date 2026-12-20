$ErrorActionPreference = "Stop"
$msbuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    throw "未找到 MSBuild 4.8: $msbuild"
}

Write-Host "正在编译 CleanGuard (清绒工具箱) x64 Release..." -ForegroundColor Cyan
& $msbuild "$PSScriptRoot\CleanGuard.csproj" /p:Configuration=Release /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

$outExe = Join-Path $PSScriptRoot "bin\Release\CleanGuard.exe"
$rootExe = Join-Path $PSScriptRoot "CleanGuard.exe"

# 若旧实例正在运行则先温和关闭再覆盖，或跳过覆盖提示
$running = Get-Process -Name "CleanGuard" -ErrorAction SilentlyContinue
if (-not $running) {
    Copy-Item -Path $outExe -Destination $rootExe -Force
    Write-Host "编译完成！单文件可执行程序已输出至: $rootExe" -ForegroundColor Green
} else {
    Write-Host "编译完成！输出位于: $outExe (当前 CleanGuard 正在后台运行，退出后即可替换根目录版本)" -ForegroundColor Yellow
}
