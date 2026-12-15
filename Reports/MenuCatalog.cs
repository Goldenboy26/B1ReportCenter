using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SAPbouiCOM.Framework;

namespace Reports
{
    internal sealed class MenuTarget
    {
        public string Uid, Path;
    }

    // Finds the B1 menu item that opens a report natively. Only items of the CURRENT user's session exist in the menu tree,
    // so "found and enabled" is what B1 itself grants this user.
    // A report is linked to a menu item by (1) the MenuMap override in App.config, else (2) the same text as RDOC.DocName
    // among menu items whose UID matches MenuUidPattern. Zero or several matches = no link (fails closed).
    internal sealed class MenuCatalog
    {
        private const int MaxItems = 30000, MaxDepth = 10;
        private Dictionary<string, List<MenuTarget>> _byName = new Dictionary<string, List<MenuTarget>>();
        private readonly Dictionary<string, string> _map = AppSettings.MenuMap();

        public void Rebuild()
        {
            var index = new Dictionary<string, List<MenuTarget>>();
            var rx = new Regex(AppSettings.MenuUidPattern);
            int budget = MaxItems;
            Walk(Application.SBO_Application.Menus, "", 0, rx, index, ref budget);
            _byName = index;
            Diag.Log("menu index: " + index.Sum(x => x.Value.Count) + " candidate item(s)" + (budget <= 0 ? " (scan limit reached)" : ""));
        }

        private static void Walk(SAPbouiCOM.Menus menus, string path, int depth, Regex rx, Dictionary<string, List<MenuTarget>> index, ref int budget)
        {
            if (depth > MaxDepth) return;
            int n = menus.Count;
            for (int i = 0; i < n; i++)
            {
                if (--budget < 0) return;
                SAPbouiCOM.MenuItem mi = menus.Item(i);
                string text = mi.String ?? "";
                string p = path.Length == 0 ? text : path + " > " + text;
                if (text.Length > 0 && rx.IsMatch(mi.UID ?? ""))
                {
                    List<MenuTarget> l;
                    string key = Norm(text);
                    if (!index.TryGetValue(key, out l)) index[key] = l = new List<MenuTarget>();
                    // the same item can be shown under several menu paths: it is still one item
                    if (!l.Any(x => x.Uid.Equals(mi.UID, StringComparison.OrdinalIgnoreCase))) l.Add(new MenuTarget { Uid = mi.UID, Path = p.Replace("&", "") });
                }
                SAPbouiCOM.Menus sub = null;
                try { sub = mi.SubMenus; } catch { }
                if (sub != null && sub.Count > 0) Walk(sub, p, depth + 1, rx, index, ref budget);
            }
        }

        public MenuTarget Find(ReportInfo r, out string problem)
        {
            problem = null;
            string uid;
            if (_map.TryGetValue(r.Code, out uid)) return new MenuTarget { Uid = uid, Path = "(MenuMap in App.config)" };

            List<MenuTarget> l;
            if (!_byName.TryGetValue(Norm(r.Name), out l)) { problem = "no menu entry named like the report"; return null; }
            if (l.Count > 1)
            {
                problem = l.Count + " different menu items have this name (add the right one to MenuMap)";
                Diag.Log("ambiguous menu for " + r.Code + ": " + string.Join(" | ", l.Select(t => t.Uid + " @ " + t.Path)));
                return null;
            }
            return l[0];
        }

        // Live check, on the launch path too: the item exists in this user's menu and is enabled.
        public bool IsLive(MenuTarget t, out string problem)
        {
            problem = null;
            var menus = Application.SBO_Application.Menus;
            try
            {
                if (!menus.Exists(t.Uid)) { problem = "menu item not available to this user"; return false; }
                if (!menus.Item(t.Uid).Enabled) { problem = "menu item is disabled for this user"; return false; }
                return true;
            }
            catch (Exception ex) { problem = ex.Message; return false; }
        }

        private static string Norm(string s) { return Regex.Replace((s ?? "").Replace("&", ""), @"\s+", " ").Trim().ToUpperInvariant(); }
    }
}