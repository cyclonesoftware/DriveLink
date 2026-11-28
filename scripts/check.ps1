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
    # Keep CLI scratch in this checkout, including when invoked by a parent.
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
    $gaps = @(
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
