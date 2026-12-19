/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Runtime.InteropServices;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private const int AutoCaseMaxCachedDirs = 32;
        private const int AutoCaseMaxDirEntries = 512;
        private const int AutoCaseMaxCachedParamCommands = 64;
        private static readonly long AutoCaseDirCacheTtlTicks = TimeSpan.FromSeconds(2).Ticks;
        private static readonly long AutoCaseParamCacheTtlTicks = TimeSpan.FromSeconds(15).Ticks;
        private static readonly char[] s_autoCaseInvalidPathChars = { '*', '?', '<', '>', '"', '|', '\0', '\r', '\n' };
        private static readonly char[] s_autoCaseQuotingChars = { ' ', '\t', '\'', '"', '`', '$', '(', ')', '{', '}', ';', '&', ',', '[', ']', '#', '@' };
        private static readonly HashSet<string> s_commonParameterNames = BuildCommonParameterNames();

        internal sealed class AutoCaseCommandParams
        {
            public CanonicalCommandIndex AllParams;
            public string[] SpecificParams;
            public string[] CommonParams;
            public Dictionary<string, string[]> StaticValues;
            public Dictionary<string, string> AliasToParam;
            public long ExpiresAtTicks;
        }

        internal readonly struct AutoCaseVarEntry
        {
            public readonly string Name;
            public readonly bool IsDirectory;

            public AutoCaseVarEntry(string name, bool isDirectory)
            {
                Name = name;
                IsDirectory = isDirectory;
            }
        }

        private readonly Dictionary<string, AutoCaseCommandParams> _autoCaseParamCache =
            new Dictionary<string, AutoCaseCommandParams>(StringComparer.OrdinalIgnoreCase);

        private AutoCaseVarEntry[] _autoCaseShellVars;
        private long _autoCaseShellVarsExpiresAtTicks;
        private AutoCaseVarEntry[] _autoCaseEnvVars;
        private long _autoCaseEnvVarsExpiresAtTicks;
        private static readonly long AutoCaseVarCacheTtlTicks = TimeSpan.FromSeconds(10).Ticks;

        private readonly Dictionary<string, bool> _historyValidationCache =
            new Dictionary<string, bool>(StringComparer.Ordinal);
        private string _historyValidationCwd;
        private const int MaxHistoryValidationCacheEntries = 128;

        private static readonly HashSet<string> s_fileReadingCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "nvim", "vim", "vi", "nano", "code", "cat", "bat", "Get-Content", "gc", "mpv",
            "ls", "ll", "la", "l", "eza", "tree", "Get-ChildItem", "gci", "Get-Item", "gi",
            "Get-ItemProperty", "gp", "rm", "Remove-Item", "ri", "del", "cp", "Copy-Item",
            "mv", "Move-Item", "less", "head", "tail", "file", "chmod", "chown", "stat",
            "du", "tar", "unzip", "7z", "open", "xdg-open", "Start-Process"
        };

        private static readonly HashSet<string> s_skipPathValidationCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "echo", "Write-Host", "Write-Output", "mkdir", "md", "New-Item", "ni", "touch",
            "exit", "return", "throw", "Start-Sleep", "sleep", "git", "jj", "rg", "grep", "fd"
        };

        private static HashSet<string> BuildCommonParameterNames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in Cmdlet.CommonParameters) set.Add(name);
            foreach (var name in Cmdlet.OptionalCommonParameters) set.Add(name);
            return set;
        }

        internal readonly struct AutoCaseDirEntry
        {
            public readonly string Name;
            public readonly bool IsDirectory;
            public readonly bool IsReparsePoint;

            public AutoCaseDirEntry(string name, bool isDirectory, bool isReparsePoint = false)
            {
                Name = name;
                IsDirectory = isDirectory;
                IsReparsePoint = isReparsePoint;
            }
        }

        private sealed class AutoCaseDirCacheEntry
        {
            public string[] SortedNames;
            public AutoCaseDirEntry[] SortedEntries;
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
            _historyValidationCache.Clear();
            _historyValidationCwd = null;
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
            // (e.g. `Get-` + dimmed `PSDrive`), UNLESS the user typed an uppercase character in the
            // final segment that disagrees with the suggestion (Fish Spec §7A: `cd downL` / `Tru`
            // snap back immediately while RightArrow still commits the full canonical suggestion).
            if (_prediction.ActiveView is PredictionInlineView inlineView && inlineView.HasActiveSuggestion)
            {
                string suggestion = inlineView.SuggestionText;
                if (!string.IsNullOrEmpty(suggestion) &&
                    suggestion.Length > text.Length &&
                    suggestion.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                {
                    if (!suggestion.StartsWith(text, StringComparison.Ordinal) &&
                        !LastSegmentHasDisagreeingUppercase(text, suggestion))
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

                // Parameter tokens (`Get-ChildItem -lit`) and bare path arguments (`cd do`) currently under/before cursor.
                string cmdName = cmdAst.GetCommandName();
                for (int i = 1; i < elements.Count; i++)
                {
                    if (elements[i] is CommandParameterAst paramAst)
                    {
                        string paramName = paramAst.ParameterName;
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            int nameStart = paramAst.Extent.StartOffset + 1;
                            int nameEnd = nameStart + paramName.Length;
                            if (nameStart >= 1 && nameEnd <= text.Length &&
                                _current >= nameStart && _current <= nameEnd)
                            {
                                var cmdParams = GetCachedCommandParameters(cmdName);
                                string casedParam = TryGetVisualParameterCasingCore(cmdParams, paramName);
                                ApplyVisualCasingSpan(text, nameStart, casedParam, ref displayChars);
                            }
                        }
                        continue;
                    }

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

                    if (IsCommandNameArgumentPosition(cmdAst, i) &&
                        !CommandValidator.IsFileSystemPathCommand(tokenText))
                    {
                        string casedCmdArg = _commandValidator?.TryGetVisualCommandCasing(tokenText, _engineIntrinsics);
                        ApplyVisualCasingSpan(text, start, casedCmdArg, ref displayChars);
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

        internal static bool LastSegmentHasDisagreeingUppercase(string typedText, string suggestion)
        {
            if (string.IsNullOrEmpty(typedText) || string.IsNullOrEmpty(suggestion))
            {
                return false;
            }

            int end = typedText.Length - 1;
            while (end >= 0 && char.IsWhiteSpace(typedText[end]))
            {
                end--;
            }

            if (end < 0)
            {
                return false;
            }

            int segStart = end;
            while (segStart > 0 &&
                   !char.IsWhiteSpace(typedText[segStart - 1]) &&
                   typedText[segStart - 1] != '/' &&
                   typedText[segStart - 1] != '\\')
            {
                segStart--;
            }

            for (int i = segStart; i <= end; i++)
            {
                if (char.IsUpper(typedText[i]) && i < suggestion.Length && typedText[i] != suggestion[i])
                {
                    return true;
                }
            }

            return false;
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
        /// When typing a command/parameter terminator (<c>' '</c>, <c>'|'</c>, <c>';'</c>, <c>':'</c>)
        /// immediately after a completed bare PowerShell command or parameter name, commits the
        /// canonical casing (e.g. <c>get-psdrive</c> -&gt; <c>Get-PSDrive</c>, <c>-recurse</c> -&gt;
        /// <c>-Recurse</c>) together with the delimiter in one undoable edit group.
        /// </summary>
        private bool TryCommitCommandAutoCaseAndInsert(char keyChar)
        {
            if (!Options.AutoCaseCorrection ||
                (keyChar != ' ' && keyChar != '|' && keyChar != ';' && keyChar != ':') ||
                IsUnbracketedPasteBurst() ||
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
                var elements = cmdAst.CommandElements;
                if (elements == null || elements.Count == 0)
                {
                    continue;
                }

                // 1. Bare PowerShell command name (only on Space / | / ;).
                if (keyChar != ':' &&
                    _commandValidator != null &&
                    elements[0] is StringConstantExpressionAst cmdNameAst &&
                    cmdNameAst.StringConstantType == StringConstantType.BareWord &&
                    cmdNameAst.Extent.EndOffset == _current)
                {
                    int start = cmdNameAst.Extent.StartOffset;
                    int len = cmdNameAst.Extent.EndOffset - start;
                    if (start >= 0 && len > 0 && start + len <= text.Length)
                    {
                        string typed = text.Substring(start, len);
                        if (_commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolved))
                        {
                            tokenStart = start;
                            tokenLen = len;
                            canonicalName = resolved;
                        }
                    }

                    break;
                }

                // 2. PowerShell cmdlet/function parameter name (`-recurse ` or `-recurse:`)
                // or command-name argument (`help get-childitem ` / `Get-Command get-psdrive `).
                string cmdName = cmdAst.GetCommandName();
                for (int i = 1; i < elements.Count; i++)
                {
                    if (elements[i] is CommandParameterAst paramAst)
                    {
                        if (paramAst.Argument != null || string.IsNullOrEmpty(paramAst.ParameterName))
                        {
                            continue;
                        }

                        int nameStart = paramAst.Extent.StartOffset + 1;
                        int nameLen = paramAst.ParameterName.Length;
                        if (nameStart + nameLen != _current || nameStart < 1 || nameStart + nameLen > text.Length)
                        {
                            continue;
                        }

                        var cmdParams = GetCachedCommandParameters(cmdName);
                        if (TryGetCanonicalParameterNameCore(cmdParams, paramAst.ParameterName, out string resolvedParam))
                        {
                            tokenStart = nameStart;
                            tokenLen = nameLen;
                            canonicalName = resolvedParam;
                        }

                        break;
                    }

                    if (keyChar != ':' &&
                        _commandValidator != null &&
                        elements[i] is StringConstantExpressionAst argAst &&
                        argAst.StringConstantType == StringConstantType.BareWord &&
                        argAst.Extent.EndOffset == _current &&
                        IsCommandNameArgumentPosition(cmdAst, i))
                    {
                        int start = argAst.Extent.StartOffset;
                        int len = argAst.Extent.EndOffset - start;
                        if (start >= 0 && len > 0 && start + len <= text.Length)
                        {
                            string typed = text.Substring(start, len);
                            if (_commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolvedCmdArg))
                            {
                                tokenStart = start;
                                tokenLen = len;
                                canonicalName = resolvedCmdArg;
                            }
                        }

                        break;
                    }
                }

                if (canonicalName != null)
                {
                    break;
                }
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
                var elements = cmdAst.CommandElements;
                if (elements == null || elements.Count == 0)
                {
                    continue;
                }

                if (elements[0] is StringConstantExpressionAst cmdNameAst &&
                    cmdNameAst.StringConstantType == StringConstantType.BareWord)
                {
                    int start = cmdNameAst.Extent.StartOffset;
                    int len = cmdNameAst.Extent.EndOffset - start;
                    if (start >= 0 && len > 0 && start + len <= text.Length)
                    {
                        string typed = text.Substring(start, len);
                        if (_commandValidator != null &&
                            _commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolved))
                        {
                            edits ??= new List<(int, int, string)>();
                            edits.Add((start, len, resolved));
                        }
                    }
                }

                string cmdName = cmdAst.GetCommandName();
                AutoCaseCommandParams cmdParams = null;
                bool resolvedParams = false;
                for (int i = 1; i < elements.Count; i++)
                {
                    if (elements[i] is CommandParameterAst paramAst)
                    {
                        if (string.IsNullOrEmpty(paramAst.ParameterName))
                        {
                            continue;
                        }

                        int nameStart = paramAst.Extent.StartOffset + 1;
                        int nameLen = paramAst.ParameterName.Length;
                        if (nameStart < 1 || nameStart + nameLen > text.Length)
                        {
                            continue;
                        }

                        if (!resolvedParams)
                        {
                            cmdParams = GetCachedCommandParameters(cmdName);
                            resolvedParams = true;
                        }

                        if (TryGetCanonicalParameterNameCore(cmdParams, paramAst.ParameterName, out string resolvedParam))
                        {
                            edits ??= new List<(int, int, string)>();
                            edits.Add((nameStart, nameLen, resolvedParam));
                        }
                        continue;
                    }

                    if (_commandValidator != null &&
                        elements[i] is StringConstantExpressionAst argAst &&
                        argAst.StringConstantType == StringConstantType.BareWord &&
                        IsCommandNameArgumentPosition(cmdAst, i))
                    {
                        int start = argAst.Extent.StartOffset;
                        int len = argAst.Extent.EndOffset - start;
                        if (start >= 0 && len > 0 && start + len <= text.Length)
                        {
                            string typed = text.Substring(start, len);
                            if (_commandValidator.TryGetCanonicalCommandName(typed, _engineIntrinsics, out string resolvedCmdArg))
                            {
                                edits ??= new List<(int, int, string)>();
                                edits.Add((start, len, resolvedCmdArg));
                            }
                        }
                    }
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
            var entry = GetOrLoadCachedDirectoryEntry(dirPath);
            return entry == null || entry.TooLarge ? null : entry.SortedNames;
        }

        private AutoCaseDirEntry[] GetCachedDirectoryInfos(string dirPath)
        {
            var entry = GetOrLoadCachedDirectoryEntry(dirPath);
            return entry == null || entry.TooLarge ? null : entry.SortedEntries;
        }

        private AutoCaseDirCacheEntry GetOrLoadCachedDirectoryEntry(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath))
            {
                return null;
            }

            long now = DateTime.UtcNow.Ticks;
            if (_autoCaseDirCache.TryGetValue(dirPath, out var cached) && now < cached.ExpiresAtTicks)
            {
                return cached;
            }

            string[] sortedNames = null;
            AutoCaseDirEntry[] sortedEntries = null;
            bool tooLarge = false;

            try
            {
                var dirInfo = new DirectoryInfo(dirPath);
                if (dirInfo.Exists)
                {
                    var list = new List<AutoCaseDirEntry>(64);
                    foreach (var fsInfo in dirInfo.EnumerateFileSystemInfos())
                    {
                        if (list.Count >= AutoCaseMaxDirEntries)
                        {
                            tooLarge = true;
                            break;
                        }

                        string name = fsInfo.Name;
                        if (!string.IsNullOrEmpty(name))
                        {
                            bool isDir = (fsInfo.Attributes & FileAttributes.Directory) != 0;
                            bool isReparse = (fsInfo.Attributes & FileAttributes.ReparsePoint) != 0;
                            list.Add(new AutoCaseDirEntry(name, isDir, isReparse));
                        }
                    }

                    if (!tooLarge && list.Count > 0)
                    {
                        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                        sortedEntries = list.ToArray();
                        sortedNames = new string[sortedEntries.Length];
                        for (int i = 0; i < sortedEntries.Length; i++)
                        {
                            sortedNames[i] = sortedEntries[i].Name;
                        }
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

            var result = new AutoCaseDirCacheEntry
            {
                SortedNames = sortedNames,
                SortedEntries = sortedEntries,
                TooLarge = tooLarge,
                ExpiresAtTicks = now + AutoCaseDirCacheTtlTicks
            };
            _autoCaseDirCache[dirPath] = result;
            return result;
        }

        internal readonly struct FallbackInlineSuggestion
        {
            public readonly string DisplayText;
            public readonly string AcceptedText;
            public readonly int TokenStart;
            public readonly bool NeedsQuoting;
            public readonly bool EscapeBrackets;

            public bool IsExactCase(string userInput)
            {
                return !string.IsNullOrEmpty(DisplayText)
                    && !string.IsNullOrEmpty(userInput)
                    && DisplayText.StartsWith(userInput, StringComparison.Ordinal);
            }

            public FallbackInlineSuggestion(
                string displayText,
                string acceptedText,
                int tokenStart,
                bool needsQuoting,
                bool escapeBrackets)
            {
                DisplayText = displayText;
                AcceptedText = acceptedText;
                TokenStart = tokenStart;
                NeedsQuoting = needsQuoting;
                EscapeBrackets = escapeBrackets;
            }
        }

        /// <summary>
        /// Provides a Fish-style fallback inline prediction from in-memory command indexes or
        /// cached filesystem entries when neither history nor plugin predictors return a match.
        /// For unquoted paths containing spaces or PowerShell metacharacters, <see cref="FallbackInlineSuggestion.DisplayText"/>
        /// previews the unquoted path inline while <see cref="FallbackInlineSuggestion.AcceptedText"/>
        /// wraps the token in single quotes when accepted.
        /// </summary>
        internal bool TryGetFallbackInlineSuggestion(string userInput, out FallbackInlineSuggestion result)
        {
            result = default;
            if (!Options.AutoCaseCorrection ||
                string.IsNullOrEmpty(userInput) ||
                _ast == null ||
                userInput.IndexOf('\n') >= 0)
            {
                return false;
            }

            int inputLen = userInput.Length;

            // 0. Variable name prediction (`$PSVer` -> `$PSVersionTable`, `$HO` -> `$HOME/`, `$env:PA` -> `$env:PATH`).
            // Exclusive per Fish Spec §5A: when cursor is at the end of a variable token, only variable suggestions run.
            if (TryGetVariableFallbackSuggestion(userInput, out result))
            {
                return true;
            }

            foreach (var node in _ast.FindAll(static n => n is CommandAst, searchNestedScriptBlocks: true))
            {
                var cmdAst = (CommandAst)node;
                var elements = cmdAst.CommandElements;
                if (elements == null || elements.Count == 0)
                {
                    continue;
                }

                // 1. Bare command token at end of input (`get-psdr` -> `Get-PSDrive`, `blueman` -> `blueman-adapters`).
                if (elements[0] is StringConstantExpressionAst cmdNameAst &&
                    cmdNameAst.StringConstantType == StringConstantType.BareWord &&
                    cmdNameAst.Extent.EndOffset == inputLen)
                {
                    int start = cmdNameAst.Extent.StartOffset;
                    if (start < 0 || start >= inputLen)
                    {
                        return false;
                    }

                    string tokenText = userInput.Substring(start);
                    if (CommandValidator.IsFileSystemPathCommand(tokenText))
                    {
                        string cwd = GetLocalFileSystemDirectoryForAutoCase();
                        return TryBuildPathFallbackSuggestion(
                            userInput, start, tokenText, isOpenSingleQuoted: false,
                            commandName: null, cwd, directoriesOnly: false, out result);
                    }

                    string cmdSug = _commandValidator?.TryGetCommandSuggestion(tokenText, _engineIntrinsics);
                    if (!string.IsNullOrEmpty(cmdSug) &&
                        cmdSug.Length > tokenText.Length &&
                        cmdSug.StartsWith(tokenText, StringComparison.OrdinalIgnoreCase))
                    {
                        string full = userInput.Substring(0, start) + cmdSug;
                        result = new FallbackInlineSuggestion(full, full, start, needsQuoting: false, escapeBrackets: false);
                        return true;
                    }

                    return false;
                }

                // 2. PowerShell cmdlet/function parameter (`Get-ChildItem -lit` or `Get-ChildItem -`)
                // or bare / open single-quoted path argument at end of input.
                string cmdName = cmdAst.GetCommandName();
                for (int i = 1; i < elements.Count; i++)
                {
                    if (elements[i].Extent.EndOffset != inputLen)
                    {
                        continue;
                    }

                    if (elements[i] is CommandParameterAst paramAst)
                    {
                        // Case A: `-ErrorAction:Sil` (parameter with colon-attached static Enum/ValidateSet argument).
                        if (paramAst.Argument is StringConstantExpressionAst attachedArg &&
                            attachedArg.StringConstantType == StringConstantType.BareWord &&
                            attachedArg.Extent.EndOffset == inputLen &&
                            !string.IsNullOrEmpty(paramAst.ParameterName))
                        {
                            int valStart = attachedArg.Extent.StartOffset;
                            string typedVal = userInput.Substring(valStart);
                            var cmdParams = GetCachedCommandParameters(cmdName);
                            string valSug = TryGetStaticParamValueSuggestionCore(cmdParams, paramAst.ParameterName, typedVal);
                            if (!string.IsNullOrEmpty(valSug))
                            {
                                string full = userInput.Substring(0, valStart) + valSug;
                                if (full.Length > userInput.Length &&
                                    full.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
                                {
                                    result = new FallbackInlineSuggestion(full, full, valStart, needsQuoting: false, escapeBrackets: false);
                                    return true;
                                }
                            }
                            return false;
                        }

                        // Case B: `-lit` (incomplete parameter name).
                        if (paramAst.Argument == null &&
                            !string.IsNullOrEmpty(paramAst.ParameterName) &&
                            !paramAst.Extent.Text.EndsWith(':'))
                        {
                            int start = paramAst.Extent.StartOffset;
                            if (start < 0 || start >= inputLen)
                            {
                                return false;
                            }

                            var cmdParams = GetCachedCommandParameters(cmdName);
                            var usedParams = CollectUsedParameters(elements, skipIndex: i);
                            string paramSug = TryGetParameterSuggestionCore(cmdParams, paramAst.ParameterName, usedParams);
                            if (!string.IsNullOrEmpty(paramSug))
                            {
                                string full = userInput.Substring(0, start) + "-" + paramSug;
                                if (full.Length > userInput.Length &&
                                    full.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
                                {
                                    result = new FallbackInlineSuggestion(full, full, start, needsQuoting: false, escapeBrackets: false);
                                    return true;
                                }
                            }
                        }

                        return false;
                    }

                    if (elements[i] is not StringConstantExpressionAst argAst)
                    {
                        continue;
                    }

                    bool isBareWord = argAst.StringConstantType == StringConstantType.BareWord;
                    bool isOpenSingleQuoted = !isBareWord
                        && argAst.StringConstantType == StringConstantType.SingleQuoted
                        && IsUnclosedSingleQuotedExtent(argAst.Extent.Text);

                    if (!isBareWord && !isOpenSingleQuoted)
                    {
                        continue;
                    }

                    int argStart = argAst.Extent.StartOffset;
                    if (argStart < 0 || argStart >= inputLen)
                    {
                        return false;
                    }

                    string unquotedToken = isOpenSingleQuoted ? argAst.Value : userInput.Substring(argStart);

                    // Bare `-` after a PowerShell cmdlet/function suggests its first unused parameter.
                    if (isBareWord && unquotedToken == "-")
                    {
                        var cmdParams = GetCachedCommandParameters(cmdName);
                        var usedParams = CollectUsedParameters(elements, skipIndex: i);
                        string paramSug = TryGetParameterSuggestionCore(cmdParams, string.Empty, usedParams);
                        if (!string.IsNullOrEmpty(paramSug))
                        {
                            string full = userInput.Substring(0, argStart) + "-" + paramSug;
                            result = new FallbackInlineSuggestion(full, full, argStart, needsQuoting: false, escapeBrackets: false);
                            return true;
                        }

                        return false;
                    }

                    if (string.IsNullOrEmpty(unquotedToken) ||
                        (!isOpenSingleQuoted && unquotedToken[0] == '-') ||
                        unquotedToken.IndexOfAny(s_autoCaseInvalidPathChars) >= 0)
                    {
                        return false;
                    }

                    // Static Enum / [ValidateSet] parameter value prediction (`-ErrorAction Sil` -> `SilentlyContinue`,
                    // `Set-PSReadLineOption -EditMode Em` -> `Emacs`).
                    if (isBareWord && i > 1 &&
                        elements[i - 1] is CommandParameterAst prevParam &&
                        prevParam.Argument == null &&
                        !string.IsNullOrEmpty(prevParam.ParameterName))
                    {
                        var cmdParams = GetCachedCommandParameters(cmdName);
                        string valSug = TryGetStaticParamValueSuggestionCore(cmdParams, prevParam.ParameterName, unquotedToken);
                        if (!string.IsNullOrEmpty(valSug))
                        {
                            string full = userInput.Substring(0, argStart) + valSug;
                            if (full.Length > userInput.Length &&
                                full.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
                            {
                                result = new FallbackInlineSuggestion(full, full, argStart, needsQuoting: false, escapeBrackets: false);
                                return true;
                            }
                        }
                    }

                    // Command-name arguments (`help get-psdr`, `Get-Command get-ch`) suggest from command index.
                    if (isBareWord &&
                        IsCommandNameArgumentPosition(cmdAst, i) &&
                        !CommandValidator.IsFileSystemPathCommand(unquotedToken))
                    {
                        string cmdArgSug = _commandValidator?.TryGetCommandSuggestion(unquotedToken, _engineIntrinsics);
                        if (!string.IsNullOrEmpty(cmdArgSug) &&
                            cmdArgSug.Length > unquotedToken.Length &&
                            cmdArgSug.StartsWith(unquotedToken, StringComparison.OrdinalIgnoreCase))
                        {
                            string full = userInput.Substring(0, argStart) + cmdArgSug;
                            result = new FallbackInlineSuggestion(full, full, argStart, needsQuoting: false, escapeBrackets: false);
                            return true;
                        }

                        return false;
                    }

                    string cwd = GetLocalFileSystemDirectoryForAutoCase();
                    if (string.IsNullOrEmpty(cwd))
                    {
                        return false;
                    }

                    bool dirsOnly = IsDirectoryOnlyCommand(cmdName);
                    return TryBuildPathFallbackSuggestion(
                        userInput, argStart, unquotedToken, isOpenSingleQuoted,
                        cmdName, cwd, dirsOnly, out result);
                }
            }

            return false;
        }

        private bool TryBuildPathFallbackSuggestion(
            string userInput,
            int tokenStart,
            string unquotedToken,
            bool isOpenSingleQuoted,
            string commandName,
            string cwd,
            bool directoriesOnly,
            out FallbackInlineSuggestion result)
        {
            result = default;
            if (string.IsNullOrEmpty(cwd))
            {
                return false;
            }

            string matchedPath = TryGetPathSuggestionCore(
                unquotedToken,
                cwd,
                directoriesOnly,
                Path.DirectorySeparatorChar,
                GetCachedDirectoryInfos,
                allowExactLengthMatch: isOpenSingleQuoted);

            if (string.IsNullOrEmpty(matchedPath))
            {
                return false;
            }

            bool escapeBrackets = matchedPath.IndexOfAny(new[] { '[', ']' }) >= 0
                && ShouldEscapeBracketsForCommand(commandName, _engineIntrinsics);

            return TryFormatPathFallbackSuggestion(
                userInput, tokenStart, matchedPath, isOpenSingleQuoted, escapeBrackets, out result);
        }

        internal static bool TryFormatPathFallbackSuggestion(
            string userInput,
            int tokenStart,
            string matchedPath,
            bool isOpenSingleQuoted,
            bool escapeBrackets,
            out FallbackInlineSuggestion result)
        {
            result = default;
            if (string.IsNullOrEmpty(matchedPath) || tokenStart < 0 || tokenStart > userInput.Length)
            {
                return false;
            }

            string prefix = userInput.Substring(0, tokenStart);

            if (isOpenSingleQuoted)
            {
                string escaped = EscapeSingleQuotedPath(matchedPath, escapeBrackets);
                string full = prefix + "'" + escaped + "'";
                if (full.Length > userInput.Length &&
                    full.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
                {
                    result = new FallbackInlineSuggestion(full, full, tokenStart, needsQuoting: false, escapeBrackets: escapeBrackets);
                    return true;
                }

                return false;
            }

            string display = prefix + matchedPath;
            if (display.Length <= userInput.Length ||
                !display.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool needsQuoting = matchedPath.IndexOfAny(s_autoCaseQuotingChars) >= 0;
            if (!needsQuoting)
            {
                result = new FallbackInlineSuggestion(display, display, tokenStart, needsQuoting: false, escapeBrackets: false);
                return true;
            }

            string quoted = prefix + "'" + EscapeSingleQuotedPath(matchedPath, escapeBrackets) + "'";
            result = new FallbackInlineSuggestion(display, quoted, tokenStart, needsQuoting: true, escapeBrackets: escapeBrackets);
            return true;
        }

        internal static string FormatPartialQuotedSuggestion(
            FallbackInlineSuggestion fallback,
            int acceptEndIndex)
        {
            if (acceptEndIndex >= fallback.DisplayText.Length)
            {
                return fallback.AcceptedText;
            }

            string prefix = fallback.DisplayText.Substring(0, fallback.TokenStart);
            string partialPath = fallback.DisplayText.Substring(fallback.TokenStart, acceptEndIndex - fallback.TokenStart);
            return prefix + "'" + EscapeSingleQuotedPath(partialPath, fallback.EscapeBrackets);
        }

        internal static string EscapeSingleQuotedPath(string path, bool escapeBrackets)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            var sb = new System.Text.StringBuilder(path.Length + 4);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (c == '\'')
                {
                    sb.Append("''");
                }
                else if (escapeBrackets && (c == '[' || c == ']'))
                {
                    sb.Append('`');
                    sb.Append(c);
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        internal static bool IsUnclosedSingleQuotedExtent(string rawText)
        {
            if (string.IsNullOrEmpty(rawText) || rawText[0] != '\'')
            {
                return false;
            }

            if (rawText.Length == 1)
            {
                return true;
            }

            // Count consecutive trailing single quotes after the opening quote:
            // an odd count closes the string (`'foo'`, `'foo'''`), an even count leaves it open (`'foo`, `'foo''`).
            int trailingQuotes = 0;
            for (int i = rawText.Length - 1; i >= 1 && rawText[i] == '\''; i--)
            {
                trailingQuotes++;
            }

            return (trailingQuotes & 1) == 0;
        }

        private static bool ShouldEscapeBracketsForCommand(string commandName, EngineIntrinsics engineIntrinsics)
        {
            if (string.IsNullOrEmpty(commandName) || engineIntrinsics == null)
            {
                return false;
            }

            try
            {
                foreach (var cmd in engineIntrinsics.InvokeCommand.GetCommands(
                    commandName,
                    CommandTypes.Cmdlet | CommandTypes.Alias | CommandTypes.Function,
                    nameIsPattern: false))
                {
                    if (cmd is CmdletInfo)
                    {
                        return true;
                    }

                    if (cmd is AliasInfo alias && alias.ResolvedCommand is CmdletInfo)
                    {
                        return true;
                    }

                    // A user function (e.g. `ls` wrapping `eza` or `cd` wrapping `zoxide`) takes precedence
                    // and expects literal paths unless it handles unescaping itself.
                    if (cmd is FunctionInfo)
                    {
                        return false;
                    }
                }
            }
            catch
            {
                // Default to literal single-quoting if command metadata lookup fails.
            }

            return false;
        }

        private static HashSet<string> CollectUsedParameters(System.Collections.ObjectModel.ReadOnlyCollection<CommandElementAst> elements, int skipIndex)
        {
            HashSet<string> used = null;
            for (int i = 1; i < elements.Count; i++)
            {
                if (i == skipIndex)
                {
                    continue;
                }

                if (elements[i] is CommandParameterAst p && !string.IsNullOrEmpty(p.ParameterName))
                {
                    used ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    used.Add(p.ParameterName);
                }
            }

            return used;
        }

        internal static AutoCaseCommandParams BuildCommandParams(
            IEnumerable<string> paramNames,
            Dictionary<string, string[]> staticValues = null,
            Dictionary<string, string> aliasToParam = null)
        {
            if (paramNames == null)
            {
                return null;
            }

            var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var specific = new List<string>();
            var common = new List<string>();

            foreach (var name in paramNames)
            {
                if (string.IsNullOrEmpty(name) || !all.Add(name))
                {
                    continue;
                }

                if (s_commonParameterNames.Contains(name))
                {
                    common.Add(name);
                }
                else
                {
                    specific.Add(name);
                }
            }

            if (all.Count == 0)
            {
                return null;
            }

            specific.Sort(StringComparer.OrdinalIgnoreCase);
            common.Sort(StringComparer.OrdinalIgnoreCase);

            return new AutoCaseCommandParams
            {
                AllParams = CanonicalCommandIndex.Create(all),
                SpecificParams = specific.ToArray(),
                CommonParams = common.ToArray(),
                StaticValues = staticValues,
                AliasToParam = aliasToParam,
                ExpiresAtTicks = DateTime.UtcNow.Ticks + AutoCaseParamCacheTtlTicks,
            };
        }

        private static AutoCaseCommandParams BuildCommandParamsFromMetadata(Dictionary<string, ParameterMetadata> parameters)
        {
            if (parameters == null || parameters.Count == 0)
            {
                return null;
            }

            Dictionary<string, string[]> staticValues = null;
            Dictionary<string, string> aliasToParam = null;

            foreach (var kvp in parameters)
            {
                string paramName = kvp.Key;
                ParameterMetadata meta = kvp.Value;
                if (meta == null || string.IsNullOrEmpty(paramName))
                {
                    continue;
                }

                if (meta.Aliases != null && meta.Aliases.Count > 0)
                {
                    aliasToParam ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var alias in meta.Aliases)
                    {
                        if (!string.IsNullOrEmpty(alias) && !aliasToParam.ContainsKey(alias))
                        {
                            aliasToParam[alias] = paramName;
                        }
                    }
                }

                string[] values = ExtractStaticParameterValues(meta);
                if (values != null && values.Length > 0)
                {
                    staticValues ??= new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                    staticValues[paramName] = values;
                }
            }

            return BuildCommandParams(parameters.Keys, staticValues, aliasToParam);
        }

        private static string[] ExtractStaticParameterValues(ParameterMetadata meta)
        {
            try
            {
                if (meta.Attributes != null)
                {
                    foreach (var attr in meta.Attributes)
                    {
                        if (attr is ValidateSetAttribute validateSet &&
                            validateSet.ValidValues != null &&
                            validateSet.ValidValues.Count > 0)
                        {
                            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var v in validateSet.ValidValues)
                            {
                                if (!string.IsNullOrEmpty(v))
                                {
                                    set.Add(v);
                                }
                            }
                            if (set.Count > 0)
                            {
                                var arr = new string[set.Count];
                                set.CopyTo(arr);
                                Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
                                return arr;
                            }
                        }
                    }
                }

                Type paramType = meta.ParameterType;
                if (paramType != null)
                {
                    if (paramType.IsArray)
                    {
                        paramType = paramType.GetElementType();
                    }
                    paramType = Nullable.GetUnderlyingType(paramType) ?? paramType;
                    if (paramType != null && paramType.IsEnum)
                    {
                        var names = Enum.GetNames(paramType);
                        if (names.Length > 0)
                        {
                            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
                            return names;
                        }
                    }
                }
            }
            catch
            {
                // Ignore any reflection edge case on custom parameter metadata.
            }

            return null;
        }

        internal static string TryGetStaticParamValueSuggestionCore(
            AutoCaseCommandParams cmdParams,
            string paramName,
            string typedValuePrefix)
        {
            if (cmdParams?.StaticValues == null ||
                string.IsNullOrEmpty(paramName) ||
                string.IsNullOrEmpty(typedValuePrefix))
            {
                return null;
            }

            string resolvedParam = paramName;
            if (!cmdParams.StaticValues.TryGetValue(resolvedParam, out string[] values))
            {
                if (cmdParams.AliasToParam == null ||
                    !cmdParams.AliasToParam.TryGetValue(paramName, out resolvedParam) ||
                    !cmdParams.StaticValues.TryGetValue(resolvedParam, out values))
                {
                    return null;
                }
            }

            return FindFirstMatchingParam(values, typedValuePrefix, usedParams: null);
        }

        private bool TryGetVariableFallbackSuggestion(string userInput, out FallbackInlineSuggestion result)
        {
            result = default;
            if (_tokens == null || string.IsNullOrEmpty(userInput))
            {
                return false;
            }

            VariableToken varToken = FindVariableTokenEndingAt(_tokens, userInput.Length);
            if (varToken == null)
            {
                return false;
            }

            int start = varToken.Extent.StartOffset;
            if (start < 0 || start >= userInput.Length)
            {
                return false;
            }

            string rawVar = userInput.Substring(start);
            if (!TrySplitVariablePrefix(rawVar, out string sigilPrefix, out string typedName, out bool isEnvDrive))
            {
                return false;
            }

            AutoCaseVarEntry[] entries = isEnvDrive ? GetCachedEnvVariables() : GetCachedShellVariables();
            string matched = TryGetVariableSuggestionCore(entries, sigilPrefix, typedName, Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(matched))
            {
                return false;
            }

            string full = userInput.Substring(0, start) + matched;
            if (full.Length <= userInput.Length ||
                !full.StartsWith(userInput, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            result = new FallbackInlineSuggestion(full, full, start, needsQuoting: false, escapeBrackets: false);
            return true;
        }

        private static VariableToken FindVariableTokenEndingAt(Token[] tokens, int endOffset)
        {
            for (int i = tokens.Length - 1; i >= 0; i--)
            {
                var tok = tokens[i];
                if (tok.Extent.EndOffset < endOffset)
                {
                    break;
                }

                if (tok is VariableToken vt && vt.Extent.EndOffset == endOffset)
                {
                    return vt;
                }

                if (tok is StringExpandableToken strTok && strTok.NestedTokens != null)
                {
                    for (int j = strTok.NestedTokens.Count - 1; j >= 0; j--)
                    {
                        if (strTok.NestedTokens[j] is VariableToken nestedVt &&
                            nestedVt.Extent.EndOffset == endOffset)
                        {
                            return nestedVt;
                        }
                    }
                }
            }

            return null;
        }

        internal static bool TrySplitVariablePrefix(
            string rawVarToken,
            out string sigilPrefix,
            out string typedName,
            out bool isEnvDrive)
        {
            sigilPrefix = null;
            typedName = null;
            isEnvDrive = false;

            if (string.IsNullOrEmpty(rawVarToken) || rawVarToken[0] != '$' || rawVarToken.Length < 2)
            {
                return false;
            }

            // Skip braced `${...}` and splatted `@var` syntax.
            if (rawVarToken[1] == '{')
            {
                return false;
            }

            int colonIdx = rawVarToken.IndexOf(':');
            if (colonIdx > 1)
            {
                string drive = rawVarToken.Substring(1, colonIdx - 1);
                if (string.Equals(drive, "env", StringComparison.OrdinalIgnoreCase))
                {
                    isEnvDrive = true;
                }
                else if (!string.Equals(drive, "global", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(drive, "script", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(drive, "local", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Require at least 1 character after `$env:` / `$global:` (Fish Spec §5A).
                if (colonIdx + 1 >= rawVarToken.Length)
                {
                    return false;
                }

                sigilPrefix = rawVarToken.Substring(0, colonIdx + 1);
                typedName = rawVarToken.Substring(colonIdx + 1);
                return true;
            }

            sigilPrefix = "$";
            typedName = rawVarToken.Substring(1);
            return typedName.Length > 0;
        }

        internal static string TryGetVariableSuggestionCore(
            AutoCaseVarEntry[] sortedVars,
            string sigilPrefix,
            string typedName,
            char dirSeparator)
        {
            if (sortedVars == null || sortedVars.Length == 0 || string.IsNullOrEmpty(typedName))
            {
                return null;
            }

            int len = typedName.Length;
            int idx = LowerBoundVars(sortedVars, typedName);
            AutoCaseVarEntry? bestExactCase = null;
            AutoCaseVarEntry? bestAnyCase = null;

            while (idx < sortedVars.Length)
            {
                var entry = sortedVars[idx++];
                if (!entry.Name.StartsWith(typedName, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                int effectiveLen = entry.Name.Length + (entry.IsDirectory ? 1 : 0);
                if (effectiveLen <= len)
                {
                    continue;
                }

                if (entry.Name.StartsWith(typedName, StringComparison.Ordinal))
                {
                    bestExactCase = entry;
                    break;
                }

                bestAnyCase ??= entry;
            }

            var chosen = bestExactCase ?? bestAnyCase;
            if (!chosen.HasValue)
            {
                return null;
            }

            return chosen.Value.IsDirectory
                ? sigilPrefix + chosen.Value.Name + dirSeparator
                : sigilPrefix + chosen.Value.Name;
        }

        private static int LowerBoundVars(AutoCaseVarEntry[] sorted, string value)
        {
            int lo = 0;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (StringComparer.OrdinalIgnoreCase.Compare(sorted[mid].Name, value) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private AutoCaseVarEntry[] GetCachedEnvVariables()
        {
            long now = DateTime.UtcNow.Ticks;
            if (_autoCaseEnvVars != null && now < _autoCaseEnvVarsExpiresAtTicks)
            {
                return _autoCaseEnvVars;
            }

            try
            {
                var env = Environment.GetEnvironmentVariables();
                var list = new List<AutoCaseVarEntry>(env.Count);
                foreach (System.Collections.DictionaryEntry de in env)
                {
                    if (de.Key is string key && !string.IsNullOrEmpty(key))
                    {
                        bool isDir = de.Value is string s &&
                            s.IndexOf(Path.PathSeparator) < 0 &&
                            s.Length > 1 &&
                            (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0) &&
                            Directory.Exists(s);
                        list.Add(new AutoCaseVarEntry(key, isDir));
                    }
                }

                list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                _autoCaseEnvVars = list.ToArray();
            }
            catch
            {
                _autoCaseEnvVars = Array.Empty<AutoCaseVarEntry>();
            }

            _autoCaseEnvVarsExpiresAtTicks = now + AutoCaseVarCacheTtlTicks;
            return _autoCaseEnvVars;
        }

        private AutoCaseVarEntry[] GetCachedShellVariables()
        {
            long now = DateTime.UtcNow.Ticks;
            if (_autoCaseShellVars != null && now < _autoCaseShellVarsExpiresAtTicks)
            {
                return _autoCaseShellVars;
            }

            if (_engineIntrinsics == null)
            {
                return Array.Empty<AutoCaseVarEntry>();
            }

            try
            {
                var items = _engineIntrinsics.SessionState.InvokeProvider.Item.Get("Variable:*");
                var list = new List<AutoCaseVarEntry>(items.Count);
                foreach (var obj in items)
                {
                    if (obj?.BaseObject is PSVariable v && !string.IsNullOrEmpty(v.Name))
                    {
                        bool isDir = false;
                        if (v.Value is string s && s.Length > 1 &&
                            (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0) &&
                            Directory.Exists(s))
                        {
                            isDir = true;
                        }
                        else if (v.Value is PathInfo pi &&
                                 pi.Provider?.Name == "FileSystem" &&
                                 Directory.Exists(pi.ProviderPath))
                        {
                            isDir = true;
                        }

                        list.Add(new AutoCaseVarEntry(v.Name, isDir));
                    }
                }

                list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                _autoCaseShellVars = list.ToArray();
            }
            catch
            {
                _autoCaseShellVars = Array.Empty<AutoCaseVarEntry>();
            }

            _autoCaseShellVarsExpiresAtTicks = now + AutoCaseVarCacheTtlTicks;
            return _autoCaseShellVars;
        }

        internal void SetCommandParametersForTest(
            string commandName,
            IEnumerable<string> paramNames,
            Dictionary<string, string[]> staticValues = null,
            Dictionary<string, string> aliasToParam = null)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                return;
            }

            _autoCaseParamCache[commandName] = BuildCommandParams(paramNames, staticValues, aliasToParam) ?? new AutoCaseCommandParams
            {
                ExpiresAtTicks = DateTime.UtcNow.Ticks + AutoCaseParamCacheTtlTicks,
            };
        }

        internal void SetVariablesForTest(AutoCaseVarEntry[] shellVars, AutoCaseVarEntry[] envVars)
        {
            long expires = DateTime.UtcNow.Ticks + TimeSpan.FromMinutes(5).Ticks;
            _autoCaseShellVars = shellVars;
            _autoCaseShellVarsExpiresAtTicks = expires;
            _autoCaseEnvVars = envVars;
            _autoCaseEnvVarsExpiresAtTicks = expires;
        }

        private AutoCaseCommandParams GetCachedCommandParameters(string commandName)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                return null;
            }

            long now = DateTime.UtcNow.Ticks;
            if (_autoCaseParamCache.TryGetValue(commandName, out var cached) && now < cached.ExpiresAtTicks)
            {
                return cached.AllParams != null ? cached : null;
            }

            if (_engineIntrinsics == null)
            {
                return null;
            }

            AutoCaseCommandParams built = null;
            try
            {
                foreach (var cmd in _engineIntrinsics.InvokeCommand.GetCommands(
                    commandName,
                    CommandTypes.Cmdlet | CommandTypes.Function | CommandTypes.Filter | CommandTypes.Alias,
                    nameIsPattern: false))
                {
                    CommandInfo resolved = cmd;
                    if (cmd is AliasInfo alias)
                    {
                        resolved = alias.ResolvedCommand;
                    }

                    if (resolved is CmdletInfo || resolved is FunctionInfo)
                    {
                        var parameters = resolved.Parameters;
                        if (parameters != null && parameters.Count > 0)
                        {
                            built = BuildCommandParamsFromMetadata(parameters);
                        }
                        break;
                    }
                }
            }
            catch
            {
                // Never fail interactive render/typing if metadata inspection throws.
            }

            if (!_autoCaseParamCache.ContainsKey(commandName) && _autoCaseParamCache.Count >= AutoCaseMaxCachedParamCommands)
            {
                _autoCaseParamCache.Clear();
            }

            var entry = built ?? new AutoCaseCommandParams
            {
                ExpiresAtTicks = now + AutoCaseParamCacheTtlTicks,
            };
            entry.ExpiresAtTicks = now + AutoCaseParamCacheTtlTicks;
            _autoCaseParamCache[commandName] = entry;
            return built;
        }

        internal static bool TryGetCanonicalParameterNameCore(
            AutoCaseCommandParams cmdParams,
            string typedParamName,
            out string canonicalName)
        {
            canonicalName = null;
            if (cmdParams?.AllParams == null || string.IsNullOrEmpty(typedParamName))
            {
                return false;
            }

            if (cmdParams.AllParams.TryGetExact(typedParamName, out string resolved) &&
                resolved.Length == typedParamName.Length &&
                !string.Equals(typedParamName, resolved, StringComparison.Ordinal))
            {
                canonicalName = resolved;
                return true;
            }

            return false;
        }

        internal static string TryGetVisualParameterCasingCore(
            AutoCaseCommandParams cmdParams,
            string typedParamPrefix)
        {
            if (cmdParams?.AllParams == null || string.IsNullOrEmpty(typedParamPrefix))
            {
                return null;
            }

            int len = typedParamPrefix.Length;
            char[] agreed = new char[len];
            bool[] conflicted = new bool[len];
            bool anyMatch = false;
            bool hasExactCaseMatch = false;

            cmdParams.AllParams.AccumulatePrefixCasing(
                typedParamPrefix, agreed, conflicted, ref anyMatch, ref hasExactCaseMatch, forceLowercaseBlocker: false);

            if (!anyMatch || hasExactCaseMatch)
            {
                return null;
            }

            bool changed = false;
            for (int i = 0; i < len; i++)
            {
                if (conflicted[i])
                {
                    agreed[i] = typedParamPrefix[i];
                }
                else if (agreed[i] != typedParamPrefix[i])
                {
                    changed = true;
                }
            }

            return changed ? new string(agreed) : null;
        }

        internal static string TryGetParameterSuggestionCore(
            AutoCaseCommandParams cmdParams,
            string typedParamPrefix,
            HashSet<string> usedParams = null)
        {
            if (cmdParams == null)
            {
                return null;
            }

            // Prefer command-specific parameters over PowerShell common parameters (`-Exclude` over `-ErrorAction`).
            string specific = FindFirstMatchingParam(cmdParams.SpecificParams, typedParamPrefix, usedParams);
            if (specific != null)
            {
                return specific;
            }

            return FindFirstMatchingParam(cmdParams.CommonParams, typedParamPrefix, usedParams);
        }

        private static string FindFirstMatchingParam(
            string[] sortedParams,
            string typedPrefix,
            HashSet<string> usedParams)
        {
            if (sortedParams == null || sortedParams.Length == 0)
            {
                return null;
            }

            int len = typedPrefix?.Length ?? 0;
            int idx = len > 0 ? CanonicalCommandIndex.LowerBound(sortedParams, typedPrefix) : 0;
            string bestExactCase = null;
            string bestAnyCase = null;

            while (idx < sortedParams.Length)
            {
                string candidate = sortedParams[idx++];
                if (len > 0 && !candidate.StartsWith(typedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (candidate.Length <= len)
                {
                    continue;
                }

                if (usedParams != null && usedParams.Contains(candidate))
                {
                    continue;
                }

                if (len == 0 || candidate.StartsWith(typedPrefix, StringComparison.Ordinal))
                {
                    bestExactCase = candidate;
                    break;
                }

                bestAnyCase ??= candidate;
            }

            return bestExactCase ?? bestAnyCase;
        }

        /// <summary>
        /// Validates a history suggestion candidate against the current working directory
        /// (Fish Spec §4.2-4.5): rejects `cd` into a non-existent or already-current directory,
        /// rejects commands that no longer exist, and rejects stale path arguments that don't
        /// exist relative to CWD.
        /// </summary>
        internal bool IsHistorySuggestionValidForCwd(string candidateLine)
        {
            if (!Options.AutoCaseCorrection || string.IsNullOrWhiteSpace(candidateLine))
            {
                return true;
            }

            string cwd = GetLocalFileSystemDirectoryForAutoCase();
            if (string.IsNullOrEmpty(cwd))
            {
                return true;
            }

            if (!string.Equals(_historyValidationCwd, cwd, StringComparison.Ordinal))
            {
                _historyValidationCache.Clear();
                _historyValidationCwd = cwd;
            }

            if (_historyValidationCache.TryGetValue(candidateLine, out bool cached))
            {
                return cached;
            }

            bool valid = IsHistorySuggestionValidCore(
                candidateLine,
                cwd,
                commandExists: (_commandValidator != null && _commandValidator.AreIndexesReady)
                    ? (Func<string, bool>)(cmd =>
                        CommandValidator.IsFileSystemPathCommand(cmd)
                            ? _commandValidator.IsValidFileSystemPath(cmd, cwd, DateTime.UtcNow.Ticks)
                            : _commandValidator.IsKnownCommandFast(cmd, _engineIntrinsics))
                    : null,
                dirExists: Directory.Exists,
                pathExists: static p => File.Exists(p) || Directory.Exists(p));

            if (_historyValidationCache.Count >= MaxHistoryValidationCacheEntries)
            {
                _historyValidationCache.Clear();
            }
            _historyValidationCache[candidateLine] = valid;
            return valid;
        }

        internal static bool IsHistorySuggestionValidCore(
            string candidateLine,
            string cwd,
            Func<string, bool> commandExists,
            Func<string, bool> dirExists,
            Func<string, bool> pathExists)
        {
            if (string.IsNullOrWhiteSpace(candidateLine) || string.IsNullOrEmpty(cwd))
            {
                return true;
            }

            ScriptBlockAst ast;
            try
            {
                ast = Parser.ParseInput(candidateLine, out _, out _);
            }
            catch
            {
                return true;
            }

            var statements = ast?.EndBlock?.Statements;
            if (statements == null || statements.Count == 0)
            {
                return true;
            }

            // Non-command statements (e.g. `if (...)`, `function foo`, `$x = 1`) are always accepted.
            if (statements[0] is not PipelineAst firstPipe ||
                firstPipe.PipelineElements == null ||
                firstPipe.PipelineElements.Count == 0 ||
                firstPipe.PipelineElements[0] is not CommandAst cmdAst)
            {
                return true;
            }

            string cmdName = cmdAst.GetCommandName();
            if (string.IsNullOrEmpty(cmdName))
            {
                return true;
            }

            // Special `cd` / `Set-Location` validation: target must exist and not be the current directory.
            if (IsDirectoryOnlyCommand(cmdName))
            {
                return ValidateCdHistoryCommand(cmdAst, cwd, dirExists);
            }

            // Command existence check (only when command indexes are ready).
            if (commandExists != null && !commandExists(cmdName))
            {
                return false;
            }

            // Required path validation (skip commands that create files or print freeform text).
            if (s_skipPathValidationCommands.Contains(cmdName))
            {
                return true;
            }

            bool isFileReader = s_fileReadingCommands.Contains(cmdName);
            var elements = cmdAst.CommandElements;
            for (int i = 1; i < elements.Count; i++)
            {
                if (elements[i] is not StringConstantExpressionAst argAst)
                {
                    continue;
                }

                if (argAst.StringConstantType != StringConstantType.BareWord &&
                    argAst.StringConstantType != StringConstantType.SingleQuoted &&
                    argAst.StringConstantType != StringConstantType.DoubleQuoted)
                {
                    continue;
                }

                string val = argAst.Value;
                if (string.IsNullOrEmpty(val) ||
                    (argAst.StringConstantType == StringConstantType.BareWord && val[0] == '-') ||
                    val.IndexOf('*') >= 0 ||
                    val.IndexOf('?') >= 0)
                {
                    continue;
                }

                // Skip URLs (http://, https://, file://, ssh://).
                if (val.Contains("://", StringComparison.Ordinal))
                {
                    continue;
                }

                bool looksLikeExplicitPath = val.IndexOf('/') >= 0
                    || val.IndexOf('\\') >= 0
                    || val == "~"
                    || val == "."
                    || val == "..";

                // For non-file-reader commands, only validate arguments that explicitly look like filesystem paths.
                if (!looksLikeExplicitPath && !isFileReader)
                {
                    continue;
                }

                // For file-reader commands, skip obvious non-path tokens (like pure numbers e.g. `head -n 10`).
                if (!looksLikeExplicitPath && i > 1 && elements[i - 1] is CommandParameterAst prevParam)
                {
                    string pn = prevParam.ParameterName;
                    if (!string.Equals(pn, "Path", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(pn, "LiteralPath", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                if (!ValidateHistoryPathArgument(val, cwd, pathExists))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ValidateCdHistoryCommand(CommandAst cmdAst, string cwd, Func<string, bool> dirExists)
        {
            var elements = cmdAst.CommandElements;
            if (elements == null || elements.Count <= 1)
            {
                return true;
            }

            string targetArg = null;
            for (int i = 1; i < elements.Count; i++)
            {
                if (elements[i] is CommandParameterAst paramAst)
                {
                    if (paramAst.Argument is StringConstantExpressionAst paramVal)
                    {
                        targetArg = paramVal.Value;
                        break;
                    }
                    continue;
                }

                if (elements[i] is StringConstantExpressionAst argAst)
                {
                    string val = argAst.Value;
                    if (argAst.StringConstantType == StringConstantType.BareWord &&
                        (val == "-" || val.StartsWith("--", StringComparison.Ordinal)))
                    {
                        return true;
                    }

                    targetArg = val;
                    break;
                }

                // Dynamic expression (`cd $dir`): cannot statically invalidate.
                return true;
            }

            if (string.IsNullOrEmpty(targetArg) || targetArg.IndexOf('*') >= 0 || targetArg.IndexOf('?') >= 0)
            {
                return true;
            }

            if (!TryResolveHistoryPath(targetArg, cwd, out string resolved))
            {
                return false;
            }

            bool exists = dirExists(resolved);
            if (!exists && targetArg.IndexOf('`') >= 0)
            {
                string unescaped = WildcardPattern.Unescape(targetArg);
                if (TryResolveHistoryPath(unescaped, cwd, out string unescapedResolved) && dirExists(unescapedResolved))
                {
                    resolved = unescapedResolved;
                    exists = true;
                }
            }

            if (!exists)
            {
                return false;
            }

            // Never suggest `cd` into the directory we are already in.
            var pathCmp = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string normResolved = NormalizeDirPathForCompare(resolved);
            string normCwd = NormalizeDirPathForCompare(cwd);
            return !string.Equals(normResolved, normCwd, pathCmp);
        }

        private static bool ValidateHistoryPathArgument(string rawArg, string cwd, Func<string, bool> pathExists)
        {
            if (rawArg == "." || rawArg == "./" || rawArg == ".\\")
            {
                return true;
            }

            if (rawArg == ".." || rawArg == "../" || rawArg == "..\\")
            {
                try
                {
                    string trimmed = cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return Directory.GetParent(trimmed) != null;
                }
                catch
                {
                    return true;
                }
            }

            if (!TryResolveHistoryPath(rawArg, cwd, out string resolved))
            {
                return false;
            }

            if (pathExists(resolved))
            {
                return true;
            }

            if (rawArg.IndexOf('`') >= 0)
            {
                string unescaped = WildcardPattern.Unescape(rawArg);
                if (TryResolveHistoryPath(unescaped, cwd, out string unescapedResolved) && pathExists(unescapedResolved))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryResolveHistoryPath(string rawPath, string cwd, out string fullPath)
        {
            fullPath = null;
            try
            {
                string expanded = rawPath;
                if (expanded == "~")
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrEmpty(home)) return false;
                    expanded = home;
                }
                else if (expanded.Length >= 2 && expanded[0] == '~' && (expanded[1] == '/' || expanded[1] == '\\'))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrEmpty(home)) return false;
                    expanded = Path.Combine(home, expanded.Substring(2));
                }

                string combined = Path.IsPathRooted(expanded)
                    ? expanded
                    : Path.Combine(cwd, expanded);

                fullPath = Path.GetFullPath(combined);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeDirPathForCompare(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // Preserve root like `/` or `C:` -> `C:\`.
            if (trimmed.Length == 0)
            {
                return path.Substring(0, 1);
            }
            if (trimmed.Length == 2 && trimmed[1] == ':')
            {
                return trimmed + Path.DirectorySeparatorChar;
            }

            return trimmed;
        }

        private static bool IsCommandNameArgumentPosition(CommandAst cmdAst, int elementIndex)
        {
            if (cmdAst == null || elementIndex < 1)
            {
                return false;
            }

            string cmdName = cmdAst.GetCommandName();
            if (string.IsNullOrEmpty(cmdName))
            {
                return false;
            }

            bool takesCommandArg =
                string.Equals(cmdName, "help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cmdName, "Get-Help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cmdName, "Get-Command", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cmdName, "gcm", StringComparison.OrdinalIgnoreCase) ||
                (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                 string.Equals(cmdName, "man", StringComparison.OrdinalIgnoreCase));

            if (!takesCommandArg)
            {
                return false;
            }

            if (elementIndex == 1)
            {
                return true;
            }

            // Also allow after `-Name` or switch flags (`Get-Help -Full get-childitem`),
            // while skipping values of non-command parameters like `-Module` or `-Category`.
            if (cmdAst.CommandElements[elementIndex - 1] is CommandParameterAst prevParam &&
                prevParam.Argument == null)
            {
                string p = prevParam.ParameterName;
                return string.Equals(p, "Name", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Full", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Detailed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Examples", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Online", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "ShowWindow", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Syntax", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "All", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool IsDirectoryOnlyCommand(string commandName)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                return false;
            }

            return string.Equals(commandName, "cd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(commandName, "Set-Location", StringComparison.OrdinalIgnoreCase)
                || string.Equals(commandName, "sl", StringComparison.OrdinalIgnoreCase)
                || string.Equals(commandName, "chdir", StringComparison.OrdinalIgnoreCase)
                || string.Equals(commandName, "Push-Location", StringComparison.OrdinalIgnoreCase)
                || string.Equals(commandName, "pushd", StringComparison.OrdinalIgnoreCase);
        }

        internal static string TryGetPathSuggestionCore(
            string tokenText,
            string currentDirectory,
            bool directoriesOnly,
            char defaultSeparator,
            Func<string, AutoCaseDirEntry[]> getDirEntries,
            bool allowExactLengthMatch = false)
        {
            if (string.IsNullOrEmpty(tokenText) || getDirEntries == null)
            {
                return null;
            }

            int pos = 0;
            int len = tokenText.Length;
            string currentDir;
            char preferredSep = defaultSeparator;

            int firstSepIdx = tokenText.IndexOfAny(new[] { '/', '\\' });
            if (firstSepIdx >= 0)
            {
                preferredSep = tokenText[firstSepIdx];
            }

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
            else if (len >= 3 && char.IsLetter(tokenText[0]) && tokenText[1] == ':' &&
                     (tokenText[2] == '\\' || tokenText[2] == '/'))
            {
                currentDir = tokenText.Substring(0, 3);
                pos = 3;
            }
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

            var prefixBuilder = new System.Text.StringBuilder(tokenText.Length + 32);
            if (pos > 0)
            {
                prefixBuilder.Append(tokenText, 0, pos);
            }

            // Walk all intermediate segments before the last separator.
            while (pos < len)
            {
                if (tokenText[pos] == '/' || tokenText[pos] == '\\')
                {
                    prefixBuilder.Append(tokenText[pos]);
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

                if (!hasTrailingSeparator)
                {
                    // Final partial segment: find best completion match in currentDir.
                    return AppendBestPathSegmentSuggestion(prefixBuilder, currentDir, segment, directoriesOnly, preferredSep, getDirEntries, allowExactLengthMatch);
                }

                if (segment == ".")
                {
                    prefixBuilder.Append('.');
                    continue;
                }

                if (segment == "..")
                {
                    try
                    {
                        var parent = Directory.GetParent(currentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (parent == null)
                        {
                            return null;
                        }
                        currentDir = parent.FullName;
                        prefixBuilder.Append("..");
                    }
                    catch
                    {
                        return null;
                    }
                    continue;
                }

                var entries = getDirEntries(currentDir);
                if (entries == null || entries.Length == 0)
                {
                    return null;
                }

                string[] names = ExtractNames(entries);
                string resolved = FindUniquePathSegmentMatch(names, segment);
                if (resolved == null)
                {
                    return null;
                }

                prefixBuilder.Append(resolved);
                currentDir = Path.Combine(currentDir, resolved);
            }

            // Token ended with a separator (e.g. `cd Documents/`): suggest the first child entry.
            return AppendBestPathSegmentSuggestion(prefixBuilder, currentDir, string.Empty, directoriesOnly, preferredSep, getDirEntries, allowExactLengthMatch);
        }

        private static string AppendBestPathSegmentSuggestion(
            System.Text.StringBuilder prefixBuilder,
            string currentDir,
            string typedSegment,
            bool directoriesOnly,
            char dirSeparator,
            Func<string, AutoCaseDirEntry[]> getDirEntries,
            bool allowExactLengthMatch)
        {
            var entries = getDirEntries(currentDir);
            if (entries == null || entries.Length == 0)
            {
                return null;
            }

            bool allowHidden = typedSegment.Length > 0 && typedSegment[0] == '.';
            bool smartCase = HasUppercaseChar(typedSegment);

            AutoCaseDirEntry? bestExactCase = null;
            AutoCaseDirEntry? bestAnyCase = null;

            int startIdx = typedSegment.Length > 0 ? LowerBoundEntries(entries, typedSegment) : 0;
            for (int i = startIdx; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (typedSegment.Length > 0 && !entry.Name.StartsWith(typedSegment, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (!allowHidden && entry.Name[0] == '.')
                {
                    continue;
                }

                if (directoriesOnly && !entry.IsDirectory)
                {
                    continue;
                }

                // Skip filenames with embedded control chars that cannot render inline cleanly.
                if (entry.Name.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
                {
                    continue;
                }

                // Must add at least one character (longer name, trailing dir separator, or closing quote).
                int effectiveLen = entry.Name.Length + (entry.IsDirectory ? 1 : 0);
                if (!allowExactLengthMatch && effectiveLen <= typedSegment.Length)
                {
                    continue;
                }

                if (smartCase && !MatchesSmartCasePrefix(entry.Name, typedSegment))
                {
                    continue;
                }

                if (entry.Name.StartsWith(typedSegment, StringComparison.Ordinal))
                {
                    bestExactCase = entry;
                    break;
                }

                if (!bestAnyCase.HasValue)
                {
                    bestAnyCase = entry;
                }
            }

            var chosen = bestExactCase ?? bestAnyCase;
            if (!chosen.HasValue)
            {
                return null;
            }

            prefixBuilder.Append(chosen.Value.Name);
            if (chosen.Value.IsDirectory)
            {
                prefixBuilder.Append(dirSeparator);

                // Fish Spec §5E: for `cd`, descend automatically while a directory contains
                // exactly one non-hidden entry and that entry is itself a non-symlink directory.
                if (directoriesOnly && !chosen.Value.IsReparsePoint)
                {
                    DescendUniqueDirectoryChain(
                        prefixBuilder,
                        Path.Combine(currentDir, chosen.Value.Name),
                        dirSeparator,
                        getDirEntries);
                }
            }

            return prefixBuilder.ToString();
        }

        private const int MaxUniqueDescentDepth = 8;

        private static void DescendUniqueDirectoryChain(
            System.Text.StringBuilder prefixBuilder,
            string startDir,
            char dirSeparator,
            Func<string, AutoCaseDirEntry[]> getDirEntries)
        {
            var visited = new HashSet<string>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
            visited.Add(startDir);

            string current = startDir;
            for (int depth = 0; depth < MaxUniqueDescentDepth; depth++)
            {
                var children = getDirEntries(current);
                if (children == null || children.Length == 0)
                {
                    return;
                }

                AutoCaseDirEntry? soleEntry = null;
                for (int i = 0; i < children.Length; i++)
                {
                    var child = children[i];
                    if (string.IsNullOrEmpty(child.Name) || child.Name[0] == '.')
                    {
                        continue;
                    }

                    if (soleEntry.HasValue)
                    {
                        // 2+ non-hidden entries: stop descending.
                        return;
                    }

                    soleEntry = child;
                }

                if (!soleEntry.HasValue ||
                    !soleEntry.Value.IsDirectory ||
                    soleEntry.Value.IsReparsePoint ||
                    soleEntry.Value.Name.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
                {
                    return;
                }

                string nextDir = Path.Combine(current, soleEntry.Value.Name);
                if (!visited.Add(nextDir))
                {
                    return;
                }

                prefixBuilder.Append(soleEntry.Value.Name);
                prefixBuilder.Append(dirSeparator);
                current = nextDir;
            }
        }

        private static string[] ExtractNames(AutoCaseDirEntry[] entries)
        {
            var names = new string[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                names[i] = entries[i].Name;
            }
            return names;
        }

        private static int LowerBoundEntries(AutoCaseDirEntry[] sorted, string value)
        {
            int lo = 0;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (StringComparer.OrdinalIgnoreCase.Compare(sorted[mid].Name, value) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }
}
