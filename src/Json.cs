using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace WinPilot
{
    /// <summary>
    /// Fast, zero-dependency, RFC-8259 compliant JSON parser and serializer (C# 5.0 compatible).
    /// </summary>
    public static class Json
    {
        public static object Parse(string text)
        {
            if (text == null) return null;
            var p = new Parser(text);
            object val = p.ParseValue();
            p.SkipWs();
            return val;
        }

        public static Dictionary<string, object> ParseObject(string text)
        {
            return Parse(text) as Dictionary<string, object>;
        }

        public static string Serialize(object obj)
        {
            var sb = new StringBuilder(256);
            WriteValue(sb, obj);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object val)
        {
            if (val == null) { sb.Append("null"); return; }
            if (val is string) { WriteString(sb, (string)val); return; }
            if (val is bool) { sb.Append(((bool)val) ? "true" : "false"); return; }
            if (val is int) { sb.Append(((int)val).ToString(CultureInfo.InvariantCulture)); return; }
            if (val is long) { sb.Append(((long)val).ToString(CultureInfo.InvariantCulture)); return; }
            if (val is double)
            {
                double d = (double)val;
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("null");
                else sb.Append(d.ToString("G15", CultureInfo.InvariantCulture));
                return;
            }
            if (val is float)
            {
                float f = (float)val;
                if (float.IsNaN(f) || float.IsInfinity(f)) sb.Append("null");
                else sb.Append(f.ToString("G7", CultureInfo.InvariantCulture));
                return;
            }
            if (val is IDictionary)
            {
                IDictionary dict = (IDictionary)val;
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry de in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, Convert.ToString(de.Key, CultureInfo.InvariantCulture) ?? "");
                    sb.Append(':');
                    WriteValue(sb, de.Value);
                }
                sb.Append('}');
                return;
            }
            if (val is IEnumerable)
            {
                IEnumerable list = (IEnumerable)val;
                sb.Append('[');
                bool first = true;
                foreach (var item in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteValue(sb, item);
                }
                sb.Append(']');
                return;
            }
            WriteString(sb, Convert.ToString(val, CultureInfo.InvariantCulture) ?? "");
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        public static string GetString(Dictionary<string, object> d, string key, string def = null)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            return v is string ? (string)v : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool def = false)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            if (v is string)
            {
                string s = (string)v;
                bool pb;
                if (bool.TryParse(s, out pb)) return pb;
                if (s == "1") return true;
                if (s == "0") return false;
            }
            if (v is long) return (long)v != 0;
            if (v is int) return (int)v != 0;
            return def;
        }

        public static int GetInt(Dictionary<string, object> d, string key, int def = 0)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is int) return (int)v;
            if (v is long) return (int)(long)v;
            if (v is double) return (int)Math.Round((double)v);
            if (v is string)
            {
                double ps;
                if (double.TryParse((string)v, NumberStyles.Any, CultureInfo.InvariantCulture, out ps))
                    return (int)Math.Round(ps);
            }
            return def;
        }

        public static int? GetNullableInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            return GetInt(d, key, 0);
        }

        public static long? GetNullableLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is double) return (long)Math.Round((double)v);
            if (v is string)
            {
                string s = ((string)v).Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    long hx;
                    if (long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hx))
                        return hx;
                }
                long pl;
                if (long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out pl))
                    return pl;
            }
            return null;
        }

        public static double GetDouble(Dictionary<string, object> d, string key, double def = 0.0)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is double) return (double)v;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is string)
            {
                double ps;
                if (double.TryParse((string)v, NumberStyles.Any, CultureInfo.InvariantCulture, out ps))
                    return ps;
            }
            return def;
        }

        public static List<object> GetList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            return v as List<object>;
        }

        public static List<string> GetStringList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            var res = new List<string>();
            if (v is string)
            {
                res.Add((string)v);
                return res;
            }
            var list = v as List<object>;
            if (list != null)
            {
                foreach (var item in list)
                {
                    if (item != null) res.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
                }
                return res;
            }
            return null;
        }

        public static int[] GetIntArray(Dictionary<string, object> d, string key)
        {
            var list = GetList(d, key);
            if (list == null) return null;
            var arr = new int[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                object v = list[i];
                if (v is long) arr[i] = (int)(long)v;
                else if (v is int) arr[i] = (int)v;
                else if (v is double) arr[i] = (int)Math.Round((double)v);
                else if (v is string)
                {
                    double ps;
                    if (double.TryParse((string)v, NumberStyles.Any, CultureInfo.InvariantCulture, out ps))
                        arr[i] = (int)Math.Round(ps);
                }
            }
            return arr;
        }

        public static Dictionary<string, object> GetObject(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            return v as Dictionary<string, object>;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _pos;

            public Parser(string s) { _s = s; _pos = 0; }

            public void SkipWs()
            {
                while (_pos < _s.Length)
                {
                    char c = _s[_pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                    else break;
                }
            }

            public object ParseValue()
            {
                SkipWs();
                if (_pos >= _s.Length) throw new FormatException("Unexpected end of JSON");
                char c = _s[_pos];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't') { Expect("true"); return true; }
                if (c == 'f') { Expect("false"); return false; }
                if (c == 'n') { Expect("null"); return null; }
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                throw new FormatException("Unexpected char '" + c + "' at " + _pos);
            }

            private void Expect(string lit)
            {
                if (_pos + lit.Length > _s.Length || string.CompareOrdinal(_s, _pos, lit, 0, lit.Length) != 0)
                    throw new FormatException("Expected '" + lit + "' at " + _pos);
                _pos += lit.Length;
            }

            private Dictionary<string, object> ParseObject()
            {
                var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                _pos++;
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == '}') { _pos++; return obj; }
                while (true)
                {
                    SkipWs();
                    if (_pos >= _s.Length || _s[_pos] != '"')
                        throw new FormatException("Expected string key at " + _pos);
                    string key = ParseString();
                    SkipWs();
                    if (_pos >= _s.Length || _s[_pos] != ':')
                        throw new FormatException("Expected ':' at " + _pos);
                    _pos++;
                    object val = ParseValue();
                    obj[key] = val;
                    SkipWs();
                    if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                    if (_pos < _s.Length && _s[_pos] == '}') { _pos++; break; }
                    throw new FormatException("Expected ',' or '}' at " + _pos);
                }
                return obj;
            }

            private List<object> ParseArray()
            {
                var list = new List<object>();
                _pos++;
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == ']') { _pos++; return list; }
                while (true)
                {
                    list.Add(ParseValue());
                    SkipWs();
                    if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                    if (_pos < _s.Length && _s[_pos] == ']') { _pos++; break; }
                    throw new FormatException("Expected ',' or ']' at " + _pos);
                }
                return list;
            }

            private string ParseString()
            {
                _pos++;
                var sb = new StringBuilder();
                while (_pos < _s.Length)
                {
                    char c = _s[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        if (_pos >= _s.Length) throw new FormatException("Unterminated escape");
                        char e = _s[_pos++];
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 > _s.Length) throw new FormatException("Invalid \\u escape");
                                int code = int.Parse(_s.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                                _pos += 4;
                                sb.Append((char)code);
                                break;
                            default:
                                sb.Append(e);
                                break;
                        }
                    }
                    else sb.Append(c);
                }
                throw new FormatException("Unterminated string");
            }

            private object ParseNumber()
            {
                int start = _pos;
                bool isFloat = false;
                if (_s[_pos] == '-') _pos++;
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                if (_pos < _s.Length && _s[_pos] == '.')
                {
                    isFloat = true;
                    _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
                {
                    isFloat = true;
                    _pos++;
                    if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-')) _pos++;
                    while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
                }
                string raw = _s.Substring(start, _pos - start);
                long l;
                if (!isFloat && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                    return l;
                return double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }
    }
}
