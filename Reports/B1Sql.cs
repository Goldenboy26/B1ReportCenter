using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Reports
{
    // Queries through the logged-in B1 connection (DI API recordset): no separate SQL login, no password in App.config.
    // The DI recordset has no parameters, so every value goes through Lit / LikeLit and identifiers only come from fixed lists.
    internal static class B1Sql
    {
        public static List<Dictionary<string, object>> Query(SAPbobsCOM.Company co, string sql)
        {
            var rs = (SAPbobsCOM.Recordset)co.GetBusinessObject(SAPbobsCOM.BoObjectTypes.BoRecordset);
            try
            {
                rs.DoQuery(sql);
                var rows = new List<Dictionary<string, object>>();
                int n = rs.Fields.Count;
                while (!rs.EoF)
                {
                    var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < n; i++) { var f = rs.Fields.Item(i); row[f.Name] = f.Value; }
                    rows.Add(row);
                    rs.MoveNext();
                }
                return rows;
            }
            finally { Marshal.ReleaseComObject(rs); }
        }

        public static bool IsHana(SAPbobsCOM.Company co) { return co.DbServerType == SAPbobsCOM.BoDataServerTypes.dst_HANADB; }

        public static string Q(SAPbobsCOM.Company co, string identifier) { return IsHana(co) ? "\"" + identifier + "\"" : "[" + identifier + "]"; }

        public static string Lit(string s) { return "'" + (s ?? "").Replace("'", "''") + "'"; }

        // text for LIKE ... ESCAPE '\' : wildcards typed by the user are plain characters
        public static string LikeEsc(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
        }

        public static string Str(object o) { return o == null || o is DBNull ? "" : Convert.ToString(o); }
    }
}
