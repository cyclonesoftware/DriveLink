# Independent black-box acceptance for docs/csharp-style-criteria.md.
# Default: fake native commands only. -UseRealSdk: disposable projects only;
# copies production config/wrappers, restores no-package fixtures, never app C#.
[CmdletBinding()]
param([switch] $UseRealSdk)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$pwsh = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
$fixture = Join-Path $root ('.dotnet-home/csharp style acceptance ' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $fixture 'standalone app'
$bin = Join-Path $fixture 'native tools'
$results = [Collections.Generic.List[object]]::new()
$null = New-Item -ItemType Directory -Path (Join-Path $app 'scripts') -Force

function Write-File([string] $Path, [string] $Value) {
    $null = New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force
    [IO.File]::WriteAllText($Path, $Value)
}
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
function Complete {
    $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $fixture 'results.json')
    $failed = @($results | Where-Object { -not $_.Passed }).Count
    Write-Host "Acceptance: total=$($results.Count) failed=$failed; artifacts=$fixture"
    if ($failed) { exit 1 }
    exit 0
}

# An absent public interface is the intended initial red, not a broken fixture.
$missing = @('check-csharp-style.ps1', 'format-csharp.ps1' | Where-Object { -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $_) -PathType Leaf) })
Case 'Public read-only check and explicit-file fix interfaces exist' {
    Assert-True ($missing.Count -eq 0) ('Missing intended public interface: ' + ($missing -join ', '))
}
if ($missing.Count) { Complete }
Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Name -notlike 'test-*' | Copy-Item -Destination (Join-Path $app 'scripts')
$projectNames = @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')
foreach ($name in $projectNames) {
    $remove = if ($name -eq 'DriveLink.csproj') { '<ItemGroup><Compile Remove="tests/**/*.cs" /></ItemGroup>' } else { '' }
    Write-File (Join-Path $app $name) ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>disable</ImplicitUsings></PropertyGroup>' + $remove + '</Project>')
}
$source = Join-Path $app 'Example.cs'
$testSource = Join-Path $app 'tests/DriveLink.Import.Tests/ExampleTests.cs'
$bad = "namespace Fixture {`r`npublic class Example{public int Value(){return 1;}}`r`n}`r`n"
Write-File $source $bad
Write-File $testSource "namespace Fixture.Tests;`r`n`r`npublic class ExampleTests`r`n{`r`n}`r`n"

