using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Phase B1 HTTPS endpoint (HttpListener). Routes: POST /api/login, POST /api/report-password/set, GET /api/reports, GET /api/reports/{code}/schema, POST /api/reports/{code}/render, GET /api/renders/{id}/pages/{n}, POST /api/renders/{id}/unlock, GET /api/renders/{id}/print-info, POST /api/renders/{id}/print, POST /admin/users, /admin/permissions, /admin/sync.
    // Identity always comes from a broker-issued token; the body never carries company/user claims for authorization.
    // HTTPS: bind a certificate first: netsh http add sslcert ipport=0.0.0.0:8443 certhash=<thumbprint> appid={guid}
    internal sealed class ApiHost
    {
        private const int MaxBody = 64 * 1024;
        private readonly LoginService _login; private readonly IReportCatalog _catalog; private readonly AdminService _admin; private readonly IAuthorizationEngine _auth; private readonly RenderService _render; private readonly PrintService _print; private readonly ICredentialService _cred;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = MaxBody };
        private HttpListener _l; private volatile bool _run;

        public ApiHost(LoginService l, IReportCatalog c, AdminService a, IAuthorizationEngine auth, RenderService r, PrintService pr, ICredentialService cred) { _login = l; _catalog = c; _admin = a; _auth = auth; _render = r; _print = pr; _cred = cred; }

        public void Start()
        {
            string prefix = Settings.Get("ListenPrefix", "https://+:8443/");
            bool loopbackTest = Settings.Get("AllowPlainHttpLoopback", "false") == "true" && prefix.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase);
            if (!prefix.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !loopbackTest) throw new InvalidOperationException("ListenPrefix must be https:// (plain http only for localhost tests).");
            _l = new HttpListener(); _l.Prefixes.Add(prefix); _l.Start(); _run = true;
            Task.Run(async () => { while (_run) { HttpListenerContext c; try { c = await _l.GetContextAsync().ConfigureAwait(false); } catch (Exception) { break; } var t = Task.Run(() => Handle(c)); } });
        }
        public void Stop() { _run = false; try { if (_l != null) _l.Close(); } catch (Exception) { } }

        private async Task Handle(HttpListenerContext ctx)
        {
            try
            {
                string rawPath = ctx.Request.Url.AbsolutePath.TrimEnd('/'), path = rawPath.ToLowerInvariant(), m = ctx.Request.HttpMethod;
                var seg = rawPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                var body = m == "POST" ? ReadBody(ctx.Request) : null;

                if (m == "POST" && path == "/api/login")
                {
                    var r = await _login.LoginAsync(S(body, "company"), S(body, "user"), S(body, "password")).ConfigureAwait(false);
                    Write(ctx, r.Success ? 200 : 401, r.Success ? (object)new { token = r.Token, user = r.Identity.SapUserCode, company = r.Identity.CompanyDb } : new { error = r.Reason }); return;
                }

                // Choose or change the REPORT PASSWORD. No token yet (a new user cannot sign in): the proof is the user's own B1 password (DI API), with its own throttle.
                // Passwords are read from the body only; never logged or echoed. Policy texts and "not registered" are ours and safe to return.
                if (m == "POST" && path == "/api/report-password/set")
                {
                    var pid = await _login.VerifyB1Async(S(body, "company"), S(body, "user"), S(body, "b1Password")).ConfigureAwait(false);
                    if (pid == null) { Write(ctx, 401, new { error = "Invalid user, B1 password or company." }); return; }
                    try { await _cred.SetOwnAsync(pid, S(body, "newPassword")).ConfigureAwait(false); Write(ctx, 200, new { ok = true }); }
                    catch (PasswordPolicyException px) { Write(ctx, 400, new { error = px.Message }); }
                    catch (UnauthorizedAccessException ux) { Write(ctx, 403, new { error = ux.Message }); }
                    return;
                }

                var who = await Authenticate(ctx.Request).ConfigureAwait(false);
                if (who == null) { Write(ctx, 401, new { error = "Not authenticated." }); return; }

                if (m == "GET" && path == "/api/reports")
                { var items = await _catalog.ListAsync(who, ctx.Request.QueryString["search"]).ConfigureAwait(false); Write(ctx, 200, items.Select(i => new { code = i.DocCode, name = i.DocName, kind = i.Kind.ToString() })); return; }

                if (m == "POST" && path == "/admin/users")
                { Write(ctx, Status(await _admin.RegisterUserAsync(who, S(body, "user"), B(body, "active", true)).ConfigureAwait(false)), null); return; }
                if (m == "POST" && path == "/admin/permissions")
                { var d = await _admin.SetPermissionAsync(who, S(body, "user"), S(body, "docCode"), B(body, "view", false), B(body, "print", false), B(body, "reprint", false), B(body, "export", false), B(body, "docLayouts", false)).ConfigureAwait(false); Write(ctx, Status(d), null); return; }
                if (m == "POST" && path == "/admin/sync")
                {
                    if (!await _auth.IsAdminAsync(who).ConfigureAwait(false)) { Write(ctx, 403, new { error = "Administrator rights required." }); return; }
                    await _catalog.SyncAsync(who.CompanyDb).ConfigureAwait(false); Write(ctx, 200, new { ok = true }); return;
                }
                // Phase B2: /api/reports/{code}/schema, /api/reports/{code}/render, /api/renders/{id}/pages/{n}
                if (m == "GET" && seg.Length == 4 && seg[0] == "api" && seg[1] == "reports" && seg[3] == "schema")
                {
                    var r = await _render.SchemaAsync(who, seg[2]).ConfigureAwait(false);
                    if (!r.Ok) { WriteFail(ctx, r.Status, r.Error, r.Errors); return; }
                    Write(ctx, 200, r.Value.Select(p => new { key = ParameterValidator.Key(p), name = p.Name, label = p.Label, subReport = p.SubReport, type = p.Type.ToString(), mode = p.Mode.ToString(), multi = p.Multi, required = p.Required, @default = p.Default })); return;
                }
                if (m == "POST" && seg.Length == 4 && seg[0] == "api" && seg[1] == "reports" && seg[3] == "render")
                {
                    object pr; IDictionary<string, object> input = null;
                    if (body != null && body.TryGetValue("params", out pr)) { input = pr as IDictionary<string, object>; if (input == null && pr != null) { Write(ctx, 400, new { error = "Malformed parameters." }); return; } }
                    var r = await _render.RenderAsync(who, seg[2], input).ConfigureAwait(false);
                    if (!r.Ok) { WriteFail(ctx, r.Status, r.Error, r.Errors); return; }
                    Write(ctx, 200, new { renderId = r.Value.RenderId, pageCount = r.Value.PageCount, truncated = r.Value.Truncated, locked = r.Value.Locked, alreadyPrinted = r.Value.AlreadyPrinted }); return;
                }
                if (m == "GET" && seg.Length == 5 && seg[0] == "api" && seg[1] == "renders" && seg[3] == "pages")
                {
                    int n; byte[] png = int.TryParse(seg[4], out n) ? _render.GetPage(who, seg[2], n) : null;
                    if (png == null) { Write(ctx, 404, new { error = "Not found." }); return; }
                    WriteBytes(ctx, "image/png", png); return;
                }
                // Report password gate: a render of an already printed document is locked until its owner enters his report password.
                if (m == "POST" && seg.Length == 4 && seg[0] == "api" && seg[1] == "renders" && seg[3] == "unlock")
                {
                    var r = await _render.UnlockAsync(who, seg[2], S(body, "password")).ConfigureAwait(false);
                    if (!r.Ok) { WriteFail(ctx, r.Status, r.Error, r.Errors); return; }
                    Write(ctx, 200, new { ok = true }); return;
                }
                // Phase B3: print gate. The password is read from the body and passed on; it is never logged or echoed.
                if (m == "GET" && seg.Length == 4 && seg[0] == "api" && seg[1] == "renders" && seg[3] == "print-info")
                {
                    var r = await _print.InfoAsync(who, seg[2]).ConfigureAwait(false);
                    if (!r.Ok) { WriteFail(ctx, r.Status, r.Error, r.Errors); return; }
                    Write(ctx, 200, new { alreadyPrinted = r.Value.AlreadyPrinted, needsPassword = r.Value.NeedsPassword, printers = r.Value.Printers, defaultPrinter = r.Value.DefaultPrinter }); return;
                }
                if (m == "POST" && seg.Length == 4 && seg[0] == "api" && seg[1] == "renders" && seg[3] == "print")
                {
                    var r = await _print.PrintAsync(who, seg[2], S(body, "printer"), S(body, "reprintPassword")).ConfigureAwait(false);
                    if (!r.Ok) { WriteFail(ctx, r.Status, r.Error, r.Errors); return; }
                    Write(ctx, 200, new { status = "SentToSpooler", printId = r.Value.PrintId, reprint = r.Value.Reprint, printer = r.Value.Printer, pages = r.Value.Pages }); return;
                }
                Write(ctx, 404, new { error = "Not found." });
            }
            catch (Exception) { try { Write(ctx, 500, new { error = "Request failed." }); } catch (Exception) { } }   // no internals in responses
        }

        private async Task<VerifiedIdentity> Authenticate(HttpListenerRequest req)
        {
            string h = req.Headers["Authorization"];
            if (h == null || !h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
            try { return await _login.FromTokenAsync(h.Substring(7).Trim()).ConfigureAwait(false); } catch (Exception) { return null; }
        }

        private Dictionary<string, object> ReadBody(HttpListenerRequest req)
        {
            if (req.ContentLength64 > MaxBody) throw new InvalidOperationException("Body too large.");
            using (var rd = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                var buf = new char[MaxBody + 1]; int n = rd.ReadBlock(buf, 0, buf.Length);
                if (n > MaxBody) throw new InvalidOperationException("Body too large.");
                return _json.Deserialize<Dictionary<string, object>>(new string(buf, 0, n)) ?? new Dictionary<string, object>();
            }
        }
        private static string S(Dictionary<string, object> b, string k) { object v; return b != null && b.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null; }
        private static bool B(Dictionary<string, object> b, string k, bool d) { object v; return b != null && b.TryGetValue(k, out v) && v is bool ? (bool)v : d; }
        private static int Status(AuthDecision d) { return d.Allowed ? 200 : (d.Reason != null && d.Reason.StartsWith("Administrator") ? 403 : 400); }

        private void WriteFail(HttpListenerContext ctx, int code, string error, List<string> errors)
        { Write(ctx, code, errors != null && errors.Count > 0 ? (object)new { error = error, errors = errors } : new { error = error }); }

        private static void WriteBytes(HttpListenerContext ctx, string type, byte[] bytes)
        {
            ctx.Response.StatusCode = 200; ctx.Response.ContentType = type; ctx.Response.AddHeader("Cache-Control", "no-store");
            ctx.Response.ContentLength64 = bytes.Length; ctx.Response.OutputStream.Write(bytes, 0, bytes.Length); ctx.Response.Close();
        }

        private void Write(HttpListenerContext ctx, int code, object payload)
        {
            ctx.Response.StatusCode = code; ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.AddHeader("Cache-Control", "no-store");
            var bytes = Encoding.UTF8.GetBytes(payload == null ? "{}" : _json.Serialize(payload));
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length); ctx.Response.Close();
        }
    }
}
