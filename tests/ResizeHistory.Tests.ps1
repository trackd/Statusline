BeforeAll {
    . "$PSScriptRoot/TestHelpers.ps1"
    Import-Module PSReadLine
}

Describe 'Supported idle prompt redraw lifecycle' -Tag Rendering {
    AfterEach { Disable-Prompt }

    It 'starts reader wake-ups only while reading and removes its subscription on disable' {
        $before = @(Get-EventSubscriber -Force).SubscriptionId
        Enable-Prompt -Left @() -Right @() -ShellIntegration None
        # Exercise the shared hook even when Pester itself has redirected console handles.
        $type = [StatusLine.ForegroundRefresh]
        $consumer = [enum]::Parse($type.GetNestedType('Consumer', [Reflection.BindingFlags]'NonPublic'), 'Prompt')
        $type.GetMethod('Attach', [Reflection.BindingFlags]'Static,NonPublic').Invoke($null, @([runspace]::DefaultRunspace.InstanceId, $ExecutionContext.Events, $consumer))
        $created = @(Get-EventSubscriber -Force | Where-Object SubscriptionId -NotIn $before)
        $owned = @($created | Where-Object SourceIdentifier -eq 'StatusLine.ForegroundRefresh')
        $owned.Count | Should -Be 1
        $owned[0].SourceObject.Enabled | Should -BeFalse
        [StatusLine.PromptSession]::SetReading([runspace]::DefaultRunspace, $true)
        $owned[0].SourceObject.Enabled | Should -BeTrue
        [StatusLine.PromptSession]::SetReading([runspace]::DefaultRunspace, $false)
        [StatusLine.ForegroundRefresh]::IsReading([runspace]::DefaultRunspace.InstanceId) | Should -BeFalse
        $owned[0].SourceObject.Enabled | Should -BeFalse
        Disable-Prompt
        @(Get-EventSubscriber -Force | Where-Object SubscriptionId -In $created.SubscriptionId).Count | Should -Be 0
    }

    It 'records an idle repaint failure and retains the previous geometry for retry' {
        Enable-Prompt -Left @() -Right @() -ShellIntegration None
        $null = & prompt
        $runspace = [runspace]::DefaultRunspace
        $static = [Reflection.BindingFlags]'Static,NonPublic'
        $instance = [Reflection.BindingFlags]'Instance,NonPublic'
        $session = [StatusLine.PromptSession].GetField('Sessions', $static).GetValue($null)[$runspace.InstanceId]
        $installation = [StatusLine.PromptSession].GetField('installation', $instance).GetValue($session)
        $installation.Repaint = { throw 'fixture repaint failed' }
        [StatusLine.PromptSession].GetField('idleRefresh', $instance).SetValue($session, $true)
        [StatusLine.PromptSession].GetField('drawnWidth', $instance).SetValue($session, -1)
        try {
            [StatusLine.PromptSession]::SetReading($runspace, $true)
            [StatusLine.PromptSession].GetMethod('RefreshIdle', $static).Invoke($null, @($runspace))
            [StatusLine.PromptSession]::LastRedrawIssue | Should -Match 'fixture repaint failed'
            [StatusLine.PromptSession]::BeginResize($runspace) | Should -BeTrue
        }
        finally {
            [StatusLine.PromptSession]::EndResize($runspace)
            [StatusLine.PromptSession]::SetReading($runspace, $false)
        }
    }
}
