using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;

namespace Reports
{
    internal static class AppSettings
    {
        public static string Get(string key, string def = "")
        {
            var v = (ConfigurationManager.AppSettings[key] ?? "").Trim();
            return v.Length == 0 ? def : v;
        }

        // RDOC.DocCode prefix of Crystal layouts (RCR = layouts of the Report and Layout Manager). Empty = every RDOC row.
        public static string RdocCodePrefix { get { return Get("RdocCodePrefix", "RCR"); } }

        // Reports whose RDOC.Author is one of these (case-insensitive, ';' separated) are never listed. Default: System. Empty Author is still listed.
        public static string[] HiddenAuthors
        {
            get
            {
                var l = new List<string>();
                foreach (var a in Get("HiddenAuthors", "System").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)) { var t = a.Trim(); if (t.Length > 0) l.Add(t); }
                return l.ToArray();
            }
        }

        // Broker (phase B2). HTTPS only; plain http is accepted only for http://localhost when AllowPlainHttpLoopback=true (tests).
        public static string BrokerUrl { get { return Get("BrokerUrl", "https://localhost:8443/"); } }
        public static bool AllowPlainHttpLoopback { get { return Get("AllowPlainHttpLoopback", "false") == "true"; } }

        // Rows per page of the Report Center table (10..200).
        public static int PageSize { get { int n; return int.TryParse(Get("PageSize", "50"), out n) ? Math.Max(10, Math.Min(200, n)) : 50; } }

        // Build the B1 menu index once when the add-on starts, so opening the Report Center does not pay for it.
        public static bool PreloadMenus { get { return Get("PreloadMenus", "true") == "true"; } }

        // A B1 menu item can only stand for a report if its UID matches this regular expression (user-defined report menus have a GUID as UID).
        public static string MenuUidPattern { get { return Get("MenuUidPattern", "^[0-9a-fA-F]{32}$"); } }

        // Optional fixed links DocCode -> B1 menu UID, for reports whose menu text differs from RDOC.DocName: "RCRI0146=b407...;RCRI0200=..."
        public static Dictionary<string, string> MenuMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Get("MenuMap").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int i = pair.IndexOf('=');
                if (i > 0) map[pair.Substring(0, i).Trim()] = pair.Substring(i + 1).Trim();
            }
            return map;
        }
    }

    internal static class Diag
    {
        public static void Log(string m)
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "Reports.log"), DateTime.Now.ToString("HH:mm:ss.fff") + "  " + m + Environment.NewLine); } catch { }
        }
    }
}
