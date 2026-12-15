using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SAPbouiCOM.Framework;

namespace Reports
{
    // Custom form for ONE report's print layout (phase B2). One form per report code.
    // Flow: sign in to the broker with the user's REPORT PASSWORD (chosen by him in the "Report Password" form; token kept in memory) -> schema -> typed parameter inputs
    //       -> Run -> page images from the broker (PNG, shown one page at a time).
    //       If the document was ALREADY PRINTED the broker returns the render locked: the user is asked for the report password (Continue) before any page is shown.
    // The add-on never holds a .rpt, a PDF, a database login or the Crystal runtime.
    // Phase B3: Print asks the broker, which decides first print vs reprint and sends the job to a server printer. Export stays disabled until B4.
    // UI API items (PictureBox, IsPassword, Item.Visible) are marked VERIFY: not compiled against the installed SDK.
    internal sealed class ReportViewerForm
    {
        private const string FORM_TYPE = "RPT_VIEW";
        private const int MaxParams = 12, W = 900;
        private static readonly Dictionary<string, ReportViewerForm> Open_ = new Dictionary<string, ReportViewerForm>(StringComparer.OrdinalIgnoreCase);

        private readonly ReportInfo _report; private readonly ReportExecutionService _exec; private readonly UserContext _user; private readonly BrokerClient _broker = new BrokerClient();
        private SAPbouiCOM.Form _f; private string _uid;
        private List<SchemaParam> _schema = new List<SchemaParam>();
        private string _renderId, _tmp; private int _pages, _page;
        private bool _needPrintPwd, _printersLoaded, _gateOn;

        private ReportViewerForm(ReportInfo r, ReportExecutionService exec, UserContext user) { _report = r; _exec = exec; _user = user; }

        // Re-checks that the user may open the report before building anything. Returns false + message when denied.
        public static bool Open(ReportInfo report, ReportExecutionService exec, UserContext user, out string message)
        {
            message = null;
            if (!exec.CanOpen(report, out message)) return false;
            ReportViewerForm existing;
            if (Open_.TryGetValue(report.Code, out existing)) { try { existing._f.Select(); return true; } catch { Open_.Remove(report.Code); } }
            var v = new ReportViewerForm(report, exec, user);
            v.Build(); Open_[report.Code] = v;
            return true;
        }

        // ------------------------------------------------------------------ items

        private SAPbouiCOM.Item Add(string uid, SAPbouiCOM.BoFormItemTypes t, int l, int top, int w, int h = 14)
        { var it = _f.Items.Add(uid, t); it.Left = l; it.Top = top; it.Width = w; it.Height = h; return it; }
        private void Label(string uid, string text, int l, int top, int w) { Add(uid, SAPbouiCOM.BoFormItemTypes.it_STATIC, l, top, w); Cap(uid, text); }
        private void Cap(string uid, string text) { ((SAPbouiCOM.StaticText)_f.Items.Item(uid).Specific).Caption = text; }
        private void Button(string uid, string text, int l, int top, int w) { Add(uid, SAPbouiCOM.BoFormItemTypes.it_BUTTON, l, top, w, 19); ((SAPbouiCOM.Button)_f.Items.Item(uid).Specific).Caption = text; }
        private SAPbouiCOM.EditText Edit(string uid, string uds, int l, int top, int w)
        {
            _f.DataSources.UserDataSources.Add(uds, SAPbouiCOM.BoDataType.dt_SHORT_TEXT, 254);
            var e = (SAPbouiCOM.EditText)Add(uid, SAPbouiCOM.BoFormItemTypes.it_EDIT, l, top, w).Specific; e.DataBind.SetBound(true, "", uds); return e;
        }
        private void Combo(string uid, string uds, int l, int top, int w)
        {
            _f.DataSources.UserDataSources.Add(uds, SAPbouiCOM.BoDataType.dt_SHORT_TEXT, 100);
            var c = (SAPbouiCOM.ComboBox)Add(uid, SAPbouiCOM.BoFormItemTypes.it_COMBO_BOX, l, top, w).Specific; c.DataBind.SetBound(true, "", uds);       // VERIFY: ComboBox bound to a user data source
        }
        private string Val(string uds) { return (_f.DataSources.UserDataSources.Item(uds).ValueEx ?? "").Trim(); }
        private void Set(string uds, string v) { _f.DataSources.UserDataSources.Item(uds).ValueEx = v ?? ""; }
        private void Show(string uid, bool on) { _f.Items.Item(uid).Visible = on; }

