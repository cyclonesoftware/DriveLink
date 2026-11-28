# Independent black-box runner acceptance for docs/import-tests-criteria.md 6-9.
# Synthetic native commands/reports only: these fixtures are not application coverage.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$pwsh = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
$fixture = Join-Path $root ('.dotnet-home/import runner acceptance ' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixture -Force
$results = [Collections.Generic.List[object]]::new()

function Write-File([string] $Path, [string] $Value) {
    $null = New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force
    Set-Content -LiteralPath $Path -Value $Value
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

$app = Join-Path $fixture 'standalone app'
$bin = Join-Path $fixture 'native tools'
$null = New-Item -ItemType Directory -Path (Join-Path $app 'scripts') -Force
Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Name -notlike 'test-*' | Copy-Item -Destination (Join-Path $app 'scripts')
Write-File (Join-Path $app 'DriveLink.csproj') '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework></PropertyGroup></Project>'
$project = Join-Path $app 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj'
Write-File $project '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
Write-File (Join-Path $bin 'dotnet.cmd') @'
@echo off
"%IMPORT_FIXTURE_PWSH%" -NoProfile -File "%IMPORT_FIXTURE_STUB%" %*
exit /b %ERRORLEVEL%
'@
$stub = Join-Path $fixture 'native-dotnet.ps1'
Write-File $stub @'
$ErrorActionPreference = 'Stop'
$arguments = @($args)
Add-Content -LiteralPath $env:IMPORT_FIXTURE_LOG -Value (ConvertTo-Json -InputObject $arguments -Compress)
if ($arguments[0] -eq 'build') { Write-Host 'SYNTHETIC_BUILD'; exit 0 }
if ($arguments[0] -ne 'test') { exit 89 }
$resultDirectory = $null
for ($i = 0; $i -lt $arguments.Count; $i++) {
    if ($arguments[$i] -in @('--results-directory', '-r')) { $resultDirectory = $arguments[$i + 1] }
    if ($arguments[$i] -like '--results-directory=*') { $resultDirectory = $arguments[$i].Substring(20) }
}
if (-not $resultDirectory) { Write-Host 'SYNTHETIC_NO_RESULTS_DIRECTORY'; exit 88 }
if (-not [IO.Path]::IsPathRooted($resultDirectory)) { $resultDirectory = [IO.Path]::GetFullPath((Join-Path (Get-Location) $resultDirectory)) }
Add-Content -LiteralPath $env:IMPORT_FIXTURE_DIRLOG -Value $resultDirectory
$null = New-Item -ItemType Directory -Path $resultDirectory -Force
$scenario = $env:IMPORT_FIXTURE_SCENARIO
if ($scenario -in @('missing', 'stale')) { exit 0 }
$report = Join-Path $resultDirectory 'synthetic.trx'
if ($scenario -eq 'malformed') { Set-Content -LiteralPath $report -Value '<not-xml'; exit 0 }
$outcomes = @('Passed', 'Passed', 'Passed')
if ($scenario -eq 'failed') { $outcomes = @('Passed', 'Failed', 'Passed') }
if ($scenario -eq 'skipped') { $outcomes = @('Passed', 'NotExecuted', 'Passed') }
if ($scenario -eq 'empty') { $outcomes = @() }
$total = $outcomes.Count
$passed = @($outcomes | Where-Object { $_ -eq 'Passed' }).Count
$failed = @($outcomes | Where-Object { $_ -eq 'Failed' }).Count
$skipped = @($outcomes | Where-Object { $_ -eq 'NotExecuted' }).Count
$executed = $total - $skipped
$entries = ''
$definitions = ''
$testEntries = ''
foreach ($outcome in $outcomes) {
    $id = [guid]::NewGuid().ToString()
    $execution = [guid]::NewGuid().ToString()
    $entries += "<UnitTestResult testId='$id' executionId='$execution' testName='Synthetic case' outcome='$outcome' />"
    $definitions += "<UnitTest id='$id' name='Synthetic case'><Execution id='$execution'/><TestMethod className='Synthetic' name='Case'/></UnitTest>"
    $testEntries += "<TestEntry testId='$id' executionId='$execution'/>"
}
if ($scenario -eq 'inconsistent') { $total = 9; $passed = 9; $executed = 9 }
$summaryOutcome = if ($failed) { 'Failed' } else { 'Completed' }
$now = [DateTime]::UtcNow.ToString('o')
$xml = "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010' id='$([guid]::NewGuid())'><Times creation='$now' queuing='$now' start='$now' finish='$now'/><Results>$entries</Results><TestDefinitions>$definitions</TestDefinitions><TestEntries>$testEntries</TestEntries><ResultSummary outcome='$summaryOutcome'><Counters total='$total' executed='$executed' passed='$passed' failed='$failed' error='0' timeout='0' aborted='0' inconclusive='0' passedButRunAborted='0' notRunnable='0' notExecuted='$skipped' disconnected='0' completed='$executed' inProgress='0' pending='0'/></ResultSummary></TestRun>"
Set-Content -LiteralPath $report -Value $xml
if ($scenario -eq 'native-failure') { exit 23 }
exit 0
'@

function Invoke-Run([string] $Name, [string] $Scenario) {
    $log = Join-Path $fixture "$Name.native.jsonl"
    $dirlog = Join-Path $fixture "$Name.directories.txt"
    Set-Content -LiteralPath $log -Value ''
    Set-Content -LiteralPath $dirlog -Value ''
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $pwsh
    $start.WorkingDirectory = $fixture
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('-NoProfile', '-File', (Join-Path $app 'scripts/check.ps1'))) { $start.ArgumentList.Add($arg) }
    $start.Environment['PATH'] = $bin + [IO.Path]::PathSeparator + (Split-Path $pwsh -Parent) + [IO.Path]::PathSeparator + (Join-Path $env:SystemRoot 'System32')
    $start.Environment['IMPORT_FIXTURE_PWSH'] = $pwsh
    $start.Environment['IMPORT_FIXTURE_STUB'] = $stub
    $start.Environment['IMPORT_FIXTURE_LOG'] = $log
    $start.Environment['IMPORT_FIXTURE_DIRLOG'] = $dirlog
    $start.Environment['IMPORT_FIXTURE_SCENARIO'] = $Scenario
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(60000)) { $process.Kill($true); throw 'Fixture timeout.' }
    $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    Set-Content -LiteralPath (Join-Path $fixture "$Name.output.txt") -Value $output
    $calls = @(Get-Content -LiteralPath $log | Where-Object { $_.Trim() } | ForEach-Object { ,(ConvertFrom-Json $_) })
    $directories = @(Get-Content -LiteralPath $dirlog | Where-Object { $_.Trim() })
    [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output; Calls = $calls; Directories = $directories }
}
function Assert-FailedStage($Run) {
    Assert-True ($Run.Output -match '(?im)^(FAIL|UNAVAILABLE): Application isolated tests') 'Test stage did not fail or report unavailable.'
    Assert-True ($Run.Output -notmatch '(?im)^PASS: Application isolated tests') 'Test stage incorrectly passed.'
    Assert-True ($Run.ExitCode -ne 0) 'Aggregate incorrectly passed.'
}
function Assert-Counts($Run, [int] $Found, [int] $Ran, [int] $Failed, [int] $Skipped) {
    Assert-True ($Run.Output -match "Tests: found=$Found ran=$Ran failed=$Failed skipped=$Skipped\b") 'Current report counts were not preserved.'
}

