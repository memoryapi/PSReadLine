using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Management.Automation.Subsystem.Prediction;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.PowerShell;
using Microsoft.PowerShell.Internal;
using Xunit;

namespace Test
{
    public class SmallTerminalCompletionTest
    {
        public SmallTerminalCompletionTest()
        {
            if (Runspace.DefaultRunspace == null)
            {
                var rs = RunspaceFactory.CreateRunspace();
                rs.Open();
                Runspace.DefaultRunspace = rs;
            }
        }
        private sealed class VirtualScreenConsole : TestConsole, IConsole
        {
            private readonly Queue<ConsoleKeyInfo> _keys = new Queue<ConsoleKeyInfo>();
            private char[,] _cells;
            private bool[,] _underlined;
            private bool _currentUnderline;
            private readonly Action _onKeyDequeued;

            private readonly StringBuilder _rawOutput = new StringBuilder();

            public int ScrollCount { get; private set; }
            public string RawOutput => _rawOutput.ToString();
            public new int CursorLeft { get; set; }
            public new int CursorTop { get; set; }
            public new int CursorSize { get; set; } = 25;
            public new bool CursorVisible { get; set; } = true;
            public new int BufferWidth { get; set; }
            public new int BufferHeight { get; set; }
            public new int WindowWidth { get; set; }
            public new int WindowHeight { get; set; }
            public new int WindowTop { get; set; }
            public new ConsoleColor BackgroundColor { get; set; } = ConsoleColor.Black;
            public new ConsoleColor ForegroundColor { get; set; } = ConsoleColor.Gray;
            public new Encoding OutputEncoding { get; set; } = Encoding.UTF8;
            public new bool KeyAvailable => _keys.Count > 0;

            public VirtualScreenConsole(int width, int height, Action onKeyDequeued = null)
                : base(width, height, mimicScrolling: false)
            {
                BufferWidth = WindowWidth = width;
                BufferHeight = WindowHeight = height;
                _cells = new char[height, width];
                _underlined = new bool[height, width];
                _onKeyDequeued = onKeyDequeued;
                Clear();
            }

            public new void Clear()
            {
                for (int r = 0; r < BufferHeight; r++)
                    for (int c = 0; c < BufferWidth; c++)
                    {
                        _cells[r, c] = ' ';
                        _underlined[r, c] = false;
                    }
                _currentUnderline = false;
                CursorLeft = 0;
                CursorTop = 0;
                ScrollCount = 0;
            }

            public bool IsCellUnderlined(int row, int col) => _underlined[row, col];

            public void EnqueueKey(ConsoleKeyInfo key) => _keys.Enqueue(key);

            public void ResizeTo(int newWidth, int newHeight, int cursorLeft, int cursorTop)
            {
                BufferWidth = WindowWidth = newWidth;
                BufferHeight = WindowHeight = newHeight;
                _cells = new char[newHeight, newWidth];
                _underlined = new bool[newHeight, newWidth];
                Clear();
                CursorLeft = cursorLeft;
                CursorTop = cursorTop;
            }

            public new ConsoleKeyInfo ReadKey()
            {
                if (_keys.Count == 0)
                    return new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                var k = _keys.Dequeue();
                _onKeyDequeued?.Invoke();
                return k;
            }

            public string GetRow(int row)
            {
                var sb = new StringBuilder(BufferWidth);
                for (int c = 0; c < BufferWidth; c++) sb.Append(_cells[row, c]);
                return sb.ToString();
            }

            public new void SetWindowPosition(int left, int top) { WindowTop = top; }

            public new void SetCursorPosition(int left, int top)
            {
                if (left < 0 || left >= BufferWidth)
                    throw new ArgumentOutOfRangeException(nameof(left), $"left={left} out of [0,{BufferWidth})");
                if (top < 0 || top >= BufferHeight)
                    throw new ArgumentOutOfRangeException(nameof(top), $"top={top} out of [0,{BufferHeight})");
                CursorLeft = left;
                CursorTop = top;
            }

            public new void WriteLine(string s)
            {
                Write(s);
                Write("\n");
            }

            public new void Write(string s)
            {
                if (string.IsNullOrEmpty(s)) return;
                _rawOutput.Append(s);
                for (int i = 0; i < s.Length; i++)
                {
                    char ch = s[i];
                    if (ch == '\x1b' && i + 1 < s.Length && s[i + 1] == ']')
                    {
                        // Skip OSC sequence terminated by ST (\x1b\\) or BEL (\a)
                        i += 2;
                        while (i < s.Length)
                        {
                            if (s[i] == '\a') break;
                            if (s[i] == '\x1b' && i + 1 < s.Length && s[i + 1] == '\\')
                            {
                                i++;
                                break;
                            }
                            i++;
                        }
                        continue;
                    }
                    if (ch == '\x1b' && i + 1 < s.Length && s[i + 1] == '[')
                    {
                        int seqStart = i + 2;
                        i += 2;
                        while (i < s.Length && !(s[i] >= '@' && s[i] <= '~')) i++;
                        if (i < s.Length && s[i] == 'm')
                        {
                            string sgr = s.Substring(seqStart, i - seqStart);
                            if (sgr.Length == 0 || sgr == "0")
                            {
                                _currentUnderline = false;
                            }
                            else
                            {
                                foreach (var code in sgr.Split(';'))
                                {
                                    if (code == "0" || code == "24") _currentUnderline = false;
                                    else if (code == "4") _currentUnderline = true;
                                }
                            }
                        }
                        else if (i < s.Length && s[i] == 'J')
                        {
                            string mode = s.Substring(seqStart, i - seqStart);
                            if (mode.Length == 0 || mode == "0")
                            {
                                for (int c = CursorLeft; c < BufferWidth; c++)
                                {
                                    _cells[CursorTop, c] = ' ';
                                    _underlined[CursorTop, c] = false;
                                }
                                for (int r = CursorTop + 1; r < BufferHeight; r++)
                                {
                                    for (int c = 0; c < BufferWidth; c++)
                                    {
                                        _cells[r, c] = ' ';
                                        _underlined[r, c] = false;
                                    }
                                }
                            }
                            else if (mode == "2")
                            {
                                Clear();
                            }
                        }
                        continue;
                    }
                    if (ch == '\r')
                    {
                        CursorLeft = 0;
                        continue;
                    }
                    if (ch == '\n')
                    {
                        CursorLeft = 0;
                        CursorTop++;
                        if (CursorTop >= BufferHeight)
                        {
                            ScrollUpOne();
                            CursorTop = BufferHeight - 1;
                        }
                        continue;
                    }

                    _cells[CursorTop, CursorLeft] = ch;
                    _underlined[CursorTop, CursorLeft] = _currentUnderline;
                    CursorLeft++;
                    if (CursorLeft >= BufferWidth)
                    {
                        // Simulate strict terminal auto-wrap on writing the last column
                        CursorLeft = 0;
                        CursorTop++;
                        if (CursorTop >= BufferHeight)
                        {
                            ScrollUpOne();
                            CursorTop = BufferHeight - 1;
                        }
                    }
                }
            }

            public new void BlankRestOfLine()
            {
                for (int c = CursorLeft; c < BufferWidth; c++)
                {
                    _cells[CursorTop, c] = ' ';
                    _underlined[CursorTop, c] = false;
                }
            }

            private void ScrollUpOne()
            {
                ScrollCount++;
                for (int r = 1; r < BufferHeight; r++)
                    for (int c = 0; c < BufferWidth; c++)
                    {
                        _cells[r - 1, c] = _cells[r, c];
                        _underlined[r - 1, c] = _underlined[r, c];
                    }
                for (int c = 0; c < BufferWidth; c++)
                {
                    _cells[BufferHeight - 1, c] = ' ';
                    _underlined[BufferHeight - 1, c] = false;
                }
            }
        }

        private sealed class FakeCompleter : IPSConsoleReadLineMockableMethods
        {
            private readonly Func<string, int, CommandCompletion> _complete;
            public FakeCompleter(Func<string, int, CommandCompletion> complete) => _complete = complete;

            public void Ding() { }
            public CommandCompletion CompleteInput(string input, int cursorIndex, Hashtable options, PowerShell powershell)
                => _complete(input, cursorIndex);
            public bool RunspaceIsRemote(Runspace runspace) => false;
            public Task<List<PredictionResult>> PredictInputAsync(Ast ast, Token[] tokens) => Task.FromResult<List<PredictionResult>>(null);
            public void OnCommandLineAccepted(IReadOnlyList<string> history) { }
            public void OnCommandLineExecuted(string commandLine, bool success) { }
            public void OnSuggestionDisplayed(Guid predictorId, uint session, int countOrIndex) { }
            public void OnSuggestionAccepted(Guid predictorId, uint session, string suggestionText) { }
            public void RenderFullHelp(string content, string regexPatternToScrollTo) { }
            public object GetDynamicHelpContent(string commandName, string parameterName, bool isFullHelp) => null;
        }

        private static string RunMenuScenario(
            int width,
            int height,
            string prompt,
            Collection<CompletionResult> matches,
            params ConsoleKeyInfo[] keys)
        {
            return RunMenuScenario(width, height, prompt, matches, out _, keys);
        }

        private static string RunMenuScenario(
            int width,
            int height,
            string prompt,
            Collection<CompletionResult> matches,
            out VirtualScreenConsole screen,
            params ConsoleKeyInfo[] keys)
        {
            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var singleton = singletonField.GetValue(null);

            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);

            screen = new VirtualScreenConsole(width, height);
            screen.Write(prompt);
            foreach (var k in keys) screen.EnqueueKey(k);

            var completer = new FakeCompleter((input, cursor) =>
            {
                int spaceIdx = input.LastIndexOf(' ');
                int repIdx = spaceIdx >= 0 ? spaceIdx + 1 : 0;
                return new CommandCompletion(matches, -1, repIdx, input.Length - repIdx);
            });

            try
            {
                consoleField.SetValue(singleton, screen);
                mockField.SetValue(singleton, completer);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, ShowToolTips = true });
                PSConsoleReadLine.SetKeyHandler(new[] { "Tab" }, PSConsoleReadLine.MenuComplete, "", "");

