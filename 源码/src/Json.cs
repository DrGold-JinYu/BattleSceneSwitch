using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BattleSceneSwitchHost
{
    internal enum JKind
    {
        Null,
        Bool,
        Number,
        String,
        Array,
        Object
    }

    internal sealed class JsonTextException : Exception
    {
        public JsonTextException(string message) : base(message) { }
    }

    /// <summary>Small dependency-free JSON tree, parser, and pretty-printer.</summary>
    internal sealed class JVal
    {
        public JKind Kind;
        public bool BoolValue;
        public double NumberValue;
        public string StringValue;
        public List<JVal> Array;
        public Dictionary<string, JVal> Object;
        private readonly List<string> _keyOrder = new List<string>();

        private JVal(JKind kind) { Kind = kind; }

        public static JVal Null { get { return new JVal(JKind.Null); } }
        public static JVal Bool(bool value) { return new JVal(JKind.Bool) { BoolValue = value }; }
        public static JVal Num(double value) { return new JVal(JKind.Number) { NumberValue = value }; }
        public static JVal Str(string value) { return new JVal(JKind.String) { StringValue = value ?? "" }; }
        public static JVal Arr() { return new JVal(JKind.Array) { Array = new List<JVal>() }; }
        public static JVal Obj() { return new JVal(JKind.Object) { Object = new Dictionary<string, JVal>(StringComparer.Ordinal) }; }

        public IEnumerable<string> Keys
        {
            get { return _keyOrder; }
        }

        public JVal Get(string key)
        {
            if (Kind != JKind.Object || Object == null || !Object.ContainsKey(key)) return null;
            return Object[key];
        }

        public bool Has(string key)
        {
            return Kind == JKind.Object && Object != null && Object.ContainsKey(key);
        }

        public JVal Add(JVal value)
        {
            if (Kind != JKind.Array) throw new InvalidOperationException("not an array");
            Array.Add(value);
            return this;
        }

        public JVal Set(string key, JVal value)
        {
            if (Kind != JKind.Object) throw new InvalidOperationException("not an object");
            if (!Object.ContainsKey(key)) _keyOrder.Add(key);
            Object[key] = value;
            return this;
        }

        public bool TryDouble(out double value)
        {
            value = 0;
            if (Kind == JKind.Number) { value = NumberValue; return true; }
            if (Kind == JKind.String && double.TryParse(StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
            return false;
        }

        public bool TryInt(out int value)
        {
            value = 0;
            double d;
            if (!TryDouble(out d)) return false;
            if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d) || d < int.MinValue || d > int.MaxValue) return false;
            value = (int)d;
            return true;
        }

        public bool TryLong(out long value)
        {
            value = 0;
            double d;
            if (!TryDouble(out d)) return false;
            if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d) || d < -9007199254740992.0 || d > 9007199254740992.0) return false;
            value = (long)d;
            return true;
        }

        public static JVal Parse(string text)
        {
            Parser p = new Parser(text ?? "");
            return p.ParseDocument();
        }

        public string Pretty()
        {
            StringBuilder sb = new StringBuilder();
            Write(sb, 0);
            return sb.ToString();
        }

        private void Write(StringBuilder sb, int indent)
        {
            switch (Kind)
            {
                case JKind.Null: sb.Append("null"); break;
                case JKind.Bool: sb.Append(BoolValue ? "true" : "false"); break;
                case JKind.Number: WriteNumber(sb); break;
                case JKind.String: WriteString(sb, StringValue); break;
                case JKind.Array:
                    if (Array.Count == 0) { sb.Append("[]"); break; }
                    sb.Append("[\r\n");
                    for (int i = 0; i < Array.Count; i++)
                    {
                        Indent(sb, indent + 1);
                        Array[i].Write(sb, indent + 1);
                        if (i + 1 < Array.Count) sb.Append(',');
                        sb.Append("\r\n");
                    }
                    Indent(sb, indent);
                    sb.Append(']');
                    break;
                case JKind.Object:
                    if (_keyOrder.Count == 0) { sb.Append("{}"); break; }
                    sb.Append("{\r\n");
                    for (int i = 0; i < _keyOrder.Count; i++)
                    {
                        string key = _keyOrder[i];
                        Indent(sb, indent + 1);
                        WriteString(sb, key);
                        sb.Append(": ");
                        Object[key].Write(sb, indent + 1);
                        if (i + 1 < _keyOrder.Count) sb.Append(',');
                        sb.Append("\r\n");
                    }
                    Indent(sb, indent);
                    sb.Append('}');
                    break;
            }
        }

        private static void Indent(StringBuilder sb, int count)
        {
            for (int i = 0; i < count; i++) sb.Append("  ");
        }

        private void WriteNumber(StringBuilder sb)
        {
            double d = NumberValue;
            if (double.IsNaN(d) || double.IsInfinity(d)) { sb.Append("0"); return; }
            if (d == Math.Truncate(d) && Math.Abs(d) < 9000000000000000.0)
                sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
            else
                sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (char c in value ?? "")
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
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _p;
            private const int MaxDepth = 64;

            public Parser(string s) { _s = s; _p = 0; }

            public JVal ParseDocument()
            {
                SkipWs();
                JVal value = ParseValue(0);
                SkipWs();
                if (_p != _s.Length) Fail("JSON 文档末尾有多余字符");
                return value;
            }

            private void SkipWs()
            {
                while (_p < _s.Length)
                {
                    char c = _s[_p];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _p++;
                    else break;
                }
            }

            private JVal ParseValue(int depth)
            {
                if (depth > MaxDepth) Fail("嵌套过深");
                SkipWs();
                if (_p >= _s.Length) Fail("JSON 意外结束");
                char c = _s[_p];
                if (c == '{') return ParseObject(depth + 1);
                if (c == '[') return ParseArray(depth + 1);
                if (c == '"') return JVal.Str(ParseString());
                if (MatchLiteral("true")) return JVal.Bool(true);
                if (MatchLiteral("false")) return JVal.Bool(false);
                if (MatchLiteral("null")) return JVal.Null;
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                Fail("无法识别的 JSON 值");
                return null;
            }

            private bool MatchLiteral(string literal)
            {
                if (string.CompareOrdinal(_s, _p, literal, 0, literal.Length) != 0) return false;
                _p += literal.Length;
                return true;
            }

            private JVal ParseObject(int depth)
            {
                JVal obj = JVal.Obj();
                _p++;
                SkipWs();
                if (_p < _s.Length && _s[_p] == '}') { _p++; return obj; }
                while (true)
                {
                    SkipWs();
                    if (_p >= _s.Length || _s[_p] != '"') Fail("对象的键必须是字符串");
                    string key = ParseString();
                    if (obj.Object.ContainsKey(key)) Fail("对象中出现重复的键: " + key);
                    SkipWs();
                    if (_p >= _s.Length || _s[_p] != ':') Fail("缺少冒号 ':'");
                    _p++;
                    JVal value = ParseValue(depth);
                    obj.Set(key, value);
                    SkipWs();
                    if (_p >= _s.Length) Fail("对象没有闭合的 '}'");
                    if (_s[_p] == ',') { _p++; continue; }
                    if (_s[_p] == '}') { _p++; return obj; }
                    Fail("对象成员之间缺少逗号 ','");
                }
            }

            private JVal ParseArray(int depth)
            {
                JVal arr = JVal.Arr();
                _p++;
                SkipWs();
                if (_p < _s.Length && _s[_p] == ']') { _p++; return arr; }
                while (true)
                {
                    arr.Add(ParseValue(depth));
                    SkipWs();
                    if (_p >= _s.Length) Fail("数组没有闭合的 ']'");
                    if (_s[_p] == ',') { _p++; continue; }
                    if (_s[_p] == ']') { _p++; return arr; }
                    Fail("数组元素之间缺少逗号 ','");
                }
            }

            private string ParseString()
            {
                StringBuilder sb = new StringBuilder();
                _p++; // opening quote
                while (_p < _s.Length)
                {
                    char c = _s[_p++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) Fail("字符串中不能包含未转义的控制字符");
                    if (c != '\\') { sb.Append(c); continue; }
                    if (_p >= _s.Length) Fail("字符串转义不完整");
                    char e = _s[_p++];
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
                            if (_p + 4 > _s.Length) Fail("\\u 转义不完整");
                            int code;
                            if (!int.TryParse(_s.Substring(_p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                Fail("\\u 转义不是十六进制");
                            sb.Append((char)code);
                            _p += 4;
                            break;
                        default: Fail("未知的字符串转义: \\" + e); break;
                    }
                }
                Fail("字符串没有闭合");
                return "";
            }

            private JVal ParseNumber()
            {
                int start = _p;
                while (_p < _s.Length)
                {
                    char c = _s[_p];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _p++;
                    else break;
                }
                string token = _s.Substring(start, _p - start);
                double v;
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    Fail("无效的数字: " + token);
                return JVal.Num(v);
            }

            private void Fail(string message)
            {
                int line = 1, col = 1;
                for (int i = 0; i < _p && i < _s.Length; i++)
                {
                    if (_s[i] == '\n') { line++; col = 1; } else col++;
                }
                throw new JsonTextException(string.Format("JSON 第 {0} 行第 {1} 列：{2}", line, col, message));
            }
        }
    }
}
