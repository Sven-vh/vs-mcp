using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace VsMcpBridge
{
    internal static class Json
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 256,
        };

        public static string Serialize(object value) => Serializer.Serialize(value);

        public static Dictionary<string, object> ParseObject(string json) =>
            Serializer.DeserializeObject(json) as Dictionary<string, object>;

        public static object Get(this Dictionary<string, object> obj, string key) =>
            obj != null && obj.TryGetValue(key, out object v) ? v : null;

        public static string GetString(this Dictionary<string, object> obj, string key) =>
            obj.Get(key) as string;

        public static int? GetInt(this Dictionary<string, object> obj, string key)
        {
            object v = obj.Get(key);
            switch (v)
            {
                case int i: return i;
                case long l: return (int)l;
                case decimal d: return (int)d;
                case double db: return (int)db;
                case string s when int.TryParse(s, out int parsed): return parsed;
                default: return null;
            }
        }
    }
}
