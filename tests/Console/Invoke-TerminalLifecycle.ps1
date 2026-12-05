<#
.SYNOPSIS
Runs the native console regression in a bounded, isolated PowerShell 7 process.
.DESCRIPTION
Creates a hidden Windows console so this check also runs from redirected CI hosts.
.PARAMETER ModulePath
Path to the built module manifest.
.PARAMETER IdleTimeoutSeconds
Idle timeout exercised by the child console.
.PARAMETER InputCase
Reader input scenarios to run in separate consoles.
.PARAMETER AcceptanceMode
Enter or Vi Ctrl+D acceptance to exercise in each console.
.EXAMPLE
./tests/Console/Invoke-TerminalLifecycle.ps1 -ModulePath ./output/StatusLine.psd1
.OUTPUTS
The JSON result path.
.NOTES
Requires Windows; child PowerShell always runs with -NoProfile.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ModulePath,
    [ValidateRange(2, 120)][int]$IdleTimeoutSeconds = 2,
    [ValidateSet('Typed', 'Empty', 'Wrapped')][string[]]$InputCase = @('Typed', 'Empty', 'Wrapped'),
    [ValidateSet('Enter', 'ViInsertCtrlD', 'ViCommandCtrlD')][string]$AcceptanceMode = 'Enter'
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The native console regression requires Windows.' }
$moduleFile = (Resolve-Path -LiteralPath $ModulePath).Path
$env:PSModulePath = [IO.Path]::GetFullPath("$PSScriptRoot/../../.tools/Modules") + [IO.Path]::PathSeparator + $env:PSModulePath
foreach ($scenario in $InputCase) {
    $resultFile = [IO.Path]::GetFullPath("$PSScriptRoot/../../artifacts/test-results/terminal-lifecycle-$scenario-$AcceptanceMode-$([guid]::NewGuid().ToString('N')).json")
    $arguments = @('-NoProfile', '-File', "`"$PSScriptRoot/Test-TerminalLifecycle.ps1`"", '-ModulePath', "`"$moduleFile`"", '-ResultPath', "`"$resultFile`"", '-IdleTimeoutSeconds', $IdleTimeoutSeconds, '-InputCase', $scenario, '-AcceptanceMode', $AcceptanceMode)
    $child = Start-Process -FilePath "$PSHOME/pwsh.exe" -ArgumentList $arguments -WindowStyle Hidden -PassThru
    try {
        if (-not $child.WaitForExit(($IdleTimeoutSeconds + 30) * 1000)) {
            $child.Kill()
            throw 'The isolated console regression timed out.'
        }
        if ($child.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resultFile)) {
            throw "The console regression failed (exit $($child.ExitCode)); result: $resultFile"
        }
        $result = Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json
        if ($result.Error) { throw $result.Error }
        $resultFile
    }
    finally { $child.Dispose() }
}
