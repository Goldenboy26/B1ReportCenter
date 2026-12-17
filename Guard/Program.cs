using System;
using SAPbouiCOM.Framework;

namespace Guard
{
    internal static class Program
    {
        private const string ROOT = "RG_ROOT", SETUP = "RG_SETUP", AUTH = "RG_AUTHF", TEST = "RG_TEST";
        private static Store _store;
        private static ReprintGuard _guard;
        private static ExportGuard _export;

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                var app = args.Length < 1 ? new Application() : new Application(args[0]);
                var b1 = Application.SBO_Application;
                _store = new Store((SAPbobsCOM.Company)b1.Company.GetDICompany());
                _guard = new ReprintGuard(_store);
                _export = new ExportGuard(_store, _guard);
                b1.PrintEvent += OnPrint;
                Menu("43520", ROOT, "Print Guard", SAPbouiCOM.BoMenuType.mt_POPUP);
                Menu(ROOT, SETUP, "Set up tables", SAPbouiCOM.BoMenuType.mt_STRING);
                Menu(ROOT, AUTH, "Authorizers", SAPbouiCOM.BoMenuType.mt_STRING);
                Menu(ROOT, TEST, "Test approval dialog", SAPbouiCOM.BoMenuType.mt_STRING);
                app.RegisterMenuEventHandler(OnMenu);
                b1.AppEvent += t =>
                {
                    if (t == SAPbouiCOM.BoAppEventTypes.aet_ShutDown || t == SAPbouiCOM.BoAppEventTypes.aet_ServerTerminition || t == SAPbouiCOM.BoAppEventTypes.aet_CompanyChanged) Environment.Exit(0);
                };
                app.Run();
            }
            catch (Exception ex) { System.Windows.Forms.MessageBox.Show(ex.Message, "Print Guard"); }
        }

        private static void Menu(string parent, string uid, string text, SAPbouiCOM.BoMenuType type)
        {
            var b1 = Application.SBO_Application;
            if (b1.Menus.Exists(uid)) return;
            var p = (SAPbouiCOM.MenuCreationParams)b1.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_MenuCreationParams);
            p.Type = type; p.UniqueID = uid; p.String = text; p.Position = 99;
            b1.Menus.Item(parent).SubMenus.AddEx(p);
        }

        private static void OnMenu(ref SAPbouiCOM.MenuEvent e, out bool bubble)
        {
            bubble = true;
            if (!e.BeforeAction) return;
            if (e.MenuUID != SETUP && e.MenuUID != AUTH && e.MenuUID != TEST)
            {
                if (!_export.OnMenu(e.MenuUID, out bubble)) _guard.OnMenu(e.MenuUID, out bubble);
                return;
            }
            bubble = false;
            try
            {
                if (e.MenuUID == SETUP) { _store.Setup(); Say("Guard tables are ready."); }
                else if (!_store.IsAdmin()) Say("Only a Print Guard administrator can do this.");
                else if (e.MenuUID == AUTH) Forms.Authorizers(_store);
                else Forms.Approval(_store, "REPRINT", "TEST", ok => Say(ok ? "Approved." : "Not approved."));
            }
            catch (Exception ex) { Say(ex.Message); }
        }

        private static void OnPrint(ref SAPbouiCOM.PrintEventInfo e, out bool bubble)
        {
            _export.OnPrint(ref e, out bubble);
            if (bubble) _guard.OnPrint(ref e, out bubble);
        }

        internal static void Say(string m) { Application.SBO_Application.MessageBox(m); }
    }
}