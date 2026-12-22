# Copies the built installers and deployment files into a new folder with SHA-256 sums.
# Build Installer/DriveLink.Installer.wixproj and DriveLink.Bundle.wixproj first.
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $OutDir)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
if (Test-Path -LiteralPath $OutDir) { throw "Output folder already exists: $OutDir" }
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'DriveLink.csproj') -Raw)).
    SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$built = Join-Path $root 'Installer/bin/Release'

# A cabinet beside the MSI would make the published MSI impossible to install.
if (Get-ChildItem -LiteralPath $built -Filter '*.cab' -Recurse -File) {
    throw 'The MSI has an external cabinet; it must be embedded. Clean Installer/bin and rebuild.'
}

# WixUI shows placeholder text as the licence unless the MSI supplies its own.
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase((Join-Path $built 'en-US/DriveLink.Installer.msi'), 0)
$platform = $database.SummaryInformation(0).Property(7)
$view = $database.OpenView('SELECT `Text` FROM `Control` WHERE `Type` = ''ScrollableText''')
$licenceTexts = @()
try {
    $view.Execute()
    while ($record = $view.Fetch()) { $licenceTexts += $record.StringData(1) }
    $view.Close()
}
finally {
    foreach ($item in $view, $database, $installer) { $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) }
}
if ($licenceTexts.Count -eq 0 -or @($licenceTexts | Where-Object { $_ -notmatch 'GNU AFFERO GENERAL PUBLIC LICENSE' }).Count -gt 0) {
    throw 'The MSI licence page does not show the AGPL text. Check WixUILicenseRtf in Installer/Package.wxs.'
}
# The app reads the 64-bit registry, which a 32-bit MSI does not write to.
if ($platform -notlike 'x64;*') { throw "The MSI must be 64-bit, but its platform is '$platform'." }

$null = New-Item -ItemType Directory -Path $OutDir
Copy-Item -LiteralPath (Join-Path $built 'DriveLink.Bundle.exe') "$OutDir/DriveLink-$version-setup.exe"
Copy-Item -LiteralPath (Join-Path $built 'en-US/DriveLink.Installer.msi') "$OutDir/DriveLink-$version.msi"
Copy-Item -LiteralPath (Join-Path $root 'LICENSE'), (Join-Path $root 'THIRD-PARTY-NOTICES.md') $OutDir
Compress-Archive -DestinationPath "$OutDir/DriveLink-$version-deployment.zip" -Path @(
    (Join-Path $built 'deploy/DriveLink.admx'), (Join-Path $built 'deploy/en-US'),
    (Join-Path $root 'deploy/README.md'), (Join-Path $root 'deploy/system.template.json'),
    (Join-Path $root 'scripts/sign-config.ps1'))

$sums = Get-ChildItem -LiteralPath $OutDir -File | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
# LF endings, so sha256sum --check works on Linux.
[IO.File]::WriteAllText((Join-Path $OutDir 'SHA256SUMS.txt'), ($sums -join "`n") + "`n")
$sums | Out-Host
