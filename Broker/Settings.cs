using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;

namespace B1ReportSecurity.Broker
{
    internal static class Settings
    {
        public static string Get(string k, string d = "") { var v = (ConfigurationManager.AppSettings[k] ?? "").Trim(); return v.Length == 0 ? d : v; }
        public static int GetInt(string k, int d) { int n; return int.TryParse(Get(k), out n) ? n : d; }
        public static string RsmConnection { get { return Get("RsmConnection"); } }
        public static string B1DbConnectionTemplate { get { return Get("B1DbConnectionTemplate"); } }
        public static HashSet<string> AllowedCompanies { get { return new HashSet<string>(Get("AllowedCompanies").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase); } }
    }
}
