using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ExitLock
{
    /// <summary>
    /// Pick how traffic leaves (经过住宅: 本机 → 跳板 → 住宅 → 网站, or 只用跳板:
    /// 本机 → 跳板 → 网站), add / remove jump nodes and pick the one in use, keep one or
    /// more residential exits and pick the one in use, and list the other
    /// residential addresses that anti-detect browsers connect to, without editing
    /// YAML and without turning protection off. Save = validate with the core →
    /// back up → write → restart Clash Verge → check it loaded and the internet works,
    /// offering to roll back if it does not.
    /// </summary>
    sealed partial class NodesForm : Form
    {
        const int WaitSeconds = 90;

        readonly TrayApp _app;
        readonly bool _preview;
        readonly string _path;
        ProfileEditor _ed;
        bool _busy;
        // The status line shows the pending changes (so it may be reset to "没有改动。").
        bool _pendingShown;
        readonly List<string> _addedJumps = new List<string>();
        readonly List<string> _addedExits = new List<string>();
        // Subscriptions imported or refreshed here: remembered (SubscriptionSync) once the profile is written.
        readonly List<SubscriptionEntry> _subsPending = new List<SubscriptionEntry>();
        static DateTime _subsRefreshed = DateTime.MinValue;
        bool _subsRefreshing;

        // The exit group as the running core sees it (which residential is in use), read in the background.
        string _liveNow;
        List<string> _liveExits;
        int _liveState, _liveGen; // 0 reading, 1 known, 2 core unreachable
        // While the core is unreachable it is asked again now and then, so the page recovers by itself.
        readonly System.Windows.Forms.Timer _liveRetry = new System.Windows.Forms.Timer { Interval = 4000 };
        readonly System.Windows.Forms.Timer _clipTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        // Results from the background that came before the window handle existed (BeginInvoke
        // cannot run them then); handed over once it is created.
        readonly List<Action> _uiQueue = new List<Action>();
        bool _uiReady, _liveAsking;
        // The jump group likewise (which jump is in use); null when unknown.
        string _liveJumpNow;
        List<string> _liveJumps;
        // 跳板自动切换's group: the jump it uses now; null when unknown or there is none.
        string _liveAutoNow;
        // The jump and the exit-group member picked to use. Like every change they wait for
        // 保存并生效 (after the profile changes, if any, are saved and loaded).
        string _switchJumpAfterSave, _switchExitAfterSave;
        // Jump nodes an earlier dev build put in the exit group one by one, converted on load.
        List<string> _migrated;

        readonly Label _lbInfo, _lbTitle;
        int _left;                        // the column's left edge: centered when the window is wide
        readonly int _cw;                 // the column: the main window's page width, or 640 on its own
        readonly Callout _lbStatus;
        readonly Panel _bottom;
        readonly FlowLayoutPanel _body;
        readonly Control _modeRow, _autoBox;
        readonly ToggleSwitch _tgAuto;    // 跳板自动切换
        readonly ToolTip _tips = new ToolTip();
        // The add boxes of the jump, residential and route cards (shown by 添加 in the card's header),
        // the header buttons, the boxes; and the residential 更换 puts a new address in for (null: 添加).
        readonly Control[] _inputs = new Control[3];
        readonly FlatButton[] _openers = new FlatButton[3];
        string _replaceExit;
        readonly EntryList _lstJumps, _lstExits, _lstRoutes;
        readonly TextBox _tbJump, _tbExit, _tbRoute;
        readonly ToggleSwitch _tgSaver;   // 省流: heavy sites through the jump only
        readonly Control _saverRow;
        readonly Label _lbPath, _lbAfter, _lbRouteHelp, _lbJumpHelp, _lbModeTitle, _lbExitHelp;
        readonly RouteView _routeNow, _routeAfter;
        readonly Section _secJump, _secExit;
        // 直连 is picked (in use, or waiting for 保存并生效): the jumps are the exits themselves,
        // listed as one set, 直连节点; the residentials stay in the profile but are not shown.
        bool _directView;
        readonly StatusLine _hintMode, _hintJump, _hintExit, _hintRoute;
        readonly ChoiceCard _rbVia, _rbOnly;
        readonly FlatButton _btnAddJump, _btnAddExit, _btnAddRoute, _btnSave, _btnUndo, _btnClose, _btnTestJumps, _btnTestExits;

        /// <summary>A 测速 result for one node, shown in its row.</summary>
        sealed class DelayResult
        {
            public Mark Mark;
            public string Text, Tip;
        }

        readonly Dictionary<string, DelayResult> _delays = new Dictionary<string, DelayResult>();
        int _testsRunning;

        public NodesForm(TrayApp app, string profilePath, int column = 0)
        {
            _app = app;
            _preview = app == null;
            _path = profilePath;
            Text = L.T("ExitLock · 管理节点", "ExitLock · Nodes") + (_preview ? L.T("（预览，不写入）", " (preview, nothing is written)") : "");
            Theme.Window(this);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = Ui.Size(704, 900);
            MinimumSize = Ui.Size(600, 480);
            // The body scrolls: on a small or high-DPI screen, fit the window to it instead.
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (Height > wa.Height - Ui.Px(20)) Height = Math.Max(MinimumSize.Height, wa.Height - Ui.Px(20));

            int cw = _cw = column > 0 ? column : Ui.Px(640);
            var header = new Panel { Dock = DockStyle.Top, Height = Ui.Px(78), BackColor = Theme.Rail };
            _lbTitle = new Label { Text = L.T("管理节点", "Nodes"), AutoSize = true, Font = Theme.Title, Location = new Point(Ui.Px(20), Ui.Px(12)) };
            header.Controls.Add(_lbTitle);
            _lbInfo = new WrapLabel
            {
                AutoSize = true, MaximumSize = new Size(cw, 0), ForeColor = Theme.Muted, UseMnemonic = false,
                Location = new Point(Ui.Px(22), Ui.Px(48)),
            };
            header.Controls.Add(_lbInfo);
            // a problem with the profile takes two lines: the header grows with them instead of cutting the second off
            _lbInfo.SizeChanged += (s, e) => header.Height = Math.Max(Ui.Px(78), _lbInfo.Bottom + Ui.Px(10));
            var headerLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };

            _body = new RepaintingFlowPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
                Padding = Ui.Pad(20, 16, 20, 4),
            };

            // 1. the way out: now, after 保存并生效, and the two kinds (through a residential, or the jump alone)
            var mode = new Section(cw, L.T("出口线路", "Exit route"));
            int mw = mode.ContentWidth;
            // Both rows are always there (a note when there is no route to draw): picking a mode
            // or a node changes what they show, never the height of the page.
            _lbPath = Ui.Text(L.T("当前线路", "Current route"), mw, Theme.Muted, Ui.Pad(0, 0, 0, 4));
            _routeNow = new RouteView(mw);
            _lbAfter = Ui.Text(L.T("保存并生效后", "After Save and apply"), mw, Theme.Muted, Ui.Pad(0, 4, 0, 4));
            _routeAfter = new RouteView(mw);
            mode.Add(_lbPath, _routeNow, _lbAfter, _routeAfter);
            _lbModeTitle = Ui.Text(L.T("出口方式", "Exit mode"), mw, Theme.Text, Ui.Pad(0, 10, 0, 6), Theme.Strong);
            mode.Add(_lbModeTitle);
            int half = (mw - Ui.Px(10)) / 2;
            _rbVia = Choice(L.T("链式代理", "Chained"), L.T("本机 → 跳板 → 住宅 → 网站\n对外显示住宅 IP", "PC → Jump → Residential → Site\nSites see the residential IP"), half, (s, e) => UseMode(false, true));
            _rbOnly = Choice(L.T("直连", "Direct"), L.T("本机 → 节点 → 网站\n不经过住宅，对外显示节点 IP", "PC → Node → Site\nNo residential: sites see the node's IP"), half, (s, e) => UseMode(true, true));
            _rbVia.Margin = Ui.Pad(0, 0, 10, 4);
            _rbOnly.Margin = Ui.Pad(0, 0, 0, 4);
            _modeRow = Row(_rbVia, _rbOnly);
            mode.Add(_modeRow);
            // 省流: video and download sites through the jump alone (chained only; the text never changes, so nothing moves)
            _tgSaver = new ToggleSwitch();
            _tgSaver.Click += (s, e) => ToggleSaver();
            _saverRow = SwitchRow(mw, L.T("省流", "Save traffic"),
                L.T("视频和下载网站（YouTube、Netflix、Steam 等）只经过跳板，看到的是跳板的 IP；AI 服务等其他网站仍经过住宅。仅链式代理可用。",
                    "Video and download sites (YouTube, Netflix, Steam and the like) go through the jump only and see its IP; AI services and other sites still go through the residential. Chained only."),
                _tgSaver);
            mode.Add(_saverRow);
            _hintMode = Hint(mw, false);
            mode.Add(_hintMode);
            _body.Controls.Add(mode);

            // 2. jumps (chain mode), or the way to switch to chain (direct mode). The row under the
            // mouse shows its buttons (使用, 删除); rows are dragged into the order 自动切换 tries them in.
            Theme.Tips(_tips);
            _tgAuto = new ToggleSwitch();
            _tgAuto.Click += (s, e) => ToggleAuto();
            _autoBox = Labeled(L.T("自动切换", "Auto switch"), _tgAuto);
            _btnTestJumps = Btn(L.T("测速", "Test speed"), (s, e) => TestDelays(true), ButtonKind.Secondary, Theme.GlyphSpeed);
            _openers[0] = Opener(0);
            var jump = _secJump = new Section(cw, L.T("跳板节点", "Jump nodes"), null, _autoBox, _btnTestJumps, _openers[0]);
            int jw = jump.ContentWidth;
            _lbJumpHelp = Ui.Text("", jw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            jump.Add(_lbJumpHelp);
            _lstJumps = List(jw, 3, L.T("尚未添加跳板", "No jumps yet"));
            jump.Add(_lstJumps);
            _btnAddJump = Btn(L.T("添加", "Add"), (s, e) => AddJump(), ButtonKind.Primary, Theme.GlyphAdd);
            _btnAddJump.MinimumSize = new Size(Ui.Px(130), 0);
            _tbJump = Input(jump, L.T("hysteria2://、vless:// 等分享链接，或 https:// 订阅地址", "hysteria2://, vless:// … link or https:// subscription"), out _inputs[0], _btnAddJump);
            _hintJump = Hint(jw);
            jump.Add(_hintJump);
            _body.Controls.Add(jump);

            // 3. residential exits (through the jump); one in use
            _btnTestExits = Btn(L.T("测速", "Test speed"), (s, e) => TestDelays(false), ButtonKind.Secondary, Theme.GlyphSpeed);
            _openers[1] = Opener(1);
            var exit = _secExit = new Section(cw, L.T("住宅出口", "Residential exits"), null, _btnTestExits, _openers[1]);
            int xw = exit.ContentWidth;
            // one line in both modes (in 直连 the card stays, so the page does not jump when switching)
            _lbExitHelp = Ui.Text("", xw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            exit.Add(_lbExitHelp);
            _lstExits = List(xw, 3, L.T("尚未添加住宅出口", "No residential exits yet"));
            exit.Add(_lstExits);
            // 添加, or 更换 of a row: the same box ("更换" fits the button too)
            _btnAddExit = Btn(L.T("更换", "Replace"), (s, e) => { if (_replaceExit != null) ReplaceExit(); else AddExit(); }, ButtonKind.Primary, Theme.GlyphSwitch);
            _btnAddExit.MinimumSize = new Size(Math.Max(Ui.Px(130), _btnAddExit.Width), 0);
            _btnAddExit.Text = L.T("添加", "Add");
            _btnAddExit.Glyph = Theme.GlyphAdd;
            _tbExit = Input(exit, L.T("host:端口:用户名:密码，或 socks5:// / http:// 链接", "host:port:username:password, or a socks5:// or http:// link"), out _inputs[1], _btnAddExit);
            _hintExit = Hint(xw);
            exit.Add(_hintExit);
            _body.Controls.Add(exit);

            // 4. routes
            _openers[2] = Opener(2);
            var routes = new Section(cw, L.T("指纹浏览器用的住宅", "Residentials used by antidetect browsers"), null, _openers[2]);
            int rw = routes.ContentWidth;
            _lbRouteHelp = Ui.Text("", rw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            routes.Add(_lbRouteHelp);
            _lstRoutes = List(rw, 2, L.T("无", "None"));
            routes.Add(_lstRoutes);
            _btnAddRoute = Btn(L.T("添加", "Add"), (s, e) => AddRoute(), ButtonKind.Primary, Theme.GlyphAdd);
            _btnAddRoute.MinimumSize = new Size(Ui.Px(130), 0);
            _tbRoute = Input(routes, L.T("住宅的 IP 或域名，例如 203.0.113.7 或 res.example.com", "The residential's IP or domain, e.g. 203.0.113.7 or res.example.com"), out _inputs[2], _btnAddRoute);
            _hintRoute = Hint(rw);
            routes.Add(_hintRoute);
            _body.Controls.Add(routes);
            // The body's scroll range leaves its own padding out (a FlowLayoutPanel's): scrolled to
            // the end, the last card's bottom edge stayed under the bar. This room puts it back.
            _body.Controls.Add(new Panel { Width = 1, Height = Ui.Px(16) + Ui.Px(4), Margin = Padding.Empty });

            // bottom: what 保存并生效 will do (or the result), and the buttons
            _bottom = new Panel { Dock = DockStyle.Bottom, Height = Ui.Px(120), BackColor = Theme.Rail };
            _bottom.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border });
            _lbStatus = new Callout(cw) { Margin = Padding.Empty, MinLines = 2 }; // two lines kept: the bar does not grow with a pick
            _btnClose = Btn(L.T("关闭", "Close"), (s, e) => Close(), ButtonKind.Ghost);
            _btnSave = Btn(L.T("保存并生效", "Save and apply"), (s, e) => Save(), ButtonKind.Primary, Theme.GlyphSave);
            _btnUndo = Btn(L.T("撤销改动", "Undo changes"), (s, e) => Undo(), ButtonKind.Secondary, Theme.GlyphUndo);
            _bottom.Controls.Add(_lbStatus);
            _bottom.Controls.Add(_btnClose);
            _bottom.Controls.Add(_btnSave);
            _bottom.Controls.Add(_btnUndo);
            _bottom.Resize += (s, e) => LayoutBottom();
            _lbStatus.SizeChanged += (s, e) => LayoutBottom();

            Controls.Add(_body);
            Controls.Add(headerLine);
            Controls.Add(header);
            Controls.Add(_bottom);

            _tbJump.TextChanged += (s, e) => PreviewJump();
            _tbExit.TextChanged += (s, e) => PreviewExit();
            _tbRoute.TextChanged += (s, e) => PreviewRoute();
            _tbJump.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddJump(); } else if (e.KeyCode == Keys.Escape && _ed != null && _ed.Chain) { e.SuppressKeyPress = true; ShowInput(0, false); } };
            _tbExit.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _btnAddExit.PerformClick(); } else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; ShowInput(1, false); } };
            _tbRoute.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddRoute(); } else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; ShowInput(2, false); } };
            _lstJumps.SelectedIndexChanged += (s, e) => UpdateButtons();
            _lstExits.SelectedIndexChanged += (s, e) => UpdateButtons();
            _lstRoutes.SelectedIndexChanged += (s, e) => UpdateButtons();
            _lstJumps.ActionClick += (i, id) => { if (id == "use") UseJump(); else if (id == "remove") RemoveJump(); };
            _lstExits.ActionClick += (i, id) => { if (id == "use") UseExit(); else if (id == "replace") OpenReplace(); else if (id == "remove") RemoveExit(); };
            _lstRoutes.ActionClick += (i, id) => { if (id == "remove") RemoveRoute(); };
            _lstJumps.RowDoubleClick += i => UseJump();
            _lstExits.RowDoubleClick += i => UseExit();
            _lstJumps.Reordered += MoveJump;
            _lstJumps.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveJump(); else if (e.KeyCode == Keys.Enter) UseJump(); };
            _lstExits.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveExit(); else if (e.KeyCode == Keys.Enter) UseExit(); };
            _lstRoutes.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveRoute(); };
            _clipTimer.Tick += (s, e) => CheckClipboard();
            _clipTimer.Start();
            _liveRetry.Tick += (s, e) =>
            {
                // Not while saving: that flow asks the core itself and reloads at the end.
                if (_liveState == 2 && !_busy && !_liveAsking && !IsDisposed) QueryLive(true);
                else if (_liveState != 2) _liveRetry.Stop();
            };

            // the add boxes open with 添加 (the jump box stays open while there is no jump: Render)
            foreach (Control c in _inputs) c.Visible = false;
            Reload();
            Center();
            LayoutBottom();
        }

        // ------------------------------------------------------------ layout helpers

        int ColumnWidth { get { return _cw; } }

        /// <summary>The column width this page was built for.</summary>
        public int Column { get { return _cw; } }

        /// <summary>
        /// Nothing would be lost by building the page again for another width: no unsaved
        /// change, nothing running, nothing typed in the boxes.
        /// </summary>
        public bool CanRebuild
        {
            get
            {
                return !_busy && !Pending && _testsRunning == 0 &&
                       _tbJump.Text.Length == 0 && _tbExit.Text.Length == 0 && _tbRoute.Text.Length == 0;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Center();
        }

        /// <summary>
        /// In a wide window (maximized, or inside the main window) the cards, the title over
        /// them and the bar under them line up in one column in the middle.
        /// </summary>
        void Center()
        {
            if (_body == null || _lbTitle == null) return;
            int pad = Ui.Px(20);
            int left = Math.Max(pad, (ClientSize.Width - ColumnWidth - SystemInformation.VerticalScrollBarWidth) / 2);
            if (left == _left) return;
            _left = left;
            _body.Padding = new Padding(left, Ui.Px(16), pad, Ui.Px(4));
            _lbTitle.Left = left;
            _lbInfo.Left = left + Ui.Px(2);
            LayoutBottom();
        }

        /// <summary>The status box over the buttons; the bottom bar grows with it.</summary>
        void LayoutBottom()
        {
            if (_bottom == null || _btnSave == null) return;
            int pad = Ui.Px(20);
            int left = Math.Max(pad, _left);
            int w = Math.Max(Ui.Px(200), Math.Min(ColumnWidth, _bottom.ClientSize.Width - left - pad));
            int gap = Ui.Px(10);
            int buttons = _btnUndo.Width + gap + _btnSave.Width + gap + _btnClose.Width;
            int beside = w - buttons - Ui.Px(20);
            int y, h;
            if (beside >= Ui.Px(380))
            {
                // wide: the status box with the buttons beside it, one row
                if (_lbStatus.Width != beside) _lbStatus.Width = beside;
                _lbStatus.Location = new Point(left, Ui.Px(14));
                y = _lbStatus.Top + (_lbStatus.Height - _btnSave.Height) / 2;
                h = _lbStatus.Bottom + Ui.Px(14);
            }
            else
            {
                // narrow: the buttons under it
                if (_lbStatus.Width != w) _lbStatus.Width = w;
                _lbStatus.Location = new Point(left, Ui.Px(14));
                y = _lbStatus.Bottom + Ui.Px(12);
                h = y + _btnSave.Height + Ui.Px(14);
            }
            _btnClose.Location = new Point(left + w - _btnClose.Width, y);
            _btnSave.Location = new Point(_btnClose.Left - gap - _btnSave.Width, y);
            _btnUndo.Location = new Point(_btnSave.Left - gap - _btnUndo.Width, y);
            if (_bottom.Height != h) _bottom.Height = h;
        }

        static ChoiceCard Choice(string title, string desc, int width, EventHandler click)
        {
            var c = new ChoiceCard(title, desc, width);
            c.Click += click;
            return c;
        }

        /// <summary>A shown one-line result under a section, or nothing.</summary>
        /// <summary>A one-line result under a section; with <paramref name="keepRoom"/> its line stays free while empty, so the sections under it do not move.</summary>
        static StatusLine Hint(int width, bool keepRoom = true)
        {
            var l = new StatusLine(width) { Margin = Ui.Pad(0, 6, 0, 0) };
            if (keepRoom) { l.AutoHide = false; l.MinHeight = l.LineHeight; }
            l.Set(null, "");
            return l;
        }

        EntryList List(int width, int rows, string empty)
        {
            var l = new EntryList(width, rows) { EmptyText = empty, Margin = Ui.Pad(0, 0, 0, 8) };
            l.Describe = Describe;
            return l;
        }

        EntryRow Describe(object o)
        {
            var j = o as JumpEntry;
            if (j != null)
            {
                var acts = new List<RowAction>();
                if (CanUseJump(j)) acts.Add(new RowAction("use", Theme.GlyphCheck, L.T("使用", "Use")));
                if (CanRemoveJump(j)) acts.Add(new RowAction("remove", Theme.GlyphDelete, L.T("删除", "Delete"), true));
                return WithDelay(new EntryRow
                {
                    Title = j.Name,
                    Detail = !j.IsProxy ? L.T("代理组", "A group") : j.Type + " · " + j.Server + ":" + j.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Badge = j.InUse ? L.T("使用中", "In use") : j.Pending ? L.T("保存后使用", "After saving") : null,
                    BadgeMark = j.InUse ? Mark.Ok : Mark.Info,
                    Actions = acts,
                    Draggable = JumpsEditable && !_directView && _lstJumps.Items.Count > 1,
                }, j.Name);
            }
            var x = o as ExitEntry;
            if (x != null)
            {
                bool ok = !_busy && _ed != null && _ed.Problem == null;
                var acts = new List<RowAction>();
                if (ok && AfterExit != x.Name) acts.Add(new RowAction("use", Theme.GlyphCheck, L.T("使用", "Use")));
                if (ok) acts.Add(new RowAction("replace", Theme.GlyphSwitch, L.T("更换地址", "Replace the address")));
                if (ok && (_ed.Exits.Count > 1 || _ed.JumpOnlyOption)) acts.Add(new RowAction("remove", Theme.GlyphDelete, L.T("删除", "Delete"), true));
                return WithDelay(new EntryRow
                {
                    Title = x.Name,
                    Detail = L.T("住宅 ", "Residential ") + x.Kind + " · " + x.Host + ":" + x.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                             (x.User.Length > 0 ? L.T(" · 账号 ", " · user ") + x.User : L.T(" · 无账号", " · no user")),
                    Badge = x.InUse ? L.T("使用中", "In use") : x.Pending ? L.T("保存后使用", "After saving") : null,
                    BadgeMark = x.InUse ? Mark.Ok : Mark.Info,
                    Actions = acts,
                }, x.Name);
            }
            var r = o as RouteEntry;
            if (r != null)
                return new EntryRow
                {
                    Title = r.Host, Detail = r.IsExit ? L.T("住宅出口的地址", "A residential exit's address") : L.T("经跳板连接", "Goes through the jump to reach it"),
                    Badge = r.IsExit ? L.T("出口", "Exit") : null, BadgeMark = Mark.None,
                    Actions = !_busy && !r.IsExit ? new List<RowAction> { new RowAction("remove", Theme.GlyphDelete, L.T("删除", "Delete"), true) } : null,
                };
            return null;
        }

        /// <summary>The real jump nodes of the jump group (not the dead node, not 自动切换).</summary>
        int RealJumps { get { return _ed == null ? 0 : _ed.Jumps.Count(x => x.IsProxy && !x.Dead && !x.Auto); } }

        /// <summary>Jumps can be picked, added, removed and moved now.</summary>
        bool JumpsEditable { get { return !_busy && _ed != null && _ed.Problem == null && _ed.Chain && _ed.JumpProblem == null; } }

        /// <summary>The jump-group member in use after 保存并生效 (the pick, else the one in use; null when unknown).</summary>
        string AfterJump { get { return _switchJumpAfterSave ?? (_liveState == 1 ? _liveJumpNow : null); } }

        /// <summary>The exit-group member in use after 保存并生效 (the pick, else the one in use; null when unknown).</summary>
        string AfterExit { get { return _switchExitAfterSave ?? (_liveState == 1 ? _liveNow : null); } }

        /// <summary>跳板自动切换 is used after 保存并生效.</summary>
        bool AutoAfter { get { return _ed != null && _ed.AutoJumpGroup != null && AfterJump == _ed.AutoJumpGroup; } }

        /// <summary>跳板自动切换 is in use now.</summary>
        bool AutoLive { get { return _liveState == 1 && _ed != null && _ed.AutoJumpGroup != null && _liveJumpNow == _ed.AutoJumpGroup; } }

        bool CanUseJump(JumpEntry j) { return JumpsEditable && j != null && !j.Dead && !j.Auto && AfterJump != j.Name; }

        bool CanRemoveJump(JumpEntry j) { return JumpsEditable && j != null && !j.Dead && !j.Auto && _ed.JumpOrder.Count > 1; }

        EntryRow WithDelay(EntryRow row, string name)
        {
            DelayResult d;
            if (_delays.TryGetValue(name, out d)) { row.Note = d.Text; row.NoteMark = d.Mark; row.NoteTip = d.Tip; }
            return row;
        }

        /// <summary>
        /// 测速: the latency through each jump, or through each residential (by way of the
        /// jump in use), asked of the running core. It only measures: nothing is selected,
        /// so the way out in use stays as it is.
        /// </summary>
        void TestDelays(bool jumps)
        {
            if (_ed == null || _ed.Problem != null) return;
            StatusLine hint = jumps ? _hintJump : _hintExit;
            if (_preview) { SetHint(hint, null, L.T("预览模式不测速。", "No speed tests in preview mode.")); return; }
            if (_liveState == 0) { SetHint(hint, null, L.T("正在读取当前线路，请稍后再测速。", "Reading the current route; test speed in a moment.")); return; }
            if (_liveState != 1) { SetHint(hint, false, L.T("无法连接内核，暂时无法测速", "Cannot reach the core, so speed tests cannot run")); return; }
            List<string> names = jumps ? _ed.Jumps.Where(j => !j.Dead && j.IsProxy).Select(j => j.Name).ToList()
                                       : _ed.Exits.Select(x => x.Name).ToList();
            List<string> live = jumps ? _liveJumps : _liveExits;
            int started = 0;
            foreach (string name in names)
            {
                if (live == null || !live.Contains(name))
                {
                    _delays[name] = new DelayResult { Mark = Mark.None, Text = L.T("保存后可测速", "Save first to test") };
                    continue;
                }
                _delays[name] = new DelayResult { Mark = Mark.Wait, Text = L.T("测速中…", "Testing…") };
                started++;
                _testsRunning++;
                string n = name;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string why;
                    int? ms = Verge.Delay(n, out why);
                    OnUi(() =>
                    {
                        _delays[n] = ms.HasValue
                            ? new DelayResult { Mark = ms.Value < 500 ? Mark.Ok : Mark.Warn, Text = ms.Value + " ms" }
                            : new DelayResult { Mark = Mark.Fail, Text = L.T("不可用", "Down"), Tip = L.T("测速未通过：", "Speed test failed: ") + why };
                        _testsRunning--;
                        _lstJumps.Invalidate();
                        _lstExits.Invalidate();
                        UpdateButtons();
                    });
                });
            }
            SetHint(hint, null, started == 0 ? L.T("没有可测速的节点（新添加的节点需先保存）", "No node to test (new ones need saving first)") : "");
            _lstJumps.Invalidate();
            _lstExits.Invalidate();
            UpdateButtons();
        }

        /// <summary>A text box with its buttons on the right, filling the section width.</summary>
        static TextBox Input(Section s, string placeholder, params FlatButton[] buttons)
        {
            Control row;
            return Input(s, placeholder, out row, buttons);
        }

        /// <summary>The same, and the row they are in.</summary>
        static TextBox Input(Section s, string placeholder, out Control row, params FlatButton[] buttons)
        {
            int bw = 0;
            foreach (FlatButton b in buttons) bw += b.Width + Ui.Px(8);
            var box = new InputBox(s.ContentWidth - bw, placeholder) { Margin = Padding.Empty };
            var r = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 2) };
            r.Controls.Add(box);
            foreach (FlatButton b in buttons) { b.Margin = Ui.Pad(8, 1, 0, 0); r.Controls.Add(b); }
            s.Add(r);
            row = r;
            return box.Box;
        }

        /// <summary>A label with a switch after it, for a card's header.</summary>
        static Control Labeled(string text, ToggleSwitch toggle)
        {
            var l = new Label { Text = text, AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, UseMnemonic = false };
            int h = Ui.Px(32);
            var p = new Panel { Height = h };
            p.Controls.Add(l);
            p.Controls.Add(toggle);
            Size ls = l.PreferredSize;
            l.Location = new Point(0, (h - ls.Height) / 2);
            toggle.Location = new Point(ls.Width + Ui.Px(8), (h - toggle.Height) / 2);
            p.Width = toggle.Right + Ui.Px(8);
            l.Click += (s, e) => { if (toggle.Enabled) toggle.Focus(); };
            return p;
        }

        /// <summary>The 添加 button in a card's header: shows the card's box, or (取消) hides it.</summary>
        FlatButton Opener(int k)
        {
            var b = Btn(L.T("取消", "Cancel"), (s, e) =>
            {
                bool open = _openers[k].Glyph == Theme.GlyphCancel;
                if (!open && k == 1) _replaceExit = null;
                ShowInput(k, !open);
            }, ButtonKind.Secondary, Theme.GlyphCancel);
            b.MinimumSize = new Size(b.Width, 0); // as wide as 取消 and 添加 both: the header does not move
            b.Text = L.T("添加", "Add");
            b.Glyph = Theme.GlyphAdd;
            return b;
        }

        /// <summary>
        /// Shows or hides the box of card <paramref name="k"/> (0 jumps, 1 residentials, 2 routes).
        /// Hidden, it is emptied; the residential box goes back to 添加 (from 更换).
        /// </summary>
        void ShowInput(int k, bool show)
        {
            Control row = _inputs[k];
            if (row == null) return;
            bool always = k == 0 && _ed != null && _ed.Problem == null && !_ed.Chain; // 只用住宅: the box is how a jump comes in
            if (!show && !always)
            {
                TextBox box = k == 0 ? _tbJump : k == 1 ? _tbExit : _tbRoute;
                if (box.Text.Length > 0) box.Clear();
                if (k == 1) _replaceExit = null;
                SetHint(k == 0 ? _hintJump : k == 1 ? _hintExit : _hintRoute, null, "");
            }
            if (k == 1 && show && _replaceExit == null) { _btnAddExit.Text = L.T("添加", "Add"); _btnAddExit.Glyph = Theme.GlyphAdd; }
            row.Visible = show || always;
            _openers[k].Text = show ? L.T("取消", "Cancel") : L.T("添加", "Add");
            _openers[k].Glyph = show ? Theme.GlyphCancel : Theme.GlyphAdd;
            _body.PerformLayout();
            _body.Invalidate(true);
            if (show)
            {
                _body.ScrollControlIntoView(row);
                (k == 0 ? _tbJump : k == 1 ? _tbExit : _tbRoute).Focus();
            }
        }

        static FlatButton Btn(string text, EventHandler click, ButtonKind kind = ButtonKind.Secondary, char glyph = '\0')
        {
            var b = new FlatButton(text, kind, glyph);
            b.Click += click;
            return b;
        }

        static FlowLayoutPanel Row(params Control[] cs)
        {
            var r = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 2) };
            foreach (Control c in cs) r.Controls.Add(c);
            return r;
        }

        /// <summary>Shows a one-line result under a section; an empty one takes no room.</summary>
        void SetHint(StatusLine l, bool? ok, string text)
        {
            l.Set(ok, text);
            // The sections below move; repaint so no stale copy stays on screen.
            _body.PerformLayout();
            _body.Invalidate(true);
        }

        // ------------------------------------------------------------ state

        void Reload()
        {
            _addedJumps.Clear();
            _addedExits.Clear();
            _subsPending.Clear();
            _delays.Clear(); // after a save the route (and so every latency) may differ
            _switchJumpAfterSave = _switchExitAfterSave = null;
            _migrated = null;
            try { _ed = ProfileEditor.Load(_path); }
            catch (Exception e)
            {
                _ed = null;
                _lbInfo.Text = L.T("无法读取配置文件：", "Cannot read the profile: ") + e.Message;
            }
            SetHint(_hintMode, null, "");
            // An earlier dev build listed jump nodes in the exit group one by one: convert to the
            // jump group (pending, saved with 保存并生效). QueryLive keeps the one in use.
            if (_ed != null && _ed.Problem == null && _ed.Chain && _ed.JumpProblem == null && _ed.LegacyJumpExits.Count > 0)
            {
                var legacy = new List<string>(_ed.LegacyJumpExits);
                try
                {
                    _ed.AddJumpOnlyOption();
                    _migrated = legacy;
                    SetHint(_hintMode, true, L.T("配置为旧测试版的写法，已自动修正，点击「保存并生效」后写入配置", "The profile was written by a previous test build and has been fixed for you; click Save and apply to write it"));
                }
                catch (Exception e) { SetHint(_hintMode, false, e.Message); }
            }
            // A profile made before the templates had UDP rules: UDP to overseas sites (QUIC, WebRTC)
            // leaves DIRECT with the real IP. Add the rules the same way (pending, listed in the
            // status below, saved with 保存并生效).
            if (_ed != null && _ed.Problem == null && _ed.UdpGuardMissing)
            {
                try { _ed.AddUdpGuard(); }
                catch (Exception e) { App.Log("udp guard: " + e.Message); }
            }
            // A profile made before the templates had a sniffer block: add it the same way (pending).
            if (_ed != null && _ed.Problem == null && _ed.SnifferMissing)
            {
                try { _ed.AddSniffer(); }
                catch (Exception e) { App.Log("sniffer: " + e.Message); }
            }
            // AI 闸门 is on but a service's rules go straight to the exit group, or it has none yet: add
            // the groups it switches (pending too; the services keep going through the same exit until it acts).
            if (_ed != null && _ed.Problem == null && AiGate.Enabled && _ed.AiGateMissing)
            {
                try { _ed.AddAiGates(); }
                catch (Exception e) { App.Log("ai gate groups: " + e.Message); }
            }
            // A profile saved before the subscription rules (or with other subscriptions): their hosts
            // through the jump only (pending too, saved with 保存并生效).
            SyncSubscriptionRoutes();
            SetHint(_hintJump, null, "");
            SetHint(_hintExit, null, "");
            SetHint(_hintRoute, null, "");
            Render();
            QueryLive();
            RefreshSubscriptions();
        }

        /// <summary>
        /// The subscription addresses (the ones a jump in the profile came from, saved or imported now)
        /// through the jump group alone, not the residential: the rules in the profile follow them
        /// (pending, saved with 保存并生效). At the start, and again right before saving.
        /// </summary>
        void SyncSubscriptionRoutes()
        {
            if (_preview || _ed == null || _ed.Problem != null) return;
            try { _ed.SetSubscriptionRoutes(SubscriptionSync.Hosts(SubscriptionSync.Read(), _subsPending, _ed)); }
            catch (Exception e) { App.Log("subscription routes: " + e.Message); }
        }

        /// <summary>
        /// 订阅更新: the subscriptions the jumps came from are downloaded again (not more than once every
        /// 10 minutes), and a jump whose settings changed there is updated, one the subscription dropped
        /// is removed: pending, listed in the status, saved with 保存并生效.
        /// </summary>
        void RefreshSubscriptions()
        {
            if (_preview || _subsRefreshing || _ed == null || _ed.Problem != null || !_ed.Chain || _ed.JumpProblem != null) return;
            if ((DateTime.Now - _subsRefreshed).TotalMinutes < 10) return;
            List<SubscriptionEntry> subs = SubscriptionSync.Read();
            SubscriptionSync.Prune(subs, _ed);
            subs = subs.Where(s => s.Nodes.Count > 0).ToList();
            if (subs.Count == 0) return;
            _subsRefreshing = true;
            _subsRefreshed = DateTime.Now;
            ProfileEditor ed = _ed;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var fetched = new Dictionary<SubscriptionEntry, List<JumpNode>>();
                var failed = new List<string>();
                foreach (SubscriptionEntry s in subs)
                {
                    try
                    {
                        int unknown;
                        List<JumpNode> nodes = Subscription.Parse(Subscription.Fetch(s.Url), out unknown);
                        // an empty answer (an expired token, a provider's error page) removes nothing
                        if (nodes.Count > 0) fetched[s] = nodes; else failed.Add(s.Host);
                    }
                    catch (Exception e) { failed.Add(s.Host); App.Log("subscription refresh " + s.Host + ": " + e.Message); }
                }
                if (IsDisposed) return;
                try { BeginInvoke((Action)(() => AfterRefresh(ed, fetched, failed))); } catch (InvalidOperationException) { }
            });
        }

        void AfterRefresh(ProfileEditor ed, Dictionary<SubscriptionEntry, List<JumpNode>> fetched, List<string> failed)
        {
            _subsRefreshing = false;
            if (ed != _ed || _ed.Problem != null) return; // reloaded meanwhile: the next open checks again
            int updated = 0, removed = 0;
            var gone = new List<string>();
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            foreach (KeyValuePair<SubscriptionEntry, List<JumpNode>> f in fetched)
            {
                try
                {
                    SyncResult r = SubscriptionSync.Sync(_ed, f.Key, f.Value);
                    updated += r.Updated; removed += r.Removed; gone.AddRange(r.Gone);
                    f.Key.Checked = stamp;
                    SubscriptionSync.Merge(_subsPending, new[] { f.Key });
                }
                catch (Exception e) { App.Log("subscription sync " + f.Key.Host + ": " + e.Message); failed.Add(f.Key.Host); }
            }
            if (updated + removed > 0)
                SetHint(_hintJump, true, L.T("订阅已更新：", "Subscriptions refreshed: ") +
                    (updated > 0 ? L.T(updated + " 个跳板的设置有变化", updated + (updated == 1 ? " jump changed" : " jumps changed")) : "") +
                    (updated > 0 && removed > 0 ? L.T("，", ", ") : "") +
                    (removed > 0 ? L.T(removed + " 个已不在订阅中、将删除", removed + (removed == 1 ? " is no longer in it and goes" : " are no longer in it and go")) : "") +
                    L.T("。点击「保存并生效」写入。", ". Click Save and apply to write it."));
            else if (gone.Count > 0)
                SetHint(_hintJump, false, L.T("「", "\"") + string.Join(L.T("」「", "\", \""), gone) + L.T("」在订阅中找不到，暂时保留（订阅可能出错，或这是最后一个跳板）", "\" not found in the subscription, kept for now (the subscription may be wrong, or it is the last jump)"));
            else if (failed.Count > 0)
                SetHint(_hintJump, false, L.T("无法更新订阅 ", "Could not refresh the subscription at ") + string.Join(L.T("、", ", "), failed.Distinct()) + L.T("，跳板保持不变", "; the jumps stay as they are"));
            else if (fetched.Count > 0)
            {
                // nothing changed: remember when it was checked, so the tray does not ask again today
                try
                {
                    List<SubscriptionEntry> all = SubscriptionSync.Read();
                    SubscriptionSync.Merge(all, fetched.Keys);
                    SubscriptionSync.Write(all);
                }
                catch (Exception e) { App.Log("subscriptions: " + e.Message); }
            }
            Render();
        }

        /// <summary>
        /// Asks the running core which residential and which jump are in use, then re-renders.
        /// <paramref name="retry"/>: asked again while the core is unreachable; the page keeps
        /// saying so until the core answers, and nothing is drawn when it still does not.
        /// </summary>
        void QueryLive(bool retry = false)
        {
            if (_preview || _ed == null || _ed.Problem != null) return;
            string group = _ed.ExitGroup;
            string jumpGroup = _ed.Chain && _ed.JumpProblem == null ? _ed.JumpGroup : null;
            string autoGroup = jumpGroup != null ? _ed.AutoJumpGroup : null;
            int gen = ++_liveGen;
            if (!retry) _liveState = 0;
            _liveAsking = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> all, jumps = null;
                string now = Verge.GroupNow(group, out all);
                string jumpNow = jumpGroup != null && all != null ? Verge.GroupNow(jumpGroup, out jumps) : null;
                List<string> autoAll;
                string autoNow = autoGroup != null && jumps != null && jumps.Contains(autoGroup) ? Verge.GroupNow(autoGroup, out autoAll) : null;
                OnUi(() =>
                {
                    if (gen != _liveGen) return;
                    _liveAsking = false;
                    if (all == null) _liveRetry.Start();
                    else _liveRetry.Stop();
                    if (retry && all == null && _liveState == 2) return;
                    _liveNow = now;
                    _liveExits = all;
                    _liveJumpNow = jumps != null ? jumpNow : null;
                    _liveJumps = jumps;
                    _liveAutoNow = autoNow;
                    _liveState = all != null ? 1 : 2;
                    // Converted from the old layout while a jump node is in use directly:
                    // after the save, select that jump in the jump group and 只用跳板.
                    if (_migrated != null && now != null && _migrated.Contains(now) && _switchExitAfterSave == null && _ed.Dirty)
                    {
                        _switchExitAfterSave = _ed.JumpGroup;
                        if (jumpNow != now) _switchJumpAfterSave = now;
                    }
                    // A pick the core already uses is nothing to do.
                    if (now != null && _switchExitAfterSave == now) _switchExitAfterSave = null;
                    if (_liveJumpNow != null && _switchJumpAfterSave == _liveJumpNow) _switchJumpAfterSave = null;
                    Render();
                });
            });
        }

        /// <summary>True when the exit-group member is the jump alone (the jump group, or an old-style jump node).</summary>
        bool IsJumpOnly(string member)
        {
            return member != null && _ed != null && _ed.Chain && (member == _ed.JumpGroup || _ed.Jumps.Any(j => j.Name == member));
        }

        /// <summary>An exit-group member for messages.</summary>
        string ExitLabel(string name)
        {
            return IsJumpOnly(name) ? L.T("「直连」", "\"Direct\"") : L.T("住宅「", "residential \"") + name + L.T("」", "\"");
        }

        /// <summary>A jump or exit picked, waiting for 保存并生效.</summary>
        bool PendingSwitch { get { return _switchJumpAfterSave != null || _switchExitAfterSave != null; } }

        /// <summary>Anything for 保存并生效 to do.</summary>
        bool Pending { get { return _ed != null && (_ed.Dirty || PendingSwitch); } }

        /// <summary>What 保存并生效 will do, one line each.</summary>
        List<string> PendingItems()
        {
            var items = _ed != null ? new List<string>(_ed.Changes) : new List<string>();
            // (turning 自动切换 on when it was just added is that one change)
            if (_switchJumpAfterSave != null && !(_switchJumpAfterSave == _ed.AutoJumpGroup && _ed.AutoJumpAddedNow))
                items.Add(SwitchJumpText(_switchJumpAfterSave));
            if (_switchExitAfterSave != null) items.Add(L.T("切换到", "Switch to ") + ExitLabel(_switchExitAfterSave));
            return items;
        }

        /// <summary>
        /// The pending changes for the status box, in at most two lines (the box keeps that
        /// height): as many as fit, then how many more.
        /// </summary>
        string PendingText()
        {
            List<string> items = PendingItems();
            string head = L.T("待保存的改动：", "Not saved yet: ");
            for (int n = items.Count; n >= 1; n--)
            {
                string t = head + string.Join(L.T("；", "; "), items.Take(n)) +
                           (n < items.Count ? L.T(" 等 " + items.Count + " 项", " and " + (items.Count - n) + " more") : "");
                if (n == 1 || _lbStatus.Fits(t, 2)) return t;
            }
            return head + L.T(items.Count + " 项", items.Count + " changes");
        }

        /// <summary>The result of 保存并生效: what it did, on one line, or one line each.</summary>
        static string Applied(List<string> items)
        {
            if (items.Count == 0) return L.T("已生效", "Applied");
            if (items.Count == 1) return L.T("已生效：", "Applied: ") + items[0];
            return L.T("已生效：\n• ", "Applied:\n• ") + string.Join("\n• ", items);
        }

        /// <summary>A way out as a path: through <paramref name="jump"/> (null: unknown) to the exit-group member.</summary>
        string Route(string exit, string jump)
        {
            string j = jump != null ? L.T("跳板「", "jump \"") + AutoName(jump) + L.T("」", "\"") : L.T("跳板", "Jump");
            if (!_ed.Chain) return L.T("本机 → 住宅「", "PC → residential \"") + exit + L.T("」 → 网站", "\" → site");
            if (exit == _ed.JumpGroup) return L.T("本机 → ", "PC → ") + (jump != null ? L.T("节点「", "node \"") + jump + L.T("」", "\"") : L.T("节点", "Node")) + L.T(" → 网站", " → site");
            if (IsJumpOnly(exit)) return L.T("本机 → 节点「", "PC → node \"") + exit + L.T("」 → 网站", "\" → site");
            return L.T("本机 → ", "PC → ") + j + L.T(" → 住宅「", " → residential \"") + exit + L.T("」 → 网站", "\" → site");
        }

        /// <summary>A jump-group member for a route: 自动切换 with the jump it uses now, else the name.</summary>
        string AutoName(string jump)
        {
            if (_ed == null || jump == null || jump != _ed.AutoJumpGroup) return jump;
            return L.T("自动", "Auto") + (_liveAutoNow != null && jump == _liveJumpNow ? L.T("（", " (") + _liveAutoNow + L.T("）", ")") : "");
        }

        /// <summary>The same path as hops for a <see cref="RouteView"/>.</summary>
        List<KeyValuePair<RouteView.Hop, string>> Hops(string exit, string jump)
        {
            var h = new List<KeyValuePair<RouteView.Hop, string>>();
            h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.End, L.T("本机", "PC")));
            string j = jump != null ? L.T("跳板 · ", "Jump · ") + AutoName(jump) : L.T("跳板", "Jump");
            if (!_ed.Chain) h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.Residential, L.T("住宅 · ", "Residential · ") + exit));
            else if (exit == _ed.JumpGroup) h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.Jump, jump != null ? L.T("节点 · ", "Node · ") + jump : L.T("节点", "Node")));
            else if (IsJumpOnly(exit)) h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.Jump, L.T("节点 · ", "Node · ") + exit));
            else
            {
                h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.Jump, j));
                h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.Residential, L.T("住宅 · ", "Residential · ") + exit));
            }
            h.Add(new KeyValuePair<RouteView.Hop, string>(RouteView.Hop.End, L.T("网站", "Site")));
            return h;
        }

        /// <summary>The way out after 保存并生效, when a switch is picked; else "".</summary>
        string AfterText()
        {
            if (!PendingSwitch || _ed == null || _ed.Problem != null) return "";
            string exit = _switchExitAfterSave ?? (_liveState == 1 ? _liveNow : null);
            string jump = _switchJumpAfterSave ?? _liveJumpNow;
            if (exit == null) return L.T("切换到", "Switch to ") + JumpLabel(jump);
            return Route(exit, jump);
        }

        /// <summary>In place of the current route when it is not known: why (one line); known: the route can be drawn.</summary>
        string PathNote(out bool known)
        {
            known = false;
            if (_ed == null || _ed.Problem != null) return "";
            if (_preview && _liveState != 1) return L.T("预览模式，不读取内核", "Preview mode: the core is not read");
            if (_liveState == 0) return L.T("正在读取…", "Reading…");
            if (_liveState == 2) return L.T("无法连接内核，连接恢复后自动刷新", "Cannot reach the core; refreshes once it connects");
            if (_liveNow == null) return L.T("内核未返回正在使用的节点", "The core did not return the node in use");
            known = true;
            return "";
        }

        void Render()
        {
            bool ok = _ed != null && _ed.Problem == null;
            bool chain = ok && _ed.Chain;
            bool direct = ok && !_ed.Chain;
            bool jumpsOk = chain && _ed.JumpProblem == null;
            // The cards and the lists show the pick (in use, or waiting for 保存并生效).
            string pick = _switchExitAfterSave ?? (_liveState == 1 ? _liveNow : null);
            bool only = IsJumpOnly(pick);
            _directView = jumpsOk && only;
            if (_ed != null)
            {
                _lbInfo.Text = _ed.Problem != null
                    ? L.T("此配置无法在这里修改：", "This profile cannot be changed here: ") + _ed.Problem + L.T("\n（", "\n(") + Path.GetFileName(_path) + L.T("）", ")")
                    : L.T("配置文件 ", "Profile ") + Path.GetFileName(_path) + " · " +
                      (_ed.NoResidential ? L.T("直连（本机 → 节点 → 网站，尚未添加住宅）", "Direct (PC → node → site, no residential yet)") : _directView ? L.T("直连（本机 → 节点 → 网站）", "Direct (PC → node → site)") :
                       _ed.Chain ? L.T("链式代理（本机 → 跳板 → 住宅 → 网站）", "Chained (PC → jump → residential → site)") : L.T("仅住宅（本机 → 住宅 → 网站，无跳板）", "Residential only (PC → residential → site, no jump)"));
                _lbInfo.ForeColor = _ed.Problem != null ? Theme.BadText : Theme.Muted;
            }
            _body.Enabled = ok;

            _lstJumps.Visible = !direct;
            _autoBox.Visible = !direct && !_directView;
            _btnTestJumps.Visible = _openers[0].Visible = !direct;
            if (direct && !_inputs[0].Visible) _inputs[0].Visible = true; // 只用住宅: the box is how a jump comes in
            else if (!direct && _inputs[0].Visible && _openers[0].Glyph != Theme.GlyphCancel) _inputs[0].Visible = false;
            _tgAuto.Checked = AutoAfter;
            _secJump.Title = _directView ? L.T("直连节点", "Direct nodes") : L.T("跳板节点", "Jump nodes");
            // The residential card stays in 直连 too (only its line changes): the page keeps its shape.
            _lbExitHelp.Text = _directView ? L.T("直连模式不使用住宅出口。选择「链式代理」后生效。", "Direct does not use a residential exit. They apply once Chained is picked.")
                                           : L.T("可保存多个住宅出口，同一时间使用其中一个。", "Several can be kept; one is used at a time.");
            bool known;
            string note = PathNote(out known);
            if (known) _routeNow.Set(Hops(_liveNow, _liveJumpNow));
            else _routeNow.SetNote(note, _liveState == 2 ? Theme.WarnText : Theme.Muted);
            // After 保存并生效: the new path when it can be drawn, else a line in its place.
            string afterExit = PendingSwitch && ok ? _switchExitAfterSave ?? (_liveState == 1 ? _liveNow : null) : null;
            if (afterExit != null) _routeAfter.Set(Hops(afterExit, _switchJumpAfterSave ?? _liveJumpNow), true);
            else if (PendingSwitch && ok) _routeAfter.SetNote(AfterText(), Theme.Accent);
            else _routeAfter.SetNote(ok ? L.T("线路不变", "No route change") : "", Theme.Faint);
            _lbAfter.ForeColor = PendingSwitch && ok ? Theme.Accent : Theme.Muted;
            _modeRow.Visible = _lbModeTitle.Visible = _saverRow.Visible = jumpsOk;
            _tgSaver.Checked = ok && _ed.SaverOn;
            _rbOnly.Checked = only;
            _rbVia.Checked = !only && ok && pick != null && _ed.Exits.Any(x => x.Name == pick);
            // Deployed with 「只用跳板」: 经过住宅 waits for a residential.
            string via = ok && _ed.Exits.Count == 0
                ? L.T("本机 → 跳板 → 住宅 → 网站\n尚未添加住宅，请先在下方添加", "PC → Jump → Residential → Site\nNo residential yet: add one below")
                : L.T("本机 → 跳板 → 住宅 → 网站\n对外显示住宅 IP", "PC → Jump → Residential → Site\nSites see the residential IP");
            if (_rbVia.Description != via) _rbVia.Description = via;
            int jsel = _lstJumps.SelectedIndex;
            _lstJumps.BeginUpdate();
            _lstJumps.Items.Clear();
            if (chain)
            {
                // The jumps in their order (the dead node and 自动切换 are not listed: 自动切换 is the
                // switch above, and the jump it uses now is the one in use).
                bool autoLive = AutoLive;
                foreach (JumpEntry j in _ed.Jumps)
                {
                    if (j.Dead || j.Auto) continue;
                    j.InUse = _liveState == 1 && _liveJumpNow != null && (j.Name == _liveJumpNow || (autoLive && j.Name == _liveAutoNow));
                    j.Pending = j.Name == _switchJumpAfterSave;
                    _lstJumps.Items.Add(j);
                }
            }
            if (jsel >= 0 && jsel < _lstJumps.Items.Count) _lstJumps.SelectedIndex = jsel;
            _lstJumps.EndUpdate();
            if (direct)
            {
                _lbJumpHelp.Text = L.T("当前没有跳板。粘贴跳板的分享链接，点击「改成链式代理」并保存后，线路变为 本机 → 跳板 → 住宅。", "There is no jump now. Paste a jump's share link, click Switch to Chained and save, and it becomes PC → jump → residential.");
                _lbJumpHelp.ForeColor = Theme.Muted;
                _btnAddJump.Text = L.T("改成链式代理", "Switch to Chained");
            }
            else
            {
                // Only a problem is shown here (also in 直连, where a line of help would move the
                // list): the route rows and 「使用中」 say the rest.
                _lbJumpHelp.Text = ok && _ed.JumpProblem != null ? _ed.JumpProblem : "";
                _lbJumpHelp.ForeColor = Theme.BadText;
                _btnAddJump.Text = L.T("添加", "Add");
            }
            _lbJumpHelp.Visible = _lbJumpHelp.Text.Length > 0;

            int sel = _lstExits.SelectedIndex;
            _lstExits.BeginUpdate();
            _lstExits.Items.Clear();
            if (ok)
                foreach (ExitEntry x in _ed.Exits)
                {
                    x.InUse = _liveState == 1 && x.Name == _liveNow;
                    x.Pending = x.Name == _switchExitAfterSave;
                    _lstExits.Items.Add(x);
                }
            if (sel >= 0 && sel < _lstExits.Items.Count) _lstExits.SelectedIndex = sel;
            else if (_lstExits.Items.Count == 1) _lstExits.SelectedIndex = 0;
            _lstExits.EmptyText = ok && _ed.JumpOnlyOption ? L.T("尚未添加住宅出口，点击右上角「添加」", "No residential exit yet: click Add above") : L.T("尚未添加住宅出口", "No residential exits yet");
            _lstExits.EndUpdate();

            _lstRoutes.BeginUpdate();
            _lstRoutes.Items.Clear();
            if (ok) foreach (RouteEntry r in _ed.Routes) _lstRoutes.Items.Add(r);
            _lstRoutes.EndUpdate();
            _lbRouteHelp.Text = L.T("AdsPower 等指纹浏览器中直接填写的住宅地址，连接时先经过跳板。", "Residential addresses filled in directly in a browser like AdsPower; they are reached through the jump.");

            if (Pending)
            {
                _lbStatus.Set(Mark.Info, PendingText());
                _pendingShown = true;
            }
            else if (!_busy && (_pendingShown || _lbStatus.Text.Length == 0))
            {
                // Only replaces the pending list; the result of a save or switch stays until the next edit.
                _lbStatus.Set(Mark.None, ok ? L.T("没有待保存的改动。", "Nothing to save.") : "");
                _pendingShown = false;
            }
            UpdateButtons();
            // Sections change height here; repaint the whole body so no stale copy of a moved section stays on screen.
            _body.PerformLayout();
            _body.Invalidate(true);
        }

        void UpdateButtons()
        {
            bool ok = !_busy && _ed != null && _ed.Problem == null;
            bool jumps = ok && _ed.Chain && _ed.JumpProblem == null;
            var x = _lstExits.SelectedItem as ExitEntry;
            _btnAddJump.Enabled = jumps || (ok && !_ed.Chain);
            _openers[0].Enabled = _btnAddJump.Enabled;
            // 自动切换: needs two jumps to switch between (it can always be turned off)
            _tgAuto.Enabled = jumps && !_directView && (AutoAfter || RealJumps >= 2);
            _tips.SetToolTip(_autoBox, _tgAuto.Enabled || !jumps ? L.T("跳板失效时按列表顺序换用下一个，住宅出口 IP 不变。拖动跳板可调整顺序。", "When a jump fails, the next one in the list is used; the residential exit IP stays. Drag the jumps to change the order.")
                                                              : L.T("添加第二个跳板后可用", "Available once there are two jumps"));
            _tbJump.Enabled = _btnAddJump.Enabled;
            _rbOnly.Enabled = jumps;
            _rbVia.Enabled = jumps && _ed.Exits.Count > 0;
            _btnAddExit.Enabled = _openers[1].Enabled = ok;
            _tgSaver.Enabled = jumps && !_directView;
            _btnAddRoute.Enabled = _openers[2].Enabled = ok;
            _btnTestJumps.Enabled = jumps && _testsRunning == 0;
            _btnTestExits.Enabled = ok && _testsRunning == 0 && _ed.Exits.Count > 0;
            _btnTestJumps.Text = _btnTestExits.Text = _testsRunning > 0 ? L.T("测速中…", "Testing…") : L.T("测速", "Test speed");
            _btnSave.Enabled = ok && Pending;
            _btnUndo.Enabled = !_busy && Pending;
            _btnClose.Enabled = !_busy;
        }
    }
}
