using System;
using System.Linq;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // A password the user chose breaks the password policy (shown to the user as is: the text is ours, never an internal message).
    internal sealed class PasswordPolicyException : Exception { public PasswordPolicyException(string m) : base(m) { } }

    // The per-user REPORT PASSWORD (one per user, valid for every report): PBKDF2-SHA256 hash + salt, lockout, expiry. Chosen by the user
    // (SetOwnAsync, after B1-password proof) or assigned/reset by an administrator. Plaintext is never stored or logged.
    // It opens the Report Center (login) and unlocks a document that was already printed. Table RSM.UserCredentials is unchanged.
    internal sealed class CredentialService : ICredentialService
    {
        private sealed class Cred { public int Iterations; public byte[] Salt, Hash; public string Status; public DateTime? LockedUntil, ExpiresAt; }

        private readonly SqlDb _db;
        private readonly IAuthorizationEngine _auth;
        private readonly IAuditWriter _audit;
        public CredentialService(SqlDb db, IAuthorizationEngine auth, IAuditWriter audit) { _db = db; _auth = auth; _audit = audit; }

        public async Task<AuthDecision> ValidateAsync(VerifiedIdentity who, string password)
        {
            var rows = await _db.QueryAsync(
                "SELECT Iterations,Salt,PasswordHash,Status,LockedUntilUtc,ExpiresAtUtc FROM RSM.UserCredentials WHERE CompanyDb=@c AND SapUserCode=@u",
                r => new Cred
                {
                    Iterations = r.GetInt32(0), Salt = (byte[])r[1], Hash = (byte[])r[2], Status = r.GetString(3),
                    LockedUntil = r.IsDBNull(4) ? (DateTime?)null : r.GetDateTime(4), ExpiresAt = r.IsDBNull(5) ? (DateTime?)null : r.GetDateTime(5)
                }, SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode)).ConfigureAwait(false);

            if (rows.Count != 1) return await Deny(who, "No report password set").ConfigureAwait(false);
            var c = rows[0]; var now = DateTime.UtcNow;
            if (c.Status == "Disabled") return await Deny(who, "Credential disabled").ConfigureAwait(false);
            if (c.Status == "Expired" || (c.ExpiresAt.HasValue && c.ExpiresAt.Value < now)) return await Deny(who, "Credential expired").ConfigureAwait(false);
            if (c.Status == "Locked" && (!c.LockedUntil.HasValue || c.LockedUntil.Value > now)) return await Deny(who, "Credential locked").ConfigureAwait(false);

            // Always do the hash work, so timing does not reveal whether a state check failed first.
            bool ok = PasswordHasher.SlowEquals(PasswordHasher.Hash(password ?? "", c.Salt, c.Iterations), c.Hash);
            if (ok)
            {
                await _db.ExecAsync("UPDATE RSM.UserCredentials SET Status='Active',FailedAttempts=0,LockedUntilUtc=NULL,LastSuccessUtc=SYSUTCDATETIME() WHERE CompanyDb=@c AND SapUserCode=@u",
                    SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode)).ConfigureAwait(false);
                await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "ExportPasswordValidated", null, null, null, "Success", null).ConfigureAwait(false);
                return new AuthDecision { Allowed = true, Reason = "OK" };
            }
            int max = await Cfg("MaxFailedCredentialAttempts", 5).ConfigureAwait(false), mins = await Cfg("CredentialLockMinutes", 15).ConfigureAwait(false);
            await _db.ExecAsync(@"UPDATE RSM.UserCredentials SET FailedAttempts=FailedAttempts+1, LastFailureUtc=SYSUTCDATETIME(), UpdatedAtUtc=SYSUTCDATETIME(),
                    Status=CASE WHEN FailedAttempts+1>=@max THEN 'Locked' ELSE Status END,
                    LockedUntilUtc=CASE WHEN FailedAttempts+1>=@max THEN DATEADD(MINUTE,@mins,SYSUTCDATETIME()) ELSE LockedUntilUtc END
                    WHERE CompanyDb=@c AND SapUserCode=@u",
                SqlDb.P("@max", max), SqlDb.P("@mins", mins), SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode)).ConfigureAwait(false);
            return await Deny(who, "Wrong report password").ConfigureAwait(false);
        }

        public Task AssignAsync(VerifiedIdentity admin, string targetUser, string initialPassword) { return Store(admin, targetUser, initialPassword, "Assigned", null); }
        public Task ResetAsync(VerifiedIdentity admin, string targetUser, string newPassword, string reason) { return Store(admin, targetUser, newPassword, "Reset", reason); }

        private async Task Store(VerifiedIdentity admin, string target, string password, string evt, string reason)
        {
            // Independent check: the caller's claim is not enough.
            if (!await _auth.IsAdminAsync(admin).ConfigureAwait(false))
            {
                await _audit.WriteAsync(admin.CompanyDb, admin.SapUserCode, "Credential" + evt, null, null, null, "Denied", "Not an administrator").ConfigureAwait(false);
                throw new UnauthorizedAccessException("Administrator rights required.");
            }
            if (string.IsNullOrWhiteSpace(target)) throw new ArgumentException("Target user required.");
            string bad = PolicyError(target, password, MinLen());
            if (bad != null) throw new ArgumentException(bad);
            await Write(admin.CompanyDb, target, password, admin.SapUserCode, evt, reason).ConfigureAwait(false);
            await _audit.WriteAsync(admin.CompanyDb, admin.SapUserCode, "Credential" + evt, null, null, null, "Success", "target=" + target).ConfigureAwait(false);
        }

        // The user chooses the password. Identity is NOT checked here: the caller proved it (B1 password through the DI API logon).
        public async Task SetOwnAsync(VerifiedIdentity who, string newPassword)
        {
            string bad = PolicyError(who.SapUserCode, newPassword, MinLen());
            if (bad != null) throw new PasswordPolicyException(bad);
            var reg = await _db.QueryAsync("SELECT COUNT(*) FROM RSM.Users WHERE CompanyDb=@c AND SapUserCode=@u AND IsActive=1", r => r.GetInt32(0),
                SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode)).ConfigureAwait(false);
            if (reg.Count != 1 || reg[0] == 0) throw new UnauthorizedAccessException("You are not registered for the Report Center. Ask an administrator.");
            var had = await _db.QueryAsync("SELECT COUNT(*) FROM RSM.UserCredentials WHERE CompanyDb=@c AND SapUserCode=@u", r => r.GetInt32(0),
                SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode)).ConfigureAwait(false);
            // Same event names as the admin path ('Assigned' first time, 'Reset' afterwards): the history table is not changed. The reason tells who chose it.
            string evt = had.Count == 1 && had[0] > 0 ? "Reset" : "Assigned";
            await Write(who.CompanyDb, who.SapUserCode, newPassword, who.SapUserCode, evt, "Chosen by the user").ConfigureAwait(false);
            await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "Credential" + evt, null, null, null, "Success", "target=self").ConfigureAwait(false);
        }

        // Pure rule, self-tested. Returns null when the password is acceptable, otherwise the text to show the user.
        public static string PolicyError(string user, string password, int minLength)
        {
            if (string.IsNullOrEmpty(password)) return "Enter a password.";
            if (string.IsNullOrWhiteSpace(password)) return "The password cannot be only spaces.";
            if (password.Length < minLength) return "The password must have at least " + minLength + " characters.";
            if (password.Length > 128) return "The password can have at most 128 characters.";
            if (!string.IsNullOrEmpty(user) && string.Equals(password.Trim(), user.Trim(), StringComparison.OrdinalIgnoreCase)) return "The password must be different from your user code.";
            return null;
        }

        private static int MinLen() { return Math.Max(4, Math.Min(64, Settings.GetInt("ReportPasswordMinLength", 6))); }

        private async Task Write(string company, string target, string password, string by, string evt, string reason)
        {
            int iter = await Cfg("Pbkdf2Iterations", 210000).ConfigureAwait(false), days = await Cfg("CredentialExpiryDays", 90).ConfigureAwait(false);
            byte[] salt = PasswordHasher.NewSalt(), hash = PasswordHasher.Hash(password, salt, iter);
            object exp = days > 0 ? (object)DateTime.UtcNow.AddDays(days) : null;

            await _db.ExecAsync(@"SET XACT_ABORT ON; BEGIN TRAN;
                IF EXISTS(SELECT 1 FROM RSM.UserCredentials WHERE CompanyDb=@c AND SapUserCode=@u)
                  UPDATE RSM.UserCredentials SET Algorithm='PBKDF2-SHA256',Iterations=@it,Salt=@s,PasswordHash=@h,Status='Active',FailedAttempts=0,
                         LockedUntilUtc=NULL,ExpiresAtUtc=@exp,AssignedBy=@by,UpdatedAtUtc=SYSUTCDATETIME() WHERE CompanyDb=@c AND SapUserCode=@u;
                ELSE
                  INSERT RSM.UserCredentials(CompanyDb,SapUserCode,Iterations,Salt,PasswordHash,ExpiresAtUtc,AssignedBy) VALUES(@c,@u,@it,@s,@h,@exp,@by);
                INSERT RSM.CredentialHistory(CompanyDb,SapUserCode,EventType,PerformedBy,Reason) VALUES(@c,@u,@ev,@by,@r);
                COMMIT;",
                SqlDb.P("@c", company), SqlDb.P("@u", target), SqlDb.P("@it", iter), SqlDb.P("@s", salt), SqlDb.P("@h", hash),
                SqlDb.P("@exp", exp), SqlDb.P("@by", by), SqlDb.P("@ev", evt), SqlDb.P("@r", reason)).ConfigureAwait(false);
        }

        private async Task<AuthDecision> Deny(VerifiedIdentity who, string reason)
        {
            await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "ExportPasswordValidated", null, null, null, "Denied", reason).ConfigureAwait(false);
            return new AuthDecision { Allowed = false, Reason = reason };
        }

        private async Task<int> Cfg(string key, int def)
        {
            var v = await _db.QueryAsync("SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=@k", r => r.GetString(0), SqlDb.P("@k", key)).ConfigureAwait(false);
            int n; return v.Count == 1 && int.TryParse(v[0], out n) ? n : def;
        }
    }
}
