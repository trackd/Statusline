using System.Globalization;

namespace StatusLine.Cli;

// Fish cannot watch a descriptor from its reader. Regular files let its signal
// handler exchange snapshots without a child process or a blocking FIFO open.
internal sealed class EditorMailbox : IDisposable {
    private readonly string directory;
    private readonly char[] buffer = new char[SessionProtocol.MaximumMessage + 1];
    private long revision = -1;
    private bool disposed;
    internal string InputPath { get; }
    internal string OutputPath { get; }

    internal EditorMailbox() {
        if (OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("Editor mailboxes require Unix."); }
        directory = Directory.CreateTempSubdirectory("statusline-editor-").FullName;
        InputPath = Path.Combine(directory, "input");
        OutputPath = Path.Combine(directory, "output");
        try {
            CreateFile(InputPath, string.Empty);
            CreateFile(OutputPath, "-1\0\0");
        }
        catch { Dispose(); throw; }
    }

    internal SessionRequest? Read(SessionRequest template) {
        try {
            using var reader = new StreamReader(InputPath);
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            if (count == buffer.Length) { return null; }
            string[] fields = new string(buffer, 0, count).Split('\0');
            // The repeated revision detects interrupted writes and mixed snapshots.
            if (fields.Length != 10 || fields[9].Length != 0 || fields[0] != fields[8] || !fields[1].EndsWith('\n') ||
                !long.TryParse(fields[0], CultureInfo.InvariantCulture, out long next) || next <= revision ||
                !int.TryParse(fields[2], CultureInfo.InvariantCulture, out int cursor) || cursor < 0 || cursor >= fields[1].Length ||
                !int.TryParse(fields[4], CultureInfo.InvariantCulture, out int jobs) || jobs < 0 ||
                !int.TryParse(fields[6], CultureInfo.InvariantCulture, out int width) || width is < 2 or > 10000 ||
                !Path.IsPathFullyQualified(fields[7])) { return null; }
            revision = next;
            return new() {
                // Remove only commandline's output newline, preserving buffer newlines.
                Command = "edit", Shell = "fish", CommandLine = fields[1][..^1], InputCursor = cursor,
                InputRevision = next, InputMode = fields[3], JobCount = jobs, InputCommand = fields[5],
                Width = width, Path = fields[7], Status = template.Status, Duration = template.Duration,
                EnvironmentKey = template.EnvironmentKey, ExternalIntegration = template.ExternalIntegration,
            };
        }
        catch (IOException) { return null; }
    }

    internal void Write(SessionResponse response) {
        string temporary = OutputPath + ".tmp";
        try {
            CreateFile(temporary, response.InputRevision?.ToString(CultureInfo.InvariantCulture) + "\0" + response.Output + "\0");
            File.Move(temporary, OutputPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void CreateFile(string path, string text) {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }

    public void Dispose() {
        if (disposed) { return; }
        disposed = true;
        File.Delete(InputPath);
        File.Delete(OutputPath);
        File.Delete(OutputPath + ".tmp");
        Directory.Delete(directory);
    }
}
