using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Test-only adapter: feed this process's console, never another terminal window.
public static class ConsoleProbe {
    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X; public short Y; }
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct InputRecord {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(14)] public char UnicodeChar;
        [FieldOffset(16)] public uint ControlKeyState;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("user32.dll", EntryPoint = "VkKeyScanW", CharSet = CharSet.Unicode)]
    private static extern short VirtualKeyForCharacter(char character);
    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleOutputCharacterW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadCharacters(IntPtr handle, [Out] char[] text, uint length, Coord position, out uint read);
    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteConsoleInput(IntPtr handle, InputRecord[] records, uint count, out uint written);

    public static string[] ReadRows(int width, int height) {
        var rows = new string[height];
        for (short y = 0; y < height; y++) {
            var text = new char[width];
            if (!ReadCharacters(GetStdHandle(-11), text, (uint)width, new Coord { Y = y }, out uint read)) {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            rows[y] = new string(text, 0, (int)read).TrimEnd();
        }
        return rows;
    }

    public static void Type(string text) {
        var records = new InputRecord[text.Length * 2];
        for (int i = 0; i < text.Length; i++) {
            short key = VirtualKeyForCharacter(text[i]);
            var record = new InputRecord { EventType = 1, KeyDown = 1, RepeatCount = 1,
                VirtualKey = key == -1 ? (ushort)0 : (ushort)(key & 255), UnicodeChar = text[i],
                ControlKeyState = key == -1 ? 0u :
                    ((key & 256) != 0 ? 0x10u : 0u) | ((key & 512) != 0 ? 0x08u : 0u) | ((key & 1024) != 0 ? 0x02u : 0u) };
            records[i * 2] = record;
            record.KeyDown = 0;
            records[i * 2 + 1] = record;
        }
        if (!WriteConsoleInput(GetStdHandle(-10), records, (uint)records.Length, out uint written) || written != records.Length) {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}

public sealed class ConsoleFrameProbe(TextWriter target) : TextWriter {
    private int frames;
    public int Frames => Volatile.Read(ref frames);
    public override Encoding Encoding => target.Encoding;
    public override void Write(char value) => target.Write(value);
    public override void Write(string value) { if (value is not null) { Write(value.AsSpan()); } }
    public override void Write(ReadOnlySpan<char> value) {
        // The probe host need not implement DEC status displays. Count complete frames,
        // but keep their cursor controls out of the PSReadLine editing area.
        if (value.Contains("\u001b[1$}", StringComparison.Ordinal)) { Interlocked.Increment(ref frames); return; }
        target.Write(value);
    }
    public override void Flush() => target.Flush();
}
