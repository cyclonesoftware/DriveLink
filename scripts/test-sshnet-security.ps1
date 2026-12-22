# Independent acceptance for docs/specs/sshnet-security-remediation.md.
# Fake native/HTTP dependencies operate only in child PowerShell and disposable paths.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$scratch = Join-Path $root ('.dotnet-home/sshnet acceptance ' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch -Force
$results = [Collections.Generic.List[object]]::new()
function Assert-True([bool] $Condition, [string] $Reason) { if (-not $Condition) { throw $Reason } }
function Case([string] $Name, [scriptblock] $Action) {
    try { & $Action; $results.Add(@{Name=$Name;Passed=$true;Detail=''}); Write-Host "PASS: $Name" }
    catch { $results.Add(@{Name=$Name;Passed=$false;Detail=$_.Exception.Message}); Write-Host "FAIL: $Name - $($_.Exception.Message)" }
}
function Write-File([string] $Path, [string] $Value) {
    $null = New-Item -ItemType Directory -Path (Split-Path $Path) -Force
    [IO.File]::WriteAllText($Path, $Value)
}
Case 'Reviewed dependency and SDK/VSTest contracts are current' {
    [xml]$project = Get-Content (Join-Path $root 'DriveLink.csproj') -Raw
    Assert-True ($project.Project.PropertyGroup.TargetFramework -contains 'net10.0-windows') 'App target changed.'
    $package = $project.SelectSingleNode('/Project/ItemGroup/PackageReference[@Include="SSH.NET"]')
    Assert-True ($package.GetAttribute('Version') -ceq '2026.0.0') 'Expected patched SSH.NET 2026.0.0.'
    $pin = Get-Content (Join-Path $root 'global.json') -Raw | ConvertFrom-Json
    Assert-True ($pin.sdk.version -ceq '10.0.405' -and $pin.sdk.rollForward -ceq 'latestFeature' -and $pin.sdk.allowPrerelease -eq $false) 'Reviewed SDK pin changed.'
    [xml]$test = Get-Content (Join-Path $root 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj') -Raw
    Assert-True ($test.Project.PropertyGroup.TargetFramework -contains 'net10.0-windows') 'Test target changed.'
    Assert-True ($test.Project.PropertyGroup.UseMicrosoftTestingPlatformRunner -contains 'false') 'VSTest contract changed.'
    Assert-True ($test.Project.PropertyGroup.IsTestingPlatformApplication -contains 'false') 'VSTest opt-out changed.'
}
Case 'Tested policy is consumed by mount connection owner and diagnostic callbacks' {
    # ADR 0002: every mount connection is opened by one factory and verified by one owner callback.
    $owner = Get-Content (Join-Path $root 'Services/SftpConnectionOwner.cs') -Raw
    $factory = Get-Content (Join-Path $root 'Services/SshNetSftpConnection.cs') -Raw
    $diagnostic = Get-Content (Join-Path $root 'Services/ConnectionTestService.cs') -Raw
    Assert-True ($owner -match 'HostKeyPolicy\.Evaluate\(' -and $diagnostic -match 'HostKeyPolicy\.Evaluate\(') 'Production callbacks do not consume the tested decision policy.'
    foreach ($source in @($owner, $diagnostic)) {
        $binding = [regex]::Match($source, '\b(?:var|HostKeyDecision)\s+(?<decision>\w+)\s*=\s*HostKeyPolicy\.Evaluate\(')
        Assert-True $binding.Success 'No production binding of the tested policy result.'
        $decision = [regex]::Escape($binding.Groups['decision'].Value)
        Assert-True ($source -match ('e\.CanTrust\s*=\s*' + $decision + '\.CanTrust')) 'Callback does not apply the tested policy result to CanTrust.'
    }
    Assert-True ($owner -match '_verifyHostKey\s*=\s*VerifyHostKey\s*;' -and $owner -match '_factory\.Connect\([^;]*_verifyHostKey') 'Connection owner no longer hands its verification callback to every connection attempt.'
    Assert-True (([regex]::Matches($factory, 'HostKeyReceived\s*\+=')).Count -eq 1 -and $factory -match 'HostKeyReceived\s*\+=\s*verifyHostKey\s*;') 'Factory verification attachment changed; inspect all client factories.'
    Assert-True ($factory -match 'ArgumentNullException\.ThrowIfNull\(\s*verifyHostKey\s*\)') 'Factory must refuse to connect without a host-key callback.'
    $clientSources = @(Get-ChildItem (Join-Path $root 'Services'), (Join-Path $root 'ViewModels'), (Join-Path $root 'Helpers'), (Join-Path $root 'Models') -Filter '*.cs' -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { (Get-Content $_.FullName -Raw) -match '\bnew\s+(?:Renci\.SshNet\.)?SftpClient\s*\(' } | ForEach-Object { $_.Name } | Sort-Object)
    Assert-True (($clientSources -join ',') -ceq 'ConnectionTestService.cs,SshNetSftpConnection.cs') "SFTP clients created outside the reviewed factory and diagnostic: $($clientSources -join ', ')."
    $factories = @(Get-ChildItem (Join-Path $root 'Services') -Filter '*.cs' -File | Where-Object { (Get-Content $_.FullName -Raw) -match ':\s*ISftpConnectionFactory\b' })
    Assert-True ($factories.Count -eq 1 -and $factories[0].Name -ceq 'SshNetSftpConnection.cs') 'Unexpected production connection factory; inspect its host-key handling.'
    Assert-True ($owner -match 'e\.CanTrust\s*=' -and $diagnostic -match 'e\.CanTrust\s*=') 'Decision is not applied to SSH.NET trust callbacks.'
    Assert-True ($owner -match '_profile\.HostKeyFingerprint\s*=' -and $owner -match 'IsFirstUse') 'Mount first-use persistence semantics need review.'
    Assert-True ($diagnostic -notmatch 'profile\.HostKeyFingerprint\s*=') 'Diagnostic path must not overwrite stored trust.'
}
Case 'Current production transport remains SFTP without direct SCP/shell fallback' {
    $sources = @(Get-ChildItem (Join-Path $root 'Services') -Filter '*.cs' -File | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n"
    Assert-True ($sources -match 'new SftpClient\(') 'SFTP transport not found.'
    Assert-True ($sources -notmatch '\bnew\s+(?:Renci\.SshNet\.)?(ScpClient|SshClient)\s*\(') 'Direct SCP/shell client introduced; this is not authorized by remediation.'
}
$wrapper = Join-Path $PSScriptRoot 'check-sshnet-security.ps1'
Case 'Portable audit public entry point exists' { Assert-True (Test-Path -LiteralPath $wrapper -PathType Leaf) 'Missing planned public interface scripts/check-sshnet-security.ps1.' }

if (Test-Path -LiteralPath $wrapper -PathType Leaf) {
    $runner = Join-Path $scratch 'invoke-fixture.ps1'
    Write-File $runner @'
$ErrorActionPreference = 'Stop'
function Add-Call($Kind, $Value) {
    @{kind=$Kind;value=$Value;cache=$env:NUGET_HTTP_CACHE_PATH;home=$env:DOTNET_CLI_HOME} | ConvertTo-Json -Compress -Depth 8 | Add-Content $env:SSHNET_FIXTURE_CALLS
}
function global:dotnet {
    $argv = @($args)
    Add-Call 'dotnet' $argv
    $global:LASTEXITCODE = 0
    if ($argv -contains '--version') { '10.0.405'; return }
    if ($argv -contains '--list-sdks') { '10.0.405 [' + (Join-Path $env:SSHNET_FIXTURE_SDK 'sdk') + ']'; return }
    if ($argv -contains '--list-runtimes') {
        'Microsoft.NETCore.App 10.0.16 [' + (Join-Path $env:SSHNET_FIXTURE_SDK 'shared/Microsoft.NETCore.App') + ']'
        'Microsoft.WindowsDesktop.App 10.0.16 [' + (Join-Path $env:SSHNET_FIXTURE_SDK 'shared/Microsoft.WindowsDesktop.App') + ']'
        return
    }
    if ($argv -contains '--info') { ".NET SDK:`n Version: 10.0.405`n Base Path: $(Join-Path $env:SSHNET_FIXTURE_SDK 'sdk/10.0.405')`nHost:`n Version: 10.0.16"; return }
    if ($env:SSHNET_FIXTURE_SCENARIO -eq 'native-failure') { $global:LASTEXITCODE=23; 'SYNTHETIC native failure'; return }
    if ($argv -contains 'restore') { 'SYNTHETIC successful current restore'; return }
    Get-Content (Join-Path $env:SSHNET_FIXTURE_APP 'audit-list.json') -Raw
}
function Get-Response([string] $Uri) {
    Add-Call 'http' $Uri
    $scenario = $env:SSHNET_FIXTURE_SCENARIO
    if ($scenario -in @('source-unavailable','stale-cache')) { throw 'SYNTHETIC source unavailable; old cached evidence must not pass' }
    if ($scenario -eq 'malformed') { return '{ malformed' }
    if ($Uri -match '/index\.json(?:\?.*)?$') {
        if ($scenario -eq 'empty-index') { return '[]' }
        $url = if ($scenario -eq 'unsafe-source') { 'file:///SYNTHETIC-private-path' } else { 'https://api.nuget.org/v3-vulnerabilities/2026.11.04.06.43.25/vulnerability.base.json' }
        return (@(@{'@name'='base';'@id'=$url;'@updated'=[DateTime]::UtcNow.ToString('o')}) | ConvertTo-Json -AsArray)
    }
    if ($Uri -notmatch '^https://api\.nuget\.org/v3-vulnerabilities/') { throw 'Fixture refuses non-official advisory page URI.' }
    if ($scenario -eq 'empty-page') { return '' }
    $range = if ($scenario -eq 'invalid-range') { 'not-a-version-range' } else { '(,2026.0.0)' }
    $page = @{'ssh.net'=@(@{url='https://github.com/advisories/GHSA-mggc-4xg6-vcxf';severity=2;versions=$range},@{url='https://github.com/advisories/GHSA-q939-rpr3-3284';severity=2;versions='(,2025.1.0]'})}
    if ($scenario -eq 'critical-current-root') { $page['ssh.net'] += @{url='https://github.com/advisories/GHSA-synthetic-future';severity=3;versions='[2026.0.0,)'} }
    if ($scenario -eq 'critical-transitive') { $page['bouncycastle.cryptography']=@(@{url='https://github.com/advisories/GHSA-synthetic-fixture';severity=3;versions='(,3.0.0)'}) }
    if ($scenario -eq 'moderate-transitive') { $page['bouncycastle.cryptography']=@(@{url='https://github.com/advisories/GHSA-synthetic-fixture';severity=1;versions='(,3.0.0)'}) }
    if ($scenario -eq 'unrelated-critical') { $page['unrelated.synthetic']=@(@{url='https://github.com/advisories/GHSA-synthetic-fixture';severity=3;versions='(,3.0.0)'}) }
    $page | ConvertTo-Json -Depth 8
}
function global:Invoke-WebRequest {
    param([string]$Uri, [string]$OutFile, $Headers, $Method, $TimeoutSec, [switch]$UseBasicParsing, [switch]$PassThru)
    $body=Get-Response $Uri
    if ($OutFile) { [IO.File]::WriteAllText($OutFile,$body); if (-not $PassThru) { return } }
    [pscustomobject]@{Content=$body;StatusCode=200;Headers=@{Date=[DateTime]::UtcNow.ToString('r')};RawContent=$body}
}
function global:Invoke-RestMethod {
    param([string]$Uri, [string]$OutFile, $Headers, $Method, $TimeoutSec)
    $body=Get-Response $Uri
    if ($OutFile) { [IO.File]::WriteAllText($OutFile,$body); return }
    $body | ConvertFrom-Json
}
& (Join-Path $env:SSHNET_FIXTURE_APP 'scripts/check-sshnet-security.ps1')
exit $LASTEXITCODE
'@
    $pwsh = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
    function Invoke-Fixture([string] $Scenario) {
        $app = Join-Path $scratch ($Scenario + ' standalone app')
        $null = New-Item -ItemType Directory -Path (Join-Path $app 'scripts') -Force
        Get-ChildItem $PSScriptRoot -File | Where-Object Name -notlike 'test-*' | Copy-Item -Destination (Join-Path $app 'scripts')
        Write-File (Join-Path $app 'global.json') '{"sdk":{"version":"10.0.405","rollForward":"latestFeature","allowPrerelease":false}}'
        $version = if ($Scenario -eq 'vulnerable') { '2025.1.0' } else { '2026.0.0' }
        Write-File (Join-Path $app 'DriveLink.csproj') ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-windows</TargetFramework><RuntimeIdentifier>win-x64</RuntimeIdentifier></PropertyGroup><ItemGroup><PackageReference Include="SSH.NET" Version="'+$version+'" /></ItemGroup></Project>')
        Write-File (Join-Path $app 'tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj') '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-windows</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../../DriveLink.csproj" /></ItemGroup></Project>'
        $resolved = if ($Scenario -eq 'graph-mismatch') { '2025.1.0' } else { $version }
        $packages = @{}
        $packages['SSH.NET/'+$resolved] = @{type='package';dependencies=@{'BouncyCastle.Cryptography'='2.6.2'}}
        $packages['BouncyCastle.Cryptography/2.6.2'] = @{type='package'}
        $assets = @{version=3;targets=@{'net10.0-windows7.0'=$packages;'net10.0-windows7.0/win-x64'=$packages};libraries=@{};project=@{restore=@{projectPath=(Join-Path $app 'DriveLink.csproj')};frameworks=@{'net10.0-windows7.0'=@{dependencies=@{'SSH.NET'=@{target='Package';version='['+$version+', )'}}}}}}
        foreach ($name in $packages.Keys) { $assets.libraries[$name]=@{type='package'} }
        foreach ($directory in @('obj','tests/DriveLink.Import.Tests/obj')) {
            Write-File (Join-Path $app "$directory/project.assets.json") ($assets | ConvertTo-Json -Depth 12)
        }
        $audit = @{version=1;sources=@('https://api.nuget.org/v3/index.json');projects=@(@{path=(Join-Path $app 'DriveLink.csproj');frameworks=@(@{framework='net10.0-windows7.0';topLevelPackages=@(@{id='SSH.NET';requestedVersion=$version;resolvedVersion=$resolved});transitivePackages=@(@{id='BouncyCastle.Cryptography';resolvedVersion='2.6.2'})})})}
        Write-File (Join-Path $app 'audit-list.json') ($audit | ConvertTo-Json -Depth 12)
        if ($Scenario -eq 'missing-config') { Remove-Item -LiteralPath (Join-Path $app 'global.json') }
        if ($Scenario -eq 'missing-graph') { Remove-Item -LiteralPath (Join-Path $app 'obj/project.assets.json') }
        if ($Scenario -eq 'stale-cache') { Write-File (Join-Path $app '.dotnet-home/sshnet-security/previous/evidence.json') '{"passed":true,"retrievedAt":"2000-01-01T00:00:00Z"}' }
        $calls = Join-Path $scratch "$Scenario.calls.jsonl"
        Write-File $calls ''
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $pwsh
        $start.WorkingDirectory = $scratch
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($argument in @('-NoProfile','-NonInteractive','-File',$runner)) { $start.ArgumentList.Add($argument) }
        $start.Environment['SSHNET_FIXTURE_APP']=$app
        $localSdk = Join-Path $root '.dotnet-home/dotnet/10.0.405'
        if (-not (Test-Path -LiteralPath $localSdk)) { $localSdk = Split-Path (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source }
        $start.Environment['SSHNET_FIXTURE_SDK']=$localSdk
        $start.Environment['SSHNET_FIXTURE_SCENARIO']=$Scenario
        $start.Environment['SSHNET_FIXTURE_CALLS']=$calls
        $start.Environment['DOTNET_CLI_HOME']=Join-Path $scratch 'caller cli home'
        $process=[Diagnostics.Process]::Start($start)
        $stdout=$process.StandardOutput.ReadToEndAsync()
        $stderr=$process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) { $process.Kill($true); throw "Synthetic fixture timeout: $Scenario" }
        $output=$stdout.GetAwaiter().GetResult()+$stderr.GetAwaiter().GetResult()
        Write-File (Join-Path $scratch "$Scenario.output.txt") $output
        $records=@(Get-Content $calls | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
        [pscustomobject]@{ExitCode=$process.ExitCode;Output=$output;Calls=$records;Root=$app}
    }
    $positive = Invoke-Fixture 'clean'
    Case 'Patched graph and currently retrieved applicable advisory data pass only narrow audit' {
        Assert-True ($positive.ExitCode -eq 0) $positive.Output
        Assert-True (@($positive.Calls | Where-Object kind -eq 'http').Count -ge 2) 'No current index and page retrieval; cached quiet output is insufficient.'
        Assert-True (@($positive.Calls | Where-Object { $_.kind -eq 'dotnet' -and $_.value -contains 'restore' }).Count -ge 1) 'Current restore was not exercised.'
        Assert-True ($positive.Output -match '2026\.0\.0') 'Resolved patched package is not visible.'
        Assert-True (Test-Path (Join-Path $positive.Root '.dotnet-home')) 'Per-run evidence directory missing.'
    }
    foreach ($scenario in @('vulnerable','graph-mismatch','critical-current-root','critical-transitive','native-failure','source-unavailable','malformed','empty-index','empty-page','invalid-range','unsafe-source','missing-graph','stale-cache')) {
        Case "Narrow audit refuses $scenario without reporting clean" {
            $run=Invoke-Fixture $scenario
            Assert-True ($run.ExitCode -ne 0) $run.Output
            Assert-True (-not [string]::IsNullOrWhiteSpace($run.Output)) 'Failure lacks explanation.'
            if ($scenario -eq 'unsafe-source') {
                Assert-True (@($run.Calls | Where-Object { $_.kind -eq 'http' -and $_.value -like 'file:*' }).Count -eq 0) 'Untrusted source URL was dereferenced.'
            }
        }
    }
    Case 'Missing prerequisite configuration fails before tool or source access' {
        $run=Invoke-Fixture 'missing-config'
        Assert-True ($run.ExitCode -ne 0 -and $run.Calls.Count -eq 0) 'Missing configuration did not fail complete preflight.'
    }
    foreach ($scenario in @('moderate-transitive','unrelated-critical')) {
        Case "Narrow audit reports rather than silently expanding closure scope: $scenario" {
            $run=Invoke-Fixture $scenario
            Assert-True ($run.ExitCode -eq 0) $run.Output
            Assert-True (@($run.Calls | Where-Object kind -eq 'http').Count -ge 2) 'No fresh advisory retrieval.'
        }
    }
}
$results | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $scratch 'results.json')
$failed=@($results | Where-Object { -not $_.Passed }).Count
Write-Host "SSH.NET acceptance: total=$($results.Count) failed=$failed; artifacts=$scratch"
if ($failed) { exit 1 }
exit 0
