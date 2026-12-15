using System;
using SAPbouiCOM.Framework;

namespace Reports
{
    // Hands the report to B1: activates the report's own menu item, so B1 shows its parameter prompt, preview, print and reprint checks.
    internal sealed class ReportExecutionService
    {
        private readonly IAuthorizationService _auth;
        private readonly UserContextService _users;

        public ReportExecutionService(IAuthorizationService auth, UserContextService users) { _auth = auth; _users = users; }

        // Authorization check without launching anything (used before the custom viewer form is built).
        public bool CanOpen(ReportInfo report, out string message)
        {
            MenuTarget t; string reason;
            if (_auth.CanLaunch(report, out t, out reason)) { message = null; return true; }
            message = report.Code + " cannot be opened: " + reason + ".";
            Diag.Log("DENIED " + _users.Current().UserCode + " " + report.Code + ": " + reason);
            return false;
        }

        // Returns the status text. Authorization is decided again here, not taken from what the list showed.
        public bool Launch(ReportInfo report, out string message)
        {
            MenuTarget t; string reason;
            if (!_auth.CanLaunch(report, out t, out reason))
            {
                message = report.Code + " cannot be opened: " + reason + ".";
                Diag.Log("DENIED " + _users.Current().UserCode + " " + report.Code + ": " + reason);
                return false;
            }
            Diag.Log("OPEN " + _users.Current().UserCode + " " + report.Code + " via " + t.Uid + " @ " + t.Path);
            Application.SBO_Application.ActivateMenuItem(t.Uid);
            message = report.Code + " opened by B1. " + ReprintWorkflowService.Note;
            return true;
        }
    }
}
