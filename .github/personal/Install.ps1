# Trusts the bundled signing certificate, then installs or updates Wino Mail. Run from the extracted folder.
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    return
}

Set-Location $PSScriptRoot
$certificate = Get-ChildItem -Filter *.cer | Select-Object -First 1
$package = Get-ChildItem -Filter *.msix | Select-Object -First 1
$thumbprint = (Get-PfxCertificate -FilePath $certificate.FullName).Thumbprint
if (-not (Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -eq $thumbprint)) {
    Import-Certificate -FilePath $certificate.FullName -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
}
Add-AppxPackage -Path $package.FullName -ForceUpdateFromAnyVersion
Write-Host 'Wino Mail installed.' -ForegroundColor Green
Read-Host 'Press Enter to close'
