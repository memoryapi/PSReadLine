/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using Microsoft.PowerShell.Internal;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private class DisplayBlockBase
        {
            internal PSConsoleReadLine Singleton;
            internal int Top;

            protected void MoveCursorDown(int cnt)
            {
                IConsole console = Singleton._console;
                while (cnt-- > 0)
                {
                    console.Write("\n");
                }
            }

            protected void AdjustForActualScroll(int scrollCnt)
            {
                if (scrollCnt > 0)
                {
                    Top -= scrollCnt;
                    _singleton._initialY -= scrollCnt;
                    _savedCursorTop -= scrollCnt;
                    OnScrolled(scrollCnt);
                }
            }

            protected void AdjustForPossibleScroll(int cnt)
            {
                IConsole console = Singleton._console;
                var scrollCnt = console.CursorTop + cnt + 1 - console.BufferHeight;
                if (scrollCnt > 0)
                {
                    Top -= scrollCnt;
                    _singleton._initialY -= scrollCnt;
                    _savedCursorTop -= scrollCnt;
                    OnScrolled(scrollCnt);
                }
            }

            protected virtual void OnScrolled(int scrollCnt)
            {
            }

            protected void MoveCursorToStartDrawingPosition(IConsole console)
            {
                // Calculate the coord to place the cursor at the end of current input.
                Point bufferEndPoint = Singleton.ConvertOffsetToPoint(Singleton._buffer.Length);
                // Top must be initialized before any possible adjustment by 'AdjustForPossibleScroll' or 'AdjustForActualScroll',
                // otherwise its value would be corrupted and cause rendering issue.
                Top = bufferEndPoint.Y + 1;

                if (bufferEndPoint.Y >= console.BufferHeight)
                {
                    // The input happens to end at the very last cell of the current buffer, so 'bufferEndPoint' is pointing to
                    // the first cell at one line below the current buffer, and thus we need to scroll up the buffer.
                    int extraLines = bufferEndPoint.Y - console.BufferHeight + 2;
                    console.SetCursorPosition(Math.Max(0, console.BufferWidth - 1), Math.Max(0, console.BufferHeight - 1));
                    // Scroll the buffer so the cursor is placed at the start of the first line after 'bufferEndPoint'.
                    MoveCursorDown(extraLines);
                    bufferEndPoint.Y -= extraLines;
                    AdjustForActualScroll(extraLines);
                }
                else
                {
                    // Move the cursor to the end of our input (clamped safely for small/resized buffers).
                    int clampedX = Math.Max(0, Math.Min(bufferEndPoint.X, console.BufferWidth - 1));
                    int clampedY = Math.Max(0, Math.Min(bufferEndPoint.Y, console.BufferHeight - 1));
                    console.SetCursorPosition(clampedX, clampedY);
                    // Move cursor to the start of the first line after our input (after 'bufferEndPoint').
                    AdjustForPossibleScroll(1);
                    MoveCursorDown(1);
                }
            }

            private int _savedCursorLeft;
            private int _savedCursorTop;

            public void SaveCursor()
            {
                IConsole console = Singleton._console;
                _savedCursorLeft = console.CursorLeft;
                _savedCursorTop = console.CursorTop;
            }

            public void RestoreCursor()
            {
                IConsole console = Singleton._console;
                int top = Math.Max(0, Math.Min(_savedCursorTop, console.BufferHeight - 1));
                int left = Math.Max(0, Math.Min(_savedCursorLeft, console.BufferWidth - 1));
                console.SetCursorPosition(left, top);
            }
        }
    }
}
