# Creates signing keys for, and signs, DriveLink managed configuration
# (docs/specs/signed-managed-configuration.md, OPS-1; deploy/README.md section 5).
#
#   pwsh -File scripts/sign-config.ps1 -NewKey -Out <folder>
#       Writes <folder>/signing-key.pem (private, keep it secret) and
#       <folder>/signing-key.pub.txt (the value for ConfigSigningKeys). Prints only the
#       public key and its key ID.
#
#   pwsh -File scripts/sign-config.ps1 -Sign -Config <file> -Key <pem> -Serial <n>
#       [-ExpiresInDays <n>] -Out <file>
#       Signs a configuration JSON (settings and connections) into a signed document.
#       -Serial must be higher than every serial published before.
#
# Uses only .NET cryptography in PowerShell 7. Never prints or logs the private key.
[CmdletBinding(DefaultParameterSetName = 'Sign')]
param(
    [Parameter(Mandatory, ParameterSetName = 'NewKey')]
    [switch] $NewKey,

    [Parameter(Mandatory, ParameterSetName = 'Sign')]
    [switch] $Sign,

    [Parameter(Mandatory, ParameterSetName = 'Sign')]
    [string] $Config,

    [Parameter(Mandatory, ParameterSetName = 'Sign')]
    [string] $Key,

    [Parameter(Mandatory, ParameterSetName = 'Sign')]
    [ValidateRange(0, [long]::MaxValue)]
    [long] $Serial,

    [Parameter(ParameterSetName = 'Sign')]
    [ValidateRange(1, 3650)]
    [int] $ExpiresInDays,

    [Parameter(Mandatory)]
    [string] $Out
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-KeyId([byte[]] $SubjectPublicKeyInfo) {
    $hash = [Security.Cryptography.SHA256]::HashData($SubjectPublicKeyInfo)
    [Convert]::ToHexStringLower($hash, 0, 8)
}

if ($NewKey) {
    $null = New-Item -ItemType Directory -Path $Out -Force
    $privatePath = Join-Path $Out 'signing-key.pem'
    $publicPath = Join-Path $Out 'signing-key.pub.txt'
    if ((Test-Path -LiteralPath $privatePath) -or (Test-Path -LiteralPath $publicPath)) {
        throw "A signing key already exists in '$Out'. Choose an empty folder; existing keys are never overwritten."
    }

    $ecdsa = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        [IO.File]::WriteAllText($privatePath, $ecdsa.ExportPkcs8PrivateKeyPem())
        $spki = $ecdsa.ExportSubjectPublicKeyInfo()
    }
    finally {
        $ecdsa.Dispose()
    }

    $public = [Convert]::ToBase64String($spki)
    [IO.File]::WriteAllText($publicPath, $public)
    Write-Host "Private key written to: $privatePath (keep it secret; it is not printed)"
    Write-Host "Key ID: $(Get-KeyId $spki)"
    Write-Host "Public key for ConfigSigningKeys:"
    Write-Output $public
    exit 0
}

# Sign
$configText = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $Config))
$node = [Text.Json.Nodes.JsonNode]::Parse($configText)
if ($node -isnot [Text.Json.Nodes.JsonObject]) {
    throw "'$Config' must contain a JSON object with the configuration settings and connections."
}

# The script sets serial, issuedUtc and expiresUtc. configUrl is ignored by DriveLink
# (only the administrator's registry setting chooses the source), so it is dropped.
$existingNames = @($node | ForEach-Object { $_.Key })
foreach ($existing in $existingNames) {
    if (@('serial', 'issuedUtc', 'expiresUtc', 'configUrl') -contains $existing) {
        $null = $node.Remove($existing)
    }
}

$now = [DateTimeOffset]::UtcNow
$node['serial'] = [Text.Json.Nodes.JsonValue]::Create($Serial)
$node['issuedUtc'] = [Text.Json.Nodes.JsonValue]::Create($now.ToString('o'))
if ($PSBoundParameters.ContainsKey('ExpiresInDays')) {
    $node['expiresUtc'] = [Text.Json.Nodes.JsonValue]::Create($now.AddDays($ExpiresInDays).ToString('o'))
}

$options = [Text.Json.JsonSerializerOptions]::new()
$options.WriteIndented = $true
$payload = [Text.Encoding]::UTF8.GetBytes($node.ToJsonString($options))

$ecdsa = [Security.Cryptography.ECDsa]::Create()
try {
    $ecdsa.ImportFromPem([IO.File]::ReadAllText((Resolve-Path -LiteralPath $Key)))
    if ($ecdsa.KeySize -ne 256) {
        throw "'$Key' is not a P-256 key."
    }

    $spki = $ecdsa.ExportSubjectPublicKeyInfo()
    $signature = $ecdsa.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
}
finally {
    $ecdsa.Dispose()
}

$envelope = [ordered]@{
    format = 'drivelink-config/1'
    keyId = Get-KeyId $spki
    payload = [Convert]::ToBase64String($payload)
    signature = [Convert]::ToBase64String($signature)
}
$outDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($Out))
$null = New-Item -ItemType Directory -Path $outDirectory -Force
[IO.File]::WriteAllText([IO.Path]::GetFullPath($Out), ($envelope | ConvertTo-Json))
Write-Host "Signed serial $Serial with key $($envelope.keyId) to $Out"
exit 0
