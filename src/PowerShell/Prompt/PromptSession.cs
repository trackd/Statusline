using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Microsoft.PowerShell.Commands;

namespace StatusLine;

/// <summary>Owns an explicitly enabled prompt and restores only shell functions it still owns.</summary>
public sealed class PromptSession {
    private static readonly ConcurrentDictionary<Guid, PromptSession> Sessions = new();
    /// <summary>The most recent optional terminal-marker or cleanup write failure.</summary>
    public static string? LastTerminalError { get; private set; }
    /// <summary>The most recent skipped or failed cosmetic prompt redraw; null after a successful redraw.</summary>
    public static string? LastRedrawIssue { get; private set; }
    private PromptLayout layout;
    private readonly string? version;
    private readonly SessionState sessionState;
    private readonly ShellIntegrationProfile profile;
    private ShellIntegration Integration => profile.Protocol;
    private PSObject? installation;
    private long historyId = -1;
    private readonly ContourContext? contourContext;
    private bool commandPending;
    private bool promptMarked;
    private bool deferPromptMarks;
    private bool transient;
    private bool transientMarks;
    private string? transientPrompt;
    private string[]? transientPromptText;
    private int drawnWidth;
    private int drawnHeight;
    private bool resizing;
    private bool reading;
    private bool idleRefresh;
    private string? viMode;
    private volatile StatusLineState snapshot = new();

    private PromptSession(PromptConfiguration configuration, string? version, SessionState sessionState) {
        layout = new PromptLayout(configuration);
        this.version = version;
        this.sessionState = sessionState;
        profile = ShellIntegrationProfile.Resolve(configuration.ShellIntegration);
        if (profile.Context && configuration.ShellContext) {
            contourContext = new ContourContext();
        }
    }

    internal static void Install(Runspace runspace, PromptConfiguration configuration, string? version, SessionState sessionState) {
        var session = new PromptSession(configuration, version, sessionState);
        Disable(runspace);
        LastTerminalError = null;
        LastRedrawIssue = null;
        Sessions[runspace.InstanceId] = session;
        try {
            session.installation = ScriptBlock.Create(InstallScript).Invoke(configuration.Transient, session.layout.Rows, session.layout.Symbol)[0];
            session.idleRefresh = session.installation.Properties["IdleRefresh"]?.Value is true;
            if (session.idleRefresh) {
                ForegroundRefresh.Attach(runspace.InstanceId, runspace.Events, ForegroundRefresh.Consumer.Prompt);
            }
        }
        catch {
            Sessions.TryRemove(runspace.InstanceId, out _);
            throw;
        }
    }

