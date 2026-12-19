/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private bool _bracketedPasteModeEnabled;

        private void EnableBracketedPasteMode()
        {
            if (_bracketedPasteModeEnabled ||
                !Options.EnableBracketedPaste ||
                IsRunningCI(_console) ||
                _console is PlatformWindows.LegacyWin32Console ||
                Console.IsOutputRedirected)
            {
                return;
            }

            _console.Write("\x1b[?2004h");
            _bracketedPasteModeEnabled = true;
        }

        private void DisableBracketedPasteMode()
        {
            if (!_bracketedPasteModeEnabled)
            {
                return;
            }

            _bracketedPasteModeEnabled = false;
            try
            {
                _console.Write("\x1b[?2004l");
            }
            catch
            {
            }
        }

        private static bool IsBracketedPasteEscapeKey(PSKeyInfo key)
        {
            return key == Keys.Escape
                || (key.KeyChar == '\x1b' && !key.Alt && !key.Control);
        }

        private static bool IsBracketedPasteAltOpenBracket(PSKeyInfo key)
        {
            return key.Alt && !key.Control
                && (string.Equals(key.KeyStr, "Alt+[", StringComparison.Ordinal) || key.KeyChar == '[');
        }

        private static bool IsBracketedPasteChar(PSKeyInfo key, char expected)
        {
            return key.KeyChar == expected && !key.Alt && !key.Control;
        }

        private PSKeyInfo DequeueOrReadPasteKey()
        {
            if (_queuedKeys.Count > 0)
            {
                return _queuedKeys.Dequeue();
            }

            return ReadKey(allowDeferredRender: false, normalizeUnixLineFeed: false);
        }

        private void PrependQueuedKeys(IReadOnlyList<PSKeyInfo> keys)
        {
            if (keys.Count == 0)
            {
                return;
            }

            if (_queuedKeys.Count == 0)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    _queuedKeys.Enqueue(keys[i]);
                }
                return;
            }

            var existing = new List<PSKeyInfo>(_queuedKeys);
            _queuedKeys.Clear();
            for (int i = 0; i < keys.Count; i++)
            {
                _queuedKeys.Enqueue(keys[i]);
            }
            for (int i = 0; i < existing.Count; i++)
            {
                _queuedKeys.Enqueue(existing[i]);
            }
        }

        private static void AppendPastedKey(StringBuilder sb, PSKeyInfo key, ref bool lastWasCR)
        {
            AppendPastedKey(sb, key, ref lastWasCR, isUnix: !RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        }

        internal static void AppendPastedKey(StringBuilder sb, PSKeyInfo key, ref bool lastWasCR, bool isUnix)
        {
            // Check Enter/CR before KeyChar == '\n' because PSKeyInfo.Enter.KeyChar is '\n'.
            if (key == Keys.Enter || key == Keys.CtrlM || key.KeyChar == '\r')
            {
                sb.Append('\n');
                lastWasCR = true;
                return;
            }

            // On Unix, .NET 7+ StdInReader reports raw LF (0x0A) as (Key=Enter, Char='\n', Mod=Control)
            // which becomes Keys.CtrlEnter; treat it as LF so CRLF pastes deduplicate cleanly and
            // standalone LF pastes preserve newlines.
            if (key == Keys.CtrlJ || key.KeyChar == '\n' || (isUnix && key == Keys.CtrlEnter))
            {
                if (!lastWasCR)
                {
                    sb.Append('\n');
                }
                lastWasCR = false;
                return;
            }

            lastWasCR = false;

            if (key == Keys.Tab || key == Keys.CtrlI || key.KeyChar == '\t')
            {
                sb.Append("    ");
                return;
            }

            if (IsBracketedPasteAltOpenBracket(key))
            {
                sb.Append('[');
                return;
            }

            if (key.KeyChar >= ' ')
            {
                sb.Append(key.KeyChar);
            }
        }

        private static void FlushPendingEndMarker(StringBuilder sb, List<PSKeyInfo> pendingEndKeys, ref bool lastWasCR)
        {
            for (int i = 0; i < pendingEndKeys.Count; i++)
            {
                var k = pendingEndKeys[i];
                if (IsBracketedPasteEscapeKey(k))
                {
                    continue;
                }
                AppendPastedKey(sb, k, ref lastWasCR);
            }
            pendingEndKeys.Clear();
        }

        internal bool _forceEnableUnbracketedPasteForTest;

        private bool HasQueuedKey()
        {
            return _queuedKeys.Count > 0 || _console.KeyAvailable;
        }

        internal bool HasQueuedNonTabKey()
        {
            if (_queuedKeys.Count > 0)
            {
                foreach (var k in _queuedKeys)
                {
                    if (k != Keys.Tab)
                    {
                        return true;
                    }
                }
                return false;
            }

            return _console.KeyAvailable;
        }

        private bool IsUnbracketedPasteEnabled()
        {
            if (!Options.EnableBracketedPaste)
            {
                return false;
            }

            if (_forceEnableUnbracketedPasteForTest)
            {
                return true;
            }

            // Unix terminals natively support DECSET 2004 bracketed paste (\x1b[200~...\x1b[201~),
            // which TryHandleBracketedPaste handles deterministically before this method runs.
            // Only Windows ConPTY without ENABLE_VIRTUAL_TERMINAL_INPUT needs unbracketed burst
            // coalescing; gating to Windows avoids ever interfering with Unix type-ahead.
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !IsRunningCI(_console);
        }

        private bool IsUnbracketedPasteBurst()
        {
            return IsUnbracketedPasteEnabled() && HasQueuedKey();
        }

        private static bool IsUnbracketedPastePrintable(PSKeyInfo key)
        {
            if (key.KeyChar < ' ')
            {
                return false;
            }

            // Keys.KeyInfoAsString already normalizes AltGr (Ctrl+Alt on non-US keyboards, e.g.
            // '\', '@', '{', '}', '[', ']', '~', '$') and Shift into a single-char KeyStr while
            // leaving PSKeyInfo.Control/Alt set from the raw Win32 modifiers. Checking KeyStr
            // accepts AltGr characters cleanly without matching real Ctrl+/Alt+ shortcuts.
            if (key.KeyStr.Length == 1)
            {
                return true;
            }

            return string.Equals(key.KeyStr, "Spacebar", StringComparison.Ordinal) && !key.Control && !key.Alt;
        }

        private static bool IsUnbracketedPasteCR(PSKeyInfo key)
        {
            return key == Keys.Enter || key == Keys.CtrlM || key.KeyChar == '\r';
        }

        private static bool IsUnbracketedPasteLF(PSKeyInfo key)
        {
            return key == Keys.CtrlJ || key.KeyChar == '\n';
        }

        /// <summary>
        /// In unbracketed terminal paste bursts (such as Windows Terminal ConPTY without
        /// ENABLE_VIRTUAL_TERMINAL_INPUT), drain immediately-queued printable characters,
        /// internal newlines, and indented Tabs into a single atomic <see cref="Insert(string)"/>
        /// edit so pasting is a single undo step and never triggers premature line execution,
        /// completion, auto-pair duplication, or custom scriptblock handlers mid-paste.
        /// Strictly non-blocking: trailing Enter/Tab with no further pasteable text queued is
        /// left in <see cref="_queuedKeys"/> so fast type-ahead executes or completes normally.
        /// </summary>
        private bool TryHandleUnbracketedPasteKey(PSKeyInfo key)
        {
            if (!IsUnbracketedPasteEnabled() || InViCommandMode() || !HasQueuedKey())
            {
                return false;
            }

            bool firstIsTab = key == Keys.Tab;
            if (!firstIsTab && !IsUnbracketedPastePrintable(key))
            {
                return false;
            }

            var pasted = new StringBuilder();
            int pendingTabs = 0;
            int drainedExtra = 0;

            if (firstIsTab)
            {
                pendingTabs = 1;
            }
            else
            {
                pasted.Append(key.KeyChar);
            }

            int TabsToRequeue() => (firstIsTab && pasted.Length == 0) ? pendingTabs - 1 : pendingTabs;

            PSKeyInfo lookahead = null;

            while (true)
            {
                if (lookahead == null && !HasQueuedKey())
                {
                    // When already mid-paste in a real console, allow a brief 1-4ms grace window
                    // so ConPTY can flush the next buffer chunk of a long paste into the same edit.
                    if (drainedExtra >= 1 && !IsRunningCI(_console))
                    {
                        for (int wait = 0; wait < 4 && !HasQueuedKey(); wait++)
                        {
                            Thread.Sleep(1);
                        }
                    }

                    if (!HasQueuedKey())
                    {
                        break;
                    }
                }

                PSKeyInfo next = lookahead ?? DequeueOrReadPasteKey();
                lookahead = null;

                if (next == Keys.Tab)
                {
                    pendingTabs++;
                    continue;
                }

                if (IsUnbracketedPastePrintable(next))
                {
                    if (pendingTabs > 0)
                    {
                        for (int t = 0; t < pendingTabs; t++)
                        {
                            pasted.Append("    ");
                        }
                        drainedExtra += pendingTabs;
                        pendingTabs = 0;
                    }

                    pasted.Append(next.KeyChar);
                    drainedExtra++;
                    continue;
                }

                if (IsUnbracketedPasteCR(next) || IsUnbracketedPasteLF(next))
                {
                    if (!HasQueuedKey())
                    {
                        // Trailing Enter/newline at the end of the queue: keep it queued so
                        // fast type-ahead (`ls<Enter>`) executes instead of inserting a newline.
                        RequeuePendingTabsAndKey(TabsToRequeue(), next);
                        pendingTabs = 0;
                        break;
                    }

                    PSKeyInfo afterNewline = DequeueOrReadPasteKey();
                    if (IsUnbracketedPasteCR(next) && IsUnbracketedPasteLF(afterNewline))
                    {
                        if (!HasQueuedKey())
                        {
                            // Trailing CRLF at the end of a paste: keep Enter queued.
                            RequeuePendingTabsAndKey(TabsToRequeue(), next);
                            pendingTabs = 0;
                            break;
                        }

                        // Consume the LF of CRLF and inspect the next key uniformly below.
                        afterNewline = DequeueOrReadPasteKey();
                    }

                    // Internal newline followed by another queued key: only treat it as a pasted
                    // newline if the following key is actually part of the paste (printable, Tab,
                    // or another newline); otherwise stop and preserve normal key processing.
                    if (IsUnbracketedPastePrintable(afterNewline) ||
                        afterNewline == Keys.Tab ||
                        IsUnbracketedPasteCR(afterNewline) ||
                        IsUnbracketedPasteLF(afterNewline))
                    {
                        if (pendingTabs > 0)
                        {
                            for (int t = 0; t < pendingTabs; t++)
                            {
                                pasted.Append("    ");
                            }
                            drainedExtra += pendingTabs;
                            pendingTabs = 0;
                        }
                        pasted.Append('\n');
                        drainedExtra++;
                        lookahead = afterNewline;
                        continue;
                    }

                    RequeuePendingTabsAndKeys(TabsToRequeue(), next, afterNewline);
                    pendingTabs = 0;
                    break;
                }

                // Non-pasteable key (Ctrl/Alt/Arrow/Backspace/Escape): stop draining and re-queue.
                RequeuePendingTabsAndKey(TabsToRequeue(), next);
                pendingTabs = 0;
                break;
            }

            if (pendingTabs > 0)
            {
                // Trailing Tab(s) with no pasteable text after them: preserve Tab completion.
                RequeuePendingTabs(TabsToRequeue());
                if (firstIsTab && pasted.Length == 0)
                {
                    return false;
                }
            }

            if (drainedExtra == 0)
            {
                // Only the initial single printable char was seen (e.g. followed by Backspace or
                // trailing Enter); fall through to normal SelfInsert/AutoPair/AutoCase handling.
                return false;
            }

            string textToPaste = pasted.ToString();
            if (_visualSelectionCommandCount > 0)
            {
                GetRegion(out var start, out var length);
                Replace(start, length, textToPaste);
            }
            else
            {
                InsertUnbracketedPaste(textToPaste);
            }

            return true;
        }

        private void RequeuePendingTabs(int tabCount)
        {
            if (tabCount <= 0)
            {
                return;
            }

            var keys = new List<PSKeyInfo>(tabCount);
            for (int i = 0; i < tabCount; i++)
            {
                keys.Add(Keys.Tab);
            }
            PrependQueuedKeys(keys);
        }

        private void RequeuePendingTabsAndKey(int tabCount, PSKeyInfo key)
        {
            var keys = new List<PSKeyInfo>(tabCount + 1);
            for (int i = 0; i < tabCount; i++)
            {
                keys.Add(Keys.Tab);
            }
            keys.Add(key);
            PrependQueuedKeys(keys);
        }

        private void RequeuePendingTabsAndKeys(int tabCount, PSKeyInfo first, PSKeyInfo second)
        {
            var keys = new List<PSKeyInfo>(tabCount + 2);
            for (int i = 0; i < tabCount; i++)
            {
                keys.Add(Keys.Tab);
            }
            keys.Add(first);
            keys.Add(second);
            PrependQueuedKeys(keys);
        }

        /// <summary>
        /// Detect and consume a terminal bracketed paste sequence (<c>\x1b[200~</c> ... <c>\x1b[201~</c>).
        /// Supports both raw <c>Escape + '['</c> sequences (Windows VT / tests) and <c>Alt + '['</c>
        /// sequences (Unix .NET StdInReader).
        /// </summary>
        private bool TryHandleBracketedPaste(PSKeyInfo firstKey)
        {
            if (!Options.EnableBracketedPaste)
            {
                return false;
            }

            bool sawEscapeOnly = IsBracketedPasteEscapeKey(firstKey);
            bool sawAltBracket = !sawEscapeOnly && IsBracketedPasteAltOpenBracket(firstKey);
            if (!sawEscapeOnly && !sawAltBracket)
            {
                return false;
            }

            // Never introduce latency for a standalone Escape or Alt+[ keypress.
            if (_queuedKeys.Count == 0 && !_console.KeyAvailable)
            {
                return false;
            }

            var consumed = new List<PSKeyInfo>(5);

            // Match the remaining characters of ESC [ 2 0 0 ~.
            string expected = sawEscapeOnly ? "[200~" : "200~";
            for (int i = 0; i < expected.Length; i++)
            {
                if (_queuedKeys.Count == 0 && !_console.KeyAvailable)
                {
                    if (i > 0 && !IsRunningCI(_console))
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
                if (!IsBracketedPasteChar(next, expected[i]))
                {
                    PrependQueuedKeys(consumed);
                    return false;
                }
            }

            // Matched \x1b[200~ — accumulate pasted text literally until \x1b[201~.
            var pasted = new StringBuilder();
            var pendingEndKeys = new List<PSKeyInfo>(6);
            int endState = 0; // 0: body, 1: ESC, 2: ESC[, 3: ESC[2, 4: ESC[20, 5: ESC[201
            bool lastWasCR = false;

            while (true)
            {
                var key = DequeueOrReadPasteKey();

                // Safety hatch so a truncated paste missing \x1b[201~ can never trap the user.
                if (key == Keys.CtrlC)
                {
                    return true;
                }

                reprocess:
                switch (endState)
                {
                    case 0:
                        if (IsBracketedPasteEscapeKey(key))
                        {
                            pendingEndKeys.Add(key);
                            endState = 1;
                            continue;
                        }
                        if (IsBracketedPasteAltOpenBracket(key))
                        {
                            pendingEndKeys.Add(key);
                            endState = 2;
                            continue;
                        }
                        AppendPastedKey(pasted, key, ref lastWasCR);
                        break;

                    case 1:
                        if (IsBracketedPasteChar(key, '['))
                        {
                            pendingEndKeys.Add(key);
                            endState = 2;
                            continue;
                        }
                        FlushPendingEndMarker(pasted, pendingEndKeys, ref lastWasCR);
                        endState = 0;
                        goto reprocess;

                    case 2:
                        if (IsBracketedPasteChar(key, '2'))
                        {
                            pendingEndKeys.Add(key);
                            endState = 3;
                            continue;
                        }
                        FlushPendingEndMarker(pasted, pendingEndKeys, ref lastWasCR);
                        endState = 0;
                        goto reprocess;

                    case 3:
                        if (IsBracketedPasteChar(key, '0'))
                        {
                            pendingEndKeys.Add(key);
                            endState = 4;
                            continue;
                        }
                        FlushPendingEndMarker(pasted, pendingEndKeys, ref lastWasCR);
                        endState = 0;
                        goto reprocess;

                    case 4:
                        if (IsBracketedPasteChar(key, '1'))
                        {
                            pendingEndKeys.Add(key);
                            endState = 5;
                            continue;
                        }
                        FlushPendingEndMarker(pasted, pendingEndKeys, ref lastWasCR);
                        endState = 0;
                        goto reprocess;

                    case 5:
                        if (IsBracketedPasteChar(key, '~'))
                        {
                            goto done;
                        }
                        FlushPendingEndMarker(pasted, pendingEndKeys, ref lastWasCR);
                        endState = 0;
                        goto reprocess;
                }
            }

            done:
            // Strip trailing newlines so pasting a copied line or block doesn't leave
            // an unwanted blank continuation line at the bottom of the buffer.
            while (pasted.Length > 0 && pasted[pasted.Length - 1] == '\n')
            {
                pasted.Length--;
            }

            if (pasted.Length > 0)
            {
                string textToPaste = pasted.ToString();
                if (_visualSelectionCommandCount > 0)
                {
                    GetRegion(out var start, out var length);
                    Replace(start, length, textToPaste);
                }
                else
                {
                    Insert(textToPaste);
                }
            }

            return true;
        }
    }
}
