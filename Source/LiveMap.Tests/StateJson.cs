using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>The session vectors' state objects: the model's epoch, mode, last frame_seq and live set in the vectors' JSON form.</summary>
    public static class StateJson
    {
        public static string ModeName(ParamsRules.Mode m) => m switch
        {
            ParamsRules.Mode.Dots => "dots",
            ParamsRules.Mode.Aggregate => "aggregate",
            ParamsRules.Mode.Paused => "paused",
            _ => "none",
        };

        public static JsonObject Stream(StreamModel s)
        {
            var live = new JsonObject();
            foreach (var kv in s.Live)
            {
                var o = (JsonObject)MessageJson.ToJson(kv.Value.State);
                o.Remove("index");
                o.Remove("op");
                var rec = new JsonArray();
                foreach (int x in kv.Value.Record.Fields(s.EpochLayout)) { rec.Add(x); }
                o["motion"] = rec;
                if (kv.Value.HasOrientation) { o["orientation"] = (long)kv.Value.Orientation; }
                live[kv.Key.ToString()] = o;
            }

            return new JsonObject
            {
                ["epoch"] = (long)s.Epoch,
                ["last_frame_seq"] = (long)s.LastFrameSeq,
                ["live"] = live,
                ["mode"] = ModeName(s.Mode),
            };
        }

        public static JsonObject Regions(SubscriberModel m)
        {
            var o = new JsonObject();
            foreach (var kv in m.Regions.OrderBy(k => k.Key.X).ThenBy(k => k.Key.Y))
            {
                var r = kv.Value;
                var s = Stream(r.Stream);
                s["stream"] = (long)r.StreamNo;
                s["status"] = (long)r.Status;
                s["level"] = (long)r.Level;
                s["discarded"] = r.Discarded;
                o[$"{kv.Key.X},{kv.Key.Y}"] = s;
            }

            return o;
        }
    }
}
