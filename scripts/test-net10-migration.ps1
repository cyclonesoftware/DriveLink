# Independent compatibility acceptance for docs/plans/net10-migration.md.
# Static project metadata plus disposable fake-dotnet style contract checks only.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$app = $root
$scratch = Join-Path $app ('.dotnet-home/net10 acceptance ' + [guid]::NewGuid().ToString('N'))
$fixture = Join-Path $scratch 'standalone app'
$null = New-Item -ItemType Directory -Path (Join-Path $fixture 'scripts') -Force
$results = [Collections.Generic.List[object]]::new()

function Assert-True([bool] $Condition, [string] $Reason) {
    if (-not $Condition) { throw $Reason }
}
function Case([string] $Name, [scriptblock] $Action) {
    try {
        & $Action
        $results.Add([pscustomobject]@{ Name = $Name; Passed = $true; Detail = '' })
        Write-Host "PASS: $Name"
    } catch {
        $results.Add([pscustomobject]@{ Name = $Name; Passed = $false; Detail = $_.Exception.Message })
        Write-Host "FAIL: $Name - $($_.Exception.Message)"
    }
}
function Write-File([string] $Path, [string] $Value) {
    $null = New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force
    [IO.File]::WriteAllText($Path, $Value)
}
function Project([string] $RelativePath) {
    [xml] (Get-Content -LiteralPath (Join-Path $root $RelativePath) -Raw)
}

$projects = @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj', 'tests/DriveLink.Conformance/DriveLink.Conformance.csproj')
foreach ($path in $projects) {
    Case "Supported target and win-x64 retained: $path" {
        $xml = Project $path
        Assert-True ($xml.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText -ceq 'net10.0-windows') 'Expected net10.0-windows target.'
        Assert-True ($xml.SelectSingleNode('/Project/PropertyGroup/RuntimeIdentifier').InnerText -ceq 'win-x64') 'Existing win-x64 runtime identifier changed.'
    }
}
Case 'Application exact SDK pin is the reviewed stable version' {
    $sdk = (Get-Content -LiteralPath (Join-Path $app 'global.json') -Raw | ConvertFrom-Json).sdk
    Assert-True ($sdk.version -ceq '10.0.405') 'Expected reviewed SDK 10.0.405.'
    Assert-True ($sdk.rollForward -ceq 'latestFeature') 'SDK roll-forward must be the reviewed latestFeature policy.'
    Assert-True ($sdk.allowPrerelease -is [bool] -and $sdk.allowPrerelease -eq $false) 'Prerelease SDK selection must remain explicitly false.'
}
Case 'MSI harvest path aligns while publish remains self-contained win-x64' {
    $xml = Project 'Installer/DriveLink.Installer.wixproj'
    $publish = $xml.SelectSingleNode('/Project/PropertyGroup/PublishDir').InnerText
    Assert-True ($publish -match '\.\.\\bin\\Release\\net10\.0-windows\\win-x64\\publish\\') 'MSI harvest path does not match the migrated app output.'
    $command = $xml.SelectSingleNode('/Project/Target[@Name="PublishApp"]/Exec').GetAttribute('Command')
    Assert-True ($command -match '-r win-x64' -and $command -match '--self-contained true' -and $command -match '-p:PublishSingleFile=false') 'Existing deployment model changed.'
}
Case 'Importer retains VSTest and declared test packages' {
    $xml = Project $projects[1]
    Assert-True ($xml.SelectSingleNode('/Project/PropertyGroup/UseMicrosoftTestingPlatformRunner').InnerText -ceq 'false') 'VSTest/TRX contract changed.'
    foreach ($package in @(@('xunit.v3', '4.0.2'), @('xunit.runner.visualstudio', '4.0.1'), @('Microsoft.NET.Test.Sdk', '18.11.0'))) {
        $node = $xml.SelectSingleNode('/Project/ItemGroup/PackageReference[@Include="' + $package[0] + '"]')
        Assert-True ($null -ne $node -and $node.GetAttribute('Version') -ceq $package[1] -and $node.GetAttribute('PrivateAssets') -ceq 'all') "Existing test-only package changed: $($package[0])."
    }
}
Case 'Declared app dependencies and release version remain unchanged' {
    $xml = Project $projects[0]
    Assert-True ($xml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText -ceq '2026.12.21') 'Compatibility work changed the release number.'
    # 2026-12-19: System.Text.Json 10.0.3 was removed (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89;
    # see docs/specs/beta-release-blockers.md DEP-1). It now comes from the runtime and must not return.
    $expected = @('CommunityToolkit.Mvvm=8.4.0', 'SSH.NET=2026.0.0', 'winfsp.net=2.1.25156') | Sort-Object
    $actual = @($xml.SelectNodes('/Project/ItemGroup/PackageReference') | ForEach-Object { $_.GetAttribute('Include') + '=' + $_.GetAttribute('Version') }) | Sort-Object
    Assert-True (($expected -join ';') -ceq ($actual -join ';')) 'Declared runtime package versions changed in this first pass.'
}

