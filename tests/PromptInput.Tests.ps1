BeforeAll {
    . "$PSScriptRoot/TestHelpers.ps1"
    Import-Module PSReadLine
}

Describe 'Prompt input hook ownership' -Tag Contract {
    BeforeEach {
        $originalPrompt = $function:global:prompt
        $originalReader = $function:global:PSConsoleHostReadLine
        $originalPromptText = (Get-PSReadLineOption).PromptText
        $originalMode = (Get-PSReadLineOption).EditMode
        $originalExtraLines = (Get-PSReadLineOption).ExtraPromptLineCount
        $configuration = (New-TestPromptConfiguration @{
            Left = @()
            Right = @()
            Transient = $true
            ShellIntegration = 'None'
        })
    }

    AfterEach {
        Disable-Prompt
        (Get-PSReadLineOption).PromptText = $originalPromptText
        Set-PSReadLineOption -EditMode $(if ($originalMode -eq 'Windows') { 'Emacs' } else { 'Windows' })
        Set-PSReadLineOption -EditMode $originalMode
        Set-PSReadLineOption -ExtraPromptLineCount $originalExtraLines
        $function:global:prompt = $originalPrompt
        $function:global:PSConsoleHostReadLine = $originalReader
    }

    It 'registers the actual prompt suffix and restores it on disable' {
        $options = Get-PSReadLineOption
        $options.PromptText = [string[]]@('previous> ', 'invalid> ')
        $previousText = $options.PromptText
        Enable-Prompt -Configuration $configuration
        $options.PromptText.Count | Should -Be 1
        $options.PromptText[0] | Should -BeExactly ([StatusLine.Prompt]::Configuration.Symbol)
        Disable-Prompt
        [object]::ReferenceEquals($options.PromptText, $previousText) | Should -BeTrue
    }

    It 'preserves a suffix changed by another tool while enabled' {
        $options = Get-PSReadLineOption
        $options.PromptText = [string[]]@('previous> ')
        Enable-Prompt -Configuration $configuration
        $options.PromptText = [string[]]@('replacement> ')
        $replacementText = $options.PromptText
        Disable-Prompt
        [object]::ReferenceEquals($options.PromptText, $replacementText) | Should -BeTrue
    }
    It 'wraps built-in acceptance without replacing the reader result' -ForEach @('Windows', 'Vi') {
        Set-PSReadLineOption -EditMode $_
        $probe = [pscustomobject]@{ Calls = 0 }
        $function:global:PSConsoleHostReadLine = { $probe.Calls++; 'reader result' }.GetNewClosure()
        $before = @(Get-PSReadLineKeyHandler -Chord Enter)
        Enable-Prompt -Configuration $configuration
        @(Get-PSReadLineKeyHandler -Chord Enter | Where-Object Function -Match '^StatusLineAccept_').Count | Should -Be $before.Count
        PSConsoleHostReadLine | Should -BeExactly 'reader result'
        $probe.Calls | Should -Be 1
        Disable-Prompt
        @(Get-PSReadLineKeyHandler -Chord Enter).Function | Should -Be $before.Function
    }

    It 'preserves acceptance bindings when the reader throws' {
        Set-PSReadLineOption -EditMode Windows
        $function:global:PSConsoleHostReadLine = { throw 'reader failed' }
        Enable-Prompt -Configuration $configuration
        { PSConsoleHostReadLine } | Should -Throw '*reader failed*'
        (Get-PSReadLineKeyHandler -Chord Enter).Function | Should -Match '^StatusLineAccept_'
    }

    It 'owns the actual prompt line count and restores the previous value' {
        Set-PSReadLineOption -ExtraPromptLineCount 4
        $configuration = (New-TestPromptConfiguration @{
            Right = @('Duration')
            Rows = 1
            Transient = $false
            ShellIntegration = 'None'
        })
        Enable-Prompt -Configuration $configuration
        (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 1
        $null = & prompt
        (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 1
        [StatusLine.PromptSession]::BeginTransient([runspace]::DefaultRunspace)
        try {
            $null = & prompt
            (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 0
        }
        finally { [StatusLine.PromptSession]::EndTransient([runspace]::DefaultRunspace) }
        $null = & prompt
        (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 1
        Disable-Prompt
        (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 4
    }

    It 'preserves line count metadata replaced by another tool' {
        Enable-Prompt -Configuration $configuration
        Set-PSReadLineOption -ExtraPromptLineCount 7
        $null = & prompt
        Disable-Prompt
        (Get-PSReadLineOption).ExtraPromptLineCount | Should -Be 7
    }

    It 'renders the compact prompt while the reader still owns input' {
        Enable-Prompt -Left @() -Right @() -Rows 2 -Symbol 'full> ' -TransientSymbol 'compact> ' -Transient -ShellIntegration None
        $runspace = [runspace]::DefaultRunspace
        $null = & prompt
        try {
            [StatusLine.PromptSession]::SetReading($runspace, $true)
            [StatusLine.PromptSession]::TryBeginTransient($runspace, '') | Should -BeTrue
            ((& prompt) -replace '\x1b\[[0-9;]*m') | Should -BeExactly "compact> `e[0J"
        }
        finally {
            [StatusLine.PromptSession]::EndTransient($runspace)
            [StatusLine.PromptSession]::SetReading($runspace, $false)
        }
    }

    It 'restores built-in cancellation bindings and preserves custom replacements' {
        Set-PSReadLineOption -EditMode Windows
        Enable-Prompt -Configuration $configuration
        (Get-PSReadLineKeyHandler -Chord Ctrl+c).Function | Should -Match '^StatusLineCancel_'
        Disable-Prompt
        (Get-PSReadLineKeyHandler -Chord Ctrl+c).Function | Should -BeExactly 'CopyOrCancelLine'
        Enable-Prompt -Configuration $configuration
        Set-PSReadLineKeyHandler -Chord Ctrl+c -BriefDescription CustomCancel -ScriptBlock { }
        Disable-Prompt
        (Get-PSReadLineKeyHandler -Chord Ctrl+c).Function | Should -BeExactly 'CustomCancel'
        Enable-Prompt -Configuration $configuration
        (Get-PSReadLineKeyHandler -Chord Ctrl+c).Function | Should -BeExactly 'CustomCancel'
    }

    It 'wraps and restores Vi accept-or-exit bindings in both keymaps' {
        Set-PSReadLineOption -EditMode Vi
        Enable-Prompt -Configuration $configuration
        $bindings = @(Get-PSReadLineKeyHandler -Bound | Where-Object Key -In 'Ctrl+d', '<Ctrl+d>')
        $bindings.Count | Should -Be 2
        foreach ($binding in $bindings) { $binding.Function | Should -Match '^StatusLineAccept_' }
        Disable-Prompt
        $bindings = @(Get-PSReadLineKeyHandler -Bound | Where-Object Key -In 'Ctrl+d', '<Ctrl+d>')
        $bindings.Count | Should -Be 2
        foreach ($binding in $bindings) { $binding.Function | Should -BeExactly 'ViAcceptLineOrExit' }
    }

    It 'publishes exit-code colors and a parse-error variant through PromptText' {
        Enable-Prompt -Left @() -Right @() -Symbol '> ' -TransientSymbol 'tiny> ' -ColorSymbolByExitCode -ShellIntegration None
        $runspace = [runspace]::DefaultRunspace
        $location = $ExecutionContext.SessionState.Path.CurrentLocation
        [StatusLine.PromptSession]::CommandAccepted($runspace, 'failed')
        $null = [StatusLine.PromptSession]::Render($runspace, $false, 1, $location, $null)
        (Get-PSReadLineOption).PromptText[0] | Should -Match '\x1b\[0;91;49m> '
        [StatusLine.PromptSession]::CommandAccepted($runspace, 'succeeded')
        $null = [StatusLine.PromptSession]::Render($runspace, $true, 0, $location, $null)
        (Get-PSReadLineOption).PromptText[0] | Should -Match '\x1b\[0;92;49m> '
        (Get-PSReadLineOption).PromptText[1] | Should -Match '\x1b\[0;91;49m> '
    }

    It 'publishes the fallback suffix when configured input blocks are hidden' {
        $hidden = New-StatusLineBlock -Kind Clock -MinimumWidth 32767
        try {
            Enable-Prompt -Left @() -Right @() -Input $hidden -Rows 2 -Symbol ' ' -TransientSymbol 'compact> ' -ShellIntegration None
            $rendered = (& prompt) -replace '\x1b\[[0-9;]*m', ''
            $rendered | Should -Match 'compact> $'
            foreach ($variant in (Get-PSReadLineOption).PromptText) {
                ($variant -replace '\x1b\[[0-9;]*m', '') | Should -BeExactly 'compact> '
            }
        }
        finally { $hidden.Dispose() }
    }

    It 'preserves custom acceptance and validation handlers during reading' {
        Set-PSReadLineOption -EditMode Windows
        Set-PSReadLineKeyHandler -Chord Enter -BriefDescription CustomEnter -ScriptBlock { }
        Set-PSReadLineKeyHandler -Chord Ctrl+Enter -Function ValidateAndAcceptLine
        $probe = [pscustomobject]@{ Enter = ''; Validate = '' }
        $function:global:PSConsoleHostReadLine = {
            $probe.Enter = (Get-PSReadLineKeyHandler -Chord Enter).Function
            $probe.Validate = (Get-PSReadLineKeyHandler -Chord Ctrl+Enter).Function
            'command'
        }.GetNewClosure()
        Enable-Prompt -Configuration $configuration
        PSConsoleHostReadLine | Should -BeExactly 'command'
        $probe.Enter | Should -BeExactly 'CustomEnter'
        $probe.Validate | Should -BeExactly 'ValidateAndAcceptLine'
        (Get-PSReadLineKeyHandler -Chord Enter).Function | Should -BeExactly 'CustomEnter'
    }

    It 'does not restore over a binding replaced during reading' {
        Set-PSReadLineOption -EditMode Windows
        $function:global:PSConsoleHostReadLine = {
            Set-PSReadLineKeyHandler -Chord Enter -BriefDescription ReplacementEnter -ScriptBlock { }
            $null
        }
        Enable-Prompt -Configuration $configuration
        $null = PSConsoleHostReadLine
        (Get-PSReadLineKeyHandler -Chord Enter).Function | Should -BeExactly 'ReplacementEnter'
    }
}
