using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace StatusLine;

/// <summary>Queues reader-time wake-ups; all editor and console work runs on the owning runspace.</summary>
public static class ForegroundRefresh {
    [Flags]
    internal enum Consumer { None = 0, StatusLine = 1, Prompt = 2 }

    private sealed class Entry(System.Timers.Timer timer, PSEventManager events, PSEventSubscriber subscription) {
        internal System.Timers.Timer Timer { get; } = timer;
        internal PSEventManager Events { get; } = events;
        internal PSEventSubscriber Subscription { get; } = subscription;
        internal Consumer Consumers { get; set; }
        internal bool Reading { get; set; }
    }

    private static readonly ConcurrentDictionary<Guid, Entry> Entries = new();
    private static readonly Lock Gate = new();

    internal static void Attach(Guid owner, PSEventManager events, Consumer consumer) {
        lock (Gate) {
            if (!Entries.TryGetValue(owner, out Entry? entry)) {
                // PSReadLine's OnIdle is empty-buffer-only. The timer only queues a supported
                // engine event; its ScriptBlock runs on the reader's runspace, never the timer thread.
                var timer = new System.Timers.Timer(300);
                ScriptBlock action = ScriptBlock.Create($$"""
                    if (-not [StatusLine.ForegroundRefresh]::IsReading([guid]'{{owner}}')) { return }
                    $mode = $null
                    $canRepaint = $true
                    if ((Get-Module PSReadLine) -and (Get-PSReadLineOption).EditMode -eq 'Vi') {
                        $mode = if ([Microsoft.PowerShell.PSConsoleReadLine]::InViCommandMode()) { 'NORMAL' } else { 'INSERT' }
                    }
                    if (Get-Module PSReadLine) {
                        $selectionStart = -1
                        $selectionLength = 0
                        [Microsoft.PowerShell.PSConsoleReadLine]::GetSelectionState([ref]$selectionStart, [ref]$selectionLength)
                        $canRepaint = $selectionStart -lt 0
                    }
                    [StatusLine.ForegroundRefresh]::Tick([guid]'{{owner}}', $mode, $canRepaint)
                    """);
                PSEventSubscriber subscription = events.SubscribeEvent(timer, "Elapsed", "StatusLine.ForegroundRefresh", null, action, true, false);
                Entries[owner] = entry = new(timer, events, subscription);
            }
            entry.Consumers |= consumer;
        }
    }

    internal static void Detach(Guid owner, Consumer consumer) {
        lock (Gate) {
            if (!Entries.TryGetValue(owner, out Entry? entry)) { return; }
            entry.Consumers &= ~consumer;
            if (entry.Consumers != Consumer.None) { return; }
            Entries.TryRemove(owner, out _);
            entry.Timer.Stop();
            entry.Timer.Dispose();
            entry.Events.UnsubscribeEvent(entry.Subscription);
        }
    }

    internal static void Release(Guid owner) {
        if (Entries.TryRemove(owner, out Entry? entry)) { entry.Timer.Dispose(); }
    }

    internal static void SetReading(Guid owner, bool reading) {
        if (Entries.TryGetValue(owner, out Entry? entry)) {
            entry.Reading = reading;
            entry.Timer.Enabled = reading;
        }
    }

    /// <summary>Rejects late wake-ups after acceptance, cancellation, or reader teardown.</summary>
    public static bool IsReading(Guid owner) => Entries.TryGetValue(owner, out Entry? entry) && entry.Reading;

    /// <summary>Runs on the reader's runspace; queued events outside a reader do no console work.</summary>
    public static void Tick(Guid owner, string? mode = null, bool canRepaint = true) {
        if (Runspace.DefaultRunspace is not { } runspace || runspace.InstanceId != owner ||
            !Entries.TryGetValue(owner, out Entry? entry) || !entry.Reading) { return; }

        Terminal.CaptureSize();
        if (StatusLineActivity.NeedsObservation(owner)) {
            StatusLineActivity.ObserveEditorMode(owner, mode);
        }
        if (canRepaint) { PromptSession.RefreshIdle(runspace); }
        StatusLineUpdater.FlushHost(owner);
    }
}