# Exercise the actual wrappers in a standalone fixture. PowerShell's command
# seam replaces dotnet only inside the child; no global PATH or installed SDK is used.
foreach ($name in @('csharp-style-lib.ps1', 'check-csharp-style.ps1', 'format-csharp.ps1')) {
    Copy-Item -LiteralPath (Join-Path $app "scripts/$name") -Destination (Join-Path $fixture 'scripts')
}
foreach ($path in @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')) {
    Write-File (Join-Path $fixture $path) '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
}
Write-File (Join-Path $fixture '.editorconfig') "root = true`n[*.cs]`nindent_size = 4`n"
Write-File (Join-Path $fixture 'Example.cs') "namespace Synthetic;`npublic class Example { }`n"
$sourceHash = (Get-FileHash -LiteralPath (Join-Path $fixture 'Example.cs')).Hash
$runner = Join-Path $scratch 'invoke-style.ps1'
Write-File $runner @'
$ErrorActionPreference = 'Stop'
function global:dotnet {
    $argv = @($args)
    [pscustomobject]@{ Arguments = $argv; Directory = (Get-Location).Path } | ConvertTo-Json -Compress | Add-Content -LiteralPath $env:NET10_ACCEPT_CALLS
    if ($argv.Count -eq 1 -and $argv[0] -eq '--version') {
        Write-Output $env:NET10_ACCEPT_VERSION
        $global:LASTEXITCODE = 0
    } else {
        $global:LASTEXITCODE = [int] $env:NET10_ACCEPT_FORMAT_EXIT
    }
}
& (Join-Path $env:NET10_ACCEPT_APP 'scripts/check-csharp-style.ps1')
exit $LASTEXITCODE
'@
$pwsh = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
function Invoke-Style([string] $Name, $Pin = '10.0.405', [string] $Actual = '10.0.405', [string] $RollForward = 'latestFeature', $Prerelease = $false, [int] $FormatExit = 0) {
    $config = @{ sdk = @{ version = $Pin; rollForward = $RollForward; allowPrerelease = $Prerelease } }
    Write-File (Join-Path $fixture 'global.json') ($config | ConvertTo-Json -Depth 4)
    $callsPath = Join-Path $scratch "$Name.calls.jsonl"
    Write-File $callsPath ''
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $pwsh
    $start.WorkingDirectory = $scratch
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('-NoProfile', '-NonInteractive', '-File', $runner)) { $start.ArgumentList.Add($arg) }
    $start.Environment['NET10_ACCEPT_CALLS'] = $callsPath
    $start.Environment['NET10_ACCEPT_VERSION'] = $Actual
    $start.Environment['NET10_ACCEPT_APP'] = $fixture
    $start.Environment['NET10_ACCEPT_FORMAT_EXIT'] = [string] $FormatExit
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(30000)) { $process.Kill($true); throw 'Synthetic fixture timed out: setup failure.' }
    $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    Write-File (Join-Path $scratch "$Name.output.txt") $output
    $calls = @(Get-Content -LiteralPath $callsPath | Where-Object { $_.Trim() } | ForEach-Object { ConvertFrom-Json $_ })
    [pscustomobject]@{ Code = $process.ExitCode; Calls = $calls; Output = $output }
}
function Format-Calls($Run) { @($Run.Calls | Where-Object { $_.Arguments[0] -eq 'format' }) }
foreach ($version in @('10.0.405', '9.0.320')) {
    Case "Style obeys the authoritative stable exact pin $version" {
        $run = Invoke-Style "matching-$version" $version $version
        Assert-True ($run.Code -eq 0) $run.Output
        $formats = @(Format-Calls $run)
        Assert-True ($formats.Count -eq 4) 'Expected both projects and both format modes.'
        foreach ($call in $formats) {
            Assert-True ($call.Arguments -contains '--verify-no-changes' -and $call.Arguments -contains '--no-restore') 'Check lost its read-only/no-restore contract.'
            Assert-True ($call.Directory -eq $fixture) 'Style invocation escaped its standalone checkout.'
        }
    }
}
Case 'Actual SDK mismatch fails before any formatting' {
    $run = Invoke-Style 'mismatched-version' '10.0.405' '9.0.320'
    Assert-True ($run.Code -ne 0 -and @(Format-Calls $run).Count -eq 0) 'SDK mismatch permitted formatting.'
    Assert-True ($run.Output -match '10\.0\.405') 'Failure does not identify the required pin.'
}
foreach ($entry in @(
    @{ Name = 'malformed version'; Pin = 'ten'; RollForward = 'latestFeature'; Prerelease = $false },
    @{ Name = 'null version'; Pin = $null; RollForward = 'latestFeature'; Prerelease = $false },
    @{ Name = 'numeric version'; Pin = 100403; RollForward = 'latestFeature'; Prerelease = $false },
    @{ Name = 'prerelease version'; Pin = '10.0.405-preview.1'; RollForward = 'latestFeature'; Prerelease = $false },
    @{ Name = 'roll-forward'; Pin = '10.0.405'; RollForward = 'latestMajor'; Prerelease = $false },
    @{ Name = 'prerelease enabled'; Pin = '10.0.405'; RollForward = 'latestFeature'; Prerelease = $true }
)) {
    Case "Invalid SDK configuration rejects $($entry.Name) before any tool invocation" {
        $run = Invoke-Style ($entry.Name -replace ' ', '-') $entry.Pin '10.0.405' $entry.RollForward $entry.Prerelease
        Assert-True ($run.Code -ne 0 -and $run.Calls.Count -eq 0) 'Invalid pin policy invoked a tool or passed.'
        Assert-True (-not [string]::IsNullOrWhiteSpace($run.Output)) 'Invalid configuration had no failure explanation.'
    }
}
Case 'Format failure remains nonzero while all four targets run' {
    $run = Invoke-Style 'format-failure' '10.0.405' '10.0.405' 'latestFeature' $false 23
    Assert-True ($run.Code -ne 0 -and @(Format-Calls $run).Count -eq 4) 'Native failure was lost or remaining targets did not run.'
}
Case 'Synthetic style checks preserve source bytes' {
    Assert-True ((Get-FileHash -LiteralPath (Join-Path $fixture 'Example.cs')).Hash -ceq $sourceHash) 'Read-only style check changed source.'
}
$results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $scratch 'results.json')
$failed = @($results | Where-Object { -not $_.Passed }).Count
Write-Host "Migration acceptance: total=$($results.Count) failed=$failed; artifacts=$scratch"
if ($failed) { exit 1 }
exit 0
