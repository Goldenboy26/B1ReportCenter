using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Phase B1. Syncs RDOC metadata (never RDOC.Template) into RSM.Reports and lists what a verified user may VIEW.
    // Report kind is NEVER inferred: a layout is a DocumentLayout only if its TypeCode is in RSM.DocumentTypeMap.RdocTypeCode
    // (filled from Phase 0 probe data), Standalone only if its TypeCode is in config 'StandaloneTypeCodes'; otherwise Unknown.
    internal sealed class ReportCatalog : IReportCatalog
    {
        private static readonly string[] Wanted = { "Author", "Notes", "TypeCode", "Status" };
        private readonly SqlDb _db; private readonly IAuditWriter _audit;
        public ReportCatalog(SqlDb db, IAuditWriter audit) { _db = db; _audit = audit; }

        public static ReportKind Classify(string typeCode, ISet<string> documentTypeCodes, ISet<string> standaloneTypeCodes)
        {
            if (string.IsNullOrEmpty(typeCode)) return ReportKind.Unknown;
            if (documentTypeCodes.Contains(typeCode)) return ReportKind.DocumentLayout;
            if (standaloneTypeCodes.Contains(typeCode)) return ReportKind.Standalone;
            return ReportKind.Unknown;
        }

        // Escapes LIKE wildcards so a search term is always a literal substring.
        public static string LikePattern(string search)
        {
            if (string.IsNullOrWhiteSpace(search)) return null;
            string s = search.Trim(); if (s.Length > 100) s = s.Substring(0, 100);
            return "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";
        }

        public async Task SyncAsync(string companyDb)
        {
            if (!Settings.AllowedCompanies.Contains(companyDb ?? "")) throw new InvalidOperationException("Company not allow-listed.");
            var started = DateTime.UtcNow;

            var docTypes = new HashSet<string>(
                await _db.QueryAsync("SELECT RdocTypeCode FROM RSM.DocumentTypeMap WHERE IsActive=1 AND RdocTypeCode IS NOT NULL", r => r.GetString(0)).ConfigureAwait(false),
                StringComparer.OrdinalIgnoreCase);
            var standalone = new HashSet<string>(Settings.Get("StandaloneTypeCodes").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);

            var rows = new List<Dictionary<string, object>>();
            var b = new SqlConnectionStringBuilder(Settings.B1DbConnectionTemplate) { InitialCatalog = companyDb };
            using (var c = new SqlConnection(b.ConnectionString))
            {
                await c.OpenAsync().ConfigureAwait(false);
                var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = new SqlCommand("SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'RDOC'", c))
                using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false)) while (await r.ReadAsync().ConfigureAwait(false)) cols.Add(r.GetString(0));
                if (!cols.Contains("DocCode") || !cols.Contains("DocName")) throw new InvalidOperationException("RDOC lacks DocCode/DocName.");

                var sel = new List<string> { "DocCode", "DocName" }; sel.AddRange(Wanted.Where(cols.Contains));
                // identifiers come from the fixed list above, never from input; Template is deliberately not selected
                string sql = "SELECT " + string.Join(", ", sel.Select(x => "[" + x + "]")) + " FROM [RDOC]";
                string prefix = Settings.Get("RdocCodePrefix");
                if (prefix.Length > 0) sql += " WHERE [DocCode] LIKE @p ESCAPE '\\'";
                using (var cmd = new SqlCommand(sql, c))
                {
                    if (prefix.Length > 0) cmd.Parameters.AddWithValue("@p", prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%");
                    using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                        while (await r.ReadAsync().ConfigureAwait(false))
                        {
                            var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                            for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                            rows.Add(d);
                        }
                }
            }

            foreach (var d in rows)
            {
                string tc = Str(d, "TypeCode");
                await _db.ExecAsync(
                    @"MERGE RSM.Reports AS t USING (SELECT @co CompanyDb, @code DocCode) s ON t.CompanyDb=s.CompanyDb AND t.DocCode=s.DocCode
                      WHEN MATCHED THEN UPDATE SET DocName=@name,Author=@au,Notes=@no,TypeCode=@tc,ReportKind=@k,RdocStatus=@st,IsActive=1,LastSyncUtc=@now
                      WHEN NOT MATCHED THEN INSERT(CompanyDb,DocCode,DocName,Author,Notes,TypeCode,ReportKind,RdocStatus,LastSyncUtc) VALUES(@co,@code,@name,@au,@no,@tc,@k,@st,@now);",
                    SqlDb.P("@co", companyDb), SqlDb.P("@code", Trunc(Str(d, "DocCode"), 20)), SqlDb.P("@name", Trunc(Str(d, "DocName"), 200)),
                    SqlDb.P("@au", Trunc(Str(d, "Author"), 100)), SqlDb.P("@no", Trunc(Str(d, "Notes"), 500)), SqlDb.P("@tc", Trunc(tc, 20)),
                    SqlDb.P("@k", (byte)Classify(tc, docTypes, standalone)), SqlDb.P("@st", Trunc(Str(d, "Status"), 10)), SqlDb.P("@now", DateTime.UtcNow));
            }
            // layouts no longer in RDOC (or outside the prefix) become inactive; grants are kept but unusable
            int gone = await _db.ExecAsync("UPDATE RSM.Reports SET IsActive=0 WHERE CompanyDb=@co AND IsActive=1 AND LastSyncUtc<@s",
                SqlDb.P("@co", companyDb), SqlDb.P("@s", started)).ConfigureAwait(false);
            await _audit.WriteAsync(companyDb, "system", "CatalogSync", null, null, null, "Success", rows.Count + " synced, " + gone + " deactivated").ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<ReportCatalogItem>> ListAsync(VerifiedIdentity who, string search)
        {
            try
            {
                return await _db.ProcQueryAsync("RSM.usp_ListAuthorizedReports",
                    r => new ReportCatalogItem { DocCode = r.GetString(0), DocName = r.IsDBNull(1) ? null : r.GetString(1), TypeCode = r.IsDBNull(2) ? null : r.GetString(2), Kind = (ReportKind)Convert.ToInt32(r[3]), Authorized = true },
                    SqlDb.P("@CompanyDb", who.CompanyDb), SqlDb.P("@SapUserCode", who.SapUserCode), SqlDb.P("@IsSapSuperUser", who.IsSapSuperUser), SqlDb.P("@Search", LikePattern(search))).ConfigureAwait(false);
            }
            catch (Exception) { return new List<ReportCatalogItem>(); }      // fail closed: empty list
        }

        private static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null; }
        private static string Trunc(string s, int n) { return s != null && s.Length > n ? s.Substring(0, n) : s; }
    }
}
