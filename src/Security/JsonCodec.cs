using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;

namespace AntigravitySwitcher.Security
{
    /// <summary>
    /// Deterministic JSON serializer/deserializer built on .NET Framework's JavaScriptSerializer.
    /// Preserves all unknown dictionary keys verbatim when round-tripping OAuth StoredToken JSON.
    /// </summary>
    public static class JsonCodec
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            ser.RecursionLimit = 64;
            return ser;
        }

        public static Dictionary<string, object> DeserializeObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            object parsed = CreateSerializer().DeserializeObject(json);
            return parsed as Dictionary<string, object>;
        }

        public static T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return default(T);
            }
            return CreateSerializer().Deserialize<T>(json);
        }

        public static string SerializeCompact(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteJsonValue(sb, value, false, 0);
            return sb.ToString();
        }

        public static string SerializePretty(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteJsonValue(sb, value, true, 0);
            return sb.ToString();
        }

        public static string SerializeModelPretty(object model)
        {
            // Convert typed object to nested dictionary/list first so pretty-printing works uniformly.
            string compact = CreateSerializer().Serialize(model);
            object raw = CreateSerializer().DeserializeObject(compact);
            return SerializePretty(raw);
        }

        public static string GetString(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null)
            {
                return null;
            }
            return dict[key] as string ?? Convert.ToString(dict[key], CultureInfo.InvariantCulture);
        }

        public static bool GetBool(IDictionary<string, object> dict, string key, bool defaultValue)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null)
            {
                return defaultValue;
            }
            if (dict[key] is bool)
            {
                return (bool)dict[key];
            }
            bool parsed;
            if (bool.TryParse(Convert.ToString(dict[key], CultureInfo.InvariantCulture), out parsed))
            {
                return parsed;
            }
            return defaultValue;
        }

        public static double GetDouble(IDictionary<string, object> dict, string key, double defaultValue)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null)
            {
                return defaultValue;
            }
            try
            {
                return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
            }
            catch
            {
                return defaultValue;
            }
        }

        public static Dictionary<string, object> GetObject(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key))
            {
                return null;
            }
            return dict[key] as Dictionary<string, object>;
        }

        public static object[] GetArray(IDictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null)
            {
                return null;
            }
            object[] arr = dict[key] as object[];
            if (arr != null) return arr;
            ArrayList list = dict[key] as ArrayList;
            if (list != null) return list.ToArray();
            return null;
        }

        private static void WriteJsonValue(StringBuilder sb, object value, bool pretty, int indent)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            string str = value as string;
            if (str != null)
            {
                WriteEscapedString(sb, str);
                return;
            }

            if (value is bool)
            {
                sb.Append((bool)value ? "true" : "false");
                return;
            }

            if (value is int || value is long || value is short || value is byte || value is uint || value is ulong)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            if (value is double || value is float || value is decimal)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            IDictionary<string, object> dict = value as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                if (dict.Count > 0)
                {
                    bool first = true;
                    foreach (KeyValuePair<string, object> kv in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        if (pretty)
                        {
                            sb.Append("\r\n");
                            sb.Append(' ', (indent + 1) * 2);
                        }
                        WriteEscapedString(sb, kv.Key);
                        sb.Append(pretty ? ": " : ":");
                        WriteJsonValue(sb, kv.Value, pretty, indent + 1);
                    }
                    if (pretty)
                    {
                        sb.Append("\r\n");
                        sb.Append(' ', indent * 2);
                    }
                }
                sb.Append('}');
                return;
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable != null)
            {
                sb.Append('[');
                bool first = true;
                bool any = false;
                foreach (object item in enumerable)
                {
                    any = true;
                    if (!first) sb.Append(',');
                    first = false;
                    if (pretty)
                    {
                        sb.Append("\r\n");
                        sb.Append(' ', (indent + 1) * 2);
                    }
                    WriteJsonValue(sb, item, pretty, indent + 1);
                }
                if (any && pretty)
                {
                    sb.Append("\r\n");
                    sb.Append(' ', indent * 2);
                }
                sb.Append(']');
                return;
            }

            // Fallback: use JavaScriptSerializer for unknown CLR types.
            sb.Append(CreateSerializer().Serialize(value));
        }

        private static void WriteEscapedString(StringBuilder sb, string s)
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
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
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
    }
}
