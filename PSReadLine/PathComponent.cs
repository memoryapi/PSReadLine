/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Management.Automation.Language;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        /// <summary>
        /// Fish-style path component character classification (mirrors Fish's <c>MoveWordStyle::PathComponents</c>,
        /// plus <c>\</c> for Windows paths). Keeps <c>.</c>, <c>-</c>, <c>_</c>, <c>~</c>, brackets, and
        /// alphanumerics inside a single component while breaking on path and shell delimiters.
        /// </summary>
        internal static bool IsPathComponentChar(char c)
        {
            if (char.IsWhiteSpace(c))
            {
                return false;
            }

            switch (c)
            {
                case '/':
                case '\\':
                case '=':
                case '{':
                case '}':
                case ',':
                case '\'':
                case '"':
                case ':':
                case '@':
                case '#':
                case '|':
                case ';':
                case '<':
                case '>':
                case '&':
                    return false;
                default:
                    return true;
            }
        }

        internal static int FindBackwardPathComponentPoint(string text, int current)
        {
            if (string.IsNullOrEmpty(text) || current <= 0)
            {
                return 0;
            }

            int i = Math.Min(current, text.Length);

            // 1. Skip trailing whitespace immediately before the cursor.
            while (i > 0 && char.IsWhiteSpace(text[i - 1]))
            {
                i--;
            }

            // 2. Consume contiguous non-whitespace delimiters (e.g. trailing '/', '\', '=', '|').
            while (i > 0 && !char.IsWhiteSpace(text[i - 1]) && !IsPathComponentChar(text[i - 1]))
            {
                i--;
            }

            // 3. Consume the preceding path component (e.g. '.config', 'proton-vpn.nix', '--format').
            while (i > 0 && IsPathComponentChar(text[i - 1]))
            {
                i--;
            }

            return i;
        }

        internal static int FindForwardPathComponentPoint(string text, int current)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            int len = text.Length;
            if (current >= len)
            {
                return len;
            }

            int i = Math.Max(0, current);

            // 1. Skip leading whitespace.
            while (i < len && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            // 2. Skip contiguous non-whitespace delimiters (e.g. '/', '\', '=').
            while (i < len && !char.IsWhiteSpace(text[i]) && !IsPathComponentChar(text[i]))
            {
                i++;
            }

            // 3. Consume the path component.
            while (i < len && IsPathComponentChar(text[i]))
            {
                i++;
            }

            return i;
        }

        /// <summary>
        /// If backward deletion of [start, end) would empty a quoted string token (leaving an
        /// empty <c>''</c> or <c>""</c> pair) or crosses an opening quote while ending right before
        /// its closing quote, expand [start, end) to remove the matching quote pair cleanly.
        /// </summary>
        private void ExpandBackwardPathKillAcrossQuotePair(ref int start, ref int end)
        {
            if (end <= start)
            {
                return;
            }

            // Case 1: deletion would leave an empty quote pair right around [start, end), e.g. `cd 'simple\'` -> `cd ''`.
            if (start > 0 && end < _buffer.Length)
            {
                char prev = _buffer[start - 1];
                char next = _buffer[end];
                if ((IsSingleQuote(prev) || IsDoubleQuote(prev)) && prev == next)
                {
                    MaybeParseInput();
                    if (_tokens != null)
                    {
                        for (int t = 0; t < _tokens.Length; t++)
                        {
                            var tok = _tokens[t];
                            if (tok.Extent.StartOffset > start - 1)
                            {
                                break;
                            }

                            if ((tok.Kind == TokenKind.StringLiteral || tok.Kind == TokenKind.StringExpandable) &&
                                tok.Extent.StartOffset == start - 1 &&
                                tok.Extent.EndOffset == end + 1)
                            {
                                start--;
                                end++;
                                return;
                            }
                        }
                    }
                }
            }

            // Case 2: deletion already crossed the opening quote while ending right before the closing quote.
            end = ExpandBackwardDeletePastClosingQuote(start, end);
        }

        /// <summary>
        /// Move the cursor backward by one Fish-style path component (e.g. <c>~/.config/nixos</c> -&gt; <c>~/.config/</c>).
        /// </summary>
        public static void BackwardPathComponent(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (!TryGetArgAsInt(arg, out var numericArg, 1))
            {
                return;
            }

            if (numericArg < 0)
            {
                ForwardPathComponent(key, -numericArg);
                return;
            }

            while (numericArg-- > 0)
            {
                int target = FindBackwardPathComponentPoint(_singleton._buffer.ToString(), _singleton._current);
                _singleton.MoveCursor(target);
            }
        }

        /// <summary>
        /// Move the cursor forward by one Fish-style path component. At the end of the buffer,
        /// accepts the next suggestion word if a predictive suggestion is displayed.
        /// </summary>
        public static void ForwardPathComponent(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (!TryGetArgAsInt(arg, out var numericArg, 1))
            {
                return;
            }

            if (_singleton._current == _singleton._buffer.Length && numericArg > 0)
            {
                AcceptNextSuggestionWord(numericArg);
                return;
            }

            if (numericArg < 0)
            {
                BackwardPathComponent(key, -numericArg);
                return;
            }

            while (numericArg-- > 0)
            {
                int target = FindForwardPathComponentPoint(_singleton._buffer.ToString(), _singleton._current);
                _singleton.MoveCursor(target);
            }
        }

        /// <summary>
        /// Kill backward to the previous Fish-style path component boundary (e.g. <c>~/.config</c> -&gt; <c>~/</c>).
        /// The deleted text is placed in the kill ring.
        /// </summary>
        public static void BackwardKillPathComponent(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (!TryGetArgAsInt(arg, out var numericArg, 1))
            {
                return;
            }

            if (numericArg < 0)
            {
                KillPathComponent(key, -numericArg);
                return;
            }

            int start = _singleton._current;
            string text = _singleton._buffer.ToString();
            while (numericArg-- > 0 && start > 0)
            {
                start = FindBackwardPathComponentPoint(text, start);
            }

            int end = _singleton._current;
            _singleton.ExpandBackwardPathKillAcrossQuotePair(ref start, ref end);
            _singleton.Kill(start, end - start, prepend: true);
        }

        /// <summary>
        /// Kill forward to the end of the next Fish-style path component.
        /// The deleted text is placed in the kill ring.
        /// </summary>
        public static void KillPathComponent(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (!TryGetArgAsInt(arg, out var numericArg, 1))
            {
                return;
            }

            if (numericArg < 0)
            {
                BackwardKillPathComponent(key, -numericArg);
                return;
            }

            int end = _singleton._current;
            string text = _singleton._buffer.ToString();
            while (numericArg-- > 0 && end < text.Length)
            {
                end = FindForwardPathComponentPoint(text, end);
            }

            _singleton.Kill(_singleton._current, end - _singleton._current, prepend: false);
        }
    }
}
