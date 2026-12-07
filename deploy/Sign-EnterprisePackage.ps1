param(
    [Parameter(Mandatory = $false)]
    [string]$CertThumbprint = "C5E039E46764AFFED94A4E8293D3A5E1A29724AF",
    [Parameter(Mandatory = $false)]
    [string]$PfxPath = "",
    [Parameter(Mandatory = $false)]
    [string]$PfxPassword = "",
    [Parameter(Mandatory = $false)]
    [string]$Configuration = "Release",
    [Parameter(Mandatory = $false)]
    [string]$Platform = "x64",
    [Parameter(Mandatory = $false)]
    [string]$TimestampUrl = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$appDir = Join-Path $repoRoot "src\Seelen.PrintSupport.App"
$outDir = Join-Path $appDir "bin\$Platform\$Configuration\net10.0-windows10.0.26100.0\win-$Platform"
$distMsix = Join-Path $repoRoot "dist\Seelen.PrintSupport.msix"
$sdkBin = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64"
$signtool = Join-Path $sdkBin "signtool.exe"
$makeappx = Join-Path $sdkBin "makeappx.exe"

Write-Host "1. Building $Configuration|$Platform..."
dotnet build $appDir -c $Configuration -p:Platform=$Platform
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

$signTargets = @(
    (Join-Path $outDir "Seelen.PrintSupport.App.exe"),
    (Join-Path $outDir "Seelen.PrintSupport.App.dll"),
    (Join-Path $outDir "Seelen.PrintSupport.Core.dll"),
    (Join-Path $outDir "Seelen.PrintSupport.BackgroundTasks.dll"),
    (Join-Path $outDir "gs\bin\gswin64c.exe"),
    (Join-Path $outDir "gs\bin\gsdll64.dll"),
    (Join-Path $outDir "gs\bin\gxpswin64.exe"),
    (Join-Path $outDir "gs\bin\gxpsdll64.dll")
) | Where-Object { Test-Path $_ }

function Get-SignArgs([string]$TargetFile) {
    $args = @("sign", "/fd", "SHA256")
    if ($PfxPath) {
        $args += @("/f", $PfxPath)
        if ($PfxPassword) { $args += @("/p", $PfxPassword) }
    } else {
        $args += @("/sha1", $CertThumbprint)
    }
    if ($TimestampUrl) { $args += @("/tr", $TimestampUrl, "/td", "SHA256") }
    $args += $TargetFile
    return $args
}

Write-Host "2. Authenticode-signing $($signTargets.Count) binaries for App Control for Business (WDAC)..."
foreach ($file in $signTargets) {
    $args = Get-SignArgs $file
    & $signtool @args | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file" }
}

Write-Host "3. Packing MSIX..."
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $distMsix) | Out-Null
& $makeappx pack /d $outDir /p $distMsix /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx failed" }

Write-Host "4. Signing MSIX..."
$msixArgs = Get-SignArgs $distMsix
& $signtool @msixArgs | Out-Null
if ($LASTEXITCODE -ne 0) { throw "signtool failed for $distMsix" }

Write-Host "Enterprise signed package ready: $distMsix"
