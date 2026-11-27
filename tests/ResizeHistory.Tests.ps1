BeforeAll {
    . "$PSScriptRoot/TestHelpers.ps1"
    Import-Module PSReadLine
    if (-not ('ResizeConsoleProbe' -as [type])) {
        Add-Type -Path "$PSScriptRoot/ResizeConsoleProbe.cs"
    }
}

Describe 'Idle resize preserves preceding output' -Tag Rendering {
    It 'reconciles the editor origin before clearing after <Label>' -ForEach @(
        @{ Label = 'growth restores scrollback'; Width = 100; Height = 45; CursorRow = 42; Expected = 41; Reading = $true }
        @{ Label = 'height-only growth'; Width = 80; Height = 45; CursorRow = 42; Expected = 41; Reading = $true }
        @{ Label = 'shrink scrolls the input'; Width = 60; Height = 15; CursorRow = 12; Expected = 11; Reading = $true }
        @{ Label = 'accepted input retains its saved origin'; Width = 100; Height = 45; CursorRow = 42; Expected = 26; Reading = $false }
    ) {
        param($Width, $Height, $CursorRow, $Expected, $Reading)
        $editorType = [Microsoft.PowerShell.PSConsoleReadLine]
        $instanceFlags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
        $editor = $editorType.GetField('_singleton', [Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
        $saved = @{}
        foreach ($name in '_console', '_initialX', '_initialY', '_previousRender', '_handlePotentialResizing', '_readLineReady', '_inputAccepted', '_visualSelectionCommandCount') {
            $field = $editorType.GetField($name, $instanceFlags)
            $saved[$name] = @{ Field = $field; Value = $field.GetValue($editor) }
        }
        $consoleType = $saved['_console'].Field.FieldType
        $console = [Reflection.DispatchProxy]::Create($consoleType, [ResizeConsoleProbe])
        $console.Width = $Width
        $console.Height = $Height
        $console.CursorX = 2
        $console.CursorY = $CursorRow
        $previousType = $saved['_previousRender'].Field.FieldType
        $previous = [Activator]::CreateInstance($previousType, $true)
        foreach ($pair in @{ bufferWidth = 80; bufferHeight = 30; initialY = 27; cursorLeft = 2; cursorTop = 27 }.GetEnumerator()) {
            $previousType.GetField($pair.Key, $instanceFlags).SetValue($previous, $pair.Value)
        }
        $linesField = $previousType.GetField('lines', $instanceFlags)
        $lineType = $linesField.FieldType.GetElementType()
        $line = [Activator]::CreateInstance($lineType, $instanceFlags, $null, @('', $true), $null)
        $lines = [Array]::CreateInstance($lineType, 1)
        $lines.SetValue($line, 0)
        $linesField.SetValue($previous, $lines)
        $runspace = [runspace]::DefaultRunspace
        try {
            Enable-Prompt -Left @() -Right @() -Rows 2 -Transient -ShellIntegration None
            $null = & prompt
            $saved['_console'].Field.SetValue($editor, $console)
            $saved['_initialX'].Field.SetValue($editor, 2)
            $saved['_initialY'].Field.SetValue($editor, 27)
            $saved['_previousRender'].Field.SetValue($editor, $previous)
            $saved['_handlePotentialResizing'].Field.SetValue($editor, $false)
            $saved['_readLineReady'].Field.SetValue($editor, $true)
            $saved['_inputAccepted'].Field.SetValue($editor, -not $Reading)
            $saved['_visualSelectionCommandCount'].Field.SetValue($editor, 0)
            [StatusLine.PromptSession]::SetReading($runspace, $Reading)
            [StatusLine.PromptSession]::GetEditorPromptRow($runspace, $editorType, 0, $Height) | Should -Be $Expected
            $console.Writes.Count | Should -Be 0
        }
        finally {
            foreach ($state in $saved.Values) { $state.Field.SetValue($editor, $state.Value) }
            [StatusLine.PromptSession]::SetReading($runspace, $false)
            Disable-Prompt
        }
    }
}
