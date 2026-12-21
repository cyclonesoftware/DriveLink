# Portable partial application check. Required gaps deliberately keep it nonzero.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$failures = [System.Collections.Generic.List[string]]::new()

function Invoke-Stage {
    param([string] $Name, [scriptblock] $Action)
    Write-Host "`nCHECK: $Name"
    try {
        & $Action
        Write-Host "PASS: $Name"
    }
    catch {
        $failures.Add($Name)
        Write-Host "FAIL: $Name - $($_.Exception.Message)"
    }
}

$previousCliHome = $env:DOTNET_CLI_HOME
Push-Location $root
try {
    # Keep CLI scratch in this checkout.
    $env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
    Write-Host 'DriveLink partial application check; missing required stages exit nonzero.'
    Invoke-Stage 'SSH.NET dependency audit (narrow, current advisory evidence)' {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-sshnet-security.ps1') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "SSH.NET audit failed with exit code $LASTEXITCODE" }
    }
    Invoke-Stage 'Application build (not runtime verification)' {
        Write-Host '> dotnet build DriveLink.csproj -c Release'
        & dotnet build DriveLink.csproj -c Release | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "Native command failed with exit code $LASTEXITCODE`: dotnet"
        }
    }
    Invoke-Stage 'Application isolated tests' {
        . (Join-Path $PSScriptRoot 'check-results.ps1')
        Invoke-ApplicationTests -Root $root
    }
    Invoke-Stage 'C# whitespace and limited style lint (read-only)' {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-csharp-style.ps1') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "C# style check failed with exit code $LASTEXITCODE" }
    }
    foreach ($fixture in @(
            @{ Name = 'Application test runner acceptance fixtures (not application coverage)'; File = 'test-application-test-runner.ps1' },
            @{ Name = 'C# style acceptance fixtures (not application coverage)'; File = 'test-csharp-style.ps1' },
            @{ Name = 'SSH.NET security acceptance fixtures (not live transport coverage)'; File = 'test-sshnet-security.ps1' },
            @{ Name = '.NET 10 migration acceptance fixtures (static metadata)'; File = 'test-net10-migration.ps1' },
            @{ Name = 'Managed configuration signing script fixtures (disposable keys)'; File = 'test-sign-config.ps1' })) {
        Invoke-Stage $fixture.Name {
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot $fixture.File) | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "$($fixture.File) failed with exit code $LASTEXITCODE" }
        }
    }
    Invoke-Stage 'Packaging and deployment XML and JSON syntax (not schemas or policy semantics)' {
        $xmlFiles = @('Installer/DriveLink.Installer.wixproj', 'Installer/DriveLink.Bundle.wixproj',
            'Installer/Package.wxs', 'Installer/Bundle.wxs', 'Installer/Branding.wxl',
            'deploy/ADMX/DriveLink.admx', 'deploy/ADMX/en-US/DriveLink.adml',
            'tests/DriveLink.Conformance/DriveLink.Conformance.csproj')
        foreach ($file in $xmlFiles) {
            $null = [xml](Get-Content -LiteralPath $file -Raw)
        }
        $null = Get-Content -LiteralPath 'deploy/system.template.json' -Raw | ConvertFrom-Json
        Write-Host "Parsed $($xmlFiles.Count) XML files and 1 JSON file."
    }
    Invoke-Stage 'Conformance harness build (not test execution)' {
        Write-Host '> dotnet build tests/DriveLink.Conformance/DriveLink.Conformance.csproj -c Release'
        & dotnet build tests/DriveLink.Conformance/DriveLink.Conformance.csproj -c Release | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Conformance harness build failed with exit code $LASTEXITCODE" }
    }
    $gaps = @(
        'MSI/bundle builds and disposable install/upgrade/uninstall verification are not run by this check',
        'XAML/PowerShell format and lint, C# naming and broader style/analyzer enforcement are unavailable',
        'Architecture contracts and enforcement are unavailable',
        'Maintainability complexity, size and duplication enforcement is unavailable',
        'Secret/static/dependency security coverage beyond the narrow SSH.NET audit remains unavailable',
        'Locked dependency restores and full supported toolchain coverage are unavailable (C# SDK pin only)',
        'Runtime integration verification requires Windows, WinFsp and explicitly disposable SFTP; no live calls made',
        'Documentation checks, independent committed-state CI and required human review enforcement are unavailable'
    )
    foreach ($gap in $gaps) {
        $failures.Add($gap)
        Write-Host "GAP (blocking): $gap"
    }
    Write-Host "`nResult: $($failures.Count) failed or unavailable stages. Full application verification incomplete."
}
finally {
    $env:DOTNET_CLI_HOME = $previousCliHome
    Pop-Location
}
if ($failures.Count -gt 0) { exit 1 }
exit 0
