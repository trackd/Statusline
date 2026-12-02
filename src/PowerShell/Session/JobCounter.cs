using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management.Automation;

namespace StatusLine;

/// <summary>
/// Counts active jobs with Get-Job on the owning runspace. Thread jobs live in job source adapters
/// that the SDK does not expose, so idle ticks reuse a recent count instead of running a pipeline each time.
/// </summary>
internal static class JobCounter {
    internal static readonly TimeSpan IdleAge = TimeSpan.FromSeconds(1);
    private static readonly ConcurrentDictionary<Guid, (int Count, long Timestamp)> Counts = new();

    /// <summary>Must run on the owner's pipeline thread; <paramref name="maxAge"/> zero always counts again.</summary>
    internal static int Count(Guid owner, TimeSpan maxAge) {
        long now = Stopwatch.GetTimestamp();
        if (maxAge > TimeSpan.Zero && Counts.TryGetValue(owner, out var cached) &&
            Stopwatch.GetElapsedTime(cached.Timestamp, now) < maxAge) {
            return cached.Count;
        }

        using var shell = PowerShell.Create(RunspaceMode.CurrentRunspace);
        int count = shell.AddCommand("Microsoft.PowerShell.Core\\Get-Job").Invoke<Job>()
            .Count(job => job.JobStateInfo.State is JobState.Running or JobState.Blocked or JobState.Suspended);
        Counts[owner] = (count, now);
        return count;
    }

    internal static void Release(Guid owner) => Counts.TryRemove(owner, out _);
}
