# Shared configuration validation and native invocation for check/fix entry points.
function Invoke-CSharpStyle {
    param([string] $Root, [switch] $Fix, [string[]] $Path = @())
    $projects = @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')
    $selected = @()
    $previousCliHome = $env:DOTNET_CLI_HOME
    $failed = $false
    $pushed = $false
    try {
        # Complete preflight before even asking dotnet for its version. Older
        # distributed runner fixtures intentionally omit this configuration.
        foreach ($name in @('global.json', '.editorconfig') + $projects) {
            if (-not (Test-Path -LiteralPath (Join-Path $Root $name) -PathType Leaf)) {
                throw "Required C# style configuration/project is unavailable: $name"
            }
        }
        $sdk = (Get-Content -LiteralPath (Join-Path $Root 'global.json') -Raw | ConvertFrom-Json).sdk
        if ($sdk.version -isnot [string] -or $sdk.version -cnotmatch '^[1-9][0-9]*\.[0-9]+\.[0-9]{3}$' -or
            $sdk.rollForward -cne 'latestFeature' -or $sdk.allowPrerelease -isnot [bool] -or $sdk.allowPrerelease -ne $false) {
            throw 'C# style requires a stable exact SDK version in global.json, rollForward latestFeature, allowPrerelease false.'
        }
        $requiredVersion = $sdk.version
        if ([string]::IsNullOrWhiteSpace((Get-Content -LiteralPath (Join-Path $Root '.editorconfig') -Raw))) {
            throw 'C# style .editorconfig is empty.'
        }
        if ($Fix) {
            if ($Path.Count -eq 0) { throw 'Specify -Path with explicit maintained C# files; no bulk fix default exists.' }
            foreach ($item in $Path) {
                if ([string]::IsNullOrWhiteSpace($item)) { throw 'Empty fix path is not permitted.' }
                $file = Get-Item -LiteralPath $item -ErrorAction Stop
                $full = $file.FullName
                if ($file.PSIsContainer -or -not $full.StartsWith($Root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Fix path must be a file inside this checkout: $item"
                }
                $relative = [IO.Path]::GetRelativePath($Root, $full)
                if ($relative -notmatch '(?i)\.cs$' -or $relative -match '(?i)(^|[/\\])(bin|obj|publish|\.dotnet-home)([/\\]|$)|\.(g|g\.i|designer)\.cs$') {
                    throw "Fix path must be maintained C#, outside generated/build output: $item"
                }
                if ($relative -match '(?i)^tests[/\\]' -and $relative -notmatch '(?i)^tests[/\\]DriveLink\.Import\.Tests[/\\]') {
                    throw "Fix path has no configured C# style project: $item"
                }
                # Do not follow junctions/symlinks out of the validated checkout.
                $ancestor = $file
                while ($ancestor -and $ancestor.FullName -ne $Root) {
                    if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Fix path traverses a reparse point: $item" }
                    $ancestor = if ($ancestor -is [IO.FileInfo]) { $ancestor.Directory } else { $ancestor.Parent }
                }
                $selected += $full
            }
            $selected = @($selected | Select-Object -Unique)
        }
        Push-Location $Root
        $pushed = $true
        $env:DOTNET_CLI_HOME = Join-Path $Root '.dotnet-home'
        $scratch = Join-Path $env:DOTNET_CLI_HOME ('csharp-style/' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $scratch -Force
        Write-Host "C# style raw reports/output: $scratch"
        $versionOutput = @(& dotnet --version 2>&1)
        $versionCode = $LASTEXITCODE
        $versionOutput | Set-Content -LiteralPath (Join-Path $scratch 'sdk.output.txt')
        if ($versionCode -ne 0 -or ($versionOutput -join "`n").Trim() -cne $requiredVersion) {
            throw "Required SDK $requiredVersion unavailable (exit $versionCode): $($versionOutput -join ' ')"
        }
        Write-Host "SDK: $requiredVersion; style diagnostics: IDE0005 IDE0011 IDE0161"
        foreach ($project in $projects) {
            $include = @($selected | Where-Object {
                $isTest = [IO.Path]::GetRelativePath($Root, $_) -match '^tests[/\\]'
                $isTest -eq ($project -ne 'DriveLink.csproj')
            })
            if ($Fix -and $include.Count -eq 0) { continue }
            foreach ($mode in @('whitespace', 'style')) {
                $label = $(if ($project -eq 'DriveLink.csproj') { 'application' } else { 'import-tests' }) + '-' + $mode
                $report = Join-Path $scratch ($label + '.json')
                $arguments = @('format', $mode, $project, '--no-restore', '--verbosity', 'normal', '--report', $report)
                if (-not $Fix) { $arguments += '--verify-no-changes' }
                if ($mode -eq 'style') { $arguments += @('--diagnostics', 'IDE0005', 'IDE0011', 'IDE0161') }
                # dotnet format's include matcher uses paths relative to the
                # invocation directory; absolute paths can silently match none.
                if ($Fix) { $arguments += @('--include') + @($include | ForEach-Object { [IO.Path]::GetRelativePath($Root, $_) }) }
                Write-Host ('> dotnet ' + ($arguments -join ' '))
                try {
                    & dotnet @arguments 2>&1 | Tee-Object -FilePath (Join-Path $scratch ($label + '.output.txt')) | Out-Host
                    $nativeCode = $LASTEXITCODE
                    Write-Host "C# style $label native exit=$nativeCode; report=$report"
                    if ($nativeCode -ne 0) { $failed = $true }
                }
                catch {
                    $failed = $true
                    Write-Host "FAIL: C# style $label - $($_.Exception.Message)"
                }
            }
        }
    }
    catch {
        $failed = $true
        Write-Host "FAIL: C# style - $($_.Exception.Message)"
    }
    finally {
        $env:DOTNET_CLI_HOME = $previousCliHome
        if ($pushed) { Pop-Location }
    }
    if ($failed) { return 1 }
    return 0
}
