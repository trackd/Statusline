using Xunit;

namespace StatusLine.Tests;

public sealed class PSReadLineRepaintTests {
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void IdleRefreshRequiresActiveUnacceptedInput(bool ready, bool accepted, bool expected) {
        Editor.SetState(ready, accepted);
        Assert.Equal(expected, PromptSession.CanRefreshPrompt(typeof(Editor)));
    }

    [Fact]
    public void UnknownEditorLayoutDisablesIdleRefresh() {
        Assert.False(PromptSession.CanRefreshPrompt(typeof(object)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void IdleRefreshDefersWhileEditorOwnsVisualSelection(int count) {
        Editor.SetState(true, false, count);
        Assert.False(PromptSession.CanRefreshPrompt(typeof(Editor)));
        Editor.SetState(true, false);
        Assert.True(PromptSession.CanRefreshPrompt(typeof(Editor)));
    }

    [Fact]
    public void PostAcceptanceTransientRepaintRemainsAvailable() {
        Editor.SetState(true, true);
        Assert.False(PromptSession.CanRefreshPrompt(typeof(Editor)));
        Assert.True(PromptSession.GetDeferredRepaint(typeof(Editor))!());
        Assert.Equal(1, Editor.RenderCount);
    }

    [Fact]
    public void IdleAnchorReconcilesCoordinatesBeforeReadingTheRow() {
        Editor.SetState(true, false);
        Assert.Equal(27, PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow());
        Assert.Equal(42, PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow(synchronize: true));
        Assert.Equal(0, Editor.RenderCount);
    }

    [Fact]
    public void FailedCoordinateReconciliationNeverReturnsTheStaleAnchor() {
        Editor.SetState(true, false);
        Editor.ThrowDuringResize = true;
        Assert.Null(PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow(synchronize: true));
        Editor.SetState(true, false);
        Assert.Equal(42, PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow(synchronize: true));
    }

    [Fact]
    public void AcceptedInputUsesSavedCoordinatesWithoutIdleReconciliation() {
        Editor.SetState(true, true);
        Assert.Equal(27, PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow());
        Assert.Null(PSReadLineRepaint.Get(typeof(Editor))!.GetInitialRow(synchronize: true));
    }

    [Fact]
    public void UnknownResizeLayoutDoesNotSupplyAnIdleAnchor() {
        Assert.Equal(27, PSReadLineRepaint.Get(typeof(LegacyEditor))!.GetInitialRow());
        Assert.Null(PSReadLineRepaint.Get(typeof(LegacyEditor))!.GetInitialRow(synchronize: true));
    }

    // Mirrors the private fields consumed by the adapter; accessed through compiled reflection.
#pragma warning disable CS0414
    private sealed class Editor {
        private static Editor _singleton = new();
        private bool _readLineReady;
        private bool _inputAccepted;
        private bool _waitingToRender = true;
        private int _visualSelectionCommandCount;
        private int _initialY = 27;
        private bool _handlePotentialResizing;
        internal static bool ThrowDuringResize { get; set; }
        internal static int RenderCount { get; private set; }
        internal static void SetState(bool ready, bool accepted, int selection = 0) {
            _singleton = new() { _readLineReady = ready, _inputAccepted = accepted, _visualSelectionCommandCount = selection };
            RenderCount = 0;
            ThrowDuringResize = false;
        }
        private void RecomputeInitialCoords(bool isTextBufferUnchanged) {
            if (ThrowDuringResize || isTextBufferUnchanged) { throw new InvalidOperationException(); }
            if (_handlePotentialResizing) { _initialY = 42; _handlePotentialResizing = false; }
        }
        private void Render(bool force) {
            if (force && _waitingToRender) { RenderCount++; _waitingToRender = false; }
        }
    }

    private sealed class LegacyEditor {
        private static LegacyEditor _singleton = new();
        private bool _waitingToRender;
        private int _initialY = 27;
        private void Render(bool force) { _waitingToRender = !force; }
    }
#pragma warning restore CS0414
}
