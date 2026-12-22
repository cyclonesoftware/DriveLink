# Converts the repository LICENSE (plain ASCII text) to RTF for the installer licence pages.
# Hard-wrapped lines are joined so the text fits the narrow licence box; wording is unchanged.
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $OutFile)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = Join-Path (Split-Path $PSScriptRoot -Parent) 'LICENSE'
$OutFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
$text = [IO.File]::ReadAllText($source)
if ($text -match '[^\x09\x0A\x0D\x20-\x7E]') { throw 'LICENSE contains non-ASCII text, which this converter does not handle.' }

$lines = [Collections.Generic.List[string]]::new()
$inListItem = $false
$previousBlank = $true
foreach ($line in $text -split '\r?\n') {
    $blank = $line.Trim() -eq ''
    $listStart = $line -match '^\s+[a-z]\) '
    # An indented line starts a new line, unless it continues a lettered list item.
    $continues = -not $blank -and -not $previousBlank -and -not $listStart -and ($line -notmatch '^\s' -or $inListItem)
    if ($continues) { $lines[$lines.Count - 1] += ' ' + $line.Trim() }
    else { $lines.Add($line.Trim()); $inListItem = $listStart }
    $previousBlank = $blank
}

$body = $lines | ForEach-Object { ($_ -replace '([\\{}])', '\$1') + '\par' }
$rtf = "{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fswiss Tahoma;}}\f0\fs16`r`n" + ($body -join "`r`n") + "`r`n}`r`n"
$null = New-Item -ItemType Directory -Force -Path (Split-Path $OutFile -Parent)
[IO.File]::WriteAllText($OutFile, $rtf, [Text.Encoding]::ASCII)
