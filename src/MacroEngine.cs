using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WinPilot
{
    /// <summary>
    /// Persistent zero-token parameterized GUI workflow macro store (%USERPROFILE%\.gemini\config\winpilot\macros.json).
    /// Supports {{variable}} substitution across nested batch step trees for sub-second replay.
    /// </summary>
    public sealed class MacroEngine
    {
        private readonly object _lock = new object();
        private readonly string _macroPath;
        private Dictionary<string, Dictionary<string, object>> _macros =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

        public MacroEngine()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dir = Path.Combine(home, ".gemini", "config", "winpilot");
            _macroPath = Path.Combine(dir, "macros.json");
            Load();
        }

        public string MacroPath { get { return _macroPath; } }

        private void Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_macroPath)) return;
                    string raw = File.ReadAllText(_macroPath, new UTF8Encoding(false));
                    var root = Json.ParseObject(raw);
                    if (root == null) return;
                    _macros.Clear();
                    foreach (var kv in root)
                    {
                        var def = kv.Value as Dictionary<string, object>;
                        if (def != null) _macros[kv.Key] = def;
                    }
                }
                catch { }
            }
        }

        private void Save()
        {
            lock (_lock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_macroPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var outObj = new Dictionary<string, object>();
                    foreach (var kv in _macros) outObj[kv.Key] = kv.Value;
                    File.WriteAllText(_macroPath, Json.Serialize(outObj), new UTF8Encoding(false));
                }
                catch { }
            }
        }

        public List<object> ListMacros()
        {
            lock (_lock)
            {
                var list = new List<object>();
                foreach (var kv in _macros)
                {
                    var steps = Json.GetList(kv.Value, "steps");
                    list.Add(new Dictionary<string, object>
                    {
                        { "name", kv.Key },
                        { "description", Json.GetString(kv.Value, "description", "") },
                        { "window", Json.GetString(kv.Value, "window") },
                        { "step_count", steps != null ? steps.Count : 0 },
                        { "updated_at", Json.GetString(kv.Value, "updated_at", "") }
                    });
                }
                return list;
            }
        }

        public Dictionary<string, object> GetMacro(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            lock (_lock)
            {
                Dictionary<string, object> m;
                _macros.TryGetValue(name.Trim(), out m);
                return m;
            }
        }

        public void SaveMacro(string name, string description, string defaultWindow, List<object> steps, string finalObserve)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Macro name required.");
            if (steps == null || steps.Count == 0) throw new ArgumentException("Macro requires non-empty steps.");
            lock (_lock)
            {
                _macros[name.Trim()] = new Dictionary<string, object>
                {
                    { "name", name.Trim() },
                    { "description", description ?? "" },
                    { "window", defaultWindow },
                    { "final_observe", finalObserve ?? "fast" },
                    { "steps", steps },
                    { "updated_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
                };
            }
            Save();
        }

        public bool DeleteMacro(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            bool removed;
            lock (_lock) { removed = _macros.Remove(name.Trim()); }
            if (removed) Save();
            return removed;
        }

        public List<object> MaterializeSteps(Dictionary<string, object> macro, Dictionary<string, object> vars)
        {
            var rawSteps = Json.GetList(macro, "steps");
            if (rawSteps == null) return new List<object>();
            return SubstituteObj(rawSteps, vars) as List<object>;
        }

        private static object SubstituteObj(object obj, Dictionary<string, object> vars)
        {
            if (obj == null) return null;
            if (obj is string)
            {
                string s = (string)obj;
                if (vars != null && s.IndexOf("{{", StringComparison.Ordinal) >= 0)
                {
                    foreach (var kv in vars)
                    {
                        string token = "{{" + kv.Key + "}}";
                        if (s.IndexOf(token, StringComparison.Ordinal) >= 0)
                            s = s.Replace(token, kv.Value != null ? Convert.ToString(kv.Value) : "");
                    }
                }
                return s;
            }
            var dict = obj as Dictionary<string, object>;
            if (dict != null)
            {
                var copy = new Dictionary<string, object>(dict.Count, StringComparer.Ordinal);
                foreach (var kv in dict) copy[kv.Key] = SubstituteObj(kv.Value, vars);
                return copy;
            }
            var list = obj as List<object>;
            if (list != null)
            {
                var copy = new List<object>(list.Count);
                foreach (var item in list) copy.Add(SubstituteObj(item, vars));
                return copy;
            }
            return obj;
        }
    }
}
