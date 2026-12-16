using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SAPbouiCOM.Framework;

namespace GuardProbe
{
    // READ-ONLY PROBE. It answers four questions before any real design work:
    //   1. Which UI API events and menu commands fire for Print, Print Preview, PDF/e-mail and layout export?
    //   2. At that moment, can the add-on tell the document (object type, DocEntry, DocNum), the layout code and B1's own "Printed" flag?
    //   3. Can the action be CANCELLED (BubbleEvent=false) before it happens?
    //   4. After a cancel, can the add-on let the SAME action through later (re-invoke the menu command once the approval is given)?
    // It writes only to a log file (%TEMP%\GuardProbe.log) and the B1 status bar. It never changes B1 data.
    // Event info objects are dumped by REFLECTION over their interface, so no member name is guessed: whatever the installed SDK exposes shows up in the log.
    // Not compiled. Event names and handler signatures below are from memory of the UI API: VERIFY at first build and send the compiler errors.
    internal sealed class Probe
    {
        private const string ROOT = "RGP_ROOT", DUMP = "RGP_DUMP", COLS = "RGP_COLS", TPRINT = "RGP_TPRINT", TMENU = "RGP_TMENU", REINV = "RGP_REINV";
        private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "GuardProbe.log");
        private static readonly object Gate = new object();

        private SAPbouiCOM.Application _app;
        private SAPbobsCOM.Company _co;
        private bool _cancelPrint, _cancelMenu, _logItems;
        private Regex _menuRx;
        private string _lastCancelledUid;
        private DateTime _allowUntil = DateTime.MinValue;

        public void Start()
        {
            _app = Application.SBO_Application;
            _co = (SAPbobsCOM.Company)_app.Company.GetDICompany();
            _logItems = !string.Equals(ConfigurationManager.AppSettings["LogItemPresses"], "false", StringComparison.OrdinalIgnoreCase);
            string rx = (ConfigurationManager.AppSettings["CancelMenuRegex"] ?? "").Trim();
            _menuRx = rx.Length == 0 ? null : new Regex(rx, RegexOptions.IgnoreCase);

            AddMenus();
            _app.MenuEvent += OnMenu;
            _app.ItemEvent += OnItem;
            _app.PrintEvent += OnPrint;               // VERIFY event exists
            _app.LayoutKeyEvent += OnLayoutKey;       // VERIFY event exists
            _app.RightClickEvent += OnRightClick;
            _app.AppEvent += OnApp;

            Log("==== GuardProbe started ====");
            Log("user=" + SafeStr(() => _app.Company.UserName) + " db=" + SafeStr(() => _app.Company.DatabaseName) + " server=" + SafeStr(() => _app.Company.ServerName));
            Log("CINF: " + SafeStr(() => Query("SELECT TOP 1 Version FROM CINF", 1)));
            Log("Application events available in this SDK: " + string.Join(", ", EventNames()));
            Log("CancelMenuRegex=" + (rx.Length == 0 ? "(none)" : rx) + " LogItemPresses=" + _logItems);
            Status("GuardProbe running. Log: " + LogPath, SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        // ------------------------------------------------------------------ menu of the probe (Modules > Guard Probe)

        private void AddMenus()
        {
            if (!_app.Menus.Exists(ROOT))
            {
                var mp = (SAPbouiCOM.MenuCreationParams)_app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_MenuCreationParams);
                mp.Type = SAPbouiCOM.BoMenuType.mt_POPUP; mp.UniqueID = ROOT; mp.String = "Guard Probe"; mp.Position = 99;
                _app.Menus.Item("43520").SubMenus.AddEx(mp);          // Modules
            }
            Child(DUMP, "Dump all menus to log", 1);
            Child(COLS, "Dump 'printed' columns to log", 2);
            Child(TPRINT, "Toggle: cancel print/layout events", 3);
            Child(TMENU, "Toggle: cancel matching menu commands", 4);
            Child(REINV, "Re-invoke last cancelled menu command", 5);
        }

        private void Child(string uid, string text, int pos)
        {
            if (_app.Menus.Exists(uid)) return;
            var mp = (SAPbouiCOM.MenuCreationParams)_app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_MenuCreationParams);
            mp.Type = SAPbouiCOM.BoMenuType.mt_STRING; mp.UniqueID = uid; mp.String = text; mp.Position = pos;
            _app.Menus.Item(ROOT).SubMenus.AddEx(mp);
        }

