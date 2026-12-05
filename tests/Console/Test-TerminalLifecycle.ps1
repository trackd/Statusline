<#
.SYNOPSIS
Checks reader-time refresh and real console resizing in an isolated Windows console.
.DESCRIPTION
Run in a fresh pwsh -NoProfile process with native console handles. Input is injected
into this process only and returned by the reader without executing it.
.PARAMETER ModulePath
Path to the built StatusLine manifest.
.PARAMETER ResultPath
Path for the JSON observations and assertions.
.PARAMETER IdleTimeoutSeconds
Use 60 for the release soak; the default keeps the regression check short.
.PARAMETER InputCase
Exercises typed, empty, or wrapped input through each resize.
.PARAMETER AcceptanceMode
Exercises Enter or Vi Ctrl+D acceptance after resizing.
.EXAMPLE
pwsh -NoProfile -File ./tests/Console/Test-TerminalLifecycle.ps1 -ModulePath ./output/StatusLine.psd1
.OUTPUTS
Writes a JSON result file and throws on a failed assertion.
.NOTES
Requires Windows and PSReadLine 2.4 or newer. Does not use private PSReadLine members.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'This fixture deliberately exercises native console prompt output.')]
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ModulePath,
    [string]$ResultPath = "$PSScriptRoot/../../artifacts/test-results/terminal-lifecycle.json",
    [ValidateRange(2, 120)][int]$IdleTimeoutSeconds = 2,
    [ValidateSet('Typed', 'Empty', 'Wrapped')][string]$InputCase = 'Typed',
    [ValidateSet('Enter', 'ViInsertCtrlD', 'ViCommandCtrlD')][string]$AcceptanceMode = 'Enter'
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Console]::IsInputRedirected -or [Console]::IsOutputRedirected) {
    throw 'This regression check requires a fresh Windows process with native console handles.'
}
Import-Module PSReadLine -MinimumVersion 2.4.5
Set-PSReadLineOption -HistorySaveStyle SaveNothing -PredictionSource None
Set-PSReadLineOption -EditMode $(if ($AcceptanceMode -eq 'Enter') { 'Windows' } else { 'Vi' })
$expectExit = $InputCase -eq 'Empty' -and $AcceptanceMode -ne 'Enter'
Import-Module -Name (Resolve-Path -LiteralPath $ModulePath).Path
Add-Type -Path "$PSScriptRoot/ConsoleProbe.cs"
# Before any prompt/updater captures geometry, the one-shot API must use native width.
if ([Console]::WindowWidth -gt 100) { [Console]::SetWindowSize(100, [Console]::WindowHeight) }
[Console]::SetBufferSize(100, [Console]::WindowHeight)
[Console]::SetWindowSize(100, [Console]::WindowHeight)
$inputText = switch ($InputCase) { 'Empty' { '' } 'Wrapped' { "'" + ('x' * 150) + "'" } default { 'unfinished' } }
$right = [StatusLine.BlockSnapshots]::Create('R', $null, $null, 'Right')
$defaultFrame = [StatusLine.TerminalControl]::BlocksSequence(@($right))
$explicitFrame = [StatusLine.TerminalControl]::BlocksSequence(@($right), [StatusLine.BlockRenderOptions]@{ Width = [Console]::WindowWidth })
if ($defaultFrame -cne $explicitFrame) { throw 'The one-shot frame used stale console geometry.' }
$ResultPath = [IO.Path]::GetFullPath($ResultPath)
$null = New-Item -ItemType Directory -Path (Split-Path $ResultPath) -Force
$previousWriter = [Console]::Out
$writer = [ConsoleFrameProbe]::new($previousWriter)
[Console]::SetOut($writer)
$counter = New-StatusLineBlock -Name LifecycleProbe -ScriptBlock { [DateTime]::UtcNow.Ticks } -IntervalMilliseconds 250
$timer = [System.Timers.Timer]::new(200)
$state = [pscustomobject]@{
    Watch = [Diagnostics.Stopwatch]::StartNew(); Writer = $writer; Timer = $timer
    IdleTimeout = $IdleTimeoutSeconds; Phase = 0; Samples = [Collections.Generic.List[object]]::new()
    Width = [Console]::WindowWidth; Height = [Console]::WindowHeight; Error = $null; InputText = $inputText; AcceptanceMode = $AcceptanceMode; HistoryBefore = $null
}
$subscription = 'StatusLine.Test.Lifecycle.' + [guid]::NewGuid().ToString('N')
try {
    Enable-Prompt -Left @() -Right @() -Symbol 'full> ' -TransientSymbol '> ' -Transient -Rows 2 -ShellIntegration None
    Enable-StatusLine -Block $counter -Force -IntervalMilliseconds 100 -IdleTimeoutSeconds $IdleTimeoutSeconds
    $null = Register-ObjectEvent -InputObject $timer -EventName Elapsed -SourceIdentifier $subscription -MessageData $state -Action {
        $probe = $event.MessageData
        try {
            $seconds = $probe.Watch.Elapsed.TotalSeconds
            $text = ''
            $cursor = 0
            [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$text, [ref]$cursor)
            if ($null -eq $probe.HistoryBefore) { $probe.HistoryBefore = [Microsoft.PowerShell.PSConsoleReadLine]::GetHistoryItems().Count }
            $staticFlags = [Reflection.BindingFlags]'Static,NonPublic'
            $instanceFlags = [Reflection.BindingFlags]'Instance,NonPublic'
            $session = [StatusLine.PromptSession].GetField('Sessions', $staticFlags).GetValue($null)[[runspace]::DefaultRunspace.InstanceId]
            $updater = [StatusLine.PromptSession].Assembly.GetType('StatusLine.StatusLineUpdater')
            $output = $updater.GetField('currentOutput', $staticFlags).GetValue($null)
            $probe.Samples.Add([pscustomobject]@{
                Seconds = $seconds; Phase = $probe.Phase; Frames = $probe.Writer.Frames; Text = $text; Cursor = $cursor
                Idle = [StatusLine.RefreshDiagnostics]::IsIdle; Width = [Console]::WindowWidth; Height = [Console]::WindowHeight
                PromptWidth = [StatusLine.PromptSession].GetField('drawnWidth', $instanceFlags).GetValue($session)
                PromptHeight = [StatusLine.PromptSession].GetField('drawnHeight', $instanceFlags).GetValue($session)
                FooterWidth = $output.GetType().GetField('renderedWidth', $instanceFlags).GetValue($output)
                Issue = [StatusLine.PromptSession]::LastRedrawIssue
            })
            if ($probe.Phase -eq 0 -and $seconds -gt 0.6) {
                if ($probe.InputText.Length) { [ConsoleProbe]::Type($probe.InputText) }; $probe.Phase = 1
            }
            elseif ($probe.Phase -eq 1 -and $seconds -gt $probe.IdleTimeout + 2) {
                [Console]::SetBufferSize($probe.Width + 20, $probe.Height)
                [Console]::SetWindowSize($probe.Width + 20, $probe.Height)
                $probe.Phase = 2
            }
            elseif ($probe.Phase -eq 2 -and $seconds -gt $probe.IdleTimeout + 3.5) {
                [Console]::SetBufferSize($probe.Width + 20, $probe.Height + 5)
                [Console]::SetWindowSize($probe.Width + 20, $probe.Height + 5)
                $probe.Phase = 3
            }
            elseif ($probe.Phase -eq 3 -and $seconds -gt $probe.IdleTimeout + 5) {
                [Console]::SetWindowSize($probe.Width - 10, $probe.Height + 5)
                [Console]::SetBufferSize($probe.Width - 10, $probe.Height + 5)
                $probe.Phase = 4
            }
            elseif ($seconds -gt $probe.IdleTimeout + 7) {
                if ($probe.AcceptanceMode -eq 'ViCommandCtrlD' -and $probe.Phase -eq 4) {
                    [ConsoleProbe]::Type("`e"); $probe.Phase = 5; return
                }
                if ($probe.AcceptanceMode -eq 'ViCommandCtrlD' -and -not [Microsoft.PowerShell.PSConsoleReadLine]::InViCommandMode()) {
                    if ($seconds -lt $probe.IdleTimeout + 9) { return }
                    throw 'The acceptance probe did not enter Vi command mode.'
                }
                $probe.Timer.Stop()
                [ConsoleProbe]::Type($(if ($probe.AcceptanceMode -eq 'Enter') { "`r" } else { [string][char]4 }))
            }
        }
        catch {
            $probe.Error = $_.ToString(); $probe.Timer.Stop(); [ConsoleProbe]::Type("`r")
        }
    }
    $timer.Start()
    [Console]::Write((& prompt))
    $line = PSConsoleHostReadLine
    if ($state.Error) { throw $state.Error }
    $expectedLine = if ($expectExit) { 'exit' } else { $inputText }
    if ($line -cne $expectedLine) { throw "Reader input changed: '$line'" }
    if ($expectExit -and [Microsoft.PowerShell.PSConsoleReadLine]::GetHistoryItems().Count -ne $state.HistoryBefore) { throw 'Empty-input EOF added a history entry.' }
    $typed = @($state.Samples | Where-Object { $_.Text -ceq $inputText -and $_.Phase -eq 1 -and -not $_.Idle })
    if ($typed.Count -lt 2 -or $typed[-1].Frames -le $typed[0].Frames) { throw 'Footer stopped refreshing with typed input.' }
    if (-not @($state.Samples | Where-Object { $_.Phase -eq 1 -and $_.Idle }).Count) { throw 'The reader never reached the configured idle timeout.' }
    $idleSamples = @($state.Samples | Where-Object { $_.Phase -eq 1 -and $_.Idle })
    if ($idleSamples.Count -lt 2 -or $idleSamples[-1].Frames -ne $idleSamples[0].Frames) { throw 'Footer writes continued after the idle timeout.' }
    foreach ($phase in 2, 3, 4) {
        $settled = @($state.Samples | Where-Object { $_.Phase -eq $phase -and $_.PromptWidth -eq $_.Width -and $_.PromptHeight -eq $_.Height -and $_.FooterWidth -eq $_.Width })
        if (-not $settled.Count) { throw "Geometry did not reconcile after resize phase $phase." }
        if (@($settled | Where-Object { $_.Text -cne $inputText -or $_.Cursor -ne $inputText.Length -or $_.Issue }).Count) { throw "Input/cursor/repaint failure in phase $phase." }
        if ($phase -in 2, 4) {
            $beforeResize = @($state.Samples | Where-Object Phase -EQ ($phase - 1))[-1]
            if ($settled[-1].Frames -le $beforeResize.Frames) { throw "No resized footer was written in phase $phase." }
        }
    }
    if ([StatusLine.ForegroundRefresh]::IsReading([runspace]::DefaultRunspace.InstanceId)) { throw 'Reader wake-ups remained enabled after acceptance.' }
    $expectedExtraLines = if ($expectExit) { 1 } else { 0 }
    if ((Get-PSReadLineOption).ExtraPromptLineCount -ne $expectedExtraLines) { throw 'Reader completion left incorrect prompt row metadata.' }
    $acceptedFrames = $writer.Frames
    Start-Sleep -Milliseconds 750
    if ($writer.Frames -ne $acceptedFrames) { throw 'The footer wrote into foreground command output.' }
}
catch {
    $state.Error = $_.ToString()
    throw
}
finally {
    $timer.Stop()
    Unregister-Event -SourceIdentifier $subscription -ErrorAction SilentlyContinue
    $timer.Dispose()
    Disable-StatusLine -Force
    Disable-Prompt
    [Console]::SetOut($previousWriter)
    $counter.Dispose()
    [pscustomobject]@{ Samples = $state.Samples; Error = $state.Error; Line = $line } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ResultPath
}
