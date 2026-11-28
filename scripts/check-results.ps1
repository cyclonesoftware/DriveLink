# Current-invocation VSTest evidence only. Dot-source from the portable check.
function Invoke-ApplicationTests {
    param([string] $Root)

    $found = $ran = $failed = $skipped = 0
    $nativeExit = $null
    try {
        $project = Join-Path $Root 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj'
        if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
            throw 'Missing configured application test project; discovery is unavailable and no application tests executed.'
        }
        $directory = Join-Path $Root ('.dotnet-home/test-results/' + [guid]::NewGuid().ToString('N'))
        # Never reuse a directory or search outside this invocation for reports.
        if (Test-Path -LiteralPath $directory) { throw 'Invalid reused test results directory.' }
        $null = New-Item -ItemType Directory -Path $directory
        $started = [DateTime]::UtcNow
        Write-Host "> dotnet test `"$project`" -c Release --results-directory `"$directory`" --logger trx"
        & dotnet test $project -c Release --results-directory $directory --logger trx | Out-Host
        $nativeExit = $LASTEXITCODE
        Write-Host "Test results: $directory; native exit code $nativeExit"
        $reports = @(Get-ChildItem -LiteralPath $directory -Filter '*.trx' -File)
        if ($reports.Count -ne 1) {
            throw "Current test results unavailable: expected one TRX report, found $($reports.Count)."
        }
        try { $report = [xml](Get-Content -LiteralPath $reports[0].FullName -Raw) }
        catch { throw "Malformed current test results: $($_.Exception.Message)" }
        $ns = [System.Xml.XmlNamespaceManager]::new($report.NameTable)
        $ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
        $summary = $report.SelectSingleNode('/t:TestRun/t:ResultSummary', $ns)
        $counters = $report.SelectSingleNode('/t:TestRun/t:ResultSummary/t:Counters', $ns)
        $times = $report.SelectSingleNode('/t:TestRun/t:Times', $ns)
        if ($null -eq $summary -or $null -eq $counters -or $null -eq $times) {
            throw 'Invalid current test results: missing summary, counters or times.'
        }
        $reportStart = [DateTimeOffset]::MinValue
        if (-not [DateTimeOffset]::TryParse($times.GetAttribute('start'), [ref] $reportStart) -or
            $reportStart.UtcDateTime -lt $started.AddSeconds(-2) -or
            $reportStart.UtcDateTime -gt [DateTime]::UtcNow.AddSeconds(2)) {
            throw 'Invalid or stale current test results timestamp.'
        }
        $values = @{}
        foreach ($name in @('total', 'executed', 'passed', 'failed', 'notExecuted', 'error', 'timeout',
                'aborted', 'inconclusive', 'passedButRunAborted', 'notRunnable', 'disconnected', 'inProgress', 'pending')) {
            $value = 0L
            if (-not [long]::TryParse($counters.GetAttribute($name), [ref] $value) -or $value -lt 0) {
                throw "Invalid current test results counter: $name."
            }
            $values[$name] = $value
        }
        $entries = @($report.SelectNodes('/t:TestRun/t:Results/t:UnitTestResult', $ns))
        $passedEntries = @($entries | Where-Object { $_.GetAttribute('outcome') -eq 'Passed' }).Count
        $failedEntries = @($entries | Where-Object { $_.GetAttribute('outcome') -eq 'Failed' }).Count
        $skippedEntries = @($entries | Where-Object { $_.GetAttribute('outcome') -eq 'NotExecuted' }).Count
        if ($values.total -ne $entries.Count -or $values.passed -ne $passedEntries -or
            $values.failed -ne $failedEntries -or $values.notExecuted -ne $skippedEntries -or
            $values.executed -ne ($entries.Count - $skippedEntries)) {
            throw 'Inconsistent current test results: counters disagree with actual UnitTestResult entries.'
        }
        $found = $values.total
        $ran = $values.executed
        $failed = $values.failed
        $skipped = $values.notExecuted
        if ($found -eq 0) { throw 'Invalid current test results: zero application tests.' }
        if ($nativeExit -ne 0) { throw "Native test command failed with exit code $nativeExit." }
        if ($failed -gt 0 -or $skipped -gt 0 -or $passedEntries -ne $entries.Count -or
            $summary.GetAttribute('outcome') -notin @('Passed', 'Completed')) {
            throw 'Current application tests include non-passing results or summary outcome.'
        }
        foreach ($name in @('error', 'timeout', 'aborted', 'inconclusive', 'passedButRunAborted',
                'notRunnable', 'disconnected', 'inProgress', 'pending')) {
            if ($values[$name] -ne 0) { throw "Invalid non-passing current test counter: $name=$($values[$name])." }
        }
    }
    finally {
        Write-Host "Tests: found=$found ran=$ran failed=$failed skipped=$skipped"
    }
}
