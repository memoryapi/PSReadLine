/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Management.Automation.Language;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private static bool TryGetAutoPairCloser(char opener, out char closer)
        {
            switch (opener)
            {
                case '(': closer = ')'; return true;
                case '[': closer = ']'; return true;
                case '{': closer = '}'; return true;
                case '\'': closer = '\''; return true;
                case '"': closer = '"'; return true;
                default: closer = '\0'; return false;
            }
        }

        private static bool TryGetAutoPairOpener(char closer, out char opener)
        {
            switch (closer)
            {
                case ')': opener = '('; return true;
                case ']': opener = '['; return true;
                case '}': opener = '{'; return true;
                default: opener = '\0'; return false;
            }
        }

        private static bool IsSafeCharAfterAutoPair(char ch)
        {
            return char.IsWhiteSpace(ch)
                || ch == ')' || ch == ']' || ch == '}'
                || ch == ';' || ch == ',' || ch == '|' || ch == '&' || ch == '>' || ch == '<';
        }

        private static bool IsSafeCharBeforeAutoQuote(char ch)
        {
            if (char.IsWhiteSpace(ch))
            {
                return true;
            }

            switch (ch)
            {
                case '(':
                case '[':
                case '{':
                case '=':
                case ',':
                case ';':
                case '|':
                case '&':
                case '+':
                case ':':
                case '>':
                case '<':
                case '!':
                case '-':
                case '$':
                    return true;
                default:
                    return false;
            }
        }

        private enum AutoPairTokenContext
        {
            Code,
            Comment,
            SingleQuotedString,
            DoubleQuotedString,
            HereString,
        }

        private AutoPairTokenContext GetAutoPairTokenContext(int cursorOffset, out Token enclosingToken)
        {
            enclosingToken = null;
            MaybeParseInput();
            if (_tokens == null || _tokens.Length == 0)
            {
                return AutoPairTokenContext.Code;
            }

            for (int i = 0; i < _tokens.Length; i++)
            {
                var tok = _tokens[i];
                int start = tok.Extent.StartOffset;
                int end = tok.Extent.EndOffset;

                if (start >= cursorOffset)
                {
                    break;
                }

                if (tok.Kind == TokenKind.Comment)
                {
                    if (cursorOffset <= end)
                    {
                        enclosingToken = tok;
                        return AutoPairTokenContext.Comment;
                    }
                    continue;
                }

                if (tok.Kind == TokenKind.StringLiteral ||
                    tok.Kind == TokenKind.StringExpandable ||
                    tok.Kind == TokenKind.HereStringLiteral ||
                    tok.Kind == TokenKind.HereStringExpandable)
                {
                    bool inside = cursorOffset < end || (cursorOffset == end && !HasClosingQuote(tok));
                    if (inside)
                    {
                        enclosingToken = tok;
                        if (tok.Kind == TokenKind.StringLiteral) return AutoPairTokenContext.SingleQuotedString;
                        if (tok.Kind == TokenKind.StringExpandable) return AutoPairTokenContext.DoubleQuotedString;
                        return AutoPairTokenContext.HereString;
                    }
                }
            }

            return AutoPairTokenContext.Code;
        }

        /// <summary>
        /// Count open minus close occurrences of an asymmetric delimiter pair in code tokens
        /// (ignoring delimiters inside strings and comments).
        /// </summary>
        private int ComputeDelimiterBalance(char opener, char closer)
        {
            MaybeParseInput();
            if (_tokens == null || _tokens.Length == 0)
            {
                return 0;
            }

            int balance = 0;
            for (int i = 0; i < _tokens.Length; i++)
            {
                var kind = _tokens[i].Kind;
                if (opener == '(')
                {
                    if (kind == TokenKind.LParen || kind == TokenKind.AtParen || kind == TokenKind.DollarParen) balance++;
                    else if (kind == TokenKind.RParen) balance--;
                }
                else if (opener == '{')
                {
                    if (kind == TokenKind.LCurly || kind == TokenKind.AtCurly) balance++;
                    else if (kind == TokenKind.RCurly) balance--;
                }
                else if (opener == '[')
                {
                    if (kind == TokenKind.LBracket) balance++;
                    else if (kind == TokenKind.RBracket) balance--;
                }
            }

            return balance;
        }

        /// <summary>
        /// Attempts to wrap the active visual selection in a matching pair when the user types an opener.
        /// </summary>
        private bool TryWrapSelectionWithAutoPair(char keyChar)
        {
            if (!Options.AutoPair ||
                _visualSelectionCommandCount <= 0 ||
                IsUnbracketedPasteBurst() ||
                !TryGetAutoPairCloser(keyChar, out char closer))
            {
                return false;
            }

            GetRegion(out int start, out int length);
            if (length <= 0)
            {
                return false;
            }

            string selected = _buffer.ToString(start, length);
            Replace(start, length, keyChar + selected + closer);
            return true;
        }

        /// <summary>
        /// Handles smart auto-pairing and skip-over for brackets (<c>()</c>, <c>[]</c>, <c>{}</c>)
        /// and quotes (<c>''</c>, <c>""</c>) during interactive <see cref="SelfInsert"/>.
        /// </summary>
        private bool TryHandleAutoPairSelfInsert(char keyChar)
        {
            if (!Options.AutoPair || IsUnbracketedPasteBurst())
            {
                return false;
            }

            bool isQuote = keyChar == '\'' || keyChar == '"';
            bool isCloser = TryGetAutoPairOpener(keyChar, out char matchingOpener);
            bool isOpener = TryGetAutoPairCloser(keyChar, out char matchingCloser);

            if (!isCloser && !isOpener)
            {
                return false;
            }

            bool precededByBacktick = _current > 0 && _buffer[_current - 1] == '`';
            var context = GetAutoPairTokenContext(_current, out Token enclosingToken);

            // Never auto-pair or skip-over inside comments or here-strings.
            if (context == AutoPairTokenContext.Comment || context == AutoPairTokenContext.HereString)
            {
                return false;
            }

            // 1. Skip-over when typing a closing bracket or matching closing quote already at cursor.
            if (_current < _buffer.Length && _buffer[_current] == keyChar && !precededByBacktick)
            {
                if (isQuote)
                {
                    bool atClosingQuote = enclosingToken != null
                        && enclosingToken.Extent.EndOffset == _current + 1
                        && HasClosingQuote(enclosingToken)
                        && ((keyChar == '\'' && context == AutoPairTokenContext.SingleQuotedString) ||
                            (keyChar == '"' && context == AutoPairTokenContext.DoubleQuotedString));

                    if (atClosingQuote)
                    {
                        MoveCursor(_current + 1);
                        return true;
                    }
                }
                else if (isCloser && context == AutoPairTokenContext.Code)
                {
                    // Only skip over when this delimiter type is already balanced (or over-closed).
                    // If there are still unclosed openers (e.g. `((a + b|)`), insert the real closer.
                    if (ComputeDelimiterBalance(matchingOpener, keyChar) <= 0)
                    {
                        MoveCursor(_current + 1);
                        return true;
                    }
                }
                else if (keyChar == ')' && context == AutoPairTokenContext.DoubleQuotedString && enclosingToken != null)
                {
                    // Allow skip-over for `)` closing a `$(...)` subexpression inside `"..."`.
                    string tokenText = enclosingToken.Extent.Text;
                    int relPos = _current - enclosingToken.Extent.StartOffset;
                    if (relPos >= 2 && tokenText.IndexOf("$(", 0, relPos, StringComparison.Ordinal) >= 0)
                    {
                        int balance = 0;
                        for (int idx = 0; idx < tokenText.Length; idx++)
                        {
                            if (tokenText[idx] == '(') balance++;
                            else if (tokenText[idx] == ')') balance--;
                        }
                        if (balance <= 0)
                        {
                            MoveCursor(_current + 1);
                            return true;
                        }
                    }
                }
            }

            // Pure closing bracket (')', ']', '}') does not open a pair.
            if (!isOpener)
            {
                return false;
            }

            // Escaped opener (`[, `(, `{, `', `") should insert literally.
            if (precededByBacktick)
            {
                return false;
            }

            bool isSubexprInDoubleString = !isQuote
                && context == AutoPairTokenContext.DoubleQuotedString
                && keyChar == '('
                && _current > 0
                && _buffer[_current - 1] == '$';

            // Do not auto-pair immediately before a word/path/quote character (e.g. `echo |hello`),
            // except before the closing `"` of `"..."` when opening a `$(...)` subexpression.
            if (_current < _buffer.Length)
            {
                char nextChar = _buffer[_current];
                if (!IsSafeCharAfterAutoPair(nextChar) && !(isSubexprInDoubleString && nextChar == '"'))
                {
                    return false;
                }
            }

            if (isQuote)
            {
                // Never auto-pair quotes inside an existing string (e.g. `"don't"` or `'say "'`).
                if (context != AutoPairTokenContext.Code)
                {
                    return false;
                }

                // Never auto-pair here-string openers (`@"` or `@'`) or quotes right after a word char (`it's`).
                if (_current > 0 && !IsSafeCharBeforeAutoQuote(_buffer[_current - 1]))
                {
                    return false;
                }
            }
            else
            {
                // Brackets inside strings: only allow PowerShell `$(` subexpressions inside `"..."`.
                if (context == AutoPairTokenContext.SingleQuotedString)
                {
                    return false;
                }

                if (context == AutoPairTokenContext.DoubleQuotedString && !isSubexprInDoubleString)
                {
                    return false;
                }
            }

            // Insert opener + closer as a single undoable edit, placing cursor between them.
            int insertPos = _current;
            string pair = new string(new[] { keyChar, matchingCloser });
            _buffer.Insert(insertPos, pair);
            SaveEditItem(EditItemInsertString.Create(pair, insertPos));
            _current = insertPos + 1;
            Render();
            return true;
        }

        /// <summary>
        /// When Backspace is pressed inside an empty asymmetric bracket pair (<c>(|)</c>, <c>[|]</c>,
        /// <c>{|}</c>), remove both characters in a single edit. Empty quote pairs (<c>'|'</c>, <c>"|"</c>)
        /// are handled AST-safely by <see cref="ExpandBackwardDeletePastClosingQuote"/>.
        /// </summary>
        private bool TryBackwardDeleteEmptyBracketPair()
        {
            if (!Options.AutoPair || _current <= 0 || _current >= _buffer.Length)
            {
                return false;
            }

            char prev = _buffer[_current - 1];
            char next = _buffer[_current];
            bool isEmptyBracketPair =
                (prev == '(' && next == ')') ||
                (prev == '[' && next == ']') ||
                (prev == '{' && next == '}');

            if (!isEmptyBracketPair)
            {
                return false;
            }

            // Don't eat closing bracket if the opening bracket was escaped with a backtick.
            if (_current >= 2 && _buffer[_current - 2] == '`')
            {
                return false;
            }

            int start = _current - 1;
            string deleted = _buffer.ToString(start, 2);
            _buffer.Remove(start, 2);
            SaveEditItem(EditItemDelete.Create(deleted, start));
            _current = start;
            Render();
            return true;
        }

        /// <summary>
        /// When Enter or Shift+Enter is pressed directly between an empty pair <c>{|}</c> or
        /// <c>(|)</c>, expand it into a 3-line indented block with the cursor on the indented
        /// middle line and the closing delimiter aligned on the following line.
        /// </summary>
        private bool TrySplitEmptyPairWithAutoIndent()
        {
            if (!Options.AutoPair ||
                !Options.AutoIndent ||
                IsUnbracketedPasteBurst() ||
                _current <= 0 ||
                _current >= _buffer.Length)
            {
                return false;
            }

            char prev = _buffer[_current - 1];
            char next = _buffer[_current];
            if (!((prev == '{' && next == '}') || (prev == '(' && next == ')')))
            {
                return false;
            }

            var context = GetAutoPairTokenContext(_current, out _);
            if (context != AutoPairTokenContext.Code)
            {
                return false;
            }

            ParseInput();
            if (!TryComputeAutoIndentDepth(_tokens, _current, out int innerDepth) || innerDepth <= 0)
            {
                return false;
            }

            int outerDepth = innerDepth - 1;
            string innerIndent = new string(' ', innerDepth * AutoIndentWidth);
            string outerIndent = new string(' ', outerDepth * AutoIndentWidth);
            string inserted = "\n" + innerIndent + "\n" + outerIndent;

            int insertPos = _current;
            _buffer.Insert(insertPos, inserted);
            SaveEditItem(EditItemInsertString.Create(inserted, insertPos));
            _current = insertPos + 1 + innerIndent.Length;
            Render();
            return true;
        }
    }
}
