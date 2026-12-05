namespace StatusLine;

/// <summary>Terminal detection and output shared by the cmdlets and the background updater.</summary>
internal static class Terminal {
    private static readonly Lock WriteLock = new();
    internal sealed record Geometry(int Width, int Height);
    private static Geometry geometry = new(120, 0);

    public static bool IsContour =>
        TerminalCapabilities.Detect().Name.Equals("contour", StringComparison.OrdinalIgnoreCase);

    public static bool CanWrite(bool force) =>
        force || (TerminalCapabilities.Detect().HostWritableStatusLine && !Console.IsOutputRedirected);

    public static int Width => Volatile.Read(ref geometry).Width;
    public static int Height => Volatile.Read(ref geometry).Height;

    // Called only by foreground commands, prompt rendering, and reader-time wake-ups.
    internal static void CaptureSize() {
        try {
            lock (Console.Out) {
                int width = Console.WindowWidth;
                int height = Console.WindowHeight;
                if (width > 0) { PublishSize(width, height); }
            }
        }
        catch (Exception exception) when (exception is IOException or PlatformNotSupportedException) { }
    }

    internal static void PublishSize(int width, int height) {
        Geometry current = Volatile.Read(ref geometry);
        if (width > 0 && (current.Width != width || current.Height != height)) {
            Volatile.Write(ref geometry, new(width, height));
        }
    }

    /// <summary>Writes the whole sequence in one call so the terminal sees it as a single chunk.</summary>
    public static void Write(string sequence) => Write(sequence.AsSpan());

    public static void Write(ReadOnlySpan<char> sequence) {
        lock (WriteLock) {
            lock (Console.Out) {
                Console.Out.Write(sequence);
                Console.Out.Flush();
            }
        }
    }
}
