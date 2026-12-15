/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using System.Management.Automation.Language;
using System.Runtime.InteropServices;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private const int AutoCaseMaxCachedDirs = 32;
        private const int AutoCaseMaxDirEntries = 512;
        private static readonly long AutoCaseDirCacheTtlTicks = TimeSpan.FromSeconds(2).Ticks;
        private static readonly char[] s_autoCaseInvalidPathChars = { '*', '?', '<', '>', '"', '|', '\0', '\r', '\n' };

        private sealed class AutoCaseDirCacheEntry
        {
            public string[] SortedNames;
            public bool TooLarge;
            public long ExpiresAtTicks;
        }

        private readonly Dictionary<string, AutoCaseDirCacheEntry> _autoCaseDirCache =
            new Dictionary<string, AutoCaseDirCacheEntry>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);

        private bool _hasVisualAutoCaseOverride;
        private bool _suppressVisualAutoCase;

        private void ResetAutoCaseState()
        {
            _hasVisualAutoCaseOverride = false;
            _suppressVisualAutoCase = false;
            _autoCaseDirCache.Clear();
        }

        /// <summary>
        /// Computes the display text for rendering by overlaying Fish-style visual casing onto
        /// the typed buffer without mutating <see cref="_buffer"/>. The returned string always has
        /// the exact same length as <paramref name="text"/> so cursor and token offsets never shift.
        /// </summary>
        private string GetDisplayTextWithAutoCase(string text)
        {
            _hasVisualAutoCaseOverride = false;

            if (!Options.AutoCaseCorrection ||
                _suppressVisualAutoCase ||
                string.IsNullOrEmpty(text) ||
                _tokens == null ||
                _ast == null)
            {
                return text;
            }

            // 1. If an inline prediction is active and starts with the typed text case-insensitively,
            // overlay the prediction's prefix casing so the typed prefix and dimmed suffix match
            // (e.g. `Get-` + dimmed `PSDrive` instead of `get-` + dimmed `PSDrive`).
            if (_prediction.ActiveView is PredictionInlineView inlineView && inlineView.HasActiveSuggestion)
            {
                string suggestion = inlineView.SuggestionText;
                if (!string.IsNullOrEmpty(suggestion) &&
                    suggestion.Length > text.Length &&
                    suggestion.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                {
                    if (!suggestion.StartsWith(text, StringComparison.Ordinal))
                    {
                        _hasVisualAutoCaseOverride = true;
                        return suggestion.Substring(0, text.Length);
                    }

                    // Keep typed text consistent with an already-matching inline prediction suffix.
                    return text;
                }
            }

            // 2. Otherwise overlay case-sensitive LCP casing for the active command or path token.
            char[] displayChars = null;
            string currentDirectory = null;
            bool resolvedCwd = false;

            foreach (var node in _ast.FindAll(static n => n is CommandAst, searchNestedScriptBlocks: true))
            {
                var cmdAst = (CommandAst)node;
                var elements = cmdAst.CommandElements;
                if (elements == null || elements.Count == 0)
                {
                    continue;
                }

                // Command name token (element 0).
                if (elements[0] is StringConstantExpressionAst cmdNameAst &&
                    cmdNameAst.StringConstantType == StringConstantType.BareWord)
                {
                    int start = cmdNameAst.Extent.StartOffset;
                    int end = cmdNameAst.Extent.EndOffset;
                    if (start >= 0 && end <= text.Length && end > start &&
                        _current >= start && _current <= end)
                    {
                        string tokenText = text.Substring(start, end - start);
                        string cased = null;
                        if (CommandValidator.IsFileSystemPathCommand(tokenText))
                        {
                            if (!resolvedCwd)
                            {
                                currentDirectory = GetLocalFileSystemDirectoryForAutoCase();
                                resolvedCwd = true;
                            }
                            cased = TryGetVisualPathCasing(tokenText, currentDirectory);
                        }
                        else if (_commandValidator != null)
                        {
                            cased = _commandValidator.TryGetVisualCommandCasing(tokenText, _engineIntrinsics);
                        }

                        ApplyVisualCasingSpan(text, start, cased, ref displayChars);
                    }
                }

                // Bare path argument token currently under/before cursor.
                for (int i = 1; i < elements.Count; i++)
                {
                    if (elements[i] is not StringConstantExpressionAst argAst ||
                        argAst.StringConstantType != StringConstantType.BareWord)
                    {
                        continue;
                    }

                    int start = argAst.Extent.StartOffset;
                    int end = argAst.Extent.EndOffset;
                    if (start < 0 || end > text.Length || end <= start)
                    {
                        continue;
                    }

                    if (_current < start || _current > end)
                    {
                        continue;
                    }

                    string tokenText = text.Substring(start, end - start);
                    if (tokenText.Length == 0 ||
                        tokenText[0] == '-' ||
                        tokenText.IndexOfAny(s_autoCaseInvalidPathChars) >= 0)
                    {
                        continue;
                    }

                    if (!resolvedCwd)
                    {
                        currentDirectory = GetLocalFileSystemDirectoryForAutoCase();
                        resolvedCwd = true;
                    }

                    string cased = TryGetVisualPathCasing(tokenText, currentDirectory);
                    ApplyVisualCasingSpan(text, start, cased, ref displayChars);
                }
            }

            if (displayChars != null)
            {
                _hasVisualAutoCaseOverride = true;
                return new string(displayChars);
            }

            return text;
        }

        private static void ApplyVisualCasingSpan(string originalText, int start, string casedSpan, ref char[] displayChars)
        {
            if (string.IsNullOrEmpty(casedSpan) || start + casedSpan.Length > originalText.Length)
            {
                return;
            }

            bool differs = false;
            for (int i = 0; i < casedSpan.Length; i++)
            {
                if (originalText[start + i] != casedSpan[i])
                {
                    differs = true;
                    break;
                }
            }

            if (!differs)
            {
                return;
            }

            displayChars ??= originalText.ToCharArray();
            casedSpan.CopyTo(0, displayChars, start, casedSpan.Length);
        }

        private string GetLocalFileSystemDirectoryForAutoCase()
        {
            if (_engineIntrinsics == null || _mockableMethods.RunspaceIsRemote(_runspace))
            {
                return null;
            }

            return CommandValidator.TryGetCurrentFileSystemDirectory(_engineIntrinsics);
        }

        /// <summary>
        /// When typing a command terminator (<c>' '</c>, <c>'|'</c>, <c>';'</c>) immediately after
        /// a completed bare PowerShell command name, commits the canonical command casing (e.g.
        /// <c>get-psdrive</c> -&gt; <c>Get-PSDrive</c>) together with the delimiter in one undoable
        /// edit group.
        /// </summary>
        private bool TryCommitCommandAutoCaseAndInsert(char keyChar)
        {
            if (!Options.AutoCaseCorrection ||
                (keyChar != ' ' && keyChar != '|' && keyChar != ';') ||
                IsUnbracketedPasteBurst() ||
                _commandValidator == null ||
                _buffer.Length == 0 ||
                _current <= 0)
            {
                return false;
            }

            string text = ParseInput();
            if (_ast == null || string.IsNullOrEmpty(text))
            {
                return false;
            }

            int tokenStart = -1;
            int tokenLen = 0;
            string canonicalName = null;

            foreach (var node in _ast.FindAll(static n => n is CommandAst, searchNestedScriptBlocks: true))
            {
                var cmdAst = (CommandAst)node;
                if (cmdAst.CommandElements == null || cmdAst.CommandElements.Count == 0)
                {
                    continue;
                }

                if (cmdAst.CommandElements[0] is not StringConstantExpressionAst cmdNameAst ||
                    cmdNameAst.StringConstantType != StringConstantType.BareWord)
                {
                    continue;
                }

                if (cmdNameAst.Extent.EndOffset != _current)
                {
                    continue;
                }

                int start = cmdNameAst.Extent.StartOffset;
                int len = cmdNameAst.Extent.EndOffset - start;
                if (start < 0 || len <= 0 || start + len > text.Length)
                {
                    continue;
                }

                string typed = text.Substring(start, len);
                if (_commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolved))
                {
                    tokenStart = start;
                    tokenLen = len;
                    canonicalName = resolved;
                }

                break;
            }

            if (canonicalName == null)
            {
                return false;
            }

            bool useEditGroup = _editGroupStart == -1;
            if (useEditGroup)
            {
                StartEditGroup();
            }

            Replace(tokenStart, tokenLen, canonicalName);
            SaveEditItem(EditItemInsertChar.Create(keyChar, _current));
            _buffer.Insert(_current++, keyChar);

            if (useEditGroup)
            {
                EndEditGroup();
                Render();
            }

            return true;
        }

        /// <summary>
        /// Commits exact canonical casing for any bare PowerShell command names on the line right
        /// before accepting it, so scrollback and history preserve clean PascalCase cmdlet names.
        /// Path arguments are intentionally left untouched.
        /// </summary>
        private bool TryCommitCommandAutoCaseOnAcceptLine()
        {
            if (!Options.AutoCaseCorrection ||
                IsUnbracketedPasteBurst() ||
                _commandValidator == null ||
                _buffer.Length == 0)
            {
                return false;
            }

            string text = ParseInput();
            if (_ast == null || string.IsNullOrEmpty(text))
            {
                return false;
            }

            List<(int Start, int Length, string Replacement)> edits = null;

            foreach (var node in _ast.FindAll(static n => n is CommandAst, searchNestedScriptBlocks: true))
            {
                var cmdAst = (CommandAst)node;
                if (cmdAst.CommandElements == null || cmdAst.CommandElements.Count == 0)
                {
                    continue;
                }

                if (cmdAst.CommandElements[0] is not StringConstantExpressionAst cmdNameAst ||
                    cmdNameAst.StringConstantType != StringConstantType.BareWord)
                {
                    continue;
                }

                int start = cmdNameAst.Extent.StartOffset;
                int len = cmdNameAst.Extent.EndOffset - start;
                if (start < 0 || len <= 0 || start + len > text.Length)
                {
                    continue;
                }

                string typed = text.Substring(start, len);
                if (_commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolved))
                {
                    edits ??= new List<(int, int, string)>();
                    edits.Add((start, len, resolved));
                }
            }

            if (edits == null || edits.Count == 0)
            {
                return false;
            }

            // Apply right-to-left so earlier offsets stay valid (all replacements are same-length,
            // but right-to-left keeps edit history clean and order-independent).
            edits.Sort(static (a, b) => b.Start.CompareTo(a.Start));

            int savedCurrent = _current;
            bool useEditGroup = _editGroupStart == -1;
            if (useEditGroup)
            {
                StartEditGroup();
            }

            for (int i = 0; i < edits.Count; i++)
            {
                var edit = edits[i];
                var oldStr = _buffer.ToString(edit.Start, edit.Length);
                SaveEditItem(EditItemDelete.Create(oldStr, edit.Start));
                _buffer.Remove(edit.Start, edit.Length);
                SaveEditItem(EditItemInsertString.Create(edit.Replacement, edit.Start));
                _buffer.Insert(edit.Start, edit.Replacement);
            }

            _current = savedCurrent;
            if (useEditGroup)
            {
                EndEditGroup();
            }

            return true;
        }

        private string TryGetVisualPathCasing(string tokenText, string currentDirectory)
        {
            if (string.IsNullOrEmpty(tokenText))
            {
                return null;
            }

            return TryGetVisualPathCasingCore(tokenText, currentDirectory, GetCachedDirectoryEntries);
        }

        /// <summary>
        /// Segment-by-segment smart-case LCP path casing resolver. Pure and testable via the
        /// <paramref name="getDirEntries"/> delegate.
        /// </summary>
        internal static string TryGetVisualPathCasingCore(
            string tokenText,
            string currentDirectory,
            Func<string, string[]> getDirEntries)
        {
            if (string.IsNullOrEmpty(tokenText) || getDirEntries == null)
            {
                return null;
            }

            int pos = 0;
            int len = tokenText.Length;
            string currentDir;

            // Handle home-relative ~/ or ~\
            if (tokenText[0] == '~' && len >= 2 && (tokenText[1] == '/' || tokenText[1] == '\\'))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home))
                {
                    return null;
                }
                currentDir = home;
                pos = 2;
            }
            // Handle Windows drive root e.g. C:\ or C:/
            else if (len >= 3 && char.IsLetter(tokenText[0]) && tokenText[1] == ':' &&
                     (tokenText[2] == '\\' || tokenText[2] == '/'))
            {
                currentDir = tokenText.Substring(0, 3);
                pos = 3;
            }
            // Handle Unix root / (skip UNC // or \\)
            else if (tokenText[0] == '/' && (len == 1 || tokenText[1] != '/'))
            {
                currentDir = "/";
                pos = 1;
            }
            else if (tokenText[0] == '\\')
            {
                return null;
            }
            else
            {
                if (string.IsNullOrEmpty(currentDirectory))
                {
                    return null;
                }
                currentDir = currentDirectory;
            }

            char[] result = null;

            while (pos < len)
            {
                // Skip repeated separators without altering them.
                if (tokenText[pos] == '/' || tokenText[pos] == '\\')
                {
                    pos++;
                    continue;
                }

                int segStart = pos;
                while (pos < len && tokenText[pos] != '/' && tokenText[pos] != '\\')
                {
                    pos++;
                }

                int segLen = pos - segStart;
                bool hasTrailingSeparator = pos < len;
                string segment = tokenText.Substring(segStart, segLen);

                if (segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    try
                    {
                        var parent = Directory.GetParent(currentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (parent == null)
                        {
                            break;
                        }
                        currentDir = parent.FullName;
                    }
                    catch
                    {
                        break;
                    }
                    continue;
                }

                string[] entries = getDirEntries(currentDir);
                if (entries == null || entries.Length == 0)
                {
                    break;
                }

                if (hasTrailingSeparator)
                {
                    // Intermediate segment must resolve to a unique exact-length entry to continue walking.
                    string resolved = FindUniquePathSegmentMatch(entries, segment);
                    if (resolved == null)
                    {
                        break;
                    }

                    if (!string.Equals(resolved, segment, StringComparison.Ordinal))
                    {
                        result ??= tokenText.ToCharArray();
                        resolved.CopyTo(0, result, segStart, segLen);
                    }

                    currentDir = Path.Combine(currentDir, resolved);
                }
                else
                {
                    // Final segment: compute smart-case LCP across matching prefix entries.
                    string cased = FindCommonPathSegmentCasing(entries, segment);
                    if (cased != null && !string.Equals(cased, segment, StringComparison.Ordinal))
                    {
                        result ??= tokenText.ToCharArray();
                        cased.CopyTo(0, result, segStart, segLen);
                    }
                }
            }

            return result != null ? new string(result) : null;
        }

        private static string FindUniquePathSegmentMatch(string[] sortedEntries, string typedSegment)
        {
            int len = typedSegment.Length;
            int idx = CanonicalCommandIndex.LowerBound(sortedEntries, typedSegment);
            string match = null;
            bool smartCase = HasUppercaseChar(typedSegment);

            while (idx < sortedEntries.Length)
            {
                string candidate = sortedEntries[idx++];
                if (!candidate.StartsWith(typedSegment, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (candidate.Length != len)
                {
                    continue;
                }

                if (string.Equals(candidate, typedSegment, StringComparison.Ordinal))
                {
                    return candidate;
                }

                if (smartCase && !MatchesSmartCasePrefix(candidate, typedSegment))
                {
                    continue;
                }

                if (match != null)
                {
                    // Ambiguous case-only collision on case-sensitive filesystem (e.g. `Foo` and `FOO`).
                    return null;
                }

                match = candidate;
            }

            return match;
        }

        /// <summary>
        /// Computes the smart-case longest common prefix casing for a path segment against
        /// a sorted array of directory entry names.
        /// - If an exact-case match exists, returns <c>null</c>.
        /// - If the user typed any uppercase character, candidates must match those uppercase
        ///   positions case-sensitively (Fish smart-case, so <c>mkdir DOC</c> never maps to <c>Documents</c>).
        /// - Only re-cases character positions where all matching entries agree on exact case.
        /// </summary>
        internal static string FindCommonPathSegmentCasing(string[] sortedEntries, string typedSegment)
        {
            if (sortedEntries == null || sortedEntries.Length == 0 || string.IsNullOrEmpty(typedSegment))
            {
                return null;
            }

            int len = typedSegment.Length;
            bool smartCase = HasUppercaseChar(typedSegment);
            char[] agreed = new char[len];
            bool[] conflicted = new bool[len];
            bool anyMatch = false;

            int idx = CanonicalCommandIndex.LowerBound(sortedEntries, typedSegment);
            while (idx < sortedEntries.Length)
            {
                string candidate = sortedEntries[idx++];
                if (!candidate.StartsWith(typedSegment, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (candidate.Length == len && string.Equals(candidate, typedSegment, StringComparison.Ordinal))
                {
                    return null;
                }

                if (smartCase && !MatchesSmartCasePrefix(candidate, typedSegment))
                {
                    continue;
                }

                bool allConflicted = true;
                for (int i = 0; i < len; i++)
                {
                    char c = candidate[i];
                    if (!anyMatch)
                    {
                        agreed[i] = c;
                        allConflicted = false;
                    }
                    else if (!conflicted[i])
                    {
                        if (agreed[i] != c)
                        {
                            conflicted[i] = true;
                        }
                        else
                        {
                            allConflicted = false;
                        }
                    }
                }

                anyMatch = true;
                if (allConflicted)
                {
                    return null;
                }
            }

            if (!anyMatch)
            {
                return null;
            }

            bool changed = false;
            for (int i = 0; i < len; i++)
            {
                if (conflicted[i])
                {
                    agreed[i] = typedSegment[i];
                }
                else if (agreed[i] != typedSegment[i])
                {
                    changed = true;
                }
            }

            return changed ? new string(agreed) : null;
        }

        private static bool HasUppercaseChar(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsUpper(s[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesSmartCasePrefix(string candidate, string typed)
        {
            for (int i = 0; i < typed.Length; i++)
            {
                if (char.IsUpper(typed[i]) && candidate[i] != typed[i])
                {
                    return false;
                }
            }

            return true;
        }

        private string[] GetCachedDirectoryEntries(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath))
            {
                return null;
            }

            long now = DateTime.UtcNow.Ticks;
            if (_autoCaseDirCache.TryGetValue(dirPath, out var cached) && now < cached.ExpiresAtTicks)
            {
                return cached.TooLarge ? null : cached.SortedNames;
            }

            string[] sorted = null;
            bool tooLarge = false;

            try
            {
                if (Directory.Exists(dirPath))
                {
                    var list = new List<string>(64);
                    foreach (var fullPath in Directory.EnumerateFileSystemEntries(dirPath))
                    {
                        if (list.Count >= AutoCaseMaxDirEntries)
                        {
                            tooLarge = true;
                            break;
                        }

                        string name = Path.GetFileName(fullPath);
                        if (!string.IsNullOrEmpty(name))
                        {
                            list.Add(name);
                        }
                    }

                    if (!tooLarge && list.Count > 0)
                    {
                        sorted = list.ToArray();
                        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch
            {
                // Skip unreadable or inaccessible directories.
            }

            if (!_autoCaseDirCache.ContainsKey(dirPath) && _autoCaseDirCache.Count >= AutoCaseMaxCachedDirs)
            {
                _autoCaseDirCache.Clear();
            }

            _autoCaseDirCache[dirPath] = new AutoCaseDirCacheEntry
            {
                SortedNames = sorted,
                TooLarge = tooLarge,
                ExpiresAtTicks = now + AutoCaseDirCacheTtlTicks
            };

            return tooLarge ? null : sorted;
        }
    }
}
