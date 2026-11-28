# Read-only C# format and limited style lint; restore prerequisites separately.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'csharp-style-lib.ps1')
$code = Invoke-CSharpStyle -Root (Split-Path $PSScriptRoot -Parent)
exit $code
