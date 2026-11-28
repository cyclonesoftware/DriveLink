# Repair only explicitly selected maintained C# files.
[CmdletBinding()]
param([string[]] $Path = @())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'csharp-style-lib.ps1')
$code = Invoke-CSharpStyle -Root (Split-Path $PSScriptRoot -Parent) -Fix -Path $Path
exit $code
