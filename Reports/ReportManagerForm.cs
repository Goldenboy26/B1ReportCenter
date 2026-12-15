using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SAPbouiCOM.Framework;

namespace Reports
{
    // The Report Center list form. Built in code with the UI API (no .b1f), one instance at a time.
    // Table (code, name, description, author, layout type) fills the form and is PAGED: only one page of rows is pushed into the
    // grid (the slow part is the per-cell UI calls), the menu index is cached (the slow part before), and the form is shown first.
    //   Search  = new query, uses the cached menu index.      Refresh = rebuilds the menu index too (use after menus changed).
    internal sealed class ReportManagerForm
    {
        private const string FORM_TYPE = "RPT_MGR";
        private static ReportManagerForm _open;

        private readonly ReportRepository _repo;
        private readonly UserContextService _users;
        private readonly IAuthorizationService _auth;
        private readonly ReportExecutionService _exec;
        private SAPbouiCOM.Form _f;
        private string _uid;
        private UserContext _user;
        private List<ReportInfo> _filtered = new List<ReportInfo>();     // everything the user may open, for the current search
        private List<ReportInfo> _view = new List<ReportInfo>();         // rows of the page on screen
        private int _page, _hiddenByMenu;
        private ReportInfo _sel;                 // the report the user picked; it stays picked across paging/search while it is still in the list
        private int _hlRow = -1;                  // grid row (0-based) currently highlighted, -1 = none

        // Highlight colour of the picked row, as B1 colour value (BGR): light blue.
        private const int HighlightColor = 0xFFE1C8;      // R=200 G=225 B=255
        // CommonSetting.SetRowBackColor row numbers are 1-based in the UI API docs; SelectedRows and event rows are 0-based. VERIFY on the installed B1.
        private const int BackColorRowBase = 1;

        private ReportManagerForm(ReportRepository repo, UserContextService users, IAuthorizationService auth, ReportExecutionService exec)
        { _repo = repo; _users = users; _auth = auth; _exec = exec; }

        public static void Open(ReportRepository repo, UserContextService users, IAuthorizationService auth, ReportExecutionService exec)
        {
            if (_open != null)
            {
                try { _open._f.Select(); return; }
                catch { _open = null; }      // closed behind our back
            }
            _open = new ReportManagerForm(repo, users, auth, exec);
            _open.Build();
        }

        // ---------------------------------------------------------------- form

        private SAPbouiCOM.Item Add(string uid, SAPbouiCOM.BoFormItemTypes t, int l, int top, int w, int h = 14)
        {
            var it = _f.Items.Add(uid, t);
            it.Left = l; it.Top = top; it.Width = w; it.Height = h;
            return it;
        }

        private void Label(string uid, string text, int l, int top, int w)
        {
            Add(uid, SAPbouiCOM.BoFormItemTypes.it_STATIC, l, top, w);
            ((SAPbouiCOM.StaticText)_f.Items.Item(uid).Specific).Caption = text;
        }

        private void Caption(string uid, string text) { ((SAPbouiCOM.StaticText)_f.Items.Item(uid).Specific).Caption = text; }

        private void Button(string uid, string text, int l, int top, int w)
        {
            Add(uid, SAPbouiCOM.BoFormItemTypes.it_BUTTON, l, top, w, 19);
            ((SAPbouiCOM.Button)_f.Items.Item(uid).Specific).Caption = text;
        }

