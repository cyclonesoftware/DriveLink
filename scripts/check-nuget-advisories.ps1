# Restores each project and fails on high or critical NuGet advisories, direct or
# transitive, and when advisory data cannot be fetched.
[CmdletBinding()]
param([string] $Root = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projects = @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj',
    'tests/DriveLink.Conformance/DriveLink.Conformance.csproj',
    'tests/DriveLink.ThroughputProbe/DriveLink.ThroughputProbe.csproj',
    'Installer/DriveLink.Installer.wixproj', 'Installer/DriveLink.Bundle.wixproj')
$failed = @()
foreach ($project in $projects) {
    # NU1900: advisory data unavailable; NU1903: high; NU1904: critical.
    & dotnet restore (Join-Path $Root $project) --force -p:NuGetAudit=true -p:NuGetAuditMode=all `
        -p:NuGetAuditLevel=high '-warnaserror:NU1900;NU1903;NU1904' | Out-Host
    if ($LASTEXITCODE -ne 0) { $failed += $project }
}
if ($failed.Count -gt 0) { throw "NuGet advisory check failed: $($failed -join ', ')." }
Write-Host "PASS: no high or critical NuGet advisories in $($projects.Count) projects."