        private void Command(string uid)
        {
            try
            {
                switch (uid)
                {
                    case DUMP: DumpMenus(); break;
                    case COLS: DumpColumns(); break;
                    case TPRINT: _cancelPrint = !_cancelPrint; Log("TOGGLE cancel print/layout events = " + _cancelPrint); Status("Cancel print/layout events: " + (_cancelPrint ? "ON" : "off"), SAPbouiCOM.BoStatusBarMessageType.smt_Warning); break;
                    case TMENU: _cancelMenu = !_cancelMenu; Log("TOGGLE cancel matching menu commands = " + _cancelMenu); Status("Cancel matching menu commands: " + (_cancelMenu ? "ON" : "off"), SAPbouiCOM.BoStatusBarMessageType.smt_Warning); break;
                    case REINV:
                        if (_lastCancelledUid == null) { Status("Nothing was cancelled yet.", SAPbouiCOM.BoStatusBarMessageType.smt_Warning); break; }
                        _allowUntil = DateTime.UtcNow.AddSeconds(5);          // one re-invoke window: events inside it are NOT cancelled
                        Log("RE-INVOKE menu uid=" + _lastCancelledUid + " (allowed for 5 seconds)");
                        _app.ActivateMenuItem(_lastCancelledUid);
                        break;
                }
            }
            catch (Exception ex) { Log("ERROR in command " + uid + ": " + ex); Status(ex.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error); }
        }

        // ------------------------------------------------------------------ events

        private void OnMenu(ref SAPbouiCOM.MenuEvent e, out bool bubble)
        {
            bubble = true;
            try
            {
                string uid = e.MenuUID; bool before = e.BeforeAction;
                if (uid != null && uid.StartsWith("RGP_", StringComparison.Ordinal)) { if (before) { bubble = false; Command(uid); } return; }

                string name = MenuName(uid);
                Log("MenuEvent uid=" + uid + " name=\"" + name + "\" before=" + before + " | " + Context(null));
                if (before && _cancelMenu && _menuRx != null && _menuRx.IsMatch(name))
                {
                    if (DateTime.UtcNow < _allowUntil) { Log("  allowed once (re-invoke window)"); return; }
                    bubble = false; _lastCancelledUid = uid;
                    Log("  CANCELLED menu command (BubbleEvent=false). Use 'Re-invoke last cancelled menu command' to test letting it through.");
                    Status("GuardProbe cancelled: " + name, SAPbouiCOM.BoStatusBarMessageType.smt_Warning);
                }
            }
            catch (Exception ex) { Log("ERROR OnMenu: " + ex); }
        }

