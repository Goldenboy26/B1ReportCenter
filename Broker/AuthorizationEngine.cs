using System;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Default deny. Any error (database down, unknown permission) is a denial.
    internal sealed class AuthorizationEngine : IAuthorizationEngine
    {
        private readonly SqlDb _db;
        private readonly IAuditWriter _audit;
        public AuthorizationEngine(SqlDb db, IAuditWriter audit) { _db = db; _audit = audit; }

        public async Task<AuthDecision> CheckAsync(VerifiedIdentity who, string docCode, Permission p)
        {
            AuthDecision d;
            try
            {
                var rows = await _db.ProcQueryAsync("RSM.usp_CheckPermission",
                    r => new AuthDecision { Allowed = r.GetBoolean(0), Reason = r.GetString(1) },
                    SqlDb.P("@CompanyDb", who.CompanyDb), SqlDb.P("@SapUserCode", who.SapUserCode), SqlDb.P("@DocCode", docCode),
                    SqlDb.P("@Permission", Code(p)), SqlDb.P("@IsSapSuperUser", who.IsSapSuperUser)).ConfigureAwait(false);
                d = rows.Count == 1 ? rows[0] : new AuthDecision { Allowed = false, Reason = "No decision (default deny)" };
            }
            catch (Exception) { d = new AuthDecision { Allowed = false, Reason = "Security database unavailable (default deny)" }; }

            if (!d.Allowed)
                try { await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "AccessDenied:" + p, docCode, null, null, "Denied", d.Reason).ConfigureAwait(false); } catch (Exception) { }
            return d;
        }

        public async Task<bool> IsAdminAsync(VerifiedIdentity who)
        {
            if (who.IsSapSuperUser) return true;
            try
            {
                var n = await _db.QueryAsync("SELECT COUNT(*) FROM RSM.Administrators WHERE SapUserCode=@u AND IsActive=1 AND CompanyDb IN (@c, N'*')",
                    r => r.GetInt32(0), SqlDb.P("@u", who.SapUserCode), SqlDb.P("@c", who.CompanyDb)).ConfigureAwait(false);
                return n.Count == 1 && n[0] > 0;
            }
            catch (Exception) { return false; }
        }

        private static string Code(Permission p)
        {
            switch (p)
            {
                case Permission.View: return "VIEW";
                case Permission.Print: return "PRINT";
                case Permission.Reprint: return "REPRINT";
                case Permission.Export: return "EXPORT";
                case Permission.DocLayout: return "DOCLAYOUT";
                default: throw new ArgumentOutOfRangeException("p");
            }
        }
    }
}
