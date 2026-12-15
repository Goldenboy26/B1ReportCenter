using System;
using System.Collections.Generic;
using System.Linq;

namespace Reports
{
    // RDOC access only: the report list and the layout bytes.
    internal sealed class ReportRepository
    {
        // Columns shown when this database has them. Which ones exist is asked of the database, not assumed.
        private static readonly string[] Optional = { "Author", "Notes", "TypeCode", "Status", "Language", "Lang" };

        private readonly SAPbobsCOM.Company _co;
        private HashSet<string> _cols;

        public ReportRepository(SAPbobsCOM.Company co) { _co = co; }

        private HashSet<string> Columns()
        {
            if (_cols != null) return _cols;
            string sql = B1Sql.IsHana(_co)
                ? "SELECT COLUMN_NAME FROM SYS.TABLE_COLUMNS WHERE SCHEMA_NAME = CURRENT_SCHEMA AND TABLE_NAME = 'RDOC'"
                : "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'RDOC'";
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in B1Sql.Query(_co, sql)) set.Add(B1Sql.Str(r["COLUMN_NAME"]));
            if (!set.Contains("DocCode") || !set.Contains("DocName"))
                throw new InvalidOperationException("RDOC has no DocCode / DocName column: this database is not what the add-on expects.");
            return _cols = set;
        }

        public List<ReportInfo> Find(string search)
        {
            var cols = Columns();
            var sel = new List<string> { "DocCode", "DocName" };
            sel.AddRange(Optional.Where(c => cols.Contains(c)));

            string code = B1Sql.Q(_co, "DocCode"), name = B1Sql.Q(_co, "DocName");
            var sql = "SELECT " + string.Join(", ", sel.Select(c => B1Sql.Q(_co, c))) + " FROM " + B1Sql.Q(_co, "RDOC") + " WHERE 1 = 1";

            string prefix = AppSettings.RdocCodePrefix;
            if (prefix.Length > 0)
                sql += " AND UPPER(" + code + ") LIKE UPPER(" + B1Sql.Lit(B1Sql.LikeEsc(prefix) + "%") + ") ESCAPE '\\'";

            // Hidden authors (default "System") never appear in the Report Center. Only possible when RDOC has an Author column.
            var hidden = AppSettings.HiddenAuthors;
            if (cols.Contains("Author") && hidden.Length > 0)
            {
                string au = "UPPER(LTRIM(RTRIM(" + B1Sql.Q(_co, "Author") + ")))";
                sql += " AND (" + B1Sql.Q(_co, "Author") + " IS NULL OR " + au + " NOT IN (" + string.Join(", ", hidden.Select(h => B1Sql.Lit(h.ToUpperInvariant()))) + "))";
            }

            search = (search ?? "").Trim();
            if (search.Length > 0)
            {
                string pat = B1Sql.Lit("%" + B1Sql.LikeEsc(search) + "%");
                sql += " AND (UPPER(" + code + ") LIKE UPPER(" + pat + ") ESCAPE '\\' OR UPPER(" + name + ") LIKE UPPER(" + pat + ") ESCAPE '\\')";
            }
            sql += " ORDER BY " + code;

            var list = new List<ReportInfo>();
            foreach (var row in B1Sql.Query(_co, sql))
            {
                var r = new ReportInfo { Code = B1Sql.Str(row["DocCode"]), Name = B1Sql.Str(row["DocName"]) };
                foreach (var c in sel.Skip(2)) r.Meta[c] = B1Sql.Str(row[c]);
                if (hidden.Any(h => string.Equals(h, (r.Get("Author") ?? "").Trim(), StringComparison.OrdinalIgnoreCase))) continue;   // second guard, same rule
                list.Add(r);
            }
            return list;
        }
    }
}
