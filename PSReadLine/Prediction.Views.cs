/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using System.Management.Automation.Subsystem.Prediction;
using Microsoft.PowerShell.Internal;
using Microsoft.PowerShell.PSReadLine;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        /// <summary>
        /// The base type of the prediction view.
        /// </summary>
        private abstract class PredictionViewBase
        {
            protected readonly PSConsoleReadLine _singleton;
            protected Task<List<PredictionResult>> _predictionTask;
            protected string _inputText;

            private HashSet<string> _cacheHistorySet;
            private List<SuggestionEntry> _cacheHistoryList;

            protected PredictionViewBase(PSConsoleReadLine singleton)
            {
                _singleton = singleton;
            }

            /// <summary>
            /// Gets whether to use plugin as a source.
            /// </summary>
            internal bool UsePlugin => (_singleton._options.PredictionSource & PredictionSource.Plugin) != 0;

            /// <summary>
            /// Gets whether to use history as a source.
            /// </summary>
            internal bool UseHistory => (_singleton._options.PredictionSource & PredictionSource.History) != 0;

            /// <summary>
            /// Gets whether an update to the view is pending.
            /// </summary>
            internal virtual bool HasPendingUpdate => false;

            /// <summary>
            /// Gets whether there is currently any suggestion results.
            /// </summary>
            internal abstract bool HasActiveSuggestion { get; }

            /// <summary>
            /// Get suggestion results.
            /// </summary>
            internal abstract void GetSuggestion(string userInput);

            /// <summary>
            /// Render the suggestion view.
            /// </summary>
            internal abstract void RenderSuggestion(List<StringBuilder> consoleBufferLines, ref int currentLogicalLine);

            /// <summary>
            /// Get called when a suggestion result is accepted.
            /// </summary>
            internal abstract void OnSuggestionAccepted();

            /// <summary>
            /// Clear the current suggestion view.
            /// </summary>
            /// <param name="cursorAtEol">Indicate if the cursor is currently at the end of input.</param>
            internal abstract void Clear(bool cursorAtEol);

            /// <summary>
            /// Reset the view instance.
            /// </summary>
            internal virtual void Reset()
            {
                _inputText = null;
                _predictionTask = null;
            }

            /// <summary>
            /// Currently we only select single-line history that is prefixed with the user input,
            /// but it can be improved to not strictly use the user input as a prefix, but a hint
            /// to extract a partial pipeline or statement from a single-line or multiple-line
            /// history entry.
            /// </summary>
            /// <summary>
            /// Get one suggestion from history using Fish's two-pass case-tiered priority:
            /// Pass 1 scans full entries for an exact-case prefix match (Tier 1), remembering the
            /// most recent case-insensitive match (Tier 3) if none matches exact-case yet.
            /// Pass 2 scans individual command-starting lines of multi-line history entries if
            /// Pass 1 did not find an exact-case match.
            /// </summary>
            protected string GetOneHistorySuggestion(string text)
            {
                return GetOneHistorySuggestion(text, out _);
            }

            protected string GetOneHistorySuggestion(string text, out bool isExactCase)
            {
                isExactCase = false;
                var history = _singleton._history;
                var comparison = _singleton._options.HistoryStringComparison;
                bool caseSensitiveOnly = comparison == StringComparison.Ordinal;
                bool useTwoTier = _singleton.Options.AutoCaseCorrection && !caseSensitiveOnly;

                string caseInsensitiveFallback = null;
                int validationBudget = 24;

                // Pass 1: full history entries (single-line and multi-line, newest to oldest).
                for (int index = history.Count - 1; index >= 0; index--)
                {
                    var line = history[index].CommandLine.TrimEnd();
                    if (line.IndexOf('\r') != -1)
                    {
                        line = line.Replace("\r\n", "\n").Replace('\r', '\n');
                    }

                    if (line.Length <= text.Length)
                    {
                        continue;
                    }

                    if (line.StartsWith(text, StringComparison.Ordinal))
                    {
                        if (validationBudget > 0)
                        {
                            validationBudget--;
                            if (!IsHistorySuggestionValid(line))
                            {
                                continue;
                            }
                        }

                        isExactCase = true;
                        return line;
                    }

                    if (!caseSensitiveOnly && line.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                    {
                        if (validationBudget > 0)
                        {
                            validationBudget--;
                            if (!IsHistorySuggestionValid(line))
                            {
                                continue;
                            }
                        }

                        if (!useTwoTier)
                        {
                            return line;
                        }

                        caseInsensitiveFallback ??= line;
                    }
                }

                // Pass 2: individual command-starting lines from multi-line history entries.
                if (useTwoTier && text.IndexOf('\n') == -1)
                {
                    for (int index = history.Count - 1; index >= 0; index--)
                    {
                        var full = history[index].CommandLine;
                        if (full.IndexOf('\n') == -1)
                        {
                            continue;
                        }

                        if (TryMatchMultilineHistoryLine(full, text, out string matchedLine, out bool lineExactCase))
                        {
                            if (validationBudget > 0)
                            {
                                validationBudget--;
                                if (!IsHistorySuggestionValid(matchedLine))
                                {
                                    continue;
                                }
                            }

                            if (lineExactCase)
                            {
                                isExactCase = true;
                                return matchedLine;
                            }

                            caseInsensitiveFallback ??= matchedLine;
                        }
                    }
                }

                return caseInsensitiveFallback;
            }

            protected virtual bool IsHistorySuggestionValid(string candidateLine)
            {
                return true;
            }

            internal static bool TryMatchMultilineHistoryLine(
                string multilineEntry,
                string typedLine,
                out string matchedLine,
                out bool isExactCase)
            {
                matchedLine = null;
                isExactCase = false;

                if (string.IsNullOrEmpty(multilineEntry) || string.IsNullOrEmpty(typedLine))
                {
                    return false;
                }

                string ciCandidate = null;
                int pos = 0;
                int len = multilineEntry.Length;
                bool inSingleQuote = false;
                bool inDoubleQuote = false;
                bool inHereSingle = false;
                bool inHereDouble = false;

                while (pos < len)
                {
                    int lineStart = pos;
                    int nl = multilineEntry.IndexOf('\n', pos);
                    int lineEnd = nl >= 0 ? nl : len;
                    pos = nl >= 0 ? nl + 1 : len;

                    int trimmedEnd = lineEnd;
                    while (trimmedEnd > lineStart && (multilineEntry[trimmedEnd - 1] == '\r' || multilineEntry[trimmedEnd - 1] == ' ' || multilineEntry[trimmedEnd - 1] == '\t'))
                    {
                        trimmedEnd--;
                    }

                    bool startsInOpenQuoteOrHereString = inSingleQuote || inDoubleQuote || inHereSingle || inHereDouble;
                    if (!startsInOpenQuoteOrHereString)
                    {
                        int contentStart = lineStart;
                        while (contentStart < trimmedEnd && (multilineEntry[contentStart] == ' ' || multilineEntry[contentStart] == '\t'))
                        {
                            contentStart++;
                        }

                        int contentLen = trimmedEnd - contentStart;
                        if (contentLen > typedLine.Length)
                        {
                            string candidate = multilineEntry.Substring(contentStart, contentLen);
                            if (candidate[0] != '#' && candidate[0] != '}' && candidate[0] != ')' &&
                                !IsIncompleteLineFragment(candidate))
                            {
                                if (candidate.StartsWith(typedLine, StringComparison.Ordinal))
                                {
                                    matchedLine = candidate;
                                    isExactCase = true;
                                    return true;
                                }

                                if (ciCandidate == null && candidate.StartsWith(typedLine, StringComparison.OrdinalIgnoreCase))
                                {
                                    ciCandidate = candidate;
                                }
                            }
                        }
                    }

                    // Update quote / here-string state across this line so subsequent lines inside
                    // multi-line strings are never suggested as standalone commands.
                    string rawLine = multilineEntry.Substring(lineStart, (lineEnd > lineStart && multilineEntry[lineEnd - 1] == '\r') ? lineEnd - lineStart - 1 : lineEnd - lineStart);
                    if (inHereSingle)
                    {
                        if (rawLine == "'@") inHereSingle = false;
                        continue;
                    }
                    if (inHereDouble)
                    {
                        if (rawLine == "\"@") inHereDouble = false;
                        continue;
                    }

                    for (int i = 0; i < rawLine.Length; i++)
                    {
                        char c = rawLine[i];
                        if (inSingleQuote)
                        {
                            if (c == '\'')
                            {
                                if (i + 1 < rawLine.Length && rawLine[i + 1] == '\'') i++;
                                else inSingleQuote = false;
                            }
                        }
                        else if (inDoubleQuote)
                        {
                            if (c == '`' && i + 1 < rawLine.Length) i++;
                            else if (c == '"') inDoubleQuote = false;
                        }
                        else
                        {
                            if (c == '#') break;
                            if (c == '`' && i + 1 < rawLine.Length) { i++; continue; }
                            if (c == '@' && i + 1 < rawLine.Length && i + 2 == rawLine.Length)
                            {
                                if (rawLine[i + 1] == '\'') { inHereSingle = true; break; }
                                if (rawLine[i + 1] == '"') { inHereDouble = true; break; }
                            }
                            if (c == '\'') inSingleQuote = true;
                            else if (c == '"') inDoubleQuote = true;
                        }
                    }
                }

                if (ciCandidate != null)
                {
                    matchedLine = ciCandidate;
                    isExactCase = false;
                    return true;
                }

                return false;
            }

            /// <summary>
            /// Returns true if a single line extracted from a multi-line history entry is an
            /// incomplete syntax fragment (unclosed brace/paren/bracket/quote, or trailing line
            /// continuation such as <c>{</c>, <c>`</c>, <c>|</c>, <c>&amp;&amp;</c>, <c>||</c>)
            /// that should not be suggested on its own without the rest of its block.
            /// </summary>
            private static bool IsIncompleteLineFragment(string candidate)
            {
                bool inSingle = false;
                bool inDouble = false;
                int braceDepth = 0;
                int parenDepth = 0;
                int bracketDepth = 0;
                char lastSignificant = '\0';

                for (int i = 0; i < candidate.Length; i++)
                {
                    char c = candidate[i];
                    if (inSingle)
                    {
                        if (c == '\'')
                        {
                            if (i + 1 < candidate.Length && candidate[i + 1] == '\'')
                            {
                                i++;
                            }
                            else
                            {
                                inSingle = false;
                            }
                        }
                        continue;
                    }

                    if (inDouble)
                    {
                        if (c == '`' && i + 1 < candidate.Length)
                        {
                            i++;
                        }
                        else if (c == '"')
                        {
                            inDouble = false;
                        }
                        continue;
                    }

                    if (c == '#')
                    {
                        break;
                    }

                    if (c == '`')
                    {
                        if (i + 1 < candidate.Length)
                        {
                            i++;
                            lastSignificant = candidate[i];
                            continue;
                        }
                        return true;
                    }

                    if (c == '\'')
                    {
                        inSingle = true;
                        lastSignificant = c;
                        continue;
                    }

                    if (c == '"')
                    {
                        inDouble = true;
                        lastSignificant = c;
                        continue;
                    }

                    if (c == '{') braceDepth++;
                    else if (c == '}' && braceDepth > 0) braceDepth--;
                    else if (c == '(') parenDepth++;
                    else if (c == ')' && parenDepth > 0) parenDepth--;
                    else if (c == '[') bracketDepth++;
                    else if (c == ']' && bracketDepth > 0) bracketDepth--;

                    if (!char.IsWhiteSpace(c))
                    {
                        lastSignificant = c;
                    }
                }

                if (inSingle || inDouble || braceDepth > 0 || parenDepth > 0 || bracketDepth > 0)
                {
                    return true;
                }

                return lastSignificant == '|' || lastSignificant == '&' || lastSignificant == '`';
            }

            /// <summary>
            /// Get multiple suggestion results from histories, as long as a history is a single-line
            /// command that contains the user input.
            /// We favor history commands that are prefixed with the user input over those that contain
            /// the user input in the middle or at the end.
            /// </summary>
            /// <param name="input">User input.</param>
            /// <param name="count">Maximum number of results to return.</param>
            protected List<SuggestionEntry> GetHistorySuggestions(string input, int count)
            {
                List<SuggestionEntry> results = null;
                int remainingCount = count;

                var history = _singleton._history;
                var comparison = _singleton._options.HistoryStringComparison;
                var comparer = _singleton._options.HistoryStringComparer;

                _cacheHistorySet ??= new HashSet<string>(comparer);
                _cacheHistoryList ??= new List<SuggestionEntry>();

                for (int historyIndex = history.Count - 1; historyIndex >= 0; historyIndex--)
                {
                    var line = history[historyIndex].CommandLine.TrimEnd();

                    // Skip the history command lines that are smaller in length than the user input,
                    // or contain multiple logical lines.
                    if (line.Length <= input.Length || _cacheHistorySet.Contains(line) || line.IndexOf('\n') != -1)
                    {
                        continue;
                    }

                    int matchIndex = line.IndexOf(input, comparison);
                    if (matchIndex == -1)
                    {
                        continue;
                    }

                    _cacheHistorySet.Add(line);
                    results ??= new List<SuggestionEntry>(capacity: count);

                    if (matchIndex == 0)
                    {
                        results.Add(new SuggestionEntry(line, matchIndex));
                        if (--remainingCount == 0)
                        {
                            break;
                        }
                    }
                    else if (_cacheHistoryList.Count < remainingCount)
                    {
                        _cacheHistoryList.Add(new SuggestionEntry(line, matchIndex));
                    }
                }

                if (remainingCount > 0 && _cacheHistoryList.Count > 0)
                {
                    for (int i = 0; i < remainingCount && i < _cacheHistoryList.Count; i++)
                    {
                        results.Add(_cacheHistoryList[i]);
                    }
                }

                _cacheHistorySet.Clear();
                _cacheHistoryList.Clear();
                return results;
            }

            /// <summary>
            /// Calls to the prediction API for suggestion results.
            /// </summary>
            protected void PredictInput()
            {
                _predictionTask = _singleton._mockableMethods.PredictInputAsync(_singleton._ast, _singleton._tokens);
            }

            /// <summary>
            /// Gets the results from the prediction task.
            /// </summary>
            protected List<PredictionResult> GetPredictionResults()
            {
                try
                {
                    return _predictionTask?.Result;
                }
                catch
                {
                    return null;
                }
                finally
                {
                    _predictionTask = null;
                }
            }
        }

        /// <summary>
        /// This type represents the list view for prediction.
        /// </summary>
        private class PredictionListView : PredictionViewBase
        {
            // Item count constants.
            internal const int ListMaxCount = 50;
            internal const int HistoryMaxCount = 10;

            // List view constants.
            internal const int ListViewMaxHeight = 10;
            internal const int ListViewMaxWidth = 100;
            internal const int TooltipMaxHeight = 4;
            internal const int SourceMaxWidth = 15;

            // Minimal window size.
            internal const int MinWindowWidth = 50;
            internal const int MinWindowHeight = 5;

            // The items to be displayed in the list view.
            private List<SuggestionEntry> _listItems;
            // Information about the sources of those items.
            private List<SourceInfo> _sources;
            // The index that is currently selected by user.
            private int _selectedIndex;
            // Indicates to have the list view starts at the selected index.
            private bool _renderFromSelected;
            // Indicates a navigation update within the list view is pending.
            private bool _updatePending;

            // The max list height to be used for rendering, which is auto-adjusted based on terminal height.
            private int _maxViewHeight;
            // The actual height of the list view that is currently rendered.
            private int _listViewHeight;
            // The max number of physical lines for rendering tooltip.
            private int _maxTooltipHeight;
            // The actual number of lines used for rendering the tooltip.
            private int _tooltipHeight;

            // The actual width of the list view that is currently rendered.
            private int _listViewWidth;
            // An index pointing to the item that is shown in the first slot of the list view.
            private int _listViewTop;
            // An index pointing to the item right AFTER the one that is shown in the last slot of the list view.
            private int _listViewEnd;

            // Indicates if we need to check on the height for each navigation in the list view.
            private bool _checkOnHeight;
            // To warn about that the terminal size is too small to display the list view.
            private bool _warnAboutSize;
            // Indicates if a warning message was displayed.
            private bool _warningPrinted;

            // Caches re-used when aggregating the suggestion results from predictors and history.
            // Those caches help us avoid allocation on tons of short-lived collections.
            private List<int> _cacheList1;
            private List<int> _cacheList2;
            private HashSet<string> _cachedHistorySet;
            private StringComparer _cachedComparer;

            /// <summary>
            /// Gets whether the current window size meets the minimum requirement for the List view to work.
            /// </summary>
            private bool WindowSizeMeetsMinRequirement
            {
                get
                {
                    var console = _singleton._console;
                    return console.WindowWidth >= MinWindowWidth && console.WindowHeight >= MinWindowHeight;
                }
            }

            /// <summary>
            /// The index of the currently selected item.
            /// </summary>
            internal int SelectedItemIndex => _selectedIndex;

            /// <summary>
            /// The text of the currently selected item.
            /// </summary>
            internal string SelectedItemText
            {
                get
                {
                    if (_listItems == null)
                        return null;

                    if (_selectedIndex >= 0)
                        return _listItems[_selectedIndex].SuggestionText;

                    if (_selectedIndex == -1)
                        return _inputText;

                    throw new InvalidOperationException("Unexpected '_selectedIndex' value: " + _selectedIndex);
                }
            }

            /// <summary>
            /// The tooltip of the currently selected item.
            /// </summary>
            internal string SelectedItemTooltip
            {
                get
                {
                    if (_listItems == null || _selectedIndex == -1)
                        return null;

                    if (_selectedIndex >= 0)
                        return _listItems[_selectedIndex].ToolTip;

                    throw new InvalidOperationException("Unexpected '_selectedIndex' value: " + _selectedIndex);
                }
            }

            internal PredictionListView(PSConsoleReadLine singleton)
                : base(singleton)
            {
                Reset();
            }

            internal override bool HasPendingUpdate => _updatePending;
            internal override bool HasActiveSuggestion => _listItems != null;

            /// <summary>
            /// Calculate the max width and height of the list view based on the current terminal size.
            /// </summary>
            private (int, int, int, bool) RefreshMaxViewSize()
            {
                var console = _singleton._console;
                int maxListWidth = Math.Min(console.BufferWidth, ListViewMaxWidth);

                (int maxListHeight, int maxTooltipHeigth, bool moreCheck) = console.BufferHeight switch
                {
                    > ListViewMaxHeight * 2 => (ListViewMaxHeight, TooltipMaxHeight, false),
                    > ListViewMaxHeight => (ListViewMaxHeight / 2, TooltipMaxHeight / 2, false),
                    _ => (ListViewMaxHeight / 3, TooltipMaxHeight / 3, true)
                };

                return (maxListWidth, maxListHeight, maxTooltipHeigth, moreCheck);
            }

            /// <summary>
            /// Check if the height becomes too small for the current rendering.
            /// </summary>
            private bool HeightIsTooSmall()
            {
                int tooltipLineCount = GetToolTipLineCountForHeightCheck();
                int physicalLineCountForBuffer = _singleton.EndOfBufferPosition().Y - _singleton._initialY + 1;
                return _singleton._console.BufferHeight < physicalLineCountForBuffer + _maxViewHeight + tooltipLineCount + 1 /* one metadata line */;
            }

            /// <summary>
            /// Get suggestion results.
            /// </summary>
            internal override void GetSuggestion(string userInput)
            {
                if (_singleton._initialY < 0)
                {
                    // Do not trigger list view prediction when the first line has already been scrolled up off the buffer.
                    // See https://github.com/PowerShell/PSReadLine/issues/3347 for an example where this may happen.
                    return;
                }

                bool inputUnchanged = string.Equals(_inputText, userInput, _singleton._options.HistoryStringComparison);
                if (!inputUnchanged && _selectedIndex > -1)
                {
                    // User input was changed while a specific list item was selected. This is a strong indicator that
                    // the selected list item was accepted, because the user was editing based on the selected item.
                    //
                    // But be noted that it's not guaranteed to be 100% accurate, because it's still possible that the
                    // user selected all the buffer and then was replacing it with something totally different.
                    OnSuggestionAccepted();
                }

                if (!WindowSizeMeetsMinRequirement)
                {
                    // If the window size is too small to show the list view, we disable the list view and show a warning.
                    _warnAboutSize = true;
                    return;
                }

                _inputText = userInput;
                // Reset the list item selection.
                _selectedIndex = -1;
                // Refresh the list view width and height in case the terminal was resized.
                (_listViewWidth, _maxViewHeight, _maxTooltipHeight, _checkOnHeight) = RefreshMaxViewSize();

                if (inputUnchanged)
                {
                    // This could happen when the user types 'ctrl+z' (undo) while looping through the suggestion list.
                    // The 'undo' operation would revert the line back to the original user input, and in that cases, we
                    // could reuse the existing suggestion results.
                    return;
                }

                _listItems?.Clear();
                _sources?.Clear();

                try
                {
                    if (UsePlugin)
                    {
                        PredictInput();
                    }

                    if (UseHistory)
                    {
                        _listItems = GetHistorySuggestions(userInput, HistoryMaxCount);
                        if (_listItems?.Count > 0)
                        {
                            _sources = new List<SourceInfo>() { new SourceInfo(SuggestionEntry.HistorySource, _listItems.Count - 1, prevSourceEndIndex: -1) };
                        }
                    }
                }
                catch
                {
                    Reset();
                }
            }

            /// <summary>
            /// Aggregate the suggestion results from both the prediction API and the history.
            /// </summary>
            /// <remarks>
            /// If the prediction source contains both the history and plugin, then we allocate 3
            /// slots at most for history suggestions. The remaining slots are evenly distributed
            /// to each predictor plugin.
            /// </remarks>
            private void AggregateSuggestions()
            {
                var results = GetPredictionResults();
                if (results?.Count > 0)
                {
                    try
                    {
                        _listItems ??= new List<SuggestionEntry>();
                        _sources ??= new List<SourceInfo>();
                        _cacheList1 ??= new List<int>(); // This list holds the total number of suggestions from each of the predictors.
                        _cacheList2 ??= new List<int>(); // This list holds the final number of suggestions that will be rendered for each of the predictors.

                        int pCount = 0;
                        int hCount = Math.Min(3, _listItems.Count);
                        int remRows = ListMaxCount - hCount;

                        // Calculate the number of plugins that we need to handle,
                        // and the number of results each of them returned.
                        foreach (var item in results)
                        {
                            if (item.Suggestions?.Count > 0)
                            {
                                pCount++;
                                _cacheList1.Add(item.Suggestions.Count);

                                if (pCount == remRows)
                                {
                                    break;
                                }
                            }
                        }

                        // Calculate the average slots to be allocated to each plugin.
                        int ave = remRows / pCount;

                        // Assign the results of each plugin to the average slots.
                        // Note that it's possible a plugin may return less results than the average slots,
                        // and in that case, the unused slots will become remaining slots which are to be
                        // distributed again.
                        for (int i = 0; i < pCount; i++)
                        {
                            int val = _cacheList1[i];
                            if (val > ave)
                            {
                                val = ave;
                            }

                            _cacheList1[i] -= val;
                            _cacheList2.Add(val);
                            remRows -= val;
                        }

                        // Distribute the remaining slots to each of the plugins one by one.
                        bool more = true;
                        while (remRows > 0 && more)
                        {
                            more = false;
                            for (int i = 0; i < pCount; i++)
                            {
                                if (_cacheList1[i] == 0)
                                {
                                    continue;
                                }

                                _cacheList1[i]--;
                                _cacheList2[i]++;

                                remRows--;
                                if (remRows == 0)
                                {
                                    break;
                                }

                                more |= _cacheList1[i] > 0;
                            }
                        }

                        if (hCount > 0)
                        {
                            if (hCount < _listItems.Count)
                            {
                                _listItems.RemoveRange(hCount, _listItems.Count - hCount);
                                _sources.Clear();
                                _sources.Add(new SourceInfo(SuggestionEntry.HistorySource, hCount - 1, prevSourceEndIndex: -1));
                            }

                            if (_cachedComparer != _singleton._options.HistoryStringComparer)
                            {
                                // Create the cached history set if not yet, or re-create the set if case-sensitivity was changed by the user.
                                _cachedComparer = _singleton._options.HistoryStringComparer;
                                _cachedHistorySet = new HashSet<string>(_cachedComparer);
                            }

                            foreach (SuggestionEntry entry in _listItems)
                            {
                                _cachedHistorySet.Add(entry.SuggestionText);
                            }
                        }

                        int index = -1;
                        var comparison = _singleton._options.HistoryStringComparison;

                        // Finalize the list items by assign the results to the allocated slots for each plugin.
                        foreach (var item in results)
                        {
                            if (item.Suggestions?.Count > 0)
                            {
                                index++;
                                if (index == pCount)
                                {
                                    break;
                                }

                                int skipCount = 0;
                                int num = _cacheList2[index];
                                foreach (PredictiveSuggestion suggestion in item.Suggestions)
                                {
                                    string sugText = suggestion.SuggestionText ?? string.Empty;
                                    if (_cachedHistorySet?.Contains(sugText) == true)
                                    {
                                        // Skip the prediction result that is exactly the same as one of the history results.
                                        skipCount++;
                                        continue;
                                    }

                                    int matchIndex = sugText.IndexOf(_inputText, comparison);
                                    _listItems.Add(new SuggestionEntry(item.Name, item.Id, item.Session, sugText, suggestion.ToolTip, matchIndex));

                                    if (--num == 0)
                                    {
                                        // Break after we've added the desired number of prediction results.
                                        break;
                                    }
                                }

                                // Get the number of prediction results that were actually put in the list after filtering out the duplicate ones.
                                int count = _cacheList2[index] - num;
                                if (count > 0)
                                {
                                    // If we had at least one source, we take the end index of the last source in the list.
                                    int prevEndIndex = _sources.Count > 0 ? _sources[_sources.Count - 1].EndIndex : -1;
                                    int endIndex = _listItems.Count - 1;
                                    _sources.Add(new SourceInfo(_listItems[endIndex].Source, endIndex, prevEndIndex));

                                    if (item.Session.HasValue && count > 0)
                                    {
                                        // Send feedback only if the mini-session id is specified and we truely have its results in the list to be rendered.
                                        // When the mini-session id is not specified, we consider the predictor doesn't accept feedback.
                                        //
                                        // NOTE: when any duplicate results were skipped, the 'count' passed in here won't be accurate as it still includes
                                        // those skipped ones. This is due to the limitation of the 'OnSuggestionDisplayed' interface method, which didn't
                                        // assume any prediction results from a predictor could be filtered out at the initial design time. We will have to
                                        // change the predictor interface to pass in accurate information, such as:
                                        //   void OnSuggestionDisplayed(Guid predictorId, uint session, int countOrIndex, int[] skippedIndices)
                                        //
                                        // However, an interface change has huge impacts. At least, a newer version of PSReadLine will stop working on the
                                        // existing PowerShell 7+ versions. For this particular issue, the chance that it could happen is low and the impact
                                        // of the inaccurate feedback is also low, so we should delay this interface change until another highly-demanded
                                        // change to the interface is required in future (e.g. changes related to supporting OpenAI models).
                                        _singleton._mockableMethods.OnSuggestionDisplayed(item.Id, item.Session.Value, count + skipCount);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _cacheList1.Clear();
                        _cacheList2.Clear();
                        _cachedHistorySet?.Clear();
                    }
                }

                if (_listItems?.Count > 0)
                {
                    // Initialize the view window position here.
                    _listViewTop = 0;
                    _listViewEnd = Math.Min(_listItems.Count, _maxViewHeight);
                    _listViewHeight = _listViewEnd - _listViewTop;
                    _tooltipHeight = 0;
                }
                else
                {
                    Reset();
                }
            }

            /// <summary>
            /// Generate the rendering text for the list view.
            /// </summary>
            internal override void RenderSuggestion(List<StringBuilder> consoleBufferLines, ref int currentLogicalLine)
            {
                if (_warnAboutSize || (_checkOnHeight && HeightIsTooSmall()))
                {
                    _warningPrinted = true;
                    RenderWarningLine(NextBufferLine(consoleBufferLines, ref currentLogicalLine));

                    Reset();
                    return;
                }
                else
                {
                    _warningPrinted = false;
                }

                if (_updatePending)
                {
                    _updatePending = false;
                }
                else
                {
                    AggregateSuggestions();
                }

                if (_listItems is null)
                {
                    return;
                }

                // Create the metadata line.
                RenderMetadataLine(NextBufferLine(consoleBufferLines, ref currentLogicalLine));

                if (_selectedIndex >= 0)
                {
                    // An item was selected, so update the view window accrodingly.
                    if (_renderFromSelected)
                    {
                        // Render from the selected index if there are enough items left for a page.
                        // If not, then render all remaining items plus a few from above the selected one, so as to render a full page.
                        _renderFromSelected = false;
                        int offset = _maxViewHeight - Math.Min(_listItems.Count - _selectedIndex, _maxViewHeight);
                        _listViewTop = offset > 0 ? Math.Max(0, _selectedIndex - offset) : _selectedIndex;
                        _listViewEnd = Math.Min(_listItems.Count, _listViewTop + _maxViewHeight);
                    }
                    else
                    {
                        // - if the selected item is within the current top/end, then no need to move the list view window.
                        // - if the selected item is before the current top, then move the top to the selected item.
                        // - if the selected item is after the current end, then move the end to one beyond the selected item.
                        if (_selectedIndex < _listViewTop)
                        {
                            _listViewTop = _selectedIndex;
                            _listViewEnd = Math.Min(_listItems.Count, _selectedIndex + _maxViewHeight);
                        }
                        else if (_selectedIndex >= _listViewEnd)
                        {
                            _listViewEnd = _selectedIndex + 1;
                            _listViewTop = Math.Max(0, _listViewEnd - _maxViewHeight);
                        }
                    }

                    _listViewHeight = _listViewEnd - _listViewTop;
                    _tooltipHeight = 0;
                }

                for (int i = _listViewTop; i < _listViewEnd; i++)
                {
                    bool itemSelected = i == _selectedIndex;
                    string selectionColor = itemSelected ? _singleton._options._listPredictionSelectedColor : null;
                    SuggestionEntry entry = _listItems[i];

                    NextBufferLine(consoleBufferLines, ref currentLogicalLine)
                        .Append(entry.GetListItemText(
                            _listViewWidth,
                            _inputText,
                            selectionColor));

                    if (_singleton._options.ShowToolTips && itemSelected && !string.IsNullOrWhiteSpace(entry.ToolTip))
                    {
                        _tooltipHeight = RenderTooltip(entry.ToolTip, consoleBufferLines, ref currentLogicalLine);
                    }
                }
            }

            /// <summary>
            /// Generate the rendering text for the warning message.
            /// </summary>
            private void RenderWarningLine(StringBuilder buffer)
            {
                // Add italic text effect to the highlight color.
                string highlightStyle = _singleton._options._listPredictionColor + "\x1b[3m";

                buffer.Append(highlightStyle)
                    .Append(PSReadLineResources.WindowSizeTooSmallWarning)
                    .Append(VTColorUtils.AnsiReset);
            }

            /// <summary>
            /// Calculate the height of the list when warning was displayed.
            /// </summary>
            private int GetPesudoListHeightForWarningRendering()
            {
                int bufferWidth = _singleton._console.BufferWidth;
                int lengthInCells = LengthInBufferCells(PSReadLineResources.WindowSizeTooSmallWarning);
                int pesudoListHeight = lengthInCells / bufferWidth;

                if (lengthInCells % bufferWidth == 0)
                {
                    pesudoListHeight--;
                }

                return pesudoListHeight;
            }

            /// <summary>
            /// Calculate the number of tooltip lines rendered in the list view.
            /// </summary>
            private int GetToolTipLineCountForHeightCheck()
            {
                int tooltipLineCount = 0;
                if (_singleton._options.ShowToolTips && _selectedIndex >= 0)
                {
                    // When '_selectedIndex >= 0', this is an update to the list view triggered by navigation
                    // within the list, and thus '_listItems' is guaranteed to be not null.
                    string tooltip = _listItems[_selectedIndex].ToolTip;
                    if (!string.IsNullOrWhiteSpace(tooltip))
                    {
                        tooltipLineCount = _maxTooltipHeight;
                    }
                }

                return tooltipLineCount;
            }

            /// <summary>
            /// Generate the rendering text for the metadata line.
            /// </summary>
            private void RenderMetadataLine(StringBuilder buffer)
            {
                // Add italic text effect to the highlight color.
                string highlightStyle = _singleton._options._listPredictionColor + "\x1b[3m";
                string dimmedStyle = PSConsoleReadLineOptions.DefaultInlinePredictionColor;
                string activeStyle = null;

                // Render the quick indicator.
                buffer.Append(highlightStyle)
                    .Append('<')
                    .Append(_selectedIndex > -1 ? _selectedIndex + 1 : "-")
                    .Append('/')
                    .Append(_listItems.Count)
                    .Append('>')
                    .Append(VTColorUtils.AnsiReset);

                if (_listViewWidth < 60)
                {
                    // We don't render the additional information about sources when the list view width is less than 60.
                    // Adjust the position of quick indicator a little bit in this case and call it done.
                    buffer.Insert(0, VTColorUtils.AnsiReset);
                    buffer.Insert(VTColorUtils.AnsiReset.Length, " ", count: 2);
                    return;
                }

                /// <summary>
                /// A helper function to avoid appending extra color VT sequences unnecessarily.
                /// </summary>
                static StringBuilder AppendColor(StringBuilder buffer, string colorToUse, ref string activeColor, out int nextCharPos)
                {
                    if (activeColor is null)
                    {
                        buffer.Append(colorToUse);
                    }
                    else if (activeColor != colorToUse)
                    {
                        buffer.Append(VTColorUtils.AnsiReset).Append(colorToUse);
                    }

                    activeColor = colorToUse;
                    nextCharPos = buffer.Length;
                    return buffer;
                }

                // The list view width decides how to render the source information:
                //  - when width >= 80, we render upto 3 sources,
                //  - when width >= 60, we render upto 2 sources.
                // The reason to select '80' and '60' here is because:
                //  - To render upto 3 sources, the maximum cell length that could be taken by both the total-count part and the extra-info part
                //    will be 75 (7+68), so we choose '80' as the minimal requirement for rendering 3 sources.
                //  - To render upto 2 sources, the maximum cell length that could be taken by both the total-count part and the extra-info part
                //    will be 55 (7+48), so we choose '60' as the minimal requirement for rendering 2 sources.
                int maxSourceCount = _listViewWidth >= 80 ? 3 : 2;
                int charPosition = buffer.Length;
                int totalCountPartLength = buffer.Length - highlightStyle.Length - VTColorUtils.AnsiReset.Length;
                int additionalPartLength = 0;

                int selected = -1;
                int startFrom = 0;

                // If a list item was selected, calculate which source the list item belongs to and which source
                // to start render for the additional information part.
                if (_selectedIndex > -1)
                {
                    for (int i = 0; i < _sources.Count; i++)
                    {
                        if (_selectedIndex <= _sources[i].EndIndex)
                        {
                            selected = i;
                            break;
                        }
                    }

                    if (selected == 0)
                    {
                        startFrom = 0;
                    }
                    else if (selected == _sources.Count - 1)
                    {
                        startFrom = Math.Max(0, selected - (maxSourceCount - 1));
                    }
                    else
                    {
                        startFrom = maxSourceCount == 3 ? selected - 1 : selected;
                    }
                }

                // Start the extra information about the sources -- add the opening arrow bracket.
                AppendColor(buffer, dimmedStyle, ref activeStyle, out _).Append('<');
                additionalPartLength++;

                // Add the prefix, continue to use dimmed color.
                if (startFrom > 0)
                {
                    buffer.Append(SuggestionEntry.Ellipsis).Append(' ');
                    additionalPartLength += 2;
                }

                // Add the sources.
                for (int i = 0; i < maxSourceCount; i++)
                {
                    int index = startFrom + i;
                    if (index == _sources.Count)
                    {
                        break;
                    }

                    if (i > 0)
                    {
                        // Add the separator.
                        buffer.Append(' ');
                        additionalPartLength++;
                    }

                    int nextCharPos;
                    SourceInfo info = _sources[index];
                    if (selected == index)
                    {
                        AppendColor(buffer, highlightStyle, ref activeStyle, out nextCharPos)
                            .Append(info.SourceName)
                            .Append('(')
                            .Append(_selectedIndex - info.PrevSourceEndIndex)
                            .Append('/')
                            .Append(info.ItemCount)
                            .Append(')');
                    }
                    else
                    {
                        AppendColor(buffer, dimmedStyle, ref activeStyle, out nextCharPos)
                            .Append(info.SourceName)
                            .Append('(')
                            .Append(info.ItemCount)
                            .Append(')');
                    }

                    // Need to take into account multi-cell characters when calculating length.
                    additionalPartLength += LengthInBufferCells(buffer, nextCharPos, buffer.Length);
                }

                // Add the suffix.
                if (startFrom + maxSourceCount < _sources.Count)
                {
                    AppendColor(buffer, dimmedStyle, ref activeStyle, out _)
                        .Append(' ')
                        .Append(SuggestionEntry.Ellipsis);
                    additionalPartLength += 2;
                }

                // Add the closing arrow bracket.
                AppendColor(buffer, dimmedStyle, ref activeStyle, out _)
                    .Append('>')
                    .Append(VTColorUtils.AnsiReset);
                additionalPartLength++;

                // Lastly, insert the padding spaces.
                int padding = _listViewWidth - additionalPartLength - totalCountPartLength;
                buffer.Insert(charPosition, " ", padding);
            }

            /// <summary>
            /// Generate the rendering text for the tooltip.
            /// </summary>
            private int RenderTooltip(string tooltip, List<StringBuilder> consoleBufferLines, ref int currentLogicalLine)
            {
                const int LengthOfLeadingPart = 6;
                const string IndicatorSymbol = ">>";
                const string MsgForViewAll = "(<F4> to view all)";
                const string MoreTextIndicator1 = " \u2026 ";
                const string MoreTextIndicator2 = "\u2026 ";
                const string BoldDimItalicStyle = "\x1b[1;2;3m";

                bool first = true;
                int newlineIndex = -1;
                int cellCount = 0;
                int start, end;

                StringBuilder buff = null;
                bool moreToCome = false;
                int windowWidth = _singleton._console.BufferWidth;
                int linesLeft = _maxTooltipHeight;

                string tooltipStyle = _singleton._options._listPredictionTooltipColor;
                if (tooltipStyle != PSConsoleReadLineOptions.DefaultInlinePredictionColor)
                {
                    tooltipStyle += BoldDimItalicStyle;
                }

                do
                {
                    int startIndex = newlineIndex + 1;

                    // This may happen when the tooltip ends with a newline character.
                    if (startIndex == tooltip.Length)
                    {
                        break;
                    }

                    // Get the range of the current non-whitespace substring line.
                    newlineIndex = tooltip.IndexOf('\n', startIndex);
                    (start, end) = TrimSubstringInPlace(tooltip, startIndex, newlineIndex is -1 ? tooltip.Length - 1 : newlineIndex);

                    // This may happen when the current substring contains whitespace characters only.
                    if (start is -1)
                    {
                        if (newlineIndex is -1)
                        {
                            // If we have reached the end, then we are done.
                            break;
                        }

                        // Otherwise, we need to continue processing the next substring line.
                        continue;
                    }

                    if (linesLeft is 0)
                    {
                        // More non-empty substring lines, but no more space for rendering.
                        moreToCome = true;
                        break;
                    }

                    if (buff is not null)
                    {
                        // Append reset for the previous substring line.
                        buff.Append(VTColorUtils.AnsiReset);
                    }

                    // Create a new buffer line for the current substring line.
                    linesLeft--;
                    buff = NextBufferLine(consoleBufferLines, ref currentLogicalLine);

                    if (first)
                    {
                        first = false;
                        buff.Append(tooltipStyle)
                            .Append(' ', 3)
                            .Append(IndicatorSymbol)
                            .Append(' ');
                    }
                    else
                    {
                        buff.Append(tooltipStyle)
                            .Append(' ', LengthOfLeadingPart);
                    }

                    cellCount = LengthOfLeadingPart;
                    for (; start <= end; start++)
                    {
                        char ch = tooltip[start];
                        int charInCells = LengthInBufferCells(ch);

                        cellCount += charInCells;
                        if (cellCount > windowWidth)
                        {
                            linesLeft--;
                            if (linesLeft is -1)
                            {
                                // More text from the current substring line, but no more space for rendering.
                                moreToCome = true;
                                cellCount -= charInCells;
                                break;
                            }

                            cellCount = charInCells;
                        }

                        buff.Append(ch);
                    }
                }
                while (linesLeft >= 0 && newlineIndex >= 0);

                if (moreToCome)
                {
                    // Append the "(<F4> to view all)" at the end of the last line
                    string highlightStyle = _singleton._options._listPredictionColor + BoldDimItalicStyle;
                    int remainingCells = windowWidth - cellCount;

                    if (remainingCells >= MsgForViewAll.Length + MoreTextIndicator1.Length)
                    {
                        buff.Append(MoreTextIndicator1);
                    }
                    else
                    {
                        int length = MsgForViewAll.Length + MoreTextIndicator2.Length - remainingCells;
                        int buffIndex = buff.Length - length;

                        buff.Remove(buffIndex, length);
                        buff.Append(MoreTextIndicator2);
                    }

                    buff.Append(VTColorUtils.AnsiReset)
                        .Append(highlightStyle)
                        .Append(MsgForViewAll);
                }

                buff.Append(VTColorUtils.AnsiReset);
                return _maxTooltipHeight - (linesLeft > 0 ? linesLeft : 0);
            }

            /// <summary>
            /// Trigger the feedback about a suggestion was accepted.
            /// </summary>
            internal override void OnSuggestionAccepted()
            {
                if (!UsePlugin)
                {
                    return;
                }

                if (_listItems != null && _selectedIndex != -1)
                {
                    var item = _listItems[_selectedIndex];
                    if (item.PredictorSession.HasValue)
                    {
                        // Send feedback only if the mini-session id is specified.
                        // When it's not specified, we consider the predictor doesn't accept feedback.
                        _singleton._mockableMethods.OnSuggestionAccepted(item.PredictorId, item.PredictorSession.Value, item.SuggestionText);
                    }
                }
            }

            /// <summary>
            /// Clear the list view.
            /// </summary>
            internal override void Clear(bool cursorAtEol)
            {
                if (_listItems == null && !_warningPrinted)
                {
                    return;
                }

                int listHeight = _warningPrinted
                    ? GetPesudoListHeightForWarningRendering()
                    : _listViewHeight + _tooltipHeight;

                int top = cursorAtEol
                    ? _singleton._console.CursorTop
                    : _singleton.EndOfBufferPosition().Y;

                _warningPrinted = false;
                _singleton.WriteBlankLines(top + 1, listHeight + 1 /* plus 1 to include the metadata line */);
                Reset();
            }

            /// <summary>
            /// Reset all the list view states.
            /// </summary>
            internal override void Reset()
            {
                base.Reset();

                _sources = null;
                _listItems = null;
                _maxViewHeight = _maxTooltipHeight = -1;
                _listViewWidth = _listViewHeight = _tooltipHeight = -1;
                _listViewTop = _listViewEnd = _selectedIndex = -1;
                _warnAboutSize = _checkOnHeight = _updatePending = _renderFromSelected = false;
            }

            /// <summary>
            /// Update the index of the selected item based on <paramref name="move"/>.
            /// </summary>
            /// <param name="move"></param>
            internal void UpdateListSelection(int move)
            {
                // While moving around the list, we want to go back to the original input when we move one down
                // after the last item, or move one up before the first item in the list.
                // So, we can imagine a virtual list constructed by inserting the original input at the index 0
                // of the real list.
                int virtualItemIndex = _selectedIndex + 1;
                int virtualItemCount = _listItems.Count + 1;

                _updatePending = true;
                virtualItemIndex += move;

                if (virtualItemIndex >= 0 && virtualItemIndex < virtualItemCount)
                {
                    _selectedIndex = virtualItemIndex - 1;
                }
                else if (virtualItemIndex >= virtualItemCount)
                {
                    _selectedIndex = virtualItemIndex % virtualItemCount - 1;
                }
                else
                {
                    _selectedIndex = virtualItemIndex % virtualItemCount + virtualItemCount - 1;
                }
            }

            /// <summary>
            /// Page up/down within the list view.
            /// Update the index of the selected item based on <paramref name="pageUp"/> and <paramref name="num"/>.
            /// </summary>
            internal bool UpdateListByPaging(bool pageUp, int num)
            {
                if (_selectedIndex == -1)
                {
                    return false;
                }

                int oldSelectedIndex = _selectedIndex;
                int lastItemIndex = _listItems.Count - 1;

                for (int i = 0; i < num; i++)
                {
                    if (pageUp)
                    {
                        if (_selectedIndex == 0)
                        {
                            break;
                        }

                        // Do one page up.
                        _selectedIndex = _selectedIndex == _listViewEnd - 1
                            ? _listViewTop
                            : Math.Max(0, _selectedIndex - (_maxViewHeight - 1));
                    }
                    else
                    {
                        if (_selectedIndex == lastItemIndex)
                        {
                            break;
                        }

                        // Do one page down.
                        _selectedIndex = _selectedIndex == _listViewTop
                            ? _listViewEnd - 1
                            : Math.Min(lastItemIndex, _selectedIndex + (_maxViewHeight - 1));
                    }
                }

                if (_selectedIndex != oldSelectedIndex)
                {
                    // The selected item is changed, so we need to update the rendering.
                    _updatePending = true;
                    return true;
                }

                return false;
            }

            /// <summary>
            /// Loop up/down through the sources rendered in the list view.
            /// Update the index of the selected item based on <paramref name="jumpUp"/> and <paramref name="num"/>.
            /// </summary>
            internal bool UpdateListByLoopingSources(bool jumpUp, int num)
            {
                if (_selectedIndex == -1)
                {
                    return false;
                }

                int selectedSource = -1;
                for (int i = 0; i < _sources.Count; i++)
                {
                    if (_selectedIndex <= _sources[i].EndIndex)
                    {
                        selectedSource = i;
                        break;
                    }
                }

                int oldSelectedIndex = _selectedIndex;
                for (int i = 0; i < num; i++)
                {
                    if (jumpUp)
                    {
                        _selectedIndex = selectedSource == 0
                            ? _sources[_sources.Count - 1].PrevSourceEndIndex + 1
                            : _sources[selectedSource - 1].PrevSourceEndIndex + 1;
                    }
                    else
                    {
                        _selectedIndex = selectedSource == _sources.Count - 1
                            ? 0
                            : _sources[selectedSource].EndIndex + 1;
                    }
                }

                if (_selectedIndex != oldSelectedIndex)
                {
                    // The selected item is changed, so we need to update the rendering.
                    _updatePending = true;
                    _renderFromSelected = true;
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// This type represents the inline view for prediction.
        /// </summary>
        internal static bool TryMatchMultilineHistoryLineForTest(
            string multilineEntry,
            string typedLine,
            out string matchedLine,
            out bool isExactCase)
        {
            return PredictionViewBase.TryMatchMultilineHistoryLine(multilineEntry, typedLine, out matchedLine, out isExactCase);
        }

        private class PredictionInlineView : PredictionViewBase
        {
            private Guid _predictorId;
            private uint? _predictorSession;
            private string _suggestionText;
            private string _lastInputText;
            private int _renderedLength;
            private int _renderedExtraPhysicalLines = -1;
            private bool _alreadyAccepted;
            private bool _isFallbackSuggestion;
            private bool _historySuggestionIsExactCase;
            private FallbackInlineSuggestion? _fallbackSuggestion;

            internal string SuggestionText => _suggestionText;
            internal FallbackInlineSuggestion? FallbackSuggestion => _fallbackSuggestion;

            internal PredictionInlineView(PSConsoleReadLine singleton)
                : base(singleton)
            {
            }

            internal override bool HasActiveSuggestion => _suggestionText != null;

            protected override bool IsHistorySuggestionValid(string candidateLine)
            {
                return _singleton.IsHistorySuggestionValidForCwd(candidateLine);
            }

            internal override void GetSuggestion(string userInput)
            {
                try
                {
                    _inputText = userInput;

                    string currentSugText = null;
                    bool currentSugExactCase = false;
                    var prefixComparison = (_singleton.Options.AutoCaseCorrection && _historySuggestionIsExactCase)
                        ? StringComparison.Ordinal
                        : _singleton._options.HistoryStringComparison;
                    bool needToRefresh = _suggestionText == null
                        || _isFallbackSuggestion
                        || (_singleton.Options.AutoCaseCorrection && !_historySuggestionIsExactCase && _predictorId == Guid.Empty)
                        || _suggestionText.Length <= userInput.Length
                        || _lastInputText.Length > userInput.Length
                        || !_suggestionText.StartsWith(userInput, prefixComparison);


                    // The current suggestion was from history and it still applies to the new input. However, the plugin is in use,
                    // so we may need to force refreshing in case the plugin gives more relevant suggestion for the new input. This
                    // is because we favor plugin over history in the inline view.
                    if (!needToRefresh && _predictorId == Guid.Empty && !_isFallbackSuggestion && UsePlugin)
                    {
                        // We generally want to force refreshing in this case, with only one exception -- the user accepted the next
                        // word from the current history suggestion. That means the user is interested in the current suggestion and
                        // thus we should keep on using.
                        needToRefresh = !_alreadyAccepted;
                        _alreadyAccepted = false;

                        // We can reuse the current suggestion text for history to avoid an unnecessary search.
                        currentSugText = _suggestionText;
                        currentSugExactCase = _historySuggestionIsExactCase;
                    }

                    if (needToRefresh)
                    {
                        _alreadyAccepted = false;
                        _isFallbackSuggestion = false;
                        _historySuggestionIsExactCase = false;
                        _fallbackSuggestion = null;
                        _suggestionText = null;
                        _lastInputText = userInput;

                        if (UsePlugin && userInput.IndexOf('\n') == -1)
                        {
                            PredictInput();
                        }

                        string historySug = null;
                        bool historyExact = false;
                        if (UseHistory)
                        {
                            if (currentSugText != null)
                            {
                                historySug = currentSugText;
                                historyExact = currentSugExactCase;
                            }
                            else
                            {
                                historySug = GetOneHistorySuggestion(userInput, out historyExact);
                            }

                            _predictorId = Guid.Empty;
                            _predictorSession = null;
                        }

                        // Fish 5-tier priority:
                        // 1. Exact-case History -> wins immediately (skip completion fallback).
                        // 2. Exact-case Live Completion -> beats case-insensitive history.
                        // 3. Case-insensitive History -> beats smart-case / case-insensitive completion.
                        // 4-5. Smart-case / Case-insensitive Live Completion.
                        if (historySug != null && historyExact)
                        {
                            _suggestionText = historySug;
                            _historySuggestionIsExactCase = true;
                        }
                        else if (_singleton.Options.AutoCaseCorrection &&
                                 _singleton.TryGetFallbackInlineSuggestion(userInput, out var fallback))
                        {
                            if (fallback.IsExactCase(userInput) || historySug == null)
                            {
                                _suggestionText = fallback.DisplayText;
                                _fallbackSuggestion = fallback;
                                _isFallbackSuggestion = true;
                            }
                            else
                            {
                                _suggestionText = historySug;
                                _historySuggestionIsExactCase = false;
                            }
                        }
                        else if (historySug != null)
                        {
                            _suggestionText = historySug;
                            _historySuggestionIsExactCase = historyExact;
                        }
                    }
                }
                catch
                {
                    Reset();
                }
            }

            private void AggregateSuggestions()
            {
                var results = GetPredictionResults();
                if (results?.Count > 0)
                {
                    bool hasHistorySuggestion = _suggestionText != null
                        && !_isFallbackSuggestion
                        && _predictorId == Guid.Empty;

                    foreach (var item in results)
                    {
                        if (item.Suggestions == null || item.Suggestions.Count == 0)
                        {
                            continue;
                        }

                        bool isFallbackPlugin = item.Name != null
                            && item.Name.EndsWith(" (Fallback)", StringComparison.Ordinal);

                        if (hasHistorySuggestion && isFallbackPlugin && _historySuggestionIsExactCase)
                        {
                            continue;
                        }

                        int index = 0;
                        foreach (var sug in item.Suggestions)
                        {
                            if (sug.SuggestionText != null &&
                                sug.SuggestionText.StartsWith(_inputText, _singleton._options.HistoryStringComparison))
                            {
                                // A (Fallback) plugin can only overtake a Tier 3 case-insensitive history match
                                // if the plugin's suggestion is a Tier 2 exact-case match.
                                if (hasHistorySuggestion && isFallbackPlugin &&
                                    !sug.SuggestionText.StartsWith(_inputText, StringComparison.Ordinal))
                                {
                                    index++;
                                    continue;
                                }

                                _predictorId = item.Id;
                                _predictorSession = item.Session;
                                _suggestionText = sug.SuggestionText;
                                _isFallbackSuggestion = false;
                                _historySuggestionIsExactCase = false;
                                _fallbackSuggestion = null;

                                if (_predictorSession.HasValue)
                                {
                                    // Send feedback only if the mini-session id is specified.
                                    // When it's not specified, we consider the predictor doesn't accept feedback.
                                    _singleton._mockableMethods.OnSuggestionDisplayed(_predictorId, _predictorSession.Value, -index);
                                }

                                return;
                            }

                            index++;
                        }
                    }
                }
            }

            internal override void RenderSuggestion(List<StringBuilder> consoleBufferLines, ref int currentLogicalLine)
            {
                AggregateSuggestions();

                if (_suggestionText == null)
                {
                    Reset();
                    return;
                }

                _renderedExtraPhysicalLines = -1;
                int inputLength = _inputText.Length;
                int totalLength = _suggestionText.Length;

                if (_suggestionText.IndexOf('\n', inputLength) != -1)
                {
                    RenderMultilineSuggestion(consoleBufferLines, ref currentLogicalLine, inputLength);
                    return;
                }

                // Get the maximum buffer cells that could be available to the current command line.
                int maxBufferCells = _singleton._console.BufferHeight * _singleton._console.BufferWidth - _singleton._initialX;
                bool skipRendering = false;

                // Assuming the suggestion text contains wide characters only (1 character takes up 2 buffer cells),
                // if it still can fit in the console buffer, then we are all good; otherwise, it is possible that
                // it could not fit, and thus more calculation is needed to check if that's really the case.
                if (totalLength * 2 > maxBufferCells)
                {
                    int length = SubstringLengthByCells(_suggestionText, maxBufferCells);
                    if (length <= inputLength)
                    {
                        // Even the user input cannot fit in the console buffer without having part of it scrolled up-off the buffer.
                        // We don't attempt to render the suggestion text in this case.
                        skipRendering = true;
                    }
                    else if (length < totalLength)
                    {
                        // The whole suggestion text cannot fit in the console buffer without having part of it scrolled up off the buffer.
                        // We truncate the end part and append ellipsis.

                        // We need to truncate 4 buffer cells earlier (just to be safe), so we have enough room to add the ellipsis.
                        int lenFromEnd = SubstringLengthByCellsFromEnd(_suggestionText, length - 1, countOfCells: 4);
                        totalLength = length - lenFromEnd;
                        if (totalLength <= inputLength)
                        {
                            // No suggestion left after truncation, so no need to render.
                            skipRendering = true;
                        }
                    }
                }

                if (skipRendering)
                {
                    _renderedLength = 0;
                    return;
                }

                _renderedLength = totalLength;
                StringBuilder currentLineBuffer = consoleBufferLines[currentLogicalLine];

                currentLineBuffer
                    .Append(VTColorUtils.AnsiReset)
                    .Append(_singleton._options._inlinePredictionColor)
                    .Append(_suggestionText, inputLength, _renderedLength - inputLength);

                if (_renderedLength < _suggestionText.Length)
                {
                    currentLineBuffer.Append("...");
                }

                currentLineBuffer.Append(VTColorUtils.AnsiReset);
            }

            private void RenderMultilineSuggestion(
                List<StringBuilder> consoleBufferLines,
                ref int currentLogicalLine,
                int inputLength)
            {
                IConsole console = _singleton._console;
                int bufferWidth = console.BufferWidth;
                int bufferHeight = console.BufferHeight;
                if (bufferWidth <= 0 || bufferHeight <= 0 || _singleton._initialY < 0)
                {
                    _renderedLength = 0;
                    _renderedExtraPhysicalLines = -1;
                    return;
                }

                int inputPhysicalLines = 0;
                int x = 0;
                int lenLastPhysicalLine = 0;
                for (int i = 0; i <= currentLogicalLine; i++)
                {
                    int startX = i == 0 ? _singleton._initialX : 0;
                    MeasureBufferLine(consoleBufferLines[i], startX, bufferWidth, out int lineRows, out x, out lenLastPhysicalLine);
                    inputPhysicalLines += lineRows;
                }

                if (inputPhysicalLines > bufferHeight)
                {
                    _renderedLength = 0;
                    _renderedExtraPhysicalLines = -1;
                    return;
                }

                int maxTotalPhysicalLines = bufferHeight;
                int usedPhysicalLines = inputPhysicalLines;
                int extraPhysicalLines = 0;
                string predColor = _singleton._options._inlinePredictionColor;
                string contPrompt = _singleton.Options.ContinuationPrompt ?? string.Empty;
                bool renderedAnything = false;

                int pos = inputLength;
                int totalLen = _suggestionText.Length;
                bool isFirstSegment = true;

                while (pos <= totalLen)
                {
                    int nl = pos < totalLen ? _suggestionText.IndexOf('\n', pos) : -1;
                    int segEnd = nl >= 0 ? nl : totalLen;
                    int segLen = segEnd - pos;
                    if (segLen > 0 && _suggestionText[pos + segLen - 1] == '\r')
                    {
                        segLen--;
                    }

                    bool hasMoreSegments = nl >= 0;

                    if (isFirstSegment)
                    {
                        isFirstSegment = false;
                        if (segLen > 0 || (hasMoreSegments && usedPhysicalLines >= maxTotalPhysicalLines))
                        {
                            StringBuilder lineBuf = consoleBufferLines[currentLogicalLine];
                            if (TryAppendMultilineSegment(
                                lineBuf,
                                _suggestionText,
                                pos,
                                segLen,
                                predColor,
                                bufferWidth,
                                maxTotalPhysicalLines,
                                hasMoreSegments,
                                ref x,
                                ref lenLastPhysicalLine,
                                ref usedPhysicalLines,
                                ref extraPhysicalLines,
                                out bool truncated))
                            {
                                renderedAnything = true;
                            }

                            if (truncated)
                            {
                                break;
                            }
                        }
                    }
                    else
                    {
                        if (usedPhysicalLines + 1 > maxTotalPhysicalLines)
                        {
                            break;
                        }

                        // Pre-measure continuation prompt on the new logical line to verify it fits.
                        int newX = 0;
                        int newLenLast = 0;
                        int newRows = usedPhysicalLines + 1;
                        for (int ci = 0; ci < contPrompt.Length; ci++)
                        {
                            StepDisplayChar(contPrompt[ci], bufferWidth, ref newX, ref newLenLast, ref newRows);
                        }

                        if (newRows > maxTotalPhysicalLines)
                        {
                            break;
                        }

                        StringBuilder nextBuf = NextBufferLine(consoleBufferLines, ref currentLogicalLine);
                        extraPhysicalLines += newRows - usedPhysicalLines;
                        usedPhysicalLines = newRows;
                        x = newX;
                        lenLastPhysicalLine = newLenLast;

                        if (contPrompt.Length > 0)
                        {
                            nextBuf.Append(VTColorUtils.AnsiReset)
                                   .Append(predColor)
                                   .Append(contPrompt)
                                   .Append(VTColorUtils.AnsiReset);
                            renderedAnything = true;
                        }

                        if (segLen > 0 || (hasMoreSegments && usedPhysicalLines >= maxTotalPhysicalLines))
                        {
                            if (TryAppendMultilineSegment(
                                nextBuf,
                                _suggestionText,
                                pos,
                                segLen,
                                predColor,
                                bufferWidth,
                                maxTotalPhysicalLines,
                                hasMoreSegments,
                                ref x,
                                ref lenLastPhysicalLine,
                                ref usedPhysicalLines,
                                ref extraPhysicalLines,
                                out bool truncated))
                            {
                                renderedAnything = true;
                            }

                            if (truncated)
                            {
                                break;
                            }
                        }
                    }

                    if (!hasMoreSegments)
                    {
                        break;
                    }

                    pos = nl + 1;
                }

                if (renderedAnything)
                {
                    _renderedLength = totalLen;
                    _renderedExtraPhysicalLines = extraPhysicalLines;
                }
                else
                {
                    _renderedLength = 0;
                    _renderedExtraPhysicalLines = -1;
                }
            }

            private static void MeasureBufferLine(
                StringBuilder line,
                int startX,
                int bufferWidth,
                out int physicalLines,
                out int x,
                out int lenLastPhysicalLine)
            {
                x = startX;
                physicalLines = 1;
                lenLastPhysicalLine = 0;

                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c == 0x1b && (i + 1) < line.Length && line[i + 1] == '[')
                    {
                        i += 2;
                        while (i < line.Length && line[i] != 'm')
                        {
                            i++;
                        }
                        continue;
                    }

                    StepDisplayChar(c, bufferWidth, ref x, ref lenLastPhysicalLine, ref physicalLines);
                }
            }

            private static void StepDisplayChar(
                char c,
                int bufferWidth,
                ref int x,
                ref int lenLastPhysicalLine,
                ref int rows)
            {
                int size = LengthInBufferCells(c);
                if (x == 0 && lenLastPhysicalLine > 0)
                {
                    rows++;
                    lenLastPhysicalLine = 0;
                }

                x += size;
                lenLastPhysicalLine += size;

                if (x == bufferWidth)
                {
                    x = 0;
                }
                else if (x > bufferWidth)
                {
                    x = size;
                    rows++;
                    lenLastPhysicalLine = size;
                }
            }

            private static void StepSuggestionChar(
                char c,
                int bufferWidth,
                ref int x,
                ref int lenLastPhysicalLine,
                ref int rows)
            {
                if (c == '\r')
                {
                    return;
                }

                if (char.IsControl(c))
                {
                    StepDisplayChar('^', bufferWidth, ref x, ref lenLastPhysicalLine, ref rows);
                    StepDisplayChar((char)('@' + c), bufferWidth, ref x, ref lenLastPhysicalLine, ref rows);
                }
                else
                {
                    StepDisplayChar(c, bufferWidth, ref x, ref lenLastPhysicalLine, ref rows);
                }
            }

            private static void AppendSuggestionSlice(StringBuilder sb, string text, int start, int length)
            {
                for (int i = 0; i < length; i++)
                {
                    char c = text[start + i];
                    if (c == '\r')
                    {
                        continue;
                    }

                    if (char.IsControl(c))
                    {
                        sb.Append('^').Append((char)('@' + c));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
            }

            private static bool TryAppendMultilineSegment(
                StringBuilder targetBuf,
                string text,
                int segStart,
                int segLen,
                string predColor,
                int bufferWidth,
                int maxTotalPhysicalLines,
                bool hasMoreSegments,
                ref int x,
                ref int lenLastPhysicalLine,
                ref int usedPhysicalLines,
                ref int extraPhysicalLines,
                out bool truncated)
            {
                truncated = false;

                // Fast path: check whether the whole segment fits without needing ellipsis.
                int simX = x;
                int simLenLast = lenLastPhysicalLine;
                int simRows = usedPhysicalLines;
                for (int i = 0; i < segLen; i++)
                {
                    StepSuggestionChar(text[segStart + i], bufferWidth, ref simX, ref simLenLast, ref simRows);
                    if (simRows > maxTotalPhysicalLines)
                    {
                        break;
                    }
                }

                if (simRows <= maxTotalPhysicalLines && (!hasMoreSegments || simRows < maxTotalPhysicalLines))
                {
                    if (segLen == 0)
                    {
                        return false;
                    }

                    targetBuf.Append(VTColorUtils.AnsiReset).Append(predColor);
                    AppendSuggestionSlice(targetBuf, text, segStart, segLen);
                    targetBuf.Append(VTColorUtils.AnsiReset);

                    extraPhysicalLines += simRows - usedPhysicalLines;
                    usedPhysicalLines = simRows;
                    x = simX;
                    lenLastPhysicalLine = simLenLast;
                    return true;
                }

                // Truncated path: find the longest prefix of this segment that still leaves room for "...".
                truncated = true;
                int curX = x;
                int curLenLast = lenLastPhysicalLine;
                int curRows = usedPhysicalLines;

                int bestLen = -1;
                int bestX = x;
                int bestLenLast = lenLastPhysicalLine;
                int bestRows = usedPhysicalLines;

                void CheckEllipsisFit(int prefixLen, int px, int plenLast, int prows)
                {
                    int ex = px;
                    int elenLast = plenLast;
                    int erows = prows;
                    StepDisplayChar('.', bufferWidth, ref ex, ref elenLast, ref erows);
                    StepDisplayChar('.', bufferWidth, ref ex, ref elenLast, ref erows);
                    StepDisplayChar('.', bufferWidth, ref ex, ref elenLast, ref erows);
                    if (erows <= maxTotalPhysicalLines)
                    {
                        bestLen = prefixLen;
                        bestX = ex;
                        bestLenLast = elenLast;
                        bestRows = erows;
                    }
                }

                CheckEllipsisFit(0, curX, curLenLast, curRows);
                for (int i = 0; i < segLen; i++)
                {
                    StepSuggestionChar(text[segStart + i], bufferWidth, ref curX, ref curLenLast, ref curRows);
                    if (curRows > maxTotalPhysicalLines)
                    {
                        break;
                    }

                    CheckEllipsisFit(i + 1, curX, curLenLast, curRows);
                }

                if (bestLen < 0)
                {
                    return false;
                }

                targetBuf.Append(VTColorUtils.AnsiReset).Append(predColor);
                AppendSuggestionSlice(targetBuf, text, segStart, bestLen);
                targetBuf.Append("...");
                targetBuf.Append(VTColorUtils.AnsiReset);

                extraPhysicalLines += bestRows - usedPhysicalLines;
                usedPhysicalLines = bestRows;
                x = bestX;
                lenLastPhysicalLine = bestLenLast;
                return true;
            }

            internal override void OnSuggestionAccepted()
            {
                if (_alreadyAccepted)
                {
                    return;
                }

                _alreadyAccepted = true;
                if (_suggestionText != null && _predictorSession.HasValue)
                {
                    // Send feedback only if the mini-session id is specified.
                    // When it's not specified, we consider the predictor doesn't accept feedback.
                    _singleton._mockableMethods.OnSuggestionAccepted(_predictorId, _predictorSession.Value, _suggestionText);
                }
            }

            internal override void Clear(bool cursorAtEol)
            {
                if (_suggestionText == null)
                {
                    return;
                }

                if (_renderedLength > 0)
                {
                    // Clear the suggestion only if we actually rendered it.
                    int left, top;
                    int inputLen = _inputText.Length;
                    IConsole console = _singleton._console;

                    if (cursorAtEol)
                    {
                        left = console.CursorLeft;
                        top = console.CursorTop;
                        console.BlankRestOfLine();
                    }
                    else
                    {
                        Point bufferEndPoint = _singleton.ConvertOffsetToPoint(inputLen);
                        left = bufferEndPoint.X;
                        top = bufferEndPoint.Y;
                        _singleton.WriteBlankRestOfLine(left, top);
                    }

                    if (_renderedExtraPhysicalLines >= 0)
                    {
                        int maxCount = console.BufferHeight - (top + 1);
                        int count = Math.Min(_renderedExtraPhysicalLines, maxCount);
                        if (count > 0)
                        {
                            _singleton.WriteBlankLines(top + 1, count);
                        }
                    }
                    else
                    {
                        int bufferWidth = console.BufferWidth;
                        int columns = LengthInBufferCells(_suggestionText, inputLen, _renderedLength);

                        int remainingLenInCells = bufferWidth - left;
                        columns -= remainingLenInCells;
                        if (columns > 0)
                        {
                            int extra = columns % bufferWidth > 0 ? 1 : 0;
                            int count = columns / bufferWidth + extra;
                            _singleton.WriteBlankLines(top + 1, count);
                        }
                    }
                }

                Reset();
            }

            internal override void Reset()
            {
                base.Reset();
                _suggestionText = _lastInputText = null;
                _predictorId = Guid.Empty;
                _predictorSession = null;
                _alreadyAccepted = false;
                _isFallbackSuggestion = false;
                _historySuggestionIsExactCase = false;
                _fallbackSuggestion = null;
                _renderedLength = 0;
                _renderedExtraPhysicalLines = -1;
            }

            /// <summary>
            /// Perform forward lookup to find the ending index of the next word in the suggestion text.
            /// </summary>
            internal int FindForwardSuggestionWordPoint(int currentIndex, string wordDelimiters)
            {
                System.Diagnostics.Debug.Assert(
                    _suggestionText != null && _suggestionText.Length > _singleton._buffer.Length,
                    "Caller needs to make sure the suggestion text exist.");

                if (currentIndex >= _suggestionText.Length)
                {
                    return _suggestionText.Length;
                }

                int i = currentIndex;
                if (!Character.IsInWord(_suggestionText[i], wordDelimiters))
                {
                    // Scan to end of current non-word region
                    while (++i < _suggestionText.Length)
                    {
                        if (Character.IsInWord(_suggestionText[i], wordDelimiters))
                        {
                            break;
                        }
                    }
                }

                if (i < _suggestionText.Length)
                {
                    while (++i < _suggestionText.Length)
                    {
                        if (!Character.IsInWord(_suggestionText[i], wordDelimiters))
                        {
                            if (_suggestionText[i] == ' ')
                            {
                                // If the end of this suggestion word is a space, then we consider the word
                                // is complete and include the space in the accepted suggestion word.
                                i++;
                            }

                            break;
                        }
                    }
                }

                return i;
            }
        }
    }
}
