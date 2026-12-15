using System;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Phase B1 administrator workflows. Every call re-checks admin status server-side and is audited; any failure denies.
    internal sealed class AdminService
    {
        private readonly SqlDb _db; private readonly IAuthorizationEngine _auth; private readonly IAuditWriter _audit; private readonly SapUserDirectory _dir;
        public AdminService(SqlDb db, IAuthorizationEngine auth, IAuditWriter audit, SapUserDirectory dir) { _db = db; _auth = auth; _audit = audit; _dir = dir; }

        public async Task<AuthDecision> RegisterUserAsync(VerifiedIdentity admin, string targetUser, bool active)
        {
            if (!await _auth.IsAdminAsync(admin).ConfigureAwait(false)) return await Deny(admin, "RegisterUser", targetUser).ConfigureAwait(false);
            var u = await _dir.FindAsync(admin.CompanyDb, targetUser).ConfigureAwait(false);      // must exist in this company's OUSR
            if (u == null) return Fail("Unknown SAP user.");
            await _db.ExecAsync(
                @"MERGE RSM.Users t USING (SELECT @co CompanyDb,@u SapUserCode) s ON t.CompanyDb=s.CompanyDb AND t.SapUserCode=s.SapUserCode
                  WHEN MATCHED THEN UPDATE SET IsActive=@a,SapUserSign=@sg,IsSapSuperUser=@su,UpdatedAtUtc=SYSUTCDATETIME(),UpdatedBy=@by
                  WHEN NOT MATCHED THEN INSERT(CompanyDb,SapUserCode,SapUserSign,IsSapSuperUser,IsActive,CreatedBy) VALUES(@co,@u,@sg,@su,@a,@by);",
                SqlDb.P("@co", admin.CompanyDb), SqlDb.P("@u", u.Code), SqlDb.P("@a", active), SqlDb.P("@sg", u.Sign), SqlDb.P("@su", u.IsSuperUser), SqlDb.P("@by", admin.SapUserCode)).ConfigureAwait(false);
            await _audit.WriteAsync(admin.CompanyDb, admin.SapUserCode, active ? "RegisterUser" : "DeactivateUser", null, u.Code, null, "Success", null).ConfigureAwait(false);
            return new AuthDecision { Allowed = true, Reason = "OK" };
        }

        // Grants are stored under the company, or under N'*' when RSM.Configuration PermissionScope = Shared (mirrors usp_CheckPermission).
        public async Task<AuthDecision> SetPermissionAsync(VerifiedIdentity admin, string targetUser, string docCode, bool view, bool print, bool reprint, bool export, bool docLayouts)
        {
            if (!await _auth.IsAdminAsync(admin).ConfigureAwait(false)) return await Deny(admin, "SetPermission", docCode).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(docCode) || docCode.Length > 20) return Fail("Invalid report code.");
            var known = await _db.QueryAsync("SELECT COUNT(*) FROM RSM.Reports WHERE CompanyDb=@c AND DocCode=@d AND IsActive=1", r => r.GetInt32(0), SqlDb.P("@c", admin.CompanyDb), SqlDb.P("@d", docCode)).ConfigureAwait(false);
            if (known.Count != 1 || known[0] == 0) return Fail("Report is not in the active catalog.");
            var reg = await _db.QueryAsync("SELECT COUNT(*) FROM RSM.Users WHERE CompanyDb=@c AND SapUserCode=@u AND IsActive=1", r => r.GetInt32(0), SqlDb.P("@c", admin.CompanyDb), SqlDb.P("@u", targetUser)).ConfigureAwait(false);
            if (reg.Count != 1 || reg[0] == 0) return Fail("Register the user first.");

            var scope = await _db.QueryAsync("SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'PermissionScope'", r => r.GetString(0)).ConfigureAwait(false);
            string co = scope.Count == 1 && string.Equals(scope[0], "Shared", StringComparison.OrdinalIgnoreCase) ? "*" : admin.CompanyDb;
            bool any = view || print || reprint || export || docLayouts;
            await _db.ExecAsync(
                @"MERGE RSM.UserReportPermissions t USING (SELECT @co CompanyDb,@u SapUserCode,@d DocCode) s ON t.CompanyDb=s.CompanyDb AND t.SapUserCode=s.SapUserCode AND t.DocCode=s.DocCode
                  WHEN MATCHED THEN UPDATE SET CanView=@v,CanPrint=@p,CanReprint=@r,CanExport=@e,CanUseDocLayouts=@l,IsActive=@a,UpdatedAtUtc=SYSUTCDATETIME(),UpdatedBy=@by
                  WHEN NOT MATCHED THEN INSERT(CompanyDb,SapUserCode,DocCode,CanView,CanPrint,CanReprint,CanExport,CanUseDocLayouts,IsActive,GrantedBy) VALUES(@co,@u,@d,@v,@p,@r,@e,@l,@a,@by);",
                SqlDb.P("@co", co), SqlDb.P("@u", targetUser), SqlDb.P("@d", docCode), SqlDb.P("@v", view), SqlDb.P("@p", print), SqlDb.P("@r", reprint),
                SqlDb.P("@e", export), SqlDb.P("@l", docLayouts), SqlDb.P("@a", any), SqlDb.P("@by", admin.SapUserCode)).ConfigureAwait(false);
            await _audit.WriteAsync(admin.CompanyDb, admin.SapUserCode, "SetPermission", docCode, targetUser, null, "Success",
                "V=" + view + " P=" + print + " R=" + reprint + " E=" + export + " D=" + docLayouts).ConfigureAwait(false);
            return new AuthDecision { Allowed = true, Reason = "OK" };
        }

        private async Task<AuthDecision> Deny(VerifiedIdentity who, string action, string target)
        {
            try { await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "AccessDenied:" + action, null, target, null, "Denied", "Not an administrator").ConfigureAwait(false); } catch (Exception) { }
            return Fail("Administrator rights required.");
        }
        private static AuthDecision Fail(string why) { return new AuthDecision { Allowed = false, Reason = why }; }
    }
}
