using KeyValue.Runtime;
using System.Collections.Generic;
using WaypointQueue.State;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Per-locomotive Undo / Redo history for queue edits.
    /// </summary>
    internal class QueueUndoService
    {
        private const int MaxDepth = 20;

        private readonly Dictionary<string, List<Value>> _undoByLoco = [];
        private readonly Dictionary<string, List<Value>> _redoByLoco = [];

        public void RecordSnapshot(LocoWaypointState state)
        {
            if (state == null || string.IsNullOrEmpty(state.LocomotiveId)) return;
            Value snap = state.ToPropertyValue();
            if (!_undoByLoco.TryGetValue(state.LocomotiveId, out var stack))
            {
                stack = [];
                _undoByLoco[state.LocomotiveId] = stack;
            }
            stack.Add(snap);
            if (stack.Count > MaxDepth) stack.RemoveAt(0);
            _redoByLoco.Remove(state.LocomotiveId);
        }

        public bool CanUndo(string locoId) => !string.IsNullOrEmpty(locoId) && _undoByLoco.TryGetValue(locoId, out var s) && s.Count > 0;
        public bool CanRedo(string locoId) => !string.IsNullOrEmpty(locoId) && _redoByLoco.TryGetValue(locoId, out var s) && s.Count > 0;

        public LocoWaypointState PopUndo(string locoId, LocoWaypointState current)
        {
            if (!CanUndo(locoId)) return null;
            var undoStack = _undoByLoco[locoId];
            Value prev = undoStack[undoStack.Count - 1];
            undoStack.RemoveAt(undoStack.Count - 1);

            if (current != null)
            {
                if (!_redoByLoco.TryGetValue(locoId, out var redoStack))
                {
                    redoStack = [];
                    _redoByLoco[locoId] = redoStack;
                }
                redoStack.Add(current.ToPropertyValue());
                if (redoStack.Count > MaxDepth) redoStack.RemoveAt(0);
            }

            return LocoWaypointState.FromPropertyValue(prev);
        }

        public LocoWaypointState PopRedo(string locoId, LocoWaypointState current)
        {
            if (!CanRedo(locoId)) return null;
            var redoStack = _redoByLoco[locoId];
            Value next = redoStack[redoStack.Count - 1];
            redoStack.RemoveAt(redoStack.Count - 1);

            if (current != null)
            {
                if (!_undoByLoco.TryGetValue(locoId, out var undoStack))
                {
                    undoStack = [];
                    _undoByLoco[locoId] = undoStack;
                }
                undoStack.Add(current.ToPropertyValue());
                if (undoStack.Count > MaxDepth) undoStack.RemoveAt(0);
            }

            return LocoWaypointState.FromPropertyValue(next);
        }

        public void ClearAll()
        {
            _undoByLoco.Clear();
            _redoByLoco.Clear();
        }
    }
}
