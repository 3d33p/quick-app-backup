using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace QuickAppBackup.Core
{
    /// <summary>
    /// Small JSON reader and writer for this app's own types: text, numbers, true/false, lists, string
    /// dictionaries and classes (public properties that can be set). Built in because the .NET Framework one needs
    /// System.Web, which the WPF build can't load, and a package would mean shipping a second file.
    /// </summary>
    public static class Json
    {
        public static T Read<T>(string text) => (T)Convert(ReadAny(text), typeof(T));

        /// <summary>Returns Dictionary&lt;string, object&gt;, object[], string, long, double, bool or null.</summary>
        public static object ReadAny(string text)
        {
            var p = new Parser(text.TrimStart('\uFEFF'));
            return p.Document();
        }

        public static string Write(object o)
        {
            var sb = new StringBuilder();
            Write(sb, o, 0);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ writing

        static void Write(StringBuilder sb, object o, int depth)
        {
            switch (o)
            {
                case null: sb.Append("null"); break;
                case string s: Quote(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int _:
                case long _: sb.Append(((IFormattable)o).ToString(null, CultureInfo.InvariantCulture)); break;
                case double f:
                    string t = f.ToString("R", CultureInfo.InvariantCulture);
                    sb.Append(t.IndexOfAny(new[] { '.', 'E' }) < 0 ? t + ".0" : t); // stay a fraction when read back
                    break;
                case IDictionary d:
                    Block(sb, '{', '}', d.Keys.Cast<object>(), depth, k => { Quote(sb, (string)k); sb.Append(": "); Write(sb, d[k], depth + 1); });
                    break;
                case IEnumerable e:
                    Block(sb, '[', ']', e.Cast<object>(), depth, v => Write(sb, v, depth + 1));
                    break;
                default:
                    Block(sb, '{', '}', Properties(o.GetType()), depth, p => { Quote(sb, p.Name); sb.Append(": "); Write(sb, p.GetValue(o, null), depth + 1); });
                    break;
            }
        }

        static void Block<T>(StringBuilder sb, char open, char close, IEnumerable<T> items, int depth, Action<T> write)
        {
            sb.Append(open);
            bool any = false;
            foreach (var i in items)
            {
                sb.Append(any ? ",\r\n" : "\r\n").Append(' ', (depth + 1) * 2);
                any = true;
                write(i);
            }
            if (any) sb.Append("\r\n").Append(' ', depth * 2);
            sb.Append(close);
        }

        static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            sb.Append('"');
        }

        // ------------------------------------------------------------------ reading into types

        static IEnumerable<System.Reflection.PropertyInfo> Properties(Type t) => t.GetProperties().Where(p => p.CanRead && p.CanWrite);

        static object Convert(object v, Type t)
        {
            if (v == null) return t.IsValueType ? Activator.CreateInstance(t) : null;
            if (t.IsInstanceOfType(v)) return v;
            if (v is long n && t == typeof(int)) return checked((int)n);
            if (v is long w && t == typeof(double)) return (double)w;
            if (v is object[] list && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
            {
                var result = (IList)Activator.CreateInstance(t);
                foreach (var i in list) result.Add(Convert(i, t.GetGenericArguments()[0]));
                return result;
            }
            if (v is Dictionary<string, object> d)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    var map = (IDictionary)Activator.CreateInstance(t);
                    foreach (var kv in d) map[kv.Key] = Convert(kv.Value, t.GetGenericArguments()[1]);
                    return map;
                }
                if (t.IsClass && t != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(t))
                {
                    object o = Activator.CreateInstance(t);
                    foreach (var p in Properties(t))
                    {
                        var key = d.Keys.FirstOrDefault(k => k.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
                        if (key != null) p.SetValue(o, Convert(d[key], p.PropertyType), null);
                    }
                    return o;
                }
            }
            throw new FormatException($"Unexpected value in JSON (wanted {t.Name}).");
        }

        // ------------------------------------------------------------------ parsing

        sealed class Parser
        {
            const int MaxDepth = 200;
            readonly string s;
            int i, depth;
            public Parser(string text) { s = text; }

            FormatException Bad() => new FormatException("Invalid JSON at character " + i + ".");
            void Space() { while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++; }
            char Peek() { Space(); return i < s.Length ? s[i] : throw Bad(); }
            bool Take(char c) { if (Peek() != c) return false; i++; return true; }
            void Need(char c) { if (!Take(c)) throw Bad(); }

            public object Document()
            {
                object v = Value();
                Space();
                return i == s.Length ? v : throw Bad();
            }

            object Value()
            {
                switch (Peek())
                {
                    case '{':
                    {
                        Enter();
                        var d = new Dictionary<string, object>();
                        if (!Take('}'))
                        {
                            do
                            {
                                if (Peek() != '"') throw Bad();
                                string key = Text();
                                Need(':');
                                d[key] = Value();
                            } while (Take(','));
                            Need('}');
                        }
                        depth--;
                        return d;
                    }
                    case '[':
                    {
                        Enter();
                        var l = new List<object>();
                        if (!Take(']'))
                        {
                            do l.Add(Value()); while (Take(','));
                            Need(']');
                        }
                        depth--;
                        return l.ToArray();
                    }
                    case '"': return Text();
                    case 't': return Word("true", true);
                    case 'f': return Word("false", false);
                    case 'n': return Word("null", null);
                    default: return Number();
                }
            }

            void Enter() { i++; if (++depth > MaxDepth) throw Bad(); }

            object Word(string w, object v)
            {
                if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) throw Bad();
                i += w.Length;
                return v;
            }

            object Number()
            {
                int start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || "+-.eE".IndexOf(s[i]) >= 0)) i++;
                string n = s.Substring(start, i - start);
                if (long.TryParse(n, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l)) return l;
                if (double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
                throw Bad();
            }

            string Text()
            {
                var sb = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= s.Length) throw Bad();
                    char c = s[i++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (i >= s.Length) throw Bad();
                    switch (c = s[i++])
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case '"': case '\\': case '/': sb.Append(c); break;
                        case 'u':
                            if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int u)) throw Bad();
                            sb.Append((char)u);
                            i += 4;
                            break;
                        default: throw Bad();
                    }
                }
            }
        }
    }
}
