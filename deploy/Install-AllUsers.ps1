#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Provisions the signed Seelen.PrintSupport MSIX for all users on the machine.
.EXAMPLE
  .\Install-AllUsers.ps1
.EXAMPLE
  .\Install-AllUsers.ps1 -MsixPath ..\dist\Seelen.PrintSupport.msix -TrustSignerCertificate
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$MsixPath = (Join-Path (Split-Path -Parent $PSScriptRoot) "dist\Seelen.PrintSupport.msix"),
    [switch]$TrustSignerCertificate
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $MsixPath -PathType Leaf)) {
    throw "MSIX not found: $MsixPath"
}

if ($TrustSignerCertificate) {
    $sig = Get-AuthenticodeSignature -FilePath $MsixPath
    if ($null -eq $sig.SignerCertificate) {
        throw "MSIX is not signed: $MsixPath"
    }
    $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
    $chain.Build($sig.SignerCertificate) | Out-Null
    foreach ($element in $chain.ChainElements) {
        $cert = $element.Certificate
        $isSelfSigned = ($cert.Subject -eq $cert.Issuer)
        $storeName = if ($isSelfSigned) { "Root" } else { "TrustedPeople" }
        $storePath = "Cert:\LocalMachine\$storeName"
        if (-not (Test-Path (Join-Path $storePath $cert.Thumbprint))) {
            $tmpCer = Join-Path $env:TEMP "seelen-$($cert.Thumbprint).cer"
            [IO.File]::WriteAllBytes($tmpCer, $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
            Import-Certificate -FilePath $tmpCer -CertStoreLocation $storePath | Out-Null
            Remove-Item $tmpCer -Force -ErrorAction SilentlyContinue
            Write-Host "Imported $($cert.Subject) into $storePath"
        }
    }
}

# Remove older packages with a different Publisher (e.g. CN=Seelen Dev) before provisioning.
$existingProvisioned = Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq "Seelen.PrintSupport" }
foreach ($prov in $existingProvisioned) {
    Write-Host "Removing previous provisioned package: $($prov.PackageName)"
    Remove-AppxProvisionedPackage -Online -PackageName $prov.PackageName | Out-Null
}

$existingUserPkgs = Get-AppxPackage -AllUsers -Name "Seelen.PrintSupport" -ErrorAction SilentlyContinue
foreach ($pkg in $existingUserPkgs) {
    Write-Host "Removing previous user package: $($pkg.PackageFullName)"
    Remove-AppxPackage -Package $pkg.PackageFullName -AllUsers -ErrorAction SilentlyContinue
}

Write-Host "Provisioning $MsixPath for all users..."
Add-AppxProvisionedPackage -Online -PackagePath $MsixPath -SkipLicense | Out-Null

Write-Host "Installing for current user session..."
Add-AppxPackage -Path $MsixPath -ForceApplicationShutdown

$installed = Get-AppxPackage -Name "Seelen.PrintSupport" | Sort-Object Version -Descending | Select-Object -First 1
Write-Host "Done: $($installed.PackageFullName) (v$($installed.Version))"
