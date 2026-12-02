using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace StatusLine;

/// <summary>Conditional visibility shared by CLI block settings and PowerShell block definitions.</summary>
internal readonly record struct BlockVisibility(int MinimumWidth, int MaximumWidth, int MinimumDurationMilliseconds,
    bool SshOnly, string[] DetectFiles) {
    // Read on use: only SSH-only blocks pay for it, and sessions may set the markers later.
    private static bool IsSsh => Array.Exists(["SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY"],
        static name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)));

    /// <summary>Zero MaximumWidth disables the upper limit; DetectFiles needs one name in the current directory.</summary>
    internal bool IsVisible(StatusLineState state, int width) =>
        width >= MinimumWidth && (MaximumWidth == 0 || width <= MaximumWidth) &&
        (MinimumDurationMilliseconds == 0 || state.LastDuration?.TotalMilliseconds >= MinimumDurationMilliseconds) &&
        (!SshOnly || IsSsh) &&
        (DetectFiles.Length == 0 || state.FileSystemPath is { } path && ProjectFiles.AnyExists(state, path, DetectFiles));

    internal static bool IsValidFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Path.GetFileName(name) == name && name is not ("." or "..");
}

/// <summary>
/// File existence cached per session snapshot: idle repaints reuse one snapshot several times a
/// second, while each prompt or command captures a new one and so checks the directory again.
/// </summary>
internal static class ProjectFiles {
    private static readonly ConditionalWeakTable<StatusLineState, ConcurrentDictionary<string, bool>> Snapshots = new();

    internal static bool AnyExists(StatusLineState state, string directory, string[] names) {
        ConcurrentDictionary<string, bool> known = Snapshots.GetValue(state, static _ => new(StringComparer.Ordinal));
        foreach (string name in names) {
            if (known.GetOrAdd(name, static (name, directory) => File.Exists(Path.Combine(directory, name)), directory)) {
                return true;
            }
        }
        return false;
    }
}