        private void Build()
        {
            var app = Application.SBO_Application;
            _user = _users.Current();

            var cp = (SAPbouiCOM.FormCreationParams)app.CreateObject(SAPbouiCOM.BoCreatableObjectType.cot_FormCreationParams);
            cp.BorderStyle = SAPbouiCOM.BoFormBorderStyle.fbs_Sizable;
            cp.FormType = FORM_TYPE;
            cp.UniqueID = FORM_TYPE + "_" + Environment.TickCount.ToString(CultureInfo.InvariantCulture);
            _f = app.Forms.AddEx(cp);
            _uid = _f.UniqueID;
            _f.Title = "Report Center - Available Reports";
            _f.Left = 10; _f.Top = 10; _f.ClientWidth = 1000; _f.ClientHeight = 560;

            // search row
            Label("lbS", "Search", 10, 12, 50);
            _f.DataSources.UserDataSources.Add("uSearch", SAPbouiCOM.BoDataType.dt_SHORT_TEXT, 100);
            var e = (SAPbouiCOM.EditText)Add("eSearch", SAPbouiCOM.BoFormItemTypes.it_EDIT, 65, 10, 300).Specific;
            e.DataBind.SetBound(true, "", "uSearch");
            Button("bSearch", "Search", 380, 9, 80);
            Button("bRefresh", "Refresh", 470, 9, 80);
            Label("lbUser", "", 570, 12, 250);

            // report table: takes all remaining space (see Layout); holds one page of rows
            var dt = _f.DataSources.DataTables.Add("dtR");
            dt.Columns.Add("Report Code", SAPbouiCOM.BoFieldsType.ft_AlphaNumeric, 20);
            dt.Columns.Add("Report Name", SAPbouiCOM.BoFieldsType.ft_AlphaNumeric, 100);
            dt.Columns.Add("Description", SAPbouiCOM.BoFieldsType.ft_AlphaNumeric, 254);
            dt.Columns.Add("Author", SAPbouiCOM.BoFieldsType.ft_AlphaNumeric, 50);
            dt.Columns.Add("Layout Type", SAPbouiCOM.BoFieldsType.ft_AlphaNumeric, 20);
            var grid = (SAPbouiCOM.Grid)Add("grid", SAPbouiCOM.BoFormItemTypes.it_GRID, 10, 36, 980, 480).Specific;
            grid.DataTable = dt;
            grid.SelectionMode = SAPbouiCOM.BoMatrixSelect.ms_Single;

            // actions + pager
            Button("bOpen", "Open Report", 10, 525, 110);
            Button("bClose", "Close", 130, 525, 90);
            Button("bPwd", "Report Password", 230, 525, 130);          // each user chooses his own report password here
            Button("bFirst", "<<", 600, 525, 40); Button("bPrev", "<", 645, 525, 40);
            Label("lbPage", "", 695, 528, 200);
            Button("bNext", ">", 900, 525, 40); Button("bLast", ">>", 945, 525, 40);

            _f.Visible = true;      // show the empty form first: the user sees it at once, the data follows
            _f.Items.Item("bOpen").Enabled = false;
            Caption("lbUser", "User: " + _user.UserCode + (_user.IsSuperUser ? " (superuser)" : ""));
            Caption("lbPage", "Loading...");
            Bar("Loading reports...", SAPbouiCOM.BoStatusBarMessageType.smt_Warning);

            app.ItemEvent += OnItem;
            try { _f.State = SAPbouiCOM.BoFormStateEnum.fs_Maximized; } catch (Exception ex) { Diag.Log("maximize: " + ex.Message); }   // verify on the installed B1 version
            Layout();
            Reload(false);          // menu index comes from the cache built at add-on start
        }

        // Table = whole client area between the search row and the button row; buttons and pager stay at the bottom.
        private void Layout()
        {
            try
            {
                int w = _f.ClientWidth, h = _f.ClientHeight;
                if (w < 700 || h < 200) return;
                _f.Items.Item("lbUser").Left = Math.Max(570, w - 260);
                var g = _f.Items.Item("grid"); g.Left = 10; g.Top = 36; g.Width = w - 20; g.Height = h - 36 - 38;
                int y = h - 28;
                foreach (var id in new[] { "bOpen", "bClose", "bPwd", "bFirst", "bPrev", "bNext", "bLast" }) _f.Items.Item(id).Top = y;
                _f.Items.Item("lbPage").Top = y + 3;
                int right = w - 10;                               // pager is right-aligned
                _f.Items.Item("bLast").Left = right - 40; _f.Items.Item("bNext").Left = right - 85;
                _f.Items.Item("lbPage").Left = right - 85 - 215; _f.Items.Item("bPrev").Left = right - 85 - 215 - 45; _f.Items.Item("bFirst").Left = right - 85 - 215 - 90;
                ApplyColumnWidths();
            }
            catch (Exception ex) { Diag.Log("layout: " + ex.Message); }
        }