    internal static PromptConfiguration? GetConfiguration() =>
        Runspace.DefaultRunspace is { } runspace && Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)
            ? session.layout.Configuration.Copy() : null;

    internal static bool IsEnabled(Guid owner) => Sessions.ContainsKey(owner);

    // The owner has closed: release captured SessionState/closures without executing its shell.
    internal static void ReleaseOwner(Guid owner) {
        Sessions.TryRemove(owner, out _);
        EditorContext.Clear(owner);
    }

    internal static void Configure(PromptConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Runspace.DefaultRunspace is not { } runspace || !Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            throw new InvalidOperationException("Enable-Prompt must be called before modifying its configuration.");
        }

        var replacement = new PromptLayout(configuration);
        PromptConfiguration current = session.layout.Configuration;
        if (configuration.ShellIntegration != current.ShellIntegration || configuration.ShellContext != current.ShellContext
            || configuration.TerminalProgress != current.TerminalProgress) {
            throw new ArgumentException("Changing ShellIntegration, ShellContext or TerminalProgress requires Enable-Prompt.");
        }

        session.layout = replacement;
        // Keep transientPrompt: it belongs to the prompt already drawn, not to these new settings.
    }

    /// <summary>Used by the existing reader wrapper so transient mode can change without reinstalling it.</summary>
    public static bool IsTransientEnabled(Runspace runspace) =>
        Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session) && session.layout.Configuration.Transient;

    /// <summary>Checks for a geometry or Vi mode change on the foreground reader's idle event.</summary>
    public static bool BeginResize(Runspace runspace) => BeginResize(runspace, Terminal.Width, Terminal.Height);

    internal static bool BeginResize(Runspace runspace, int width, int height) {
        if (!Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session) || !session.reading || session.transient ||
            session.drawnWidth == 0) {
            return false;
        }
        string? mode = EditorContext.Get(runspace.InstanceId)?.ViMode;
        if (session.drawnWidth == width && session.drawnHeight == height && session.viMode == mode) {
            return false;
        }
        session.resizing = true;
        return true;
    }

    /// <summary>Tracks whether the original reader currently owns input.</summary>
    public static void SetReading(Runspace runspace, bool value) {
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            session.reading = value;
            ForegroundRefresh.SetReading(runspace.InstanceId, value);
        }
    }

    /// <summary>Lets PSReadLine repaint at its own prompt anchor from a foreground reader wake-up.</summary>
    internal static void RefreshIdle(Runspace runspace) {
        if (!Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session) || !session.idleRefresh || !BeginResize(runspace)) {
            return;
        }
        int previousWidth = session.drawnWidth;
        int previousHeight = session.drawnHeight;
        try {
            if (session.installation?.Properties["Repaint"]?.Value is ScriptBlock repaint) {
                repaint.Invoke();
                LastRedrawIssue = null;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            LastRedrawIssue = exception.Message;
            session.drawnWidth = previousWidth;
            session.drawnHeight = previousHeight;
        }
        finally { EndResize(runspace); }
    }

    internal static bool NeedsEditorContext(Guid owner) => Sessions.TryGetValue(owner, out PromptSession? session) &&
        session.layout.Left.Concat(session.layout.Right).Concat(session.layout.Input).Concat(session.layout.AdditionalBlocks)
            .Any(block => block.Implementation?.Metadata.Kind == StatusLineBlockKind.ViMode);

    /// <summary>Ends an idle prompt repaint.</summary>
    public static void EndResize(Runspace runspace) {
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            session.resizing = false;
        }
    }
    internal static ShellIntegrationFeatures IntegrationFeatures() {
        if (Runspace.DefaultRunspace is not { } runspace || !Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            return new();
        }

        return new() {
            Terminal = session.profile.Terminal,
            PromptStart = session.Integration == ShellIntegration.None ? "None" : $"OSC {session.profile.MarkerNumber};A",
            CommandStart = session.Integration == ShellIntegration.None ? "None" : $"OSC {session.profile.MarkerNumber};B",
            OutputStart = session.Integration == ShellIntegration.None ? "None" : $"OSC {session.profile.MarkerNumber};C",
            CommandFinished = session.Integration == ShellIntegration.None ? "None" : $"OSC {session.profile.MarkerNumber};D[;<exit-code>]",
            CommandTextFormat = session.profile.Metadata switch {
                CommandMetadata.VsCode => "OSC 633;E;<escaped-command>[;<nonce>]",
                CommandMetadata.Contour => "OSC 133;C;cmdline_url=<percent-encoded-command>",
                _ => "None",
            },
            TransientRedrawMarks = session.layout.Configuration.Transient && session.Integration != ShellIntegration.None,
            PromptInstalled = true,
            RequestedProtocol = session.layout.Configuration.ShellIntegration,
            Protocol = session.Integration,
            CommandBoundaries = session.Integration != ShellIntegration.None,
            WorkingDirectory = session.profile.WorkingDirectory,
            CommandText = session.profile.Metadata != CommandMetadata.None,
            ReflowControl = session.profile.ReflowControl,
            ShellContext = session.contourContext is not null,
        };
    }
    /// <summary>Restores the previous prompt and ReadLine function for this runspace.</summary>
    public static void Disable(Runspace runspace) {
        EditorContext.Clear(runspace.InstanceId);
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session) && session.installation is not null) {
            string close = session.contourContext?.Close() ?? string.Empty;
            if (session.commandPending && session.layout.Configuration.TerminalProgress) {
                close += Vt.ClearProgress;
            }

            if (session.profile.ReflowControl) {
                close += Vt.EnableReflow;
            }

            if (close.Length > 0) {
                WriteOptionalTerminal(close);
            }

            ForegroundRefresh.Detach(runspace.InstanceId, ForegroundRefresh.Consumer.Prompt);
            StatusLineActivity.DetachPromptHooks(session.installation);
            ScriptBlock.Create(UninstallScript).Invoke(session.installation);
            Sessions.TryRemove(runspace.InstanceId, out _);
        }
    }

    internal static void DetachStatusHooks(Guid runspaceId, PSObject activityInstallation) {
        if (!Sessions.TryGetValue(runspaceId, out PromptSession? session) || session.installation is null) {
            return;
        }

        StatusLineActivity.ReplaceWrappedFunction(session.installation, "OldPrompt", activityInstallation, "Prompt", "OldPrompt");
        StatusLineActivity.ReplaceWrappedFunction(session.installation, "OldReadLine", activityInstallation, "ReadLine", "OldReadLine");
    }

    /// <summary>Renders the installed prompt from caller-captured success, location, and history.</summary>
    public static string Render(Runspace runspace, bool success, object? exitCode, PathInfo location, HistoryInfo? history, int? errorCount = null, long? invocationHistoryId = null) {
        Terminal.CaptureSize();
        int width = Terminal.Width;
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? transientSession) && transientSession.transient) {
            string compact;
            string[] text;
            if (transientSession.transientPrompt is { } cached && transientSession.transientPromptText is { } cachedText) {
                compact = cached;
                text = cachedText;
            }
            else {
                var fallbackContext = new BlockContext { State = transientSession.snapshot };
                compact = PromptRenderer.Render(transientSession.layout, fallbackContext, width, true, out string symbol, includeTransientBlocks: false);
                text = PromptRenderer.PromptText(transientSession.layout, fallbackContext, symbol);
            }
            if (width != transientSession.drawnWidth) {
                (compact, text) = PromptRenderer.FitTransient(compact, text, width);
            }
            UpdatePromptOptions(transientSession, 1, text);
            // InvokePrompt resets PSReadLine's previous render footprint before drawing input.
            // Clear the old input/predictions from the new prompt's input anchor.
            compact += "\e[0J";
            if (!transientSession.transientMarks) {
                return compact;
            }
            transientSession.promptMarked = true;
            return transientSession.profile.PromptStart + compact + transientSession.profile.CommandStart;
        }
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? resizingSession) &&
            (resizingSession.resizing || resizingSession.reading)) {
            var resizeContext = new BlockContext { State = resizingSession.snapshot, IconSet = resizingSession.layout.Configuration.IconSet,
                PowerShellVersion = resizingSession.version, SlowProviderWait = TimeSpan.Zero };
            EditorContext? input = EditorContext.Get(runspace.InstanceId);
            resizeContext = resizeContext with { RunspaceId = runspace.InstanceId, State = resizeContext.State with {
                ViMode = input?.ViMode,
            } };
            string resized = PromptRenderer.Render(resizingSession.layout, resizeContext, width, false, out string resizedSymbol);
            resizingSession.drawnWidth = width;
            resizingSession.drawnHeight = Terminal.Height;
            UpdatePromptOptions(resizingSession, resizingSession.layout.Rows, PromptRenderer.PromptText(resizingSession.layout, resizeContext, resizedSymbol));
            resizingSession.viMode = input?.ViMode;
            resizingSession.transientPrompt = PromptRenderer.Render(resizingSession.layout, resizeContext, width, true, out string transientSymbol);
            resizingSession.transientPromptText = PromptRenderer.PromptText(resizingSession.layout, resizeContext, transientSymbol);
            return resized + "\e[0J";
        }
        StatusLineActivity.BeginPrompt(runspace.InstanceId);
        StatusLineActivity.PromptReady(runspace.InstanceId);
        if (!Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            return "> ";
        }

        int? completedCode = null;
        TimeSpan? completedDuration = null;
        // The prompt wrapper already supplies the location below. Capture only the remaining
        // facts needed by either surface, rather than resolving the same provider path twice.
        SessionFacts facts = (session.layout.RequiredFacts | StatusLineUpdater.RequiredFacts(runspace.InstanceId)) & ~SessionFacts.Location;
        var state = StatusLineState.Capture(session.sessionState, facts);
        state = state with {
            LastExitCode = session.snapshot.LastExitCode,
            LastDuration = session.snapshot.LastDuration,
            ErrorCount = errorCount ?? state.ErrorCount,
            HistoryId = invocationHistoryId,
            Location = location.Path,
            FileSystemPath = location.Provider.Name == "FileSystem" ? location.ProviderPath : null,
        };
        if (history is not null && history.Id != session.historyId) {
            session.historyId = history.Id;
            int code = ResolveExitCode(success, exitCode);
            state = state with {
                LastExitCode = code,
                LastDuration = history.Duration
            };
            if (session.commandPending) {
                completedCode = code;
                completedDuration = history.Duration;
            }
        }
        else if (session.commandPending) {
            completedCode = success ? 0 : 1;
            state = state with { LastExitCode = completedCode };
        }

        // Without a new history entry the snapshot duration belongs to an earlier command.
        if (completedCode is { } result) {
            StatusLineUpdater.CommandCompleted(runspace.InstanceId, result, completedDuration);
        }
        session.commandPending = false;
        session.snapshot = state;
        StatusLineUpdater.UpdateSnapshot(runspace.InstanceId, state);
        StatusLineUpdater.Wake();
        var context = new BlockContext { State = state, IconSet = session.layout.Configuration.IconSet, PowerShellVersion = session.version, SlowProviderWait = TimeSpan.Zero };
        string prompt = PromptRenderer.Render(session.layout, context, width, false, out string promptSymbol);
        session.drawnWidth = width;
        session.drawnHeight = Terminal.Height;
        UpdatePromptOptions(session, session.layout.Rows, PromptRenderer.PromptText(session.layout, context, promptSymbol));
        if (session.layout.Configuration.Transient) {
            session.transientPrompt = PromptRenderer.Render(session.layout, context, width, true, out string transientSymbol);
            session.transientPromptText = PromptRenderer.PromptText(session.layout, context, transientSymbol);
        }

        // Windows Terminal creates a scrollbar entry at prompt start, even for input that never runs.
        session.deferPromptMarks = session.layout.Configuration.Transient &&
            session.Integration == ShellIntegration.Osc133 && session.profile.Terminal == "windowsterminal" &&
            session.installation?.Properties["ReadLine"]?.Value is ScriptBlock;
        string begin = ShellMarkers.Begin(session.profile, completedCode, state.FileSystemPath, session.promptMarked,
            session.layout.Configuration.TerminalProgress, markPrompt: !session.deferPromptMarks);
        session.promptMarked = !session.deferPromptMarks;
        return (session.contourContext?.Prompt(state.FileSystemPath, completedCode) ?? string.Empty) +
            begin +
            prompt + (session.deferPromptMarks ? string.Empty : session.profile.CommandStart);
    }

    /// <summary>Selects the compact rendering during PSReadLine's InvokePrompt callback.</summary>
    public static void BeginTransient(Runspace runspace) {
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            session.transient = true;
            session.transientMarks = true;
        }
    }

    /// <summary>Redraws accepted input, with shell marks only for nonblank input.</summary>
    public static bool TryBeginTransient(Runspace runspace, string? line) {
        if (line is null || !Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            return false;
        }

        session.transient = true;
        session.transientMarks = !string.IsNullOrWhiteSpace(line);
        return true;
    }

    /// <summary>Ends a transient redraw without changing command status.</summary>
    public static void EndTransient(Runspace runspace) {
        if (Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            session.transient = false;
        }
    }

    /// <summary>Records a failed cosmetic redraw without writing into the editor.</summary>
    public static void ReportRedrawIssue(string? issue) => LastRedrawIssue = issue;

    private static void UpdatePromptOptions(PromptSession session, int rows, string[] promptText) {
        if (session.installation?.Properties["Options"]?.Value is not { } options ||
            session.installation.Properties["OptionState"]?.Value is not { } state) { return; }
        // These are supported, public PSReadLine options, also exposed by Set-PSReadLineOption.
        PSObject optionObject = PSObject.AsPSObject(options);
        PSObject ownership = PSObject.AsPSObject(state);
        PSPropertyInfo count = optionObject.Properties["ExtraPromptLineCount"];
        if (Equals(count.Value, ownership.Properties["OwnedRows"].Value)) {
            count.Value = rows - 1;
            ownership.Properties["OwnedRows"].Value = rows - 1;
        }
        PSPropertyInfo text = optionObject.Properties["PromptText"];
        if (ReferenceEquals(text.Value, ownership.Properties["OwnedText"].Value)) {
            text.Value = promptText;
            ownership.Properties["OwnedText"].Value = promptText;
        }
    }

    /// <summary>Marks command execution after ReadLine has accepted a complete line.</summary>
    public static void CommandAccepted(Runspace runspace, string? line) {
        StatusLineActivity.CommandAccepted(runspace.InstanceId, line);
        if (string.IsNullOrWhiteSpace(line) || !Sessions.TryGetValue(runspace.InstanceId, out PromptSession? session)) {
            return;
        }

        session.commandPending = true;
        string boundary = session.deferPromptMarks && !session.promptMarked
            ? session.profile.PromptStart + session.profile.CommandStart : string.Empty;
        string sequence = boundary + ShellMarkers.Execute(session.profile, line, session.layout.Configuration.TerminalProgress) +
            (session.contourContext?.Execute(line, session.snapshot.FileSystemPath) ?? string.Empty);
        if (sequence.Length > 0) {
            WriteOptionalTerminal(sequence);
        }
    }

    private static void WriteOptionalTerminal(string sequence) {
        try {
            Terminal.Write(sequence);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or PlatformNotSupportedException) {
            LastTerminalError = exception.Message;
        }
    }

    private static int ResolveExitCode(bool success, object? exitCode) {
        if (success) {
            return 0;
        }

        if (exitCode is not null && LanguagePrimitives.TryConvertTo(exitCode, out int native) && native != 0) {
            return native;
        }

        return 1;
    }

    private const string InstallScript = """
        param($transient, $rows, $symbol)
        $oldPrompt = $function:global:prompt
        $oldReadLine = $function:global:PSConsoleHostReadLine
        $options = $null
        $optionState = $null
        $handlers = @()
        $readerState = [pscustomobject]@{ ExitRequested = $false }
        if (Get-Module PSReadLine) {
            $options = Get-PSReadLineOption
            $ownedText = [string[]]@($symbol)
            $optionState = [pscustomobject]@{
                OriginalRows = $options.ExtraPromptLineCount; OwnedRows = $rows - 1
                OriginalText = $options.PromptText; OwnedText = $ownedText
            }
            Set-PSReadLineOption -ExtraPromptLineCount ($rows - 1) -PromptText $ownedText
        }
        elseif ($transient) { Write-Warning 'Transient prompt requires PSReadLine to be loaded.' }
        $prompt = {
            $previousSuccess = $?
            $previousExit = $global:LASTEXITCODE
            $sessionErrors = $global:Error.Count
            [StatusLine.PromptSession]::Render(
                [System.Management.Automation.Runspaces.Runspace]::DefaultRunspace,
                $previousSuccess, $previousExit, $executionContext.SessionState.Path.CurrentLocation,
                (Microsoft.PowerShell.Core\Get-History -Count 1), $sessionErrors, $MyInvocation.HistoryId)
        }
        Set-Item function:global:prompt $prompt
        $repaint = {
            $text = $null
            $cursor = 0
            [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$text, [ref]$cursor)
            # An empty buffer's current cursor is its input anchor, including restored scrollback.
            if ($text.Length -eq 0) {
                $row = [Console]::GetCursorPosition().Item2 - $options.ExtraPromptLineCount
                if ($row -lt [Console]::WindowTop) { throw 'The prompt origin is outside the visible buffer.' }
                [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt($null, $row)
            }
            else {
                # Public cursor movement reconciles PSReadLine's pending resize without editing text.
                [Microsoft.PowerShell.PSConsoleReadLine]::SetCursorPosition($cursor)
                [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt()
            }
        }.GetNewClosure()
        $idleRefresh = [bool]($oldReadLine -and $options -and -not $options.ScreenReaderModeEnabled -and
            -not [Console]::IsInputRedirected -and -not [Console]::IsOutputRedirected)
        $readLine = $null
        if ($oldReadLine) {
            $readLine = {
                $runspace = [System.Management.Automation.Runspaces.Runspace]::DefaultRunspace
                $readerState.ExitRequested = $false
                [StatusLine.StatusLineActivity]::BeginReadLine($runspace.InstanceId)
                try {
                    [StatusLine.PromptSession]::SetReading($runspace, $true)
                    $line = & $oldReadLine
                }
                finally {
                    [StatusLine.PromptSession]::SetReading($runspace, $false)
                    [StatusLine.StatusLineActivity]::EndReadLine($runspace.InstanceId)
                }
                if ($readerState.ExitRequested) { $line = 'exit' }
                [StatusLine.PromptSession]::CommandAccepted($runspace, $line)
                $line
            }.GetNewClosure()
            Set-Item function:global:PSConsoleHostReadLine $readLine
        }
        if ($options -and -not $options.ScreenReaderModeEnabled) {
            # Custom scripts and validating handlers retain their existing semantics.
            # They can opt into transience through TryBeginTransient/EndTransient around InvokePrompt.
            $nativeFunctions = @('AcceptLine', 'ViAcceptLine', 'AcceptAndGetNext', 'CancelLine', 'CopyOrCancelLine')
            if ($oldReadLine) { $nativeFunctions += 'ViAcceptLineOrExit' }
            foreach ($handler in (Get-PSReadLineKeyHandler -Bound | Where-Object Function -in $nativeFunctions)) {
                $nativeFunction = $handler.Function
                $cancelling = $nativeFunction -in 'CancelLine', 'CopyOrCancelLine'
                $name = $(if ($cancelling) { 'StatusLineCancel_' } else { 'StatusLineAccept_' }) + [guid]::NewGuid().ToString('N')
                $callback = {
                    param($key, $arg)
                    $runspace = [System.Management.Automation.Runspaces.Runspace]::DefaultRunspace
                    try {
                        $eligible = $true
                        $text = ''
                        if ($cancelling) {
                            $selectionStart = -1
                            $selectionLength = 0
                            [Microsoft.PowerShell.PSConsoleReadLine]::GetSelectionState([ref]$selectionStart, [ref]$selectionLength)
                            $eligible = $nativeFunction -eq 'CancelLine' -or $selectionStart -lt 0
                        }
                        else {
                            $ast = $null
                            $tokens = $null
                            $parseErrors = $null
                            $cursor = 0
                            [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$ast, [ref]$tokens, [ref]$parseErrors, [ref]$cursor)
                            $eligible = -not @($parseErrors | Where-Object IncompleteInput).Count
                            $text = $ast.Extent.Text
                            if ($nativeFunction -eq 'ViAcceptLineOrExit' -and $text.Length -eq 0) { $eligible = $false }
                        }
                        if ($eligible -and [StatusLine.PromptSession]::IsTransientEnabled($runspace) -and
                            [StatusLine.PromptSession]::TryBeginTransient($runspace, $text)) {
                            [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt()
                            [StatusLine.PromptSession]::ReportRedrawIssue($null)
                        }
                    }
                    catch { [StatusLine.PromptSession]::ReportRedrawIssue($_.Exception.Message) }
                    finally {
                        try {
                            if ($eligible) { [StatusLine.PromptSession]::SetReading($runspace, $false) }
                            # Acceptance/cancellation forces deferred paste rendering inside PSReadLine.
                            switch ($nativeFunction) {
                                'AcceptLine' { [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine($key, $arg) }
                                'ViAcceptLine' { [Microsoft.PowerShell.PSConsoleReadLine]::ViAcceptLine($key, $arg) }
                                'ViAcceptLineOrExit' {
                                    if ($text.Length -eq 0) {
                                        # PSReadLine returns 'exit' for EOF. Its native ExitException
                                        # would become a custom-handler error through a ScriptBlock.
                                        $readerState.ExitRequested = $true
                                        [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine($key, $arg)
                                    }
                                    else { [Microsoft.PowerShell.PSConsoleReadLine]::ViAcceptLineOrExit($key, $arg) }
                                }
                                'AcceptAndGetNext' { [Microsoft.PowerShell.PSConsoleReadLine]::AcceptAndGetNext($key, $arg) }
                                'CancelLine' { [Microsoft.PowerShell.PSConsoleReadLine]::CancelLine($key, $arg) }
                                'CopyOrCancelLine' { [Microsoft.PowerShell.PSConsoleReadLine]::CopyOrCancelLine($key, $arg) }
                            }
                        }
                        finally { [StatusLine.PromptSession]::EndTransient($runspace) }
                    }
                }.GetNewClosure()
                $binding = @{ Chord = $handler.Key.Trim([char[]]'<>'); ScriptBlock = $callback; BriefDescription = $name }
                if ($options.EditMode -eq 'Vi') { $binding.ViMode = if ($handler.Key.StartsWith('<')) { 'Command' } else { 'Insert' } }
                Set-PSReadLineKeyHandler @binding
                $handlers += [pscustomobject]@{ Key = $handler.Key; Chord = $binding.Chord; ViMode = $binding.ViMode; Function = $nativeFunction; Name = $name }
            }
        }
        [pscustomobject]@{ OldPrompt = $oldPrompt; Prompt = $prompt; OldReadLine = $oldReadLine; ReadLine = $readLine; Options = $options; OptionState = $optionState; IdleRefresh = $idleRefresh; Handlers = $handlers; Repaint = $repaint }
        """;

    private const string UninstallScript = """
        param($installation)
        $ownsPrompt = $function:global:prompt -eq $installation.Prompt
        if ($ownsPrompt -and $installation.OptionState) {
            $state = $installation.OptionState
            if ($installation.Options.ExtraPromptLineCount -eq $state.OwnedRows) {
                $installation.Options.ExtraPromptLineCount = $state.OriginalRows
            }
            if ([object]::ReferenceEquals($installation.Options.PromptText, $state.OwnedText)) {
                $installation.Options.PromptText = $state.OriginalText
            }
        }
        foreach ($saved in $installation.Handlers) {
            $current = Get-PSReadLineKeyHandler -Chord $saved.Chord | Where-Object Key -CEQ $saved.Key
            if ($current.Function -eq $saved.Name) {
                $binding = @{ Chord = $saved.Chord; Function = $saved.Function }
                if ($saved.ViMode) { $binding.ViMode = $saved.ViMode }
                Set-PSReadLineKeyHandler @binding
            }
        }
        if ($ownsPrompt) {
            if ($installation.OldPrompt) { Set-Item function:global:prompt $installation.OldPrompt }
            else { Remove-Item function:global:prompt -ErrorAction Ignore }
        }
        if ($installation.ReadLine -and $function:global:PSConsoleHostReadLine -eq $installation.ReadLine) {
            Set-Item function:global:PSConsoleHostReadLine $installation.OldReadLine
        }
        """;
}
