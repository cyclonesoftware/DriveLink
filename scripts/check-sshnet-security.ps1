# Narrow SSH.NET dependency audit. Broader security/runtime checks remain gaps.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$previousHome = $env:DOTNET_CLI_HOME
$previousCache = $env:NUGET_HTTP_CACHE_PATH
$pushed = $false
$scratch = $null
$failed = $false

function Read-Json([string] $Path) {
    $body = Get-Content -LiteralPath $Path -Raw
    if ([string]::IsNullOrWhiteSpace($body)) { throw "Empty JSON evidence: $Path" }
    ConvertFrom-Json -InputObject $body -AsHashtable -NoEnumerate
}

function Get-CurrentAdvisories([string] $Uri, [string] $Name) {
    $destination = Join-Path $scratch $Name
    # HttpClient retrieval in a fresh run; no cached report fallback exists.
    $response = Invoke-WebRequest -Uri $Uri -Headers @{ 'Cache-Control' = 'no-cache' } -TimeoutSec 60
    if ($response.StatusCode -ne 200 -or [string]::IsNullOrWhiteSpace([string]$response.Content)) {
        throw "Unavailable or empty advisory response: $Uri"
    }
    [IO.File]::WriteAllText($destination, [string]$response.Content)
    @{ uri = $Uri; retrievedAt = [DateTime]::UtcNow.ToString('o'); sha256 = (Get-FileHash $destination).Hash } |
        ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $scratch 'retrievals.jsonl')
    Read-Json $destination
}

function Assert-AdvisoryPage($Page, [bool] $IsBase) {
    if ($Page -isnot [Collections.IDictionary] -or ($IsBase -and $Page.Count -eq 0)) {
        throw 'Malformed/empty base advisory page.'
    }
    # Validate the complete response, including entries outside the selected
    # subtree. An HTTP 200 error envelope must never masquerade as a clean feed.
    $count = 0
    foreach ($item in $Page.GetEnumerator()) {
        if ($item.Key -notmatch '^[A-Za-z0-9_.-]+$' -or $item.Value -isnot [array] -or $item.Value.Count -eq 0) {
            throw 'Malformed advisory package entries.'
        }
        foreach ($advisory in $item.Value) {
            $advisoryUri = $null
            if ($advisory -isnot [Collections.IDictionary] -or -not $advisory.Contains('severity') -or
                ($advisory.severity -isnot [long] -and $advisory.severity -isnot [int]) -or
                $advisory.severity -lt 0 -or $advisory.severity -gt 3 -or
                -not $advisory.Contains('versions') -or $advisory.versions -isnot [string] -or
                -not $advisory.Contains('url') -or $advisory.url -isnot [string] -or
                -not [uri]::TryCreate($advisory.url, [UriKind]::Absolute, [ref]$advisoryUri) -or
                $advisoryUri.Scheme -ne 'https' -or $advisoryUri.UserInfo) {
                throw 'Malformed advisory record.'
            }
            $null = [NuGet.Versioning.VersionRange]::Parse($advisory.versions)
            $count++
        }
    }
    # An empty update dictionary is valid when the nonempty base is present.
    return $count
}

