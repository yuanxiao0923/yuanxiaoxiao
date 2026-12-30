using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MateEngine.Companion
{
    /// <summary>
    /// 极轻量 JSON 解析器（只做解析，不做序列化）。
    /// 为什么不用 JsonUtility：它不能解析 Dictionary / 多层嵌套数组（部位表就是这种形状）。
    /// 为什么不用 Newtonsoft：不为一个字段引入一个依赖包。
    /// 支持对象 / 数组 / 字符串 / 数字 / true / false / null，含 \uXXXX 转义。
    /// </summary>
    public static class MiniJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int i = 0;
            object v = ParseValue(json, ref i);
            return v;
        }

        public static Dictionary<string, object> AsDict(object o) => o as Dictionary<string, object>;
        public static List<object> AsList(object o) => o as List<object>;

        public static string Str(Dictionary<string, object> d, string key, string fallback = "")
        {
            if (d != null && d.TryGetValue(key, out var v) && v != null) return Convert.ToString(v, CultureInfo.InvariantCulture) ?? fallback;
            return fallback;
        }

        public static double Num(Dictionary<string, object> d, string key, double fallback = 0)
        {
            if (d != null && d.TryGetValue(key, out var v) && v != null)
            {
                if (v is double dd) return dd;
                if (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
            }
            return fallback;
        }

        public static int Int(Dictionary<string, object> d, string key, int fallback = 0)
            => (int)Math.Round(Num(d, key, fallback));

        public static bool Bool(Dictionary<string, object> d, string key, bool fallback = false)
        {
            if (d != null && d.TryGetValue(key, out var v) && v != null)
            {
                if (v is bool b) return b;
                var s = Convert.ToString(v, CultureInfo.InvariantCulture);
                if (s == "true") return true;
                if (s == "false") return false;
            }
            return fallback;
        }

        public static List<string> StrList(Dictionary<string, object> d, string key)
        {
            var outList = new List<string>();
            if (d == null || !d.TryGetValue(key, out var v)) return outList;
            var list = v as List<object>;
            if (list == null) return outList;
            foreach (var item in list)
            {
                var s = Convert.ToString(item, CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(s)) outList.Add(s);
            }
            return outList;
        }

        static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        static object ParseValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return null;
            char c = s[i];
            switch (c)
            {
                case '{': return ParseObject(s, ref i);
                case '[': return ParseArray(s, ref i);
                case '"': return ParseString(s, ref i);
                case 't': i += 4; return true;
                case 'f': i += 5; return false;
                case 'n': i += 4; return null;
                default: return ParseNumber(s, ref i);
            }
        }

        static Dictionary<string, object> ParseObject(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++; // {
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (i < s.Length)
            {
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"') break;
                string key = ParseString(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ':') i++;
                d[key] = ParseValue(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; break; }
                break;
            }
            return d;
        }

        static List<object> ParseArray(string s, ref int i)
        {
            var list = new List<object>();
            i++; // [
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }
            while (i < s.Length)
            {
                list.Add(ParseValue(s, ref i));
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; break; }
                break;
            }
            return list;
        }

        static string ParseString(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++; // opening quote
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '"') { i++; break; }
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    i += 2;
                    switch (n)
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
                            if (i + 4 <= s.Length)
                            {
                                if (int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber,
                                        CultureInfo.InvariantCulture, out int code))
                                    sb.Append((char)code);
                                i += 4;
                            }
                            break;
                        default: sb.Append(n); break;
                    }
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        static double ParseNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsDigit(c) || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') i++;
                else break;
            }
            if (i == start) { i++; return 0; }
            double.TryParse(s.Substring(start, i - start), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double v);
            return v;
        }
    }
}