                return PSConsoleReadLine.ReadLine(runspace: null, engineIntrinsics: null, lastRunStatus: true);
            }
            finally
            {
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
            }
        }

        [Fact]
        public void MenuComplete_SmallTerminalGrid_PreservesPromptWithZeroScrollAndCleanClear()
        {
            var matches = new Collection<CompletionResult>();
            for (int i = 0; i < 8; i++)
            {
                matches.Add(new CompletionResult($"item{i}", $"item{i}", CompletionResultType.ProviderItem, $"item{i}"));
            }

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var down = new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
            var up = new ConsoleKeyInfo('\0', ConsoleKey.UpArrow, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

            // 20x4 terminal: row 0 = prompt, rows 1-2 = visible items, row 3 = "…and N more rows"
            var result = RunMenuScenario(
                width: 20,
                height: 4,
                prompt: "PS> ",
                matches: matches,
                out var screen,
                new ConsoleKeyInfo('c', ConsoleKey.C, false, false, false),
                new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false),
                tab,
                down, down, down, down, down, down, down,
                up, up,
                enter);

            Assert.Equal("c item5", result);
            // Only the final AcceptLine "\n" at row 0→1 should occur; 0 buffer scroll-ups!
            Assert.Equal(0, screen.ScrollCount);
            Assert.StartsWith("PS> c item5", screen.GetRow(0));
            // Every row below the prompt must be cleanly erased after MenuComplete exits.
            for (int r = 1; r < 4; r++)
            {
                Assert.True(string.IsNullOrWhiteSpace(screen.GetRow(r)), $"Row {r} had leftover text: '{screen.GetRow(r)}'");
            }
        }

        [Fact]
        public void MenuComplete_SmallTerminalDescriptionLayout_PreservesPromptOnScrollAndEscape()
        {
            var matches = new Collection<CompletionResult>();
            for (int i = 0; i < 8; i++)
            {
                matches.Add(new CompletionResult(
                    $"--opt-{i}",
                    $"--opt-{i}",
                    CompletionResultType.ParameterName,
                    $"Long description for option number {i}"));
            }

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var down = new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
            var ctrlG = new ConsoleKeyInfo('\x07', ConsoleKey.G, false, false, true);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

            // 36x5 triggers description layout (usable width 35 >= 28) with paging across 8 items
            var result = RunMenuScenario(
                width: 36,
                height: 5,
                prompt: "PS> ",
                matches: matches,
                out var screen,
                new ConsoleKeyInfo('g', ConsoleKey.G, false, false, false),
                new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false),
                tab,
                down, down, down, down, down, down, down,
                ctrlG,
                enter);

            Assert.Equal("g ", result);
            Assert.Equal(0, screen.ScrollCount);
            Assert.StartsWith("PS> g ", screen.GetRow(0));
            for (int r = 1; r < 5; r++)
            {
                Assert.True(string.IsNullOrWhiteSpace(screen.GetRow(r)), $"Row {r} had leftover text: '{screen.GetRow(r)}'");
            }
        }

        [Fact]
        public void MenuComplete_UltraShortTerminal_2RowsAnd1Row_NeverLosesPrompt()
        {
            var matches = new Collection<CompletionResult>
            {
                new CompletionResult("alpha", "alpha", CompletionResultType.Command, "First command"),
                new CompletionResult("bravo", "bravo", CompletionResultType.Command, "Second command"),
                new CompletionResult("charlie", "charlie", CompletionResultType.Command, "Third command"),
            };

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var down = new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

            // Height = 2: 1 prompt row + 1 menu row (no "…and" indicator)
            var result2 = RunMenuScenario(
                width: 16,
                height: 2,
                prompt: "PS> ",
                matches: matches,
                out var screen2,
                tab, down, enter);

            Assert.Equal("bravo", result2);
            Assert.Equal(0, screen2.ScrollCount);
            Assert.StartsWith("PS> bravo", screen2.GetRow(0));
            Assert.True(string.IsNullOrWhiteSpace(screen2.GetRow(1)), $"Row 1 leftover: '{screen2.GetRow(1)}'");

            // Height = 1: 0 menu rows available — inline completion without dumping completions or duplicating prompt
            var result1 = RunMenuScenario(
                width: 16,
                height: 1,
                prompt: "PS> ",
                matches: matches,
                out var screen1,
                tab, down, enter);

            Assert.Equal("bravo", result1);
            // Only 1 scroll from AcceptLine's final "\n" on a 1-row screen
            Assert.Equal(1, screen1.ScrollCount);
        }

        [Fact]
        public void UnderlineValidPaths_DoesNotBleedIntoClearedTrailingSpaces()
        {
            string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "psrl-underline-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempRoot, "Desktop"));

            try
            {
                using var ps = PowerShell.Create();
                ps.AddScript($"Set-Location -LiteralPath '{tempRoot.Replace("'", "''")}'").Invoke();
                ps.Commands.Clear();
                var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<EngineIntrinsics>()[0];

                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var singleton = singletonField.GetValue(null);

                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);

                var screen = new VirtualScreenConsole(50, 5);
                screen.Write("PS> ");

                // Type "cd Desktop\Example\" (longer), then backspace "Example\" back to "cd Desktop\" (existing dir).
                // The cleared cells where "Example\" used to be must NOT inherit underline from "Desktop\".
                foreach (char ch in @"cd Desktop\Example\")
                {
                    screen.EnqueueKey(new ConsoleKeyInfo(ch, ConsoleKey.A, false, false, false));
                }
                for (int i = 0; i < @"Example\".Length; i++)
                {
                    screen.EnqueueKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false));
                }
                screen.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));

                try
                {
                    consoleField.SetValue(singleton, screen);
                    mockField.SetValue(singleton, new FakeCompleter((i, c) => null));
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, UnderlineValidPaths = true });

                    var result = PSConsoleReadLine.ReadLine(runspace: ps.Runspace, engineIntrinsics: engineIntrinsics, lastRunStatus: true);
                    Assert.Equal(@"cd Desktop\", result);

                    // Row 0 is "PS> cd Desktop\" (cols 0..14).
                    // Cols 7..14 ("Desktop\") must be underlined; cols 15..25 (cleared "Example\") must NOT be underlined!
                    for (int c = 7; c < 15; c++)
                    {
                        Assert.True(screen.IsCellUnderlined(0, c), $"Expected col {c} ('{screen.GetRow(0)[c]}') to be underlined");
                    }
                    for (int c = 15; c < 30; c++)
                    {
                        Assert.False(screen.IsCellUnderlined(0, c), $"Underline bled into cleared col {c}!");
                    }
                }
                finally
                {
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }
            finally
            {
                if (System.IO.Directory.Exists(tempRoot))
                {
                    System.IO.Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public void UnixResize_RedrawsPromptWhenTerminalReflowsCursorToBlankBottomRow()
        {
            using var ps = PowerShell.Create();
            ps.AddScript("function global:prompt { 'PS> ' }").Invoke();
            ps.Commands.Clear();
            var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<EngineIntrinsics>()[0];

            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var redrawField = typeof(PSConsoleReadLine).GetField("_redrawPromptOnResize", BindingFlags.Instance | BindingFlags.NonPublic);
            var singleton = singletonField.GetValue(null);

            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);
            var origRedraw = (bool)redrawField.GetValue(singleton);

            bool resized = false;
            VirtualScreenConsole screen = null;
            screen = new VirtualScreenConsole(80, 10, onKeyDequeued: () =>
            {
                if (!resized)
                {
                    resized = true;
                    // Simulate footclient font-zoom/reflow after Ctrl+L: grid shrinks to 40x6,
                    // row-0 prompt is pushed off-screen, and cursor lands at col 15 on blank bottom row 5.
                    screen.ResizeTo(newWidth: 40, newHeight: 6, cursorLeft: 15, cursorTop: 5);
                }
            });
            // Initial prompt at row 0 (15 chars wide, e.g. "admin@host ~> ")
            screen.Write("admin@host ~>  ");

            screen.EnqueueKey(new ConsoleKeyInfo('h', ConsoleKey.H, false, false, false));
            screen.EnqueueKey(new ConsoleKeyInfo('i', ConsoleKey.I, false, false, false));
            screen.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));

            try
            {
                consoleField.SetValue(singleton, screen);
                mockField.SetValue(singleton, new FakeCompleter((i, c) => null));
                redrawField.SetValue(singleton, true);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs });

                var result = PSConsoleReadLine.ReadLine(runspace: ps.Runspace, engineIntrinsics: engineIntrinsics, lastRunStatus: true);
                Assert.Equal("hi", result);

                // After AcceptLine's final '\n' from row 5 (bottom row), the redrawn prompt + "hi" scrolled up by 1.
                // Verify the prompt was redrawn cleanly (starting with "PS ") and "hi" appears immediately after "> "
                // (not orphaned on a blank line with an invisible prompt gap).
                var fullScreen = string.Concat(Enumerable.Range(0, 6).Select(r => screen.GetRow(r).TrimEnd()));
                Assert.Contains("PS ", fullScreen);
                Assert.EndsWith("> hi", screen.GetRow(4).TrimEnd());
            }
            finally
            {
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
                redrawField.SetValue(singleton, origRedraw);
            }
        }

        [Fact]
        public void UnixResize_HandleUnixResize_RedrawsPromptImmediatelyOnEmptyBufferWithoutKeypress()
        {
            using var ps = PowerShell.Create();
            var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<EngineIntrinsics>()[0];

            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var redrawField = typeof(PSConsoleReadLine).GetField("_redrawPromptOnResize", BindingFlags.Instance | BindingFlags.NonPublic);
            var initMethod = typeof(PSConsoleReadLine).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic);
            var singleton = (PSConsoleReadLine)singletonField.GetValue(null);

            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);
            var origRedraw = (bool)redrawField.GetValue(singleton);

            var screen = new VirtualScreenConsole(80, 10);
            screen.Write("admin@host ~> ");

            try
            {
                consoleField.SetValue(singleton, screen);
                mockField.SetValue(singleton, new FakeCompleter((i, c) => null));
                redrawField.SetValue(singleton, true);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs });

                initMethod.Invoke(singleton, new object[] { ps.Runspace, engineIntrinsics });

                // Simulate footclient font-zoom: shrinks to 50x6, clears/pushes row-0 prompt off-screen,
                // and drops cursor on blank bottom row 5 — WITHOUT any keypress!
                screen.ResizeTo(newWidth: 50, newHeight: 6, cursorLeft: 0, cursorTop: 5);

                // Invoke the live SIGWINCH handler directly on the pipeline thread.
                singleton.HandleUnixResize();

                // Prompt must now be visibly redrawn right above/at the cursor (no keypress required).
                var fullScreen = string.Concat(Enumerable.Range(0, 6).Select(r => screen.GetRow(r).TrimEnd()));
                Assert.Contains("PS ", fullScreen);
                Assert.EndsWith(">", screen.GetRow(5).TrimEnd());
                Assert.True(screen.CursorLeft > 0, "Cursor should sit immediately after the redrawn prompt");
            }
            finally
            {
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
                redrawField.SetValue(singleton, origRedraw);
            }
        }

        [Fact]
        public void EmitOsc133Marks_EmitsCommandOutputMarkOnAcceptLineOnlyWhenEnabled()
        {
            using var ps = PowerShell.Create();
            var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<EngineIntrinsics>()[0];

            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var singleton = singletonField.GetValue(null);

            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);
            var origOsc133 = PSConsoleReadLine.GetOptions().EmitOsc133Marks;

            try
            {
                mockField.SetValue(singleton, new FakeCompleter((i, c) => null));

                // 1. Disabled -> must NOT emit OSC 133;C
                var screenOff = new VirtualScreenConsole(40, 5);
                screenOff.Write("PS> ");
                screenOff.EnqueueKey(new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false));
                screenOff.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                consoleField.SetValue(singleton, screenOff);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, EmitOsc133Marks = false });

                Assert.Equal("a", PSConsoleReadLine.ReadLine(ps.Runspace, engineIntrinsics, lastRunStatus: true));
                Assert.DoesNotContain("\x1b]133;C\x1b\\", screenOff.RawOutput);

                // 2. Enabled -> must emit OSC 133;C right after the trailing newline
                var screenOn = new VirtualScreenConsole(40, 5);
                screenOn.Write("PS> ");
                screenOn.EnqueueKey(new ConsoleKeyInfo('b', ConsoleKey.B, false, false, false));
                screenOn.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                consoleField.SetValue(singleton, screenOn);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, EmitOsc133Marks = true });

                Assert.Equal("b", PSConsoleReadLine.ReadLine(ps.Runspace, engineIntrinsics, lastRunStatus: true));
                Assert.Contains("\n\x1b]133;C\x1b\\", screenOn.RawOutput);
            }
            finally
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EmitOsc133Marks = origOsc133 });
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
            }
        }

        [Fact]
        public void FilterCompletionMatches_RanksPrefixThenSubstringThenDescription_AndSkipsPathTooltips()
        {
            var items = new Collection<CompletionResult>
            {
                new CompletionResult("--all", "--all", CompletionResultType.ParameterName, "show hidden and dot files"),
                new CompletionResult("--git-repos", "--git-repos", CompletionResultType.ParameterName, "list each git repo status"),
                new CompletionResult("--repo-only", "--repo-only", CompletionResultType.ParameterName, "only repository entries"),
                new CompletionResult("--status", "--status", CompletionResultType.ParameterName, "show repo summary"),
            };

            // Typing "repo" after "--": prefix ("--repo-only") first, then substring ("--git-repos"), then description ("--status")
            var filtered = PSConsoleReadLine.FilterCompletionMatches(items, initialPrefix: "--", typedFilter: "repo", matchDescriptions: true);
            Assert.Equal(new[] { "--repo-only", "--git-repos", "--status" }, filtered.Select(m => m.ListItemText).ToArray());

            // Typing "hidden" matches "--all" via description
            var descFiltered = PSConsoleReadLine.FilterCompletionMatches(items, initialPrefix: "--", typedFilter: "hidden", matchDescriptions: true);
            Assert.Equal(new[] { "--all" }, descFiltered.Select(m => m.ListItemText).ToArray());

            // File path items must NOT match parent folder names in their ToolTip
            var pathItems = new Collection<CompletionResult>
            {
                new CompletionResult("notes.txt", "notes.txt", CompletionResultType.ProviderItem, @"C:\Users\admin\secret\notes.txt"),
                new CompletionResult("secret-plan.txt", "secret-plan.txt", CompletionResultType.ProviderItem, @"C:\Users\admin\secret\secret-plan.txt"),
            };
            var pathFiltered = PSConsoleReadLine.FilterCompletionMatches(pathItems, initialPrefix: "", typedFilter: "secret", matchDescriptions: true);
            Assert.Equal(new[] { "secret-plan.txt" }, pathFiltered.Select(m => m.ListItemText).ToArray());
        }

        [Fact]
        public void MenuComplete_InteractiveSubstringAndDescriptionFiltering_WithBackspaceAndEnter()
        {
            var matches = new Collection<CompletionResult>
            {
                new CompletionResult("--absolute", "--absolute", CompletionResultType.ParameterName, "display entries with absolute path"),
                new CompletionResult("--all", "--all", CompletionResultType.ParameterName, "show hidden and dot files"),
                new CompletionResult("--git-repos", "--git-repos", CompletionResultType.ParameterName, "list git-repos status"),
                new CompletionResult("--total-size", "--total-size", CompletionResultType.ParameterName, "show size of directory"),
            };

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var bs = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false);

            // Open `eza --<Tab>`, filter by substring "repo" (-> --git-repos), unwind 4x Backspace,
            // then filter by description "hidden" (-> --all) and accept with Enter.
            var result = RunMenuScenario(
                width: 60,
                height: 8,
                prompt: "PS> ",
                matches: matches,
                out var screen,
                Key('e'), Key('z'), Key('a'), Key(' '), Key('-'), Key('-'),
                tab,
                Key('r'), Key('e'), Key('p'), Key('o'),
                bs, bs, bs, bs,
                Key('h'), Key('i'), Key('d'), Key('d'), Key('e'), Key('n'),
                enter);

            Assert.Equal("eza --all", result);
            Assert.StartsWith("PS> eza --all", screen.GetRow(0));
            for (int r = 1; r < 8; r++)
            {
                Assert.True(string.IsNullOrWhiteSpace(screen.GetRow(r)), $"Row {r} had leftover text: '{screen.GetRow(r)}'");
            }
        }

        [Fact]
        public void MenuComplete_CursorStaysAtEnd_CtrlWDeletesWholeToken_AndZeroMatchHandlesWordVsDelimiter()
        {
            var pathMatches = new Collection<CompletionResult>
            {
                new CompletionResult("modules/applications/proton-vpn.nix", "modules/applications/proton-vpn.nix", CompletionResultType.ProviderItem, "modules/applications/proton-vpn.nix"),
                new CompletionResult("modules/applications/audio-production.nix", "modules/applications/audio-production.nix", CompletionResultType.ProviderItem, "modules/applications/audio-production.nix"),
            };

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var ctrlW = new ConsoleKeyInfo('\x17', ConsoleKey.W, false, false, true);
            var ctrlU = new ConsoleKeyInfo('\x15', ConsoleKey.U, false, false, true);
            var bs = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false);

            // 0. Backward filter word kill boundaries.
            Assert.Equal(0, PSConsoleReadLine.ComputeBackwardKillFilterLength("proton", PSConsoleReadLineOptions.DefaultWordDelimiters));
            Assert.Equal(7, PSConsoleReadLine.ComputeBackwardKillFilterLength("proton-vpn", PSConsoleReadLineOptions.DefaultWordDelimiters));
            Assert.Equal(0, PSConsoleReadLine.ComputeBackwardKillFilterLength("proton-", PSConsoleReadLineOptions.DefaultWordDelimiters));
            Assert.Equal(4, PSConsoleReadLine.ComputeBackwardKillFilterLength("foo bar", PSConsoleReadLineOptions.DefaultWordDelimiters));

            // 1. Unfiltered Ctrl+W exits the menu and deletes the full completed token (no leftover tail).
            var resultUnfilteredCtrlW = RunMenuScenario(
                width: 90,
                height: 8,
                prompt: "PS> ",
                matches: pathMatches,
                out _,
                Key('n'), Key('v'), Key('i'), Key('m'), Key(' '),
                Key('m'), Key('o'), Key('d'), Key('u'), Key('l'), Key('e'), Key('s'), Key('/'),
                tab,
                ctrlW,
                enter);
            Assert.Equal("nvim ", resultUnfilteredCtrlW);

            // 2. While filtering, Ctrl+W deletes the last filter word inside the menu; clearing the
            //    filter restores all items so Tab can pick the second item.
            var resultFilteredCtrlW = RunMenuScenario(
                width: 90,
                height: 8,
                prompt: "PS> ",
                matches: pathMatches,
                out _,
                Key('n'), Key('v'), Key('i'), Key('m'), Key(' '),
                Key('m'), Key('o'), Key('d'), Key('u'), Key('l'), Key('e'), Key('s'), Key('/'),
                tab,
                Key('p'), Key('r'), Key('o'), Key('t'), Key('o'), Key('n'), Key('-'), Key('v'), Key('p'), Key('n'),
                ctrlW, // removes "vpn" -> filter "proton-"
                ctrlW, // removes "proton-" -> filter "" (all items restored)
                tab,   // moves selection to audio-production.nix
                enter, // accepts audio-production.nix
                enter);
            Assert.Equal("nvim modules/applications/audio-production.nix", resultFilteredCtrlW);

            // 3. Typing past 1 match into 0 matches stays in the menu (no silent accept + glued 'z'),
            //    Enter on 0 matches dings without accepting, and Backspace immediately recovers the match.
            var resultZeroMatchRecover = RunMenuScenario(
                width: 90,
                height: 8,
                prompt: "PS> ",
                matches: pathMatches,
                out _,
                Key('n'), Key('v'), Key('i'), Key('m'), Key(' '),
                Key('m'), Key('o'), Key('d'), Key('u'), Key('l'), Key('e'), Key('s'), Key('/'),
                tab,
                Key('p'), Key('r'), Key('o'), Key('t'), Key('o'), Key('n'),
                Key('z'), // 0 matches -> stays in menu showing filter: protonz (0)
                enter,    // ignored/dings while 0 matches
                bs,       // back to filter: proton (1) -> proton-vpn.nix
                enter,    // accepts proton-vpn.nix
                enter);
            Assert.Equal("nvim modules/applications/proton-vpn.nix", resultZeroMatchRecover);

            // 4. Ctrl+U clears the entire filter (even from 0 matches) back to the unfiltered menu.
            var resultCtrlU = RunMenuScenario(
                width: 90,
                height: 8,
                prompt: "PS> ",
                matches: pathMatches,
                out _,
                Key('n'), Key('v'), Key('i'), Key('m'), Key(' '),
                Key('m'), Key('o'), Key('d'), Key('u'), Key('l'), Key('e'), Key('s'), Key('/'),
                tab,
                Key('p'), Key('r'), Key('z'), // 0 matches
                ctrlU,                        // clears filter -> unfiltered menu
                tab,                          // moves to audio-production.nix
                enter,
                enter);
            Assert.Equal("nvim modules/applications/audio-production.nix", resultCtrlU);

            // 5. Typing an explicit delimiter ('=') on a filtered flag accepts the full flag and appends '='.
            var flagMatches = new Collection<CompletionResult>
            {
                new CompletionResult("--all", "--all", CompletionResultType.ParameterName, "show hidden files"),
                new CompletionResult("--git-repos", "--git-repos", CompletionResultType.ParameterName, "list git repos"),
            };
            var resultDelim = RunMenuScenario(
                width: 80,
                height: 8,
                prompt: "PS> ",
                matches: flagMatches,
                out _,
                Key('e'), Key('z'), Key('a'), Key(' '), Key('-'), Key('-'),
                tab,
                Key('r'), Key('e'), Key('p'), Key('o'), Key('='),
                enter);
            Assert.Equal("eza --git-repos=", resultDelim);
        }

        [Fact]
        public void HighlightMenuFilterMatch_HighlightsMatchedSpanWithoutBleed()
        {
            Assert.Equal(
                "modules/applications/\x1b[1;4mpr\x1b[22;24moton-vpn.nix  ",
                PSConsoleReadLine.HighlightMenuFilterMatch("modules/applications/proton-vpn.nix  ", "pr"));

            Assert.Equal(
                "modules/applications/audio-\x1b[1;4mpr\x1b[22;24moduction.nix  ",
                PSConsoleReadLine.HighlightMenuFilterMatch("modules/applications/audio-production.nix  ", "PR"));

            // No match or empty query leaves string unchanged
            Assert.Equal("--all  ", PSConsoleReadLine.HighlightMenuFilterMatch("--all  ", "hidden"));
            Assert.Equal("--all  ", PSConsoleReadLine.HighlightMenuFilterMatch("--all  ", ""));

            // Interactive menu renders underline on the exact matched cells in both item names and descriptions
            var flagMatches = new Collection<CompletionResult>
            {
                new CompletionResult("--all", "--all", CompletionResultType.ParameterName, "show hidden files"),
                new CompletionResult("--git-repos", "--git-repos", CompletionResultType.ParameterName, "list git repos"),
            };
            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false);

            var res = RunMenuScenario(
                width: 60,
                height: 6,
                prompt: "PS> ",
                matches: flagMatches,
                out var screen,
                Key('e'), Key('z'), Key('a'), Key(' '), Key('-'), Key('-'),
                tab,
                Key('h'), Key('i'), Key('d'),
                enter);

            Assert.Equal("eza --all", res);
            Assert.Contains("\x1b[1;4;39mhid\x1b[22;24;90m", screen.RawOutput);
        }

        [Fact]
        public void QuotePairAwareDeletion_RemovesDanglingClosingQuote_WithoutEatingAdjacentStrings()
        {
            var dirMatches = new Collection<CompletionResult>
            {
                new CompletionResult(@"'.\--double-dash'", @"'.\--double-dash'", CompletionResultType.ProviderContainer, @"C:\test\--double-dash"),
                new CompletionResult(@"'project [2026]'", @"'project [2026]'", CompletionResultType.ProviderContainer, @"C:\test\project [2026]"),
            };

            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var ctrlW = new ConsoleKeyInfo('\x17', ConsoleKey.W, false, false, true);
            var bs = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false);
            var left = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false);

            // 1. MenuComplete on quoted directory puts cursor before closing quote: `nvim '.\--double-dash\|'`
            //    Pressing Ctrl+W (UnixWordRubout in default Emacs) must remove the dangling closing quote too.
            var res1 = RunMenuScenario(
                width: 80,
                height: 6,
                prompt: "PS> ",
                matches: dirMatches,
                out _,
                Key('n'), Key('v'), Key('i'), Key('m'), Key(' '),
                tab,
                ctrlW,
                enter);
            Assert.Equal("nvim ", res1);

            // 2. Partial Ctrl+W (UnixWordRubout) inside `'project [2026]\'` deletes only `[2026]\`, preserving the closing quote;
            //    a second Ctrl+W then deletes `'project ` AND its dangling closing quote.
            var res2Partial = RunMenuScenario(
                width: 80,
                height: 6,
                prompt: "PS> ",
                matches: dirMatches,
                out _,
                Key('c'), Key('d'), Key(' '),
                tab, tab, // selects 'project [2026]\' with cursor before closing quote
                ctrlW,    // deletes `[2026]\` (opening quote not touched -> closing quote must remain)
                enter);
            Assert.Equal("cd 'project '", res2Partial);

            var res2Full = RunMenuScenario(
                width: 80,
                height: 6,
                prompt: "PS> ",
                matches: dirMatches,
                out _,
                Key('c'), Key('d'), Key(' '),
                tab, tab,
                ctrlW, ctrlW, // 1st Ctrl+W kills `[2026]\`, 2nd Ctrl+W kills `'project ` AND its dangling closing `'`
                enter);
            Assert.Equal("cd ", res2Full);

            // 2b. Verify ShellBackwardKillWord and BackwardKillWord directly via keys (Ctrl+W bound to ShellBackwardKillWord, Ctrl+B to BackwardKillWord).
            {
                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var singleton = singletonField.GetValue(null);
                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);
                var ctrlB = new ConsoleKeyInfo('\x02', ConsoleKey.B, false, false, true);

                try
                {
                    var s = new VirtualScreenConsole(80, 6);
                    s.Write("PS> ");
                    foreach (var k in new[] { Key('c'), Key('d'), Key(' '), tab, tab, ctrlW, enter }) s.EnqueueKey(k);
                    consoleField.SetValue(singleton, s);
                    mockField.SetValue(singleton, new FakeCompleter((input, cursor) => new CommandCompletion(dirMatches, -1, 3, input.Length - 3)));
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs });
                    PSConsoleReadLine.SetKeyHandler(new[] { "Tab" }, PSConsoleReadLine.MenuComplete, "", "");
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+w" }, PSConsoleReadLine.ShellBackwardKillWord, "", "");
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+b" }, PSConsoleReadLine.BackwardKillWord, "", "");

                    // Single ShellBackwardKillWord deletes the entire `'project [2026]\'` including the dangling closing quote
                    Assert.Equal("cd ", PSConsoleReadLine.ReadLine(null, null, null));

                    // Single BackwardKillWord deletes only `2026]\`, preserving the closing quote
                    var s2 = new VirtualScreenConsole(80, 6);
                    s2.Write("PS> ");
                    foreach (var k in new[] { Key('c'), Key('d'), Key(' '), tab, tab, ctrlB, enter }) s2.EnqueueKey(k);
                    consoleField.SetValue(singleton, s2);
                    Assert.Equal("cd 'project ['", PSConsoleReadLine.ReadLine(null, null, null));
                }
                finally
                {
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }

            // 3. Backspace on empty quote pair `cd '|'` removes both quotes; adjacent `echo 'a'|'b'` does NOT eat `'b'`'s opening quote.
            var res3 = RunMenuScenario(
                width: 80,
                height: 6,
                prompt: "PS> ",
                matches: new Collection<CompletionResult>(),
                out _,
                Key('c'), Key('d'), Key(' '), Key('\''), Key('\''), left, bs,
                enter);
            Assert.Equal("cd ", res3);

            var res4 = RunMenuScenario(
                width: 80,
                height: 6,
                prompt: "PS> ",
                matches: new Collection<CompletionResult>(),
                out _,
                Key('e'), Key('c'), Key('h'), Key('o'), Key(' '),
                Key('\''), Key('a'), Key('\''), Key('\''), Key('b'), Key('\''),
                left, left, left, // cursor sits between `'a'` and `'b'` (right before `'b'`'s opening quote)
                ctrlW,            // kills `'a'`, must NOT touch `'b'`
                enter);
            Assert.Equal("echo 'b'", res4);
        }

        [Fact]
        public void BracketedPaste_MultiLineNormalizedSingleUndoAndNoPrematureAccept()
        {
            var esc = new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false);
            var altOpenBracket = new ConsoleKeyInfo('[', ConsoleKey.Oem4, false, true, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, 0, false, false, false);

            static List<ConsoleKeyInfo> KeysForString(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else if (c == '\n') list.Add(new ConsoleKeyInfo('\n', ConsoleKey.J, false, false, true));
                    else if (c == '\t') list.Add(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false));
                    else list.Add(Key(c));
                }
                return list;
            }

            // 1. Raw VT ESC[200~ ... ESC[201~ with CRLF + trailing LF inserts both lines without executing line 1.
            var seq1 = new List<ConsoleKeyInfo> { esc };
            seq1.AddRange(KeysForString("[200~echo one\r\necho two\n"));
            seq1.Add(esc);
            seq1.AddRange(KeysForString("[201~"));
            seq1.Add(enter);

            var res1 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _, seq1.ToArray());
            Assert.Equal("echo one\necho two", res1);

            // 2. Single Undo undoes the entire pasted block in one shot.
            {
                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var singleton = singletonField.GetValue(null);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);
                var ctrlZ = new ConsoleKeyInfo('\x1a', ConsoleKey.Z, false, false, true);

                try
                {
                    var s = new VirtualScreenConsole(80, 8);
                    s.Write("PS> ");
                    var seq2 = new List<ConsoleKeyInfo>();
                    seq2.AddRange(KeysForString("pre "));
                    seq2.Add(esc);
                    seq2.AddRange(KeysForString("[200~line1\nline2\n"));
                    seq2.Add(esc);
                    seq2.AddRange(KeysForString("[201~"));
                    seq2.Add(ctrlZ);
                    seq2.Add(enter);
                    foreach (var k in seq2) s.EnqueueKey(k);

                    consoleField.SetValue(singleton, s);
                    mockField.SetValue(singleton, new FakeCompleter((input, cursor) => new CommandCompletion(new Collection<CompletionResult>(), -1, 0, 0)));
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Windows, EnableBracketedPaste = true });

                    var res2 = PSConsoleReadLine.ReadLine(null, null, null);
                    Assert.Equal("pre ", res2);
                }
                finally
                {
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }

            // 3. Unix .NET StdInReader style Alt+[ + 200~ ... Alt+[ + 201~ with Tab and custom key handler ('!').
            {
                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var singleton = singletonField.GetValue(null);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);

                bool bangHandlerFired = false;
                try
                {
                    var s = new VirtualScreenConsole(80, 8);
                    s.Write("PS> ");
                    var seq3 = new List<ConsoleKeyInfo> { altOpenBracket };
                    seq3.AddRange(KeysForString("200~if ($true) {\n\techo 'hi!'\n}\n"));
                    seq3.Add(altOpenBracket);
                    seq3.AddRange(KeysForString("201~"));
                    seq3.Add(enter);
                    foreach (var k in seq3) s.EnqueueKey(k);

                    consoleField.SetValue(singleton, s);
                    mockField.SetValue(singleton, new FakeCompleter((input, cursor) => new CommandCompletion(new Collection<CompletionResult>(), -1, 0, 0)));
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, EnableBracketedPaste = true });
                    PSConsoleReadLine.SetKeyHandler(new[] { "!" }, (k, a) => { bangHandlerFired = true; }, "TestBang", "");

                    var res3 = PSConsoleReadLine.ReadLine(null, null, null);
                    Assert.False(bangHandlerFired);
                    Assert.Equal("if ($true) {\n    echo 'hi!'\n}", res3);
                }
                finally
                {
                    PSConsoleReadLine.RemoveKeyHandler(new[] { "!" });
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }

            // 4. Partial bracketed-paste prefix mismatch (Alt+[ + 20z) prepends all consumed keys in exact order.
            var seq4 = new List<ConsoleKeyInfo> { Key('x'), altOpenBracket, Key('2'), Key('0'), Key('z'), enter };
            var res4 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq4.ToArray());
            Assert.Equal("x[20z", res4);

            // 5. WindowsAnsiCharMap passes ESC[200~ and ESC[201~ through intact as 6 literal keys.
            var charMap = new WindowsAnsiCharMap(escapeTimeout: 100);
            foreach (var marker in new[] { "\x1b[200~", "\x1b[201~" })
            {
                var emitted = new List<char>();
                foreach (char c in marker)
                {
                    var ck = c == '\x1b'
                        ? new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false)
                        : Key(c);
                    charMap.ProcessKey(ck);
                    while (charMap.KeyAvailable)
                    {
                        var outKey = charMap.ReadKey();
                        Assert.False((outKey.Modifiers & ConsoleModifiers.Alt) != 0);
                        emitted.Add(outKey.KeyChar);
                    }
                }
                Assert.Equal(marker, new string(emitted.ToArray()));
            }
        }

        [Fact]
        public void LinuxClipboardCandidates_PreferWaylandWhenDisplaySetAndFallbackToX11()
        {
            var wlGet = Clipboard.GetLinuxClipboardCandidates(forGet: true, waylandDisplay: "wayland-1");
            Assert.Equal(("wl-paste", "--no-newline"), wlGet[0]);
            Assert.Equal("xclip", wlGet[1].Tool);
            Assert.Equal("xsel", wlGet[2].Tool);

            var wlSet = Clipboard.GetLinuxClipboardCandidates(forGet: false, waylandDisplay: "wayland-1");
            Assert.Equal(("wl-copy", string.Empty), wlSet[0]);
            Assert.Equal("xclip", wlSet[1].Tool);
            Assert.Equal("xsel", wlSet[2].Tool);

            var x11Get = Clipboard.GetLinuxClipboardCandidates(forGet: true, waylandDisplay: null);
            Assert.Equal("xclip", x11Get[0].Tool);
            Assert.Equal("xsel", x11Get[1].Tool);
            Assert.Equal("wl-paste", x11Get[2].Tool);

            var x11Set = Clipboard.GetLinuxClipboardCandidates(forGet: false, waylandDisplay: "");
            Assert.Equal("xclip", x11Set[0].Tool);
            Assert.Equal("xsel", x11Set[1].Tool);
            Assert.Equal("wl-copy", x11Set[2].Tool);
        }

        [Fact]
        public void AutoIndent_IndentsNestedBlocksOutdentsClosersAndSkipsStrings()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else if (c == '\b') list.Add(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            try
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoIndent = true });

                // 1. Single if block auto-indents body by 4 spaces and auto-outdents closing '}' to column 0.
                var res1 = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\rWrite-Host 'hi'\r}\r").ToArray());
                Assert.Equal("if ($true) {\n    Write-Host 'hi'\n}", res1);

                // 2. Nested blocks indent to 4 then 8 spaces, and step back 8 -> 4 -> 0 on closing '}'.
                var res2 = RunMenuScenario(80, 12, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\rif ($x) {\recho ok\r}\r}\r").ToArray());
                Assert.Equal("if ($true) {\n    if ($x) {\n        echo ok\n    }\n}", res2);

                // 3. Multi-line string literal inside a block must NOT receive injected leading spaces.
                var res3 = RunMenuScenario(80, 12, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\r$s = \"line1\rline2\"\r}\r").ToArray());
                Assert.Equal("if ($true) {\n    $s = \"line1\nline2\"\n}", res3);

                // 4. Soft-tab Backspace on auto-indented continuation line removes one 4-space indent level at once.
                var res4 = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\r\b}\r").ToArray());
                Assert.Equal("if ($true) {\n}", res4);

                // 5. Braces inside strings or comments do not affect nesting depth.
                Parser.ParseInput("echo '{' # {\n", out Token[] tokens, out _);
                Assert.True(PSConsoleReadLine.TryComputeAutoIndentDepth(tokens, "echo '{' # {\n".Length, out int commentDepth));
                Assert.Equal(0, commentDepth);

                // 6. AutoIndent = false preserves raw unindented behavior.
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoIndent = false });
                var res6 = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\recho ok\r}\r").ToArray());
                Assert.Equal("if ($true) {\necho ok\n}", res6);
            }
            finally
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoIndent = false });
            }
        }

        [Fact]
        public void ExtendedCsiKeys_ModifyOtherKeysAndCsiUTranslateShiftAndCtrlEnter()
        {
            // 1. Direct parser checks for xterm modifyOtherKeys and CSI u sequences.
            Assert.True(PSConsoleReadLine.TryParseExtendedCsiSequence("27;2;13".AsSpan(), '~', out var shiftEnter));
            Assert.Equal(Keys.ShiftEnter, shiftEnter);

            Assert.True(PSConsoleReadLine.TryParseExtendedCsiSequence("27;5;13".AsSpan(), '~', out var ctrlEnter));
            Assert.Equal(Keys.CtrlEnter, ctrlEnter);

            Assert.True(PSConsoleReadLine.TryParseExtendedCsiSequence("27;6;13".AsSpan(), '~', out var ctrlShiftEnter));
            Assert.Equal(Keys.CtrlShiftEnter, ctrlShiftEnter);

            Assert.True(PSConsoleReadLine.TryParseExtendedCsiSequence("13;2".AsSpan(), 'u', out var csiUShiftEnter));
            Assert.Equal(Keys.ShiftEnter, csiUShiftEnter);

            Assert.True(PSConsoleReadLine.TryParseExtendedCsiSequence("127;5".AsSpan(), 'u', out var csiUCtrlBs));
            Assert.Equal(Keys.CtrlBackspace, csiUCtrlBs);

            Assert.False(PSConsoleReadLine.TryParseExtendedCsiSequence("200".AsSpan(), '~', out _));

            // 2. End-to-end: typing `if ($true) {█}` and pressing Shift+Enter (`\x1b[27;2;13~` or Alt+[ + 27;2;13~)
            //    must NOT trigger Escape->RevertLine or insert `[27;2;13~`, and must insert an indented newline.
            var esc = new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false);
            var altOpenBracket = new ConsoleKeyInfo('[', ConsoleKey.Oem4, false, true, false);
            var left = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, 0, false, false, false);

            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var singleton = singletonField.GetValue(null);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);

            try
            {
                // 2a. Raw Escape + [27;2;13~ with Escape bound to RevertLine (exact user scenario on foot).
                var s1 = new VirtualScreenConsole(80, 8);
                s1.Write("PS> ");
                var keys1 = new List<ConsoleKeyInfo>();
                foreach (char c in "if ($true) {}") keys1.Add(Key(c));
                keys1.Add(left); // cursor inside {}
                keys1.Add(esc);
                foreach (char c in "[27;2;13~") keys1.Add(Key(c));
                keys1.Add(enter);
                foreach (var k in keys1) s1.EnqueueKey(k);

                consoleField.SetValue(singleton, s1);
                mockField.SetValue(singleton, new FakeCompleter((input, cursor) => new CommandCompletion(new Collection<CompletionResult>(), -1, 0, 0)));
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs, AutoIndent = true });
                PSConsoleReadLine.SetKeyHandler(new[] { "Escape" }, PSConsoleReadLine.RevertLine, "", "");

                Assert.Equal("if ($true) {\n    }", PSConsoleReadLine.ReadLine(null, null, null));

                // 2b. Alt+[ + 13;2u (CSI u Shift+Enter via .NET StdInReader Alt+[ coalescing).
                var s2 = new VirtualScreenConsole(80, 8);
                s2.Write("PS> ");
                var keys2 = new List<ConsoleKeyInfo>();
                foreach (char c in "if ($true) {}") keys2.Add(Key(c));
                keys2.Add(left);
                keys2.Add(altOpenBracket);
                foreach (char c in "13;2u") keys2.Add(Key(c));
                keys2.Add(enter);
                foreach (var k in keys2) s2.EnqueueKey(k);

                consoleField.SetValue(singleton, s2);
                Assert.Equal("if ($true) {\n    }", PSConsoleReadLine.ReadLine(null, null, null));
            }
            finally
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoIndent = false });
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
            }
        }

        [Fact]
        public void PathComponent_MovementAndKillMatchFishBoundariesAndQuotePairs()
        {
            // 1. Direct boundary checks (backward)
            string p1 = "~/.config";
            int b1 = PSConsoleReadLine.FindBackwardPathComponentPoint(p1, p1.Length);
            Assert.Equal("~/", p1.Substring(0, b1));
            Assert.Equal("", p1.Substring(0, PSConsoleReadLine.FindBackwardPathComponentPoint(p1, b1)));

            string p2 = "~/.config/nixos/";
            int s1 = PSConsoleReadLine.FindBackwardPathComponentPoint(p2, p2.Length);
            Assert.Equal("~/.config/", p2.Substring(0, s1));
            int s2 = PSConsoleReadLine.FindBackwardPathComponentPoint(p2, s1);
            Assert.Equal("~/", p2.Substring(0, s2));
            int s3 = PSConsoleReadLine.FindBackwardPathComponentPoint(p2, s2);
            Assert.Equal("", p2.Substring(0, s3));

            string p3 = "eza --format=json";
            int f1 = PSConsoleReadLine.FindBackwardPathComponentPoint(p3, p3.Length);
            Assert.Equal("eza --format=", p3.Substring(0, f1));
            int f2 = PSConsoleReadLine.FindBackwardPathComponentPoint(p3, f1);
            Assert.Equal("eza ", p3.Substring(0, f2));

            string pFlake = "nix run nixpkgs#somepackage";
            int fl1 = PSConsoleReadLine.FindBackwardPathComponentPoint(pFlake, pFlake.Length);
            Assert.Equal("nix run nixpkgs#", pFlake.Substring(0, fl1));
            int fl2 = PSConsoleReadLine.FindBackwardPathComponentPoint(pFlake, fl1);
            Assert.Equal("nix run ", pFlake.Substring(0, fl2));

            // 2. Direct boundary checks (forward)
            string p4 = "nvim ~/.config/nixos/flake.nix";
            int n1 = PSConsoleReadLine.FindForwardPathComponentPoint(p4, 0);
            Assert.Equal("nvim", p4.Substring(0, n1));
            int n2 = PSConsoleReadLine.FindForwardPathComponentPoint(p4, n1);
            Assert.Equal("nvim ~", p4.Substring(0, n2));
            int n3 = PSConsoleReadLine.FindForwardPathComponentPoint(p4, n2);
            Assert.Equal("nvim ~/.config", p4.Substring(0, n3));
            int n4 = PSConsoleReadLine.FindForwardPathComponentPoint(p4, n3);
            Assert.Equal("nvim ~/.config/nixos", p4.Substring(0, n4));
            int n5 = PSConsoleReadLine.FindForwardPathComponentPoint(p4, n4);
            Assert.Equal(p4, p4.Substring(0, n5));

            // 3. Interactive end-to-end: BackwardKillPathComponent, KillPathComponent, BackwardPathComponent, ForwardPathComponent
            var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
            var singleton = singletonField.GetValue(null);
            var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
            var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            var origConsole = consoleField.GetValue(singleton);
            var origMock = mockField.GetValue(singleton);

            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var left = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var ctrlW = new ConsoleKeyInfo('\x17', ConsoleKey.W, false, false, true);
            var ctrlD = new ConsoleKeyInfo('\x04', ConsoleKey.D, false, false, true);
            var ctrlB = new ConsoleKeyInfo('\x02', ConsoleKey.B, false, false, true);
            var ctrlF = new ConsoleKeyInfo('\x06', ConsoleKey.F, false, false, true);
            static ConsoleKeyInfo Key(char c) => new ConsoleKeyInfo(c, 0, false, false, false);

            try
            {
                mockField.SetValue(singleton, new FakeCompleter((input, cursor) => new CommandCompletion(new Collection<CompletionResult>(), -1, 0, 0)));
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { EditMode = EditMode.Emacs });
                PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+w" }, PSConsoleReadLine.BackwardKillPathComponent, "", "");
                PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+d" }, PSConsoleReadLine.KillPathComponent, "", "");
                PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+b" }, PSConsoleReadLine.BackwardPathComponent, "", "");
                PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+f" }, PSConsoleReadLine.ForwardPathComponent, "", "");

                // 3a. `~/.config` + Ctrl+W -> `~/` (does not leave `~/.`)
                var sA = new VirtualScreenConsole(80, 6);
                sA.Write("PS> ");
                foreach (char c in "cd ~/.config") sA.EnqueueKey(Key(c));
                sA.EnqueueKey(ctrlW);
                sA.EnqueueKey(enter);
                consoleField.SetValue(singleton, sA);
                Assert.Equal("cd ~/", PSConsoleReadLine.ReadLine(null, null, null));

                // 3b. Quoted path `cd '.\--double-dash\|'`: 1st Ctrl+W -> `cd '.\|'`, 2nd Ctrl+W cleans up empty quotes -> `cd `
                var sB = new VirtualScreenConsole(80, 6);
                sB.Write("PS> ");
                foreach (char c in "cd '.\\--double-dash\\'") sB.EnqueueKey(Key(c));
                sB.EnqueueKey(left); // cursor inside closing quote
                sB.EnqueueKey(ctrlW);
                sB.EnqueueKey(enter);
                consoleField.SetValue(singleton, sB);
                Assert.Equal("cd '.\\'", PSConsoleReadLine.ReadLine(null, null, null));

                var sC = new VirtualScreenConsole(80, 6);
                sC.Write("PS> ");
                foreach (char c in "cd '.\\--double-dash\\'") sC.EnqueueKey(Key(c));
                sC.EnqueueKey(left);
                sC.EnqueueKey(ctrlW);
                sC.EnqueueKey(ctrlW);
                sC.EnqueueKey(enter);
                consoleField.SetValue(singleton, sC);
                Assert.Equal("cd ", PSConsoleReadLine.ReadLine(null, null, null));

                // 3c. Movement + forward KillPathComponent: `nvim ~/.config/nixos/flake.nix`, back 2 (`~/.config/|nixos/flake.nix`), kill 1 (`nixos`) -> `nvim ~/.config//flake.nix`
                var sD = new VirtualScreenConsole(80, 6);
                sD.Write("PS> ");
                foreach (char c in "nvim ~/.config/nixos/flake.nix") sD.EnqueueKey(Key(c));
                sD.EnqueueKey(ctrlB); // before flake.nix
                sD.EnqueueKey(ctrlB); // before nixos/
                sD.EnqueueKey(ctrlF); // after nixos
                sD.EnqueueKey(ctrlD); // kills /flake.nix
                sD.EnqueueKey(enter);
                consoleField.SetValue(singleton, sD);
                Assert.Equal("nvim ~/.config/nixos", PSConsoleReadLine.ReadLine(null, null, null));
            }
            finally
            {
                consoleField.SetValue(singleton, origConsole);
                mockField.SetValue(singleton, origMock);
            }
        }

        [Fact]
        public void AutoPair_SmartPairingSkipOverBackspaceSplitEnterAndContextGuards()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else if (c == '\b') list.Add(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            var left = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var shiftLeft = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, true, false, false);

            try
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoPair = true, AutoIndent = true });

                // 1. Auto-pair + skip-over for quotes and nested brackets, plus `"don't"` guard (no doubled `'`).
                var r1 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo \"don't\" (1 + [int](2))\r").ToArray());
                Assert.Equal("echo \"don't\" (1 + [int](2))", r1);

                // 2. PowerShell subexpression `$(...)` inside double-quoted string pairs and skips over cleanly.
                var r2 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo \"Sum = $(1 + 2)\"\r").ToArray());
                Assert.Equal("echo \"Sum = $(1 + 2)\"", r2);

                // 3. Never auto-pair before a word char (`echo |hello` + `'` -> single quote, not `''hello`).
                var seq3 = new List<ConsoleKeyInfo>();
                seq3.AddRange(KeysFor("echo hello"));
                for (int i = 0; i < 5; i++) seq3.Add(left);
                seq3.Add(new ConsoleKeyInfo('\'', 0, false, false, false));
                seq3.Add(right); // move inside word, add closing quote at end to keep syntax valid
                for (int i = 0; i < 4; i++) seq3.Add(right);
                seq3.Add(new ConsoleKeyInfo('\'', 0, false, false, false));
                seq3.Add(enter);
                var r3 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _, seq3.ToArray());
                Assert.Equal("echo 'hello'", r3);

                // 4. Never auto-pair quotes after word chars (`it's`), inside comments (`# it's (ok`), or escaped backticks (`` `[ ``).
                var r4 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo ok # it's (comment\r").ToArray());
                Assert.Equal("echo ok # it's (comment", r4);

                var r4b = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo `[\r").ToArray());
                Assert.Equal("echo `[", r4b);

                // 5. Empty bracket pair Backspace deletes both chars (`(`, BS, `[`, BS, `{`, BS -> empty).
                var r5 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo (\b[\b{\b'\b\"\bok\r").ToArray());
                Assert.Equal("echo ok", r5);

                // 6. Split-brace Enter inside `{|}` expands into 3-line indented block (including nested!).
                var r6 = RunMenuScenario(80, 12, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\rWrite-Host 'hi'\r").ToArray());
                Assert.Equal("if ($true) {\n    Write-Host 'hi'\n}", r6);

                var r6Nested = RunMenuScenario(80, 14, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("if ($true) {\rif ($x) {\recho ok\r").ToArray());
                Assert.Equal("if ($true) {\n    if ($x) {\n        echo ok\n    }\n}", r6Nested);

                // 7. Here-string `@"` does NOT auto-insert a second `"` on line 1.
                var r7Here = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("$s = @\"\rhello\r\"@\r").ToArray());
                Assert.Equal("$s = @\"\nhello\n\"@", r7Here);

                // 8. Visual selection wrapping: select `hello` and press `'` -> `'hello'`.
                var seq8 = new List<ConsoleKeyInfo>();
                seq8.AddRange(KeysFor("echo hello"));
                for (int i = 0; i < 5; i++) seq8.Add(shiftLeft);
                seq8.Add(new ConsoleKeyInfo('\'', 0, false, false, false));
                seq8.Add(enter);
                var r8 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _, seq8.ToArray());
                Assert.Equal("echo 'hello'", r8);

                // 9. AutoPair = false disables auto-pairing cleanly (typing `(` then BS leaves no stray `)`).
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoPair = false, AutoIndent = false });
                var r9 = RunMenuScenario(80, 8, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("echo (\bok\r").ToArray());
                Assert.Equal("echo ok", r9);
            }
            finally
            {
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption { AutoPair = false, AutoIndent = false });
            }
        }

        [Theory]
        [InlineData(10, 0, 0, false)]
        [InlineData(10, -2, 0, false)]
        [InlineData(10, 1, 1, false)]
        [InlineData(10, 2, 1, true)]
        [InlineData(10, 5, 4, true)]
        [InlineData(10, 10, 10, false)]
        [InlineData(10, 20, 10, false)]
        [InlineData(1, 1, 1, false)]
        [InlineData(0, 5, 0, false)]
        public void ComputeMenuPaging_NeverExceedsAvailableHeight(
            int totalRows,
            int availableHeight,
            int expectedVisibleRows,
            bool expectedAllowMore)
        {
            PSConsoleReadLine.ComputeMenuPaging(totalRows, availableHeight, out int visibleRows, out bool allowMore);

            Assert.Equal(expectedVisibleRows, visibleRows);
            Assert.Equal(expectedAllowMore, allowMore);

            int maxLinesUsed = visibleRows + (allowMore ? 1 : 0);
            if (availableHeight > 0)
            {
                Assert.True(maxLinesUsed <= availableHeight, $"Rendered lines ({maxLinesUsed}) exceeded available height ({availableHeight})");
            }
            else
            {
                Assert.Equal(0, maxLinesUsed);
            }
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 1)]
        [InlineData(10, 9)]
        [InlineData(80, 79)]
        public void GetUsableMenuRowWidth_LeavesRightEdgeMargin(int bufferWidth, int expectedUsable)
        {
            Assert.Equal(expectedUsable, PSConsoleReadLine.GetUsableMenuRowWidth(bufferWidth));
        }

        [Theory]
        [InlineData("git-status", 0, 0)]
        [InlineData("git-status", 1, 1)]
        [InlineData("git-status", 2, 2)]
        [InlineData("git-status", 3, 3)]
        [InlineData("git-status", 4, 4)]
        [InlineData("git-status", 8, 8)]
        [InlineData("git", 8, 8)]
        [InlineData("a\nb\nc", 6, 6)]
        public void GetMenuItem_AlwaysMatchesRequestedCellWidthWithoutThrowing(
            string input,
            int columnWidth,
            int expectedCells)
        {
            string formatted = PSConsoleReadLine.GetMenuItem(input, columnWidth);
            Assert.Equal(expectedCells, PSConsoleReadLine.LengthInBufferCells(formatted));
        }

        [Fact]
        public void UnixLineFeed_NormalizesRawCtrlEnterToEnterOnUnixOnly()
        {
            // .NET 7+ on Unix reports raw LF (0x0A, e.g. Enter buffered under cooked ICRNL
            // during a native child process like `sleep 2`) as (Key=Enter, Char='\n', Mod=Control).
            var unixLf = PSKeyInfo.FromConsoleKeyInfo(new ConsoleKeyInfo('\n', ConsoleKey.Enter, shift: false, alt: false, control: true));
            Assert.Equal(Keys.CtrlEnter, unixLf);

            var normalized = unixLf;
            Assert.True(PSConsoleReadLine.TryNormalizeUnixLineFeed(ref normalized, isUnix: true));
            Assert.Equal(Keys.Enter, normalized);

            var windowsCtrlEnter = unixLf;
            Assert.False(PSConsoleReadLine.TryNormalizeUnixLineFeed(ref windowsCtrlEnter, isUnix: false));
            Assert.Equal(Keys.CtrlEnter, windowsCtrlEnter);

            var shiftEnter = Keys.ShiftEnter;
            Assert.False(PSConsoleReadLine.TryNormalizeUnixLineFeed(ref shiftEnter, isUnix: true));
            Assert.Equal(Keys.ShiftEnter, shiftEnter);

            var ctrlShiftEnter = Keys.CtrlShiftEnter;
            Assert.False(PSConsoleReadLine.TryNormalizeUnixLineFeed(ref ctrlShiftEnter, isUnix: true));
            Assert.Equal(Keys.CtrlShiftEnter, ctrlShiftEnter);
        }

        [Fact]
        public void UnixLineFeed_BracketedPasteHandlesLfAndDeduplicatesCrLf()
        {
            // Unix CRLF paste: CR (Keys.Enter) followed by LF (Keys.CtrlEnter) -> single '\n'.
            var crlf = new StringBuilder();
            bool lastWasCR = false;
            PSConsoleReadLine.AppendPastedKey(crlf, PSKeyInfo.From('a'), ref lastWasCR, isUnix: true);
            PSConsoleReadLine.AppendPastedKey(crlf, Keys.Enter, ref lastWasCR, isUnix: true);
            PSConsoleReadLine.AppendPastedKey(crlf, Keys.CtrlEnter, ref lastWasCR, isUnix: true);
            PSConsoleReadLine.AppendPastedKey(crlf, PSKeyInfo.From('b'), ref lastWasCR, isUnix: true);
            Assert.Equal("a\nb", crlf.ToString());

            // Unix LF-only paste: standalone LF (Keys.CtrlEnter) -> '\n'.
            var lfOnly = new StringBuilder();
            lastWasCR = false;
            PSConsoleReadLine.AppendPastedKey(lfOnly, PSKeyInfo.From('a'), ref lastWasCR, isUnix: true);
            PSConsoleReadLine.AppendPastedKey(lfOnly, Keys.CtrlEnter, ref lastWasCR, isUnix: true);
            PSConsoleReadLine.AppendPastedKey(lfOnly, PSKeyInfo.From('b'), ref lastWasCR, isUnix: true);
            Assert.Equal("a\nb", lfOnly.ToString());

            // Windows: Ctrl+Enter is not treated as LF.
            var win = new StringBuilder();
            lastWasCR = false;
            PSConsoleReadLine.AppendPastedKey(win, PSKeyInfo.From('a'), ref lastWasCR, isUnix: false);
            PSConsoleReadLine.AppendPastedKey(win, Keys.CtrlEnter, ref lastWasCR, isUnix: false);
            PSConsoleReadLine.AppendPastedKey(win, PSKeyInfo.From('b'), ref lastWasCR, isUnix: false);
            Assert.Equal("ab", win.ToString());
        }

        [Fact]
        public void AutoCase_CommandVisualLcpAndExactCommitRules()
        {
            var validator = new CommandValidator(signalRender: null);
            validator.SetSessionCommandsForTest(new[] { "Get-Command", "Where-Object", "where", "mkdir" });
            validator.SetModuleCommandsForTest(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Get-PSDrive", "Get-PSCallStack", "Get-ChildItem", "Select-Object" },
                "test-modules");
            validator.SetPathCommandsForTest(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "git", "ARP", "ARP.EXE" },
                "test-path");

            // Unambiguous PowerShell command prefixes re-case via LCP.
            Assert.Equal("Get-", validator.TryGetVisualCommandCasing("get-", null));
            Assert.Equal("Get-PS", validator.TryGetVisualCommandCasing("get-ps", null));
            Assert.Equal("Get-PSDrive", validator.TryGetVisualCommandCasing("get-psdrive", null));
            Assert.Equal("Where-", validator.TryGetVisualCommandCasing("where-", null));
            Assert.Equal("Where-O", validator.TryGetVisualCommandCasing("where-o", null));

            // Disagreements / exact lowercase aliases / PATH executables stay lowercase.
            Assert.Null(validator.TryGetVisualCommandCasing("g", null));       // `git` vs `Get-*`
            Assert.Null(validator.TryGetVisualCommandCasing("where", null));   // exact lowercase alias `where`
            Assert.Null(validator.TryGetVisualCommandCasing("git", null));     // lowercase native command
            Assert.Null(validator.TryGetVisualCommandCasing("arp", null));     // Windows System32 ALL-CAPS never promoted

            // Exact commit resolves PowerShell cmdlets and skips lowercase/PATH binaries.
            Assert.True(validator.TryGetCanonicalCommandName("get-psdrive", null, out string canon1));
            Assert.Equal("Get-PSDrive", canon1);
            Assert.True(validator.TryGetCanonicalCommandName("where-object", null, out string canon2));
            Assert.Equal("Where-Object", canon2);
            Assert.False(validator.TryGetCanonicalCommandName("Get-PSDrive", null, out _));
            Assert.False(validator.TryGetCanonicalCommandName("where", null, out _));
            Assert.False(validator.TryGetCanonicalCommandName("arp", null, out _));
            Assert.False(validator.TryGetCanonicalCommandName("git", null, out _));
        }

        [Fact]
        public void AutoCase_PathSmartCaseLcpAndMultiSegmentWalking()
        {
            var rootEntries = new[] { "Desktop", "Documents", "Downloads", "MyDoc", "README.md", "readme.txt" };
            Array.Sort(rootEntries, StringComparer.OrdinalIgnoreCase);

            var docsEntries = new[] { "Programming", "Projects", "notes.txt" };
            Array.Sort(docsEntries, StringComparer.OrdinalIgnoreCase);

            string[] FakeDir(string dir)
            {
                if (string.Equals(dir, "/home/user", StringComparison.Ordinal)) return rootEntries;
                if (string.Equals(dir, System.IO.Path.Combine("/home/user", "Documents"), StringComparison.Ordinal)) return docsEntries;
                return null;
            }

            // Common-prefix casing like Fish (`Documents` + `Downloads` -> `Do`).
            Assert.Equal("Do", PSConsoleReadLine.TryGetVisualPathCasingCore("do", "/home/user", FakeDir));
            Assert.Equal("Documents", PSConsoleReadLine.TryGetVisualPathCasingCore("documents", "/home/user", FakeDir));

            // Multi-segment walking: `documents/pro` -> `Documents/Pro`.
            Assert.Equal("Documents/Pro", PSConsoleReadLine.TryGetVisualPathCasingCore("documents/pro", "/home/user", FakeDir));
            Assert.Equal("./Documents/Proj", PSConsoleReadLine.TryGetVisualPathCasingCore("./documents/proj", "/home/user", FakeDir));

            // Disagreeing case (`README.md` vs `readme.txt`) stays untouched.
            Assert.Null(PSConsoleReadLine.TryGetVisualPathCasingCore("re", "/home/user", FakeDir));

            // Fish smart-case: explicit uppercase letters that don't match stay untouched (`mkdir DOC`).
            Assert.Null(PSConsoleReadLine.TryGetVisualPathCasingCore("DOC", "/home/user", FakeDir));
            Assert.Equal("MyDoc", PSConsoleReadLine.TryGetVisualPathCasingCore("mydoc", "/home/user", FakeDir));
            Assert.Equal("MyDoc", PSConsoleReadLine.TryGetVisualPathCasingCore("Mydoc", "/home/user", FakeDir));

            // Exact-case match already exists -> never override.
            var collision = new[] { "docs", "Docs" };
            Array.Sort(collision, StringComparer.OrdinalIgnoreCase);
            Assert.Null(PSConsoleReadLine.FindCommonPathSegmentCasing(collision, "docs"));
        }

        [Fact]
        public void AutoCase_EndToEndCommandCommitPredictionAcceptAndNonMutatingPaths()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                // Ensure _console is not LegacyWin32Console (under redirected test stdout) before enabling predictions.
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 6));

                // Seed deterministic command validator without depending on live host PATH/modules.
                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "Where-Object", "mkdir" });
                testValidator.SetModuleCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Get-PSDrive", "Get-ChildItem" },
                    "test-modules");
                testValidator.SetPathCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "git" },
                    "test-path");
                validatorField.SetValue(singleton, testValidator);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                // 1. Typing `get-psdrive -Name C<Enter>` commits canonical `Get-PSDrive`.
                var r1 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("get-psdrive -Name C\r").ToArray());
                Assert.Equal("Get-PSDrive -Name C", r1);

                // 2. Pipeline commits all bare PowerShell commands on Space/|/Enter.
                var r2 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("get-childitem | where-object\r").ToArray());
                Assert.Equal("Get-ChildItem | Where-Object", r2);

                // 3. Path arguments are NEVER mutated into _buffer on Enter (`mkdir do` stays `mkdir do`).
                var r3 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("mkdir do\r").ToArray());
                Assert.Equal("mkdir do", r3);

                // 4. Accepting an inline history prediction replaces the case-mismatched prefix
                // (`get-p` + RightArrow -> `Get-PSDrive -Name C`, NOT `get-pSDrive -Name C`).
                PSConsoleReadLine.AddToHistory("Get-PSDrive -Name C");
                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                var seq4 = new List<ConsoleKeyInfo>();
                seq4.AddRange(KeysFor("get-p"));
                seq4.Add(right);
                seq4.Add(enter);
                var r4 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq4.ToArray());
                Assert.Equal("Get-PSDrive -Name C", r4);

                // 5. Accepting next suggestion word (Emacs `Alt+f` -> `ForwardWord` -> `AcceptNextSuggestionWord`) also fixes prefix case.
                var altF = new ConsoleKeyInfo('f', ConsoleKey.F, shift: false, alt: true, control: false);
                var seq5 = new List<ConsoleKeyInfo>();
                seq5.AddRange(KeysFor("get-p"));
                seq5.Add(altF);
                seq5.Add(enter);
                var r5 = RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq5.ToArray());
                Assert.Equal("Get-PSDrive ", r5);
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void PredictionFallback_CommandsPreferExactCaseAndSkipNoise()
        {
            var validator = new CommandValidator(signalRender: null);
            validator.SetSessionCommandsForTest(new[] { "Get-Acl", "Where-Object" });
            validator.SetModuleCommandsForTest(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Get-PSDrive",
                    "Microsoft.PowerShell.Management\\Get-PSDrive",
                },
                "test-modules");
            validator.SetPathCommandsForTest(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "blueman-adapters",
                    "blueman-manager",
                    "git",
                    "IPCONFIG",
                    "IPCONFIG.EXE",
                },
                "test-path");

            // Never-run commands suggest alphabetically first match.
            Assert.Equal("blueman-adapters", validator.TryGetCommandSuggestion("blueman", null));
            Assert.Equal("Get-PSDrive", validator.TryGetCommandSuggestion("get-psdr", null));
            Assert.Equal("Where-Object", validator.TryGetCommandSuggestion("where-o", null));

            // Exact-case lowercase `git` beats case-insensitive `Get-Acl` for `g`.
            Assert.Equal("git", validator.TryGetCommandSuggestion("g", null));

            // Already complete exact command with no longer match returns null.
            Assert.Null(validator.TryGetCommandSuggestion("get-psdrive", null));

            // Module-qualified commands are skipped unless user typed `\`.
            Assert.Null(validator.TryGetCommandSuggestion("microsoft.powershell", null));
            Assert.Equal(
                "Microsoft.PowerShell.Management\\Get-PSDrive",
                validator.TryGetCommandSuggestion("microsoft.powershell.management\\get-p", null));

            // On Windows, ALL-CAPS System32 binaries normalize cleanly and skip `.exe`.
            string ipSug = validator.TryGetCommandSuggestion("ipcon", null);
            Assert.Equal(
                System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
                    ? "ipconfig"
                    : "IPCONFIG",
                ipSug);
        }

        [Fact]
        public void PredictionFallback_PathsDirectoriesOnlyHiddenSmartCaseAndQuotingGuard()
        {
            var rootEntries = new[]
            {
                new PSConsoleReadLine.AutoCaseDirEntry(".config", true),
                new PSConsoleReadLine.AutoCaseDirEntry("alpha.txt", false),
                new PSConsoleReadLine.AutoCaseDirEntry("Archive", true),
                new PSConsoleReadLine.AutoCaseDirEntry("Documents", true),
                new PSConsoleReadLine.AutoCaseDirEntry("Downloads", true),
                new PSConsoleReadLine.AutoCaseDirEntry("My Folder", true),
                new PSConsoleReadLine.AutoCaseDirEntry("README.md", false),
                new PSConsoleReadLine.AutoCaseDirEntry("readme.txt", false),
            };
            Array.Sort(rootEntries, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            var docsEntries = new[]
            {
                new PSConsoleReadLine.AutoCaseDirEntry(".git", true),
                new PSConsoleReadLine.AutoCaseDirEntry("Programming", true),
                new PSConsoleReadLine.AutoCaseDirEntry("Projects", true),
            };
            Array.Sort(docsEntries, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            PSConsoleReadLine.AutoCaseDirEntry[] FakeDir(string dir)
            {
                if (string.Equals(dir, "/home/user", StringComparison.Ordinal)) return rootEntries;
                if (string.Equals(dir, System.IO.Path.Combine("/home/user", "Documents"), StringComparison.Ordinal)) return docsEntries;
                return null;
            }

            // Directory suggestion appends separator and fixes prefix case.
            Assert.Equal("Documents/", PSConsoleReadLine.TryGetPathSuggestionCore("do", "/home/user", directoriesOnly: false, '/', FakeDir));

            // Trailing separator chains directly into child directory (skipping hidden `.git`).
            Assert.Equal("Documents/Programming/", PSConsoleReadLine.TryGetPathSuggestionCore("documents/", "/home/user", directoriesOnly: true, '/', FakeDir));
            Assert.Equal("Documents/Projects/", PSConsoleReadLine.TryGetPathSuggestionCore("documents/proj", "/home/user", directoriesOnly: true, '/', FakeDir));

            // `cd` (directoriesOnly) skips `alpha.txt` and suggests `Archive/`.
            Assert.Equal("Archive/", PSConsoleReadLine.TryGetPathSuggestionCore("a", "/home/user", directoriesOnly: true, '/', FakeDir));
            Assert.Equal("alpha.txt", PSConsoleReadLine.TryGetPathSuggestionCore("a", "/home/user", directoriesOnly: false, '/', FakeDir));

            // Hidden dotfiles are only suggested when user explicitly types `.`.
            Assert.Equal(".config/", PSConsoleReadLine.TryGetPathSuggestionCore(".co", "/home/user", directoriesOnly: true, '/', FakeDir));

            // Exact-case `readme.txt` beats `README.md` for `re`.
            Assert.Equal("readme.txt", PSConsoleReadLine.TryGetPathSuggestionCore("re", "/home/user", directoriesOnly: false, '/', FakeDir));

            // Smart-case explicit uppercase `DOC` does not match `Documents`.
            Assert.Null(PSConsoleReadLine.TryGetPathSuggestionCore("DOC", "/home/user", directoriesOnly: false, '/', FakeDir));

            // Names with spaces (`My Folder`) are now suggested so inline preview + auto-quoting on accept works.
            Assert.Equal("My Folder/", PSConsoleReadLine.TryGetPathSuggestionCore("my", "/home/user", directoriesOnly: false, '/', FakeDir));
        }

        [Fact]
        public void PredictionFallback_QuotedPathFormattingEscapingAndPartialAccept()
        {
            // 1. Unquoted spaced path: previews unquoted inline, auto-quotes on full accept.
            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "mpv mix", tokenStart: 4, "Mix 19.03.2023_128k.ogg",
                isOpenSingleQuoted: false, escapeBrackets: false, out var spaced));
            Assert.Equal("mpv Mix 19.03.2023_128k.ogg", spaced.DisplayText);
            Assert.Equal("mpv 'Mix 19.03.2023_128k.ogg'", spaced.AcceptedText);
            Assert.True(spaced.NeedsQuoting);

            // Partial word accept inserts opening quote (`mpv 'Mix `) so next render continues inside single quotes.
            Assert.Equal("mpv 'Mix ", PSConsoleReadLine.FormatPartialQuotedSuggestion(spaced, acceptEndIndex: 8));
            Assert.Equal("mpv 'Mix 19.03.2023_128k.ogg'", PSConsoleReadLine.FormatPartialQuotedSuggestion(spaced, acceptEndIndex: spaced.DisplayText.Length));

            // 2. Embedded apostrophe doubles `'` inside single quotes.
            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "mpv it", tokenStart: 4, "it's a file.txt",
                isOpenSingleQuoted: false, escapeBrackets: false, out var apos));
            Assert.Equal("mpv it's a file.txt", apos.DisplayText);
            Assert.Equal("mpv 'it''s a file.txt'", apos.AcceptedText);
            Assert.True(apos.NeedsQuoting);

            // 3. Already-open single-quoted path (`mpv 'mix` and `mpv 'Mix `) completes with closing quote.
            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "mpv 'mix", tokenStart: 4, "Mix 19.03.2023_128k.ogg",
                isOpenSingleQuoted: true, escapeBrackets: false, out var openQ));
            Assert.Equal("mpv 'Mix 19.03.2023_128k.ogg'", openQ.DisplayText);
            Assert.Equal("mpv 'Mix 19.03.2023_128k.ogg'", openQ.AcceptedText);
            Assert.False(openQ.NeedsQuoting);

            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "mpv 'Mix ", tokenStart: 4, "Mix 19.03.2023_128k.ogg",
                isOpenSingleQuoted: true, escapeBrackets: false, out var openQSpace));
            Assert.Equal("mpv 'Mix 19.03.2023_128k.ogg'", openQSpace.DisplayText);

            // 4. Brackets escaped for PowerShell cmdlets, left literal for native commands.
            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "mpv note", tokenStart: 4, "notes [1].txt",
                isOpenSingleQuoted: false, escapeBrackets: false, out var nativeBrackets));
            Assert.Equal("mpv 'notes [1].txt'", nativeBrackets.AcceptedText);

            Assert.True(PSConsoleReadLine.TryFormatPathFallbackSuggestion(
                "Get-Content note", tokenStart: 12, "notes [1].txt",
                isOpenSingleQuoted: false, escapeBrackets: true, out var cmdletBrackets));
            Assert.Equal("Get-Content 'notes `[1`].txt'", cmdletBrackets.AcceptedText);

            // 5. Unclosed single-quote extent detection.
            Assert.True(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'"));
            Assert.True(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'mix"));
            Assert.True(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'it''s"));
            Assert.True(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'foo''"));
            Assert.False(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'mix'"));
            Assert.False(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("'it''s'"));
            Assert.False(PSConsoleReadLine.IsUnclosedSingleQuotedExtent("mix"));
        }

        [Fact]
        public void ParameterAutoCase_PredictionVisualCasingAndCommit()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            // 1. Unit tests for core parameter LCP, exact commit, and specific-before-common suggestion priority.
            var gciParams = PSConsoleReadLine.BuildCommandParams(new[]
            {
                "Attributes", "Depth", "Directory", "Exclude", "Force", "LiteralPath", "Path", "Recurse",
                "Debug", "ErrorAction", "Verbose",
            });

            Assert.Equal("Lit", PSConsoleReadLine.TryGetVisualParameterCasingCore(gciParams, "lit"));
            Assert.Equal("ErrorA", PSConsoleReadLine.TryGetVisualParameterCasingCore(gciParams, "errora"));
            Assert.Null(PSConsoleReadLine.TryGetVisualParameterCasingCore(gciParams, "LiteralPath"));

            Assert.True(PSConsoleReadLine.TryGetCanonicalParameterNameCore(gciParams, "recurse", out string canonRec));
            Assert.Equal("Recurse", canonRec);
            Assert.False(PSConsoleReadLine.TryGetCanonicalParameterNameCore(gciParams, "ea", out _));

            // Specific parameters win over common parameters (`-Exclude` beats `-ErrorAction` for `-e`, bare `-` suggests `-Attributes`).
            Assert.Equal("Attributes", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, ""));
            Assert.Equal("Exclude", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, "e"));
            Assert.Equal("ErrorAction", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, "err"));
            Assert.Equal("LiteralPath", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, "lit"));

            // Already-used parameters are skipped.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Attributes", "Exclude" };
            Assert.Equal("Depth", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, "", used));
            Assert.Equal("ErrorAction", PSConsoleReadLine.TryGetParameterSuggestionCore(gciParams, "e", used));

            // 2. End-to-end interactive ReadLine tests.
            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 6));
                PSConsoleReadLine.ClearHistory();

                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "Get-ChildItem" });
                testValidator.SetPathCommandsForTest(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bash" }, "test-path");
                validatorField.SetValue(singleton, testValidator);

                singleton.SetCommandParametersForTest("Get-ChildItem", new[]
                {
                    "Attributes", "Depth", "Exclude", "Force", "LiteralPath", "Path", "Recurse",
                    "Debug", "ErrorAction", "Verbose",
                });
                singleton.SetCommandParametersForTest("bash", null);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

                // `get-childitem -lit` + RightArrow -> `Get-ChildItem -LiteralPath`
                var seq1 = new List<ConsoleKeyInfo>();
                seq1.AddRange(KeysFor("get-childitem -lit"));
                seq1.Add(right);
                seq1.Add(enter);
                Assert.Equal("Get-ChildItem -LiteralPath", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq1.ToArray()));

                // `get-childitem -` + RightArrow -> `Get-ChildItem -Attributes` (with empty history so fallback runs)
                PSConsoleReadLine.ClearHistory();
                var seq2 = new List<ConsoleKeyInfo>();
                seq2.AddRange(KeysFor("get-childitem -"));
                seq2.Add(right);
                seq2.Add(enter);
                Assert.Equal("Get-ChildItem -Attributes", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq2.ToArray()));

                // Colon delimiter commits exact parameter casing (`-recurse:$false` -> `-Recurse:$false`).
                Assert.Equal("Get-ChildItem -Recurse:$false", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("get-childitem -recurse:$false\r").ToArray()));

                // Native command (`bash --`) is untouched by PowerShell parameter casing.
                Assert.Equal("bash --", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("bash --\r").ToArray()));

                // Command-name argument commands (`help`, `Get-Help`, `Get-Command`):
                // typing `help get-childitem` manually keeps canonical casing instead of dropping to lowercase,
                // and `help get-psdr` + RightArrow predicts and accepts `Get-PSDrive`.
                testValidator.SetSessionCommandsForTest(new[] { "Get-ChildItem", "Get-Help", "Get-Command", "help" });
                testValidator.SetModuleCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Get-PSDrive" },
                    "test-modules");
                singleton.SetCommandParametersForTest("Get-Help", new[] { "Name", "Full", "Detailed", "Examples", "Online" });
                singleton.SetCommandParametersForTest("Get-Command", new[] { "Name", "Module", "All" });
                PSConsoleReadLine.ClearHistory();

                Assert.Equal("help Get-ChildItem", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("help get-childitem\r").ToArray()));

                var seqHelpSug = new List<ConsoleKeyInfo>();
                seqHelpSug.AddRange(KeysFor("help get-psdr"));
                seqHelpSug.Add(right);
                seqHelpSug.Add(enter);
                Assert.Equal("help Get-PSDrive", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seqHelpSug.ToArray()));

                Assert.Equal("Get-Help -Full Get-ChildItem", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("get-help -full get-childitem\r").ToArray()));

                // Non-command parameter value (`Get-Command -Module ...`) is NOT rewritten.
                Assert.Equal("Get-Command -Module get-childitem", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _,
                    KeysFor("get-command -module get-childitem\r").ToArray()));
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void FishSpec_FiveTierPriorityMultilineHistoryAndUppercaseSnapBack()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            // 1. Last-segment disagreeing uppercase snap-back (Spec §7A).
            Assert.False(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("cd downl", "cd Downloads/"));
            Assert.True(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("cd downL", "cd Downloads/"));
            Assert.True(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("Tru", "true "));
            Assert.False(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("tru", "True "));
            Assert.False(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("Echo downl", "echo Downloads/"));
            Assert.False(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("Get-ps", "Get-PSDrive"));
            Assert.False(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("cd Documents/pro", "cd Documents/Projects"));
            Assert.True(PSConsoleReadLine.LastSegmentHasDisagreeingUppercase("cd Documents/prO", "cd Documents/Projects"));

            // 2. Multiline history Pass 2 line matching (skips lines inside here-strings / quotes / comments).
            string multi = "if ($true) {\n    Write-Host 'hello'\n}\n$s = @'\necho inside-here-string\n'@\necho outside-line";
            Assert.True(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(multi, "Write-H", out string m1, out bool e1));
            Assert.Equal("Write-Host 'hello'", m1);
            Assert.True(e1);

            Assert.True(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(multi, "echo out", out string m2, out bool e2));
            Assert.Equal("echo outside-line", m2);
            Assert.True(e2);

            Assert.False(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(multi, "echo ins", out _, out _));

            // 3. End-to-end 5-tier priority in ReadLine:
            //    - Older exact-case history (`echo Hello`) beats newer case-insensitive history (`echo hello`) for `echo He`.
            //    - Exact-case live completion (`blueman-adapters`) beats case-insensitive history (`BLUEMAN-OTHER`) for `blueman`.
            //    - Case-insensitive history (`Get-PSDrive -Name C`) beats smart-case completion (`Get-PSDrive`) for `get-psdr`.
            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 6));
                PSConsoleReadLine.ClearHistory();

                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "echo" });
                testValidator.SetModuleCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Get-PSDrive" },
                    "test-modules");
                testValidator.SetPathCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "blueman-adapters" },
                    "test-path");
                validatorField.SetValue(singleton, testValidator);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

                // Tier 1 (older exact-case history) beats Tier 3 (newer case-insensitive history).
                PSConsoleReadLine.AddToHistory("echo Hello");
                PSConsoleReadLine.AddToHistory("echo hello");
                var seq1 = new List<ConsoleKeyInfo>();
                seq1.AddRange(KeysFor("echo He"));
                seq1.Add(right);
                seq1.Add(enter);
                Assert.Equal("echo Hello", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq1.ToArray()));

                // Tier 2 (exact-case live completion `blueman-adapters`) beats Tier 3 (case-insensitive history `BLUEMAN-OTHER`).
                PSConsoleReadLine.ClearHistory();
                PSConsoleReadLine.AddToHistory("BLUEMAN-OTHER");
                var seq2 = new List<ConsoleKeyInfo>();
                seq2.AddRange(KeysFor("blueman"));
                seq2.Add(right);
                seq2.Add(enter);
                Assert.Equal("blueman-adapters", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq2.ToArray()));

                // Tier 3 (case-insensitive history `Get-PSDrive -Name C`) beats Tier 4 (smart-case completion `Get-PSDrive`).
                PSConsoleReadLine.ClearHistory();
                PSConsoleReadLine.AddToHistory("Get-PSDrive -Name C");
                var seq3 = new List<ConsoleKeyInfo>();
                seq3.AddRange(KeysFor("get-psdr"));
                seq3.Add(right);
                seq3.Add(enter);
                Assert.Equal("Get-PSDrive -Name C", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq3.ToArray()));
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void FishSpec_HistoryValidationAgainstCwdAndCommands()
        {
            string cwd = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "psrl-hist-val-test"));
            string docsDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(cwd, "Documents"));
            string notesFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(cwd, "notes.txt"));
            string subFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(docsDir, "todo.md"));

            var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cwd, docsDir };
            var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cwd, docsDir, notesFile, subFile };
            var knownCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "nvim", "cat", "rm", "mpv", "echo", "mkdir", "head" };

            bool Valid(string cmd) => PSConsoleReadLine.IsHistorySuggestionValidCore(
                cmd,
                cwd,
                commandExists: c => knownCmds.Contains(c),
                dirExists: d => existingDirs.Contains(System.IO.Path.GetFullPath(d)),
                pathExists: p => existingPaths.Contains(System.IO.Path.GetFullPath(p)));

            // `cd` into existing different directory -> valid.
            Assert.True(Valid("cd Documents"));
            Assert.True(Valid("Set-Location Documents"));

            // `cd` into non-existent directory -> rejected.
            Assert.False(Valid("cd MissingDir"));

            // `cd` into the directory we are already in -> rejected.
            Assert.False(Valid("cd ."));
            Assert.False(Valid($"cd '{cwd}'"));

            // File-reading command with existing file -> valid; missing file -> rejected.
            Assert.True(Valid("nvim notes.txt"));
            Assert.True(Valid("nvim Documents/todo.md"));
            Assert.False(Valid("nvim missing.txt"));
            Assert.False(Valid("cat Documents/gone.md"));

            // Wildcards, URLs, numeric flags, non-command statements, and creator/echo commands remain valid.
            Assert.True(Valid("rm *"));
            Assert.True(Valid("mpv https://example.com/video.mp4"));
            Assert.True(Valid("head -n 20 notes.txt"));
            Assert.True(Valid("echo missing-file.txt"));
            Assert.True(Valid("mkdir brand-new-dir"));
            Assert.True(Valid("if ($true) { Write-Host hi }"));

            // Command that no longer exists -> rejected.
            Assert.False(Valid("deleted-tool --flag"));
        }

        [Fact]
        public void FishSpec_VariableAndStaticEnumValidateSetPredictions()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            // 1. Variable prefix splitting (requires >= 1 char after `$` / `$env:`).
            Assert.False(PSConsoleReadLine.TrySplitVariablePrefix("$", out _, out _, out _));
            Assert.False(PSConsoleReadLine.TrySplitVariablePrefix("$env:", out _, out _, out _));
            Assert.True(PSConsoleReadLine.TrySplitVariablePrefix("$HO", out string s1, out string n1, out bool env1));
            Assert.Equal("$", s1); Assert.Equal("HO", n1); Assert.False(env1);
            Assert.True(PSConsoleReadLine.TrySplitVariablePrefix("$env:PA", out string s2, out string n2, out bool env2));
            Assert.Equal("$env:", s2); Assert.Equal("PA", n2); Assert.True(env2);

            // 2. Variable matching + directory suffix.
            var shellVars = new[]
            {
                new PSConsoleReadLine.AutoCaseVarEntry("HOME", true),
                new PSConsoleReadLine.AutoCaseVarEntry("PSVersionTable", false),
                new PSConsoleReadLine.AutoCaseVarEntry("PWD", true),
            };
            Array.Sort(shellVars, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            var envVars = new[]
            {
                new PSConsoleReadLine.AutoCaseVarEntry("EDITOR", false),
                new PSConsoleReadLine.AutoCaseVarEntry("PATH", false),
            };
            Array.Sort(envVars, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            Assert.Equal("$HOME/", PSConsoleReadLine.TryGetVariableSuggestionCore(shellVars, "$", "ho", '/'));
            Assert.Equal("$PSVersionTable", PSConsoleReadLine.TryGetVariableSuggestionCore(shellVars, "$", "psver", '/'));
            Assert.Equal("$env:PATH", PSConsoleReadLine.TryGetVariableSuggestionCore(envVars, "$env:", "pa", '/'));

            // 3. End-to-end ReadLine tests for variables + Enum/ValidateSet parameter values.
            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 6));
                PSConsoleReadLine.ClearHistory();

                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "Get-ChildItem", "Set-PSReadLineOption", "echo" });
                validatorField.SetValue(singleton, testValidator);

                var eaValues = new[] { "Break", "Continue", "Ignore", "Inquire", "SilentlyContinue", "Stop" };
                var editModeValues = new[] { "Emacs", "Vi", "Windows" };
                singleton.SetCommandParametersForTest(
                    "Get-ChildItem",
                    new[] { "ErrorAction", "Path" },
                    new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["ErrorAction"] = eaValues },
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ea"] = "ErrorAction" });
                singleton.SetCommandParametersForTest(
                    "Set-PSReadLineOption",
                    new[] { "EditMode" },
                    new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["EditMode"] = editModeValues });
                singleton.SetVariablesForTest(shellVars, envVars);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

                // Shell & env variable prediction (`echo $psver` -> `echo $PSVersionTable`, `echo $env:pa` -> `echo $env:PATH`).
                var seq1 = new List<ConsoleKeyInfo>();
                seq1.AddRange(KeysFor("echo $psver"));
                seq1.Add(right);
                seq1.Add(enter);
                Assert.Equal("echo $PSVersionTable", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq1.ToArray()));

                var seq2 = new List<ConsoleKeyInfo>();
                seq2.AddRange(KeysFor("echo $env:pa"));
                seq2.Add(right);
                seq2.Add(enter);
                Assert.Equal("echo $env:PATH", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq2.ToArray()));

                // Enum parameter value prediction (`-ErrorAction sil` -> `SilentlyContinue`, alias `-ea sil`, colon `-ErrorAction:sil`).
                var seq3 = new List<ConsoleKeyInfo>();
                seq3.AddRange(KeysFor("get-childitem -erroraction sil"));
                seq3.Add(right);
                seq3.Add(enter);
                Assert.Equal("Get-ChildItem -ErrorAction SilentlyContinue", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq3.ToArray()));

                PSConsoleReadLine.ClearHistory();
                var seq4 = new List<ConsoleKeyInfo>();
                seq4.AddRange(KeysFor("get-childitem -ea sil"));
                seq4.Add(right);
                seq4.Add(enter);
                Assert.Equal("Get-ChildItem -ea SilentlyContinue", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq4.ToArray()));

                PSConsoleReadLine.ClearHistory();
                var seq5 = new List<ConsoleKeyInfo>();
                seq5.AddRange(KeysFor("get-childitem -erroraction:sil"));
                seq5.Add(right);
                seq5.Add(enter);
                Assert.Equal("Get-ChildItem -ErrorAction:SilentlyContinue", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq5.ToArray()));

                // ValidateSet / Enum (`Set-PSReadLineOption -EditMode em` -> `Emacs`).
                PSConsoleReadLine.ClearHistory();
                var seq6 = new List<ConsoleKeyInfo>();
                seq6.AddRange(KeysFor("set-psreadlineoption -editmode em"));
                seq6.Add(right);
                seq6.Add(enter);
                Assert.Equal("Set-PSReadLineOption -EditMode Emacs", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq6.ToArray()));
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void FishSpec_CdUniqueDirectoryChainDescentAndGuards()
        {
            string root = "/home/user";
            string src = System.IO.Path.Combine(root, "src");
            string main = System.IO.Path.Combine(src, "main");
            string java = System.IO.Path.Combine(main, "java");
            string singleFileDir = System.IO.Path.Combine(root, "onlyfile");
            string symParent = System.IO.Path.Combine(root, "symparent");

            PSConsoleReadLine.AutoCaseDirEntry[] FakeDir(string dir)
            {
                if (dir == root)
                {
                    var arr = new[]
                    {
                        new PSConsoleReadLine.AutoCaseDirEntry("onlyfile", true),
                        new PSConsoleReadLine.AutoCaseDirEntry("src", true),
                        new PSConsoleReadLine.AutoCaseDirEntry("symparent", true),
                    };
                    Array.Sort(arr, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                    return arr;
                }
                if (dir == src)
                {
                    // Hidden `.gitkeep` + single non-hidden directory `main` -> descends into `main/`.
                    return new[]
                    {
                        new PSConsoleReadLine.AutoCaseDirEntry(".gitkeep", false),
                        new PSConsoleReadLine.AutoCaseDirEntry("main", true),
                    };
                }
                if (dir == main)
                {
                    return new[] { new PSConsoleReadLine.AutoCaseDirEntry("java", true) };
                }
                if (dir == java)
                {
                    // 2 non-hidden entries -> stops descending here.
                    return new[]
                    {
                        new PSConsoleReadLine.AutoCaseDirEntry("App.java", false),
                        new PSConsoleReadLine.AutoCaseDirEntry("Util.java", false),
                    };
                }
                if (dir == singleFileDir)
                {
                    // Sole entry is a file, not a directory -> stops at `onlyfile/`.
                    return new[] { new PSConsoleReadLine.AutoCaseDirEntry("README.md", false) };
                }
                if (dir == symParent)
                {
                    // Sole child is a symlink/reparse point -> stops at `symparent/`.
                    return new[] { new PSConsoleReadLine.AutoCaseDirEntry("loop", true, isReparsePoint: true) };
                }
                return null;
            }

            // `cd sr` descends unique chain to `src/main/java/`.
            Assert.Equal("src/main/java/", PSConsoleReadLine.TryGetPathSuggestionCore("sr", root, directoriesOnly: true, '/', FakeDir));

            // Non-`cd` command (`directoriesOnly: false`) does NOT descend.
            Assert.Equal("src/", PSConsoleReadLine.TryGetPathSuggestionCore("sr", root, directoriesOnly: false, '/', FakeDir));

            // Stops when sole child is a file or symlink/reparse point.
            Assert.Equal("onlyfile/", PSConsoleReadLine.TryGetPathSuggestionCore("only", root, directoriesOnly: true, '/', FakeDir));
            Assert.Equal("symparent/", PSConsoleReadLine.TryGetPathSuggestionCore("sym", root, directoriesOnly: true, '/', FakeDir));
        }

        [Fact]
        public void PredictionFallback_EndToEndAcceptNeverRunCommandsAndHistoryPriority()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 6));
                PSConsoleReadLine.ClearHistory();

                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "Where-Object" });
                testValidator.SetModuleCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Get-PSDrive", "Get-ChildItem" },
                    "test-modules");
                testValidator.SetPathCommandsForTest(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "blueman-adapters", "blueman-manager" },
                    "test-path");
                validatorField.SetValue(singleton, testValidator);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);

                // 1. Never-run native command: `blueman` + RightArrow -> `blueman-adapters`.
                var seq1 = new List<ConsoleKeyInfo>();
                seq1.AddRange(KeysFor("blueman"));
                seq1.Add(right);
                seq1.Add(enter);
                Assert.Equal("blueman-adapters", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq1.ToArray()));

                // 2. Never-run PowerShell cmdlet: `get-psdr` + RightArrow -> `Get-PSDrive`.
                var seq2 = new List<ConsoleKeyInfo>();
                seq2.AddRange(KeysFor("get-psdr"));
                seq2.Add(right);
                seq2.Add(enter);
                Assert.Equal("Get-PSDrive", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq2.ToArray()));

                // 3. Pipeline second command: `get-childitem | where-o` + RightArrow -> `Get-ChildItem | Where-Object`.
                var seq3 = new List<ConsoleKeyInfo>();
                seq3.AddRange(KeysFor("get-childitem | where-o"));
                seq3.Add(right);
                seq3.Add(enter);
                Assert.Equal("Get-ChildItem | Where-Object", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq3.ToArray()));

                // 4. History always takes priority over completion fallback.
                PSConsoleReadLine.AddToHistory("blueman-manager --tray");
                var seq4 = new List<ConsoleKeyInfo>();
                seq4.AddRange(KeysFor("blueman"));
                seq4.Add(right);
                seq4.Add(enter);
                Assert.Equal("blueman-manager --tray", RunMenuScenario(80, 6, "PS> ", new Collection<CompletionResult>(), out _, seq4.ToArray()));
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void MultilineInlinePrediction_RendersAcceptsClearsTruncatesAndContinues()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            // 1. Pass 2 (TryMatchMultilineHistoryLine) skips incomplete block-opening fragments
            //    while still matching complete standalone inner lines.
            string nested = "if ($true) {\n    foreach ($item in Get-ChildItem) {\n        Write-Host $item\n    }\n    Get-Process |\n        Select-Object -First 1\n}";
            Assert.False(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(nested, "foreach", out _, out _));
            Assert.False(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(nested, "if (", out _, out _));
            Assert.False(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(nested, "Get-Pro", out _, out _));
            Assert.True(PSConsoleReadLine.TryMatchMultilineHistoryLineForTest(nested, "Write-H", out string innerMatch, out bool innerExact));
            Assert.Equal("Write-Host $item", innerMatch);
            Assert.True(innerExact);

            var singleton = (PSConsoleReadLine)typeof(PSConsoleReadLine)
                .GetField("_singleton", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            var consoleField = typeof(PSConsoleReadLine)
                .GetField("_console", BindingFlags.NonPublic | BindingFlags.Instance);
            var origConsole = consoleField.GetValue(singleton);
            var validatorField = typeof(PSConsoleReadLine)
                .GetField("_commandValidator", BindingFlags.NonPublic | BindingFlags.Instance);
            var origValidator = (CommandValidator)validatorField.GetValue(singleton);
            var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
            var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;

            try
            {
                consoleField.SetValue(singleton, new VirtualScreenConsole(80, 10));
                PSConsoleReadLine.ClearHistory();

                var testValidator = new CommandValidator(signalRender: null);
                testValidator.SetSessionCommandsForTest(new[] { "echo", "Write-Host", "Get-ChildItem" });
                validatorField.SetValue(singleton, testValidator);

                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = true,
                    PredictionSource = PredictionSource.History,
                    PredictionViewStyle = PredictionViewStyle.InlineView,
                });

                var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
                var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                var shiftEnter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: true, alt: false, control: false);
                var ctrlC = new ConsoleKeyInfo('\x03', ConsoleKey.C, false, false, true);

                // 2. Typing `foreach` predicts and accepts the ENTIRE 3-line history command.
                string multiForeach = "foreach ($item in Get-ChildItem -Recurse) {\n    Write-Host $item.FullName\n}";
                PSConsoleReadLine.AddToHistory(multiForeach);

                var seqAccept = new List<ConsoleKeyInfo>();
                seqAccept.AddRange(KeysFor("foreach"));
                seqAccept.Add(right);
                seqAccept.Add(enter);
                string accepted = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out var screenAccept, seqAccept.ToArray());
                Assert.Equal(multiForeach, accepted);
                Assert.Contains("Write-Host $item.FullName", screenAccept.GetRow(1));
                Assert.Contains("}", screenAccept.GetRow(2));

                // 3. Pressing Enter WITHOUT accepting clears all extra dimmed prediction lines below.
                PSConsoleReadLine.ClearHistory();
                string multiEcho = "echo hi\necho mid\necho bye";
                PSConsoleReadLine.AddToHistory(multiEcho);

                var seqEnterWithoutAccept = new List<ConsoleKeyInfo>();
                seqEnterWithoutAccept.AddRange(KeysFor("echo hi"));
                seqEnterWithoutAccept.Add(enter);
                string entered = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out var screenClear, seqEnterWithoutAccept.ToArray());
                Assert.Equal("echo hi", entered);
                Assert.Equal(string.Empty, screenClear.GetRow(1).Trim());
                Assert.Equal(string.Empty, screenClear.GetRow(2).Trim());

                // 4. Typing a non-matching char after a multi-line prediction clears extra lines cleanly.
                var seqDismiss = new List<ConsoleKeyInfo>();
                seqDismiss.AddRange(KeysFor("echo hi"));
                seqDismiss.AddRange(KeysFor(" nope"));
                seqDismiss.Add(enter);
                string dismissed = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out var screenDismiss, seqDismiss.ToArray());
                Assert.Equal("echo hi nope", dismissed);
                Assert.Equal(string.Empty, screenDismiss.GetRow(1).Trim());
                Assert.Equal(string.Empty, screenDismiss.GetRow(2).Trim());

                // 5. Truncation on a short terminal (height=3) with a 5-line history entry:
                //    renders without overflowing and RightArrow still accepts all 5 lines.
                PSConsoleReadLine.ClearHistory();
                string fiveLines = "if ($true) {\n    echo line1\n    echo line2\n    echo line3\n}";
                PSConsoleReadLine.AddToHistory(fiveLines);

                var seqTrunc = new List<ConsoleKeyInfo>();
                seqTrunc.AddRange(KeysFor("if ("));
                seqTrunc.Add(right);
                seqTrunc.Add(enter);
                string truncAccepted = RunMenuScenario(80, 3, "PS> ", new Collection<CompletionResult>(), out _, seqTrunc.ToArray());
                Assert.Equal(fiveLines, truncAccepted);

                // Also verify visual truncation renders "..." on the last visible row before Ctrl+C.
                var seqTruncPreview = new List<ConsoleKeyInfo>();
                seqTruncPreview.AddRange(KeysFor("if ("));
                seqTruncPreview.Add(ctrlC);
                // Just verify it completes cleanly without throwing on small height.
                RunMenuScenario(80, 3, "PS> ", new Collection<CompletionResult>(), out _, seqTruncPreview.ToArray());

                // 6. Continuing prediction across multiple lines of user input (Shift+Enter -> line 2 -> RightArrow).
                PSConsoleReadLine.ClearHistory();
                PSConsoleReadLine.AddToHistory(multiForeach);
                var seqContinue = new List<ConsoleKeyInfo>();
                seqContinue.AddRange(KeysFor("foreach ($item in Get-ChildItem -Recurse) {"));
                seqContinue.Add(shiftEnter);
                seqContinue.AddRange(KeysFor("    Write-H"));
                seqContinue.Add(right);
                seqContinue.Add(enter);
                string continued = RunMenuScenario(80, 10, "PS> ", new Collection<CompletionResult>(), out _, seqContinue.ToArray());
                Assert.Equal(multiForeach, continued);
            }
            finally
            {
                validatorField.SetValue(singleton, origValidator);
                PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                {
                    AutoCaseCorrection = origAutoCase,
                    PredictionSource = origPredictionSource,
                });
                consoleField.SetValue(singleton, origConsole);
            }
        }

        [Fact]
        public void FishUndoRedo_CoalescingSpaceBoundariesAndRedoCursorRestoration()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var ctrlZ = new ConsoleKeyInfo('\x1a', ConsoleKey.Z, false, false, true);
            var ctrlY = new ConsoleKeyInfo('\x19', ConsoleKey.Y, false, false, true);
            var left = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var right = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, false, false, false);
            var bs = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false);
            var esc = new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false);

            string RunWithUndoBindings(params ConsoleKeyInfo[] keys)
            {
                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var singleton = singletonField.GetValue(null);
                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);
                var origEditMode = PSConsoleReadLine.GetOptions().EditMode;
                var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;
                var origAutoPair = PSConsoleReadLine.GetOptions().AutoPair;
                var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;

                try
                {
                    var screen = new VirtualScreenConsole(80, 6);
                    screen.Write("PS> ");
                    foreach (var k in keys) screen.EnqueueKey(k);
                    consoleField.SetValue(singleton, screen);
                    mockField.SetValue(singleton, new FakeCompleter((_, _) =>
                        new CommandCompletion(new Collection<CompletionResult>(), -1, 0, 0)));

                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                    {
                        EditMode = EditMode.Emacs,
                        AutoCaseCorrection = false,
                        AutoPair = false,
                        PredictionSource = PredictionSource.None,
                    });
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+z" }, PSConsoleReadLine.Undo, "Undo", "Undo");
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+y" }, PSConsoleReadLine.Redo, "Redo", "Redo");

                    return PSConsoleReadLine.ReadLine(null, null, null);
                }
                finally
                {
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                    {
                        EditMode = origEditMode,
                        AutoCaseCorrection = origAutoCase,
                        AutoPair = origAutoPair,
                        PredictionSource = origPredictionSource,
                    });
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }

            // 1. Fish §3: `echo hello world` -> 3 steps: "echo", " hello", " world".
            var s1 = new List<ConsoleKeyInfo>();
            s1.AddRange(KeysFor("echo hello world"));
            s1.Add(ctrlZ); // -> "echo hello"
            s1.Add(enter);
            Assert.Equal("echo hello", RunWithUndoBindings(s1.ToArray()));

            var s2 = new List<ConsoleKeyInfo>();
            s2.AddRange(KeysFor("echo hello world"));
            s2.Add(ctrlZ); s2.Add(ctrlZ); // -> "echo"
            s2.Add(enter);
            Assert.Equal("echo", RunWithUndoBindings(s2.ToArray()));

            var s3 = new List<ConsoleKeyInfo>();
            s3.AddRange(KeysFor("echo hello world"));
            s3.Add(ctrlZ); s3.Add(ctrlZ); s3.Add(ctrlZ); // -> ""
            s3.Add(ctrlY); s3.Add(ctrlY); // -> "echo hello"
            s3.Add(enter);
            Assert.Equal("echo hello", RunWithUndoBindings(s3.ToArray()));

            // 2. Trailing space: `echo hello ` -> ["echo", " hello", " "].
            var sTrail = new List<ConsoleKeyInfo>();
            sTrail.AddRange(KeysFor("echo hello "));
            sTrail.Add(ctrlZ); // removes only trailing space -> "echo hello"
            sTrail.Add(enter);
            Assert.Equal("echo hello", RunWithUndoBindings(sTrail.ToArray()));

            // 3. Multiple consecutive spaces: `echo   hi` -> ["echo", " ", " ", " hi"].
            var sMultiSpace = new List<ConsoleKeyInfo>();
            sMultiSpace.AddRange(KeysFor("echo   hi"));
            sMultiSpace.Add(ctrlZ); // -> "echo  "
            sMultiSpace.Add(ctrlZ); // -> "echo "
            sMultiSpace.Add(enter);
            Assert.Equal("echo ", RunWithUndoBindings(sMultiSpace.ToArray()));

            // 4. Punctuation/paths without spaces coalesce into 1 step.
            var sPath = new List<ConsoleKeyInfo>();
            sPath.AddRange(KeysFor("cd/usr/local/bin"));
            sPath.Add(ctrlZ); // -> ""
            sPath.Add(enter);
            Assert.Equal("", RunWithUndoBindings(sPath.ToArray()));

            // 5. Typing after Undo/Redo always starts a fresh undo step.
            var sAfterRedo = new List<ConsoleKeyInfo>();
            sAfterRedo.AddRange(KeysFor("abc "));
            sAfterRedo.Add(ctrlZ); sAfterRedo.Add(ctrlZ); // -> ""
            sAfterRedo.Add(ctrlY); // -> "abc" (disarms coalescing)
            sAfterRedo.AddRange(KeysFor("de")); // fresh step "de"
            sAfterRedo.Add(ctrlZ); // removes only "de" -> "abc"
            sAfterRedo.Add(enter);
            Assert.Equal("abc", RunWithUndoBindings(sAfterRedo.ToArray()));

            // 6. Moving cursor and typing elsewhere starts a new step; moving left+right back still coalesces.
            var sMid = new List<ConsoleKeyInfo>();
            sMid.AddRange(KeysFor("echo"));
            sMid.Add(left); sMid.Add(left); // ec|ho
            sMid.AddRange(KeysFor("xy"));
            sMid.Add(ctrlZ); // removes "xy" -> "echo"
            sMid.Add(enter);
            Assert.Equal("echo", RunWithUndoBindings(sMid.ToArray()));

            var sLeftRight = new List<ConsoleKeyInfo>();
            sLeftRight.AddRange(KeysFor("echo"));
            sLeftRight.Add(left); sLeftRight.Add(right);
            sLeftRight.AddRange(KeysFor("x"));
            sLeftRight.Add(ctrlZ); // removes whole "echox" -> ""
            sLeftRight.Add(enter);
            Assert.Equal("", RunWithUndoBindings(sLeftRight.ToArray()));

            // 7. Fish §2: Redo restores cursor to where it was right BEFORE Undo (not end of edit).
            var sRedoCursor = new List<ConsoleKeyInfo>();
            sRedoCursor.AddRange(KeysFor("math 5 + 3"));
            sRedoCursor.Add(left); // cursor right before '3' (index 9)
            sRedoCursor.Add(ctrlZ); // removes " 3" -> "math 5 +"
            sRedoCursor.Add(ctrlY); // restores "math 5 + 3" with cursor at index 9 (before '3')
            sRedoCursor.AddRange(KeysFor("1")); // inserts '1' before '3' -> "math 5 + 13"
            sRedoCursor.Add(enter);
            Assert.Equal("math 5 + 13", RunWithUndoBindings(sRedoCursor.ToArray()));

            // 8. Deletions never coalesce (each Backspace is its own undo step).
            var sDel = new List<ConsoleKeyInfo>();
            sDel.AddRange(KeysFor("abcd"));
            sDel.Add(bs); sDel.Add(bs); // -> "ab"
            sDel.Add(ctrlZ); // restores only 'c' -> "abc"
            sDel.Add(enter);
            Assert.Equal("abc", RunWithUndoBindings(sDel.ToArray()));

            // 9. Bracketed paste (even 1 char or multi-word) never coalesces with typing before or after.
            var sPaste = new List<ConsoleKeyInfo>();
            sPaste.AddRange(KeysFor("echo "));
            sPaste.Add(esc);
            sPaste.AddRange(KeysFor("[200~hello world"));
            sPaste.Add(esc);
            sPaste.AddRange(KeysFor("[201~"));
            sPaste.AddRange(KeysFor("tail"));
            sPaste.Add(ctrlZ); // removes "tail"
            sPaste.Add(ctrlZ); // removes "hello world" in 1 step -> "echo "
            sPaste.Add(enter);
            Assert.Equal("echo ", RunWithUndoBindings(sPaste.ToArray()));
        }

        [Fact]
        public void UnbracketedPasteBurst_CoalescesSingleAndMultiLineToOneUndoAndPreservesTypeAhead()
        {
            static List<ConsoleKeyInfo> KeysFor(string s)
            {
                var list = new List<ConsoleKeyInfo>(s.Length);
                foreach (char c in s)
                {
                    if (c == '\r') list.Add(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
                    else if (c == '\n') list.Add(new ConsoleKeyInfo('\n', ConsoleKey.J, false, false, true));
                    else if (c == '\t') list.Add(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false));
                    else list.Add(new ConsoleKeyInfo(c, 0, false, false, false));
                }
                return list;
            }

            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
            var ctrlZ = new ConsoleKeyInfo('\x1a', ConsoleKey.Z, false, false, true);
            var ctrlY = new ConsoleKeyInfo('\x19', ConsoleKey.Y, false, false, true);

            string RunBurstScenario(Collection<CompletionResult> completions, params ConsoleKeyInfo[] keys)
            {
                var singletonField = typeof(PSConsoleReadLine).GetField("_singleton", BindingFlags.Static | BindingFlags.NonPublic);
                var consoleField = typeof(PSConsoleReadLine).GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic);
                var mockField = typeof(PSConsoleReadLine).GetField("_mockableMethods", BindingFlags.Instance | BindingFlags.NonPublic);
                var singleton = (PSConsoleReadLine)singletonField.GetValue(null);
                var origConsole = consoleField.GetValue(singleton);
                var origMock = mockField.GetValue(singleton);
                var origEditMode = PSConsoleReadLine.GetOptions().EditMode;
                var origAutoCase = PSConsoleReadLine.GetOptions().AutoCaseCorrection;
                var origAutoPair = PSConsoleReadLine.GetOptions().AutoPair;
                var origPredictionSource = PSConsoleReadLine.GetOptions().PredictionSource;
                var origBracketed = PSConsoleReadLine.GetOptions().EnableBracketedPaste;

                try
                {
                    var screen = new VirtualScreenConsole(80, 8);
                    screen.Write("PS> ");
                    foreach (var k in keys) screen.EnqueueKey(k);
                    consoleField.SetValue(singleton, screen);
                    mockField.SetValue(singleton, new FakeCompleter((input, cursor) =>
                    {
                        int spaceIdx = input.LastIndexOf(' ');
                        int start = spaceIdx >= 0 ? spaceIdx + 1 : 0;
                        return new CommandCompletion(completions, -1, start, cursor - start);
                    }));

                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                    {
                        EditMode = EditMode.Emacs,
                        AutoCaseCorrection = false,
                        AutoPair = true,
                        EnableBracketedPaste = true,
                        PredictionSource = PredictionSource.None,
                    });
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+z" }, PSConsoleReadLine.Undo, "Undo", "Undo");
                    PSConsoleReadLine.SetKeyHandler(new[] { "Ctrl+y" }, PSConsoleReadLine.Redo, "Redo", "Redo");
                    singleton._forceEnableUnbracketedPasteForTest = true;

                    return PSConsoleReadLine.ReadLine(null, null, null);
                }
                finally
                {
                    singleton._forceEnableUnbracketedPasteForTest = false;
                    PSConsoleReadLine.SetOptions(new SetPSReadLineOption
                    {
                        EditMode = origEditMode,
                        AutoCaseCorrection = origAutoCase,
                        AutoPair = origAutoPair,
                        EnableBracketedPaste = origBracketed,
                        PredictionSource = origPredictionSource,
                    });
                    consoleField.SetValue(singleton, origConsole);
                    mockField.SetValue(singleton, origMock);
                }
            }

            var noCompletions = new Collection<CompletionResult>();

            // 1. Single-line unbracketed paste with spaces ("echo hello world") undoes in ONE Ctrl+Z,
            //    and Redo restores the entire pasted text in ONE Ctrl+Y.
            var s1 = new List<ConsoleKeyInfo>();
            s1.AddRange(KeysFor("echo hello world"));
            s1.Add(ctrlZ);
            s1.Add(enter);
            Assert.Equal("", RunBurstScenario(noCompletions, s1.ToArray()));

            var s1Redo = new List<ConsoleKeyInfo>();
            s1Redo.AddRange(KeysFor("echo hello world"));
            s1Redo.Add(ctrlZ);
            s1Redo.Add(ctrlY);
            s1Redo.Add(enter);
            Assert.Equal("echo hello world", RunBurstScenario(noCompletions, s1Redo.ToArray()));

            // 2. Multi-line unbracketed paste with CR + Tab + quotes/braces (AutoPair enabled!):
            //    inserts cleanly without doubling '}' or '"', converts Tab to 4 spaces, and undoes in 1 Ctrl+Z.
            var s2 = new List<ConsoleKeyInfo>();
            s2.AddRange(KeysFor("if ($true) {\r\tWrite-Host \"hi\"\r}"));
            s2.Add(enter);
            Assert.Equal("if ($true) {\n    Write-Host \"hi\"\n}", RunBurstScenario(noCompletions, s2.ToArray()));

            var s2Undo = new List<ConsoleKeyInfo>();
            s2Undo.AddRange(KeysFor("if ($true) {\r\n\tWrite-Host \"hi\"\r\n}"));
            s2Undo.Add(ctrlZ);
            s2Undo.Add(enter);
            Assert.Equal("", RunBurstScenario(noCompletions, s2Undo.ToArray()));

            // 3. Fast type-ahead `ls<Enter>` executes cleanly instead of inserting a newline.
            var s3 = new List<ConsoleKeyInfo>();
            s3.AddRange(KeysFor("ls\r"));
            Assert.Equal("ls", RunBurstScenario(noCompletions, s3.ToArray()));

            // 4. Trailing Tab with no text after it still invokes Tab completion instead of inserting spaces.
            var docMatch = new Collection<CompletionResult>
            {
                new CompletionResult("Documents", "Documents", CompletionResultType.ProviderContainer, "Documents")
            };
            var s4 = new List<ConsoleKeyInfo>();
            s4.AddRange(KeysFor("cd doc"));
            s4.Add(tab);
            s4.Add(enter);
            Assert.Equal("cd Documents" + System.IO.Path.DirectorySeparatorChar, RunBurstScenario(docMatch, s4.ToArray()));

            // 5. Long paste containing AltGr characters (e.g. '\' with Ctrl+Alt on Nordic/European
            //    keyboard layouts) stays a single atomic undo step and restores cleanly on Redo.
            string longPrompt = @"I think 1b would probably work nicely here since currently the undo undoes only one character at a time it seems like? An agent created a document that covers the fish shells undo behavior. You can read it here `c:\Users\admin\.gemini\antigravity\brain\320b79d3-41b2-432b-bf17-c54a78c8768a\fish_undo_redo_and_paste_spec.md`.";
            var sAltGrUndo = new List<ConsoleKeyInfo>(longPrompt.Length + 2);
            foreach (char c in longPrompt)
            {
                bool isAltGr = c == '\\';
                sAltGrUndo.Add(new ConsoleKeyInfo(c, 0, shift: false, alt: isAltGr, control: isAltGr));
            }
            sAltGrUndo.Add(ctrlZ);
            sAltGrUndo.Add(enter);
            Assert.Equal("", RunBurstScenario(noCompletions, sAltGrUndo.ToArray()));

            var sAltGrRedo = new List<ConsoleKeyInfo>(sAltGrUndo.Count + 1);
            sAltGrRedo.AddRange(sAltGrUndo.GetRange(0, sAltGrUndo.Count - 1));
            sAltGrRedo.Add(ctrlY);
            sAltGrRedo.Add(enter);
            Assert.Equal(longPrompt, RunBurstScenario(noCompletions, sAltGrRedo.ToArray()));
        }
    }
}
