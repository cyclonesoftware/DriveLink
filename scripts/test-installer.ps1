# Installs, upgrades and removes the built MSI and setup program for real. It changes the
# machine, so it runs only on a disposable one: a GitHub runner, or with -Disposable.
# Build Installer/DriveLink.Installer.wixproj and DriveLink.Bundle.wixproj first.
[CmdletBinding()]
param([switch] $Disposable)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Disposable -and $env:GITHUB_ACTIONS -ne 'true') {
    throw 'This test installs and removes DriveLink. Run it on a disposable machine with -Disposable.'
}

$built = Join-Path (Split-Path $PSScriptRoot -Parent) 'Installer/bin/Release'
$msi = (Resolve-Path (Join-Path $built 'en-US/DriveLink.Installer.msi')).Path
$setup = (Resolve-Path (Join-Path $built 'DriveLink.Bundle.exe')).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "drivelink-installer-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory $work
$upgradeCode = '{E9FE4A0A-218F-4325-8C02-EDA69491872A}'
$key = 'HKLM:\SOFTWARE\DriveLink'
$exe = Join-Path $env:ProgramFiles 'DriveLink\DriveLink.exe'

function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "FAIL: $Message" }
    Write-Host "PASS: $Message"
}
function Get-Installed { (New-Object -ComObject WindowsInstaller.Installer).RelatedProducts($upgradeCode) }
function Get-Setting([string] $Name) {
    if (Test-Path $key) { (Get-Item $key).GetValue($Name) }
}
function Invoke-Installer([string] $File, [string] $Arguments) {
    (Start-Process $File $Arguments -Wait -PassThru).ExitCode
}

if (@(Get-Installed).Count -gt 0) { throw 'DriveLink is already installed. Use a clean machine.' }

# An older release: the same package with an earlier version, its own product code, and the
# upgrade rules a build of that version has (replace up to 26.1.1, refuse if newer is found).
$old = Join-Path $work 'older.msi'
Copy-Item $msi $old
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($old, 1)
$oldCode = "{$([guid]::NewGuid().ToString().ToUpperInvariant())}"
foreach ($sql in @(
        "UPDATE ``Property`` SET ``Value`` = '26.1.1' WHERE ``Property`` = 'ProductVersion'"
        "UPDATE ``Property`` SET ``Value`` = '$oldCode' WHERE ``Property`` = 'ProductCode'"
        'DELETE FROM `Upgrade`'
        "INSERT INTO ``Upgrade`` (``UpgradeCode``, ``VersionMax``, ``Attributes``, ``ActionProperty``) VALUES ('$upgradeCode', '26.1.1', 513, 'WIX_UPGRADE_DETECTED')"
        "INSERT INTO ``Upgrade`` (``UpgradeCode``, ``VersionMin``, ``Attributes``, ``ActionProperty``) VALUES ('$upgradeCode', '26.1.1', 2, 'WIX_DOWNGRADE_DETECTED')"
    )) {
    $view = $database.OpenView($sql)
    $view.Execute()
    $view.Close()
    $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
}
$summary = $database.SummaryInformation(1)
$summary.Property(9) = "{$([guid]::NewGuid().ToString().ToUpperInvariant())}"
$summary.Persist()
$database.Commit()
# msiexec cannot open the package while this process still holds it.
foreach ($item in $summary, $database, $installer) { $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) }

Write-Host '== Install an older version with managed settings'
$code = Invoke-Installer msiexec "/i `"$old`" /qn /norestart /l*v `"$work\1.log`" CONFIGURL=https://old.example.com/a.json CONFIGSIGNINGKEYS=old-key"
Assert-That ($code -eq 0) "older version installs (exit $code)"
Assert-That (Test-Path $exe) 'the app is in the 64-bit Program Files folder'
Assert-That ((Get-Setting ConfigUrl) -ceq 'https://old.example.com/a.json') 'CONFIGURL is in the 64-bit registry, where the app reads it'
Assert-That ((Get-Setting ConfigSigningKeys) -ceq 'old-key') 'CONFIGSIGNINGKEYS is in the 64-bit registry'
Set-ItemProperty $key AppName 'Contoso Drive Mapper'

Write-Host '== Upgrade, passing only one of the two settings'
$code = Invoke-Installer msiexec "/i `"$msi`" /qn /norestart /l*v `"$work\2.log`" CONFIGURL=https://new.example.com/b.json"
Assert-That ($code -eq 0) "upgrade succeeds (exit $code)"
Assert-That (@(Get-Installed).Count -eq 1) 'only one version is installed after the upgrade'
Assert-That ((Get-Setting InstalledVersion) -cne '26.1.1') 'the new version replaced the old one'
Assert-That (Test-Path $exe) 'the app is still present after the upgrade'
Assert-That ((Get-Setting ConfigUrl) -ceq 'https://new.example.com/b.json') 'a setting passed to the upgrade wins'
Assert-That ((Get-Setting ConfigSigningKeys) -ceq 'old-key') 'a setting not passed again is kept'
Assert-That ((Get-Setting AppName) -ceq 'Contoso Drive Mapper') 'branding set by an administrator is kept'

Write-Host '== Refuse a downgrade'
$code = Invoke-Installer msiexec "/i `"$old`" /qn /norestart /l*v `"$work\3.log`""
Assert-That ($code -ne 0) "older version is refused (exit $code)"
Assert-That ([bool](Select-String -Path "$work\3.log" -SimpleMatch 'A newer version of DriveLink is already installed' -Quiet)) 'the refusal says a newer version is installed'
Assert-That (@(Get-Installed).Count -eq 1 -and (Test-Path $exe)) 'the newer version is still installed'

Write-Host '== Uninstall'
$code = Invoke-Installer msiexec "/x `"$msi`" /qn /norestart /l*v `"$work\4.log`""
Assert-That ($code -eq 0) "uninstall succeeds (exit $code)"
Assert-That (@(Get-Installed).Count -eq 0 -and -not (Test-Path $exe)) 'the product and app are gone'
Assert-That ($null -eq (Get-Setting ConfigUrl) -and $null -eq (Get-Setting InstalledVersion)) 'installer settings are gone'
Remove-Item $key -Recurse -ErrorAction SilentlyContinue

Write-Host '== Setup program'
$code = Invoke-Installer $setup "/install /quiet /norestart /log `"$work\5.log`""
Assert-That ($code -in 0, 3010) "setup installs (exit $code)"
Assert-That (@(Get-Installed).Count -eq 1 -and (Test-Path $exe)) 'setup installed DriveLink'
Assert-That (Test-Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp') 'setup installed WinFsp'
$code = Invoke-Installer $setup "/uninstall /quiet /norestart /log `"$work\6.log`""
Assert-That ($code -in 0, 3010) "setup uninstalls (exit $code)"
Assert-That (@(Get-Installed).Count -eq 0 -and -not (Test-Path $exe)) 'setup removed DriveLink'
Write-Host 'Installer test passed.'