        private void Build()
        {
            var app = Application.SBO_Application;
            var cp = (SAPbouiCOM.FormCreationParams)app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_FormCreationParams);
            cp.BorderStyle = SAPbouiCOM.BoFormBorderStyle.fbs_Fixed; cp.FormType = FORM_TYPE;
            cp.UniqueID = FORM_TYPE + "_" + Environment.TickCount.ToString(CultureInfo.InvariantCulture);
            _f = app.Forms.AddEx(cp); _uid = _f.UniqueID;
            _f.Title = _report.Code + " - " + _report.Name; _f.Left = 30; _f.Top = 30; _f.ClientWidth = W + 20; _f.ClientHeight = 140;
            _tmp = Path.Combine(Path.GetTempPath(), "RptPreview_" + Guid.NewGuid().ToString("N"));

            Label("lbHead", _report.Code + "  -  " + _report.Name + "   (user " + _user.UserCode + ")", 10, 8, W);
            Label("lbPwd", "Report password", 10, 34, 95);
            var pw = Edit("ePwd", "uPwd", 110, 32, 200); pw.IsPassword = true;                  // VERIFY: EditText.IsPassword
            Button("bLogin", "Sign in", 320, 31, 90); Button("bSetPwd", "Set / forgot password", 420, 31, 150);
            Label("lbState", "", 10, 58, W);
            Button("bRun", "Run report", 10, 100, 110);
            Label("lbGate", "Already printed. Report password:", 130, 103, 235); var gp = Edit("ePwdGate", "uGate", 370, 100, 150); gp.IsPassword = true; Button("bGate", "Continue", 530, 100, 90);   // shown only when the broker says the document was printed before
            Add("pPage", SAPbouiCOM.BoFormItemTypes.it_PICTURE, 10, 130, W, 560);              // page image
            Button("bPrev", "<", 10, 700, 30); Label("lbPg", "", 48, 703, 120); Button("bNext", ">", 170, 700, 30);
            Button("bPrint", "Print", 220, 700, 90); Button("bExport", "Export", 320, 700, 90);
            Button("bNative", "Open in B1 (interim)", 420, 700, 150); Button("bClose", "Close", 580, 700, 90);
            Label("lbPrn", "Printer", 10, 730, 50); Combo("cPrn", "uPrn", 65, 728, 250);                                     // B3: printer choice (list comes from the broker)
            Label("lbPrnPwd", "Reprint password", 330, 730, 110); var pp = Edit("ePrnPwd", "uPrnPwd", 445, 728, 160); pp.IsPassword = true;   // VERIFY: IsPassword; shown only for a reprint

            _f.Visible = true;
            foreach (var id in new[] { "bPrint", "bExport" }) _f.Items.Item(id).Enabled = false;      // Print is enabled once the broker lists a printer (B3); Export is B4
            foreach (var id in new[] { "bRun", "pPage", "bPrev", "lbPg", "bNext", "bPrint", "bExport", "lbPrn", "cPrn", "lbPrnPwd", "ePrnPwd", "lbGate", "ePwdGate", "bGate" }) Show(id, false);      // bNative stays: the interim route is always available
            Place(100, false);
            app.ItemEvent += OnItem;

            if (_broker.LoggedIn && string.Equals(BrokerSession.User, _user.UserCode, StringComparison.OrdinalIgnoreCase)) AfterLogin();
            else { Cap("lbState", "Sign in with your report password to preview this report. No report password yet? Press 'Set / forgot password'."); }
        }

