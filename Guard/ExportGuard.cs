using System;
using SAPbouiCOM.Framework;

namespace Guard
{
    // Blocks export/send of an A/R Invoice or Delivery layout until approved. Every export needs its own approval. Not tested in B1.
    internal sealed class ExportGuard
    {
        private const string VIEWER = "10004100";
        // export: PDF 7176, Text 7172, Unformatted 7174, Image 7173, XML 7175, Excel 7169, Word 7170; send: 3337, 6657, 6659, 6660
        private static readonly string[] Commands = { "7176", "7172", "7174", "7173", "7175", "7169", "7170", "3337", "6657", "6659", "6660" };

        private readonly Store _s;
        private readonly ReprintGuard _reprint;
        private string _passUid, _passKey; private DateTime _passUntil;      // one approved (command, document), used once
        private DateTime _blockPrintUntil;                                   // after a blocked export: also cancel its print event

        public ExportGuard(Store s, ReprintGuard reprint) { _s = s; _reprint = reprint; }

        // false = not an export/send command; the caller passes it on.
        public bool OnMenu(string uid, out bool bubble)
        {
            bubble = true;
            _blockPrintUntil = DateTime.MinValue;
            if (Array.IndexOf(Commands, uid) < 0) return false;
            _reprint.ForgetPrint();                     // an export's print event must not be counted as a print
            try
            {
                var app = Application.SBO_Application;
                var form = app.Forms.ActiveForm;
                string key;
                if (form.TypeEx == VIEWER) key = _reprint.PreviewedKey ?? "viewer|unknown";
                else if (!ReprintGuard.IsCovered(form.TypeEx)) return true;
                else
                {
                    var doc = ReprintGuard.Read(form);
                    if (doc == null)
                    {
                        Block(out bubble);
                        Program.Say("Print Guard: add or open the document before exporting it.");
                        return true;
                    }
                    key = doc.Key;
                }

                bool passed = uid == _passUid && key == _passKey && DateTime.UtcNow < _passUntil;
                _passUid = null;
                if (passed) return true;

                Block(out bubble);
                string formUid = form.UniqueID;
                Forms.Approval(_s, "EXPORT", key, ok =>
                {
                    if (!ok) return;
                    app.Forms.Item(formUid).Select();
                    _passUid = uid; _passKey = key; _passUntil = DateTime.UtcNow.AddSeconds(10);
                    app.ActivateMenuItem(uid);
                });
            }
            catch (Exception ex)
            {
                Block(out bubble);                      // fail closed
                Program.Say("Print Guard blocked this export: " + ex.Message);
            }
            return true;
        }

        // Probe result R4: Text export could only be cancelled at the print event.
        public void OnPrint(ref SAPbouiCOM.PrintEventInfo e, out bool bubble)
        {
            bubble = !(e.BeforeAction && DateTime.UtcNow < _blockPrintUntil);
        }

        private void Block(out bool bubble) { bubble = false; _blockPrintUntil = DateTime.UtcNow.AddSeconds(10); }
    }
}