function Invoke-Run([string] $Name, [string] $Script = 'check-csharp-style.ps1', [string[]] $Arguments = @(), [string] $Scenario = 'pass', [switch] $NoTool, [switch] $Real, [int] $Timeout = 60000) {
    $log = Join-Path $fixture "$Name.native.jsonl"
    Write-File $log ''
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $pwsh
    $start.WorkingDirectory = $fixture
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('-NoProfile', '-NonInteractive', '-File', (Join-Path $app "scripts/$Script")) + $Arguments) { $start.ArgumentList.Add($arg) }
    if (-not $Real) {
        $start.Environment['PATH'] = (Split-Path $pwsh -Parent) + [IO.Path]::PathSeparator + (Join-Path $env:SystemRoot 'System32')
        if (-not $NoTool) { $start.Environment['PATH'] = $bin + [IO.Path]::PathSeparator + $start.Environment['PATH'] }
        $start.Environment['STYLE_FIXTURE_PWSH'] = $pwsh
        $start.Environment['STYLE_FIXTURE_STUB'] = Join-Path $fixture 'native-dotnet.ps1'
        $start.Environment['STYLE_FIXTURE_LOG'] = $log
        $start.Environment['STYLE_FIXTURE_SCENARIO'] = $Scenario
    }
    $start.Environment['DOTNET_CLI_HOME'] = Join-Path $fixture 'cli home'
    $start.Environment['DOTNET_SKIP_FIRST_TIME_EXPERIENCE'] = '1'
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit($Timeout)) { $process.Kill($true); throw "Fixture timeout: $Name" }
    $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    Set-Content -LiteralPath (Join-Path $fixture "$Name.output.txt") -Value $output
    $calls = @(Get-Content -LiteralPath $log | Where-Object { $_.Trim() } | ForEach-Object { ConvertFrom-Json $_ })
    [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output; Calls = $calls }
}
function Assert-Failure($Run) {
    Assert-True ($Run.ExitCode -ne 0) 'Failure incorrectly returned zero.'
    Assert-True (-not [string]::IsNullOrWhiteSpace($Run.Output)) 'Failure did not explain itself.'
}
function Format-Calls($Run) { @($Run.Calls | Where-Object { $_.Arguments[0] -eq 'format' }) }
function Assert-CheckCalls($Run) {
    $calls = @(Format-Calls $Run)
    Assert-True ($calls.Count -eq 4) 'Expected exactly two projects x whitespace/style calls.'
    foreach ($name in $projectNames) {
        foreach ($mode in @('whitespace', 'style')) {
            $target = [IO.Path]::GetFullPath((Join-Path $app $name))
            $matching = @($calls | Where-Object {
                $argv = @($_.Arguments)
                $argv.Count -gt 2 -and $argv[1] -eq $mode -and
                [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($argv[2])) { $argv[2] } else { Join-Path $_.Directory $argv[2] })) -eq $target
            })
            Assert-True ($matching.Count -eq 1) "Missing or duplicate $mode target $name."
            $argv = @($matching[0].Arguments)
            Assert-True ($argv -contains '--verify-no-changes') 'Check is allowed to write source.'
            Assert-True ($argv -contains '--no-restore') 'Check implicitly restores dependencies.'
            Assert-True (-not (@($argv | Where-Object { $_ -match '^--include(=|$)' }).Count)) 'Default check narrowed maintained source discovery.'
            $exclude = [array]::IndexOf($argv, '--exclude')
            if ($exclude -ge 0) {
                for ($i = $exclude + 1; $i -lt $argv.Count -and $argv[$i] -notlike '--*'; $i++) {
                    Assert-True ($argv[$i] -match '(?i)(^|[/\\])(bin|obj)([/\\]|$)|\.(g|g\.i|designer)\.cs$') 'Check excluded maintained sources beyond generated/build output.'
                }
            }
            Assert-True ($matching[0].Directory -eq $app) 'Wrapper did not resolve its own checkout.'
            if ($mode -eq 'style') {
                $index = [array]::IndexOf($argv, '--diagnostics')
                Assert-True ($index -ge 0) 'Style diagnostics were not explicit.'
                $ids = @($argv | Where-Object { $_ -match '^IDE\d+$' } | Sort-Object)
                Assert-True (($ids -join ',') -eq 'IDE0005,IDE0011,IDE0161') 'Style diagnostics differ from agreed limited rule set.'
            }
        }
    }
}

if ($UseRealSdk) {
    foreach ($name in @('.editorconfig', 'global.json')) {
        Assert-True (Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf) "Real fixture setup missing $name."
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $app
    }
    # Package-free fixtures; official source only if the installed SDK needs restore.
    Write-File (Join-Path $app 'NuGet.Config') '<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>'
    $setupOk = $true
    foreach ($name in $projectNames) {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
        $start.WorkingDirectory = $app
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($arg in @('restore', (Join-Path $app $name), '--configfile', (Join-Path $app 'NuGet.Config'))) { $start.ArgumentList.Add($arg) }
        $start.Environment['DOTNET_CLI_HOME'] = Join-Path $fixture 'cli home'
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(120000)) { $process.Kill($true); throw 'Disposable restore timeout: setup failure, not expected red.' }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        Add-Content -LiteralPath (Join-Path $fixture 'restore.output.txt') -Value $output
        if ($process.ExitCode -ne 0) { $setupOk = $false }
    }
    Case 'Disposable restore prerequisite succeeds (setup, not intended red)' { Assert-True $setupOk 'Disposable restore failed; see restore.output.txt.' }
    if (-not $setupOk) { Complete }
    $before = (Get-FileHash -LiteralPath $source).Hash
    $testBefore = (Get-FileHash -LiteralPath $testSource).Hash
    $red = Invoke-Run 'real-red' -Real -Timeout 120000
    Case 'Pinned SDK rejects deliberately bad C# without rewriting it' {
        Assert-Failure $red
        Assert-True ($red.Output -match 'IDE0161') 'Real report did not identify the namespace violation.'
        Assert-True ($red.Output -match 'WHITESPACE|whitespace|indent|format') 'Real report did not expose whitespace checking.'
        Assert-True ((Get-FileHash -LiteralPath $source).Hash -eq $before) 'Read-only check changed source.'
        Assert-True ((Get-FileHash -LiteralPath $testSource).Hash -eq $testBefore) 'Read-only check changed test source.'
    }
    $fixed = Invoke-Run 'real-fix' 'format-csharp.ps1' @('-Path', $source) -Real -Timeout 120000
    Case 'Explicit-file fix repairs only the requested disposable file' {
        Assert-True ($fixed.ExitCode -eq 0) $fixed.Output
        Assert-True ((Get-FileHash -LiteralPath $source).Hash -ne $before) 'Fix did not repair deliberate violations.'
        Assert-True ((Get-FileHash -LiteralPath $testSource).Hash -eq $testBefore) 'Fix rewrote a nonselected file.'
    }
    $green = Invoke-Run 'real-green' -Real -Timeout 120000
    Case 'Real SDK check passes after explicit repair' { Assert-True ($green.ExitCode -eq 0) $green.Output }
    $repaired = (Get-FileHash -LiteralPath $source).Hash
    $again = Invoke-Run 'real-fix-again' 'format-csharp.ps1' @('-Path', $source) -Real -Timeout 120000
    Case 'Second explicit fix is byte-idempotent' {
        Assert-True ($again.ExitCode -eq 0) $again.Output
        Assert-True ((Get-FileHash -LiteralPath $source).Hash -eq $repaired) 'Second fix changed repaired bytes.'
    }
    Complete
}

