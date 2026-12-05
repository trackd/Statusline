<#
.SYNOPSIS
Checks actual console cells for prediction debris after prompt redraws.
.DESCRIPTION
Starts an isolated hidden Windows console, seeds ten history suggestions, and
checks acceptance, cancellation, resizing, wrapping, and the next prompt.
Read input is never executed and history is never saved.
.PARAMETER ModulePath
Path to the built module manifest.
.PARAMETER ResultPath
Path to write console snapshots and scenario results.
.PARAMETER Child
Runs the console worker rather than starting it.
.EXAMPLE
./tests/Console/Test-PredictionLifecycle.ps1 -ModulePath ./output/StatusLine.psd1
.OUTPUTS
The JSON result path.
.NOTES
Uses public PSReadLine APIs and test-only native console input/output adapters.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'This fixture deliberately exercises native console prompt output.')]
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ModulePath,
    [string]$ResultPath = "$PSScriptRoot/../../artifacts/test-results/prediction-lifecycle-$([guid]::NewGuid().ToString('N')).json",
    [switch]$Child
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Prediction console checks require Windows.' }
$moduleFile = (Resolve-Path -LiteralPath $ModulePath).Path
$ResultPath = [IO.Path]::GetFullPath($ResultPath)
$env:PSModulePath = [IO.Path]::GetFullPath("$PSScriptRoot/../../.tools/Modules") + [IO.Path]::PathSeparator + $env:PSModulePath
if (-not $Child.IsPresent) {
    $arguments = @('-NoProfile', '-File', "`"$PSCommandPath`"", '-Child', '-ModulePath', "`"$moduleFile`"", '-ResultPath', "`"$ResultPath`"")
    $worker = Start-Process -FilePath "$PSHOME/pwsh.exe" -ArgumentList $arguments -WindowStyle Hidden -PassThru
    try {
        if (-not $worker.WaitForExit(60000)) { $worker.Kill(); throw "Prediction console check timed out: $ResultPath" }
        if (-not (Test-Path -LiteralPath $ResultPath)) { throw "Prediction console worker failed (exit $($worker.ExitCode))." }
        $report = Get-Content -LiteralPath $ResultPath -Raw | ConvertFrom-Json
        if ($worker.ExitCode -ne 0 -or $report.Error) { throw "Prediction console check failed: $($report.Error); $ResultPath" }
        $ResultPath
    }
    finally { $worker.Dispose() }
    return
}
if ([Console]::IsInputRedirected -or [Console]::IsOutputRedirected) { throw 'The worker requires native console handles.' }
Import-Module PSReadLine -MinimumVersion 2.4.5
Set-PSReadLineOption -EditMode Windows -HistorySaveStyle SaveNothing -PredictionSource None
# Exercise the same native copy-or-cancel function without sending a process-level Ctrl+C to the driver.
Set-PSReadLineKeyHandler -Chord Ctrl+g -Function CopyOrCancelLine
Import-Module -Name $moduleFile
Add-Type -Path "$PSScriptRoot/ConsoleProbe.cs"
$null = New-Item -ItemType Directory -Path (Split-Path $ResultPath) -Force
[Console]::SetWindowSize([Math]::Min(100, [Console]::WindowWidth), [Math]::Min(30, [Console]::WindowHeight))
[Console]::SetBufferSize(100, 30)
[Console]::SetWindowSize(100, 30)
# Initialize PSReadLine before using its public in-memory history API.
[ConsoleProbe]::Type("`r")
$null = PSConsoleHostReadLine
$results = [Collections.Generic.List[object]]::new()
$failure = $null
$cases = @(
    @{ Name = 'selected list acceptance'; Selected = $true }
    @{ Name = 'unselected list acceptance' }
    @{ Name = 'selected list cancellation'; Selected = $true; Cancel = $true }
    @{ Name = 'selected list resize'; Selected = $true; Resize = $true }
    @{ Name = 'selected list resize with middle cursor'; Selected = $true; Resize = $true; Middle = $true }
    @{ Name = 'wrapped selected list acceptance'; Selected = $true; Wrapped = $true }
    @{ Name = 'wrapped selected list cancellation'; Selected = $true; Wrapped = $true; Cancel = $true }
    @{ Name = 'inline prediction acceptance'; Inline = $true }
    @{ Name = 'shorter transient symbol'; Selected = $true; Symbol = 'full> ' }
    @{ Name = 'longer transient symbol'; Selected = $true; TransientSymbol = 'compact> ' }
    @{ Name = 'selected list near bottom of viewport'; Selected = $true; Bottom = $true }
)
try {
    foreach ($case in $cases) {
        [pscustomobject]@{ CurrentCase = $case.Name; Results = $results; Error = $null } | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $ResultPath
        [Microsoft.PowerShell.PSConsoleReadLine]::ClearHistory()
        for ($index = 1; $index -le 10; $index++) {
            $candidate = "ipmo .\output\module-$index.psd1"
            if ($case.Wrapped) { $candidate += " -ArgumentList '" + ('x' * 160) + "'" }
            [Microsoft.PowerShell.PSConsoleReadLine]::AddToHistory($candidate)
        }
        $expected = if ($case.Cancel) { '' } elseif ($case.Selected) { $candidate } else { 'ipmo' }
        Set-PSReadLineOption -PredictionSource History -PredictionViewStyle $(if ($case.Inline) { 'InlineView' } else { 'ListView' })
        $symbol = if ($case.Symbol) { $case.Symbol } else { '> ' }
        $transientSymbol = if ($case.TransientSymbol) { $case.TransientSymbol } else { '> ' }
        Enable-Prompt -Left @([StatusLine.BlockSnapshots]::Create('CONTEXT')) -Right @() -Rows 2 -Symbol $symbol -TransientSymbol $transientSymbol -Transient -ShellIntegration None
        [Console]::Clear()
        [Console]::WriteLine('PRESERVED OUTPUT')
        if ($case.Bottom) { [Console]::SetCursorPosition(0, 25) }
        $timer = [Timers.Timer]::new(300)
        $state = [pscustomobject]@{ Phase = 0; Timer = $timer; Case = $case; Error = $null; Before = @(); AfterResize = @(); Text = ''; Cursor = 0 }
        $subscription = 'StatusLine.Test.Prediction.' + [guid]::NewGuid().ToString('N')
        $null = Register-ObjectEvent -InputObject $timer -EventName Elapsed -SourceIdentifier $subscription -MessageData $state -Action {
            $probe = $event.MessageData
            try {
                $probe.Phase++
                switch ($probe.Phase) {
                    1 { [ConsoleProbe]::Type('ipmo') }
                    3 {
                        $probe.Before = [ConsoleProbe]::ReadRows(100, 30)
                        if ($probe.Case.Selected) { [Microsoft.PowerShell.PSConsoleReadLine]::NextSuggestion() }
                        if ($probe.Case.Middle) { [Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition(2) }
                    }
                    4 {
                        if ($probe.Case.Resize) { [Console]::SetBufferSize(120, 30); [Console]::SetWindowSize(120, 30) }
                    }
                    6 {
                        if ($probe.Case.Resize) { [Console]::SetWindowSize(100, 30); [Console]::SetBufferSize(100, 30) }
                    }
                    9 {
                        $probe.AfterResize = [ConsoleProbe]::ReadRows(100, 30)
                        $text = ''; $cursor = 0
                        [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$text, [ref]$cursor)
                        $probe.Text = $text; $probe.Cursor = $cursor
                        $probe.Timer.Stop()
                        [ConsoleProbe]::Type($(if ($probe.Case.Cancel) { [string][char]7 } else { "`r" }))
                    }
                }
            }
            catch { $probe.Error = $_.ToString(); $probe.Timer.Stop(); [Microsoft.PowerShell.PSConsoleReadLine]::CancelLine() }
        }
        try {
            [Console]::Write((& prompt)); $timer.Start()
            $line = PSConsoleHostReadLine
            $accepted = [ConsoleProbe]::ReadRows(100, 30)
            $end = [Console]::GetCursorPosition()
            if ($case.Cancel) { [Console]::WriteLine() }
            [Console]::Write((& prompt))
            $next = [ConsoleProbe]::ReadRows(100, 30)
            $inputRow = [Console]::GetCursorPosition().Item2
            $results.Add([pscustomobject]@{ Case = $case.Name; Before = $state.Before; AfterResize = $state.AfterResize; Accepted = $accepted; Next = $next; Line = $line })
            if ($state.Error) { throw $state.Error }
            if (($state.Before -join "`n") -notmatch $(if ($case.Inline) { 'module-10' } else { '\[History\]' })) { throw 'The prediction was never displayed.' }
            if ($state.Text -cne $(if ($case.Selected) { $candidate } else { 'ipmo' })) { throw 'Prediction selection or resize changed the input.' }
            if ($case.Middle -and $state.Cursor -ne 2) { throw 'Resizing moved the editing cursor.' }
            if ($case.Resize) {
                $visible = @($state.AfterResize | Where-Object { $_ -match '\S' })
                if ($visible.Count -ne 3 -or $visible[1] -notmatch 'CONTEXT' -or $visible[2] -cne "> $candidate") {
                    throw 'Resize left stale prompt or prediction cells.'
                }
            }
            if (-not $case.Bottom -and ($accepted[0] -cne 'PRESERVED OUTPUT' -or $next[0] -cne 'PRESERVED OUTPUT')) {
                throw 'Prompt cleanup erased earlier command output.'
            }
            if ($line -cne $expected) { throw "Wrong returned input: '$line'" }
            if ($case.Symbol -or $case.TransientSymbol) {
                if ($accepted[1] -cne ($transientSymbol + $candidate)) { throw 'Transient redraw damaged the accepted command.' }
            }
            $firstBlank = $end.Item2 + $(if ($case.Cancel) { 1 } else { 0 })
            if (@($accepted | Select-Object -Skip $firstBlank | Where-Object { $_ -match '\S' }).Count) { throw 'Acceptance/cancellation left input or prediction cells below the completed line.' }
            if ($next[$inputRow] -cne $symbol.TrimEnd()) { throw "Prediction text leaked into the next input row: '$($next[$inputRow])'" }
            if (@($next | Select-Object -Skip ($inputRow + 1) | Where-Object { $_ -match '\S' }).Count) { throw 'Prediction debris remained below the next prompt.' }
            if ([StatusLine.PromptSession]::LastRedrawIssue) { throw [StatusLine.PromptSession]::LastRedrawIssue }
            if ((Get-PSReadLineOption).PredictionSource -ne 'History' -or (Get-PSReadLineOption).PredictionViewStyle -ne $(if ($case.Inline) { 'InlineView' } else { 'ListView' })) { throw 'Prediction settings changed.' }
        }
        catch { throw "$($case.Name): $_" }
        finally { $timer.Dispose(); Unregister-Event -SourceIdentifier $subscription; Disable-Prompt }
    }
}
catch { $failure = $_.ToString(); throw }
finally { [pscustomobject]@{ Results = $results; Error = $failure } | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $ResultPath }