        // keeps the bottom button row and the form height in step with what is shown
        private void Place(int yRun, bool pageArea)
        {
            _f.Items.Item("bRun").Top = yRun;
            int yPage = yRun + 30, yBtn = yPage + 566;
            if (pageArea) { _f.Items.Item("bNative").Left = 420; _f.Items.Item("bClose").Left = 580; _f.Items.Item("pPage").Top = yPage; foreach (var id in new[] { "bPrev", "bNext", "bPrint", "bExport", "bNative", "bClose" }) _f.Items.Item(id).Top = yBtn; _f.Items.Item("lbPg").Top = yBtn + 3;
                foreach (var id in new[] { "cPrn", "ePrnPwd" }) _f.Items.Item(id).Top = yBtn + 30; foreach (var id in new[] { "lbPrn", "lbPrnPwd" }) _f.Items.Item(id).Top = yBtn + 33;
                foreach (var id in new[] { "lbGate", "ePwdGate", "bGate" }) _f.Items.Item(id).Top = yRun + (id == "lbGate" ? 3 : 0);
                _f.ClientHeight = yBtn + 62; }
            else { _f.Items.Item("bNative").Top = yRun; _f.Items.Item("bNative").Left = 130; _f.Items.Item("bClose").Top = yRun; _f.Items.Item("bClose").Left = 290; _f.ClientHeight = yRun + 36; }
        }

        // ------------------------------------------------------------------ steps

        private void Login()
        {
            string pwd = Val("uPwd");
            if (pwd.Length == 0) { Cap("lbState", "Enter your report password."); return; }
            try { _broker.Login(Application.SBO_Application.Company.DatabaseName, _user.UserCode, pwd); }
            finally { Set("uPwd", ""); }          // the password is not kept
            AfterLogin();
        }

        private void AfterLogin()
        {
            Show("lbPwd", false); Show("ePwd", false); Show("bLogin", false); Show("bSetPwd", false);
            Cap("lbState", "Reading the report parameters...");
            _schema = _broker.Schema(_report.Code);
            if (_schema.Count > MaxParams) { Cap("lbState", "This report has " + _schema.Count + " parameters; this form supports up to " + MaxParams + "."); Show("bNative", true); Place(80, false); return; }
            BuildParams();
        }

        private static string Hint(SchemaParam p)
        {
            string t = p.Type == "Date" ? "yyyy-MM-dd" : p.Type == "DateTime" ? "yyyy-MM-dd HH:mm:ss" : p.Type == "Time" ? "HH:mm" : p.Type == "Number" ? "number" : p.Type == "Boolean" ? "true / false" : "text";
            return t + (p.Multi && p.Mode != "Range" ? "; separate values with ;" : "");
        }

        // One row per parameter, generated from the schema. Values are only collected here; the broker validates them again.
        private void BuildParams()
        {
            int y = 80;
            for (int i = 0; i < _schema.Count; i++)
            {
                var p = _schema[i];
                Label("lbP" + i, (p.Required ? "* " : "") + p.Label + (p.SubReport.Length > 0 ? " (" + p.SubReport + ")" : "") + "  [" + Hint(p) + "]", 10, y, 260);
                bool discrete = p.Mode != "Range", range = p.Mode != "Discrete";
                if (discrete) { Edit("eA" + i, "uA" + i, 275, y - 2, range ? 180 : 250); Set("uA" + i, p.Default); }
                if (range) { int x = discrete ? 465 : 275, w = discrete ? 100 : 120; Edit("eB" + i, "uB" + i, x, y - 2, w); Edit("eC" + i, "uC" + i, x + w + 10, y - 2, w); }
                y += 24;
            }
            Place(y + 4, true);
            foreach (var id in new[] { "bRun", "pPage", "bNative", "bPrint", "bExport" }) Show(id, true);
            Cap("lbState", _schema.Count == 0 ? "No parameters. Press Run report." : "Fill in the parameters (* = required) and press Run report.");
        }

        private Dictionary<string, object> Collect()
        {
            var all = new Dictionary<string, object>();
            for (int i = 0; i < _schema.Count; i++)
            {
                var p = _schema[i]; var d = new Dictionary<string, object>();
                if (p.Mode != "Range")
                {
                    string a = Val("uA" + i);
                    if (a.Length > 0) d["values"] = (p.Multi ? a.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray() : new[] { a });
                }
                if (p.Mode != "Discrete")
                {
                    string b = Val("uB" + i), c = Val("uC" + i);
                    if ((b.Length == 0) != (c.Length == 0)) throw new BrokerException(0, p.Label + ": fill both From and To.");
                    if (b.Length > 0) d["ranges"] = new object[] { new Dictionary<string, object> { { "from", b }, { "to", c } } };
                }
                if (d.Count > 0) all[p.Key] = d;
            }
            return all;
        }