try {
    # Complete configuration preflight before native commands or network access.
    foreach ($name in @('global.json', 'DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')) {
        if (-not (Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) {
            throw "Required SSH.NET audit configuration/project unavailable: $name"
        }
    }
    $sdk = (Read-Json (Join-Path $root 'global.json')).sdk
    if ($sdk.version -cne '10.0.405' -or $sdk.rollForward -cne 'latestFeature' -or
        $sdk.allowPrerelease -isnot [bool] -or $sdk.allowPrerelease) { throw 'SSH.NET audit requires reviewed exact SDK 10.0.405.' }
    [xml]$project = Get-Content -LiteralPath (Join-Path $root 'DriveLink.csproj') -Raw
    $reference = $project.SelectSingleNode('/Project/ItemGroup/PackageReference[@Include="SSH.NET"]')
    if (-not $reference -or $reference.GetAttribute('Version') -cne '2026.0.0') {
        throw 'SSH.NET audit requires the reviewed exact dependency 2026.0.0.'
    }
    foreach ($name in @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')) {
        [xml]$configuration = Get-Content -LiteralPath (Join-Path $root $name) -Raw
        if ($configuration.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText -cne 'net10.0-windows') {
            throw "SSH.NET audit requires the reviewed target: $name"
        }
    }
    Push-Location $root
    $pushed = $true
    $scratch = Join-Path $root ('.dotnet-home/sshnet-security/' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $scratch
    $env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $scratch 'http-cache'
    Write-Host "SSH.NET audit raw evidence: $scratch"
    $version = @(& dotnet --version 2>&1)
    if ($LASTEXITCODE -ne 0 -or ($version -join "`n").Trim() -cne $sdk.version) { throw 'Reviewed SDK 10.0.405 is unavailable.' }
    $version | Set-Content -LiteralPath (Join-Path $scratch 'sdk.txt')
    # Use the selected SDK's NuGet parser, not a partial reimplementation of ranges.
    $sdkList = @(& dotnet --list-sdks 2>&1)
    if ($LASTEXITCODE -ne 0) { throw 'SDK discovery failed.' }
    $sdkList | Set-Content -LiteralPath (Join-Path $scratch 'sdks.txt')
    $sdkMatch = [regex]::Match(($sdkList -join "`n"), '(?m)^10\.0\.405\s+\[(.+)\]\s*$')
    if (-not $sdkMatch.Success) { throw 'Reviewed SDK parser location is unavailable.' }
    $parser = Join-Path $sdkMatch.Groups[1].Value '10.0.405/NuGet.Versioning.dll'
    if (-not (Test-Path -LiteralPath $parser -PathType Leaf)) { throw 'Reviewed SDK NuGet version parser is unavailable.' }
    Add-Type -LiteralPath $parser
    # Refresh each graph explicitly before consuming it.
    foreach ($projectPath in @('DriveLink.csproj', 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj')) {
        Write-Host "> dotnet restore $projectPath --force-evaluate --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all"
        $restoreOutput = @(& dotnet restore $projectPath --force-evaluate --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all 2>&1)
        $restoreCode = $LASTEXITCODE
        $logName = 'restore-' + [IO.Path]::GetFileNameWithoutExtension($projectPath) + '.txt'
        $restoreOutput | Tee-Object -FilePath (Join-Path $scratch $logName) | Out-Host
        if ($restoreCode -ne 0 -or ($restoreOutput -join "`n") -match '\bNU190[05]\b') {
            throw "Current restore/audit source unavailable or failed for $projectPath (native exit $restoreCode)."
        }
    }

    $packages = @{}
    foreach ($relative in @('obj/project.assets.json', 'tests/DriveLink.Import.Tests/obj/project.assets.json')) {
        $path = Join-Path $root $relative
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Current restored graph unavailable: $relative" }
        $assets = Read-Json $path
        Copy-Item -LiteralPath $path -Destination (Join-Path $scratch (($relative -replace '[/\\]', '-') + '.json'))
        if ($assets.version -notin @(3, 4) -or $assets.targets -isnot [Collections.IDictionary] -or $assets.targets.Count -eq 0) {
            throw "Malformed/empty restored targets: $relative"
        }
        foreach ($target in $assets.targets.GetEnumerator()) {
            $nodes = $target.Value
            if ($nodes -isnot [Collections.IDictionary]) { throw 'Malformed restored target.' }
            $roots = @($nodes.Keys | Where-Object { $_ -match '(?i)^SSH\.NET/' })
            if ($roots.Count -ne 1 -or $roots[0] -cne 'SSH.NET/2026.0.0') { throw "Missing/mismatched resolved SSH.NET in $relative/$($target.Key)." }
            $pending = [Collections.Generic.Queue[string]]::new()
            $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $pending.Enqueue($roots[0])
            while ($pending.Count) {
                $key = $pending.Dequeue()
                if (-not $visited.Add($key)) { continue }
                $node = $nodes[$key]
                if (-not $node -or $node.type -ne 'package') { throw "Invalid dependency node: $key" }
                $parts = $key -split '/', 2
                $parsedVersion = [NuGet.Versioning.NuGetVersion]::Parse($parts[1])
                $packages[$key.ToLowerInvariant()] = @{ id = $parts[0].ToLowerInvariant(); version = $parsedVersion.ToNormalizedString() }
                if ($node.Contains('dependencies')) {
                    if ($node.dependencies -isnot [Collections.IDictionary]) { throw "Malformed dependency edges: $key" }
                    foreach ($dependency in $node.dependencies.Keys) {
                        $matches = @($nodes.Keys | Where-Object { ($_ -split '/', 2)[0] -ieq $dependency })
                        if ($matches.Count -ne 1) { throw "Unresolved/ambiguous subtree dependency: $dependency" }
                        $dependencyVersion = [NuGet.Versioning.NuGetVersion]::Parse(($matches[0] -split '/', 2)[1])
                        if (-not [NuGet.Versioning.VersionRange]::Parse([string]$node.dependencies[$dependency]).Satisfies($dependencyVersion)) {
                            throw "Resolved dependency does not satisfy graph edge: $dependency"
                        }
                        $pending.Enqueue($matches[0])
                    }
                }
            }
        }
    }
    $indexUri = 'https://api.nuget.org/v3/vulnerabilities/index.json'
    $index = Get-CurrentAdvisories $indexUri 'index.json'
    if ($index -isnot [array] -or $index.Count -eq 0) { throw 'Malformed/empty advisory index.' }
    $findings = [Collections.Generic.List[object]]::new()
    $records = 0
    $pageNumber = 0
    $baseSeen = $false
    foreach ($entry in $index) {
        $uri = $null
        $updated = [DateTimeOffset]::MinValue
        if ($entry -isnot [Collections.IDictionary] -or -not $entry.Contains('@name') -or $entry['@name'] -notin @('base', 'update') -or -not $entry.Contains('@id') -or
            -not [uri]::TryCreate([string]$entry['@id'], [UriKind]::Absolute, [ref]$uri) -or
            $uri.Scheme -cne 'https' -or $uri.Host -ine 'api.nuget.org' -or -not $uri.IsDefaultPort -or
            $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $uri.AbsolutePath -notmatch '^/v3-vulnerabilities/[^\\]+\.json$' -or
            -not $entry.Contains('@updated') -or -not [DateTimeOffset]::TryParse([string]$entry['@updated'], [ref]$updated)) {
            throw 'Untrusted/malformed advisory index entry; page not requested.'
        }
        $page = Get-CurrentAdvisories $uri.AbsoluteUri ("page-$pageNumber.json")
        $pageNumber++
        $isBase = $entry['@name'] -eq 'base'
        $records += Assert-AdvisoryPage $page $isBase
        if ($isBase) { $baseSeen = $true }
        foreach ($package in $packages.Values) {
            if (-not $page.Contains($package.id)) { continue }
            $advisories = $page[$package.id]
            if ($advisories -isnot [array] -or $advisories.Count -eq 0) { throw "Malformed/empty advisory entries for $($package.id)." }
            foreach ($advisory in $advisories) {
                $range = [NuGet.Versioning.VersionRange]::Parse($advisory.versions)
                if ($range.Satisfies([NuGet.Versioning.NuGetVersion]::Parse($package.version))) {
                    $known = $advisory.url -match 'GHSA-(mggc-4xg6-vcxf|q939-rpr3-3284)(?:$|[/?#])'
                    $blocking = $known -or $advisory.severity -ge 2
                    $findings.Add(@{ package = $package.id; version = $package.version; severity = $advisory.severity; url = $advisory.url; blocking = $blocking })
                    Write-Host "SSH.NET subtree advisory: $($package.id) $($package.version), severity=$($advisory.severity), blocking=$blocking, $($advisory.url)"
                }
            }
        }
    }
    if (-not $baseSeen -or $records -eq 0) { throw 'Empty/missing base dataset cannot establish current security evidence.' }
    $blockingCount = @($findings | Where-Object blocking).Count
    @{ retrievedAt = [DateTime]::UtcNow.ToString('o'); source = $indexUri; sdk = $sdk.version;
        packages = @($packages.Values); findings = @($findings.ToArray()); blocking = $blockingCount; advisoryRecords = $records } |
        ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $scratch 'evidence.json')
    Write-Host "SSH.NET resolved 2026.0.0; subtree packages=$($packages.Count), applicable=$($findings.Count), blocking=$blockingCount."
    if ($blockingCount) { throw 'Known or high/critical SSH.NET-subtree advisories remain.' }
    Write-Host 'PASS: narrow SSH.NET audit; broader security/runtime verification remains incomplete.'
}
catch {
    $failed = $true
    Write-Host "FAIL: SSH.NET audit - $($_.Exception.Message)"
    if ($scratch) { $_ | Out-String | Set-Content -LiteralPath (Join-Path $scratch 'failure.txt') }
}
finally {
    $env:DOTNET_CLI_HOME = $previousHome
    $env:NUGET_HTTP_CACHE_PATH = $previousCache
    if ($pushed) { Pop-Location }
}
if ($failed) { exit 1 }
exit 0
