using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Guard
{
    // All access to the RG_ user tables. Any error throws, so callers fail closed. Not compiled.
    internal sealed class Store
    {
        private const int Iterations = 210000;
        private readonly SAPbobsCOM.Company _co;
        public Store(SAPbobsCOM.Company co) { _co = co; }
        public string User { get { return _co.UserName; } }

        // ---- setup (B1 superuser only). The first superuser to run it becomes the first administrator.
        public void Setup()
        {
            if (Scalar("SELECT SUPERUSER FROM OUSR WHERE USER_CODE = " + Lit(User)) != "Y")
                throw new InvalidOperationException("Run the setup as a B1 superuser.");
            Table("RG_AUTH", "Hash:100", "Salt:100", "Iter:10", "Status:10", "Fails:10");
            Table("RG_ADMIN");
            Table("RG_PRINT", "DocNum:20", "Count:10", "LastUser:50", "LastAt:19");
            Table("RG_APPROVAL", "Action:10", "User:50", "Auth:50", "Doc:50", "Result:30", "At:19", "UsedAt:19");
            Table("RG_CONFIG", "Value:100");
            if (Scalar("SELECT COUNT(*) FROM [@RG_ADMIN]") == "0") Save("RG_ADMIN", User);
            if (Get("RG_CONFIG", "MaxFailed", "Value") == null) Save("RG_CONFIG", "MaxFailed", "Value", "5");
            if (Get("RG_CONFIG", "ApprovalMinutes", "Value") == null) Save("RG_CONFIG", "ApprovalMinutes", "Value", "10");
        }

        private void Table(string name, params string[] fields)
        {
            var t = (SAPbobsCOM.UserTablesMD)_co.GetBusinessObject(SAPbobsCOM.BoObjectTypes.oUserTables);
            try
            {
                if (!t.GetByKey(name))
                {
                    t.TableName = name; t.TableDescription = name; t.TableType = SAPbobsCOM.BoUTBTableType.bott_NoObject;
                    Check(t.Add(), name);
                }
            }
            finally { Release(t); }
            foreach (var spec in fields)
            {
                var p = spec.Split(':');
                if (Scalar("SELECT COUNT(*) FROM CUFD WHERE TableID = " + Lit("@" + name) + " AND AliasID = " + Lit(p[0])) != "0") continue;
                var f = (SAPbobsCOM.UserFieldsMD)_co.GetBusinessObject(SAPbobsCOM.BoObjectTypes.oUserFields);
                try
                {
                    f.TableName = "@" + name; f.Name = p[0]; f.Description = p[0];
                    f.Type = SAPbobsCOM.BoFieldTypes.db_Alpha; f.EditSize = int.Parse(p[1]);
                    Check(f.Add(), name + "." + p[0]);
                }
                finally { Release(f); }
            }
        }

        // ---- roles and passwords
        public bool IsAdmin()
        {
            if (Scalar("SELECT COUNT(*) FROM OUTB WHERE TableName = 'RG_ADMIN'") == "0")
                throw new InvalidOperationException("Guard tables are missing in this company. Run Modules > Print Guard > Set up tables first.");
            return Scalar("SELECT COUNT(*) FROM [@RG_ADMIN] WHERE Code = " + Lit(User)) == "1";
        }
        public void AddAdmin(string code) { Demand(code); Save("RG_ADMIN", Canonical(code)); }

        public void SetPassword(string code, string password)        // also unlocks and re-enables
        {
            Demand(code);
            if (password.Length < 6 || string.IsNullOrWhiteSpace(password) || string.Equals(password, code, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Use at least 6 characters, different from the user code.");
            var salt = new byte[32];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(salt);
            Save("RG_AUTH", Canonical(code), "Hash", Convert.ToBase64String(Hash(password, salt, Iterations)), "Salt", Convert.ToBase64String(salt),
                 "Iter", Iterations.ToString(), "Status", "Active", "Fails", "0");
        }

        public void Disable(string code) { Demand(code); Save("RG_AUTH", Canonical(code), "Status", "Disabled"); }

        // One approval attempt: checked and logged. Returns "OK" or the reason it was refused.
        public string Approve(string authorizer, string password, string action, string doc)
        {
            string result = Verify(authorizer, password);
            Save("RG_APPROVAL", Guid.NewGuid().ToString("N"), "Action", action, "User", User, "Auth", authorizer, "Doc", doc, "Result", result, "At", Now());
            return result;
        }

        private string Verify(string code, string password)
        {
            if (string.Equals(code, User, StringComparison.OrdinalIgnoreCase)) return "Cannot approve yourself";
            string status = Get("RG_AUTH", code, "Status");
            if (status != "Active") return status == "Locked" ? "Authorizer is locked" : "Not an active authorizer";
            var hash = Hash(password, Convert.FromBase64String(Get("RG_AUTH", code, "Salt")), int.Parse(Get("RG_AUTH", code, "Iter")));
            var stored = Convert.FromBase64String(Get("RG_AUTH", code, "Hash"));
            int diff = hash.Length ^ stored.Length;
            for (int i = 0; i < hash.Length && i < stored.Length; i++) diff |= hash[i] ^ stored[i];
            if (diff == 0) { Save("RG_AUTH", code, "Fails", "0"); return "OK"; }
            int fails = int.Parse(Get("RG_AUTH", code, "Fails"), CultureInfo.InvariantCulture) + 1;
            int max = int.Parse(Get("RG_CONFIG", "MaxFailed", "Value"), CultureInfo.InvariantCulture);
            Save("RG_AUTH", code, "Fails", fails.ToString(), "Status", fails >= max ? "Locked" : "Active");
            return "Wrong password";
        }

        private static byte[] Hash(string pw, byte[] salt, int iterations)
        {
            using (var k = new Rfc2898DeriveBytes(pw, salt, iterations, HashAlgorithmName.SHA256)) return k.GetBytes(32);
        }

        private void Demand(string code)
        {
            if (!IsAdmin()) throw new InvalidOperationException("Administrator rights required.");
            if (Canonical(code).Length == 0) throw new InvalidOperationException("Unknown B1 user code.");
        }
        private string Canonical(string code) { return Scalar("SELECT USER_CODE FROM OUSR WHERE USER_CODE = " + Lit(code)); }

        // ---- print history
        public int PrintCount(string key)
        {
            // a missing table throws here, so the caller blocks
            string n = Get("RG_PRINT", key, "Count");
            return n == null ? 0 : int.Parse(n, CultureInfo.InvariantCulture);
        }

        public void CountPrint(string key, string docNum)
        {
            Save("RG_PRINT", key, "DocNum", docNum, "Count", (PrintCount(key) + 1).ToString(CultureInfo.InvariantCulture), "LastUser", User, "LastAt", Now());
        }

        // ---- UDT helpers
        private string Get(string table, string code, string field)
        {
            var t = _co.UserTables.Item(table);
            try { return t.GetByKey(code) ? Convert.ToString(t.UserFields.Fields.Item("U_" + field).Value) : null; }
            finally { Release(t); }
        }

        private void Save(string table, string code, params string[] pairs)      // insert or update
        {
            var t = _co.UserTables.Item(table);
            try
            {
                bool exists = t.GetByKey(code);
                if (!exists) { t.Code = code; t.Name = code; }
                for (int i = 0; i < pairs.Length; i += 2) t.UserFields.Fields.Item("U_" + pairs[i]).Value = pairs[i + 1];
                Check(exists ? t.Update() : t.Add(), table);
            }
            finally { Release(t); }
        }

        private string Scalar(string sql)
        {
            var rs = (SAPbobsCOM.Recordset)_co.GetBusinessObject(SAPbobsCOM.BoObjectTypes.BoRecordset);
            try { rs.DoQuery(sql); return rs.EoF ? "" : Convert.ToString(rs.Fields.Item(0).Value); }
            finally { Release(rs); }
        }

        private void Check(int rc, string what) { if (rc != 0) throw new InvalidOperationException(what + ": " + _co.GetLastErrorDescription()); }
        private static void Release(object o) { Marshal.ReleaseComObject(o); GC.Collect(); }
        private static string Lit(string s) { return "'" + (s ?? "").Replace("'", "''") + "'"; }
        private static string Now() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }
    }
}