        private void Run()
        {
            var args = Collect();
            HideGate();
            Cap("lbState", "Producing the report on the server..."); Bar("Producing " + _report.Code + "...", SAPbouiCOM.BoStatusBarMessageType.smt_Warning);
            var r = _broker.Render(_report.Code, args);
            _renderId = r.RenderId; _pages = r.PageCount;
            if (r.Locked) { ShowGate(); return; }          // already printed: no page is shown until the report password is entered
            ShowPage(1);
            Cap("lbState", _pages + " page(s)" + (r.Truncated ? " (preview limited)" : "") + ". Preview only: it is an image, not the report file." + LoadPrintInfo());
        }

        // The broker found this document (same report + parameters) already printed. Hide the preview and ask for the user's report password.
        private void ShowGate()
        {
            _gateOn = true;
            foreach (var id in new[] { "pPage", "bPrev", "lbPg", "bNext" }) Show(id, false);
            _f.Items.Item("bPrint").Enabled = false;
            Set("uGate", ""); foreach (var id in new[] { "lbGate", "ePwdGate", "bGate" }) Show(id, true);
            Cap("lbState", "This document was already printed once. Enter your report password and press Continue to open it.");
            Bar("Already printed: report password required.", SAPbouiCOM.BoStatusBarMessageType.smt_Warning);
        }

        private void HideGate()
        {
            if (!_gateOn) return;
            _gateOn = false; Set("uGate", "");
            foreach (var id in new[] { "lbGate", "ePwdGate", "bGate" }) Show(id, false);
        }

        // Continue: the broker checks the password against the user's own report password; a wrong one keeps the gate closed. Repeated wrong tries lock the password for a while (broker rule).
        private void Unlock()
        {
            if (_renderId == null) return;
            string pwd = Val("uGate");
            if (pwd.Length == 0) { Cap("lbState", "Enter your report password."); return; }
            try { _broker.Unlock(_renderId, pwd); }
            finally { Set("uGate", ""); }                    // the password is not kept
            HideGate();
            ShowPage(1);
            Cap("lbState", _pages + " page(s). Opened with your report password. Preview only: it is an image, not the report file." + LoadPrintInfo());
        }

        // Asks the broker which printers may be used and whether this report instance was already printed (then a reprint password is needed).
        // Returns a short note for the status line. A failure here never hides the preview.
        private string LoadPrintInfo()
        {
            PrintInfoResult pi;
            try { pi = _broker.PrintInfo(_renderId); }
            catch (BrokerException bx) { Diag.Log("print-info " + bx.Status + " " + bx.Message); _f.Items.Item("bPrint").Enabled = false; return " Printing is not available: " + bx.Message; }
            _needPrintPwd = pi.NeedsPassword;
            if (pi.Printers.Count == 0) { _f.Items.Item("bPrint").Enabled = false; Show("lbPrn", false); Show("cPrn", false); Show("lbPrnPwd", false); Show("ePrnPwd", false); return " Printing is not enabled on the server."; }
            if (!_printersLoaded)
            {
                var cb = (SAPbouiCOM.ComboBox)_f.Items.Item("cPrn").Specific;
                foreach (var name in pi.Printers) cb.ValidValues.Add(name, name);
                Set("uPrn", pi.DefaultPrinter.Length > 0 ? pi.DefaultPrinter : pi.Printers[0]);
                _printersLoaded = true;
            }
            Show("lbPrn", true); Show("cPrn", true);
            Show("lbPrnPwd", _needPrintPwd); Show("ePrnPwd", _needPrintPwd);
            _f.Items.Item("bPrint").Enabled = true;
            return _needPrintPwd ? " Already printed once: a reprint needs your reprint password." : "";
        }