        private void OnItem(string formUid, ref SAPbouiCOM.ItemEvent p, out bool bubble)
        {
            bubble = true;
            try
            {
                if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_LOAD && !p.BeforeAction)
                    Log("FormLoad form=" + formUid + " type=" + p.FormTypeEx);
                if (p.EventType != SAPbouiCOM.BoEventTypes.et_ITEM_PRESSED || !p.BeforeAction) return;
                if (_logItems) Log("ItemPressed form=" + formUid + " formType=" + p.FormTypeEx + " item=" + p.ItemUID);
                if (p.FormTypeEx == "10060213") Log(DumpForm(formUid));
            }
            catch (Exception ex) { Log("ERROR OnItem: " + ex); }
        }


        private string DumpForm(string uid)
        {
            var sb = new StringBuilder("FORMDUMP ");
            try
            {
                var f = _app.Forms.Item(uid);
                sb.Append("type=" + f.TypeEx + " title=\"" + f.Title + "\" ");
                for (int i = 0; i < f.Items.Count; i++)
                {
                    var it = f.Items.Item(i);
                    sb.Append("[" + it.UniqueID + " " + it.Type + " ");
                    try
                    {
                        object s = it.Specific;
                        if (s is SAPbouiCOM.StaticText) sb.Append(((SAPbouiCOM.StaticText)s).Caption);
                        else if (s is SAPbouiCOM.EditText) sb.Append(((SAPbouiCOM.EditText)s).Value);
                        else if (s is SAPbouiCOM.Button) sb.Append(((SAPbouiCOM.Button)s).Caption);
                        else if (s is SAPbouiCOM.CheckBox) sb.Append(((SAPbouiCOM.CheckBox)s).Checked);
                        else if (s is SAPbouiCOM.ComboBox) { var c = (SAPbouiCOM.ComboBox)s; sb.Append(c.Selected == null ? "(none)" : c.Selected.Description); }
                        else if (s is SAPbouiCOM.Matrix)
                        {
                            var m = (SAPbouiCOM.Matrix)s; sb.Append("rows=" + m.RowCount + " sel=");
                            int sel = m.GetNextSelectedRow(0, SAPbouiCOM.BoOrderType.ot_RowOrder); sb.Append(sel);
                            for (int r = 1; r <= Math.Min(m.RowCount, 30); r++)
                            {
                                sb.Append(" {" + r + ":");
                                for (int c = 0; c < m.Columns.Count; c++)
                                {
                                    object cs = m.Columns.Item(c).Cells.Item(r).Specific;
                                    if (cs is SAPbouiCOM.EditText) sb.Append(((SAPbouiCOM.EditText)cs).Value + "|");
                                    else if (cs is SAPbouiCOM.StaticText) sb.Append(((SAPbouiCOM.StaticText)cs).Caption + "|");
                                    else if (cs is SAPbouiCOM.CheckBox) sb.Append(((SAPbouiCOM.CheckBox)cs).Checked + "|");
                                }
                                sb.Append("}");
                            }
                        }
                    }
                    catch (Exception ex) { sb.Append("<" + ex.GetType().Name + ">"); }
                    sb.Append("] ");
                }
            }
            catch (Exception ex) { sb.Append("<" + ex.Message + ">"); }
            return sb.ToString();
        }


        private void OnPrint(ref SAPbouiCOM.PrintEventInfo e, out bool bubble) { Handle("PrintEvent", e, typeof(SAPbouiCOM.PrintEventInfo), out bubble); }

        private void OnLayoutKey(ref SAPbouiCOM.LayoutKeyInfo e, out bool bubble) { Handle("LayoutKeyEvent", e, typeof(SAPbouiCOM.LayoutKeyInfo), out bubble); }

        private void OnRightClick(ref SAPbouiCOM.ContextMenuInfo e, out bool bubble)
        {
            bubble = true;
            try { Log("RightClickEvent | " + Dump(e, typeof(SAPbouiCOM.ContextMenuInfo))); }
            catch (Exception ex) { Log("ERROR OnRightClick: " + ex); }
        }

        private void OnApp(SAPbouiCOM.BoAppEventTypes t)
        {
            if (t == SAPbouiCOM.BoAppEventTypes.aet_ShutDown || t == SAPbouiCOM.BoAppEventTypes.aet_ServerTerminition || t == SAPbouiCOM.BoAppEventTypes.aet_CompanyChanged)
            {
                Log("==== GuardProbe stopping (" + t + ") ====");
                try { _app.Menus.RemoveEx(ROOT); } catch { }
                Environment.Exit(0);
            }
        }

        // Shared logic for the print-type events. BeforeAction / FormUID are read by reflection (no guessed members).
        private void Handle(string kind, object e, Type t, out bool bubble)
        {
            bubble = true;
            try
            {
                object b = Prop(e, t, "BeforeAction"); bool before = !(b is bool) || (bool)b;
                string formUid = Prop(e, t, "FormUID") as string;
                Log(kind + " | " + Dump(e, t) + " | " + Context(formUid));
                if (!before) return;
                if (DateTime.UtcNow < _allowUntil) { Log("  allowed once (re-invoke window)"); return; }
                if (_cancelPrint) { bubble = false; Log("  CANCELLED " + kind + " (BubbleEvent=false)"); Status("GuardProbe cancelled: " + kind, SAPbouiCOM.BoStatusBarMessageType.smt_Warning); }
            }
            catch (Exception ex) { Log("ERROR " + kind + ": " + ex); }
        }

        // ------------------------------------------------------------------ what the add-on can learn about the document at that moment

        private string Context(string formUid)
        {
            try
            {
                SAPbouiCOM.Form f = null;
                if (!string.IsNullOrEmpty(formUid)) { try { f = _app.Forms.Item(formUid); } catch { } }
                if (f == null) f = _app.Forms.ActiveForm;
                var sb = new StringBuilder("form=" + f.UniqueID + " type=" + f.TypeEx + " title=\"" + f.Title + "\"");
                try
                {
                    var ds = f.DataSources.DBDataSources.Item(0);
                    string table = ds.TableName, de = (ds.GetValue("DocEntry", 0) ?? "").Trim(), dn = (ds.GetValue("DocNum", 0) ?? "").Trim();
                    sb.Append(" table=" + table + " DocEntry=" + de + " DocNum=" + dn);
                    int n;
                    if (Regex.IsMatch(table ?? "", "^[A-Za-z0-9]{3,8}$") && int.TryParse(de, out n))
                        sb.Append(" DB:" + SafeStr(() => Query("SELECT Printed FROM [" + table + "] WHERE DocEntry = " + n, 1)));
                }
                catch (Exception ex) { sb.Append(" (no header datasource: " + ex.Message + ")"); }
                return sb.ToString();
            }
            catch (Exception) { return "(no form)"; }
        }

        // ------------------------------------------------------------------ dumps

        private void DumpMenus()
        {
            var sb = new StringBuilder("MENU DUMP (uid | enabled | path)" + Environment.NewLine);
            int budget = 30000; Walk(_app.Menus, "", 0, sb, ref budget);
            Log(sb.ToString());
            Status("Menu tree written to " + LogPath, SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        private static void Walk(SAPbouiCOM.Menus menus, string path, int depth, StringBuilder sb, ref int budget)
        {
            if (depth > 10) return;
            int n = menus.Count;
            for (int i = 0; i < n; i++)
            {
                if (--budget < 0) return;
                SAPbouiCOM.MenuItem mi = menus.Item(i);
                string text = (mi.String ?? "").Replace("&", "");
                string p = path.Length == 0 ? text : path + " > " + text;
                bool en = true; try { en = mi.Enabled; } catch { }
                sb.Append(mi.UID).Append(" | ").Append(en ? "on" : "off").Append(" | ").AppendLine(p);
                SAPbouiCOM.Menus sub = null; try { sub = mi.SubMenus; } catch { }
                if (sub != null && sub.Count > 0) Walk(sub, p, depth + 1, sb, ref budget);
            }
        }

        // Which header tables have a "printed" style column, and of what type? (SQL Server only.)
        private void DumpColumns()
        {
            string sql = "SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME IN " +
                         "('OINV','ODLN','ORIN','ORDR','OQUT','OPCH','OPOR','OPDN','ORPD','ORCT','OVPM','ODPI','OJDT') AND COLUMN_NAME LIKE '%rint%' ORDER BY TABLE_NAME, COLUMN_NAME";
            Log("COLUMNS with 'rint': " + SafeStr(() => Query(sql, 200)));
            Status("Columns written to " + LogPath, SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        private static IEnumerable<string> EventNames()
        {
            var t = typeof(SAPbouiCOM.Application);
            return new[] { t }.Concat(t.GetInterfaces()).SelectMany(i => i.GetEvents()).Select(ev => ev.Name).Distinct().OrderBy(x => x);
        }

        // ------------------------------------------------------------------ helpers

        // DI recordset, read-only, text result: "col=value; col=value; | ..."
        private string Query(string sql, int maxRows)
        {
            var rs = (SAPbobsCOM.Recordset)_co.GetBusinessObject(SAPbobsCOM.BoObjectTypes.BoRecordset);
            try
            {
                rs.DoQuery(sql);
                var sb = new StringBuilder(); int rows = 0;
                while (!rs.EoF && rows < maxRows)
                {
                    for (int i = 0; i < rs.Fields.Count; i++) { var f = rs.Fields.Item(i); sb.Append(f.Name).Append('=').Append(Convert.ToString(f.Value)).Append("; "); }
                    sb.Append("| "); rs.MoveNext(); rows++;
                }
                return sb.Length == 0 ? "(no rows)" : sb.ToString();
            }
            finally { Marshal.ReleaseComObject(rs); }
        }

        private string MenuName(string uid) { try { return (_app.Menus.Item(uid).String ?? "").Replace("&", ""); } catch { return ""; } }

        private static object Prop(object o, Type t, string name)
        {
            try
            {
                foreach (var ty in new[] { t, o.GetType() })
                {
                    var p = ty.GetProperty(name); if (p != null) return p.GetValue(o, null);
                    var f = ty.GetField(name); if (f != null) return f.GetValue(o);
                }
            }
            catch { }
            return null;
        }

        // All readable properties of an event-info INTERFACE type, so nothing has to be guessed.
        private static string Dump(object o, Type t)
        {
            var sb = new StringBuilder();
            foreach (var ty in new[] { t, o.GetType() }.Distinct())
            {
                foreach (var p in ty.GetProperties())
                {
                    if (p.GetIndexParameters().Length > 0) continue;
                    object v; try { v = p.GetValue(o, null); } catch (Exception ex) { v = "<" + ex.GetType().Name + ">"; }
                    sb.Append(p.Name).Append('=').Append(v == null ? "null" : Convert.ToString(v)).Append("; ");
                }
                foreach (var f in ty.GetFields())
                {
                    object v; try { v = f.GetValue(o); } catch (Exception ex) { v = "<" + ex.GetType().Name + ">"; }
                    sb.Append(f.Name).Append('=').Append(v == null ? "null" : Convert.ToString(v)).Append("; ");
                }
            }
            return sb.ToString();
        }

        private static string SafeStr(Func<string> f) { try { return f(); } catch (Exception ex) { return "<" + ex.Message + ">"; } }

        private void Status(string text, SAPbouiCOM.BoStatusBarMessageType t)
        {
            try { _app.StatusBar.SetText(text, SAPbouiCOM.BoMessageTime.bmt_Short, t); } catch { }
        }

        private static void Log(string m)
        {
            lock (Gate)
            {
                try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + m + Environment.NewLine); } catch { }
            }
        }
    }
}