$pass = Invoke-Run 'pass' 'passed'
Case 'Current positive report passes only the test stage and reports counts' {
    Assert-True ($pass.Output -match '(?im)^PASS: Application isolated tests') 'Positive current report did not pass test stage.'
    Assert-Counts $pass 3 3 0 0
    Assert-True ($pass.ExitCode -ne 0) 'Remaining required gaps incorrectly allowed aggregate success.'
}
Case 'Exactly one native test call uses configured project fresh results and no filters or retries' {
    $calls = @($pass.Calls | Where-Object { $_[0] -eq 'test' })
    Assert-True ($calls.Count -eq 1) 'Expected exactly one native dotnet test invocation.'
    $arguments = $calls[0]
    Assert-True (($arguments -join ' ') -match 'tests[/\\]DriveLink.Import.Tests[/\\]DriveLink.Import.Tests.csproj') 'Configured test project was not invoked.'
    Assert-True (($arguments -join ' ') -notmatch '(?i)--filter|--testcasefilter|quarantine|retry|--list-tests') 'Hidden selection/retry option present.'
    Assert-True ($pass.Directories.Count -eq 1) 'No explicit per-run results directory.'
    Assert-True ($pass.Directories[0].StartsWith($app + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) 'Results escaped disposable checkout.'
}
$runs = @{}
foreach ($scenario in @('failed', 'skipped', 'empty', 'missing', 'malformed', 'inconsistent', 'native-failure', 'stale')) {
    $runs[$scenario] = Invoke-Run $scenario $scenario
    $current = $runs[$scenario]
    Case "$scenario cannot pass the test stage and still runs native tests" {
        Assert-FailedStage $current
        Assert-True (@($current.Calls | Where-Object { $_[0] -eq 'test' }).Count -eq 1) 'Configured native test command was not executed exactly once.'
    }
}
Case 'Failed skipped empty and native failure reports retain current counts' {
    Assert-Counts $runs['failed'] 3 3 1 0
    Assert-Counts $runs['skipped'] 3 2 0 1
    Assert-Counts $runs['empty'] 0 0 0 0
    Assert-Counts $runs['native-failure'] 3 3 0 0
    Assert-True ($runs['native-failure'].Output -match '\b23\b') 'Native failing exit code was lost.'
}
Case 'Missing malformed inconsistent and zero reports explicitly describe unavailable or invalid evidence' {
    foreach ($scenario in @('missing', 'malformed', 'inconsistent', 'empty', 'stale')) {
        Assert-True ($runs[$scenario].Output -match '(?i)unavailable|invalid|malformed|inconsistent|no .*results|zero|no .*tests') "No evidence diagnostic for $scenario."
    }
}
Case 'Previous passing reports cannot satisfy a later reportless run' {
    Assert-True ($pass.Directories.Count -eq 1 -and $runs['stale'].Directories.Count -eq 1) 'Missing native results directory evidence.'
    Assert-True ($pass.Directories[0] -ne $runs['stale'].Directories[0]) 'Result directory was reused across invocations.'
    Assert-FailedStage $runs['stale']
    Assert-Counts $runs['stale'] 0 0 0 0
}
Remove-Item -LiteralPath $project
$unconfigured = Invoke-Run 'unconfigured' 'passed'
Case 'Missing test configuration explicitly fails with zero counts without test invocation' {
    Assert-FailedStage $unconfigured
    Assert-Counts $unconfigured 0 0 0 0
    Assert-True (@($unconfigured.Calls | Where-Object { $_[0] -eq 'test' }).Count -eq 0) 'Missing project still invoked native tests.'
    Assert-True ($unconfigured.Output -match '(?i)unavailable|no .*test.*configured|missing.*test') 'Missing discovery was not explained.'
}
Case 'Every outcome continues quality security runtime and CI gap reporting' {
    foreach ($run in @($pass, $unconfigured) + @($runs.Values)) {
        Assert-True ($run.ExitCode -ne 0) 'Aggregate passed while required stages remain unavailable.'
        $gaps = ($run.Output -split '\r?\n' | Where-Object { $_ -match '(?i)GAP.*blocking' }) -join "`n"
        foreach ($category in @('format|lint', 'architect', 'maintain|complexity|duplication', 'security|secret|static.*scan', 'lock.*restore|toolchain', 'runtime|WinFsp|SFTP', 'CI|human review')) {
            Assert-True ($gaps -match $category) "Missing continued gap category $category."
        }
    }
}
$failed = @($results | Where-Object { -not $_.Passed }).Count
$results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'results.json')
Write-Host "Runner acceptance: found=$($results.Count) ran=$($results.Count) passed=$($results.Count - $failed) failed=$failed skipped=0. Not application coverage."
Write-Host "Fixture evidence: $fixture"
if ($failed) { exit 1 }
exit 0
