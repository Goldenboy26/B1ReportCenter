using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Phase B3: print / reprint gate. The broker decides, records, and hands the job to the Windows spooler. The client never prints from
    // its own copy of the report: it only asks. "Completed" in RSM.PrintHistory means SENT TO THE SPOOLER, not that paper came out.
    internal sealed class PrintSource { public string Company, User, DocCode; public Guid SessionId; public byte[] ParamFingerprint, Pdf; public bool PasswordVerified; }   // PasswordVerified: this render was unlocked with the report password
    internal sealed class PrintInfo { public bool AlreadyPrinted, NeedsPassword; public List<string> Printers = new List<string>(); public string DefaultPrinter; }
    internal sealed class PrintOutcome { public long PrintId; public bool Reprint; public string Printer; public int Pages; }

    // Was this document (company + report + parameters) already printed, and does a reprint need the credential?  Item1 = already printed, Item2 = credential needed.
    // Read-only; the real decision stays in RSM.usp_BeginPrint (transaction + lock). Throws when the state cannot be read: callers fail closed.
    internal static class PrintStateQuery
    {
        public static async Task<Tuple<bool, bool>> ReadAsync(SqlDb rsm, string company, string docCode, byte[] paramFingerprint)
        {
            var key = PrintService.InstanceKey(company, docCode, paramFingerprint);
            var r = await rsm.ProcQueryAsync("RSM.usp_PrintState", x => Tuple.Create(x.GetBoolean(0), x.GetBoolean(1)),
                SqlDb.P("@CompanyDb", company), SqlDb.P("@DocCode", docCode), SqlDb.P("@InstanceKey", key)).ConfigureAwait(false);
            if (r.Count != 1) throw new InvalidOperationException("No state");
            return r[0];
        }
    }

    internal interface ISpooler
    {
        List<string> InstalledPrinters();
        void Print(string printer, List<byte[]> pngPages, string jobName);      // returns when the job has been handed to the spooler
    }

    internal sealed class PrintService
    {
        private readonly SqlDb _rsm; private readonly IAuthorizationEngine _auth; private readonly ICredentialService _cred; private readonly IAuditWriter _audit;
        private readonly RenderService _render; private readonly IPageRasterizer _raster; private readonly ISpooler _spooler; private readonly ExecutionQueue _queue;

        public PrintService(SqlDb rsm, IAuthorizationEngine auth, ICredentialService cred, IAuditWriter audit, RenderService render, IPageRasterizer raster, ISpooler spooler, ExecutionQueue queue)
        { _rsm = rsm; _auth = auth; _cred = cred; _audit = audit; _render = render; _raster = raster; _spooler = spooler; _queue = queue; }

        // ------------------------------------------------------------------ pure helpers (self-tested)

        // Standalone report instance = company + report code + normalized parameter fingerprint (see Architecture_Review section 5).
        // Never keyed by session: two sessions with the same parameters are the same instance.
        public static byte[] InstanceKey(string company, string docCode, byte[] paramFingerprint)
        {
            if (paramFingerprint == null || paramFingerprint.Length == 0) throw new ArgumentException("Parameter fingerprint required.");
            string text = (company ?? "").ToUpperInvariant() + "|" + (docCode ?? "").ToUpperInvariant() + "|" + BitConverter.ToString(paramFingerprint).Replace("-", "");
            using (var sha = SHA256.Create()) return sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        }

        // A printer is usable only if it is on the allow-list AND installed on the broker host. Empty request = the configured default.
        // Empty allow-list = printing is off (fail closed). Returns null when not usable.
        public static string ResolvePrinter(string requested, string allowedList, string defaultPrinter, IEnumerable<string> installed)
        {
            var allowed = (allowedList ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (allowed.Count == 0) return null;
            string want = string.IsNullOrWhiteSpace(requested) ? (defaultPrinter ?? "").Trim() : requested.Trim();
            if (want.Length == 0) return null;
            string a = allowed.FirstOrDefault(x => string.Equals(x, want, StringComparison.OrdinalIgnoreCase));
            if (a == null) return null;
            return (installed ?? Enumerable.Empty<string>()).FirstOrDefault(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
        }

        // ------------------------------------------------------------------ info for the print dialog

        public async Task<ApiResult<PrintInfo>> InfoAsync(VerifiedIdentity who, string renderId)
        {
            var src = _render.TakeForPrint(who, renderId);
            if (src == null) return ApiResult<PrintInfo>.Fail(404, "Render not found or expired.");
            if (src.ParamFingerprint == null) return ApiResult<PrintInfo>.Fail(409, "This render cannot be printed.");
            try
            {
                var st = await State(src).ConfigureAwait(false);
                var info = new PrintInfo { AlreadyPrinted = st.Item1, NeedsPassword = st.Item1 && st.Item2 && !src.PasswordVerified };      // unlocked render: the password was already given
                var installed = _spooler.InstalledPrinters();
                string allowed = Settings.Get("AllowedPrinters", "");
                info.DefaultPrinter = ResolvePrinter(null, allowed, Settings.Get("DefaultPrinter", ""), installed);
                foreach (var a in allowed.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string p = ResolvePrinter(a, allowed, null, installed);
                    if (p != null && !info.Printers.Contains(p)) info.Printers.Add(p);
                }
                return ApiResult<PrintInfo>.Success(info);
            }
            catch (Exception) { return ApiResult<PrintInfo>.Fail(500, "Print information is not available."); }      // fail closed
        }

        private async Task<Tuple<bool, bool>> State(PrintSource s)
        {
            return await PrintStateQuery.ReadAsync(_rsm, s.Company, s.DocCode, s.ParamFingerprint).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ the gate

        public async Task<ApiResult<PrintOutcome>> PrintAsync(VerifiedIdentity who, string renderId, string printer, string reprintPassword)
        {
            var src = _render.TakeForPrint(who, renderId);                       // owner + expiry checked inside
            if (src == null) return ApiResult<PrintOutcome>.Fail(404, "Render not found or expired.");
            if (src.ParamFingerprint == null) return ApiResult<PrintOutcome>.Fail(409, "This render cannot be printed.");

            string target = ResolvePrinter(printer, Settings.Get("AllowedPrinters", ""), Settings.Get("DefaultPrinter", ""), SafeInstalled());
            if (target == null) return ApiResult<PrintOutcome>.Fail(400, "This printer is not available for report printing.");

            // 1) PRINT right, default deny, denial is audited by the engine
            if (!(await _auth.CheckAsync(who, src.DocCode, Permission.Print).ConfigureAwait(false)).Allowed) return ApiResult<PrintOutcome>.Fail(403, "Not authorized to print this report.");

            byte[] key = InstanceKey(src.Company, src.DocCode, src.ParamFingerprint);
            bool canRe = false; bool? credOk = null; BeginResult b;
            try
            {
                // 2) Look only to decide what to ask. The real first-print / reprint decision is made under lock in usp_BeginPrint.
                var st = await State(src).ConfigureAwait(false);
                if (st.Item1)
                {
                    canRe = (await _auth.CheckAsync(who, src.DocCode, Permission.Reprint).ConfigureAwait(false)).Allowed;
                    if (canRe && st.Item2)
                    {
                        if (src.PasswordVerified) credOk = true;            // the user already entered his report password to open this render
                        else if (!string.IsNullOrEmpty(reprintPassword)) credOk = (await _cred.ValidateAsync(who, reprintPassword).ConfigureAwait(false)).Allowed;
                    }
                }
                // 3) serialized decision + 'Requested' record BEFORE anything is sent to a printer
                var rows = await _rsm.ProcQueryAsync("RSM.usp_BeginPrint",
                    r => new BeginResult { Decision = r.GetString(0), IsReprint = r.GetBoolean(1), PrintId = r.IsDBNull(2) ? (long?)null : r.GetInt64(2) },
                    SqlDb.P("@CompanyDb", src.Company), SqlDb.P("@SapUserCode", src.User), SqlDb.P("@DocCode", src.DocCode), SqlDb.P("@SessionId", src.SessionId),
                    SqlDb.P("@InstanceKey", key), SqlDb.P("@CanPrint", true), SqlDb.P("@CanReprint", canRe), SqlDb.P("@ReprintCredOk", credOk.HasValue ? (object)credOk.Value : null)).ConfigureAwait(false);
                if (rows.Count != 1) return ApiResult<PrintOutcome>.Fail(503, "The print gate gave no decision.");     // default deny
                b = rows[0];
            }
            catch (Exception) { return ApiResult<PrintOutcome>.Fail(503, "The print gate is not available."); }          // fail closed

            string action = b.IsReprint ? "Reprint" : "Print";
            switch (b.Decision)
            {
                case "Go": break;
                case "Busy": await Safe(() => _audit.WriteAsync(src.Company, src.User, action, src.DocCode, null, src.SessionId, "Denied", "Another print of this report is in progress")); return ApiResult<PrintOutcome>.Fail(409, "Another print of this report is still in progress. Try again in a moment.");
                case "DeniedReprint": await Safe(() => _audit.WriteAsync(src.Company, src.User, "Reprint", src.DocCode, null, src.SessionId, "Denied", "Already printed; no REPRINT right")); return ApiResult<PrintOutcome>.Fail(403, "This report was already printed and you are not authorized to reprint it.");
                case "DeniedCred": await Safe(() => _audit.WriteAsync(src.Company, src.User, "Reprint", src.DocCode, null, src.SessionId, "Denied", "Reprint password missing or wrong")); return ApiResult<PrintOutcome>.Fail(403, "A valid reprint password is required.");
                default: return ApiResult<PrintOutcome>.Fail(503, "The print gate is not available.");
            }

            long id = b.PrintId.Value; int pages = 0;
            try
            {
                // 4) full-resolution pages from the PDF kept in broker memory; never leave the broker except as a spooler job
                await _queue.RunAsync(() =>
                {
                    bool truncated; var png = _raster.ToPng(src.Pdf, Settings.GetInt("MaxPrintPages", 200), PrintScale(), out truncated);
                    if (truncated) throw new InvalidOperationException("TooManyPages");
                    pages = png.Count; _spooler.Print(target, png, "Report " + src.DocCode); return true;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string why = ex is QueueFullException || ex is QueueTimeoutException ? "Print server busy" : ex.Message == "TooManyPages" ? "Too many pages to print" : ex.GetType().Name;
                await Safe(() => Finish(id, "Failed", why)); await Safe(() => _audit.WriteAsync(src.Company, src.User, action, src.DocCode, null, src.SessionId, "Failed", why));
                if (ex is QueueFullException || ex is QueueTimeoutException) return ApiResult<PrintOutcome>.Fail(503, "The print server is busy. Try again shortly.");
                return ApiResult<PrintOutcome>.Fail(500, ex.Message == "TooManyPages" ? "The report has too many pages to print." : "The report could not be sent to the printer.");
            }

            try { await Finish(id, "Completed", "Sent to spooler: " + target).ConfigureAwait(false); }
            catch (Exception) { await Safe(() => _audit.WriteAsync(src.Company, src.User, action, src.DocCode, null, src.SessionId, "Failed", "Sent to spooler but the record could not be completed")); return ApiResult<PrintOutcome>.Fail(500, "The report was sent to the printer but the record could not be completed. Tell an administrator."); }
            await Safe(() => _audit.WriteAsync(src.Company, src.User, action, src.DocCode, null, src.SessionId, "Success", "Sent to spooler: " + target + ", " + pages + " page(s)"));
            return ApiResult<PrintOutcome>.Success(new PrintOutcome { PrintId = id, Reprint = b.IsReprint, Printer = target, Pages = pages });
        }

        // ------------------------------------------------------------------ helpers

        private sealed class BeginResult { public string Decision; public bool IsReprint; public long? PrintId; }

        private Task Finish(long id, string result, string reason)
        { return _rsm.ExecAsync("UPDATE RSM.PrintHistory SET Result=@r,Reason=@w,CompletedUtc=SYSUTCDATETIME() WHERE PrintId=@i AND Result='Requested'", SqlDb.P("@r", result), SqlDb.P("@w", reason), SqlDb.P("@i", id)); }

        private List<string> SafeInstalled() { try { return _spooler.InstalledPrinters(); } catch (Exception) { return new List<string>(); } }
        private static async Task Safe(Func<Task> a) { try { await a().ConfigureAwait(false); } catch (Exception) { } }
        private static double PrintScale() { double s; return double.TryParse(Settings.Get("PrintScale", "2.5"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s) && s >= 1 && s <= 4 ? s : 2.5; }
    }

    // Hands PNG pages to a Windows printer through the spooler. No job-id or end-state tracking yet: "returned from Print()" = sent to spooler.
    // Notes: runs in the broker's logon session, so the printer must be reachable by the service account; no dialogs are shown (StandardPrintController).
    internal sealed class WindowsSpooler : ISpooler
    {
        public List<string> InstalledPrinters() { return PrinterSettings.InstalledPrinters.Cast<string>().ToList(); }

        public void Print(string printer, List<byte[]> pages, string jobName)
        {
            var ps = new PrinterSettings { PrinterName = printer, Copies = 1 };
            if (!ps.IsValid) throw new InvalidOperationException("PrinterNotValid");
            int i = 0;
            using (var doc = new PrintDocument { PrinterSettings = ps, DocumentName = jobName, PrintController = new StandardPrintController() })
            {
                doc.QueryPageSettings += (s, e) => { e.PageSettings.Landscape = IsLandscape(pages[i]); };
                doc.PrintPage += (s, e) =>
                {
                    using (var ms = new MemoryStream(pages[i])) using (var img = Image.FromStream(ms))
                    {
                        var g = e.Graphics; g.TranslateTransform(-e.PageSettings.HardMarginX, -e.PageSettings.HardMarginY);   // origin = paper corner
                        var box = e.PageBounds; float k = Math.Min((float)box.Width / img.Width, (float)box.Height / img.Height);
                        float w = img.Width * k, h = img.Height * k;
                        g.DrawImage(img, box.Left + (box.Width - w) / 2f, box.Top + (box.Height - h) / 2f, w, h);
                    }
                    i++; e.HasMorePages = i < pages.Count;
                };
                doc.Print();
            }
        }

        private static bool IsLandscape(byte[] png) { using (var ms = new MemoryStream(png)) using (var img = Image.FromStream(ms)) return img.Width > img.Height; }
    }
}