        // Fixed widths for the short columns; Description takes whatever is left so the table has no empty area.
        private void ApplyColumnWidths()
        {
            var grid = (SAPbouiCOM.Grid)_f.Items.Item("grid").Specific;
            int total = _f.Items.Item("grid").Width - 30;       // scroll bar and borders
            int code = 110, author = 110, type = 90, name = Math.Max(200, total * 28 / 100);
            int desc = Math.Max(150, total - code - author - type - name);
            Width(grid, "Report Code", code); Width(grid, "Report Name", name); Width(grid, "Description", desc);
            Width(grid, "Author", author); Width(grid, "Layout Type", type);
        }

        private static void Width(SAPbouiCOM.Grid g, string col, int w) { try { g.Columns.Item(col).Width = w; } catch (Exception) { } }

        // ---------------------------------------------------------------- data + paging

        // One SQL query (hidden authors already excluded), menu filter in memory, then only ONE page goes into the grid.
        private void Reload(bool rebuildMenus)
        {
            string search = ((SAPbouiCOM.EditText)_f.Items.Item("eSearch").Specific).Value;
            _user = _users.Current();
            if (rebuildMenus) _auth.Refresh(); else _auth.EnsureLoaded();
            var all = _repo.Find(search);
            _filtered = all.Where(r => { MenuTarget t; string why; return _auth.CanLaunch(r, out t, out why); }).ToList();
            _hiddenByMenu = all.Count - _filtered.Count;
            _page = 0;
            if (_sel != null)       // keep the user's pick when it is still listed: jump to its page, otherwise forget it
            {
                string code = _sel.Code;
                int at = _filtered.FindIndex(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) { _sel = _filtered[at]; _page = at / AppSettings.PageSize; } else _sel = null;
            }
            ShowPage();
            Bar(_filtered.Count + " report(s) available to " + _user.UserCode + (_hiddenByMenu > 0 ? "; " + _hiddenByMenu + " not shown (no enabled B1 menu entry for you)" : ""), SAPbouiCOM.BoStatusBarMessageType.smt_Success);
        }

        private int PageCount { get { return Math.Max(1, (_filtered.Count + AppSettings.PageSize - 1) / AppSettings.PageSize); } }

        private void ShowPage()
        {
            int size = AppSettings.PageSize;
            _page = Math.Max(0, Math.Min(_page, PageCount - 1));
            _view = _filtered.Skip(_page * size).Take(size).ToList();

            _f.Freeze(true);      // no repaint while the cells are written
            try
            {
                var dt = _f.DataSources.DataTables.Item("dtR");
                dt.Rows.Clear();
                for (int i = 0; i < _view.Count; i++)
                {
                    var r = _view[i];
                    dt.Rows.Add();
                    dt.SetValue("Report Code", i, r.Code); dt.SetValue("Report Name", i, r.Name);
                    dt.SetValue("Description", i, Trunc(r.Get("Notes"), 250));
                    dt.SetValue("Author", i, r.Get("Author")); dt.SetValue("Layout Type", i, r.Get("TypeCode"));
                }
                var grid = (SAPbouiCOM.Grid)_f.Items.Item("grid").Specific;
                grid.DataTable = dt;
                for (int c = 0; c < grid.Columns.Count; c++) grid.Columns.Item(c).Editable = false;
                ApplyColumnWidths();
            }
            finally { _f.Freeze(false); }

            _hlRow = -1;                                   // a rebuilt table has no highlight yet
            RestorePick();
            int from = _filtered.Count == 0 ? 0 : _page * size + 1, to = _page * size + _view.Count;
            Caption("lbPage", "Page " + (_page + 1) + " / " + PageCount + "   (" + from + "-" + to + " of " + _filtered.Count + ")");
            _f.Items.Item("bFirst").Enabled = _f.Items.Item("bPrev").Enabled = _page > 0;
            _f.Items.Item("bNext").Enabled = _f.Items.Item("bLast").Enabled = _page < PageCount - 1;
        }

        private void GoTo(int page) { _page = page; ShowPage(); }

