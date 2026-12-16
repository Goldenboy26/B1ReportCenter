using System;
using SAPbouiCOM.Framework;

namespace GuardProbe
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
                new Probe().Start();
                oApp.Run();
            }
            catch (Exception ex) { System.Windows.Forms.MessageBox.Show(ex.ToString(), "GuardProbe", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error); }
        }
    }
}
