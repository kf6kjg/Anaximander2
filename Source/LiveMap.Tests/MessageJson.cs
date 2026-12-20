using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProtoBuf;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>
    /// The vectors' JSON form of a message (README.md, "Conformance vectors"): proto field names, defaults omitted, a motion blob as a list of
    /// records (index first), an aggregate blob as an object of per-kind lists, session_nonce as a decimal string, motion_hex/aggregate_hex for raw bytes.
    /// </summary>
    public static class MessageJson
    {
        private static readonly string[] KindNames = { "avatar", "physical", "vehicle", "emitter" };

        private static IEnumerable<(PropertyInfo Prop, ProtoMemberAttribute Attr)> Members(Type t) =>
            t.GetProperties()
                .Select(p => (Prop: p, Attr: p.GetCustomAttribute<ProtoMemberAttribute>()))
                .Where(x => x.Attr != null)
                .OrderBy(x => x.Attr.Tag);

        public static JsonNode ToJson(object o, Params ctx = null)
        {
            var obj = new JsonObject();
            if (o is RegionData rd) { ctx = rd.Effective ?? ctx; }
            if (o is RegionUpdate ru) { ctx = ru.Params ?? ctx; }
            foreach (var (prop, attr) in Members(o.GetType()))
            {
                object v = prop.GetValue(o);
                string name = attr.Name;
                if (v == null) { continue; }
                switch (v)
                {
                    case uint u:
                        if (u != 0) { obj[name] = (long)u; }
                        break;
                    case ulong ul:
                        if (ul != 0) { obj[name] = name == "session_nonce" ? JsonValue.Create(ul.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create((long)ul); }
                        break;
                    case bool b:
                        if (b) { obj[name] = true; }
                        break;
                    case string str:
                        if (str.Length > 0) { obj[name] = str; }
                        break;
                    case byte[] bytes:
                        if (o is Frame && name == "motion") { AddMotion(obj, bytes, ctx); }
                        else if (o is Frame && name == "aggregate") { AddAggregate(obj, bytes, ctx); }
                        else if (o is Frame && name == "orientation") { AddOrientation(obj, bytes); }
                        else if (name == "software") { obj[name] = Encoding.UTF8.GetString(bytes); }
                        else { obj[name + "_hex"] = Convert.ToHexString(bytes).ToLowerInvariant(); }
                        break;
                    case IList list:
                        if (list.Count > 0)
                        {
                            var arr = new JsonArray();
                            foreach (object item in list) { arr.Add(ToJson(item, ctx)); }
                            obj[name] = arr;
                        }

                        break;
                    default:
                        obj[name] = ToJson(v, ctx);
                        break;
                }
            }

            return obj;
        }

        private static void AddMotion(JsonObject obj, byte[] bytes, Params ctx)
        {
            if (ctx == null || MotionBlob.Count(bytes, ctx.Layout) < 0)
            {
                obj["motion_hex"] = Convert.ToHexString(bytes).ToLowerInvariant();
                return;
            }

            var arr = new JsonArray();
            foreach (var r in MotionBlob.Read(bytes, ctx.Layout))
            {
                var rec = new JsonArray();
                foreach (int x in r.FieldsWithIndex(ctx.Layout)) { rec.Add(x); }
                arr.Add(rec);
            }

            obj["motion"] = arr;
        }

        private static void AddOrientation(JsonObject obj, byte[] bytes)
        {
            if (OrientationBlob.Count(bytes) < 0)
            {
                obj["orientation_hex"] = Convert.ToHexString(bytes).ToLowerInvariant();
                return;
            }

            var arr = new JsonArray();
            foreach (var r in OrientationBlob.Read(bytes)) { arr.Add(new JsonArray((JsonNode)(long)r.Index, (long)r.Code)); }
            obj["orientation"] = arr;
        }

        private static void AddAggregate(JsonObject obj, byte[] bytes, Params ctx)
        {
            if (ctx == null || bytes.Length != AggregateCells.ExpectedLength(ctx.AggregateCellM) || AggregateCells.ExpectedLength(ctx.AggregateCellM) == 0)
            {
                obj["aggregate_hex"] = Convert.ToHexString(bytes).ToLowerInvariant();
                return;
            }

            var agg = new JsonObject();
            for (uint k = 1; k <= 4; k++)
            {
                var arr = new JsonArray();
                foreach (byte c in AggregateCells.Block(bytes, ctx.AggregateCellM, k)) { arr.Add((int)c); }
                agg[KindNames[k - 1]] = arr;
            }

            obj["aggregate"] = agg;
        }

        public static T FromJson<T>(JsonElement e) where T : class => (T)FromJson(typeof(T), e, null);

        private static object FromJson(Type t, JsonElement e, Params ctx)
        {
            object o = Activator.CreateInstance(t);
            var members = Members(t).ToList();
            // Parameters first: frames need their layout and cell size.
            foreach (var (prop, attr) in members.Where(m => m.Prop.PropertyType == typeof(Params)))
            {
                if (e.TryGetProperty(attr.Name, out var pe))
                {
                    var p = (Params)FromJson(typeof(Params), pe, null);
                    prop.SetValue(o, p);
                    if (t == typeof(RegionData) || t == typeof(RegionUpdate)) { ctx = p; }
                }
            }

            foreach (var (prop, attr) in members)
            {
                if (prop.PropertyType == typeof(Params)) { continue; }
                string name = attr.Name;
                if (t == typeof(Frame) && name == "motion")
                {
                    if (e.TryGetProperty("motion", out var m)) { prop.SetValue(o, ReadMotion(m, ctx)); }
                    else if (e.TryGetProperty("motion_hex", out var mh)) { prop.SetValue(o, Convert.FromHexString(mh.GetString())); }
                    continue;
                }

                if (t == typeof(Frame) && name == "orientation")
                {
                    if (e.TryGetProperty("orientation", out var oj)) { prop.SetValue(o, ReadOrientation(oj)); }
                    else if (e.TryGetProperty("orientation_hex", out var oh)) { prop.SetValue(o, Convert.FromHexString(oh.GetString())); }
                    continue;
                }

                if (t == typeof(Frame) && name == "aggregate")
                {
                    if (e.TryGetProperty("aggregate", out var a)) { prop.SetValue(o, ReadAggregate(a)); }
                    else if (e.TryGetProperty("aggregate_hex", out var ah)) { prop.SetValue(o, Convert.FromHexString(ah.GetString())); }
                    continue;
                }

                if (!e.TryGetProperty(name, out var v)) { continue; }
                var pt = prop.PropertyType;
                if (pt == typeof(uint)) { prop.SetValue(o, (uint)v.GetInt64()); }
                else if (pt == typeof(ulong))
                {
                    prop.SetValue(o, v.ValueKind == JsonValueKind.String ? ulong.Parse(v.GetString(), CultureInfo.InvariantCulture) : (ulong)v.GetInt64());
                }
                else if (pt == typeof(bool)) { prop.SetValue(o, v.GetBoolean()); }
                else if (pt == typeof(string)) { prop.SetValue(o, v.GetString()); }
                else if (pt == typeof(byte[])) { prop.SetValue(o, Encoding.UTF8.GetBytes(v.GetString())); }
                else if (pt.IsGenericType && pt.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var list = (IList)prop.GetValue(o);
                    foreach (var item in v.EnumerateArray()) { list.Add(FromJson(pt.GetGenericArguments()[0], item, ctx)); }
                }
                else { prop.SetValue(o, FromJson(pt, v, ctx)); }
            }

            return o;
        }

        private static byte[] ReadMotion(JsonElement m, Params ctx)
        {
            var records = new List<MotionRecord>();
            foreach (var r in m.EnumerateArray())
            {
                var f = r.EnumerateArray().Select(x => x.GetInt32()).ToList();
                records.Add(MotionRecord.FromFields((uint)f[0], f.Skip(1).ToList(), ctx.Layout));
            }

            return MotionBlob.Write(records, ctx.Layout);
        }

        private static byte[] ReadOrientation(JsonElement a) =>
            OrientationBlob.Write(a.EnumerateArray().Select(r => new OrientationRecord(r[0].GetUInt32(), r[1].GetUInt32())).ToList());

        private static byte[] ReadAggregate(JsonElement a)
        {
            var bytes = new List<byte>();
            foreach (string k in KindNames)
            {
                bytes.AddRange(a.GetProperty(k).EnumerateArray().Select(x => (byte)x.GetInt32()));
            }

            return bytes.ToArray();
        }

        // ---- comparison, lenient about absent versus default ----

        public static bool Equal(JsonNode actual, JsonElement expected, out string diff)
        {
            using var doc = JsonDocument.Parse(actual?.ToJsonString() ?? "null");
            return Equal(doc.RootElement, expected, "$", out diff);
        }

        public static bool Equal(JsonElement a, JsonElement b, string path, out string diff)
        {
            diff = null;
            if (a.ValueKind != b.ValueKind && !(IsBool(a) && IsBool(b)))
            {
                if (IsDefaultLike(a) && IsDefaultLike(b)) { return true; }
                diff = $"{path}: {a} vs {b}";
                return false;
            }

            switch (a.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var names = a.EnumerateObject().Select(p => p.Name).Union(b.EnumerateObject().Select(p => p.Name));
                    foreach (string n in names)
                    {
                        bool ha = a.TryGetProperty(n, out var va), hb = b.TryGetProperty(n, out var vb);
                        if (ha && hb)
                        {
                            if (!Equal(va, vb, path + "." + n, out diff)) { return false; }
                        }
                        else if (!(ha ? IsDefaultLike(va) : IsDefaultLike(vb)))
                        {
                            diff = $"{path}.{n}: present only on one side";
                            return false;
                        }
                    }

                    return true;
                }

                case JsonValueKind.Array:
                {
                    var x = a.EnumerateArray().ToList();
                    var y = b.EnumerateArray().ToList();
                    if (x.Count != y.Count) { diff = $"{path}: array length {x.Count} vs {y.Count}"; return false; }
                    for (int i = 0; i < x.Count; i++)
                    {
                        if (!Equal(x[i], y[i], $"{path}[{i}]", out diff)) { return false; }
                    }

                    return true;
                }

                case JsonValueKind.Number:
                    if (a.GetDecimal() == b.GetDecimal()) { return true; }
                    diff = $"{path}: {a} vs {b}";
                    return false;
                case JsonValueKind.String:
                    if (a.GetString() == b.GetString()) { return true; }
                    diff = $"{path}: \"{a.GetString()}\" vs \"{b.GetString()}\"";
                    return false;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    if (a.GetBoolean() == b.GetBoolean()) { return true; }
                    diff = $"{path}: {a} vs {b}";
                    return false;
                default:
                    return true;
            }
        }

        private static bool IsBool(JsonElement e) => e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False;

        private static bool IsDefaultLike(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Null => true,
            JsonValueKind.False => true,
            JsonValueKind.Number => e.GetDecimal() == 0,
            JsonValueKind.Array => e.GetArrayLength() == 0,
            JsonValueKind.String => e.GetString().Length == 0,
            _ => false,
        };
    }
}
