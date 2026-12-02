using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace StatusLine;

/// <summary>
/// One reader-time timer per runspace for editor observation, idle prompt resize and status frame flushes.
/// The event action is a single static call, so each tick runs no cmdlets on the foreground runspace.
/// </summary>
public static class ForegroundRefresh {
    [Flags]
    internal enum Consumer {
        None = 0,
        StatusLine = 1,
        Prompt = 2,
    }

    private sealed class Entry(System.Timers.Timer timer, PSEventManager events, PSEventSubscriber subscription) {
        internal System.Timers.Timer Timer { get; } = timer;
        internal PSEventManager Events { get; } = events;
        internal PSEventSubscriber Subscription { get; } = subscription;
        internal Consumer Consumers { get; set; }
    }

    private static readonly ConcurrentDictionary<Guid, Entry> Entries = new();
    private static readonly Lock Gate = new();
    private const double IntervalMilliseconds = 300;

    internal static void Attach(Guid owner, PSEventManager events, Consumer consumer) {
        lock (Gate) {
            if (!Entries.TryGetValue(owner, out Entry? entry)) {
                var timer = new System.Timers.Timer(IntervalMilliseconds);
                // Script actions run on the subscribing runspace; delegate handlers could run on worker threads.
                PSEventSubscriber subscription = events.SubscribeEvent(timer, "Elapsed", "StatusLine.ForegroundRefresh", null,
                    ScriptBlock.Create($"[StatusLine.ForegroundRefresh]::Tick([guid]'{owner}')"), true, false);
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

    /// <summary>The owner runspace closed: dispose the timer without touching its event manager.</summary>
    internal static void Release(Guid owner) {
        if (Entries.TryRemove(owner, out Entry? entry)) {
            entry.Timer.Dispose();
        }
    }

    /// <summary>Ticks only while a reader owns input; nested reader wrappers start and stop it in order.</summary>
    internal static void SetReading(Guid owner, bool reading) {
        if (Entries.TryGetValue(owner, out Entry? entry)) {
            entry.Timer.Enabled = reading;
        }
    }

    /// <summary>Runs on the owner runspace from the timer's event action. Each step checks its own owner state.</summary>
    public static void Tick(Guid owner) {
        if (Runspace.DefaultRunspace is not { } runspace || runspace.InstanceId != owner) {
            return;
        }

        // Accepted input and completion menus own the editor; leave both untouched.
        if (PSReadLineRepaint.Loaded is { } editor && editor.IsEditing()) {
            if (StatusLineActivity.NeedsObservation(owner)) {
                StatusLineActivity.ObserveEditorMode(owner, editor.ViMode());
            }
            PromptSession.RefreshIdle(runspace, editor);
        }
        StatusLineUpdater.FlushHost(owner);
    }
}
