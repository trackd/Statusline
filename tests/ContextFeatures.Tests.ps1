BeforeAll {
    . "$PSScriptRoot/TestHelpers.ps1"
}

Describe 'Context and responsive blocks' -Tag Contract {
    It 'leaves command hints to the shell instead of exposing module hint parameters' {
        foreach ($commandName in 'Enable-Prompt', 'Enable-StatusLine') {
            (Get-Command $commandName).Parameters.Keys | Should -Not -Contain 'EnableHints'
        }
        (Get-Command New-StatusLineBlock).Parameters.Keys | Should -Not -Contain 'Commands'
        [StatusLine.PromptConfiguration].GetProperty('EnableHints') | Should -BeNullOrEmpty
        [StatusLine.StatusBarConfiguration].GetProperty('EnableHints') | Should -BeNullOrEmpty
        [StatusLine.StatusLineBlockDefinition].GetProperty('Commands') | Should -BeNullOrEmpty
    }
    It 'uses preview width for visibility and retains the higher priority block' {
        $important = New-StatusLineBlock -Kind UserHost -Icon '' -Priority 10
        $decorative = New-StatusLineBlock -Kind Host -Icon '' -Priority -10 -MinimumWidth 20
        $configuration = [StatusLine.StatusBarConfiguration]@{
            Left = @($decorative, $important)
            Style = 'Plain'
            Padding = ''
        }
        $identity = (New-TestBlock -Kind UserHost -IconSet None).Text
        $text = (Show-StatusLine $configuration -Width $identity.Length) -replace '\x1b\[[0-9;]*m'
        $text.Trim() | Should -BeExactly $identity
        $important.MinimumWidth = 100
        (Show-StatusLine $configuration -Width 19) -replace '\x1b\[[0-9;]*m' | Should -BeNullOrEmpty
    }

    It 'names script block pool runspaces' {
        $definition = New-StatusLineBlock -Name poolName -ScriptBlock { [runspace]::DefaultRunspace.Name }
        try {
            (New-TestBlock -Kind $definition).Text | Should -BeExactly 'StatusLine.ScriptBlocks'
            @(Get-Runspace -Name 'StatusLine.ScriptBlocks').Count | Should -BeGreaterThan 0
        }
        finally { $definition.Dispose() }
    }

    It 'reuses a recent job count on idle ticks and recounts when asked for a fresh one' {
        $counter = [StatusLine.StatusBar].Assembly.GetType('StatusLine.JobCounter')
        $count = $counter.GetMethod('Count', [Reflection.BindingFlags]'Static,NonPublic')
        $owner = [runspace]::DefaultRunspace.InstanceId
        $minute = [timespan]::FromMinutes(1)
        $before = $count.Invoke($null, @($owner, [timespan]::Zero))
        $job = Start-ThreadJob { Start-Sleep -Seconds 30 }
        try {
            $deadline = [datetime]::UtcNow.AddSeconds(5)
            while ($job.State -eq 'NotStarted' -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 20 }
            $count.Invoke($null, @($owner, $minute)) | Should -Be $before
            $count.Invoke($null, @($owner, [timespan]::Zero)) | Should -Be ($before + 1)
        }
        finally { Stop-Job $job; Remove-Job $job }
    }

    It 'counts active jobs from the owning foreground runspace' {
        $job = Start-Job { Start-Sleep -Seconds 30 }
        try {
            (New-TestBlock -Kind Jobs).Text | Should -Match '^[1-9][0-9]*$'
        }
        finally { Stop-Job $job; Remove-Job $job }
    }


    It 'refreshes the ViMode block without input observation' {
        $runspace = [runspace]::DefaultRunspace
        try {
            Enable-Prompt -Left ViMode -ShellIntegration None
            $null = & prompt
            [StatusLine.StatusLineActivity]::BeginReadLine($runspace.InstanceId)
            [StatusLine.PromptSession]::SetReading($runspace, $true)
            foreach ($mode in 'NORMAL', 'INSERT') {
                [StatusLine.StatusLineActivity]::ObserveEditorMode($runspace.InstanceId, $mode)
                Wait-RefreshCondition {
                    if ([StatusLine.PromptSession]::BeginResize($runspace)) {
                        try { (& prompt).Contains($mode) }
                        finally { [StatusLine.PromptSession]::EndResize($runspace) }
                    }
                    else { $false }
                }
            }
        }
        finally {
            [StatusLine.PromptSession]::EndResize($runspace)
            [StatusLine.PromptSession]::SetReading($runspace, $false)
            [StatusLine.StatusLineActivity]::EndReadLine($runspace.InstanceId)
            Disable-Prompt
        }
    }

    It 'does not refresh editor mode owned by <State> from a queued idle refresh' -ForEach @(
        @{ State = 'line acceptance'; AcceptedInput = $true; SelectionCount = 0 }
        @{ State = 'completion menu'; AcceptedInput = $false; SelectionCount = 1 }
    ) {
        param($AcceptedInput, $SelectionCount)
        Import-Module PSReadLine
        $editorType = [Microsoft.PowerShell.PSConsoleReadLine]
        $instanceFlags = [Reflection.BindingFlags]'Instance,NonPublic'
        $staticFlags = [Reflection.BindingFlags]'Static,NonPublic'
        $editor = $editorType.GetField('_singleton', $staticFlags).GetValue($null)
        $ready = $editorType.GetField('_readLineReady', $instanceFlags)
        $accepted = $editorType.GetField('_inputAccepted', $instanceFlags)
        $selection = $editorType.GetField('_visualSelectionCommandCount', $instanceFlags)
        $oldReady = $ready.GetValue($editor)
        $oldAccepted = $accepted.GetValue($editor)
        $oldSelection = $selection.GetValue($editor)
        $runspace = [runspace]::DefaultRunspace
        $action = { [StatusLine.ForegroundRefresh]::Tick($runspace.InstanceId) }
        try {
            Enable-Prompt -Left ViMode -ShellIntegration None
            $null = & prompt
            [StatusLine.StatusLineActivity]::BeginReadLine($runspace.InstanceId)
            [StatusLine.PromptSession]::SetReading($runspace, $true)
            [StatusLine.StatusLineActivity]::ObserveEditorMode($runspace.InstanceId, 'NORMAL')
            # AcceptLine clears predictions before the enclosing ReadLine call returns.
            $ready.SetValue($editor, $true)
            $accepted.SetValue($editor, $AcceptedInput)
            $selection.SetValue($editor, $SelectionCount)
            { & $action } | Should -Not -Throw
            $contextType = [StatusLine.PromptSession].Assembly.GetType('StatusLine.EditorContext')
            $context = $contextType.GetMethod('Get', $staticFlags).Invoke($null, @($runspace.InstanceId))
            $context.ViMode | Should -BeExactly 'NORMAL'
        }
        finally {
            $ready.SetValue($editor, $oldReady)
            $accepted.SetValue($editor, $oldAccepted)
            $selection.SetValue($editor, $oldSelection)
            [StatusLine.PromptSession]::SetReading($runspace, $false)
            [StatusLine.StatusLineActivity]::EndReadLine($runspace.InstanceId)
            Disable-Prompt
        }
    }

    It 'shows SSH-only blocks only with an SSH session marker' {
        $names = 'SSH_CONNECTION', 'SSH_CLIENT', 'SSH_TTY'
        $saved = @{}
        foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $null) }
        try {
            $remote = New-StatusLineBlock -Kind Host -SshOnly -Icon ''
            $configuration = [StatusLine.StatusBarConfiguration]@{ Left = @($remote); Style = 'Plain'; Padding = '' }
            (Show-StatusLine $configuration) -replace '\x1b\[[0-9;]*m' | Should -BeNullOrEmpty
            $env:SSH_CONNECTION = 'test'
            Show-StatusLine $configuration | Should -Match ([regex]::Escape([Environment]::MachineName))
        }
        finally { foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) } }
    }
}

