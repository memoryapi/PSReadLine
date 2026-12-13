/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Microsoft.PowerShell.Internal;
using Microsoft.PowerShell.PSReadLine;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        // Tab completion state
        private int _tabCommandCount;
        private CommandCompletion _tabCompletions;
        private Runspace _runspace;
        private string _directorySeparator;

        private static readonly Dictionary<CompletionResultType, PSKeyInfo []> KeysEndingCompletion =
            new Dictionary<CompletionResultType, PSKeyInfo []>
        {
            { CompletionResultType.Variable,          new[] { Keys.Period } },
            { CompletionResultType.Namespace,         new[] { Keys.Period } },
            { CompletionResultType.Property,          new[] { Keys.Period } },
            { CompletionResultType.ProviderContainer, new[] { Keys.Backslash, Keys.Slash } },
            { CompletionResultType.Method,            new[] { Keys.LParen, Keys.RParen } },
            { CompletionResultType.Type,              new[] { Keys.RBracket } },
            { CompletionResultType.ParameterName,     new[] { Keys.Colon } },
            { CompletionResultType.ParameterValue,    new[] { Keys.Comma } },
        };

        private static readonly char[] EolChars = {'\r', '\n'};

        // String helper for directory paths
        private static readonly string DefaultDirectorySeparator = System.IO.Path.DirectorySeparatorChar.ToString();

        // Stub helper method so completion can be mocked
        [ExcludeFromCodeCoverage]
        CommandCompletion IPSConsoleReadLineMockableMethods.CompleteInput(string input, int cursorIndex, Hashtable options, System.Management.Automation.PowerShell powershell)
        {
            return CallPossibleExternalApplication(
                () => CommandCompletion.CompleteInput(input, cursorIndex, options, powershell));
        }

        /// <summary>
        /// Attempt to complete the text surrounding the cursor with the next
        /// available completion.
        /// </summary>
        public static void TabCompleteNext(ConsoleKeyInfo? key = null, object arg = null)
        {
            _singleton.Complete(forward: true);
        }

        /// <summary>
        /// Attempt to complete the text surrounding the cursor with the previous
        /// available completion.
        /// </summary>
        public static void TabCompletePrevious(ConsoleKeyInfo? key = null, object arg = null)
        {
            _singleton.Complete(forward: false);
        }

        private static bool IsSingleQuote(char c) => c == '\'' || c == (char)8216 || c == (char)8217 || c == (char)8218 || c == (char)8219;
        private static bool IsDoubleQuote(char c) => c == '"' || c == (char)8220 || c == (char)8221 || c == (char)8222;

        // variable can be "quoted" like ${env:CommonProgramFiles(x86)}
        private static bool IsQuotedVariable(string s) => s.Length > 2 && s[1] == '{' && s[s.Length - 1] == '}';

        private static bool IsQuoted(string s)
        {
            if (s.Length >= 2)
            {
                //consider possible '& ' prefix
                var first = (s.Length > 4 && s.StartsWith("& ")) ? s[2] : s[0];
                var last = s[s.Length - 1];

                return (IsSingleQuote(first) && IsSingleQuote(last)) ||
                       (IsDoubleQuote(first) && IsDoubleQuote(last));
            }
            return false;
        }

        private static string GetUnquotedText(string s, bool consistentQuoting)
        {
            if (!consistentQuoting && IsQuoted(s))
            {
                //consider possible '& ' prefix
                int startindex = s.StartsWith("& ") ? 3 : 1;
                s = s.Substring(startindex, s.Length - startindex - 1);
            }
            return s;
        }

        private static string GetUnquotedText(CompletionResult match, bool consistentQuoting)
        {
            var s = match.CompletionText;
            if (match.ResultType == CompletionResultType.Variable)
            {
                if (IsQuotedVariable(s))
                {
                    return s[0] + s.Substring(2, s.Length - 3);
                }
                return s;
            }
            return GetUnquotedText(s, consistentQuoting);
        }

        /// <summary>
        /// Attempt to perform completion on the text surrounding the cursor.
        /// If there are multiple possible completions, the longest unambiguous
        /// prefix is used for completion.  If trying to complete the longest
        /// unambiguous completion, a list of possible completions is displayed.
        /// </summary>
        public static void Complete(ConsoleKeyInfo? key = null, object arg = null)
        {
            _singleton.CompleteImpl(false);
        }

        /// <summary>
        /// Attempt to perform completion on the text surrounding the cursor.
        /// If there are multiple possible completions, the longest unambiguous
        /// prefix is used for completion.  If trying to complete the longest
        /// unambiguous completion, a list of possible completions is displayed.
        /// </summary>
        public static void MenuComplete(ConsoleKeyInfo? key = null, object arg = null)
        {
            _singleton.CompleteImpl(true);
        }

        private bool IsConsistentQuoting(Collection<CompletionResult> matches)
        {
            int quotedCompletions = matches.Count(match => IsQuoted(match.CompletionText));
            return
                quotedCompletions == 0 ||
                (quotedCompletions == matches.Count &&
                 quotedCompletions == matches.Count(
                    m => m.CompletionText[0] == matches[0].CompletionText[0]));
        }

        private string GetUnambiguousPrefix(Collection<CompletionResult> matches, out bool ambiguous)
        {
            // Find the longest unambiguous prefix.  This might be the empty
            // string, in which case we don't want to remove any of the users input,
            // instead we'll immediately show possible completions.
            // For the purposes of unambiguous prefix, we'll ignore quotes if
            // some completions aren't quoted.
            ambiguous = false;
            var firstResult = matches[0];
            bool consistentQuoting = IsConsistentQuoting(matches);

            var replacementText = GetUnquotedText(firstResult, consistentQuoting);
            foreach (var match in matches.Skip(1))
            {
                var matchText = GetUnquotedText(match, consistentQuoting);
                for (int i = 0; i < replacementText.Length; i++)
                {
                    if (i == matchText.Length
                        || char.ToLowerInvariant(replacementText[i]) != char.ToLowerInvariant(matchText[i]))
                    {
                        ambiguous = true;
                        replacementText = replacementText.Substring(0, i);
                        break;
                    }
                }
                if (replacementText.Length == 0)
                {
                    break;
                }
            }
            if (replacementText.Length == 0)
            {
                replacementText = firstResult.ListItemText;
                foreach (var match in matches.Skip(1))
                {
                    var matchText = match.ListItemText;
                    for (int i = 0; i < replacementText.Length; i++)
                    {
                        if (i == matchText.Length
                            || char.ToLowerInvariant(replacementText[i]) != char.ToLowerInvariant(matchText[i]))
                        {
                            ambiguous = true;
                            replacementText = replacementText.Substring(0, i);
                            break;
                        }
                    }
                    if (replacementText.Length == 0)
                    {
                        break;
                    }
                }
            }
            return replacementText;
        }

        private void CompleteImpl(bool menuSelect)
        {
            if (InViInsertMode())   // must close out the current edit group before engaging menu completion
            {
                ViCommandMode();
                ViInsertWithAppendImpl();
            }

            // Do not show suggestion text during tab completion.
            using var _ = _prediction.DisableScoped();

            var completions = GetCompletions();
            if (completions == null || completions.CompletionMatches.Count == 0)
                return;

            if (_tabCommandCount > 0)
            {
                if (completions.CompletionMatches.Count == 1)
                {
                    Ding();
                }
                else
                {
                    PossibleCompletionsImpl(completions, menuSelect);
                }
                return;
            }

            if (completions.CompletionMatches.Count == 1)
            {
                // We want to add a backslash for directory completion if possible.  This
                // is mostly only needed if we have a single completion - if there are multiple
                // completions, then we'll be showing the possible completions where it's very
                // unlikely that we would add a trailing backslash.

                DoReplacementForCompletion(completions.CompletionMatches[0], completions);
                return;
            }

            if (menuSelect)
            {
                PossibleCompletionsImpl(completions, true);
                return;
            }

            var replacementText = GetUnambiguousPrefix(completions.CompletionMatches, out var ambiguous);

            if (replacementText.Length > 0)
            {
                Replace(completions.ReplacementIndex, completions.ReplacementLength, replacementText);
                completions.ReplacementLength = replacementText.Length;

                if (ambiguous)
                {
                    Ding();
                }
            }
            else
            {
                // No common prefix, don't wait for a second tab, just show the possible completions
                // right away.
                PossibleCompletionsImpl(completions, false);
            }

            _tabCommandCount += 1;
        }

        private CommandCompletion GetCompletions()
        {
            if (_tabCommandCount == 0)
            {
                try
                {
                    _tabCompletions = null;

                    // Could use the overload that takes an AST as it's faster (we've already parsed the
                    // input for coloring) but that overload is a little more complicated in passing in the
                    // cursor position.
                    System.Management.Automation.PowerShell ps;
                    if (!_mockableMethods.RunspaceIsRemote(_runspace))
                    {
                        _directorySeparator ??= DefaultDirectorySeparator;
                        ps = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace);
                    }
                    else
                    {
                        if (_directorySeparator is null)
                        {
                            // Use the default separator by default.
                            _directorySeparator = DefaultDirectorySeparator;
                            PSPrimitiveDictionary dict = _runspace.GetApplicationPrivateData();

                            if (dict["PSVersionTable"] is PSPrimitiveDictionary versionTable)
                            {
                                // If the 'Platform' key is available and its value is not 'Win*', then the server side is macOS or Linux.
                                // In that case, we use the forward slash '/' as the directory separator.
                                // Otherwise, the server side is Windows and we use the backward slash '\' instead.
                                _directorySeparator = versionTable["Platform"] is string platform && !platform.StartsWith("Win", StringComparison.Ordinal) ? "/" : @"\";
                            }
                        }

                        ps = System.Management.Automation.PowerShell.Create();
                        ps.Runspace = _runspace;
                    }

                    _tabCompletions = _mockableMethods.CompleteInput(_buffer.ToString(), _current, null, ps);
                    if (_tabCompletions.CompletionMatches.Count == 0)
                    {
                        return null;
                    }

                    // Validate the replacement index/length - if we can't do
                    // the replacement, we'll ignore the completions.
                    var start = _tabCompletions.ReplacementIndex;
                    var length = _tabCompletions.ReplacementLength;

                    if (start < 0 || start > _singleton._buffer.Length)
                    {
                        return null;
                    }

                    if (length < 0 || length > (_singleton._buffer.Length - start))
                    {
                        return null;
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    // GetCompletions could scroll the screen, e.g. via Write-Progress. For example,
                    // cd <TAB> under the CloudShell Azure drive will show the progress bar while fetching data.
                    // We need to update the _initialY in case the current cursor postion has changed.
                    if (_singleton._initialY > _console.CursorTop)
                    {
                        _singleton._initialY = _console.CursorTop;
                    }
                }
            }

            return _tabCompletions;
        }

        private void Complete(bool forward)
        {
            var completions = GetCompletions();
            if (completions == null)
                return;

            completions.CurrentMatchIndex += forward ? 1 : -1;
            if (completions.CurrentMatchIndex < 0)
            {
                completions.CurrentMatchIndex = completions.CompletionMatches.Count - 1;
            }
            else if (completions.CurrentMatchIndex == completions.CompletionMatches.Count)
            {
                completions.CurrentMatchIndex = 0;
            }

            var completionResult = completions.CompletionMatches[completions.CurrentMatchIndex];
            DoReplacementForCompletion(completionResult, completions);

            // When we increment _tabCommandCount, we won't try getting new completions on the next
            // tab, instead we'll cycle through the possible completions.
            // If there was just one completion, there is nothing to cycle through, so skip the
            // increment to let the next tab fetch new completions. Commonly there won't be,
            // but in the case of directory completion, it is possible because we add the trailing
            // directory separator.
            if (completions.CompletionMatches.Count > 1)
            {
                _tabCommandCount += 1;
            }
        }

        private void DoReplacementForCompletion(CompletionResult completionResult, CommandCompletion completions)
        {
            var replacementText = completionResult.CompletionText;
            int cursorAdjustment = 0;
            if (completionResult.ResultType == CompletionResultType.ProviderContainer)
            {
                replacementText = GetReplacementTextForDirectory(replacementText, ref cursorAdjustment);
            }
            Replace(completions.ReplacementIndex, completions.ReplacementLength, replacementText);
            if (cursorAdjustment != 0)
            {
                MoveCursor(_current + cursorAdjustment);
            }
            completions.ReplacementLength = replacementText.Length;
        }

        private string GetReplacementTextForDirectory(string replacementText, ref int cursorAdjustment)
        {
            if (!replacementText.EndsWith(_directorySeparator , StringComparison.Ordinal))
            {
                if (replacementText.EndsWith(string.Format("{0}\'", _directorySeparator), StringComparison.Ordinal) ||
                    replacementText.EndsWith(string.Format("{0}\"", _directorySeparator), StringComparison.Ordinal))
                {
                    cursorAdjustment = -1;
                }
                else if (replacementText.EndsWith("'", StringComparison.Ordinal) ||
                         replacementText.EndsWith("\"", StringComparison.Ordinal))
                {
                    var len = replacementText.Length;
                    replacementText = replacementText.Substring(0, len - 1) + _directorySeparator + replacementText[len - 1];
                    cursorAdjustment = -1;
                }
                else
                {
                    replacementText += _directorySeparator;
                }
            }
            return replacementText;
        }

        /// <summary>
        /// Display the list of possible completions.
        /// </summary>
        public static void PossibleCompletions(ConsoleKeyInfo? key = null, object arg = null)
        {
            var completions = _singleton.GetCompletions();
            _singleton.PossibleCompletionsImpl(completions, menuSelect: false);
        }

        private static string HandleNewlinesForPossibleCompletions(string s)
        {
            s = s.Trim();
            var newlineIndex = s.IndexOfAny(EolChars);
            if (newlineIndex >= 0)
            {
                s = s.Substring(0, newlineIndex) + "...";
            }
            return s;
        }

        /// <summary>
        /// Clears up to <paramref name="lineCount"/> lines starting at <paramref name="startRow"/>
        /// without ever writing newlines or scrolling the console buffer.
        /// </summary>
        private void ClearScreenLines(int startRow, int lineCount)
        {
            if (lineCount <= 0)
            {
                return;
            }

            int bufferHeight = _console.BufferHeight;
            int bufferWidth = _console.BufferWidth;
            if (bufferHeight <= 0 || bufferWidth <= 0)
            {
                return;
            }

            if (startRow < 0)
            {
                lineCount += startRow;
                startRow = 0;
            }

            if (lineCount <= 0 || startRow >= bufferHeight)
            {
                return;
            }

            int clampedCount = Math.Min(lineCount, bufferHeight - startRow);
            int savedLeft = Math.Max(0, Math.Min(_console.CursorLeft, bufferWidth - 1));
            int savedTop = Math.Max(0, Math.Min(_console.CursorTop, bufferHeight - 1));

            for (int i = 0; i < clampedCount; i++)
            {
                _console.SetCursorPosition(0, startRow + i);
                _console.BlankRestOfLine();
            }

            _console.SetCursorPosition(savedLeft, savedTop);
        }

        internal static int GetUsableMenuRowWidth(int bufferWidth)
        {
            // Keep at least 1 cell margin before the right edge so writing a menu row
            // never triggers terminal auto-wrap before the explicit newline.
            return Math.Max(1, bufferWidth - 1);
        }

        internal static void ComputeMenuPaging(int totalRows, int availableHeight, out int visibleRows, out bool allowMoreIndicator)
        {
            if (totalRows <= 0 || availableHeight <= 0)
            {
                visibleRows = 0;
                allowMoreIndicator = false;
                return;
            }

            if (totalRows <= availableHeight)
            {
                visibleRows = totalRows;
                allowMoreIndicator = false;
                return;
            }

            // Paging needed: reserve 1 line for the "…and N more rows" indicator only when
            // at least 2 lines are available; on a 1-line budget show 1 item with no footer.
            if (availableHeight >= 2)
            {
                visibleRows = availableHeight - 1;
                allowMoreIndicator = true;
            }
            else
            {
                visibleRows = 1;
                allowMoreIndicator = false;
            }
        }

        private class Menu : DisplayBlockBase
        {
            internal int ColumnWidth;
            internal int BufferLines;
            internal int Rows;
            internal int Columns;
            internal int ToolTipLines;

            // Fish-style paging & layout fields
            internal int VisibleRows;           // max rows that fit on screen (0 = no space to draw menu)
            internal bool AllowMoreIndicator;   // true if 1 extra line is reserved for the "…and N more rows" footer
            internal int ScrollTop;             // first visible logical row
            internal bool UseDescriptionLayout; // single-column with inline descriptions
            internal int ItemColumnWidth;       // width of the item portion in description mode
            internal int DescColumnWidth;       // width of the description portion
            internal int LayoutBufferWidth;     // BufferWidth used for current column/row calculations
            internal int MaxItemWidth;          // cached max ListItemText cell width
            internal bool CanUseDescriptions;   // true if tooltips are meaningful and items are not all paths
            internal string FilterQuery;        // active interactive filter text typed while menu is open
            internal bool AllowFilterFooter;    // true when vertical space permits showing a filter footer line

            // Exact tracking of the last rendered rectangle for safe non-scrolling cleanup
            internal int LastRenderedTop = -1;
            internal int LastRenderedLines;
            private int _scrollDeltaDuringDraw;

            internal Collection<CompletionResult> MenuItems;
            internal CompletionResult CurrentMenuItem => MenuItems[CurrentSelection];
            internal int CurrentSelection;

            protected override void OnScrolled(int scrollCnt)
            {
                _scrollDeltaDuringDraw += scrollCnt;
                if (LastRenderedLines > 0)
                {
                    LastRenderedTop -= scrollCnt;
                }
            }

            internal void NotifyExternalScroll(int scrollCnt)
            {
                if (scrollCnt > 0)
                {
                    Top -= scrollCnt;
                    if (LastRenderedLines > 0)
                    {
                        LastRenderedTop -= scrollCnt;
                    }
                }
            }

            /// <summary>
            /// Recomputes column/row layout and paging bounds for the current console dimensions.
            /// Returns true if layout or scroll position changed and requires a full redraw.
            /// </summary>
            internal bool UpdateLayout(int bufferWidth, int windowHeight, int bufferHeight, int bufferLines, bool menuSelect)
            {
                bool changed = false;
                BufferLines = bufferLines;

                if (LayoutBufferWidth != bufferWidth)
                {
                    LayoutBufferWidth = bufferWidth;
                    int maxRowWidth = GetUsableMenuRowWidth(bufferWidth);

                    bool useDesc = false;
                    int itemColWidth = 0;
                    int descColWidth = 0;

                    if (CanUseDescriptions && maxRowWidth >= 28)
                    {
                        itemColWidth = Math.Max(1, Math.Min(MaxItemWidth + 2, maxRowWidth / 2));
                        int remaining = maxRowWidth - itemColWidth;
                        if (remaining >= 20)
                        {
                            descColWidth = remaining;
                            useDesc = true;
                        }
                    }

                    int newColWidth;
                    int newColumns;
                    int newRows;

                    if (useDesc)
                    {
                        newColWidth = maxRowWidth;
                        newColumns = 1;
                        newRows = MenuItems.Count;
                    }
                    else
                    {
                        newColWidth = Math.Max(1, Math.Min(MaxItemWidth + 2, maxRowWidth));
                        newColumns = Math.Max(1, maxRowWidth / newColWidth);
                        newRows = (MenuItems.Count + newColumns - 1) / newColumns;
                    }

                    if (UseDescriptionLayout != useDesc ||
                        ItemColumnWidth != itemColWidth ||
                        DescColumnWidth != descColWidth ||
                        ColumnWidth != newColWidth ||
                        Columns != newColumns ||
                        Rows != newRows)
                    {
                        UseDescriptionLayout = useDesc;
                        ItemColumnWidth = itemColWidth;
                        DescColumnWidth = descColWidth;
                        ColumnWidth = newColWidth;
                        Columns = newColumns;
                        Rows = newRows;
                        changed = true;
                    }
                }

                if (menuSelect)
                {
                    int effectiveHeight = Math.Min(windowHeight, bufferHeight);
                    int availableHeight = effectiveHeight - bufferLines;
                    ComputeMenuPaging(Rows, availableHeight, out int newVisibleRows, out bool newAllowMore);
                    bool newAllowFilterFooter = (availableHeight > newVisibleRows) || (newAllowMore && newVisibleRows < Rows);

                    if (VisibleRows != newVisibleRows || AllowMoreIndicator != newAllowMore || AllowFilterFooter != newAllowFilterFooter)
                    {
                        VisibleRows = newVisibleRows;
                        AllowMoreIndicator = newAllowMore;
                        AllowFilterFooter = newAllowFilterFooter;
                        changed = true;
                    }

                    int maxScrollTop = VisibleRows > 0 ? Math.Max(0, Rows - VisibleRows) : 0;
                    if (ScrollTop > maxScrollTop)
                    {
                        ScrollTop = maxScrollTop;
                        changed = true;
                    }

                    if (EnsureSelectionVisible())
                    {
                        changed = true;
                    }
                }

                return changed;
            }

            /// <summary>
            /// Returns how many screen lines this menu currently occupies when rendered.
            /// </summary>
            internal int RenderedLineCount()
            {
                bool hasFilterIndicator = !string.IsNullOrEmpty(FilterQuery) && AllowFilterFooter;
                if (VisibleRows <= 0)
                {
                    return hasFilterIndicator ? 1 : 0;
                }

                bool paging = VisibleRows < Rows;
                int startRow = paging ? ScrollTop : 0;
                int endRow = paging ? Math.Min(ScrollTop + VisibleRows, Rows) : Rows;
                int drawnRows = Math.Max(0, endRow - startRow);
                bool hasMoreIndicator = paging && AllowMoreIndicator && (endRow < Rows);
                return drawnRows + ((hasMoreIndicator || hasFilterIndicator) ? 1 : 0);
            }

            public void DrawMenu(Menu previousMenu, bool menuSelect)
            {
                IConsole console = Singleton._console;

                if (menuSelect)
                {
                    console.CursorVisible = false;
                    SaveCursor();
                }

                // Capture previous rendered extent before drawing/scrolling so leftover lines
                // (e.g. disappearing "…and N more rows" footer or shrunk menu) are erased cleanly.
                int oldStartRow = -1;
                int oldEndRow = -1;
                if (previousMenu != null && (previousMenu.LastRenderedLines > 0 || previousMenu.ToolTipLines > 0))
                {
                    oldStartRow = previousMenu.LastRenderedTop;
                    oldEndRow = previousMenu.LastRenderedTop + previousMenu.LastRenderedLines + previousMenu.ToolTipLines;
                }
                else if (LastRenderedLines > 0 || ToolTipLines > 0)
                {
                    oldStartRow = LastRenderedTop;
                    oldEndRow = LastRenderedTop + LastRenderedLines + ToolTipLines;
                }

                bool hasFilterFooterOnly = menuSelect && !string.IsNullOrEmpty(FilterQuery) && AllowFilterFooter;
                if (menuSelect && VisibleRows <= 0 && !hasFilterFooterOnly)
                {
                    // Not enough vertical space to render any menu rows without pushing the prompt off-screen.
                    if (oldEndRow > oldStartRow)
                    {
                        Singleton.ClearScreenLines(oldStartRow, oldEndRow - oldStartRow);
                    }
                    LastRenderedTop = -1;
                    LastRenderedLines = 0;
                    ToolTipLines = 0;
                    RestoreCursor();
                    console.CursorVisible = true;
                    return;
                }

                _scrollDeltaDuringDraw = 0;
                MoveCursorToStartDrawingPosition(console);

                var bufferWidth = console.BufferWidth;
                var maxRowWidth = GetUsableMenuRowWidth(bufferWidth);
                var items = this.MenuItems;

                bool paging = menuSelect && VisibleRows > 0 && VisibleRows < Rows;
                int startRow = paging ? ScrollTop : 0;
                int endRow = paging ? Math.Min(ScrollTop + VisibleRows, Rows) : Rows;
                int drawnRows = Math.Max(0, endRow - startRow);

                // How many rows remain hidden below?
                int hiddenBelow = Rows - endRow;
                bool hasMoreIndicator = paging && AllowMoreIndicator && hiddenBelow > 0;
                bool hasFilterIndicator = menuSelect && !string.IsNullOrEmpty(FilterQuery) && AllowFilterFooter;
                bool hasFooter = hasMoreIndicator || hasFilterIndicator;

                for (var visIdx = 0; visIdx < drawnRows; visIdx++)
                {
                    var row = startRow + visIdx;
                    var cells = 0;

                    if (UseDescriptionLayout)
                    {
                        // Single-column: item on left, description on right
                        if (row < items.Count)
                        {
                            var item = items[row];
                            string left = HighlightMenuFilterMatch(GetMenuItem(item.ListItemText, ItemColumnWidth), FilterQuery);
                            console.Write(left);
                            cells += ItemColumnWidth;

                            // Write description if we have space
                            if (DescColumnWidth > 0)
                            {
                                string desc = GetDescriptionText(item, DescColumnWidth, FilterQuery);
                                console.Write(desc);
                                cells += DescColumnWidth;
                            }
                        }
                    }
                    else
                    {
                        // Grid mode: column-major layout
                        for (var col = 0; col < this.Columns; col++)
                        {
                            var index = row + (this.Rows * col);
                            if (index >= items.Count)
                            {
                                break;
                            }
                            console.Write(HighlightMenuFilterMatch(GetMenuItem(items[index].ListItemText, ColumnWidth), FilterQuery));
                            cells += ColumnWidth;
                        }
                    }

                    // Erase the rest of the line (safe because cells <= maxRowWidth < bufferWidth)
                    if (cells < bufferWidth)
                    {
                        console.BlankRestOfLine();
                    }

                    // Newline for all but the very last rendered line (when menuSelect) to avoid scroll
                    bool isLastRendered = (visIdx == drawnRows - 1) && !hasFooter;
                    if (!isLastRendered || !menuSelect)
                    {
                        AdjustForPossibleScroll(1);
                        MoveCursorDown(1);
                    }
                }

                // Draw footer indicator (filter query and/or "…and N more rows"), truncated to maxRowWidth so it never wraps
                if (hasFooter)
                {
                    string footerText;
                    if (hasFilterIndicator && hasMoreIndicator)
                    {
                        footerText = $"filter: {FilterQuery} ({items.Count}) \u00b7 \u2026and {hiddenBelow} more rows";
                    }
                    else if (hasFilterIndicator)
                    {
                        footerText = $"filter: {FilterQuery} ({items.Count})";
                    }
                    else
                    {
                        footerText = $"\u2026and {hiddenBelow} more rows";
                    }

                    if (LengthInBufferCells(footerText) > maxRowWidth)
                    {
                        footerText = maxRowWidth <= 1
                            ? "\u2026"
                            : SubstringByCells(footerText, maxRowWidth);
                    }

                    console.Write("\x1b[90m");
                    console.Write(footerText);
                    console.Write(VTColorUtils.AnsiReset);
                    console.BlankRestOfLine();

                    if (!menuSelect)
                    {
                        AdjustForPossibleScroll(1);
                        MoveCursorDown(1);
                    }
                }

                int totalRenderedNow = drawnRows + (hasFooter ? 1 : 0);

                // Adjust previous bottom boundary for any scrolling that occurred during this draw,
                // then clear leftover lines below the new menu WITHOUT scrolling.
                if (oldEndRow >= 0)
                {
                    oldEndRow -= _scrollDeltaDuringDraw;
                    int newEndRow = Top + totalRenderedNow;
                    if (oldEndRow > newEndRow)
                    {
                        Singleton.ClearScreenLines(newEndRow, oldEndRow - newEndRow);
                    }
                }

                LastRenderedTop = Top;
                LastRenderedLines = totalRenderedNow;
                ToolTipLines = 0;

                if (menuSelect)
                {
                    RestoreCursor();
                    console.CursorVisible = true;
                }
            }

            public void Clear()
            {
                int linesToClear = LastRenderedLines + ToolTipLines;
                if (linesToClear > 0 && LastRenderedTop >= 0)
                {
                    Singleton.ClearScreenLines(LastRenderedTop, linesToClear);
                }
                LastRenderedLines = 0;
                LastRenderedTop = -1;
                ToolTipLines = 0;
            }

            public void UpdateMenuSelection(int selectedItem, bool select, bool showTooltips, string toolTipColor)
            {
                if (VisibleRows <= 0 || selectedItem < 0 || selectedItem >= MenuItems.Count)
                {
                    return;
                }

                var console = Singleton._console;
                var menuItem = MenuItems[selectedItem];
                var listItem = menuItem.ListItemText;

                int logicalRow = UseDescriptionLayout ? selectedItem : (selectedItem % Rows);
                int visRow = logicalRow - ScrollTop;
                if (visRow < 0 || visRow >= VisibleRows)
                {
                    // Selection is outside the currently rendered viewport; never write onto prompt lines.
                    return;
                }

                int screenRow = Top + visRow;
                int screenCol = UseDescriptionLayout ? 0 : (ColumnWidth * (selectedItem / Rows));
                if (screenRow < 0 || screenRow >= console.BufferHeight || screenCol < 0 || screenCol >= console.BufferWidth)
                {
                    return;
                }

                // In description mode, the descriptions are already inline - no separate tooltip
                if (UseDescriptionLayout)
                {
                    showTooltips = false;
                }

                string toolTip = null;
                if (showTooltips)
                {
                    toolTip = menuItem.ToolTip.Trim();

                    // Don't bother showing the tooltip if it doesn't add information.
                    showTooltips = !string.IsNullOrWhiteSpace(toolTip)
                        && !string.Equals(toolTip, listItem, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(toolTip, menuItem.CompletionText, StringComparison.OrdinalIgnoreCase);
                }

                // We'll use one blank line to set the tooltip apart from the menu,
                // and there will be at least 1 line in the tooltip, possibly more.
                var toolTipLines = 2;
                if (showTooltips)
                {
                    // Determine if showing the tooltip would scroll the top of our buffer off the screen.
                    int lineLength = 0;
                    bool fullLine = false;
                    for (var i = 0; i < toolTip.Length; i++)
                    {
                        char c = toolTip[i];
                        if (c == '\r' && i + 1 < toolTip.Length && toolTip[i + 1] == '\n')
                        {
                            // Skip the newline, but handle LF, CRLF, and CR.
                            i += 1;
                        }

                        if (c == '\r' || c == '\n')
                        {
                            // If we happened to have a full line right before the newline character, then we
                            // skip this newline character because we already increased the line count.
                            if (!fullLine)
                            {
                                toolTipLines += 1;
                                lineLength = 0;
                            }
                        }
                        else
                        {
                            lineLength += 1;
                            if (lineLength == console.BufferWidth)
                            {
                                toolTipLines += 1;
                                lineLength = 0;

                                // Indicate that we just had a full line.
                                fullLine = true;
                                continue;
                            }
                        }

                        fullLine = false;
                    }

                    int renderedRows = RenderedLineCount();
                    int effectiveHeight = Math.Min(console.WindowHeight, console.BufferHeight);
                    // Only show tooltip if it fits cleanly without pushing the prompt off screen.
                    if (BufferLines + renderedRows + toolTipLines > effectiveHeight)
                    {
                        showTooltips = false;
                    }
                }

                SaveCursor();

                console.SetCursorPosition(screenCol, screenRow);

                int maxWriteWidth = Math.Max(1, console.BufferWidth - 1 - screenCol);
                if (UseDescriptionLayout)
                {
                    // Highlight just the item column portion
                    int width = Math.Min(ItemColumnWidth, maxWriteWidth);
                    if (select) console.Write(Singleton.Options._selectionColor);
                    console.Write(HighlightMenuFilterMatch(GetMenuItem(listItem, width), FilterQuery));
                    if (select) console.Write(VTColorUtils.AnsiReset);
                }
                else
                {
                    int width = Math.Min(ColumnWidth, maxWriteWidth);
                    if (select) console.Write(Singleton.Options._selectionColor);
                    console.Write(HighlightMenuFilterMatch(GetMenuItem(listItem, width), FilterQuery));
                    if (select) console.Write(VTColorUtils.AnsiReset);
                }

                ToolTipLines = 0;
                if (showTooltips)
                {
                    Debug.Assert(select, "On unselect, caller must clear the tooltip");
                    int renderedRows = RenderedLineCount();
                    int tipTop = Top + renderedRows - 1;
                    if (tipTop >= 0 && tipTop < console.BufferHeight)
                    {
                        console.SetCursorPosition(0, tipTop);
                        // Move down 2 so we have 1 blank line between the menu and tooltip.
                        AdjustForPossibleScroll(toolTipLines);
                        MoveCursorDown(2);
                        console.Write(toolTipColor);
                        console.Write(toolTip);
                        ToolTipLines = toolTipLines;

                        console.Write(VTColorUtils.AnsiReset);
                    }
                }

                RestoreCursor();
            }

            public void MoveRight()
            {
                int nextInSameRow = CurrentSelection + Rows;
                if (nextInSameRow <= MenuItems.Count - 1)
                {
                    CurrentSelection = nextInSameRow;
                    return;
                }

                // Index of the column where 'CurrentSelection' is at, assuming columns start from left at index 0.
                int columnIndex = CurrentSelection / Rows;
                int leftmostItemInSameRow = CurrentSelection - columnIndex * Rows;

                // Index of the row where 'leftMostItemAtSameRow' is at, assuming rows start from top at index 0.
                int rowIndex = leftmostItemInSameRow % Rows;

                // If 'rowIndex == Rows - 1', then 'CurrentSelection' is at the rightmost position in the last row,
                // so moving-to-right again should move to the item at index 0.
                CurrentSelection = rowIndex == Rows - 1 ? 0 : leftmostItemInSameRow + 1;
            }

            public void MoveLeft()
            {
                int previousInSameRow = CurrentSelection - Rows;
                if (previousInSameRow >= 0)
                {
                    CurrentSelection = previousInSameRow;
                    return;
                }

                // Index of the row where 'CurrentSelection' is at, assuming rows start from top at index 0.
                int rowIndex = CurrentSelection % Rows;
                int leftmostItemInPreviousRow = rowIndex == 0 ? Rows - 1 : rowIndex - 1;

                int lastItemIndex = MenuItems.Count - 1;
                // Index of the column where the last item is at, assuming columns start from left at index 0.
                int lastItemColumnIndex = lastItemIndex / Rows;

                // Get the rightmost item in the previous row.
                CurrentSelection = leftmostItemInPreviousRow + lastItemColumnIndex * Rows;
                if (CurrentSelection > lastItemIndex)
                {
                    CurrentSelection = leftmostItemInPreviousRow + (lastItemColumnIndex - 1) * Rows;
                }
            }

            public void MoveUp()
            {
                CurrentSelection = CurrentSelection > 0 ? CurrentSelection - 1 : MenuItems.Count - 1;
            }

            public void MoveDown()
            {
                CurrentSelection = CurrentSelection < (MenuItems.Count - 1) ? CurrentSelection + 1 : 0;
            }

            public void MovePageDown()
            {
                if (UseDescriptionLayout)
                {
                    int step = Math.Max(1, VisibleRows);
                    CurrentSelection = Math.Min(CurrentSelection + step, MenuItems.Count - 1);
                }
                else
                {
                    CurrentSelection = Math.Min(CurrentSelection + Rows - (CurrentSelection % Rows) - 1,
                                                MenuItems.Count - 1);
                }
            }

            public void MovePageUp()
            {
                if (UseDescriptionLayout)
                {
                    int step = Math.Max(1, VisibleRows);
                    CurrentSelection = Math.Max(CurrentSelection - step, 0);
                }
                else
                {
                    CurrentSelection = Math.Max(CurrentSelection - (CurrentSelection % Rows), 0);
                }
            }

            public void MoveN(int n)
            {
                CurrentSelection = (CurrentSelection + n) % MenuItems.Count;
                if (CurrentSelection < 0)
                {
                    CurrentSelection += MenuItems.Count;
                }
            }

            /// <summary>
            /// Adjusts ScrollTop so that CurrentSelection is visible. Returns true if ScrollTop changed.
            /// </summary>
            public bool EnsureSelectionVisible()
            {
                if (VisibleRows <= 0 || VisibleRows >= Rows) return false;

                int row;
                if (UseDescriptionLayout)
                {
                    row = CurrentSelection; // 1 item per row
                }
                else
                {
                    row = CurrentSelection % Rows; // column-major layout
                }

                int oldScrollTop = ScrollTop;
                if (row < ScrollTop)
                {
                    ScrollTop = row;
                }
                else if (row >= ScrollTop + VisibleRows)
                {
                    ScrollTop = row - VisibleRows + 1;
                }
                return ScrollTop != oldScrollTop;
            }
        }

        private Menu CreateCompletionMenu(Collection<CompletionResult> matches)
        {
            var maxItemWidth = matches.Count > 0 ? matches.Max(c => LengthInBufferCells(c.ListItemText)) : 0;

            bool canUseDescriptions = false;
            if (Options.ShowToolTips)
            {
                // File system completions (paths) should always use grid mode —
                // their tooltips are just the full path which wastes horizontal space.
                bool allPaths = matches.All(m =>
                    m.ResultType == CompletionResultType.ProviderContainer
                    || m.ResultType == CompletionResultType.ProviderItem);

                if (!allPaths)
                {
                    canUseDescriptions = matches.Any(m =>
                    {
                        var tip = m.ToolTip?.Trim();
                        return !string.IsNullOrWhiteSpace(tip)
                            && !string.Equals(tip, m.ListItemText, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(tip, m.CompletionText, StringComparison.OrdinalIgnoreCase);
                    });
                }
            }

            var menu = new Menu
            {
                Singleton = this,
                MenuItems = matches,
                MaxItemWidth = maxItemWidth,
                CanUseDescriptions = canUseDescriptions,
            };

            menu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufferLines: 1, menuSelect: false);
            return menu;
        }

        private Collection<CompletionResult> FilterCompletions(
            CommandCompletion completion,
            string initialPrefix,
            string typedFilter)
        {
            return FilterCompletionMatches(
                completion.CompletionMatches,
                initialPrefix,
                typedFilter,
                matchDescriptions: Options.ShowToolTips);
        }

        /// <summary>
        /// Filters completion matches in-place across three ranked tiers (deduplicated, preserving relative order):
        ///   1. Prefix matches on ListItemText or unquoted CompletionText.
        ///   2. Substring matches on ListItemText or unquoted CompletionText (e.g. typing "repo" finds "--git-repos").
        ///   3. Substring matches on non-path descriptions/tooltips when query length &gt;= 2 (e.g. "hidden" finds "--all").
        /// </summary>
        internal static Collection<CompletionResult> FilterCompletionMatches(
            Collection<CompletionResult> matches,
            string initialPrefix,
            string typedFilter,
            bool matchDescriptions)
        {
            var newMatches = new Collection<CompletionResult>();
            if (matches == null || matches.Count == 0)
            {
                return newMatches;
            }

            initialPrefix ??= string.Empty;
            typedFilter ??= string.Empty;
            string fullFilter = initialPrefix + typedFilter;

            bool consistentQuoting = IsConsistentQuotingStatic(matches);
            string quotedFullFilter = fullFilter;
            if (consistentQuoting)
            {
                var quote = matches[0].CompletionText[0];
                if (IsSingleQuote(quote) || IsDoubleQuote(quote))
                {
                    quotedFullFilter = quote + fullFilter;
                }
            }

            var added = new HashSet<int>();

            // Tier 1: Prefix matches (classic MenuComplete behavior, ranked first)
            for (int i = 0; i < matches.Count; i++)
            {
                CompletionResult item = matches[i];
                string unquoted = GetUnquotedText(item, consistentQuoting);
                bool isPrefix =
                    item.ListItemText.StartsWith(quotedFullFilter, StringComparison.OrdinalIgnoreCase) ||
                    unquoted.StartsWith(quotedFullFilter, StringComparison.OrdinalIgnoreCase) ||
                    (initialPrefix.Length > 0 && typedFilter.Length > 0 &&
                     (item.ListItemText.StartsWith(typedFilter, StringComparison.OrdinalIgnoreCase) ||
                      unquoted.StartsWith(typedFilter, StringComparison.OrdinalIgnoreCase)));

                if (isPrefix && added.Add(i))
                {
                    newMatches.Add(item);
                }
            }

            // Tier 2: Substring matches on item name / completion text
            if (typedFilter.Length > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (added.Contains(i)) continue;
                    CompletionResult item = matches[i];
                    string unquoted = GetUnquotedText(item, consistentQuoting);
                    if (item.ListItemText.IndexOf(typedFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        unquoted.IndexOf(typedFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        added.Add(i);
                        newMatches.Add(item);
                    }
                }
            }

            // Tier 3: Substring matches on meaningful non-path descriptions/tooltips (ranked after item name matches)
            if (matchDescriptions && typedFilter.Length >= 1)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (added.Contains(i)) continue;
                    CompletionResult item = matches[i];
                    if (item.ResultType == CompletionResultType.ProviderContainer ||
                        item.ResultType == CompletionResultType.ProviderItem)
                    {
                        continue;
                    }

                    string tip = item.ToolTip?.Trim();
                    if (!string.IsNullOrWhiteSpace(tip) &&
                        !string.Equals(tip, item.ListItemText, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(tip, item.CompletionText, StringComparison.OrdinalIgnoreCase) &&
                        tip.IndexOf(typedFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        added.Add(i);
                        newMatches.Add(item);
                    }
                }
            }

            return newMatches;
        }

        private static bool IsConsistentQuotingStatic(Collection<CompletionResult> matches)
        {
            int quotedCompletions = matches.Count(match => IsQuoted(match.CompletionText));
            return
                quotedCompletions == 0 ||
                (quotedCompletions == matches.Count &&
                 quotedCompletions == matches.Count(
                    m => m.CompletionText[0] == matches[0].CompletionText[0]));
        }

        private static bool IsMenuExitDelimiter(char c)
        {
            return c == '=' || c == ';' || c == '|' || c == '&' ||
                   c == '>' || c == '<' || c == ',' || c == ':' ||
                   c == ')' || c == ']' || c == '}';
        }

        internal static int ComputeBackwardKillFilterLength(string filterQuery, string wordDelimiters)
        {
            if (string.IsNullOrEmpty(filterQuery))
            {
                return 0;
            }

            int i = filterQuery.Length - 1;
            while (i >= 0 && (char.IsWhiteSpace(filterQuery[i]) || (wordDelimiters != null && wordDelimiters.IndexOf(filterQuery[i]) >= 0)))
            {
                i--;
            }
            while (i >= 0 && !char.IsWhiteSpace(filterQuery[i]) && (wordDelimiters == null || wordDelimiters.IndexOf(filterQuery[i]) < 0))
            {
                i--;
            }
            return i + 1;
        }

        private int FindUserCompletionTextPosition(CompletionResult match, string userCompletionText)
        {
            return match.ResultType == CompletionResultType.Variable && userCompletionText.Length > 1 && match.CompletionText[1] == '{'
                ? match.CompletionText.IndexOf(userCompletionText.Substring(1), StringComparison.OrdinalIgnoreCase) - 1
                : match.CompletionText.IndexOf(userCompletionText, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsDoneWithCompletions(CompletionResult currentCompletion, PSKeyInfo nextKey)
        {
            return nextKey == Keys.Space
                || nextKey == Keys.Enter
                || KeysEndingCompletion.TryGetValue(currentCompletion.ResultType, out var doneKeys)
                   && doneKeys.Contains(nextKey);
        }

        private void PossibleCompletionsImpl(CommandCompletion completions, bool menuSelect)
        {
            if (completions == null || completions.CompletionMatches.Count == 0)
            {
                Ding();
                return;
            }

            // Fish-style: no prompt, we page instead.

            var menu = CreateCompletionMenu(completions.CompletionMatches);

            if (menuSelect)
            {
                var endBufferPoint = ConvertOffsetToPoint(_buffer.Length);
                int bufferLines = Math.Max(1, endBufferPoint.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                menu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufferLines, menuSelect: true);
                MenuCompleteImpl(menu, completions);
            }
            else
            {
                menu.DrawMenu(null, menuSelect: false);
                InvokePrompt(key: null, arg: _console.CursorTop);
            }
        }

        internal static string GetMenuItem(string item, int columnWidth)
        {
            if (columnWidth <= 0)
            {
                return string.Empty;
            }

            item = HandleNewlinesForPossibleCompletions(item);
            var cellLen = LengthInBufferCells(item);
            if (cellLen < columnWidth)
            {
                item = item + Spaces(columnWidth - cellLen);
            }
            else if (cellLen > columnWidth)
            {
                if (columnWidth <= 3)
                {
                    item = SubstringByCells(item, columnWidth);
                }
                else
                {
                    item = SubstringByCells(item, columnWidth - 3) + "...";
                }

                // Re-pad if a double-width character fell on the truncation boundary.
                int truncatedLen = LengthInBufferCells(item);
                if (truncatedLen < columnWidth)
                {
                    item = item + Spaces(columnWidth - truncatedLen);
                }
            }

            return item;
        }

        /// <summary>
        /// Highlights the first case-insensitive occurrence of <paramref name="filterQuery"/> inside
        /// <paramref name="text"/> using SGR attributes that preserve any surrounding selection/color style.
        /// </summary>
        internal static string HighlightMenuFilterMatch(
            string text,
            string filterQuery,
            string highlightStart = "\x1b[1;4m",
            string highlightEnd = "\x1b[22;24m")
        {
            if (string.IsNullOrEmpty(filterQuery) || string.IsNullOrEmpty(text))
            {
                return text;
            }

            int idx = text.IndexOf(filterQuery, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return text;
            }

            int end = idx + filterQuery.Length;
            return text.Substring(0, idx)
                + highlightStart
                + text.Substring(idx, filterQuery.Length)
                + highlightEnd
                + text.Substring(end);
        }

        /// <summary>
        /// Returns a formatted description string for display in description layout.
        /// Format: "  (description)" padded/truncated to fit descColumnWidth.
        /// </summary>
        private static string GetDescriptionText(CompletionResult item, int descColumnWidth, string filterQuery = null)
        {
            if (descColumnWidth <= 0)
            {
                return string.Empty;
            }

            var toolTip = item.ToolTip?.Trim();

            // Check if tooltip adds information
            bool hasUsefulTip = !string.IsNullOrWhiteSpace(toolTip)
                && !string.Equals(toolTip, item.ListItemText, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(toolTip, item.CompletionText, StringComparison.OrdinalIgnoreCase);

            if (!hasUsefulTip || descColumnWidth < 5)
            {
                return Spaces(descColumnWidth);
            }

            // Strip newlines from tooltip
            toolTip = HandleNewlinesForPossibleCompletions(toolTip);

            // Format as "(description)" with dimmed color
            string formatted = "(" + toolTip + ")";
            int formattedLen = LengthInBufferCells(formatted);

            if (formattedLen > descColumnWidth)
            {
                formatted = SubstringByCells(formatted, descColumnWidth - 3) + "...";
                formattedLen = LengthInBufferCells(formatted);
            }

            // Highlight matching filter text inside dimmed descriptions (bold + underline + default fg, then restore dimmed gray)
            string renderedFormatted = HighlightMenuFilterMatch(
                formatted,
                filterQuery,
                highlightStart: "\x1b[1;4;39m",
                highlightEnd: "\x1b[22;24;90m");

            int padding = Math.Max(0, descColumnWidth - formattedLen);
            // Right-align: put padding on the left
            string result = Spaces(padding) + "\x1b[90m" + renderedFormatted + VTColorUtils.AnsiReset;
            return result;
        }

        private void MenuCompleteImpl(Menu menu, CommandCompletion completions)
        {
            var menuStack = new Stack<Menu>(10);
            menuStack.Push(null);  // Used to help detect excess backspaces

            RemoveEditsAfterUndo();
            var undoPoint = _edits.Count;

            bool undo = false;

            int savedUserMark = _mark;

            // Get the unambiguous prefix, possibly removing the first quote
            var userCompletionText = GetUnambiguousPrefix(menu.MenuItems, out var ambiguous);
            if (userCompletionText.Length > 0)
            {
                var c = userCompletionText[0];
                if (IsSingleQuote(c) || IsDoubleQuote(c))
                {
                    userCompletionText = userCompletionText.Substring(1);
                }
            }

            var initialPrefix = userCompletionText;
            var filterQuery = string.Empty;

            bool processingKeys = true;
            int previousSelection = -1;
            bool _scrollChanged = false;

            void PopFilterCharacters(int count)
            {
                int popCount = Math.Min(count, filterQuery.Length);
                if (popCount <= 0)
                {
                    return;
                }

                Menu targetMenu = null;
                for (int p = 0; p < popCount && menuStack.Count > 1; p++)
                {
                    targetMenu = menuStack.Pop();
                }

                filterQuery = filterQuery.Substring(0, filterQuery.Length - popCount);
                userCompletionText = initialPrefix + filterQuery;

                if (targetMenu != null)
                {
                    var endBuf = ConvertOffsetToPoint(_buffer.Length);
                    int bufLines = Math.Max(1, endBuf.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                    targetMenu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufLines, menuSelect: true);
                    targetMenu.DrawMenu(menu, menuSelect: true);
                    menu = targetMenu;
                    previousSelection = -1;
                }
            }

            while (processingKeys)
            {
                if (menu.MenuItems.Count > 0 && menu.CurrentSelection != previousSelection)
                {
                    var currentMenuItem = menu.CurrentMenuItem;

                    int initialYBeforeReplace = _initialY;
                    DoReplacementForCompletion(currentMenuItem, completions);
                    int replaceScroll = initialYBeforeReplace - _initialY;
                    if (replaceScroll > 0)
                    {
                        menu.NotifyExternalScroll(replaceScroll);
                    }

                    // Keep cursor consistently at the end of the selected completion (Fish/Zsh style)
                    // rather than mid-word, so editing chords like Ctrl+W / Alt+Backspace act on the
                    // full token and cycling between prefix and substring matches never jumps the cursor.
                    _mark = _current;

                    // Recompute layout & paging AFTER replacement (and on any terminal resize) so a
                    // wrapped command line or smaller terminal never pushes the prompt off-screen.
                    var endOfCommandLine = ConvertOffsetToPoint(_buffer.Length);
                    var topAdjustment = previousSelection == -1 ? 0 : (endOfCommandLine.Y + 1) - menu.Top;
                    int oldInitialY = _initialY;
                    int bufferLines = Math.Max(1, endOfCommandLine.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                    bool layoutChanged = menu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufferLines, menuSelect: true);

                    if (previousSelection == -1)
                    {
                        completions.CurrentMatchIndex = 0;
                        menu.DrawMenu(null, menuSelect: true);
                        _scrollChanged = false;
                    }
                    else if (_scrollChanged || layoutChanged || topAdjustment != 0)
                    {
                        // Scroll position, terminal/buffer layout, or menu Top changed — full redraw needed
                        menu.DrawMenu(null, menuSelect: true);
                        _scrollChanged = false;

                        if (topAdjustment > 0)
                        {
                            // Render did not clear the rest of the command line which flowed
                            // into the previous menu's first row, so erase to end-of-line here.
                            menu.SaveCursor();

                            if (oldInitialY > _initialY)
                            {
                                endOfCommandLine.Y -= oldInitialY - _initialY;
                            }

                            if (endOfCommandLine.Y >= 0 && endOfCommandLine.Y < _console.BufferHeight &&
                                endOfCommandLine.X >= 0 && endOfCommandLine.X < _console.BufferWidth)
                            {
                                _console.SetCursorPosition(endOfCommandLine.X, endOfCommandLine.Y);
                                _console.BlankRestOfLine();
                            }
                            menu.RestoreCursor();
                        }
                    }
                    else
                    {
                        if (menu.ToolTipLines > 0)
                        {
                            ClearScreenLines(menu.Top + menu.RenderedLineCount(), menu.ToolTipLines);
                            menu.ToolTipLines = 0;
                        }

                        menu.UpdateMenuSelection(
                            previousSelection,
                            select: false,
                            showTooltips: false,
                            Options._emphasisColor);
                    }

                    if (menu.VisibleRows > 0)
                    {
                        menu.UpdateMenuSelection(
                            menu.CurrentSelection,
                            select: true,
                            Options.ShowToolTips,
                            Options._emphasisColor);
                    }

                    previousSelection = menu.CurrentSelection;
                }
                else
                {
                    // Even if selection didn't change (e.g. single-item wrap or resize), check layout.
                    var endOfCommandLine = ConvertOffsetToPoint(_buffer.Length);
                    int bufferLines = Math.Max(1, endOfCommandLine.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                    if (menu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufferLines, menuSelect: true))
                    {
                        menu.DrawMenu(null, menuSelect: true);
                        if (menu.MenuItems.Count > 0 && menu.VisibleRows > 0)
                        {
                            menu.UpdateMenuSelection(
                                menu.CurrentSelection,
                                select: true,
                                Options.ShowToolTips,
                                Options._emphasisColor);
                        }
                    }
                }

                var nextKey = ReadKey();
                if (nextKey == Keys.RightArrow) { if (menu.MenuItems.Count > 0) { menu.MoveRight(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.LeftArrow) { if (menu.MenuItems.Count > 0) { menu.MoveLeft(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.DownArrow) { if (menu.MenuItems.Count > 0) { menu.MoveDown(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.UpArrow) { if (menu.MenuItems.Count > 0) { menu.MoveUp(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.PageDown) { if (menu.MenuItems.Count > 0) { menu.MovePageDown(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.PageUp) { if (menu.MenuItems.Count > 0) { menu.MovePageUp(); _scrollChanged = menu.EnsureSelectionVisible(); } }
                else if (nextKey == Keys.Tab)
                {
                    if (menu.MenuItems.Count > 0)
                    {
                        menu.MoveN(1);
                        _scrollChanged = menu.EnsureSelectionVisible();
                    }
                    else
                    {
                        Ding();
                    }
                }
                else if (nextKey == Keys.ShiftTab)
                {
                    if (menu.MenuItems.Count > 0)
                    {
                        menu.MoveN(-1);
                        _scrollChanged = menu.EnsureSelectionVisible();
                    }
                    else
                    {
                        Ding();
                    }
                }
                else if (nextKey == Keys.CtrlS)
                {
                    // Live filtering is already active; keep Ctrl+S harmless for Fish muscle memory.
                }
                else if (nextKey == Keys.CtrlG
                      || nextKey == Keys.Escape)
                {
                    undo = true;
                    processingKeys = false;
                    _visualSelectionCommandCount = 0;
                    _mark = savedUserMark;
                }
                else if (filterQuery.Length > 0 &&
                         (nextKey == Keys.CtrlW || nextKey == Keys.AltBackspace || nextKey == Keys.CtrlBackspace))
                {
                    int newLen = ComputeBackwardKillFilterLength(filterQuery, Options.WordDelimiters);
                    PopFilterCharacters(filterQuery.Length - newLen);
                }
                else if (filterQuery.Length > 0 && nextKey == Keys.CtrlU)
                {
                    PopFilterCharacters(filterQuery.Length);
                }
                else if (nextKey == Keys.Backspace)
                {
                    // TODO: Shift + Backspace does not fail here?
                    if (filterQuery.Length > 0)
                    {
                        PopFilterCharacters(1);
                    }
                    else if (menuStack.Count > 1)
                    {
                        previousSelection = -1;
                        bool popMenu = true;
                        if (userCompletionText.Length > 0)
                        {
                            userCompletionText = userCompletionText.Substring(0, userCompletionText.Length - 1);
                            Menu peekMenu = menuStack.Peek();
                            popMenu = peekMenu.MenuItems.Count > 0 && FindUserCompletionTextPosition(peekMenu.CurrentMenuItem, userCompletionText) >= 0;
                        }

                        if (popMenu)
                        {
                            Menu newMenu = menuStack.Pop();
                            var endBuf = ConvertOffsetToPoint(_buffer.Length);
                            int bufLines = Math.Max(1, endBuf.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                            newMenu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufLines, menuSelect: true);
                            newMenu.DrawMenu(menu, menuSelect: true);

                            menu = newMenu;
                        }
                    }
                    else if (menuStack.Count == 1)
                    {
                        Ding();

                        Debug.Assert(menuStack.Peek() == null, "sentinel value expected");
                        // Pop so the next backspace sends us to the else block and out of the loop.
                        menuStack.Pop();
                    }
                    else
                    {
                        processingKeys = false;
                        undo = true;
                        _visualSelectionCommandCount = 0;
                        _mark = savedUserMark;
                        PrependQueuedKeys(nextKey);
                    }
                }
                else
                {
                    bool prependNextKey = false;
                    int cursorAdjustment = 0;

                    bool hasMatches = menu.MenuItems.Count > 0;
                    var currentMenuItem = hasMatches ? menu.CurrentMenuItem : null;
                    if (hasMatches && IsDoneWithCompletions(currentMenuItem, nextKey))
                    {
                        processingKeys = false;
                        if (nextKey != Keys.Enter)
                        {
                            if (currentMenuItem.ResultType == CompletionResultType.ProviderContainer)
                            {
                                userCompletionText = GetUnquotedText(
                                    GetReplacementTextForDirectory(currentMenuItem.CompletionText, ref cursorAdjustment),
                                                                   consistentQuoting: false);
                            }
                            else
                            {
                                userCompletionText = GetUnquotedText(currentMenuItem, consistentQuoting: false);
                            }

                            // do not append the same char as last char in CompletionText (works for '(', '\')
                            prependNextKey = userCompletionText[userCompletionText.Length - 1] != nextKey.KeyChar;
                        }
                    }
                    else if (!hasMatches && (nextKey == Keys.Enter || nextKey == Keys.Space))
                    {
                        // Nothing matches the current filter — stay in the menu so the user can edit
                        // the filter (Backspace/Ctrl+W/Ctrl+U) or cancel (Esc) instead of accepting stale text.
                        Ding();
                    }
                    else if (nextKey.KeyChar > 0 && !char.IsControl(nextKey.KeyChar))
                    {
                        string nextFilterQuery = filterQuery + nextKey.KeyChar;
                        // filter out matches in-place across prefix, substring, and description tiers
                        var newMatches = FilterCompletions(completions, initialPrefix, nextFilterQuery);
                        if (newMatches.Count == 0 && hasMatches && IsMenuExitDelimiter(nextKey.KeyChar))
                        {
                            // Explicit shell delimiter (e.g. '=' on a flag, ';', '|') accepts the
                            // highlighted completion and forwards the delimiter to the command line.
                            processingKeys = false;
                            prependNextKey = true;
                        }
                        else
                        {
                            // Stay in the menu whether matches > 0 or == 0 so extra typing past 1 match
                            // never silently accepts and glues stray characters onto the command line.
                            filterQuery = nextFilterQuery;
                            userCompletionText = initialPrefix + filterQuery;

                            var newMenu = CreateCompletionMenu(newMatches);
                            newMenu.FilterQuery = filterQuery;
                            var endBuf = ConvertOffsetToPoint(_buffer.Length);
                            int bufLines = Math.Max(1, endBuf.Y - _initialY + 1 + _options.ExtraPromptLineCount);
                            newMenu.UpdateLayout(_console.BufferWidth, _console.WindowHeight, _console.BufferHeight, bufLines, menuSelect: true);

                            newMenu.DrawMenu(menu, menuSelect: true);
                            previousSelection = newMatches.Count > 0 ? -1 : 0;

                            // Remember the current menu for Backspace / Ctrl+W / Ctrl+U.
                            menu.ToolTipLines = 0;
                            if (menuStack.Count == 0)
                            {
                                menuStack.Push(null);
                            }

                            menuStack.Push(menu);
                            menu = newMenu;
                        }
                    }
                    else // exit with any other Key chord (e.g. Ctrl+W when unfiltered, Ctrl+C)
                    {
                        processingKeys = false;
                        prependNextKey = true;
                        if (!hasMatches)
                        {
                            undo = true;
                        }
                    }

                    if (!processingKeys) // time to exit loop
                    {
                        _visualSelectionCommandCount = 0;
                        _mark = savedUserMark;
                        if (!undo)
                        {
                            Render();
                        }
                        if (prependNextKey)
                        {
                            _current -= cursorAdjustment;
                            PrependQueuedKeys(nextKey);
                        }
                    }
                }
            }

            menu.Clear();

            var lastInsert = ((GroupedEdit) _edits[_edits.Count - 1])._groupedEditItems[1];
            Debug.Assert(lastInsert is EditItemInsertString, "The only edits possible here are pairs of Delete/Insert");
            var firstDelete = ((GroupedEdit) _edits[undoPoint])._groupedEditItems[0];
            Debug.Assert(firstDelete is EditItemDelete, "The only edits possible here are pairs of Delete/Insert");

            var groupEditCount = _edits.Count - undoPoint;
            _edits.RemoveRange(undoPoint, groupEditCount);
            _undoEditIndex = undoPoint;

            if (undo)
            {
                // Pretend it never happened.
                lastInsert.Undo();
                firstDelete.Undo();
                Render();
            }
            else
            {
                // Leave one edit instead of possibly many to undo
                SaveEditItem(GroupedEdit.Create(new List<EditItem> {firstDelete, lastInsert}));
            }
        }
    }
}
