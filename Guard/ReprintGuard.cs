using System;
using SAPbouiCOM.Framework;

namespace Guard
{
    // Blocks preview/print of an already printed A/R Invoice or Delivery until approved. Not compiled.
    internal sealed class ReprintGuard
    {
        private const string PREVIEW = "519", PRINT = "520", PREVIEW_LAYOUTS = "521", SELECT_PRINT = "522", VIEWER = "10004100";
        internal sealed class Doc { public string Key, Num; }

        private readonly Store _s;
        private Doc _printing, _previewed;              // waiting for the print result / last document previewed
        private string _passUid, _passKey; private DateTime _passUntil;

        public ReprintGuard(Store s) { _s = s; }

        public void ForgetPrint() { _printing = null; }
        public string PreviewedKey { get { return _previewed == null ? null : _previewed.Key; } }
        public static bool IsCovered(string formType) { return formType == "133" || formType == "140"; }

        public void OnMenu(string uid, out bool bubble)
        {
            bubble = true;
            if (uid != PREVIEW && uid != PRINT && uid != PREVIEW_LAYOUTS && uid != SELECT_PRINT) return;
            bool monitored = false;
            try
            {
                var app = Application.SBO_Application;
                var form = app.Forms.ActiveForm;
                bool viewer = form.TypeEx == VIEWER;
                Doc doc = viewer ? _previewed : Read(form);
                if (doc == null) return;
                monitored = true;

                if (uid == _passUid && doc.Key == _passKey && DateTime.UtcNow < _passUntil) { _passUid = null; Allow(uid, viewer, doc); return; }
                if (_s.PrintCount(doc.Key) == 0) { Allow(uid, viewer, doc); return; }

                bubble = false;
                string formUid = form.UniqueID;
                Forms.Approval(_s, "REPRINT", doc.Key, ok =>
                {
                    if (!ok) return;
                    app.Forms.Item(formUid).Select();
                    _passUid = uid; _passKey = doc.Key; _passUntil = DateTime.UtcNow.AddSeconds(10);
                    app.ActivateMenuItem(uid);
                });
            }
            catch (Exception ex)
            {
                // fail closed for a document we monitor, or when we could not even tell
                bubble = false;
                Program.Say("Print Guard blocked this " + (monitored ? "reprint check: " : "action: ") + ex.Message);
            }
        }

        public void OnPrint(ref SAPbouiCOM.PrintEventInfo e, out bool bubble)
        {
            bubble = true;
            if (e.BeforeAction || !e.ActionSuccess || _printing == null) return;
            var doc = _printing; _printing = null;
            try { _s.CountPrint(doc.Key, doc.Num); }
            catch (Exception ex) { Program.Say("The print was NOT recorded: " + ex.Message); }
        }

        private void Allow(string uid, bool viewer, Doc doc)
        {
            _printing = null;
            if (viewer) { if (uid == PRINT) _s.CountPrint(doc.Key, doc.Num); }      // the viewer gives no success event
            else if (uid == PRINT || uid == SELECT_PRINT) _printing = doc;
            else _previewed = doc;
        }

        public static Doc Read(SAPbouiCOM.Form f)
        {
            string type = f.TypeEx == "133" ? "13" : f.TypeEx == "140" ? "15" : null;
            if (type == null) return null;
            var ds = f.DataSources.DBDataSources.Item(0);
            string entry = (ds.GetValue("DocEntry", 0) ?? "").Trim();
            return entry.Length == 0 ? null : new Doc { Key = type + "|" + entry, Num = (ds.GetValue("DocNum", 0) ?? "").Trim() };
        }
    }
}