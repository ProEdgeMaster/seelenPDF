#Requires -Version 7.0
#Requires -RunAsAdministrator
# Test install: trusts the dev certificate (TrustedPeople only), installs the MSIX, checks the virtual printer.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$cer  = Join-Path $here 'SeelenDev.cer'
$msix = Join-Path $here 'Seelen.PrintSupport.msix'

Write-Host "1/3 Trusting $cer in LocalMachine\TrustedPeople"
$imported = Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Write-Host "    thumbprint: $($imported.Thumbprint)"

Write-Host "2/3 Installing $msix"
Add-AppxPackage -Path $msix -ForceUpdateFromAnyVersion

Write-Host '3/3 Checking the virtual printer'
$pkg = Get-AppxPackage -Name 'Seelen.PrintSupport'
Write-Host "    package: $($pkg.PackageFullName)"
$printer = Get-Printer -Name 'Seelen Print' -ErrorAction SilentlyContinue
if ($printer) {
    $printer | Format-List Name, DriverName, PortName, Type
} else {
    Write-Warning "Printer 'Seelen Print' not found. Recent deployment events:"
    Get-WinEvent -LogName 'Microsoft-Windows-AppXDeploymentServer/Operational' -MaxEvents 30 |
        Where-Object { $_.Message -match 'Seelen' -or $_.LevelDisplayName -in 'Error','Warning' } |
        Select-Object -First 8 TimeCreated, Id, Message | Format-List
}
