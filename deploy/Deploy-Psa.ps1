#Requires -Version 7.0
#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Signs and sideloads the PSA MSIX (which installs the virtual printer from its manifest) and, optionally,
  builds the signed extension INF package that associates a physical IPP printer with the PSA.
.EXAMPLE
  .\Deploy-Psa.ps1 -MsixPath .\Seelen.PrintSupport_1.0.0.0_x64.msix -CertThumbprint ABC...
.EXAMPLE
  .\Deploy-Psa.ps1 -MsixPath .\app.msix -CertThumbprint ABC... -IppHardwareId 'IPP\CONTOSO_PRINTER_X'
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][ValidateScript({ Test-Path $_ -PathType Leaf })][string]$MsixPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertThumbprint,
    [string]$IppHardwareId,
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [string]$AppId = 'App',
    [string]$VirtualPrinterName = 'Seelen Print',
    [string]$StagingDir = (Join-Path $env:TEMP 'SeelenPsaStage'),
    [switch]$TrustSigningCertificate
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Find-KitTool([string]$Name) {
    $hit = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\$Name" -ErrorAction SilentlyContinue |
           Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $hit) { throw "$Name not found. Install the Windows SDK/WDK (26100+)." }
    $hit.FullName
}
function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    Write-Verbose "$Exe $($Arguments -join ' ')"
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($Exe)) failed with exit code $LASTEXITCODE" }
}

$signtool = Find-KitTool 'signtool.exe'

# 1. Sign the MSIX (the certificate subject must match Identity/@Publisher)
if ($PSCmdlet.ShouldProcess($MsixPath, 'Sign MSIX')) {
    Invoke-Native $signtool @('sign','/fd','SHA256','/sha1',$CertThumbprint,'/tr',$TimestampUrl,'/td','SHA256',$MsixPath)
}

# 2. Optionally trust the certificate (development only; production uses a CA-issued certificate)
if ($TrustSigningCertificate) {
    $cert = Get-Item "Cert:\CurrentUser\My\$CertThumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) { $cert = Get-Item "Cert:\LocalMachine\My\$CertThumbprint" }
    $cer = Join-Path $env:TEMP "seelen-psa-$CertThumbprint.cer"
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null
    Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
}

# 3. Sideload. Windows installs the virtual printer queue from the manifest during this step.
if ($PSCmdlet.ShouldProcess($MsixPath, 'Add-AppxPackage')) {
    Add-AppxPackage -Path $MsixPath -ForceUpdateFromAnyVersion
}
$pkg = Get-AppxPackage -Name 'Seelen.PrintSupport' | Sort-Object Version -Descending | Select-Object -First 1
if (-not $pkg) { throw 'Package Seelen.PrintSupport is not installed after sideload.' }
$pfn   = $pkg.PackageFamilyName
$aumid = "$pfn!$AppId"
Write-Host "PFN   : $pfn`nAUMID : $aumid"

# 4. Physical IPP printers: signed extension INF (optional)
if ($IppHardwareId) {
    $inf2cat = Find-KitTool 'Inf2Cat.exe'
    if (Test-Path $StagingDir) { Remove-Item $StagingDir -Recurse -Force }
    New-Item -ItemType Directory -Path $StagingDir | Out-Null
    $infText = (Get-Content (Join-Path $PSScriptRoot 'psa.inf') -Raw).
        Replace('@@PFN@@', $pfn).Replace('@@AUMID@@', $aumid).Replace('@@IPP_HWID@@', $IppHardwareId)
    Set-Content -Path (Join-Path $StagingDir 'psa.inf') -Value $infText -Encoding Unicode

    Invoke-Native $inf2cat @("/driver:$StagingDir", '/os:10_x64,Server10_x64', '/uselocaltime')
    $cat = Join-Path $StagingDir 'psa.cat'
    if (-not (Test-Path $cat)) { throw 'Inf2Cat did not produce psa.cat' }
    Invoke-Native $signtool @('sign','/fd','SHA256','/sha1',$CertThumbprint,'/tr',$TimestampUrl,'/td','SHA256',$cat)

    if ($PSCmdlet.ShouldProcess((Join-Path $StagingDir 'psa.inf'), 'pnputil /add-driver /install')) {
        Invoke-Native 'pnputil.exe' @('/add-driver', (Join-Path $StagingDir 'psa.inf'), '/install')
    }
}

# 5. Verify the virtual printer the manifest should have created (no Add-Printer: Windows owns the queue)
if ($PSCmdlet.ShouldProcess($VirtualPrinterName, 'Verify virtual printer')) {
    $printer = Get-Printer -Name $VirtualPrinterName -ErrorAction SilentlyContinue
    if ($printer) {
        Write-Host "Virtual printer '$VirtualPrinterName' present. Driver: $($printer.DriverName); port: $($printer.PortName)"
    } else {
        Write-Warning "Virtual printer '$VirtualPrinterName' not found. Check the manifest PrintSupportVirtualPrinter entry and the Windows event log (Microsoft-Windows-AppXDeploymentServer)."
    }
}
Write-Host 'Done. Trace with: wpr -start <profile>  (provider "Seelen-PrintSupport-PSA")'
