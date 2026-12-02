using System.Management.Automation;

namespace StatusLine;

/// <summary>Stops the updater and disposes script definition runspaces when the module is removed.</summary>
public sealed class ModuleCleanup : IModuleAssemblyCleanup, IModuleAssemblyInitializer {
    public void OnImport() {
        var sessionState = new SessionState();
        if (System.Management.Automation.Runspaces.Runspace.DefaultRunspace is { } runspace) {
            // Script-block pool runspaces identify themselves in Get-Runspace. ISS variables are
            // not bound yet while modules import, so read the entry from the session state itself.
            if (runspace.InitialSessionState?.Variables[ScriptBlockRuntime.RunspaceNameVariable] is { Count: > 0 } entries &&
                entries[0].Value is string name) {
                runspace.Name = name;
            }
            RunspaceLifecycle.Track(runspace);
        }

        PathInfo location = sessionState.Path.CurrentLocation;
        if (location.Provider.Name == "FileSystem") {
            DirectoryDisplay.Initialize(location.ProviderPath);
        }
    }

    public void OnRemove(PSModuleInfo psModuleInfo) {
        bool stopped = false;
        try {
            StatusLineUpdater.Stop();
            stopped = !StatusLineUpdater.IsRunning;
        }
        finally {
            try {
                if (System.Management.Automation.Runspaces.Runspace.DefaultRunspace is { } runspace) {
                    try {
                        PromptSession.Disable(runspace);
                    }
                    finally {
                        RunspaceLifecycle.Untrack(runspace);
                    }
                }
            }
            finally {
                ScriptBlockRuntime.Reset();
                if (stopped) {
                    GpuSampler.Shared.Reset();
                }
            }
        }
    }
}
