# Acceptance fixtures for scripts/sign-config.ps1 (signed managed configuration, OPS-1).
# Disposable keys and files under ignored .dotnet-home/ only; no registry, network or app.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$script = Join-Path $PSScriptRoot 'sign-config.ps1'
$scratch = Join-Path $root ('.dotnet-home/sign-config acceptance ' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch -Force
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
function Invoke-SignConfig([string[]] $Arguments) {
    $output = & pwsh -NoProfile -File $script @Arguments *>&1 | Out-String
    [pscustomobject]@{ Code = $LASTEXITCODE; Output = $output }
}
function Test-Envelope([string] $EnvelopePath, [string] $PublicKey) {
    $envelope = Get-Content -LiteralPath $EnvelopePath -Raw | ConvertFrom-Json
    $spki = [Convert]::FromBase64String($PublicKey)
    $ecdsa = [Security.Cryptography.ECDsa]::Create()
    try {
        $ecdsa.ImportSubjectPublicKeyInfo($spki, [ref] 0)
        $ecdsa.VerifyData([Convert]::FromBase64String($envelope.payload), [Convert]::FromBase64String($envelope.signature),
            [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    }
    finally {
        $ecdsa.Dispose()
    }
}

$keys = Join-Path $scratch 'keys'
$newKey = Invoke-SignConfig @('-NewKey', '-Out', $keys)
$privatePath = Join-Path $keys 'signing-key.pem'
$publicKey = if (Test-Path (Join-Path $keys 'signing-key.pub.txt')) { (Get-Content (Join-Path $keys 'signing-key.pub.txt') -Raw).Trim() } else { '' }

Case 'New key writes a P-256 private key and prints only the public key' {
    Assert-True ($newKey.Code -eq 0) "NewKey failed: $($newKey.Output)"
    Assert-True (Test-Path -LiteralPath $privatePath) 'Private key file was not written.'
    $pem = Get-Content -LiteralPath $privatePath -Raw
    Assert-True ($pem -match 'BEGIN PRIVATE KEY') 'Private key is not PKCS#8 PEM.'
    Assert-True ($newKey.Output -cnotmatch 'BEGIN PRIVATE KEY') 'Private key appeared in the output.'
    $body = ($pem -replace '-----[^-]+-----', '' -replace '\s', '')
    Assert-True (-not $newKey.Output.Replace("`r", '').Replace("`n", '').Contains($body.Substring(0, 40))) 'Private key material appeared in the output.'
    Assert-True ($newKey.Output.Contains($publicKey)) 'Public key was not printed.'
    $ecdsa = [Security.Cryptography.ECDsa]::Create()
    $ecdsa.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($publicKey), [ref] 0)
    Assert-True ($ecdsa.KeySize -eq 256) 'Public key is not P-256.'
}
Case 'New key refuses to overwrite an existing key' {
    $before = Get-FileHash -LiteralPath $privatePath
    $again = Invoke-SignConfig @('-NewKey', '-Out', $keys)
    Assert-True ($again.Code -ne 0) 'Existing key was not protected.'
    Assert-True ((Get-FileHash -LiteralPath $privatePath).Hash -ceq $before.Hash) 'Existing key changed.'
}

$config = Join-Path $scratch 'config.json'
[IO.File]::WriteAllText($config, '{ "hideDotFiles": true, "configUrl": "https://elsewhere.invalid/x", "serial": 1, "connections": [ { "id": "synthetic-1", "displayName": "Synthetic", "host": "sftp.example.invalid" } ] }')
$signed = Join-Path $scratch 'signed.json'
$sign = Invoke-SignConfig @('-Sign', '-Config', $config, '-Key', $privatePath, '-Serial', '42', '-ExpiresInDays', '7', '-Out', $signed)

Case 'Sign produces a verifiable envelope with the expected key ID' {
    Assert-True ($sign.Code -eq 0) "Sign failed: $($sign.Output)"
    $envelope = Get-Content -LiteralPath $signed -Raw | ConvertFrom-Json
    Assert-True ($envelope.format -ceq 'drivelink-config/1') 'Wrong format.'
    $expectedId = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData([Convert]::FromBase64String($publicKey)), 0, 8)
    Assert-True ($envelope.keyId -ceq $expectedId) 'Key ID does not match the public key.'
    Assert-True (Test-Envelope $signed $publicKey) 'Signature does not verify with the public key.'
    Assert-True ($sign.Output -cnotmatch 'BEGIN PRIVATE KEY') 'Private key appeared in the output.'
}
Case 'Payload carries serial, issue and expiry times, and drops configUrl' {
    $envelope = Get-Content -LiteralPath $signed -Raw | ConvertFrom-Json
    $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($envelope.payload)) | ConvertFrom-Json
    Assert-True ($payload.serial -eq 42) 'Serial was not set from -Serial.'
    Assert-True ($null -ne $payload.issuedUtc) 'issuedUtc missing.'
    $expires = [DateTimeOffset]::Parse($payload.expiresUtc)
    Assert-True ([Math]::Abs(($expires - [DateTimeOffset]::UtcNow).TotalDays - 7) -lt 0.1) 'expiresUtc is not 7 days ahead.'
    Assert-True (-not ($payload.PSObject.Properties.Name -contains 'configUrl')) 'configUrl was kept.'
    Assert-True ($payload.connections[0].id -ceq 'synthetic-1' -and $payload.hideDotFiles -eq $true) 'Configuration content changed.'
}
Case 'Without -ExpiresInDays the document has no expiry' {
    $noExpiry = Join-Path $scratch 'no-expiry.json'
    $run = Invoke-SignConfig @('-Sign', '-Config', $config, '-Key', $privatePath, '-Serial', '43', '-Out', $noExpiry)
    Assert-True ($run.Code -eq 0) "Sign failed: $($run.Output)"
    $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((Get-Content $noExpiry -Raw | ConvertFrom-Json).payload)) | ConvertFrom-Json
    Assert-True (-not ($payload.PSObject.Properties.Name -contains 'expiresUtc')) 'expiresUtc set without -ExpiresInDays.'
}
Case 'A changed payload no longer verifies' {
    $envelope = Get-Content -LiteralPath $signed -Raw | ConvertFrom-Json
    $bytes = [Convert]::FromBase64String($envelope.payload)
    $bytes[10] = $bytes[10] -bxor 1
    $envelope.payload = [Convert]::ToBase64String($bytes)
    $tampered = Join-Path $scratch 'tampered.json'
    [IO.File]::WriteAllText($tampered, ($envelope | ConvertTo-Json))
    Assert-True (-not (Test-Envelope $tampered $publicKey)) 'Tampered payload still verified.'
}
Case 'Sign refuses a configuration that is not a JSON object' {
    $bad = Join-Path $scratch 'array.json'
    [IO.File]::WriteAllText($bad, '[1, 2]')
    $run = Invoke-SignConfig @('-Sign', '-Config', $bad, '-Key', $privatePath, '-Serial', '1', '-Out', (Join-Path $scratch 'bad-out.json'))
    Assert-True ($run.Code -ne 0) 'A non-object configuration was signed.'
}

$results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $scratch 'results.json')
$failed = @($results | Where-Object { -not $_.Passed }).Count
Write-Host "Sign-config acceptance: total=$($results.Count) failed=$failed; artifacts=$scratch"
if ($failed) { exit 1 }
exit 0
