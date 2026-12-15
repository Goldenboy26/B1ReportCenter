namespace Reports
{
    internal interface IAuthorizationService
    {
        void Refresh();          // rebuild the menu index (slow: walks the B1 menu tree)
        void EnsureLoaded();     // build it only if it was never built (fast afterwards)
        bool CanLaunch(ReportInfo report, out MenuTarget target, out string reason);
    }

    // Authorization = what B1 itself offers this user. The report must have a menu entry that exists and is enabled in the logged-in
    // user's session. Not RDOC.UserSign / UserSign2, not a table of our own. Used twice: to build the list and again when Open is pressed.
    // Limit: a report with no menu entry cannot be launched natively, and "no entry" cannot be told apart from "not authorized".
    internal sealed class MenuAuthorizationService : IAuthorizationService
    {
        private readonly MenuCatalog _menus = new MenuCatalog();

        private bool _loaded;
        public void Refresh() { _menus.Rebuild(); _loaded = true; }
        public void EnsureLoaded() { if (!_loaded) Refresh(); }

        public bool CanLaunch(ReportInfo report, out MenuTarget target, out string reason)
        {
            target = _menus.Find(report, out reason);
            if (target == null) return false;
            if (!_menus.IsLive(target, out reason)) { target = null; return false; }
            return true;
        }
    }
}
