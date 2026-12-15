using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace Reports
{
    // The session token lives in memory only. It is never written to disk or to App.config.
    internal static class BrokerSession { public static string Token, User, Company; }

    internal sealed class BrokerException : Exception
    {
        public readonly int Status; public readonly List<string> Details;
        public BrokerException(int status, string message, List<string> details = null) : base(message) { Status = status; Details = details ?? new List<string>(); }
    }

    internal sealed class SchemaParam
    {
        public string Key, Name, Label, SubReport, Type, Mode, Default; public bool Multi, Required;
    }

    // Locked = the document was already printed: the broker serves no page until the user's report password is given (Unlock).
    internal sealed class RenderResult { public string RenderId; public int PageCount; public bool Truncated, Locked, AlreadyPrinted; }

    // Phase B3. The broker decides first print vs reprint; the add-on only shows what it is told and sends the request.
    internal sealed class PrintInfoResult { public bool AlreadyPrinted, NeedsPassword; public List<string> Printers = new List<string>(); public string DefaultPrinter = ""; }
    internal sealed class PrintResult { public long PrintId; public bool Reprint; public string Printer; public int Pages; }

    // Synchronous calls (B1 UI objects must stay on the UI thread). Certificate validation is the .NET default: never disabled.
    internal sealed class BrokerClient
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 1 << 20 };

        public bool LoggedIn { get { return !string.IsNullOrEmpty(BrokerSession.Token); } }

        private static string Base()
        {
            string u = AppSettings.BrokerUrl; if (!u.EndsWith("/")) u += "/";
            bool https = u.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            bool loop = AppSettings.AllowPlainHttpLoopback && u.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase);
            if (!https && !loop) throw new BrokerException(0, "BrokerUrl must be https:// (the password is sent to it).");
            return u;
        }

        // "password" is the user's REPORT PASSWORD (the one he chose), not the B1 password (broker LoginMode=ReportPassword, the default).
        public void Login(string company, string user, string password)
        {
            var r = Call("POST", "api/login", new Dictionary<string, object> { { "company", company }, { "user", user }, { "password", password } }, false);
            var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(r));
            BrokerSession.Token = Convert.ToString(d["token"]); BrokerSession.User = user; BrokerSession.Company = company;
        }

        public void Logout() { BrokerSession.Token = null; }

        public List<SchemaParam> Schema(string docCode)
        {
            var d = Json.Deserialize<ArrayList>(Encoding.UTF8.GetString(Call("GET", "api/reports/" + Uri.EscapeDataString(docCode) + "/schema", null, true)));
            var list = new List<SchemaParam>();
            foreach (Dictionary<string, object> o in d)
                list.Add(new SchemaParam
                {
                    Key = S(o, "key"), Name = S(o, "name"), Label = S(o, "label"), SubReport = S(o, "subReport"), Type = S(o, "type"), Mode = S(o, "mode"), Default = S(o, "default"),
                    Multi = o.ContainsKey("multi") && o["multi"] is bool && (bool)o["multi"], Required = o.ContainsKey("required") && o["required"] is bool && (bool)o["required"]
                });
            return list;
        }

        public RenderResult Render(string docCode, Dictionary<string, object> parameters)
        {
            var r = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Call("POST", "api/reports/" + Uri.EscapeDataString(docCode) + "/render",
                new Dictionary<string, object> { { "params", parameters } }, true)));
            return new RenderResult
            {
                RenderId = S(r, "renderId"), PageCount = Convert.ToInt32(r["pageCount"]), Truncated = r.ContainsKey("truncated") && r["truncated"] is bool && (bool)r["truncated"],
                Locked = r.ContainsKey("locked") && r["locked"] is bool && (bool)r["locked"], AlreadyPrinted = r.ContainsKey("alreadyPrinted") && r["alreadyPrinted"] is bool && (bool)r["alreadyPrinted"]
            };
        }

        // Opens a locked render (document already printed) with the user's report password. The password goes only to the broker (HTTPS) and is not kept.
        public void Unlock(string renderId, string password)
        {
            Call("POST", "api/renders/" + Uri.EscapeDataString(renderId) + "/unlock", new Dictionary<string, object> { { "password", password } }, true);
        }

        // Choose or change the report password. No sign-in needed (a new user has none yet): the B1 password proves who he is. Neither password is kept.
        public void SetReportPassword(string company, string user, string b1Password, string newPassword)
        {
            Call("POST", "api/report-password/set", new Dictionary<string, object> { { "company", company }, { "user", user }, { "b1Password", b1Password }, { "newPassword", newPassword } }, false);
        }

        public PrintInfoResult PrintInfo(string renderId)
        {
            var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Call("GET", "api/renders/" + Uri.EscapeDataString(renderId) + "/print-info", null, true)));
            var r = new PrintInfoResult
            {
                AlreadyPrinted = d.ContainsKey("alreadyPrinted") && d["alreadyPrinted"] is bool && (bool)d["alreadyPrinted"],
                NeedsPassword = d.ContainsKey("needsPassword") && d["needsPassword"] is bool && (bool)d["needsPassword"],
                DefaultPrinter = S(d, "defaultPrinter")
            };
            var list = d.ContainsKey("printers") ? d["printers"] as IEnumerable : null;
            if (list != null) foreach (var p in list) r.Printers.Add(Convert.ToString(p));
            return r;
        }

        // The reprint password goes only to the broker (HTTPS) and is not kept.
        public PrintResult Print(string renderId, string printer, string reprintPassword)
        {
            var body = new Dictionary<string, object> { { "printer", printer } };
            if (!string.IsNullOrEmpty(reprintPassword)) body["reprintPassword"] = reprintPassword;
            var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Call("POST", "api/renders/" + Uri.EscapeDataString(renderId) + "/print", body, true)));
            return new PrintResult
            {
                PrintId = d.ContainsKey("printId") ? Convert.ToInt64(d["printId"]) : 0, Printer = S(d, "printer"),
                Reprint = d.ContainsKey("reprint") && d["reprint"] is bool && (bool)d["reprint"], Pages = d.ContainsKey("pages") ? Convert.ToInt32(d["pages"]) : 0
            };
        }

        public byte[] Page(string renderId, int page) { return Call("GET", "api/renders/" + Uri.EscapeDataString(renderId) + "/pages/" + page, null, true); }

        private static string S(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : ""; }

        private static byte[] Call(string method, string path, object body, bool auth)
        {
            var req = (HttpWebRequest)WebRequest.Create(Base() + path);
            req.Method = method; req.Timeout = 130000; req.ReadWriteTimeout = 130000; req.Accept = "application/json, image/png";
            if (auth) { if (string.IsNullOrEmpty(BrokerSession.Token)) throw new BrokerException(401, "Not signed in."); req.Headers["Authorization"] = "Bearer " + BrokerSession.Token; }
            try
            {
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(Json.Serialize(body)); req.ContentType = "application/json"; req.ContentLength = bytes.Length;
                    using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse()) return ReadAll(resp);
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp == null) throw new BrokerException(0, "Broker not reachable: " + ex.Status);
                int code = (int)resp.StatusCode; string msg = "Request failed (" + code + ").", detail = null; var details = new List<string>();
                try
                {
                    var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(ReadAll(resp)));
                    if (d.ContainsKey("error")) msg = Convert.ToString(d["error"]);
                    var errs = d.ContainsKey("errors") ? d["errors"] as IEnumerable : null;
                    if (errs != null) foreach (var e in errs) details.Add(Convert.ToString(e));
                    detail = details.Count > 0 ? string.Join("; ", details) : null;
                }
                catch (Exception) { }
                if (code == 401 && auth) BrokerSession.Token = null;
                throw new BrokerException(code, detail == null ? msg : msg + " " + detail, details);
            }
        }

        private static byte[] ReadAll(HttpWebResponse r)
        {
            using (var s = r.GetResponseStream()) using (var ms = new MemoryStream()) { s.CopyTo(ms); return ms.ToArray(); }
        }
    }
}
