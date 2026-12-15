using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using CrystalDecisions.CrystalReports.Engine;
using CrystalDecisions.Shared;

namespace B1ReportSecurity.Broker
{
    // The ONLY file that touches Crystal. Not compiled or run: every Crystal member used here must be checked against the installed
    // 13.0.x runtime (marked VERIFY). Callers must run it through ExecutionQueue (max 3 concurrent for the embedded engine).
    internal sealed class CrystalRenderer
    {
        private sealed class Opened : IDisposable
        {
            public ReportDocument Doc; private readonly string _path;
            public Opened(ReportDocument d, string p) { Doc = d; _path = p; }
            public void Dispose()
            {
                try { Doc.Close(); Doc.Dispose(); } catch (Exception) { }
                try { File.Delete(_path); } catch (Exception) { }          // template file lives only while the report is open
            }
        }

        // Template -> restricted temp file (Crystal loads from a path) -> ReportDocument with BROKER-controlled logon on every table.
        private static Opened Open(byte[] template, string company)
        {
            string dir = Settings.Get("TempDir", @"C:\ProgramData\B1ReportSecurity\tmp");     // NTFS: service account only
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".rpt");
            File.WriteAllBytes(path, template);
            ReportDocument doc = null;
            try { doc = new ReportDocument(); doc.Load(path); Logon(doc, company); return new Opened(doc, path); }
            catch (Exception)
            {
                try { if (doc != null) doc.Dispose(); } catch (Exception) { }
                try { File.Delete(path); } catch (Exception) { }
                throw;
            }
        }

        // Server and security come from broker configuration only; nothing from the client. Integrated security only for now
        // (SQL authentication needs a secret-storage decision first). VERIFY ConnectionInfo.Type per table with the Phase 0 probe (ODBC vs native).
        private static void Logon(ReportDocument doc, string company)
        {
            if (Settings.Get("CrystalIntegratedSecurity", "true") != "true") throw new InvalidOperationException("Only integrated security is implemented.");
            string server = Settings.Get("CrystalServer", ".");
            Apply(doc.Database.Tables, server, company);
            foreach (ReportDocument sub in doc.Subreports) Apply(sub.Database.Tables, server, company);
        }

        private static void Apply(Tables tables, string server, string company)
        {
            foreach (Table t in tables)
            {
                TableLogOnInfo info = t.LogOnInfo;
                info.ConnectionInfo.ServerName = server;
                info.ConnectionInfo.DatabaseName = company;
                info.ConnectionInfo.IntegratedSecurity = true;
                t.ApplyLogOnInfo(info);
            }
        }

        public List<ParamDef> ReadSchema(byte[] template, string company)
        {
            using (var o = Open(template, company)) return Schema(o.Doc);
        }

        // One slot, one open: read schema, let the caller validate against it, apply values, export PDF.
        public byte[] RenderPdf(byte[] template, string company, Func<List<ParamDef>, List<NormalizedParam>> validate)
        {
            using (var o = Open(template, company))
            {
                var values = validate(Schema(o.Doc));            // throws ValidationException
                foreach (var v in values) Apply(o.Doc, v);
                using (var s = o.Doc.ExportToStream(ExportFormatType.PortableDocFormat))
                using (var ms = new MemoryStream()) { s.CopyTo(ms); return ms.ToArray(); }
            }
        }

        // Main-report parameters plus subreport parameters. HEURISTIC to verify: a subreport parameter with the same name as a main
        // parameter is treated as linked and not listed (the main value flows into it).
        private static List<ParamDef> Schema(ReportDocument doc)
        {
            var list = new List<ParamDef>(); var mainNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ParameterFieldDefinition p in doc.DataDefinition.ParameterFields)
            {
                if (!string.IsNullOrEmpty(p.ReportName)) continue;                      // VERIFY: ReportName is empty for main-report parameters
                mainNames.Add(p.Name); list.Add(Def(p, null));
            }
            foreach (ReportDocument sub in doc.Subreports)
                foreach (ParameterFieldDefinition p in sub.DataDefinition.ParameterFields)
                    if (!mainNames.Contains(p.Name)) list.Add(Def(p, sub.Name));
            return list;
        }

        private static ParamDef Def(ParameterFieldDefinition p, string sub)
        {
            string def = "";
            try { if (p.DefaultValues != null && p.DefaultValues.Count > 0) { var dv = p.DefaultValues[0] as ParameterDiscreteValue; if (dv != null) def = Canon(Map(p.ParameterValueKind), dv.Value); } }
            catch (Exception) { def = ""; }
            return new ParamDef
            {
                Name = p.Name, Label = string.IsNullOrWhiteSpace(p.PromptText) ? p.Name : p.PromptText.Trim(), SubReport = sub, Default = def,
                Type = Map(p.ParameterValueKind), Mode = Mode(p.DiscreteOrRangeKind),         // VERIFY: DiscreteOrRangeKind exists on ParameterFieldDefinition
                Multi = p.EnableAllowMultipleValue, Required = !p.EnableNullValue
            };
        }

        private static PValueType Map(ParameterValueKind k)
        {
            switch (k)
            {
                case ParameterValueKind.NumberParameter: case ParameterValueKind.CurrencyParameter: return PValueType.Number;
                case ParameterValueKind.BooleanParameter: return PValueType.Boolean;
                case ParameterValueKind.DateParameter: return PValueType.Date;
                case ParameterValueKind.DateTimeParameter: return PValueType.DateTime;
                case ParameterValueKind.TimeParameter: return PValueType.Time;
                default: return PValueType.Text;
            }
        }

        private static PMode Mode(DiscreteOrRangeKind k)
        {
            switch (k)
            {
                case DiscreteOrRangeKind.RangeValue: return PMode.Range;
                case DiscreteOrRangeKind.DiscreteAndRangeValue: return PMode.DiscreteOrRange;
                default: return PMode.Discrete;
            }
        }

        private static string Canon(PValueType t, object v)
        {
            if (v == null) return "";
            var inv = CultureInfo.InvariantCulture;
            switch (t)
            {
                case PValueType.Date: return Convert.ToDateTime(v, inv).ToString("yyyy-MM-dd", inv);
                case PValueType.DateTime: return Convert.ToDateTime(v, inv).ToString("yyyy-MM-ddTHH:mm:ss", inv);
                case PValueType.Time: return Convert.ToDateTime(v, inv).ToString("HH:mm:ss", inv);
                case PValueType.Boolean: return Convert.ToBoolean(v, inv) ? "true" : "false";
                default: return Convert.ToString(v, inv);
            }
        }

        private static void Apply(ReportDocument doc, NormalizedParam p)
        {
            if (p.Discrete.Count == 0 && p.Ranges.Count == 0) return;                   // null allowed and nothing supplied
            var pv = new ParameterValues();
            foreach (var v in p.Discrete) pv.Add(new ParameterDiscreteValue { Value = v });
            foreach (var r in p.Ranges)
                pv.Add(new ParameterRangeValue { StartValue = r[0], EndValue = r[1], LowerBoundType = RangeBoundType.BoundInclusive, UpperBoundType = RangeBoundType.BoundInclusive });
            ReportDocument target = doc;
            if (!string.IsNullOrEmpty(p.Def.SubReport)) target = doc.Subreports[p.Def.SubReport];
            target.DataDefinition.ParameterFields[p.Def.Name].ApplyCurrentValues(pv);
        }
    }
}
