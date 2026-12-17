using System;
using SAPbouiCOM.Framework;

namespace GuardProbe
{
    // Entry point of the read-only probe. Probe.cs does all the work (menus, events, log in %TEMP%\GuardProbe.log).
    // Not compiled. Same start as the B1 SDK template and as Guard/Program.cs:
    // no argument = debug connection to a running B1 client, otherwise B1 passes the connection string.
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                Application oApp = args.Length < 1 ? new Application() : new Application(args[0]);
                new Probe().Start();      // subscribes to the B1 events; Probe.OnApp exits the process on B1 shutdown / company change
                oApp.Run();
            }
            catch (Exception ex) { System.Windows.Forms.MessageBox.Show(ex.Message, "GuardProbe"); }
        }
    }
}