        private void PrintNow()
        {
            if (_renderId == null) return;
            string printer = Val("uPrn"), pwd = Val("uPrnPwd");
            if (printer.Length == 0) { Cap("lbState", "Choose a printer."); return; }
            if (_needPrintPwd && pwd.Length == 0) { Cap("lbState", "This report was already printed. Enter the reprint password."); return; }
            string q = (_needPrintPwd ? "REPRINT " : "Print ") + _report.Code + " (" + _pages + " page(s)) on " + printer + "?";
            if (Application.SBO_Application.MessageBox(q, 1, "Print", "Cancel") != 1) return;
            PrintResult r;
            try { r = _broker.Print(_renderId, printer, pwd); }
            catch (BrokerException) { try { LoadPrintInfo(); } catch (Exception) { } throw; }      // e.g. the instance was printed meanwhile: show the password field
            finally { Set("uPrnPwd", ""); }                                                        // the password is not kept
            string note = LoadPrintInfo();
            string text = (r.Reprint ? "Reprint" : "Print") + " sent to the spooler of " + r.Printer + " (" + r.Pages + " page(s)). This does not confirm that paper came out.";
            Cap("lbState", text + note); Bar(text, SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        private void ShowPage(int n)
        {
            if (_renderId == null || n < 1 || n > _pages) return;
            Directory.CreateDirectory(_tmp);
            string file = Path.Combine(_tmp, "p" + n + ".png");
            File.WriteAllBytes(file, _broker.Page(_renderId, n));
            ((SAPbouiCOM.PictureBox)_f.Items.Item("pPage").Specific).Picture = file;              // VERIFY: PictureBox, PNG support
            _page = n; Cap("lbPg", "Page " + n + " / " + _pages);
            Show("pPage", true); Show("lbPg", true); Show("bPrev", true); Show("bNext", true);
            _f.Items.Item("bPrev").Enabled = n > 1; _f.Items.Item("bNext").Enabled = n < _pages;
        }

        // ------------------------------------------------------------------ events

        private void OnItem(string formUid, ref SAPbouiCOM.ItemEvent p, out bool bubble)
        {
            bubble = true;
            if (_f == null || formUid != _uid) return;
            try
            {
                if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_CLOSE) { if (!p.BeforeAction) Detach(); return; }
                if (p.BeforeAction || p.EventType != SAPbouiCOM.BoEventTypes.et_ITEM_PRESSED) return;
                switch (p.ItemUID)
                {
                    case "bLogin": Login(); break;
                    case "bSetPwd": ReportPasswordForm.Open(_user); break;
                    case "bGate": Unlock(); break;
                    case "bRun": Run(); break;
                    case "bPrint": PrintNow(); break;
                    case "bPrev": ShowPage(_page - 1); break;
                    case "bNext": ShowPage(_page + 1); break;
                    case "bClose": _f.Close(); break;
                    case "bNative":
                        string msg; bool ok = _exec.Launch(_report, out msg); Bar(msg, ok ? SAPbouiCOM.BoStatusBarMessageType.smt_Success : SAPbouiCOM.BoStatusBarMessageType.smt_Error); break;
                }
            }
            catch (BrokerException bx)
            {
                Diag.Log("BROKER " + bx.Status + " " + bx.Message);
                if (bx.Status == 401 && _f != null) { Show("lbPwd", true); Show("ePwd", true); Show("bLogin", true); Show("bSetPwd", true); Cap("lbState", "Sign in again: " + bx.Message + " First time or forgot it? Press 'Set / forgot password'."); }
                else if (_f != null) Cap("lbState", bx.Message);
                Bar(bx.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error);
            }
            catch (Exception ex) { Diag.Log("ERROR " + ex); Bar(ex.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error); }
        }

        private void Detach()
        {
            Application.SBO_Application.ItemEvent -= OnItem; Open_.Remove(_report.Code); _f = null;
            try { if (_tmp != null && Directory.Exists(_tmp)) Directory.Delete(_tmp, true); } catch (Exception) { }      // preview images do not stay on the workstation
        }

        private static void Bar(string text, SAPbouiCOM.BoStatusBarMessageType t) { Application.SBO_Application.StatusBar.SetText(text, SAPbouiCOM.BoMessageTime.bmt_Short, t); }
    }
}
