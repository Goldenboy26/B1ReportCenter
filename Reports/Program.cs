using System;
using SAPbouiCOM.Framework;

namespace Reports
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                // Same start as the B1 SDK template: no argument = debug connection, otherwise B1 passes the connection string
                Application oApp = args.Length < 1 ? new Application() : new Application(args[0]);
                var addon = new Addon();
                addon.Start();
                oApp.RegisterMenuEventHandler(addon.OnMenu);
                Application.SBO_Application.AppEvent += t =>
                {
                    if (t == SAPbouiCOM.BoAppEventTypes.aet_ShutDown || t == SAPbouiCOM.BoAppEventTypes.aet_ServerTerminition || t == SAPbouiCOM.BoAppEventTypes.aet_CompanyChanged)
                        Environment.Exit(0);
                };
                oApp.Run();
            }
            catch (Exception ex) { System.Windows.Forms.MessageBox.Show(ex.Message, "Reports", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error); }
        }
    }

    // Composition root and menu plumbing only
    internal sealed class Addon
    {
        private const string MENU = "RPT_HUB";
        private ReportRepository _repo;
        private UserContextService _users;
        private IAuthorizationService _auth;
        private ReportExecutionService _exec;

        public void Start()
        {
            var app = Application.SBO_Application;
            var co = (SAPbobsCOM.Company)app.Company.GetDICompany();
            _repo = new ReportRepository(co);
            _users = new UserContextService(co);
            _auth = new MenuAuthorizationService();
            _exec = new ReportExecutionService(_auth, _users);

            if (!app.Menus.Exists(MENU))
            {
                var mp = (SAPbouiCOM.MenuCreationParams)app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_MenuCreationParams);
                mp.Type = SAPbouiCOM.BoMenuType.mt_STRING; mp.UniqueID = MENU; mp.String = "Report Center"; mp.Position = 98;
                app.Menus.Item("43520").SubMenus.AddEx(mp);          // Modules
            }
            if (AppSettings.PreloadMenus) { try { _auth.EnsureLoaded(); } catch (Exception ex) { Diag.Log("menu preload failed: " + ex.Message); } }
            app.StatusBar.SetText("Report Center loaded.", SAPbouiCOM.BoMessageTime.bmt_Short, SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        public void OnMenu(ref SAPbouiCOM.MenuEvent p, out bool bubble)
        {
            bubble = true;
            if (!p.BeforeAction || p.MenuUID != MENU) return;
            bubble = false;
            try { ReportManagerForm.Open(_repo, _users, _auth, _exec); }
            catch (Exception ex)
            {
                Diag.Log("ERROR " + ex);
                Application.SBO_Application.StatusBar.SetText("Reports: " + ex.Message, SAPbouiCOM.BoMessageTime.bmt_Short, SAPbouiCOM.BoStatusBarMessageType.smt_Error);
            }
        }
    }
}
