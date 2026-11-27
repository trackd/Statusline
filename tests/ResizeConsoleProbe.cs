using System;
using System.Collections.Generic;
using System.Reflection;

// Implement PSReadLine's public console interface without binding the test to
// an installed PSReadLine assembly version at compilation time.
public class ResizeConsoleProbe : DispatchProxy {
    public int Width { get; set; }
    public int Height { get; set; }
    public int CursorX { get; set; }
    public int CursorY { get; set; }
    public List<string> Writes { get; } = new();

    protected override object Invoke(MethodInfo method, object[] arguments) {
        switch (method.Name) {
            case "get_BufferWidth": return Width;
            case "get_BufferHeight": return Height;
            case "get_CursorLeft": return CursorX;
            case "get_CursorTop": return CursorY;
            case "Write":
            case "WriteLine": Writes.Add(arguments[0]?.ToString() ?? ""); return null;
            default: throw new NotSupportedException(method.Name);
        }
    }
}
