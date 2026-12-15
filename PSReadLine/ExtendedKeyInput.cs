/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private const int MaxExtendedCsiSequenceLength = 16;

        /// <summary>
        /// Translate extended terminal CSI key sequences that .NET's Console.ReadKey() does not
        /// recognize on Unix (e.g. xterm modifyOtherKeys <c>\x1b[27;2;13~</c> for Shift+Enter and
        /// CSI u <c>\x1b[13;2u</c>) into native <see cref="PSKeyInfo"/> values.
        /// </summary>
        private bool TryTranslateExtendedCsiKey(ref PSKeyInfo key)
        {
            bool sawEscapeOnly = IsBracketedPasteEscapeKey(key);
            bool sawAltBracket = !sawEscapeOnly && IsBracketedPasteAltOpenBracket(key);
            if (!sawEscapeOnly && !sawAltBracket)
            {
                return false;
            }

            // Never introduce latency for a standalone Escape or Alt+[ keypress.
            if (_queuedKeys.Count == 0 && !_console.KeyAvailable)
            {
                return false;
            }

            var consumed = new List<PSKeyInfo>(MaxExtendedCsiSequenceLength);

            if (sawEscapeOnly)
            {
                var bracket = DequeueOrReadPasteKey();
                consumed.Add(bracket);
                if (!IsBracketedPasteChar(bracket, '['))
                {
                    PrependQueuedKeys(consumed);
                    return false;
                }
            }

            // Read CSI parameter bytes ('0'..'9', ';') until final byte ('~' or 'u').
            Span<char> paramBuf = stackalloc char[MaxExtendedCsiSequenceLength];
            int paramLen = 0;
            char finalChar = '\0';

            while (paramLen < MaxExtendedCsiSequenceLength)
            {
                if (_queuedKeys.Count == 0 && !_console.KeyAvailable)
                {
                    if (paramLen > 0 && !IsRunningCI(_console))
                    {
                        for (int wait = 0; wait < 10 && _queuedKeys.Count == 0 && !_console.KeyAvailable; wait++)
                        {
                            Thread.Sleep(1);
                        }
                    }

                    if (_queuedKeys.Count == 0 && !_console.KeyAvailable)
                    {
                        PrependQueuedKeys(consumed);
                        return false;
                    }
                }

                var next = DequeueOrReadPasteKey();
                consumed.Add(next);

                if (next.Alt || next.Control)
                {
                    PrependQueuedKeys(consumed);
                    return false;
                }

                char ch = next.KeyChar;
                if ((ch >= '0' && ch <= '9') || ch == ';')
                {
                    paramBuf[paramLen++] = ch;
                    continue;
                }

                if (ch == '~' || ch == 'u')
                {
                    finalChar = ch;
                    break;
                }

                PrependQueuedKeys(consumed);
                return false;
            }

            if (finalChar == '\0' || paramLen == 0)
            {
                PrependQueuedKeys(consumed);
                return false;
            }

            if (TryParseExtendedCsiSequence(paramBuf.Slice(0, paramLen), finalChar, out PSKeyInfo translated))
            {
                key = translated;
                return true;
            }

            PrependQueuedKeys(consumed);
            return false;
        }

        internal static bool TryParseExtendedCsiSequence(ReadOnlySpan<char> parameters, char finalChar, out PSKeyInfo translated)
        {
            translated = null;

            int mod;
            int codepoint;

            if (finalChar == '~')
            {
                // xterm modifyOtherKeys: 27;<modifier>;<codepoint>~
                int firstSemi = parameters.IndexOf(';');
                if (firstSemi <= 0)
                {
                    return false;
                }

                var rest = parameters.Slice(firstSemi + 1);
                int secondSemi = rest.IndexOf(';');
                if (secondSemi <= 0 || secondSemi == rest.Length - 1)
                {
                    return false;
                }

                if (!int.TryParse(parameters.Slice(0, firstSemi), NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) ||
                    prefix != 27 ||
                    !int.TryParse(rest.Slice(0, secondSemi), NumberStyles.None, CultureInfo.InvariantCulture, out mod) ||
                    !int.TryParse(rest.Slice(secondSemi + 1), NumberStyles.None, CultureInfo.InvariantCulture, out codepoint))
                {
                    return false;
                }
            }
            else if (finalChar == 'u')
            {
                // CSI u (fixterms / kitty keyboard protocol): <codepoint>;<modifier>u
                int semi = parameters.IndexOf(';');
                if (semi <= 0 || semi == parameters.Length - 1)
                {
                    return false;
                }

                if (!int.TryParse(parameters.Slice(0, semi), NumberStyles.None, CultureInfo.InvariantCulture, out codepoint) ||
                    !int.TryParse(parameters.Slice(semi + 1), NumberStyles.None, CultureInfo.InvariantCulture, out mod))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            // Standard xterm CSI modifier value is 1 + bitmask (Shift=1, Alt=2, Ctrl=4) => 2..8.
            if (mod < 2 || mod > 8 || codepoint <= 0)
            {
                return false;
            }

            int mask = mod - 1;
            bool shift = (mask & 1) != 0;
            bool alt = (mask & 2) != 0;
            bool ctrl = (mask & 4) != 0;

            ConsoleKeyInfo cki;
            switch (codepoint)
            {
                case 13: // Enter / CR
                    cki = new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift, alt, ctrl);
                    break;
                case 9: // Tab
                    cki = new ConsoleKeyInfo('\t', ConsoleKey.Tab, shift, alt, ctrl);
                    break;
                case 27: // Escape
                    cki = new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, shift, alt, ctrl);
                    break;
                case 8:
                case 127: // Backspace
                    cki = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, shift, alt, ctrl);
                    break;
                case 32: // Space
                    cki = new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, shift, alt, ctrl);
                    break;
                default:
                    if ((codepoint >= 'a' && codepoint <= 'z') || (codepoint >= 'A' && codepoint <= 'Z'))
                    {
                        char ch = (char)codepoint;
                        char upper = char.ToUpperInvariant(ch);
                        ConsoleKey ck = ConsoleKey.A + (upper - 'A');
                        char keyChar = ctrl ? (char)(upper - 'A' + 1) : ch;
                        cki = new ConsoleKeyInfo(keyChar, ck, shift, alt, ctrl);
                    }
                    else if (codepoint >= 33 && codepoint <= 126)
                    {
                        cki = new ConsoleKeyInfo((char)codepoint, (ConsoleKey)0, shift, alt, ctrl);
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }

            translated = PSKeyInfo.FromConsoleKeyInfo(cki);
            return true;
        }

        /// <summary>
        /// Normalize raw Unix LF (<c>0x0A</c>) reported by .NET 7+'s <c>Console.ReadKey()</c> as
        /// <c>(Key=Enter, KeyChar='\n', Modifiers=Control)</c> (<see cref="Keys.CtrlEnter"/>) back
        /// to <see cref="Keys.Enter"/>.
        ///
        /// When a native child process runs on Unix (e.g. <c>sleep 2</c>), .NET restores cooked
        /// terminal mode (<c>ICANON | ICRNL</c>), so typing ahead and pressing Enter queues
        /// <c>0x0A</c> instead of <c>0x0D</c>. Real <c>Ctrl+Enter</c> on modern Unix terminals
        /// arrives as a CSI u / modifyOtherKeys sequence and is decoded later by
        /// <see cref="TryTranslateExtendedCsiKey"/>, so normalizing raw <see cref="Keys.CtrlEnter"/>
        /// fixes queued type-ahead commands (and standard Unix <c>Ctrl+J</c> accept-line) without
        /// breaking extended <c>Ctrl+Enter</c>.
        /// </summary>
        internal static bool TryNormalizeUnixLineFeed(ref PSKeyInfo key, bool isUnix)
        {
            if (isUnix && key == Keys.CtrlEnter)
            {
                key = Keys.Enter;
                return true;
            }

            return false;
        }
    }
}