        // Click on a row: remember the report, enable Open and make the row visibly selected.
        private void Pick(int gridRow)
        {
            var grid = (SAPbouiCOM.Grid)_f.Items.Item("grid").Specific;
            int idx = grid.GetDataTableRowIndex(gridRow);
            if (idx < 0 || idx >= _view.Count) return;
            _sel = _view[idx];
            _f.Items.Item("bOpen").Enabled = true;
            Highlight(grid, gridRow);
        }

        // After a page/search rebuild: if the picked report is on this page, select and colour its row again; otherwise nothing is picked.
        private void RestorePick()
        {
            int row = -1;
            if (_sel != null)
            {
                string code = _sel.Code;
                row = _view.FindIndex(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
                if (row < 0) _sel = null;       // picked report is on another page: Open needs a new pick
            }
            _f.Items.Item("bOpen").Enabled = _sel != null;
            if (row >= 0) Highlight((SAPbouiCOM.Grid)_f.Items.Item("grid").Specific, row);
        }

        // Two layers, each guarded on its own: B1's own row selection, plus a background colour that stays visible when the grid loses focus.
        private void Highlight(SAPbouiCOM.Grid grid, int row)
        {
            try
            {
                if (_hlRow >= 0 && _hlRow != row) grid.CommonSetting.SetRowBackColor(_hlRow + BackColorRowBase, -1);      // -1 = default colour
            }
            catch (Exception ex) { Diag.Log("highlight clear: " + ex.Message); }
            try { grid.Rows.SelectedRows.Add(row); } catch (Exception ex) { Diag.Log("highlight select: " + ex.Message); }
            try { grid.CommonSetting.SetRowBackColor(row + BackColorRowBase, HighlightColor); } catch (Exception ex) { Diag.Log("highlight colour: " + ex.Message); }
            _hlRow = row;
        }

        // ---------------------------------------------------------------- events

        private void OnItem(string formUid, ref SAPbouiCOM.ItemEvent p, out bool bubble)
        {
            bubble = true;
            if (_f == null || formUid != _uid) return;
            try
            {
                if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_CLOSE) { if (!p.BeforeAction) Detach(); return; }
                if (p.BeforeAction) return;

                if (p.EventType == SAPbouiCOM.BoEventTypes.et_FORM_RESIZE) { Layout(); return; }
                if (p.EventType == SAPbouiCOM.BoEventTypes.et_ITEM_PRESSED)
                {
                    switch (p.ItemUID)
                    {
                        case "bSearch": Reload(false); break;
                        case "bRefresh": Reload(true); break;
                        case "bFirst": GoTo(0); break;
                        case "bPrev": GoTo(_page - 1); break;
                        case "bNext": GoTo(_page + 1); break;
                        case "bLast": GoTo(PageCount - 1); break;
                        case "bOpen": OpenSelected(); break;
                        case "bClose": _f.Close(); break;
                        case "bPwd": ReportPasswordForm.Open(_user); break;
                    }
                }
                else if (p.EventType == SAPbouiCOM.BoEventTypes.et_CLICK && p.ItemUID == "grid" && p.Row >= 0) Pick(p.Row);
                else if (p.EventType == SAPbouiCOM.BoEventTypes.et_DOUBLE_CLICK && p.ItemUID == "grid" && p.Row >= 0) { Pick(p.Row); OpenSelected(); }
            }
            catch (Exception ex)
            {
                Diag.Log("ERROR " + ex);
                Bar(ex.Message, SAPbouiCOM.BoStatusBarMessageType.smt_Error);
            }
        }

        private void OpenSelected()
        {
            if (_sel == null) return;
            string msg;
            bool ok = ReportViewerForm.Open(_sel, _exec, _users.Current(), out msg);
            if (!ok) { Bar(msg, SAPbouiCOM.BoStatusBarMessageType.smt_Error); Reload(true); }      // the menu may have changed: rebuild what is offered
        }

        private void Detach()
        {
            Application.SBO_Application.ItemEvent -= OnItem;
            _f = null; _open = null;
        }

        private static void Bar(string text, SAPbouiCOM.BoStatusBarMessageType t)
        {
            Application.SBO_Application.StatusBar.SetText(text, SAPbouiCOM.BoMessageTime.bmt_Short, t);
        }

        private static string Trunc(string s, int n) { s = s ?? ""; return s.Length <= n ? s : s.Substring(0, n - 3) + "..."; }
    }
}
