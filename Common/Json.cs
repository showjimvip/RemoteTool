using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RemoteTool.Common
{
    // Lightweight JSON serializer / parser, zero dependency on System.Web.Extensions.
    // Supports the subset needed by RemoteTool:
    //   - objects -> Dictionary<string, object>
    //   - arrays  -> List<object>
    //   - strings, numbers (double/int), booleans, null
    //   - anonymous / POCO objects for serialization
    internal static class Json
    {
        public static string Serialize(object obj)
        {
            StringBuilder sb = new StringBuilder(256);
            WriteValue(sb, obj);
            return sb.ToString();
        }

        public static Dictionary<string, object> Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            JsonParser p = new JsonParser(json);
            object v = p.ParseValue();
            return v as Dictionary<string, object>;
        }

        // ---- serializer ----
        private static void WriteValue(StringBuilder sb, object v)
        {
            if (v == null || v is DBNull) { sb.Append("null"); return; }
            if (v is string) { WriteString(sb, (string)v); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is char) { WriteString(sb, ((char)v).ToString()); return; }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ulong || v is ushort || v is sbyte)
            {
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
            }
            if (v is float)
            {
                float f = (float)v;
                if (float.IsNaN(f) || float.IsInfinity(f)) { sb.Append("null"); return; }
                sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is double)
            {
                double d = (double)v;
                if (double.IsNaN(d) || double.IsInfinity(d)) { sb.Append("null"); return; }
                sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is decimal)
            {
                sb.Append(((decimal)v).ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (v is DateTime)
            {
                WriteString(sb, ((DateTime)v).ToString("o", CultureInfo.InvariantCulture));
                return;
            }
            if (v is IDictionary)
            {
                WriteObject(sb, (IDictionary)v);
                return;
            }
            if (v is IEnumerable)
            {
                WriteArray(sb, (IEnumerable)v);
                return;
            }
            // POCO / anonymous type — reflect public properties
            WritePoco(sb, v);
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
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
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        private static void WriteObject(StringBuilder sb, IDictionary dict)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry kv in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, kv.Key == null ? "" : kv.Key.ToString());
                sb.Append(':');
                WriteValue(sb, kv.Value);
            }
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable en)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in en)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteValue(sb, item);
            }
            sb.Append(']');
        }

        private static void WritePoco(StringBuilder sb, object obj)
        {
            sb.Append('{');
            bool first = true;
            Type t = obj.GetType();
            foreach (var prop in t.GetProperties())
            {
                if (!prop.CanRead) continue;
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, prop.Name);
                sb.Append(':');
                try
                {
                    WriteValue(sb, prop.GetValue(obj, null));
                }
                catch
                {
                    sb.Append("null");
                }
            }
            sb.Append('}');
        }

        // ---- parser ----
        private class JsonParser
        {
            private readonly string _s;
            private int _i;
            public JsonParser(string s) { _s = s; _i = 0; }

            public object ParseValue()
            {
                SkipWhitespace();
                if (_i >= _s.Length) return null;
                char c = _s[_i];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't' || c == 'f') return ParseBool();
                if (c == 'n') return ParseNull();
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                throw new FormatException("Unexpected char at " + _i + ": " + c);
            }

            private void SkipWhitespace()
            {
                while (_i < _s.Length && char.IsWhiteSpace(_s, _i)) _i++;
            }

            private Dictionary<string, object> ParseObject()
            {
                var d = new Dictionary<string, object>();
                _i++; // '{'
                SkipWhitespace();
                if (_i < _s.Length && _s[_i] == '}') { _i++; return d; }
                while (true)
                {
                    SkipWhitespace();
                    string key = ParseString();
                    SkipWhitespace();
                    if (_i >= _s.Length || _s[_i] != ':')
                        throw new FormatException("Expected ':' at " + _i);
                    _i++;
                    object val = ParseValue();
                    d[key] = val;
                    SkipWhitespace();
                    if (_i >= _s.Length) throw new FormatException("Unexpected end of object");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == '}') { _i++; break; }
                    throw new FormatException("Expected ',' or '}' at " + _i);
                }
                return d;
            }

            private List<object> ParseArray()
            {
                var list = new List<object>();
                _i++; // '['
                SkipWhitespace();
                if (_i < _s.Length && _s[_i] == ']') { _i++; return list; }
                while (true)
                {
                    list.Add(ParseValue());
                    SkipWhitespace();
                    if (_i >= _s.Length) throw new FormatException("Unexpected end of array");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == ']') { _i++; break; }
                    throw new FormatException("Expected ',' or ']' at " + _i);
                }
                return list;
            }

            private string ParseString()
            {
                if (_s[_i] != '"') throw new FormatException("Expected '\"' at " + _i);
                _i++;
                StringBuilder sb = new StringBuilder();
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == '"') { _i++; return sb.ToString(); }
                    if (c == '\\')
                    {
                        _i++;
                        if (_i >= _s.Length) throw new FormatException("Unterminated escape");
                        char e = _s[_i];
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
                                if (_i + 4 >= _s.Length) throw new FormatException("Bad \\u escape");
                                string hex = _s.Substring(_i + 1, 4);
                                sb.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                                _i += 4;
                                break;
                            default:
                                sb.Append(e);
                                break;
                        }
                        _i++;
                    }
                    else
                    {
                        sb.Append(c);
                        _i++;
                    }
                }
                throw new FormatException("Unterminated string");
            }

            private bool ParseBool()
            {
                if (_s[_i] == 't')
                {
                    if (string.CompareOrdinal(_s, _i, "true", 0, 4) != 0)
                        throw new FormatException("Expected 'true' at " + _i);
                    _i += 4;
                    return true;
                }
                else
                {
                    if (string.CompareOrdinal(_s, _i, "false", 0, 5) != 0)
                        throw new FormatException("Expected 'false' at " + _i);
                    _i += 5;
                    return false;
                }
            }

            private object ParseNull()
            {
                if (string.CompareOrdinal(_s, _i, "null", 0, 4) != 0)
                    throw new FormatException("Expected 'null' at " + _i);
                _i += 4;
                return null;
            }

            private object ParseNumber()
            {
                int start = _i;
                if (_s[_i] == '-') _i++;
                while (_i < _s.Length && char.IsDigit(_s, _i)) _i++;
                bool hasDot = _i < _s.Length && _s[_i] == '.';
                bool hasExp = false;
                if (hasDot)
                {
                    _i++;
                    while (_i < _s.Length && char.IsDigit(_s, _i)) _i++;
                }
                if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    hasExp = true;
                    _i++;
                    if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    while (_i < _s.Length && char.IsDigit(_s, _i)) _i++;
                }
                string numStr = _s.Substring(start, _i - start);
                if (hasDot || hasExp)
                {
                    double d;
                    if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        return d;
                    return 0;
                }
                else
                {
                    long l;
                    if (long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                    {
                        if (l >= int.MinValue && l <= int.MaxValue) return (int)l;
                        return l;
                    }
                    return 0;
                }
            }
        }
    }

    internal static class JsonValue
    {
        public static string GetString(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return null;
            return o.ToString();
        }

        public static int GetInt(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return 0;
            if (o is int) return (int)o;
            if (o is long) return (int)(long)o;
            if (o is double) return (int)(double)o;
            int v;
            if (int.TryParse(o.ToString(), out v)) return v;
            return 0;
        }

        public static long GetLong(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return 0;
            if (o is long) return (long)o;
            if (o is int) return (long)(int)o;
            if (o is double) return (long)(double)o;
            long v;
            if (long.TryParse(o.ToString(), out v)) return v;
            return 0;
        }

        public static bool GetBool(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return false;
            if (o is bool) return (bool)o;
            bool b;
            if (bool.TryParse(o.ToString(), out b)) return b;
            return o.ToString() == "1";
        }
    }
}