Write-File (Join-Path $bin 'dotnet.cmd') @'
@echo off
"%STYLE_FIXTURE_PWSH%" -NoProfile -File "%STYLE_FIXTURE_STUB%" %*
exit /b %ERRORLEVEL%
'@
Write-File (Join-Path $fixture 'native-dotnet.ps1') @'
$argv = @($args)
Add-Content -LiteralPath $env:STYLE_FIXTURE_LOG -Value (ConvertTo-Json -Compress -InputObject @{ Arguments = $argv; Directory = (Get-Location).Path })
if ($argv[0] -eq '--version') {
    if ($env:STYLE_FIXTURE_SCENARIO -eq 'wrong-sdk') { Write-Output '9.0.999'; exit 0 }
    Write-Output '9.0.320'; exit 0
}
if ($argv[0] -ne 'format') { Write-Output 'Unexpected native command'; exit 89 }
Write-Output ('SYNTHETIC_FORMAT ' + ($argv -join ' '))
if ($env:STYLE_FIXTURE_SCENARIO -eq 'native-failure' -and $argv[1] -eq 'whitespace' -and $argv[2] -notmatch 'Import.Tests') { Write-Output 'SYNTHETIC_NATIVE_23'; exit 23 }
exit 0
'@
Write-File (Join-Path $app '.editorconfig') "root = true`n[*.cs]`nindent_style = space`nindent_size = 4`n"
Write-File (Join-Path $app 'global.json') '{"sdk":{"version":"9.0.320","rollForward":"latestFeature","allowPrerelease":false}}'
$before = (Get-FileHash -LiteralPath $source).Hash
$pass = Invoke-Run 'pass'
Case 'Clean native results pass the standalone style check' { Assert-True ($pass.ExitCode -eq 0) $pass.Output }
Case 'All maintained targets use separate read-only whitespace and exact style lint' { Assert-CheckCalls $pass }
Case 'Read-only check leaves deliberately bad fixture bytes unchanged' { Assert-True ((Get-FileHash -LiteralPath $source).Hash -eq $before) 'Check rewrote source.' }
$failed = Invoke-Run 'native-failure' -Scenario 'native-failure'
Case 'Native failure propagates and remaining project/mode targets continue' {
    Assert-Failure $failed
    Assert-CheckCalls $failed
    Assert-True ($failed.Output -match '\b23\b') 'Native failure code was lost.'
}
foreach ($name in @('.editorconfig', 'global.json', 'DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')) {
    $path = Join-Path $app $name
    Move-Item -LiteralPath $path -Destination ($path + '.saved')
    try {
        $run = Invoke-Run ('missing-' + [IO.Path]::GetFileName($name))
        Case "Missing $name fails before native tool execution" {
            Assert-Failure $run
            Assert-True ($run.Calls.Count -eq 0) 'Missing configuration/project invoked a native command.'
        }
    } finally { Move-Item -LiteralPath ($path + '.saved') -Destination $path }
}
$noTool = Invoke-Run 'missing-tool' -NoTool
Case 'Missing SDK command fails visibly' { Assert-Failure $noTool }
$wrong = Invoke-Run 'wrong-sdk' -Scenario 'wrong-sdk'
Case 'Unexpected SDK version cannot silently pass or invoke format' {
    Assert-Failure $wrong
    Assert-True (@(Format-Calls $wrong).Count -eq 0) 'Unexpected SDK still formatted sources.'
}

