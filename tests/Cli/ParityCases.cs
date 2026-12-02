using System.Reflection;
using System.Text.Json;

namespace StatusLine.Cli.Tests;

internal static partial class Program {
    private static int ParityReport(string name) {
        string report = Path.GetFullPath(Path.Combine("artifacts", "test-results", name));
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(Results));
        return failed == 0 ? 0 : 1;
    }
    private static void ParityUnitCases() {
        Case("LegacyAndTypedCliBlocksShareConfiguration", TypedConfiguration);
        Case("CliVisibilityAndPriorityPreserveImportantBlocks", VisibilityPriority);
        Case("CliHintsReceiveMultilineInputAndDiscardStaleResults", CustomInput);
        Case("CliSymbolColorTracksExitWithoutStatusBlock", SymbolColor);
        Case("CliCustomHintFailuresAndTimeoutsAreObservable", CustomFailures);
        Case("CliTransientBlocksUseSharedFormatting", TransientFormatting);
        Case("CliNullHintCommandsAreRejected", NullHintCommands);
    }

    private static void NullHintCommands() {
        foreach (string definition in new[] { "{\"Kind\":\"git\",\"Commands\":null}", "{\"Executable\":\"hint\",\"Commands\":null}" }) {
            PromptOptions settings = JsonSerializer.Deserialize("{\"EnableHints\":[" + definition + "]}", BlockConfigurationJson.Default.PromptOptions)!;
            bool rejected = false;
            try { using var invalid = new PreparedPrompt(settings); }
            catch (ArgumentException exception) { rejected = exception.Message.Contains("Commands", StringComparison.Ordinal); }
            Check(rejected, "Null Commands must produce a configuration error.");
        }
    }

    private static void TypedConfiguration() {
        using var fixture = new Fixture();
        PromptOptions settings = JsonSerializer.Deserialize("""
            {"Left":["UserHost",{"Kind":"Clock","MinimumWidth":100}],"EnableHints":["git"]}
            """, BlockConfigurationJson.Default.PromptOptions)!;
        using var prompt = new PreparedPrompt(settings);
        Check(Plain(prompt.Render(fixture.Path, 80, 0, null, false)).Contains('@'), "Legacy string block did not render.");
        Check(settings.Left[1].Settings.MinimumWidth == 100 && settings.Left[0].Settings.Kind == "UserHost", "Typed configuration lost fields.");
        bool rejected = false;
        try { using var invalid = new PreparedPrompt(new() { EnableHints = ["typo"] }); }
        catch (ArgumentException) { rejected = true; }
        Check(rejected, "Unknown hint accepted.");
        using var preset = CliBlock.Hints([new(new() { Kind = "git", Name = "Repository", MinimumWidth = 100 })]).Single();
        Check(preset.Label == "Repository", "Preset resolution discarded block options.");
    }

    private static void VisibilityPriority() {
        using var fixture = new Fixture();
        using var prompt = new PreparedPrompt(new() {
            Left = [new(new() { Kind = "Host", Priority = -10 }), new(new() { Kind = "UserHost", Priority = 10 })],
            Right = [new(new() { Kind = "Clock", MinimumWidth = 100 })], Rows = 2, Style = SegmentStyle.Plain, IconSet = IconSet.None,
        });
        string identity = Environment.UserName + "@" + Environment.MachineName;
        string result = Plain(prompt.Render(fixture.Path, identity.Length + 4, 0, null, true));
        Check(result.Contains(identity, StringComparison.Ordinal) && result.Trim() == identity, "Priority or width filtering failed: " + result);
        using var project = new PreparedPrompt(new() { Left = [new(new() { Kind = "Host", DetectFiles = ["project.flag"], MinimumDurationMilliseconds = 1000 })], Style = SegmentStyle.Plain, IconSet = IconSet.None });
        Check(!Plain(project.Render(fixture.Path, 120, 0, 2000, false)).Contains(Environment.MachineName, StringComparison.Ordinal), "Missing project marker did not hide block.");
        File.WriteAllText(Path.Combine(fixture.Path, "project.flag"), "");
        Check(Plain(project.Render(fixture.Path, 120, 0, 1000, false)).Contains(Environment.MachineName, StringComparison.Ordinal), "Project/duration condition failed.");
        Check(!Plain(project.Render(fixture.Path, 120, 0, 999, false)).Contains(Environment.MachineName, StringComparison.Ordinal), "Duration lower boundary failed.");
    }

    private static BlockSettings HintFixture() {
        string executable = Environment.ProcessPath!;
        string[] arguments = Path.GetFileNameWithoutExtension(executable) == "dotnet"
            ? [Assembly.GetExecutingAssembly().Location, "--hint-fixture"] : ["--hint-fixture"];
        return new() { Name = "Input", Executable = executable, Arguments = arguments, Commands = ["tool"], IntervalMilliseconds = 60000 };
    }

    private static void CustomInput() {
        using var fixture = new Fixture();
        using var prompt = new PreparedPrompt(new() { Left = [], EnableHints = [new(HintFixture())], Style = SegmentStyle.Plain, IconSet = IconSet.None });
        var first = new StatusLineState { InputLine = "tool 'first\nsecond'", InputCursor = 5, InputCommand = "tool" };
        string result = Plain(prompt.Render(fixture.Path, 120, 0, null, false, editor: first));
        Check(result.Contains("HINT:5:tool 'first<newline>second'", StringComparison.Ordinal), "Multiline input/cursor did not reach custom hint: " + result);
        var slow = first with { InputLine = "tool --slow old" };
        _ = prompt.Render(fixture.Path, 120, 0, null, false, wait: false, editor: slow);
        var latest = first with { InputLine = "tool latest", InputCursor = 11 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        do {
            result = Plain(prompt.Render(fixture.Path, 120, 0, null, false, wait: false, editor: latest));
            Check(!result.Contains("old", StringComparison.Ordinal), "Stale input result was published.");
            if (result.Contains("HINT:11:tool latest", StringComparison.Ordinal)) { break; }
            Thread.Sleep(20);
        } while (clock.Elapsed.TotalSeconds < 5);
        Check(result.Contains("HINT:11:tool latest", StringComparison.Ordinal), "Latest input did not refresh despite the long interval.");
        result = Plain(prompt.Render(fixture.Path, 120, 0, null, false));
        Check(!result.Contains("HINT", StringComparison.Ordinal), "Hint remained outside editing.");
    }

    private static void SymbolColor() {
        using var fixture = new Fixture();
        using var prompt = new PreparedPrompt(new() { Left = [], Symbol = ">", ColorSymbolByExitCode = true });
        string success = prompt.Render(fixture.Path, 80, 0, null, false);
        string failure = prompt.Render(fixture.Path, 80, 1, null, false);
        Check(success != failure && Plain(success) == Plain(failure), "Symbol exit color was incorrectly cached.");
    }

    private static void CustomFailures() {
        using var fixture = new Fixture();
        using var failed = new PreparedPrompt(new() { Left = [], EnableHints = [new(HintFixture())] });
        _ = failed.Render(fixture.Path, 100, 0, null, false, editor: new() { InputLine = "tool --fail", InputCommand = "tool", InputCursor = 11 });
        Check(failed.Errors.Any(error => error.Contains("12", StringComparison.Ordinal) && error.Contains("Hint failure fixture", StringComparison.Ordinal)), "Custom failure diagnostics missing.");
        BlockSettings slow = HintFixture();
        slow.TimeoutMilliseconds = 50;
        using var timed = new PreparedPrompt(new() { Left = [], EnableHints = [new(slow)] });
        var state = new StatusLineState { InputLine = "tool --slow", InputCommand = "tool", InputCursor = 11 };
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        do {
            _ = timed.Render(fixture.Path, 100, 0, null, false, wait: false, editor: state);
            if (timed.Errors.Any()) { break; }
            Thread.Sleep(20);
        } while (deadline.Elapsed.TotalSeconds < 3);
        Check(timed.Errors.Any(error => error.Contains("timed out", StringComparison.Ordinal)), "Custom timeout diagnostics missing.");
    }

    private static void TransientFormatting() {
        using var fixture = new Fixture();
        using var compact = new PreparedPrompt(new PromptOptions {
            TransientBlock = ["Duration"], TransientSymbol = "SHORT ", IconSet = IconSet.None,
            Style = SegmentStyle.Plain, ColorSymbolByExitCode = true,
        }.TransientView());
        string text = Plain(compact.Render(fixture.Path, 80, 0, 2500, false));
        Check(text.Contains("2.5s", StringComparison.Ordinal) && text.EndsWith("SHORT ", StringComparison.Ordinal), "Transient blocks or symbol were lost: " + text);
    }

    private static void ZshLiveHints() {
        using var fixture = new Fixture();
        BlockSettings hint = HintFixture();
        string providerTrace = Path.Combine(fixture.Path, "provider.trace");
        hint.Arguments = [.. hint.Arguments, providerTrace];
        fixture.Configure(new {
            Left = new[] { "Directory" }, EnableHints = new[] { new { hint.Executable, hint.Arguments, hint.Commands, hint.IntervalMilliseconds } },
            Style = "Plain", IconSet = "None", ShellIntegration = "None", IdleTimeoutSeconds = 1, Symbol = " __STATUSLINE_READY__ ",
        });
        using var terminal = new LinuxTerminal("zsh", fixture.Path);
        terminal.Send("typeset -g saved_bindings=\"$(bindkey -L)\"; alias tt=tool\n");
        _ = terminal.ReadFor(200);
        string editorTrace = Path.Combine(fixture.Path, "editor.trace");
        _ = terminal.Command("autoload -Uz add-zle-hook-widget; _parity_trace() { print -r -- \"$_statusline_edit_active|$_statusline_edit_revision|$_statusline_edit_waiting|$BUFFER\" > " + Quote(editorTrace) + "; }; add-zle-hook-widget line-pre-redraw _parity_trace; eval \"$(" + Quote(binary) + " init zsh --config " + Quote(fixture.Config) + ")\"");
        _ = terminal.ReadFor(400);
        terminal.Send("tt argument");
        string output = Plain(terminal.ReadFor(1500));
        if (!output.Contains("HINT:", StringComparison.Ordinal)) {
            output += " EDITOR=" + (File.Exists(editorTrace) ? File.ReadAllText(editorTrace) : "missing") +
                " PROVIDER=" + (File.Exists(providerTrace) ? File.ReadAllText(providerTrace) : "missing");
        }
        Check(output.Contains("HINT:11:tt argument", StringComparison.Ordinal), "Live alias hint did not appear without Enter: " + output);
        terminal.Send("\x03");
        _ = terminal.ReadFor(500);
        string multiline = "tool '😀first\nsecond'";
        terminal.Send("\x1b[200~" + multiline + "\x1b[201~");
        output = Plain(terminal.ReadFor(1500));
        Check(output.Contains("HINT:" + multiline.Length + ":tool '😀first<newline>second'", StringComparison.Ordinal), "Multiline/Unicode snapshot mismatch: " + output);
        terminal.Resize(96);
        output = Plain(terminal.ReadFor(800));
        Check(output.Contains("HINT:", StringComparison.Ordinal), "Idle resize did not repaint hint: " + output);
        terminal.Send("\x03");
        output = Plain(terminal.ReadFor(1500));
        Check(output.Contains("__STATUSLINE_READY__", StringComparison.Ordinal) && !output.Contains("HINT:", StringComparison.Ordinal), "Cancellation did not restore prompt: " + output);
        terminal.Send("tool --slow old");
        _ = terminal.ReadFor(100);
        terminal.Send("\x01\x0btool latest");
        output = Plain(terminal.ReadUntil(text => Plain(text).Contains("HINT:11:tool latest", StringComparison.Ordinal)));
        Check(output.Contains("HINT:11:tool latest", StringComparison.Ordinal), "Latest asynchronous hint did not arrive: " + output +
            " EDITOR=" + (File.Exists(editorTrace) ? File.ReadAllText(editorTrace) : "missing") +
            " PROVIDER=" + (File.Exists(providerTrace) ? File.ReadAllText(providerTrace) : "missing"));
        Check(!output.Contains("HINT:15:tool --slow old", StringComparison.Ordinal), "Stale asynchronous hint leaked: " + output);
        terminal.Send("\x03");
        _ = terminal.ReadFor(500);
        terminal.Send("tool 'unfinished");
        output = terminal.ReadFor(500);
        Check(!output.Contains("unmatched", StringComparison.OrdinalIgnoreCase), "Incomplete quote broke redraw hook: " + output);
        terminal.Send("\x03");
        _ = terminal.ReadFor(500);
        string bindingsFile = Path.Combine(fixture.Path, "bindings.ok");
        _ = terminal.Command("[[ $saved_bindings == \"$(bindkey -L)\" ]] && print -r -- valid > " + Quote(bindingsFile));
        Check(File.Exists(bindingsFile) && File.ReadAllText(bindingsFile).Trim() == "valid", "User key bindings changed.");
        _ = terminal.Command(Quote(binary) + " stop --session $_statusline_session");
    }

    private static void ZshIdleResize() {
        using var fixture = new Fixture();
        fixture.Configure(new {
            Target = "HostWritable", Left = new[] { "Status" }, Style = "Plain", IconSet = "None", IdleTimeoutSeconds = 1,
            Symbol = " __STATUSLINE_READY__ ", ShellIntegration = "None",
            StatusLine = new { Left = new[] { "Status" }, Right = new[] { "Clock" }, Style = "Plain", IconSet = "None" },
        });
        using var terminal = new LinuxTerminal("zsh", fixture.Path, "contour");
        string initial = terminal.Command("eval \"$(" + Quote(binary) + " init zsh --config " + Quote(fixture.Config) + ")\"") + terminal.ReadFor(1500);
        Check(StatusFrames(initial).Length > 0, "Initial status frame missing.");
        Check(StatusFrames(terminal.ReadFor(1200)).Length == 0, "Renderer did not pause after idle timeout.");
        terminal.Resize(80);
        string output = terminal.ReadFor(1200);
        Check(StatusFrames(output).Length > 0, "Resize did not wake paused statusline: " + output);
    }

    private static bool FishHasLiveSnapshots() => Version.TryParse(Run("fish", null, "--version").Out.Trim().Split(' ')[^1], out Version? version) && version.Major >= 4;

    private static void FishLiveHints() {
        using var fixture = new Fixture();
        BlockSettings hint = HintFixture();
        fixture.Configure(new {
            Left = new[] { "Directory" }, EnableHints = new[] { new { hint.Executable, hint.Arguments, hint.Commands, hint.IntervalMilliseconds } },
            Style = "Plain", IconSet = "None", ShellIntegration = "None", Symbol = " __STATUSLINE_READY__ ",
        });
        using var terminal = new LinuxTerminal("fish", fixture.Path);
        string bindings = Path.Combine(fixture.Path, "bindings.before");
        terminal.Send("bind --user > " + Quote(bindings) + "\n");
        _ = terminal.ReadFor(400);
        string init = terminal.Command(Quote(binary) + " init fish --config " + Quote(fixture.Config) + " | source");
        if (!FishHasLiveSnapshots()) {
            Check(init.Contains("live Fish hints require Fish 4", StringComparison.Ordinal), "Older Fish did not report the live hint limitation: " + init);
            string handler = Path.Combine(fixture.Path, "signal-handler");
            _ = terminal.Command("functions --query _statusline_editor_signal; printf '%s' $status > " + Quote(handler));
            Check(File.ReadAllText(handler) == "1", "Live hint signal handler was installed on an unsupported reader.");
            _ = terminal.Command("bind --user > " + Quote(bindings + ".after"));
            Check(File.ReadAllText(bindings) == File.ReadAllText(bindings + ".after"), "Older Fish keybindings changed.");
            Check(Plain(terminal.Command("printf 'LEGACY-PROMPT-WORKS\\n'")).Contains("LEGACY-PROMPT-WORKS", StringComparison.Ordinal), "Older Fish lost its prompt.");
            _ = terminal.Command(Quote(binary) + " stop --session $_statusline_session");
            return;
        }
        _ = terminal.ReadFor(500);
        string mailboxFile = Path.Combine(fixture.Path, "mailbox-path");
        _ = terminal.Command("printf '%s' $_statusline_editor_input > " + Quote(mailboxFile));
        string mailboxPath = File.ReadAllText(mailboxFile);
        if (!OperatingSystem.IsWindows()) {
            var publicAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            Check((File.GetUnixFileMode(Path.GetDirectoryName(mailboxPath)!) & publicAccess) == 0, "Editor mailbox directory is not private.");
            Check((File.GetUnixFileMode(mailboxPath) & publicAccess) == 0, "Editor input is not private.");
        }
        _ = terminal.ReadFor(700);
        File.WriteAllText(mailboxPath, "999\0partial");
        string output = Plain(terminal.ReadFor(600));
        Check(!output.Contains("statusline:", StringComparison.Ordinal), "Partial mailbox write broke the worker: " + output);
        terminal.Send("tool argument");
        output = Plain(terminal.ReadFor(2000));
        Check(output.Contains("HINT:13:tool argument", StringComparison.Ordinal), "Fish did not show a live hint: " + init + output);
        Check(!output.Contains("argument<newline>", StringComparison.Ordinal), "Fish added a newline to the input snapshot: " + output);
        terminal.Send("\x03");
        _ = terminal.ReadFor(400);
        _ = terminal.Command("alias tt tool");
        terminal.Send("tt argument");
        output = Plain(terminal.ReadFor(1500));
        Check(output.Contains("HINT:11:tt argument", StringComparison.Ordinal), "Fish alias hint did not resolve its declared wrapper: " + output);
        terminal.Send("\x01\x0b");
        _ = terminal.ReadFor(600);
        string multiline = "tool '😀first\nsecond'";
        terminal.Send("\x1b[200~" + multiline + "\x1b[201~");
        output = Plain(terminal.ReadFor(2000));
        Check(output.Contains("HINT:" + multiline.Length + ":tool '😀first<newline>second'", StringComparison.Ordinal), "Fish multiline snapshot mismatch: " + output);
        Check(!output.Contains("second'<newline>", StringComparison.Ordinal), "Fish added a trailing newline to multiline input: " + output);
        terminal.Send("\x01");
        output = Plain(terminal.ReadFor(900));
        int lineStart = multiline.LastIndexOf('\n') + 1;
        Check(output.Contains("HINT:" + lineStart + ":tool '😀first<newline>second'", StringComparison.Ordinal), "Fish cursor-only edits did not refresh hints: " + output);
        terminal.Resize(96);
        output = Plain(terminal.ReadFor(900));
        Check(output.Contains("HINT:", StringComparison.Ordinal), "Fish idle resize lost its hint: " + output);
        terminal.Send("\x03");
        output = Plain(terminal.ReadFor(1000));
        Check(output.Contains("__STATUSLINE_READY__", StringComparison.Ordinal) && !output.Contains("HINT:", StringComparison.Ordinal), "Fish cancellation retained the hint: " + output);
        terminal.Send("tool --slow old");
        _ = terminal.ReadFor(100);
        terminal.Send("\x01\x0btool latest");
        output = Plain(terminal.ReadUntil(text => Plain(text).Contains("HINT:11:tool latest", StringComparison.Ordinal)));
        Check(output.Contains("HINT:11:tool latest", StringComparison.Ordinal), "Latest Fish hint did not arrive: " + output);
        Check(!output.Contains("HINT:15:tool --slow old", StringComparison.Ordinal), "Fish displayed a stale hint: " + output);
        terminal.Send("\x03");
        _ = terminal.ReadFor(500);
        string saved = Path.Combine(fixture.Path, "buffer");
        _ = terminal.Command("bind \\cg 'commandline --current-buffer > " + Quote(saved) + "'");
        terminal.Send("tool 'unfinished");
        _ = terminal.ReadFor(700);
        terminal.Send("\x07");
        _ = terminal.ReadFor(300);
        Check(File.ReadAllText(saved).TrimEnd('\n') == "tool 'unfinished", "Fish changed incomplete input.");
        terminal.Send("\x03");
        _ = terminal.ReadFor(400);
        _ = terminal.Command("complete --command tool --no-files --arguments 'alpha beta gamma delta'");
        terminal.Send("tool ");
        _ = terminal.ReadFor(800);
        terminal.Send("\t");
        output = Plain(terminal.ReadFor(800));
        Check(output.Contains("alpha", StringComparison.Ordinal) && output.Contains("beta", StringComparison.Ordinal), "Fish completion pager did not open: " + output);
        output = Plain(terminal.ReadFor(900));
        Check(!output.Contains("__STATUSLINE_READY__", StringComparison.Ordinal) && !output.Contains("HINT:", StringComparison.Ordinal), "Live hints repainted the completion pager: " + output);
        terminal.Send("\x1b");
        _ = terminal.ReadFor(200);
        terminal.Send("\x03");
        _ = terminal.ReadFor(500);
        _ = terminal.Command("bind --erase \\cg; bind --user > " + Quote(bindings + ".after"));
        Check(File.ReadAllText(bindings) == File.ReadAllText(bindings + ".after"), "Fish keybindings changed.");
        _ = terminal.Command(Quote(binary) + " stop --session $_statusline_session");
        Check(!Directory.Exists(Path.GetDirectoryName(mailboxPath)), "Editor mailbox survived worker shutdown.");
    }

    private static void FishSignalHandlers() {
        using var fixture = new Fixture();
        fixture.Configure(new { Left = new[] { "Directory" }, EnableHints = new[] { "git" }, Symbol = " __STATUSLINE_READY__ ", ShellIntegration = "None" });
        using var terminal = new LinuxTerminal("fish", fixture.Path);
        string trace = Path.Combine(fixture.Path, "signal.trace");
        terminal.Send("function existing_signal --on-signal USR1; printf received >> " + Quote(trace) + "; end\n");
        _ = terminal.ReadFor(400);
        string output = Plain(terminal.Command(Quote(binary) + " init fish --config " + Quote(fixture.Config) + " | source"));
        Check(output.Contains(FishHasLiveSnapshots() ? "SIGUSR1 already has a handler" : "live Fish hints require Fish 4", StringComparison.Ordinal), "Fish silently claimed an existing signal handler: " + output);
        _ = terminal.Command("kill -USR1 $fish_pid");
        Check(File.ReadAllText(trace) == "received", "Fish's existing signal handler changed.");
        _ = terminal.Command(Quote(binary) + " stop --session $_statusline_session");
    }
}
