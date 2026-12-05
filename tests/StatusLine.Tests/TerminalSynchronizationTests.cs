using System.Drawing;
using System.Reflection;
using StatusLine.Blocks.Execution;
using StatusLine.Refreshing;
using Xunit;

namespace StatusLine.Tests;

[CollectionDefinition("Terminal synchronization", DisableParallelization = true)]
public sealed class TerminalSynchronizationCollection;

[Collection("Terminal synchronization")]
public sealed class TerminalSynchronizationTests {
    [Fact]
    public void WorkerReadsPublishedGeometryWithoutQueryingTheConsole() {
        int originalWidth = Terminal.Width;
        int originalHeight = Terminal.Height;
        try {
            Terminal.PublishSize(73, 21);
            int width = 0, height = 0;
            AssertCompletesWhileOutputLocked(() => { width = Terminal.Width; height = Terminal.Height; });
            Assert.Equal(73, width);
            Assert.Equal(21, height);
        }
        finally { Terminal.PublishSize(originalWidth, originalHeight); }
    }

    [Fact]
    public void ActiveBlockCollectionUsesPublishedGeometry() {
        using var definition = new StatusLineBlockDefinition("clock", "", TimeSpan.Zero, StatusLineBlockKind.Clock);
        UpdaterOptions options = Options() with { Selection = BlockSelector.Parse([definition]) };
        using var state = new UpdaterState(options, "");
        MethodInfo collect = typeof(StatusLineUpdater).GetMethod("CreateBlocks", BindingFlags.Static | BindingFlags.NonPublic)!;
        AssertCompletesWhileOutputLocked(() => collect.Invoke(null, [options]));
    }

    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    [InlineData("command", false)]
    [InlineData("command", true)]
    [InlineData("foreground", false)]
    [InlineData("foreground", true)]
    [InlineData("stale", false)]
    public void SuppressedOutputDoesNotQueryDimensions(string reason, bool flush) {
        using var cancellation = new CancellationTokenSource();
        UpdaterOptions options = Options();
        using var state = new UpdaterState(options, reason);
        if (reason == "cancelled") { cancellation.Cancel(); }
        var output = new StatusLineOutput(options, false, cancellation.Token);
        output.Render([], 80, StatusLineFraming.HostWritable);

        AssertCompletesWhileOutputLocked(() => {
            if (flush) { output.FlushPending(); }
            else { output.Draw([], options); }
        });
    }

