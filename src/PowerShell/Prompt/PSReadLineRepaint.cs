using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace StatusLine;

internal sealed class PSReadLineRepaint {
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly ConcurrentDictionary<Type, PSReadLineRepaint?> Editors = new();

    private readonly Func<object?> getSingleton;
    private readonly Action<object> finishRepaint;
    private readonly Func<object, int>? initialRow;
    private readonly Func<object, int>? synchronizedInitialRow;
    private readonly Func<object, bool>? isEditing;
    private readonly Func<bool>? isViMode;
    private readonly Func<bool>? inViCommandMode;
    private readonly MethodInfo? invokePrompt;
    private object? singleton;

    private PSReadLineRepaint(Type type, FieldInfo field, FieldInfo waiting, MethodInfo render) {
        getSingleton = Expression.Lambda<Func<object?>>(
            Expression.Convert(Expression.Field(null, field), typeof(object))).Compile();
        ParameterExpression editor = Expression.Parameter(typeof(object));
        UnaryExpression instance = Expression.Convert(editor, type);
        finishRepaint = Expression.Lambda<Action<object>>(
            Expression.IfThen(Expression.Field(instance, waiting), Expression.Call(instance, render, Expression.Constant(true))),
            editor).Compile();
        if (type.GetField("_initialY", Instance) is { } row && row.FieldType == typeof(int)) {
            initialRow = Expression.Lambda<Func<object, int>>(Expression.Field(instance, row), editor).Compile();
            if (type.GetField("_handlePotentialResizing", Instance) is { FieldType: var resizingType } resizing && resizingType == typeof(bool) &&
                type.GetMethod("RecomputeInitialCoords", Instance, [typeof(bool)]) is { ReturnType: var returnType } recompute && returnType == typeof(void)) {
                synchronizedInitialRow = Expression.Lambda<Func<object, int>>(
                    Expression.Block(Expression.Assign(Expression.Field(instance, resizing), Expression.Constant(true)),
                        Expression.Call(instance, recompute, Expression.Constant(false)), Expression.Field(instance, row)), editor).Compile();
            }
        }
        if (type.GetField("_readLineReady", Instance) is { FieldType: var readyType } ready && readyType == typeof(bool) &&
            type.GetField("_inputAccepted", Instance) is { FieldType: var acceptedType } accepted && acceptedType == typeof(bool) &&
            type.GetField("_visualSelectionCommandCount", Instance) is { FieldType: var selectionType } selection && selectionType == typeof(int)) {
            isEditing = Expression.Lambda<Func<object, bool>>(
                Expression.AndAlso(Expression.AndAlso(Expression.Field(instance, ready), Expression.Not(Expression.Field(instance, accepted))),
                    Expression.Equal(Expression.Field(instance, selection), Expression.Constant(0))), editor).Compile();
        }
        const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;
        if (type.GetMethod("GetOptions", PublicStatic, Type.EmptyTypes) is { } getOptions &&
            getOptions.ReturnType.GetProperty("EditMode") is { PropertyType.IsEnum: true } editMode &&
            Enum.GetNames(editMode.PropertyType).Contains("Vi") &&
            type.GetMethod("InViCommandMode", PublicStatic, Type.EmptyTypes) is { ReturnType: var commandModeType } commandMode && commandModeType == typeof(bool)) {
            isViMode = Expression.Lambda<Func<bool>>(Expression.Equal(
                Expression.Property(Expression.Call(getOptions), editMode),
                Expression.Constant(Enum.Parse(editMode.PropertyType, "Vi")))).Compile();
            inViCommandMode = commandMode.CreateDelegate<Func<bool>>();
        }
        invokePrompt = type.GetMethod("InvokePrompt", BindingFlags.Public | BindingFlags.Static, [typeof(ConsoleKeyInfo?), typeof(object)]);
        Repaint = TryRepaint;
    }

    internal static PSReadLineRepaint? Get(Type type) => Editors.GetOrAdd(type, static editorType => {
        try {
            FieldInfo? field = editorType.GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo? waiting = editorType.GetField("_waitingToRender", Instance);
            MethodInfo? render = editorType.GetMethod("Render", Instance, [typeof(bool)]);
            return field?.FieldType == editorType && waiting?.FieldType == typeof(bool) && render?.ReturnType == typeof(void)
                ? new PSReadLineRepaint(editorType, field, waiting, render)
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            return null;
        }
    });

    internal Func<bool> Repaint { get; }

    // ReadLine can still own the stack after AcceptLine has cleared predictions and moved
    // to the output row. A timer must not restore input or predictions in that interval.
    // Completion menus also own a visual selection and their own rendering loop.
    internal bool IsEditing() {
        if (isEditing is null) { return false; }
        try {
            return getSingleton() is { } editor && isEditing(editor);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            return false;
        }
    }

    internal int? GetInitialRow(bool synchronize = false) {
        // A height increase can restore scrollback above the cursor. Reconcile with
        // PSReadLine's old render data before trusting its saved row for any erasure.
        Func<object, int>? readRow = synchronize ? synchronizedInitialRow : initialRow;
        if (readRow is null || (synchronize && !IsEditing())) {
            return null;
        }
        try {
            return getSingleton() is { } editor ? readRow(editor) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            return null;
        }
    }

    /// <summary>Finds the loaded PSReadLine editor without importing it or running a command.</summary>
    internal static PSReadLineRepaint? Loaded {
        get {
            if (loaded is { } cached) { return cached; }
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                if (assembly.GetName().Name?.StartsWith("Microsoft.PowerShell.PSReadLine", StringComparison.Ordinal) == true &&
                    assembly.GetType("Microsoft.PowerShell.PSConsoleReadLine", throwOnError: false) is { } type) {
                    return loaded = Get(type);
                }
            }
            return null;
        }
    }
    private static PSReadLineRepaint? loaded;

    /// <summary>Vi mode name, or null outside Vi editing. Uses PSReadLine's option singleton, not Get-PSReadLineOption.</summary>
    internal string? ViMode() {
        if (isViMode is null || inViCommandMode is null) { return null; }
        try {
            return isViMode() ? inViCommandMode() ? "NORMAL" : "INSERT" : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            return null;
        }
    }

    /// <summary>Redraws the prompt and current input at a screen row.</summary>
    internal void InvokePrompt(int row) => invokePrompt?.Invoke(null, [null, row]);

    private bool TryRepaint() {
        object? editor = Volatile.Read(ref singleton);
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                editor ??= getSingleton();
                if (editor is not null) {
                    Volatile.Write(ref singleton, editor);
                    finishRepaint(editor);
                    return true;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                Interlocked.CompareExchange(ref singleton, null, editor);
                editor = null;
            }
        }
        return false;
    }
}
