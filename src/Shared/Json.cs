using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Web.Script.Serialization;

namespace LanGroupCall.Shared
{
    /// <summary>JSON tối giản trên JavaScriptSerializer: ghi bỏ field null cho message gọn.</summary>
    public static class Json
    {
        static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };

        public static string Write(object o)
        {
            if (o == null) return "null";
            var t = o.GetType();
            if (o is string || o is IEnumerable || t.IsPrimitive) return Ser.Serialize(o);
            var d = new Dictionary<string, object>();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var v = p.GetValue(o, null);
                if (v == null) continue;
                d[p.Name] = v;
            }
            return Ser.Serialize(d);
        }

        public static T Read<T>(string s) where T : class
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Ser.Deserialize<T>(s); } catch { return null; }
        }
    }
}
