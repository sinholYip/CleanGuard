$ErrorActionPreference = "Stop"

$msbuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    throw "未找到 MSBuild 4.8: $msbuild"
}

Write-Host "[1/3] 编译主程序 CleanGuard.exe..." -ForegroundColor Cyan
& powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "build.ps1")
if ($LASTEXITCODE -ne 0) {
    throw "主程序编译失败"
}

$mainExe = Join-Path $PSScriptRoot "bin\Release\CleanGuard.exe"
$rulesJson = Join-Path $PSScriptRoot "community_rules.json"
$payloadDir = Join-Path $PSScriptRoot "Installer\Payload"
if (-not (Test-Path $payloadDir)) {
    New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null
}

function Compress-GzipFile([string]$srcPath, [string]$dstPath) {
    $inStream = [System.IO.File]::OpenRead($srcPath)
    try {
        $outStream = [System.IO.File]::Create($dstPath)
        try {
            $gz = New-Object System.IO.Compression.GZipStream($outStream, [System.IO.Compression.CompressionLevel]::Optimal)
            try {
                $inStream.CopyTo($gz)
            } finally {
                $gz.Dispose()
            }
        } finally {
            $outStream.Dispose()
        }
    } finally {
        $inStream.Dispose()
    }
}

Write-Host "[2/3] GZip 压缩内嵌安装包负载..." -ForegroundColor Cyan
$gzExe = Join-Path $payloadDir "CleanGuard.exe.gz"
$gzRules = Join-Path $payloadDir "community_rules.json.gz"
Compress-GzipFile $mainExe $gzExe
Compress-GzipFile $rulesJson $gzRules
Write-Host ("    CleanGuard.exe: {0:N1} KB -> {1:N1} KB (GZip)" -f ((Get-Item $mainExe).Length / 1KB), ((Get-Item $gzExe).Length / 1KB)) -ForegroundColor Gray

Write-Host "[3/3] 编译单文件安装程序 DAFT_CLEAN_Setup.exe..." -ForegroundColor Cyan
$setupProj = Join-Path $PSScriptRoot "Installer\CleanGuardSetup.csproj"
& $msbuild $setupProj /p:Configuration=Release /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "安装包编译失败，退出码: $LASTEXITCODE"
}

$distDir = Join-Path $PSScriptRoot "dist"
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

$builtSetup = Join-Path $PSScriptRoot "Installer\bin\Release\DAFT_CLEAN_Setup.exe"
$finalSetup = Join-Path $distDir "DAFT_CLEAN_Setup.exe"
Copy-Item -Path $builtSetup -Destination $finalSetup -Force

$fi = Get-Item $finalSetup
$hash = (Get-FileHash -Path $finalSetup -Algorithm SHA256).Hash
Write-Host ""
Write-Host "打包完成！单文件安装程序已生成：" -ForegroundColor Green
Write-Host ("  路径  : {0}" -f $fi.FullName) -ForegroundColor White
Write-Host ("  大小  : {0:N1} KB" -f ($fi.Length / 1KB)) -ForegroundColor White
Write-Host ("  SHA256: {0}" -f $hash) -ForegroundColor DarkGray
