using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Reads OUSR of an ALLOWED company database with a read-only login. Used to re-check superuser status on every request.
    internal sealed class SapUserDirectory
    {
        public sealed class SapUser { public string Code; public int Sign; public bool IsSuperUser; }

        public async Task<SapUser> FindAsync(string company, string userCode)
        {
            if (!Settings.AllowedCompanies.Contains(company ?? "")) return null;       // never open an arbitrary database
            var b = new SqlConnectionStringBuilder(Settings.B1DbConnectionTemplate) { InitialCatalog = company };
            using (var c = new SqlConnection(b.ConnectionString))
            using (var cmd = new SqlCommand("SELECT USER_CODE, USERID, SUPERUSER FROM OUSR WHERE USER_CODE = @u", c))
            {
                cmd.Parameters.AddWithValue("@u", userCode ?? "");
                await c.OpenAsync().ConfigureAwait(false);
                using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    if (!await r.ReadAsync().ConfigureAwait(false)) return null;
                    return new SapUser { Code = r.GetString(0), Sign = Convert.ToInt32(r[1]), IsSuperUser = Convert.ToString(r[2]) == "Y" };
                }
            }
        }
    }

    // Proof of identity = the user's own B1 password, checked by B1 itself through a DI API logon that is closed at once.
    // (Option (a) of the design pack. The DI logon briefly uses a licence session: verify this is acceptable for your licences.)
    internal sealed class DiIdentityVerifier : IIdentityVerifier
    {
        private readonly SapUserDirectory _dir;
        public DiIdentityVerifier(SapUserDirectory dir) { _dir = dir; }

        public async Task<VerifiedIdentity> VerifyAsync(string company, string user, string password)
        {
            if (!Settings.AllowedCompanies.Contains(company ?? "") || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password)) return null;
            if (!await Task.Run(() => LogonOnStaThread(company, user, password)).ConfigureAwait(false)) return null;

            var u = await _dir.FindAsync(company, user).ConfigureAwait(false);
            if (u == null) return null;
            return new VerifiedIdentity { CompanyDb = company, SapUserCode = u.Code, IsSapSuperUser = u.IsSuperUser, VerifiedUtc = DateTime.UtcNow };
        }

        // DI API is a COM component: use a dedicated STA thread.
        private static bool LogonOnStaThread(string company, string user, string password)
        {
            bool ok = false;
            var t = new Thread(() =>
            {
                SAPbobsCOM.Company co = null;
                try
                {
                    co = new SAPbobsCOM.Company
                    {
                        Server = Settings.Get("B1Server", "localhost"),
                        CompanyDB = company, UserName = user, Password = password, UseTrusted = false,
                        DbServerType = (SAPbobsCOM.BoDataServerTypes)Enum.Parse(typeof(SAPbobsCOM.BoDataServerTypes), Settings.Get("B1DbServerType", "dst_MSSQL2019"))
                    };
                    ok = co.Connect() == 0;
                }
                catch (Exception) { ok = false; }
                finally
                {
                    if (co != null) { try { if (co.Connected) co.Disconnect(); } catch { } Marshal.ReleaseComObject(co); }
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return ok;
        }
    }

    public sealed class LoginResult { public bool Success; public string Token, Reason; public VerifiedIdentity Identity; }

    // login -> token; token -> identity (re-reads OUSR, so a removed or demoted user loses access at the next request)
    // LoginMode (App.config): ReportPassword (default) = the user signs in with the REPORT PASSWORD he chose (see CredentialService);
    //                         B1Password = the old behaviour, the user's own B1 password checked through the DI API.
    // The B1 password is still needed ONCE to choose or reset the report password (VerifyB1Async): that is the proof it is really him.
    internal sealed class LoginService
    {
        private readonly IIdentityVerifier _verifier; private readonly TokenService _tokens; private readonly SapUserDirectory _dir; private readonly IAuditWriter _audit; private readonly ICredentialService _cred;
        private readonly object _gate = new object();
        private readonly Dictionary<string, KeyValuePair<int, DateTime>> _fails = new Dictionary<string, KeyValuePair<int, DateTime>>(StringComparer.OrdinalIgnoreCase);

        public LoginService(IIdentityVerifier v, TokenService t, SapUserDirectory d, IAuditWriter a, ICredentialService c) { _verifier = v; _tokens = t; _dir = d; _audit = a; _cred = c; }

        public async Task<LoginResult> LoginAsync(string company, string user, string password)
        {
            string key = (company ?? "") + "|" + (user ?? "");
            if (IsThrottled(key)) { await Audit(company, user, "LoginThrottled", "Denied", "Too many failures").ConfigureAwait(false); return Fail("Too many failed attempts. Try later."); }

            bool b1Mode = string.Equals(Settings.Get("LoginMode", "ReportPassword"), "B1Password", StringComparison.OrdinalIgnoreCase);
            var id = b1Mode ? await _verifier.VerifyAsync(company, user, password).ConfigureAwait(false) : await VerifyReportPasswordAsync(company, user, password).ConfigureAwait(false);
            if (id == null)
            {
                RecordFailure(key);
                await Audit(company, user, "Login", "Denied", "Invalid credentials or company").ConfigureAwait(false);
                return Fail("Invalid user, password or company.");       // same text for every cause (also when the user has no report password yet)
            }
            ClearFailures(key);
            await Audit(id.CompanyDb, id.SapUserCode, "Login", "Success", null).ConfigureAwait(false);
            return new LoginResult { Success = true, Identity = id, Token = _tokens.Issue(id.CompanyDb, id.SapUserCode, TimeSpan.FromMinutes(Settings.GetInt("TokenMinutes", 30))) };
        }

        // The user must exist in this company's OUSR; the password is the report password he chose. Any failure = null.
        private async Task<VerifiedIdentity> VerifyReportPasswordAsync(string company, string user, string password)
        {
            if (!Settings.AllowedCompanies.Contains(company ?? "") || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password)) return null;
            var u = await _dir.FindAsync(company, user).ConfigureAwait(false);
            if (u == null) return null;
            var id = new VerifiedIdentity { CompanyDb = company, SapUserCode = u.Code, IsSapSuperUser = u.IsSuperUser, VerifiedUtc = DateTime.UtcNow };
            var d = await _cred.ValidateAsync(id, password).ConfigureAwait(false);      // PBKDF2, persistent lockout, expiry
            return d.Allowed ? id : null;
        }

        // Proof by the user's own B1 password, for choosing or resetting the report password. Has its own failure counter (same limits as login).
        public async Task<VerifiedIdentity> VerifyB1Async(string company, string user, string b1Password)
        {
            string key = "B1|" + (company ?? "") + "|" + (user ?? "");
            if (IsThrottled(key)) { await Audit(company, user, "ReportPasswordSet", "Denied", "Too many failures").ConfigureAwait(false); return null; }
            var id = await _verifier.VerifyAsync(company, user, b1Password).ConfigureAwait(false);
            if (id == null) { RecordFailure(key); await Audit(company, user, "ReportPasswordSet", "Denied", "B1 password not accepted").ConfigureAwait(false); return null; }
            ClearFailures(key); return id;
        }

        public async Task<VerifiedIdentity> FromTokenAsync(string token)
        {
            string co, u;
            if (!_tokens.TryValidate(token, out co, out u)) return null;
            var s = await _dir.FindAsync(co, u).ConfigureAwait(false);
            return s == null ? null : new VerifiedIdentity { CompanyDb = co, SapUserCode = s.Code, IsSapSuperUser = s.IsSuperUser, VerifiedUtc = DateTime.UtcNow };
        }

        private static LoginResult Fail(string why) { return new LoginResult { Success = false, Reason = why }; }
        private Task Audit(string c, string u, string a, string r, string why) { return _audit.WriteAsync(c, u, a, null, null, null, r, why); }

        private bool IsThrottled(string k)
        {
            lock (_gate)
            {
                KeyValuePair<int, DateTime> e;
                if (!_fails.TryGetValue(k, out e)) return false;
                if (DateTime.UtcNow > e.Value) { _fails.Remove(k); return false; }
                return e.Key >= Settings.GetInt("LoginMaxFailures", 5);
            }
        }
        private void RecordFailure(string k)
        {
            lock (_gate)
            {
                KeyValuePair<int, DateTime> e; int n = _fails.TryGetValue(k, out e) && DateTime.UtcNow <= e.Value ? e.Key : 0;
                _fails[k] = new KeyValuePair<int, DateTime>(n + 1, DateTime.UtcNow.AddMinutes(Settings.GetInt("LoginLockMinutes", 15)));
            }
        }
        private void ClearFailures(string k) { lock (_gate) _fails.Remove(k); }
    }
}
