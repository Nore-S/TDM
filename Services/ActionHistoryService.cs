using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TDM.Services
{
    public sealed class ActionRecord
    {
        public string Text { get; init; } = "";
        public Action? Undo { get; init; }

        public override string ToString() => Text;
    }

    public static class ActionHistoryService
    {
        private static readonly object _lock = new();
        private static readonly List<ActionRecord> _actions = new();
        private static readonly Stack<ActionRecord> _redoStack = new();

        private static int _maxItems = 10;
        private static int _droppedCount = 0;

        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TDM"
        );

        private static readonly string PrefFile = Path.Combine(DataDir, "ui_prefs.json");

        public static event Action? HistoryChanged;

        static ActionHistoryService()
        {
            LoadPrefs();
        }

        public static int MaxItems
        {
            get
            {
                lock (_lock)
                    return _maxItems;
            }
        }

        public static int DroppedCount
        {
            get
            {
                lock (_lock)
                    return _droppedCount;
            }
        }

        public static void Log(string action, Action? undo = null)
        {
            if (string.IsNullOrWhiteSpace(action))
                return;

            lock (_lock)
            {
                _actions.Add(
                    new ActionRecord { Text = $"{DateTime.Now:HH:mm:ss}  {action}", Undo = undo }
                );

                _redoStack.Clear();

                while (_actions.Count > _maxItems)
                {
                    _actions.RemoveAt(0);
                    _droppedCount++;
                }
            }

            HistoryChanged?.Invoke();
        }

        public static IReadOnlyList<ActionRecord> GetSnapshot()
        {
            lock (_lock)
            {
                return _actions.ToList();
            }
        }

        public static ActionRecord? UndoLast()
        {
            ActionRecord? record;
            lock (_lock)
            {
                if (_actions.Count == 0)
                    return null;
                record = _actions[_actions.Count - 1];
                if (record.Undo == null)
                    return null;
                _actions.RemoveAt(_actions.Count - 1);
                _redoStack.Push(record);
            }
            record.Undo.Invoke();
            HistoryChanged?.Invoke();
            return record;
        }

        public static bool CanUndo
        {
            get
            {
                lock (_lock)
                    return _actions.Count > 0 && _actions[_actions.Count - 1].Undo != null;
            }
        }

        public static bool CanRedo
        {
            get
            {
                lock (_lock)
                    return _redoStack.Count > 0;
            }
        }

        public static ActionRecord? RedoLast()
        {
            ActionRecord? record;
            lock (_lock)
            {
                if (_redoStack.Count == 0)
                    return null;
                record = _redoStack.Pop();
                _actions.Add(record);
            }
            HistoryChanged?.Invoke();
            return record;
        }

        /// <summary>Undo all actions from index to end (inclusive).</summary>
        public static void UndoFrom(int index)
        {
            lock (_lock)
            {
                for (int i = _actions.Count - 1; i >= index; i--)
                {
                    var rec = _actions[i];
                    _actions.RemoveAt(i);
                    _redoStack.Push(rec);
                    rec.Undo?.Invoke();
                }
            }
            HistoryChanged?.Invoke();
        }

        /// <summary>Redo all actions up to and including the given record.</summary>
        public static void RedoUpTo(ActionRecord target)
        {
            lock (_lock)
            {
                var toRedo = new List<ActionRecord>();
                while (_redoStack.Count > 0)
                {
                    var rec = _redoStack.Pop();
                    _actions.Add(rec);
                    toRedo.Add(rec);
                    if (ReferenceEquals(rec, target))
                        break;
                }
            }
            HistoryChanged?.Invoke();
        }

        /// <summary>Get a snapshot of the redo stack (most recent first).</summary>
        public static IReadOnlyList<ActionRecord> GetRedoSnapshot()
        {
            lock (_lock)
                return _redoStack.ToList();
        }

        public static void SetMaxItems(int maxItems)
        {
            if (maxItems < 1)
                maxItems = 1;
            if (maxItems > 500)
                maxItems = 500;

            lock (_lock)
            {
                _maxItems = maxItems;

                while (_actions.Count > _maxItems)
                {
                    _actions.RemoveAt(0);
                    _droppedCount++;
                }
            }

            SavePrefs();
            HistoryChanged?.Invoke();
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _actions.Clear();
                _redoStack.Clear();
                _droppedCount = 0;
            }
            HistoryChanged?.Invoke();
        }

        private static void LoadPrefs()
        {
            try
            {
                if (!File.Exists(PrefFile))
                    return;

                var json = File.ReadAllText(PrefFile);
                var prefs = JsonSerializer.Deserialize<UiPrefs>(json);
                if (prefs == null)
                    return;

                _maxItems = Math.Clamp(prefs.ActionHistoryMaxItems, 1, 500);
            }
            catch
            {
                _maxItems = 10;
            }
        }

        private static void SavePrefs()
        {
            try
            {
                Directory.CreateDirectory(DataDir);

                var prefs = new UiPrefs { ActionHistoryMaxItems = _maxItems };

                var json = JsonSerializer.Serialize(
                    prefs,
                    new JsonSerializerOptions { WriteIndented = true }
                );
                File.WriteAllText(PrefFile, json);
            }
            catch
            {
                // ignore save errors
            }
        }

        private sealed class UiPrefs
        {
            public int ActionHistoryMaxItems { get; set; } = 10;
        }
    }
}
