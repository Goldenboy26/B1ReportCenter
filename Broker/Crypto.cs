using System;
using System.Security.Cryptography;
using System.Text;

namespace B1ReportSecurity.Broker
{
    // Pure functions, no SQL or SAP: covered by --selftest.
    internal static class PasswordHasher
    {
        public static byte[] NewSalt() { var s = new byte[32]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(s); return s; }

        public static byte[] Hash(string password, byte[] salt, int iterations)
        {
            using (var k = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256)) return k.GetBytes(32);
        }

        public static bool SlowEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }
    }

    // Short-lived signed token: base64url(company|user|expiry).base64url(HMAC-SHA256). Carries NO password and NO privilege flag:
    // the superuser/administrator status is re-read from the databases on every request.
    internal sealed class TokenService
    {
        private readonly byte[] _key;
        public TokenService(byte[] key)
        {
            if (key == null || key.Length < 32) throw new ArgumentException("Token key must be at least 32 bytes.");
            _key = key;
        }

        public string Issue(string company, string user, TimeSpan life)
        {
            if (company.IndexOf('|') >= 0 || user.IndexOf('|') >= 0) throw new ArgumentException("Illegal character.");
            long exp = DateTimeOffset.UtcNow.Add(life).ToUnixTimeSeconds();
            byte[] payload = Encoding.UTF8.GetBytes(company + "|" + user + "|" + exp);
            return B64(payload) + "." + B64(Sign(payload));
        }

        public bool TryValidate(string token, out string company, out string user)
        {
            company = user = null;
            if (string.IsNullOrEmpty(token)) return false;
            var parts = token.Split('.');
            if (parts.Length != 2) return false;
            try
            {
                byte[] payload = Unb64(parts[0]);
                if (!PasswordHasher.SlowEquals(Sign(payload), Unb64(parts[1]))) return false;
                var f = Encoding.UTF8.GetString(payload).Split('|');
                long exp;
                if (f.Length != 3 || !long.TryParse(f[2], out exp)) return false;
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
                company = f[0]; user = f[1]; return true;
            }
            catch (FormatException) { return false; }
        }

        private byte[] Sign(byte[] data) { using (var h = new HMACSHA256(_key)) return h.ComputeHash(data); }
        private static string B64(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        private static byte[] Unb64(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Convert.FromBase64String(s);
        }
    }
}
