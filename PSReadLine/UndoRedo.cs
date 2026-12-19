/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Microsoft.PowerShell
{
    public partial class PSConsoleReadLine
    {
        private void RemoveEditsAfterUndo()
        {
            // If there is some sort of edit after an undo, forget
            // any edit items that were undone.
            int removeCount = _edits.Count - _undoEditIndex;
            if (removeCount > 0)
            {
                _edits.RemoveRange(_undoEditIndex, removeCount);
                if (_edits.Count < _editGroupStart)
                {
                    // Reset the group start index if any edits after setting the start mark were undone.
                    _editGroupStart = -1;
                }
            }
        }

        private long _lastUnbracketedPasteTicks;

        /// <summary>
        /// Insert an unbracketed terminal paste chunk. If another unbracketed paste chunk
        /// arrived at the exact end of the previous one within a short window (e.g. ConPTY
        /// splitting a large paste across multiple buffer flushes), coalesce them into one
        /// single undoable <see cref="EditItemInsertString"/>.
        /// </summary>
        internal void InsertUnbracketedPaste(string text)
        {
            text = text.Replace("\r\n", "\n");
            if (text.Length == 0)
            {
                _canCoalesceInsert = false;
                return;
            }

            const long PasteChunkWindowMs = 60;
            long now = Stopwatch.GetTimestamp();
            long elapsedMs = _lastUnbracketedPasteTicks == 0
                ? long.MaxValue
                : (now - _lastUnbracketedPasteTicks) * 1000 / Stopwatch.Frequency;

            bool coalesced = !InViEditMode()
                && _editGroupStart < 0
                && _searchHistoryCommandCount == 0
                && elapsedMs <= PasteChunkWindowMs
                && _undoEditIndex == _edits.Count
                && _edits.Count > 0
                && _edits[_edits.Count - 1] is EditItemInsertString prevPaste
                && prevPaste.IsUnbracketedPasteChunk
                && !prevPaste.Replaceable
                && _current == prevPaste.EndPosition;

            if (coalesced)
            {
                if (_statusIsErrorMessage)
                {
                    ClearStatusMessage(render: true);
                }
                ((EditItemInsertString)_edits[_edits.Count - 1]).AppendString(text);
                _canCoalesceInsert = false;
            }
            else
            {
                SaveEditItem(EditItemInsertString.CreateUnbracketedPaste(text, _current));
            }

            _lastUnbracketedPasteTicks = now;

            if (_current == _buffer.Length)
            {
                _buffer.Append(text);
            }
            else
            {
                _buffer.Insert(_current, text);
            }
            _current += text.Length;
            Render();
        }

        private void SaveEditItem(EditItem editItem)
        {
            _canCoalesceInsert = false;
            _lastUnbracketedPasteTicks = 0;

            if (_statusIsErrorMessage)
            {
                // After an edit, clear the error message
                ClearStatusMessage(render: true);
            }

            if (IsLastEditItemReplaceable)
            {
                int lastEditIndex = _edits.Count - 1;
                if (editItem.Replaceable)
                {
                    if (_edits[lastEditIndex] is GroupedEdit groupedEdit)
                    {
                        var groupedEdits = groupedEdit._groupedEditItems;
                        groupedEdits[groupedEdits.Count - 1] = editItem;
                    }
                    else
                    {
                        _edits[lastEditIndex] = editItem;
                    }

                    return;
                }

                _edits[lastEditIndex].Replaceable = false;
            }

            _edits.Add(editItem);
            _undoEditIndex = _edits.Count;
        }

        /// <summary>
        /// Save a single-character pure insertion using Fish's insertion-coalescing rules:
        /// consecutive non-space characters typed at the end of the previous coalescable
        /// insertion merge into the same undo step, while ASCII space starts a fresh step
        /// that subsequent non-space characters attach to (e.g. "echo", " hello", " world").
        /// Vi mode and explicit edit groups bypass coalescing to preserve modal/group undo.
        /// </summary>
        private void SaveCoalescableCharInsert(char c, int position)
        {
            bool allowCoalesce = !InViEditMode() && _editGroupStart < 0 && _searchHistoryCommandCount == 0;
            if (allowCoalesce &&
                _canCoalesceInsert &&
                c != ' ' &&
                _undoEditIndex == _edits.Count &&
                _edits.Count > 0 &&
                _edits[_edits.Count - 1] is EditItemInsertString prevInsert &&
                prevInsert.IsCoalescable &&
                !prevInsert.Replaceable &&
                position == prevInsert.EndPosition)
            {
                if (_statusIsErrorMessage)
                {
                    ClearStatusMessage(render: true);
                }

                prevInsert.AppendChar(c);
                return;
            }

            if (allowCoalesce)
            {
                SaveEditItem(EditItemInsertString.CreateCoalescable(c, position));
                _canCoalesceInsert = true;
            }
            else
            {
                SaveEditItem(EditItemInsertChar.Create(c, position));
            }
        }

        private void StartEditGroup()
        {
            if (_editGroupStart != -1)
            {
                // Nesting not supported.
                throw new InvalidOperationException();
            }

            _canCoalesceInsert = false;
            RemoveEditsAfterUndo();
            _editGroupStart = _edits.Count;
        }

        private void EndEditGroup(Action<ConsoleKeyInfo?, object> instigator = null, object instigatorArg = null)
        {
            _canCoalesceInsert = false;

            // Remove the undone edits when closing an edit group, so the generated group
            // doesn't contain those edits that were already undone.
            RemoveEditsAfterUndo();

            // If any edits before the start mark were done, the start mark will be reset
            // and no need to generate the edit group.
            if (_editGroupStart < 0)
            {
                return;
            }

            var groupEditCount = _edits.Count - _editGroupStart;

            // It's possible that just enough edits were undone and now 'groupEditCount' is 0.
            // We don't generate the edit group in that case.
            if (groupEditCount > 0)
            {
                var groupedEditItems = _edits.GetRange(_editGroupStart, groupEditCount);
                _edits.RemoveRange(_editGroupStart, groupEditCount);
                SaveEditItem(GroupedEdit.Create(groupedEditItems, instigator, instigatorArg));
            }
            _editGroupStart = -1;
        }

        private bool IsLastEditItemReplaceable
        {
            get
            {
                RemoveEditsAfterUndo();

                int lastEditIndex = _edits.Count - 1;
                return lastEditIndex >= 0 && _edits[lastEditIndex].Replaceable;
            }
        }

        /// <summary>
        /// Undo a previous edit.
        /// </summary>
        public static void Undo(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (_singleton._undoEditIndex > 0)
            {
                if (_singleton._statusIsErrorMessage)
                {
                    // After an edit, clear the error message
                    _singleton.ClearStatusMessage(render: false);
                }

                var edit = _singleton._edits[_singleton._undoEditIndex - 1];
                edit._cursorBeforeUndo = _singleton._current;
                edit.Undo();
                _singleton._undoEditIndex--;
                _singleton._canCoalesceInsert = false;
                _singleton._lastUnbracketedPasteTicks = 0;

                if (_singleton._options.EditMode == EditMode.Vi && _singleton._current >= _singleton._buffer.Length)
                {
                    _singleton._current = Math.Max(0, _singleton._buffer.Length + ViEndOfLineFactor);
                }
                _singleton.Render();
            }
            else
            {
                Ding();
            }
        }

        /// <summary>
        /// Undo an undo.
        /// </summary>
        public static void Redo(ConsoleKeyInfo? key = null, object arg = null)
        {
            if (_singleton._undoEditIndex < _singleton._edits.Count)
            {
                var edit = _singleton._edits[_singleton._undoEditIndex];
                edit.Redo();
                if (edit._cursorBeforeUndo.HasValue)
                {
                    _singleton._current = Math.Max(0, Math.Min(edit._cursorBeforeUndo.Value, _singleton._buffer.Length));
                }
                if (_singleton._options.EditMode == EditMode.Vi && _singleton._current >= _singleton._buffer.Length)
                {
                    _singleton._current = Math.Max(0, _singleton._buffer.Length + ViEndOfLineFactor);
                }
                _singleton._undoEditIndex++;
                _singleton._canCoalesceInsert = false;
                _singleton._lastUnbracketedPasteTicks = 0;
                _singleton.Render();
            }
            else
            {
                Ding();
            }
        }

        internal abstract class EditItem
        {
            public Action<ConsoleKeyInfo?, object> _instigator;
            public object _instigatorArg;
            internal int? _cursorBeforeUndo;

            public abstract void Undo();
            public abstract void Redo();
            public virtual bool Replaceable { get; set; }
        }

        [DebuggerDisplay("Insert '{_insertedCharacter}' ({_insertStartPosition})")]
        class EditItemInsertChar : EditItem
        {
            // The character inserted is not needed for undo, only for redo
            private char _insertedCharacter;
            private int _insertStartPosition;

            public static EditItem Create(char character, int position)
            {
                return new EditItemInsertChar
                {
                    _insertedCharacter = character,
                    _insertStartPosition = position
                };
            }

            public override void Undo()
            {
                Debug.Assert(_singleton._buffer[_insertStartPosition] == _insertedCharacter, "Character to undo is not what it should be");
                _singleton._buffer.Remove(_insertStartPosition, 1);
                _singleton._current = _insertStartPosition;
            }

            public override void Redo()
            {
                _singleton._buffer.Insert(_insertStartPosition, _insertedCharacter);
                _singleton._current = _insertStartPosition + 1;
            }
        }

        [DebuggerDisplay("Insert '{InsertedText}' ({_insertStartPosition})")]
        class EditItemInsertString : EditItem
        {
            // The string inserted tells us the length to delete on undo.
            // The contents of the string are only needed for redo.
            private readonly string _insertedString;
            private readonly StringBuilder _coalescedText;
            private readonly int _insertStartPosition;
            private readonly bool _isUnbracketedPasteChunk;

            internal bool IsCoalescable => _coalescedText != null && !_isUnbracketedPasteChunk;
            internal bool IsUnbracketedPasteChunk => _isUnbracketedPasteChunk;
            internal int InsertedLength => _coalescedText != null ? _coalescedText.Length : _insertedString.Length;
            internal int EndPosition => _insertStartPosition + InsertedLength;
            private string InsertedText => _coalescedText != null ? _coalescedText.ToString() : _insertedString;

            protected EditItemInsertString(string str, int position)
            {
                _insertedString = str;
                _insertStartPosition = position;
            }

            private EditItemInsertString(char firstChar, int position)
            {
                _coalescedText = new StringBuilder(16);
                _coalescedText.Append(firstChar);
                _insertStartPosition = position;
            }

            private EditItemInsertString(string initialChunk, int position, bool isUnbracketedPasteChunk)
            {
                _coalescedText = new StringBuilder(initialChunk.Length + 32);
                _coalescedText.Append(initialChunk);
                _insertStartPosition = position;
                _isUnbracketedPasteChunk = isUnbracketedPasteChunk;
            }

            public static EditItem Create(string str, int position)
            {
                return new EditItemInsertString(str, position);
            }

            public static EditItemInsertString CreateCoalescable(char firstChar, int position)
            {
                return new EditItemInsertString(firstChar, position);
            }

            public static EditItemInsertString CreateUnbracketedPaste(string initialChunk, int position)
            {
                return new EditItemInsertString(initialChunk, position, isUnbracketedPasteChunk: true);
            }

            internal void AppendChar(char c)
            {
                Debug.Assert(_coalescedText != null, "AppendChar called on non-coalescable EditItemInsertString");
                _coalescedText.Append(c);
            }

            internal void AppendString(string s)
            {
                Debug.Assert(_coalescedText != null, "AppendString called on non-coalescable EditItemInsertString");
                _coalescedText.Append(s);
            }

            public override void Undo()
            {
                int len = InsertedLength;
                Debug.Assert(_singleton._buffer.ToString(_insertStartPosition, len).Equals(InsertedText),
                    "Character to undo is not what it should be");
                _singleton._buffer.Remove(_insertStartPosition, len);
                _singleton._current = _insertStartPosition;
            }

            public override void Redo()
            {
                string text = InsertedText;
                _singleton._buffer.Insert(_insertStartPosition, text);
                _singleton._current = _insertStartPosition + text.Length;
            }
        }

        [DebuggerDisplay("Insert '{_insertedString}' ({_insertStartPosition}, Anchor: {_insertAnchor})")]
        class EditItemInsertLines : EditItemInsertString
        {
            // in linewise pastes, the _insertAnchor represents the position
            // of the cursor at the time paste was invoked. This is recorded
            // so as to be restored when undoing the paste.
            private readonly int _insertAnchor;

            private EditItemInsertLines(string str, int position, int anchor)
                :base(str, position)
            {
                _insertAnchor = anchor;
            }

            public static EditItem Create(string str, int position, int anchor)
            {
                return new EditItemInsertLines(str, position, anchor);
            }

            public override void Undo()
            {
                base.Undo();
                _singleton._current = _insertAnchor;
            }
        }

        [DebuggerDisplay("Delete '{_deletedString}' ({_deleteStartPosition})")]
        class EditItemDelete : EditItem
        {
            private readonly string _deletedString;
            private readonly int _deleteStartPosition;

            // The undo-delete operation will insert some text starting from the '_deleteStartPosition'.
            // The '_moveCursorToEndWhenUndo' flag specifies whether the cursor should be moved to the end of the inserted text.
            private readonly bool _moveCursorToEndWhenUndo;

            protected EditItemDelete(string str, int position, Action<ConsoleKeyInfo?, object> instigator, object instigatorArg, bool moveCursorToEndWhenUndo)
            {
                _deletedString = str;
                _deleteStartPosition = position;
                _instigator = instigator;
                _instigatorArg = instigatorArg;
                _moveCursorToEndWhenUndo = moveCursorToEndWhenUndo;
            }

            public static EditItem Create(
                string str,
                int position,
                Action<ConsoleKeyInfo?, object> instigator = null,
                object instigatorArg = null,
                bool moveCursorToEndWhenUndo = true)
            {
                return new EditItemDelete(
                    str,
                    position,
                    instigator,
                    instigatorArg,
                    moveCursorToEndWhenUndo);
            }

            public override void Undo()
            {
                _singleton._buffer.Insert(_deleteStartPosition, _deletedString);
                _singleton._current = _moveCursorToEndWhenUndo
                    ? _deleteStartPosition + _deletedString.Length
                    : _deleteStartPosition;
            }

            public override void Redo()
            {
                _singleton._buffer.Remove(_deleteStartPosition, _deletedString.Length);
                _singleton._current = _deleteStartPosition;
            }
        }

        [DebuggerDisplay("DeleteLines '{_deletedString}' ({_deleteStartPosition}, Anchor: {_deleteAnchor})")]
        class EditItemDeleteLines : EditItemDelete
        {
            // in linewise deletes, the _deleteAnchor represents the position
            // of the cursor at the time delete was invoked. This is recorded
            // so as to be restored when undoing the delete.
            private readonly int _deleteAnchor;

            private EditItemDeleteLines(string str, int position, int anchor, Action<ConsoleKeyInfo?, object> instigator, object instigatorArg)
                : base(str, position, instigator, instigatorArg, moveCursorToEndWhenUndo: false)
            {
                _deleteAnchor = anchor;
            }

            public static EditItem Create(string str, int position, int anchor, Action<ConsoleKeyInfo?, object> instigator = null, object instigatorArg = null)
            {
                return new EditItemDeleteLines(str, position, anchor, instigator, instigatorArg);
            }

            public override void Undo()
            {
                base.Undo();
                _singleton._current = _deleteAnchor;
            }
        }

        [DebuggerDisplay("SwapCharacters (position: {_swapPosition})")]
        class EditItemSwapCharacters : EditItem
        {
            private readonly int _swapPosition;

            private EditItemSwapCharacters(int swapPosition)
            {
                _swapPosition = swapPosition;
            }

            public static EditItem Create(int swapPosition)
            { 
                return new EditItemSwapCharacters(swapPosition);
            }

            public override void Redo()
            {
                _singleton.SwapCharactersImpl(_swapPosition);
            }

            public override void Undo()
            {
                _singleton.SwapCharactersImpl(_swapPosition);
            }
        }

        class GroupedEdit : EditItem
        {
            internal List<EditItem> _groupedEditItems;

            public static EditItem Create(List<EditItem> groupedEditItems, Action<ConsoleKeyInfo?, object> instigator = null, object instigatorArg = null)
            {
                return new GroupedEdit
                {
                    _groupedEditItems = groupedEditItems,
                    _instigator = instigator,
                    _instigatorArg = instigatorArg
                };
            }

            public override void Undo()
            {
                for (int i = _groupedEditItems.Count - 1; i >= 0; i--)
                {
                    _groupedEditItems[i].Undo();
                }
            }

            public override void Redo()
            {
                foreach (var editItem in _groupedEditItems)
                {
                    editItem.Redo();
                }
            }

            public override bool Replaceable
            {
                get => _groupedEditItems[_groupedEditItems.Count - 1].Replaceable;
                set => _groupedEditItems[_groupedEditItems.Count - 1].Replaceable = value;
            }
        }
    }
}
