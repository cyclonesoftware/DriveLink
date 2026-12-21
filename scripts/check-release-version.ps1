# Fails unless every version field agrees (README.md, Version sync) and, with -Tag,
# unless the tag is "v" followed by the DriveLink.csproj version. Read-only.
[CmdletBinding()]
param([string] $Tag, [string] $Root = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-Attribute([string] $File, [string] $Element) {
    ([xml](Get-Content -LiteralPath (Join-Path $Root $File) -Raw)).DocumentElement.$Element.Version
}
function Get-ProjectVersion([string] $File) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $Root $File) -Raw)
    $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
}

$version = Get-ProjectVersion 'DriveLink.csproj'
if ($version -cnotmatch '^20(\d{2})\.(\d{2})\.(\d{2})$') {
    throw "DriveLink.csproj version '$version' is not YYYY.MM.DD."
}
$expected = '{0}.{1}.{2}' -f [int]$Matches[1], [int]$Matches[2], [int]$Matches[3]
$found = [ordered]@{
    'Installer/Package.wxs' = Get-Attribute 'Installer/Package.wxs' 'Package'
    'Installer/Bundle.wxs' = Get-Attribute 'Installer/Bundle.wxs' 'Bundle'
    'Installer/DriveLink.Installer.wixproj' = Get-ProjectVersion 'Installer/DriveLink.Installer.wixproj'
    'Installer/DriveLink.Bundle.wixproj' = Get-ProjectVersion 'Installer/DriveLink.Bundle.wixproj'
}
$wrong = @($found.GetEnumerator() | Where-Object { $_.Value -cne $expected } |
        ForEach-Object { "$($_.Key) has $($_.Value)" })
if ($wrong.Count -gt 0) {
    throw "App version $version needs installer version ${expected}: $($wrong -join '; ')."
}
if ($Tag -and $Tag -cne "v$version") {
    throw "Tag '$Tag' does not match the app version; expected 'v$version'."
}
Write-Host "PASS: app $version, installer $expected$(if ($Tag) { ", tag $Tag" })."