$validFix = Invoke-Run 'explicit-fix' 'format-csharp.ps1' @('-Path', $source)
Case 'Explicit-file repair selects only requested maintained C# and the same rules' {
    Assert-True ($validFix.ExitCode -eq 0) $validFix.Output
    $calls = @(Format-Calls $validFix)
    Assert-True ($calls.Count -ge 2) 'Fix omitted whitespace or style command.'
    foreach ($call in $calls) {
        $argv = @($call.Arguments)
        Assert-True ($argv -contains '--no-restore') 'Fix implicitly restored.'
        Assert-True ($argv -notcontains '--verify-no-changes') 'Fix remained in verification mode.'
        $index = [array]::IndexOf($argv, '--include')
        Assert-True ($index -ge 0 -and ($index + 1) -lt $argv.Count) 'Fix did not explicitly include selected source.'
        $included = @()
        for ($i = $index + 1; $i -lt $argv.Count -and $argv[$i] -notlike '--*'; $i++) { $included += $argv[$i] }
        Assert-True ($included.Count -eq 1) 'Fix included additional paths.'
        $full = if ([IO.Path]::IsPathRooted($included[0])) { $included[0] } else { Join-Path $call.Directory $included[0] }
        Assert-True ([IO.Path]::GetFullPath($full) -eq $source) 'Fix included a different path.'
        if ($argv[1] -eq 'style') {
            $ids = @($argv | Where-Object { $_ -match '^IDE\d+$' } | Sort-Object)
            Assert-True (($ids -join ',') -eq 'IDE0005,IDE0011,IDE0161') 'Fix lint differs from check rules.'
        }
    }
    Assert-True (@($calls | Where-Object { $_.Arguments[1] -eq 'whitespace' }).Count -gt 0) 'No whitespace repair.'
    Assert-True (@($calls | Where-Object { $_.Arguments[1] -eq 'style' }).Count -gt 0) 'No style repair.'
}
$outside = Join-Path $fixture 'outside.cs'
Write-File $outside $bad
foreach ($relative in @('obj/Generated.cs', 'bin/Generated.cs', 'Nested/obj/Generated.cs', 'Generated.g.cs', 'NotCSharp.txt')) { Write-File (Join-Path $app $relative) $bad }
$invalidPaths = @($outside, (Join-Path $app 'Missing.cs'), $app, (Join-Path $app 'obj/Generated.cs'), (Join-Path $app 'bin/Generated.cs'), (Join-Path $app 'Nested/obj/Generated.cs'), (Join-Path $app 'Generated.g.cs'), (Join-Path $app 'NotCSharp.txt'))
$index = 0
foreach ($path in $invalidPaths) {
    $index++
    $run = Invoke-Run "invalid-fix-$index" 'format-csharp.ps1' @('-Path', $path)
    Case "Invalid explicit fix path is refused: $path" {
        Assert-Failure $run
        Assert-True (@(Format-Calls $run).Count -eq 0) 'Rejected path reached formatter.'
    }
}
$noPath = Invoke-Run 'no-path-fix' 'format-csharp.ps1'
Case 'Fix has no whole-repository default' {
    Assert-Failure $noPath
    Assert-True (@(Format-Calls $noPath).Count -eq 0) 'No-path fix reached formatter.'
}
Write-File (Join-Path $app 'scripts/probe-caller.ps1') @'
param([string] $Operation, [string] $Source)
$ErrorActionPreference = 'Stop'
$locationBefore = (Get-Location).Path
$environmentBefore = @{}
foreach ($name in @('PATH', 'DOTNET_CLI_HOME', 'DOTNET_NOLOGO', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'NUGET_PACKAGES')) {
    $environmentBefore[$name] = [Environment]::GetEnvironmentVariable($name)
}
if ($Operation -eq 'format-csharp.ps1') { & (Join-Path $PSScriptRoot $Operation) -Path @($Source) }
else { & (Join-Path $PSScriptRoot $Operation) }
$code = $LASTEXITCODE
if ((Get-Location).Path -ne $locationBefore) { throw 'Caller location changed.' }
foreach ($name in $environmentBefore.Keys) {
    if ([Environment]::GetEnvironmentVariable($name) -cne $environmentBefore[$name]) { throw "Caller environment changed: $name" }
}
Write-Output 'CALLER_STATE_PRESERVED'
exit $code
'@
foreach ($operation in @('check-csharp-style.ps1', 'format-csharp.ps1')) {
    foreach ($scenario in @('pass', 'native-failure')) {
        $probe = Invoke-Run "caller-$operation-$scenario" 'probe-caller.ps1' @('-Operation', $operation, '-Source', $source) -Scenario $scenario
        Case "$operation preserves caller location/environment after $scenario" {
            Assert-True ($probe.Output -match 'CALLER_STATE_PRESERVED') $probe.Output
        }
    }
}
Complete