Describe 'Temporary status messages' -Tag Contract {
    AfterEach { Disable-StatusLine }

    It 'restores configured blocks when the message expires and clears explicitly' {
        $path = Join-Path $TestDrive 'messages.txt'
        Enable-StatusLine -Block Host -IconSet None -Style Plain -Target File -OutputPath $path -IntervalMilliseconds 100
        Wait-RefreshCondition { (Test-Path $path) -and (Read-TestStatusFile -Path $path) -match [regex]::Escape([Environment]::MachineName) }
        [StatusLine.StatusBar]::ShowMessage('Temporary context', 1000)
        Wait-RefreshCondition { (Read-TestStatusFile -Path $path) -match 'Temporary context' }
        Wait-RefreshCondition { (Read-TestStatusFile -Path $path) -notmatch 'Temporary context' -and (Read-TestStatusFile -Path $path) -match [regex]::Escape([Environment]::MachineName) }
        [StatusLine.StatusBar]::ShowMessage('Clear this', 60000)
        Wait-RefreshCondition { (Read-TestStatusFile -Path $path) -match 'Clear this' }
        [StatusLine.StatusBar]::ClearMessage()
        Wait-RefreshCondition { (Read-TestStatusFile -Path $path) -notmatch 'Clear this' }
        { [StatusLine.StatusBar]::ShowMessage('invalid', 0) } | Should -Throw
        Disable-StatusLine
        { [StatusLine.StatusBar]::ShowMessage('stopped') } | Should -Throw '*No running statusline*'
        { [StatusLine.StatusBar]::ClearMessage() } | Should -Throw '*No running statusline*'
    }

    It 'shows completion messages only at the configured duration threshold' {
        $path = Join-Path $TestDrive 'completion.txt'
        Enable-StatusLine -Block Host -Target File -OutputPath $path -IntervalMilliseconds 100 -CompletionMessageThresholdMilliseconds 2000
        $updater = [StatusLine.StatusBar].Assembly.GetType('StatusLine.StatusLineUpdater')
        $complete = $updater.GetMethod('CommandCompleted', [Reflection.BindingFlags]'Static,NonPublic')
        $ownerId = [runspace]::DefaultRunspace.InstanceId
        $null = $complete.Invoke($null, @($ownerId, 1, [timespan]::FromSeconds(2)))
        Wait-RefreshCondition { (Test-Path $path) -and (Read-TestStatusFile -Path $path) -match 'Failed \(1\) in 2.0s' }
        [StatusLine.StatusBar]::ClearMessage()
        $null = $complete.Invoke($null, @($ownerId, 0, [timespan]::FromMilliseconds(1999)))
        Wait-RefreshCondition { (Read-TestStatusFile -Path $path) -match [regex]::Escape([Environment]::MachineName) }
        (Read-TestStatusFile -Path $path) | Should -Not -Match 'Completed'
    }
}
