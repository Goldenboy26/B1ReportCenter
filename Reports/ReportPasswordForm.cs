using System;
using System.Globalization;
using SAPbouiCOM.Framework;

namespace Reports
{
    // "Report Password" form: every user chooses ONE report password for himself (valid for all reports). Example: jomar -> password123, jesse -> pass231.
    // Where it is used: it signs the user in to the Report Center, and it is asked again when a document that was ALREADY PRINTED is opened (reprint).
    // The B1 password is asked only here, once, to prove that the person at the keyboard is really this user; it is sent to the broker and not kept.
    // The user code comes from the B1 connection, never typed. The broker enforces the password rules and stores only a salted PBKDF2 hash.
    // UI API items (IsPassword, form types) are marked VERIFY: not compiled against the installed SDK.
    internal sealed class ReportPasswordForm
    {
        private const string FORM_TYPE = "RPT_PWD";
        private static ReportPasswordForm _open;

        private readonly UserContext _user; private readonly BrokerClient _broker = new BrokerClient();
        private SAPbouiCOM.Form _f; private string _uid;

        private ReportPasswordForm(UserContext user) { _user = user; }

        public static void Open(UserContext user)
        {
            if (_open != null) { try { _open._f.Select(); return; } catch { _open = null; } }      // closed behind our back
            _open = new ReportPasswordForm(user); _open.Build();
        }

        private SAPbouiCOM.Item Add(string uid, SAPbouiCOM.BoFormItemTypes t, int l, int top, int w, int h = 14)
        { var it = _f.Items.Add(uid, t); it.Left = l; it.Top = top; it.Width = w; it.Height = h; return it; }
        private void Label(string uid, string text, int l, int top, int w) { Add(uid, SAPbouiCOM.BoFormItemTypes.it_STATIC, l, top, w); Cap(uid, text); }
        private void Cap(string uid, string text) { ((SAPbouiCOM.StaticText)_f.Items.Item(uid).Specific).Caption = text; }
        private void Button(string uid, string text, int l, int top, int w) { Add(uid, SAPbouiCOM.BoFormItemTypes.it_BUTTON, l, top, w, 19); ((SAPbouiCOM.Button)_f.Items.Item(uid).Specific).Caption = text; }
        private void Secret(string uid, string uds, int l, int top, int w)
        {
            _f.DataSources.UserDataSources.Add(uds, SAPbouiCOM.BoDataType.dt_SHORT_TEXT, 128);
            var e = (SAPbouiCOM.EditText)Add(uid, SAPbouiCOM.BoFormItemTypes.it_EDIT, l, top, w).Specific; e.DataBind.SetBound(true, "", uds);
            e.IsPassword = true;                                                      // VERIFY: EditText.IsPassword
        }
        private string Val(string uds) { return (_f.DataSources.UserDataSources.Item(uds).ValueEx ?? "").Trim(); }
        private void Clear(params string[] uds) { foreach (var u in uds) _f.DataSources.UserDataSources.Item(u).ValueEx = ""; }

        private void Build()
        {
            var app = Application.SBO_Application;
            var cp = (SAPbouiCOM.FormCreationParams)app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_FormCreationParams);
            cp.BorderStyle = SAPbouiCOM.BoFormBorderStyle.fbs_Fixed; cp.FormType = FORM_TYPE;
            cp.UniqueID = FORM_TYPE + "_" + Environment.TickCount.ToString(CultureInfo.InvariantCulture);
            _f = app.Forms.AddEx(cp); _uid = _f.UniqueID;
            _f.Title = "Report Center - My Report Password"; _f.Left = 60; _f.Top = 60; _f.ClientWidth = 520; _f.ClientHeight = 215;

            Label("lbHead", "User " + _user.UserCode + ": one report password for all reports.", 10, 10, 500);
            Label("lbInfo", "You enter it to sign in to the Report Center and to open a document that was already printed.", 10, 28, 500);
            Label("lbB1", "B1 password", 10, 58, 150);          Secret("eB1", "uB1", 170, 56, 200);
            Label("lbNew", "New report password", 10, 84, 150); Secret("eNew", "uNew", 170, 82, 200);
            Label("lbRep", "Repeat new password", 10, 110, 150); Secret("eRep", "uRep", 170, 108, 200);
            Label("lbHint", "Your B1 password is asked only to confirm it is you. It is not stored.", 10, 136, 500);
            Label("lbState", "", 10, 156, 500);
            Button("bSave", "Save", 10, 180, 100); Button("bClose", "Close", 120, 180, 100);

            _f.Visible = true;
            Cap("lbState", "Fill in the three fields and press Save.");
            app.ItemEvent += OnItem;
        }

        private void Save()
        {
            string b1 = Val("uB1"), pw = Val("uNew"), rep = Val("uRep");
            if (b1.Length == 0) { Cap("lbState", "Enter your B1 password."); return; }
            if (pw.Length == 0) { Cap("lbState", "Enter the new report password."); return; }
            if (pw != rep) { Cap("lbState", "The two new passwords are not the same."); Clear("uNew", "uRep"); return; }
            try { _broker.SetReportPassword(Application.SBO_Application.Company.DatabaseName, _user.UserCode, b1, pw); }
            finally { Clear("uB1", "uNew", "uRep"); }                                   // nothing typed stays on the form
            Cap("lbState", "Report password saved. Use it to sign in to the Report Center.");
            Bar("Report password saved.", SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        private void OnItem(string formUid, ref SAPbouiCOM.ItemEvent p, out bool bubble)
        {
            bubble = true;
            if (_f == null || formUid != _uid) return;
            try
            {
                if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_CLOSE) { if (!p.BeforeAction) Detach(); return; }
                if (p.BeforeAction || p.EventType != SAPbouiCOM.BoEventTypes.et_ITEM_PRESSED) return;
                if (p.ItemUID == "bSave") Save();
                else if (p.ItemUID == "bClose") _f.Close();
            }
            catch (BrokerException bx)
            {
                Diag.Log("BROKER " + bx.Status + " " + bx.Message);
                if (_f != null) Cap("lbState", bx.Message);
                Bar(bx.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error);
            }
            catch (Exception ex) { Diag.Log("ERROR " + ex); Bar(ex.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error); }
        }

        private void Detach() { Application.SBO_Application.ItemEvent -= OnItem; _f = null; _open = null; }

        private static void Bar(string text, SAPbouiCOM.BoStatusBarMessageType t) { Application.SBO_Application.StatusBar.SetText(text, SAPbouiCOM.BoMessageTime.bmt_Short, t); }
    }
}
