using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace B1ReportSecurity.Broker
{
    // Server-side validation of every client-supplied parameter against the schema read from the server-side template.
    // Client JSON per parameter key (name, or SubReport|name): { "values": ["a","b"], "ranges": [ {"from":"1","to":"5"} ] }
    // Formats: Date yyyy-MM-dd, DateTime yyyy-MM-ddTHH:mm:ss, Time HH:mm[:ss], Number plain decimal (no exponent), Boolean true/false.
    internal static class ParameterValidator
    {
        public const int MaxValues = 200, MaxText = 255;

        public static string Key(ParamDef d) { return string.IsNullOrEmpty(d.SubReport) ? d.Name : d.SubReport + "|" + d.Name; }

        public static bool TryValidate(IList<ParamDef> schema, IDictionary<string, object> input, out List<NormalizedParam> result, out List<string> errors)
        {
            result = new List<NormalizedParam>(); errors = new List<string>();
            input = input ?? new Dictionary<string, object>();
            var known = new HashSet<string>(schema.Select(Key), StringComparer.Ordinal);
            foreach (var k in input.Keys) if (!known.Contains(k)) errors.Add("Unknown parameter.");

            foreach (var d in schema)
            {
                var np = new NormalizedParam { Def = d };
                object raw; input.TryGetValue(Key(d), out raw);
                var vals = new List<string>(); var ranges = new List<string[]>();
                if (!Extract(raw, vals, ranges, d.Label, errors)) continue;
                if (vals.Count == 0 && ranges.Count == 0 && !string.IsNullOrEmpty(d.Default)) vals.Add(d.Default);   // default only when nothing was supplied
                if (vals.Count == 0 && ranges.Count == 0) { if (d.Required) errors.Add(d.Label + ": a value is required."); result.Add(np); continue; }

                if (d.Mode == PMode.Discrete && ranges.Count > 0) { errors.Add(d.Label + ": ranges are not allowed."); continue; }
                if (d.Mode == PMode.Range && vals.Count > 0) { errors.Add(d.Label + ": only a range is allowed."); continue; }
                if (d.Type == PValueType.Boolean && ranges.Count > 0) { errors.Add(d.Label + ": a Boolean cannot be a range."); continue; }
                if (!d.Multi && vals.Count + ranges.Count > 1) { errors.Add(d.Label + ": only one value is allowed."); continue; }

                bool ok = true;
                foreach (var s in vals)
                {
                    object v; string c;
                    if (!TryParse(d.Type, s, out v, out c)) { errors.Add(d.Label + ": invalid " + d.Type + " value."); ok = false; break; }
                    np.Discrete.Add(v); np.DiscreteCanon.Add(c);
                }
                if (ok) foreach (var r in ranges)
                {
                    object a, b; string ca, cb;
                    if (!TryParse(d.Type, r[0], out a, out ca) || !TryParse(d.Type, r[1], out b, out cb)) { errors.Add(d.Label + ": invalid range."); ok = false; break; }
                    if (((IComparable)a).CompareTo(b) > 0) { errors.Add(d.Label + ": range start is after its end."); ok = false; break; }
                    np.Ranges.Add(new[] { a, b }); np.RangesCanon.Add(new[] { ca, cb });
                }
                if (ok) result.Add(np);
            }
            return errors.Count == 0;
        }

        private static bool Extract(object raw, List<string> vals, List<string[]> ranges, string label, List<string> errors)
        {
            if (raw == null) return true;
            var obj = raw as IDictionary<string, object>;
            if (obj == null) { errors.Add(label + ": malformed value."); return false; }
            foreach (var k in obj.Keys) if (k != "values" && k != "ranges") { errors.Add(label + ": malformed value."); return false; }
            object v;
            if (obj.TryGetValue("values", out v) && v != null)
            {
                var seq = v as IEnumerable; if (seq == null || v is string) { errors.Add(label + ": malformed values."); return false; }
                foreach (var x in seq) { if (x == null) { errors.Add(label + ": empty value."); return false; } vals.Add(Convert.ToString(x, CultureInfo.InvariantCulture)); if (vals.Count > MaxValues) { errors.Add(label + ": too many values."); return false; } }
            }
            if (obj.TryGetValue("ranges", out v) && v != null)
            {
                var seq = v as IEnumerable; if (seq == null || v is string) { errors.Add(label + ": malformed ranges."); return false; }
                foreach (var x in seq)
                {
                    var r = x as IDictionary<string, object>; object f, t;
                    if (r == null || !r.TryGetValue("from", out f) || !r.TryGetValue("to", out t) || f == null || t == null) { errors.Add(label + ": malformed range."); return false; }
                    ranges.Add(new[] { Convert.ToString(f, CultureInfo.InvariantCulture), Convert.ToString(t, CultureInfo.InvariantCulture) });
                    if (ranges.Count > MaxValues) { errors.Add(label + ": too many ranges."); return false; }
                }
            }
            return true;
        }

        public static bool TryParse(PValueType type, string s, out object value, out string canon)
        {
            value = null; canon = null; s = (s ?? "").Trim();
            var inv = CultureInfo.InvariantCulture;
            switch (type)
            {
                case PValueType.Text:
                    if (s.Length > MaxText || s.Any(ch => char.IsControl(ch))) return false;
                    value = s; canon = s; return true;
                case PValueType.Number:
                    decimal n;
                    if (!decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, inv, out n)) return false;
                    value = n; canon = n.ToString(inv); return true;
                case PValueType.Date:
                    DateTime d;
                    if (!DateTime.TryParseExact(s, "yyyy-MM-dd", inv, DateTimeStyles.None, out d)) return false;
                    value = d; canon = d.ToString("yyyy-MM-dd", inv); return true;
                case PValueType.DateTime:
                    DateTime dt;
                    if (!DateTime.TryParseExact(s, new[] { "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss" }, inv, DateTimeStyles.None, out dt)) return false;
                    value = dt; canon = dt.ToString("yyyy-MM-ddTHH:mm:ss", inv); return true;
                case PValueType.Time:
                    TimeSpan ts;
                    if (!TimeSpan.TryParseExact(s, new[] { @"hh\:mm", @"hh\:mm\:ss" }, inv, out ts)) return false;
                    value = DateTime.Today.Add(ts); canon = ts.ToString(@"hh\:mm\:ss", inv); return true;
                case PValueType.Boolean:
                    if (s == "true") { value = true; canon = "true"; return true; }
                    if (s == "false") { value = false; canon = "false"; return true; }
                    return false;
            }
            return false;
        }

        // SHA-256 of the canonical values, independent of key order. Stored in RSM.ExecutionSession instead of the values.
        public static byte[] Fingerprint(IEnumerable<NormalizedParam> ps)
        {
            var sb = new StringBuilder();
            foreach (var p in ps.OrderBy(x => Key(x.Def), StringComparer.Ordinal))
            {
                sb.Append(Key(p.Def)).Append('\u001f').Append(p.Def.Type);
                foreach (var v in p.DiscreteCanon.OrderBy(x => x, StringComparer.Ordinal)) sb.Append('\u001e').Append(v);
                foreach (var r in p.RangesCanon.OrderBy(x => x[0] + "\u001d" + x[1], StringComparer.Ordinal)) sb.Append('\u001e').Append(r[0]).Append("..").Append(r[1]);
                sb.Append('\n');
            }
            using (var h = SHA256.Create()) return h.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        }
    }
}