    [Fact]
    public void PausedUpdaterSkipsBlockCollectionBeforeQueryingDimensions() {
        using var definition = new StatusLineBlockDefinition("clock", "", TimeSpan.Zero, StatusLineBlockKind.Clock);
        UpdaterOptions options = Options() with { Selection = BlockSelector.Parse([definition]) };
        using var state = new UpdaterState(options, "command");
        using var cancellation = new CancellationTokenSource();
        var output = new StatusLineOutput(options, false, cancellation.Token);
        MethodInfo run = typeof(StatusLineUpdater).GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic)!;
        var worker = new Thread(() => run.Invoke(null, [options, output, cancellation.Token])) { IsBackground = true };
        try {
            lock (Console.Out) {
                worker.Start();
                Assert.True(SpinWait.SpinUntil(() =>
                    (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
                cancellation.Cancel();
                Assert.True(worker.Join(TimeSpan.FromSeconds(5)), "The paused updater queried width during block collection.");
            }
        }
        finally {
            cancellation.Cancel();
            worker.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void ManagedWriteUsesTheConsoleOutputLock() {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var writer = new Thread(() => {
            try {
                Terminal.Write("test");
            }
            catch (Exception exception) {
                failure = exception;
            }
            finally {
                completed.Set();
            }
        }) { IsBackground = true };

        try {
            lock (Console.Out) {
                writer.Start();
                Assert.True(SpinWait.SpinUntil(() => completed.IsSet ||
                    (writer.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)),
                    "The managed writer did not reach the output lock.");
                Assert.False(completed.IsSet, "The managed writer bypassed the output lock.");
            }

            Assert.True(completed.Wait(TimeSpan.FromSeconds(5)), "The managed writer did not resume after output unlocked.");
            Assert.Null(failure);
        }
        finally {
            writer.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void IdleResizeResumesAndRepaintsStatusFrame() {
        UpdaterOptions options = Options() with { IdleTimeoutSeconds = 60 };
        using var state = new UpdaterState(options, "idle");
        var output = new StatusLineOutput(options, true, CancellationToken.None);
        int width = Terminal.Width;
        output.Render([], width + 10, StatusLineFraming.HostWritable);
        Assert.True(StatusLineUpdater.IsIdle);

        output.FlushPending();

        Assert.False(StatusLineUpdater.IsIdle);
        TextWriter previous = Console.Out;
        using var capture = new StringWriter();
        try {
            Console.SetOut(capture);
            output.Draw([], options);
        }
        finally {
            Console.SetOut(previous);
        }
        Assert.Equal(width, output.Frame.ToString().Count(character => character == ' '));
        Assert.Contains(output.Frame.ToString(), capture.ToString());
    }

    [Fact]
    public void UnchangedWidthKeepsIdleStatusFramePaused() {
        UpdaterOptions options = Options() with { IdleTimeoutSeconds = 60 };
        using var state = new UpdaterState(options, "idle");
        var output = new StatusLineOutput(options, true, CancellationToken.None);
        output.Render([], Terminal.Width, StatusLineFraming.HostWritable);
        string frame = output.Frame.ToString();
        TextWriter previous = Console.Out;
        using var capture = new StringWriter();
        try {
            Console.SetOut(capture);
            output.FlushPending();
        }
        finally {
            Console.SetOut(previous);
        }
        Assert.True(StatusLineUpdater.IsIdle);
        Assert.Equal(frame, output.Frame.ToString());
        Assert.Empty(capture.ToString());
    }

    private static void AssertCompletesWhileOutputLocked(Action action) {
        Exception? failure = null;
        var worker = new Thread(() => {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        }) { IsBackground = true };
        try {
            lock (Console.Out) {
                worker.Start();
                Assert.True(worker.Join(TimeSpan.FromSeconds(5)), "Suppressed drawing waited for a console dimension query.");
            }
            Assert.Null(failure);
        }
        finally {
            worker.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static UpdaterOptions Options() => new(
        Selection: [], Overrides: new BlockOverrides(null, null, null, " "),
        Interval: TimeSpan.FromSeconds(1), BlockSeparator: false, Style: SegmentStyle.Plain,
        IconSet: IconSet.None, SessionState: null!, PowerShellVersion: null,
        Target: StatusLineTarget.HostWritable, OutputPath: string.Empty, RunspaceId: Guid.Empty,
        StartColor: Color.Empty, EndColor: Color.Empty, BlockTimeoutMilliseconds: 2000,
        UpdateDuringCommand: false, IdleTimeoutSeconds: 0);

    private sealed class UpdaterState : IDisposable {
        private const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly Dictionary<FieldInfo, object?> fields = [];
        private readonly PropertyInfo executing = typeof(StatusLineUpdater).GetProperty("IsCommandExecuting", Flags)!;
        private readonly object? originalExecuting;

        public UpdaterState(UpdaterOptions options, string reason) {
            lock (StatusLineUpdater.OutputGate) {
                originalExecuting = executing.GetValue(null);
                executing.SetValue(null, reason == "command");
                Set("liveOptions", reason == "stale" ? options with { } : options);
                Set("foregroundOutput", reason == "foreground");
                var activity = new RefreshActivity(TimeSpan.FromSeconds(options.IdleTimeoutSeconds));
                if (reason == "idle") {
                    typeof(RefreshActivity).GetField("idle", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activity, 1);
                }
                Set("activity", activity);
                Set("message", null);
                Set("initialState", new StatusLineState());
            }
        }

        private void Set(string name, object? value) {
            FieldInfo field = typeof(StatusLineUpdater).GetField(name, Flags)!;
            fields.Add(field, field.GetValue(null));
            field.SetValue(null, value);
        }

        public void Dispose() {
            lock (StatusLineUpdater.OutputGate) {
                foreach ((FieldInfo field, object? value) in fields) { field.SetValue(null, value); }
                executing.SetValue(null, originalExecuting);
            }
        }
    }
}
