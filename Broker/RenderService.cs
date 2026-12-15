using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Phase B2: authorize -> read template (server only) -> bounded Crystal execution -> PDF -> PNG pages held in broker memory.
    // The client only ever receives the schema (labels/types) and page images. Errors returned to clients carry no internals.
    // Report password gate: when the document (company + report + parameters) was ALREADY PRINTED and policy asks for the credential, the render is kept LOCKED:
    // no page is served and it cannot be printed until the owner unlocks it with his report password (UnlockAsync).
    internal sealed class RenderService
    {
        private sealed class Entry { public string Company, User, DocCode; public List<byte[]> Pages; public DateTime Expires; public Guid SessionId; public byte[] Fp, Pdf; public volatile bool Locked, PwdOk; }
        private static readonly Regex CodeRx = new Regex("^[A-Za-z0-9_\\-]{1,20}$");

        private readonly SqlDb _rsm; private readonly IAuthorizationEngine _auth; private readonly IAuditWriter _audit;
        private readonly TemplateStore _store; private readonly CrystalRenderer _crystal; private readonly IPageRasterizer _raster; private readonly ExecutionQueue _queue; private readonly ICredentialService _cred;
        private readonly ConcurrentDictionary<string, Entry> _renders = new ConcurrentDictionary<string, Entry>();

        public RenderService(SqlDb rsm, IAuthorizationEngine auth, IAuditWriter audit, TemplateStore store, CrystalRenderer crystal, IPageRasterizer raster, ExecutionQueue queue, ICredentialService cred)
        { _rsm = rsm; _auth = auth; _audit = audit; _store = store; _crystal = crystal; _raster = raster; _queue = queue; _cred = cred; }

        public async Task<ApiResult<List<ParamDef>>> SchemaAsync(VerifiedIdentity who, string docCode)
        {
            var g = await GateAsync(who, docCode).ConfigureAwait(false);
            if (!g.Ok) return ApiResult<List<ParamDef>>.Fail(g.Status, g.Error);
            try { return ApiResult<List<ParamDef>>.Success(await _queue.RunAsync(() => _crystal.ReadSchema(g.Value, who.CompanyDb)).ConfigureAwait(false)); }
            catch (Exception ex) { return Busy<List<ParamDef>>(ex) ?? ApiResult<List<ParamDef>>.Fail(500, "The report could not be read."); }
        }

        public async Task<ApiResult<RenderInfo>> RenderAsync(VerifiedIdentity who, string docCode, IDictionary<string, object> input)
        {
            var g = await GateAsync(who, docCode).ConfigureAwait(false);
            if (!g.Ok) return ApiResult<RenderInfo>.Fail(g.Status, g.Error);

            Sweep();
            Guid sid = (await _rsm.QueryAsync("INSERT INTO RSM.ExecutionSession(CompanyDb,SapUserCode,DocCode,ExpiresUtc) OUTPUT inserted.SessionId VALUES(@c,@u,@d,@e)",
                r => r.GetGuid(0), SqlDb.P("@c", who.CompanyDb), SqlDb.P("@u", who.SapUserCode), SqlDb.P("@d", docCode),
                SqlDb.P("@e", DateTime.UtcNow.AddMinutes(Minutes()))).ConfigureAwait(false)).Single();

            byte[] fp = null;
            try
            {
                byte[] pdf = await _queue.RunAsync(() => _crystal.RenderPdf(g.Value, who.CompanyDb, schema =>
                {
                    List<NormalizedParam> vals; List<string> errs;
                    if (!ParameterValidator.TryValidate(schema, input, out vals, out errs)) throw new ValidationException(errs);
                    fp = ParameterValidator.Fingerprint(vals); return vals;
                })).ConfigureAwait(false);

                bool truncated = false; List<byte[]> pages = null;
                await Task.Run(() => pages = _raster.ToPng(pdf, Settings.GetInt("MaxPreviewPages", 200), ParseScale(), out truncated)).ConfigureAwait(false);
                // B3: the PDF stays in broker memory (never sent) so Print can rasterize at print resolution; it dies with the render (RenderMinutes, max 5 per user).

                // Already printed? Read BEFORE the render is stored: if the state cannot be read the render fails (fail closed, generic catch below).
                bool printed = false, locked = false;
                if (fp != null)
                {
                    var st = await PrintStateQuery.ReadAsync(_rsm, who.CompanyDb, docCode, fp).ConfigureAwait(false);
                    printed = st.Item1; locked = st.Item1 && st.Item2;
                }

                string id = Guid.NewGuid().ToString("N");
                DropOldest(who);
                _renders[id] = new Entry { Company = who.CompanyDb, User = who.SapUserCode, DocCode = docCode, Pages = pages, Expires = DateTime.UtcNow.AddMinutes(Minutes()), SessionId = sid, Fp = fp, Pdf = pdf, Locked = locked };
                await End(sid, "Rendered", null, fp).ConfigureAwait(false);
                await _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "Render", docCode, null, sid, "Success", pages.Count + " page(s)" + (locked ? ", already printed: locked until the report password is entered" : "")).ConfigureAwait(false);
                return ApiResult<RenderInfo>.Success(new RenderInfo { RenderId = id, PageCount = pages.Count, Truncated = truncated, Locked = locked, AlreadyPrinted = printed });
            }
            catch (ValidationException vx)
            {
                await Safe(() => End(sid, "Failed", "Invalid parameters", fp)); await Safe(() => _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "Render", docCode, null, sid, "Denied", "Invalid parameters"));
                return ApiResult<RenderInfo>.Fail(400, "Invalid parameters.", vx.Errors);
            }
            catch (Exception ex)
            {
                await Safe(() => End(sid, "Failed", ex.GetType().Name, fp)); await Safe(() => _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "Render", docCode, null, sid, "Failed", ex.GetType().Name));
                return Busy<RenderInfo>(ex) ?? ApiResult<RenderInfo>.Fail(500, "The report could not be produced.");
            }
        }

        public byte[] GetPage(VerifiedIdentity who, string renderId, int page)
        {
            Entry e;
            if (renderId == null || !_renders.TryGetValue(renderId, out e)) return null;
            if (e.Expires < DateTime.UtcNow || e.Company != who.CompanyDb || !string.Equals(e.User, who.SapUserCode, StringComparison.OrdinalIgnoreCase)) return null;   // another user's render is "not found"
            if (e.Locked) return null;                                                                                                                                  // already printed: no page before the report password
            return page >= 1 && page <= e.Pages.Count ? e.Pages[page - 1] : null;
        }

        // Phase B3: what the print gate needs from a live render. Same owner/expiry rule as GetPage: another user's render is "not found".
        public PrintSource TakeForPrint(VerifiedIdentity who, string renderId)
        {
            Entry e;
            if (renderId == null || !_renders.TryGetValue(renderId, out e)) return null;
            if (e.Expires < DateTime.UtcNow || e.Company != who.CompanyDb || !string.Equals(e.User, who.SapUserCode, StringComparison.OrdinalIgnoreCase)) return null;
            if (e.Pdf == null || e.Locked) return null;       // a locked render can neither show pages nor print
            return new PrintSource { Company = e.Company, User = e.User, DocCode = e.DocCode, SessionId = e.SessionId, ParamFingerprint = e.Fp, Pdf = e.Pdf, PasswordVerified = e.PwdOk };
        }

        // Opens a locked render with the user's REPORT PASSWORD (his own, one for all reports). Wrong/locked/expired password = 403 with the reason.
        // Repeated failures lock the credential (RSM.Configuration MaxFailedCredentialAttempts / CredentialLockMinutes), which also blocks login for that time.
        public async Task<ApiResult<bool>> UnlockAsync(VerifiedIdentity who, string renderId, string password)
        {
            Entry e;
            if (renderId == null || !_renders.TryGetValue(renderId, out e)) return ApiResult<bool>.Fail(404, "Render not found or expired.");
            if (e.Expires < DateTime.UtcNow || e.Company != who.CompanyDb || !string.Equals(e.User, who.SapUserCode, StringComparison.OrdinalIgnoreCase)) return ApiResult<bool>.Fail(404, "Render not found or expired.");
            if (!e.Locked) return ApiResult<bool>.Success(true);
            if (string.IsNullOrEmpty(password)) return ApiResult<bool>.Fail(400, "Enter your report password.");
            AuthDecision d;
            try { d = await _cred.ValidateAsync(who, password).ConfigureAwait(false); }
            catch (Exception) { return ApiResult<bool>.Fail(503, "The password check is not available."); }       // fail closed
            if (!d.Allowed) return ApiResult<bool>.Fail(403, d.Reason ?? "Password not accepted.");
            e.PwdOk = true; e.Locked = false;
            await Safe(() => _audit.WriteAsync(who.CompanyDb, who.SapUserCode, "Render", e.DocCode, null, e.SessionId, "Success", "Already printed: opened with the report password"));
            return ApiResult<bool>.Success(true);
        }

        // ------------------------------------------------------------------ helpers

        private async Task<ApiResult<byte[]>> GateAsync(VerifiedIdentity who, string docCode)
        {
            if (docCode == null || !CodeRx.IsMatch(docCode)) return ApiResult<byte[]>.Fail(400, "Invalid report code.");
            var d = await _auth.CheckAsync(who, docCode, Permission.View).ConfigureAwait(false);       // default deny, audited on denial
            if (!d.Allowed) return ApiResult<byte[]>.Fail(403, "Not authorized.");

            var kinds = await _rsm.QueryAsync("SELECT ReportKind FROM RSM.Reports WHERE CompanyDb=@c AND DocCode=@d AND IsActive=1", r => Convert.ToInt32(r[0]),
                SqlDb.P("@c", who.CompanyDb), SqlDb.P("@d", docCode)).ConfigureAwait(false);
            if (kinds.Count != 1) return ApiResult<byte[]>.Fail(404, "Report not found.");
            var kind = (ReportKind)kinds[0];
            if (kind == ReportKind.DocumentLayout) return ApiResult<byte[]>.Fail(501, "Document layouts are not supported yet (needs the Phase 0 type mapping).");
            if (kind == ReportKind.Unknown && Settings.Get("RenderUnknownKind", "false") != "true")
                return ApiResult<byte[]>.Fail(409, "This report is not classified yet. An administrator must map its type (Phase 0 data).");

            var tpl = await _store.ReadAsync(who.CompanyDb, docCode).ConfigureAwait(false);
            if (tpl == null) return ApiResult<byte[]>.Fail(404, "Report not found.");
            if (Settings.Get("TemplateMagicCheck", "true") == "true" && !TemplateStore.LooksLikeRpt(tpl)) return ApiResult<byte[]>.Fail(500, "The report layout is not in the expected format.");
            return ApiResult<byte[]>.Success(tpl);
        }

        private static ApiResult<T> Busy<T>(Exception ex)
        {
            if (ex is QueueFullException || ex is QueueTimeoutException) return ApiResult<T>.Fail(503, "The report server is busy. Try again shortly.");
            return null;
        }

        private Task End(Guid sid, string result, string reason, byte[] fp)
        { return _rsm.ExecAsync("UPDATE RSM.ExecutionSession SET EndedUtc=SYSUTCDATETIME(),Result=@r,Reason=@w,ParamFingerprint=@f WHERE SessionId=@s", SqlDb.P("@r", result), SqlDb.P("@w", reason), SqlDb.P("@f", fp), SqlDb.P("@s", sid)); }

        private static async Task Safe(Func<Task> a) { try { await a().ConfigureAwait(false); } catch (Exception) { } }
        private static int Minutes() { return Math.Max(1, Settings.GetInt("RenderMinutes", 10)); }
        private static double ParseScale() { double s; return double.TryParse(Settings.Get("PreviewScale", "1.5"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s) && s >= 0.5 && s <= 3 ? s : 1.5; }

        private void Sweep() { foreach (var kv in _renders.Where(x => x.Value.Expires < DateTime.UtcNow).ToList()) { Entry gone; _renders.TryRemove(kv.Key, out gone); } }

        // at most 5 live renders per user: the oldest goes first, so memory stays bounded
        private void DropOldest(VerifiedIdentity who)
        {
            var mine = _renders.Where(x => x.Value.Company == who.CompanyDb && string.Equals(x.Value.User, who.SapUserCode, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Value.Expires).ToList();
            for (int i = 0; i <= mine.Count - 5; i++) { Entry gone; _renders.TryRemove(mine[i].Key, out gone); }
        }
    }
}
