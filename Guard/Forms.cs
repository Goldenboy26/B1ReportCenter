using System;
using SAPbouiCOM.Framework;

namespace Guard
{
    internal static class Forms
    {
        public static void Authorizers(Store s)
        {
            var f = New("Print Guard - Authorizers", 190);
            Field(f, "code", "B1 user code", 10, false);
            Field(f, "pw", "Authorizer password", 34, true);
            Field(f, "rep", "Repeat password", 58, true);
            Button(f, "set", "Set / reset", 10, 100);
            Button(f, "off", "Disable", 125, 100);
            Button(f, "adm", "Make admin", 240, 100);
            Wire(f, id =>
            {
                string code = Val(f, "code");
                if (id == "set")
                {
                    if (Val(f, "pw") != Val(f, "rep")) throw new InvalidOperationException("The passwords differ.");
                    s.SetPassword(code, Val(f, "pw"));
                }
                else if (id == "off") s.Disable(code);
                else if (id == "adm") s.AddAdmin(code);
                else return;
                f.DataSources.UserDataSources.Item("pw").ValueEx = "";
                f.DataSources.UserDataSources.Item("rep").ValueEx = "";
                Program.Say("Saved for " + code + ".");
            }, null);
        }

        // done(true) only after a valid authorizer password; closing the dialog gives done(false).
        public static void Approval(Store s, string action, string doc, Action<bool> done)
        {
            var f = New(action + " approval - " + doc, 130);
            Field(f, "code", "Authorizer", 10, false);
            Field(f, "pw", "Password", 34, true);
            Button(f, "ok", "Approve", 10, 80);
            bool approved = false;
            Wire(f, id =>
            {
                if (id != "ok") return;
                string result;
                try { result = s.Approve(Val(f, "code"), Val(f, "pw"), action, doc); }
                finally { f.DataSources.UserDataSources.Item("pw").ValueEx = ""; }
                if (result != "OK") { Program.Say(result); return; }
                approved = true;
                f.Close();
            }, () => done(approved));
        }

        private static SAPbouiCOM.Form New(string title, int height)
        {
            var app = Application.SBO_Application;
            var p = (SAPbouiCOM.FormCreationParams)app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_FormCreationParams);
            p.FormType = "RG_FORM"; p.UniqueID = "RG_" + Environment.TickCount; p.BorderStyle = SAPbouiCOM.BoFormBorderStyle.fbs_Fixed;
            var f = app.Forms.AddEx(p);
            f.Title = title; f.ClientWidth = 360; f.ClientHeight = height; f.Visible = true;
            return f;
        }

        private static void Field(SAPbouiCOM.Form f, string id, string label, int top, bool secret)
        {
            var l = f.Items.Add("l" + id, SAPbouiCOM.BoFormItemTypes.it_STATIC);
            l.Left = 10; l.Top = top; l.Width = 130;
            ((SAPbouiCOM.StaticText)l.Specific).Caption = label;
            f.DataSources.UserDataSources.Add(id, SAPbouiCOM.BoDataType.dt_SHORT_TEXT, 100);
            var i = f.Items.Add(id, SAPbouiCOM.BoFormItemTypes.it_EDIT);
            i.Left = 145; i.Top = top; i.Width = 200;
            var e = (SAPbouiCOM.EditText)i.Specific;
            e.DataBind.SetBound(true, "", id);
            e.IsPassword = secret;
        }

        private static void Button(SAPbouiCOM.Form f, string id, string text, int left, int top)
        {
            var i = f.Items.Add(id, SAPbouiCOM.BoFormItemTypes.it_BUTTON);
            i.Left = left; i.Top = top; i.Width = 105; i.Height = 20;
            ((SAPbouiCOM.Button)i.Specific).Caption = text;
        }

        private static string Val(SAPbouiCOM.Form f, string id) { return (f.DataSources.UserDataSources.Item(id).ValueEx ?? "").Trim(); }

        private static void Wire(SAPbouiCOM.Form f, Action<string> pressed, Action closed)
        {
            string uid = f.UniqueID;
            var app = Application.SBO_Application;
            SAPbouiCOM._IApplicationEvents_ItemEventEventHandler h = null;
            h = (string formUid, ref SAPbouiCOM.ItemEvent p, out bool bubble) =>
            {
                bubble = true;
                if (formUid != uid || p.BeforeAction) return;
                try
                {
                    if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_CLOSE) { app.ItemEvent -= h; if (closed != null) closed(); }
                    else if (p.EventType == SAPbouiCOM.BoEventTypes.et_ITEM_PRESSED) pressed(p.ItemUID);
                }
                catch (Exception ex) { Program.Say(ex.Message); }
            };
            app.ItemEvent += h;
        }
    }
}
