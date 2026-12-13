/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Management.Automation.Language;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        internal const int AutoIndentWidth = 4;
        private const int MaxAutoIndentDepth = 16;

        /// <summary>
        /// Compute the open block delimiter nesting depth (<c>{</c>, <c>@{</c>, <c>(</c>,
        /// <c>@(</c>, <c>$(</c>) strictly before <paramref name="cursorOffset"/>.
        /// Returns <c>false</c> when the cursor is inside a string or here-string literal
        /// so auto-indent/outdent never mutates literal string content.
        /// </summary>
        internal static bool TryComputeAutoIndentDepth(Token[] tokens, int cursorOffset, out int depth)
        {
            depth = 0;
            if (tokens == null || tokens.Length == 0 || cursorOffset <= 0)
            {
                return true;
            }

            for (int i = 0; i < tokens.Length; i++)
            {
                var token = tokens[i];
                int start = token.Extent.StartOffset;
                int end = token.Extent.EndOffset;

                if (start >= cursorOffset)
                {
                    break;
                }

                // Do not auto-indent or outdent inside multi-line strings or here-strings.
                if (token.Kind == TokenKind.StringLiteral ||
                    token.Kind == TokenKind.StringExpandable ||
                    token.Kind == TokenKind.HereStringLiteral ||
                    token.Kind == TokenKind.HereStringExpandable)
                {
                    // Inside a closed string (start < cursor < end), or at the end of an
                    // incomplete/unterminated string token.
                    if (cursorOffset < end || (cursorOffset == end && !HasClosingQuote(token)))
                    {
                        depth = 0;
                        return false;
                    }
                    continue;
                }

                if (end > cursorOffset)
                {
                    break;
                }

                switch (token.Kind)
                {
                    case TokenKind.LCurly:
                    case TokenKind.AtCurly:
                    case TokenKind.LParen:
                    case TokenKind.AtParen:
                    case TokenKind.DollarParen:
                        depth++;
                        break;

                    case TokenKind.RCurly:
                    case TokenKind.RParen:
                        if (depth > 0)
                        {
                            depth--;
                        }
                        break;
                }
            }

            if (depth > MaxAutoIndentDepth)
            {
                depth = MaxAutoIndentDepth;
            }

            return true;
        }

        private static bool HasClosingQuote(Token token)
        {
            string text = token.Text;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            switch (token.Kind)
            {
                case TokenKind.StringLiteral:
                    return text.Length >= 2 && text[text.Length - 1] == '\'';
                case TokenKind.StringExpandable:
                    return text.Length >= 2 && text[text.Length - 1] == '"';
                case TokenKind.HereStringLiteral:
                    return text.Length >= 4 && text.EndsWith("'@", StringComparison.Ordinal);
                case TokenKind.HereStringExpandable:
                    return text.Length >= 4 && text.EndsWith("\"@", StringComparison.Ordinal);
                default:
                    return true;
            }
        }

        private void InsertNewlineWithAutoIndent()
        {
            if (!Options.AutoIndent)
            {
                Insert('\n');
                return;
            }

            ParseInput();
            if (TryComputeAutoIndentDepth(_tokens, _current, out int depth) && depth > 0)
            {
                Insert("\n" + new string(' ', depth * AutoIndentWidth));
            }
            else
            {
                Insert('\n');
            }
        }

        private bool TryInsertClosingDelimiterWithAutoOutdent(char keyChar)
        {
            if (!Options.AutoIndent ||
                (keyChar != '}' && keyChar != ')') ||
                IsUnbracketedPasteBurst())
            {
                return false;
            }

            // Only outdent on a continuation line whose prefix before the cursor is purely spaces.
            int newlinePos = -1;
            for (int i = _current - 1; i >= 0; i--)
            {
                char ch = _buffer[i];
                if (ch == '\n')
                {
                    newlinePos = i;
                    break;
                }
                if (ch != ' ')
                {
                    return false;
                }
            }

            if (newlinePos < 0)
            {
                return false;
            }

            int lineStart = newlinePos + 1;
            int currentIndent = _current - lineStart;
            if (currentIndent <= 0)
            {
                return false;
            }

            ParseInput();
            if (!TryComputeAutoIndentDepth(_tokens, lineStart, out int depth) || depth <= 0)
            {
                return false;
            }

            int targetIndent = (depth - 1) * AutoIndentWidth;
            if (currentIndent <= targetIndent)
            {
                return false;
            }

            int removeStart = lineStart + targetIndent;
            int removeLength = currentIndent - targetIndent;
            Replace(removeStart, removeLength, keyChar.ToString());
            return true;
        }

        /// <summary>
        /// When Backspace is pressed inside pure leading spaces on a continuation line,
        /// remove back to the previous <see cref="AutoIndentWidth"/> tab stop (up to 4 spaces).
        /// </summary>
        private bool TryBackwardDeleteAutoIndent()
        {
            if (!Options.AutoIndent || _current <= 0)
            {
                return false;
            }

            int newlinePos = -1;
            for (int i = _current - 1; i >= 0; i--)
            {
                char ch = _buffer[i];
                if (ch == '\n')
                {
                    newlinePos = i;
                    break;
                }
                if (ch != ' ')
                {
                    return false;
                }
            }

            if (newlinePos < 0)
            {
                return false;
            }

            int currentIndent = _current - (newlinePos + 1);
            if (currentIndent < 2)
            {
                return false;
            }

            int remainder = currentIndent % AutoIndentWidth;
            int deleteCount = remainder == 0 ? AutoIndentWidth : remainder;
            int start = _current - deleteCount;
            _buffer.Remove(start, deleteCount);
            SaveEditItem(EditItemDelete.Create(new string(' ', deleteCount), start));
            _current = start;
            Render();
            return true;
        }
    }
}
