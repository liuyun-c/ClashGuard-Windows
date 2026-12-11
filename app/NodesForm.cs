using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ClashGuard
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
    sealed class NodesForm : Form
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
            Text = L.T("ClashGuard · 管理节点", "ClashGuard · Nodes") + (_preview ? L.T("（预览，不写入）", " (preview, nothing is written)") : "");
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
            _tbExit = Input(exit, L.T("host:端口:用户名:密码，或 socks5:// 链接", "host:port:username:password, or a socks5:// link"), out _inputs[1], _btnAddExit);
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
                    Detail = L.T("住宅 SOCKS5 · ", "Residential SOCKS5 · ") + x.Host + ":" + x.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) +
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
            SetHint(_hintJump, null, "");
            SetHint(_hintExit, null, "");
            SetHint(_hintRoute, null, "");
            Render();
            QueryLive();
            RefreshSubscriptions();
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
                SetHint(_hintJump, false, L.T("「", "\"") + string.Join(L.T("」「", "\", \""), gone) + L.T("」已不在订阅中，但仍保留（至少需要一个跳板）", "\" no longer in the subscription, but kept (at least one jump must stay)"));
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

        // ------------------------------------------------------------ edits

        void PreviewJump()
        {
            string t = _tbJump.Text.Trim();
            if (t.Length == 0) { SetHint(_hintJump, null, ""); return; }
            if (Subscription.IsUrl(t))
            {
                SetHint(_hintJump, true, L.T("订阅地址：点击「添加」下载，再勾选要添加的节点", "A subscription address: click Add to download it, then tick the nodes to add"));
                return;
            }
            try
            {
                JumpNode n = LinkParser.ParseJump(t);
                SetHint(_hintJump, true, n.Summary + (n.Name.Length > 0 ? " · " + n.Name : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
        }

        void AddJump()
        {
            if (!_btnAddJump.Enabled) return;
            if (Subscription.IsUrl(_tbJump.Text)) { ImportSubscription(_tbJump.Text.Trim()); return; }
            try
            {
                JumpNode n = LinkParser.ParseJump(_tbJump.Text);
                bool toChain = !_ed.Chain;
                string sameServer = null;
                if (toChain) _ed.SwitchToChain(new[] { n });
                else sameServer = _ed.AddJump(n);
                _addedJumps.Add(n.Name);
                ShowInput(0, false);
                SetHint(_hintJump, true, toChain
                    ? L.T("将改为链式代理（跳板「", "Switches to Chained (jump \"") + n.Name + L.T("」）", "\")")
                    : L.T("已加入「", "Added \"") + n.Name + L.T("」", "\"") + (sameServer != null ? L.T("（与「", " (on the same server as \"") + sameServer + L.T("」为同一服务器、不同账号）", "\" with another account)") : ""));
            }
            catch (FormatException e) { SetHint(_hintJump, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        bool _fetching;

        /// <summary>A subscription address in the jump box: downloaded, then the nodes ticked are added as jumps.</summary>
        void ImportSubscription(string url)
        {
            if (_fetching) return;
            _fetching = true;
            _btnAddJump.Enabled = false;
            SetHint(_hintJump, null, L.T("正在下载订阅…", "Downloading the subscription…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<JumpNode> nodes = null;
                int unknown = 0;
                string err = null;
                try { nodes = Subscription.Parse(Subscription.Fetch(url), out unknown); }
                catch (Exception e) { err = Updater.Explain(e); App.Log("subscription: " + e.Message); }
                if (IsDisposed) return;
                try { BeginInvoke((Action)(() => AfterFetch(url, nodes, unknown, err))); } catch (InvalidOperationException) { }
            });
        }

        void AfterFetch(string url, List<JumpNode> nodes, int unknown, string err)
        {
            _fetching = false;
            Render();
            if (err != null) { SetHint(_hintJump, false, L.T("无法下载订阅：", "Could not download the subscription: ") + err); return; }
            if (nodes.Count == 0)
            {
                SetHint(_hintJump, false, L.T("订阅中没有可识别的节点", "No node in the subscription was recognized") + (unknown > 0 ? L.T("（", " (") + unknown + L.T(" 条无法识别）", " not understood)") : ""));
                return;
            }
            string host = url;
            try { host = new Uri(url).Host; } catch { }
            List<JumpNode> picked = SubscriptionPicker.Pick(FindForm(), nodes, L.T("订阅：", "Subscription: ") + host);
            if (picked == null || picked.Count == 0) { SetHint(_hintJump, null, ""); return; }
            int added = 0, known = 0;
            bool toChain = !_ed.Chain;
            // remembered with the jumps it gave, so 订阅更新 can keep them current
            SubscriptionEntry sub = _subsPending.FirstOrDefault(s => s.Url == url) ??
                                    SubscriptionSync.Read().FirstOrDefault(s => s.Url == url) ?? new SubscriptionEntry { Url = url };
            foreach (JumpNode n in picked)
            {
                string source = n.Name;
                try
                {
                    if (toChain && added == 0) _ed.SwitchToChain(new[] { n });
                    else _ed.AddJump(n);
                    _addedJumps.Add(n.Name);
                    sub.Nodes.RemoveAll(x => x.Key == n.Name);
                    sub.Nodes.Add(new KeyValuePair<string, string>(n.Name, source));
                    added++;
                }
                catch (InvalidOperationException) { known++; }
                catch (Exception e) { App.Log("subscription node " + n.Name + ": " + e.Message); known++; }
            }
            if (added > 0)
            {
                ShowInput(0, false);
                sub.Checked = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                SubscriptionSync.Merge(_subsPending, new[] { sub });
            }
            SetHint(_hintJump, added > 0,
                added == 0 ? L.T("所选节点均已在列表中", "The ticked nodes are on the list already")
                : (toChain ? L.T("将改为链式代理，", "Switches to Chained; ") : "") + L.T("已加入 ", "added ") + added + L.T(" 个节点", added == 1 ? " node" : " nodes") +
                  (known > 0 ? L.T("（", " (") + known + L.T(" 个已在列表中）", " already on the list)") : ""));
            Render();
        }

        void RemoveJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (!CanRemoveJump(j)) return;
            try
            {
                bool direct = _liveState == 1 && j.Name == _liveJumpNow && _switchJumpAfterSave == null; // in use itself, not through 自动切换
                _ed.RemoveJump(j.Name);
                _addedJumps.Remove(j.Name);
                if (_switchJumpAfterSave == j.Name) _switchJumpAfterSave = null;
                JumpEntry next = _ed.Jumps.FirstOrDefault(x => !x.Dead && !x.Auto);
                SetHint(_hintJump, true, L.T("已删除「", "Deleted \"") + j.Name + L.T("」", "\"") +
                    (direct && next != null ? L.T("，保存后改用", "; after saving, uses ") + JumpLabel(next.Name) : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        /// <summary>A jump dragged to another place in the list: the order 自动切换 tries them in.</summary>
        void MoveJump(int from, int to)
        {
            var j = from >= 0 && from < _lstJumps.Items.Count ? _lstJumps.Items[from] as JumpEntry : null;
            if (j == null || !JumpsEditable) return;
            try { _ed.MoveJump(j.Name, to); }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
            int at = _ed.JumpOrder.IndexOf(j.Name);
            if (at >= 0 && at < _lstJumps.Items.Count) _lstJumps.SelectedIndex = at;
        }

        /// <summary>
        /// The 自动切换 switch: on, the jump group uses the fallback group of the jumps (added to the
        /// profile the first time); off, the jump it uses now (or the one in use before) stays.
        /// </summary>
        void ToggleAuto()
        {
            if (!JumpsEditable || _directView || !_tgAuto.Enabled) return;
            if (!AutoAfter)
            {
                string name = _ed.AutoJumpGroup;
                if (name == null)
                {
                    try { name = _ed.AddAutoJump(); }
                    catch (Exception e) { SetHint(_hintJump, false, e.Message); Render(); return; }
                }
                _switchJumpAfterSave = _liveState == 1 && _liveJumpNow == name ? null : name;
                // with an IP-whitelisted residential, every jump's IP must be on its list
                bool whitelist = _ed.Exits.Any(x => x.User.Length == 0);
                SetHint(_hintJump, null, L.T("跳板失效时按列表顺序换用下一个，可拖动调整顺序", "A failed jump gives way to the next in the list; drag to change the order") +
                    (whitelist ? L.T("；住宅使用 IP 白名单时，需将所有跳板的 IP 加入白名单", "; with an IP-whitelisted residential, every jump's IP must be on the list") : ""));
            }
            else
            {
                string live = _liveState == 1 ? _liveJumpNow : null;
                string keep = live != null && live != _ed.AutoJumpGroup ? live : ConcreteJump();
                _switchJumpAfterSave = keep == null || keep == live ? null : keep;
                DropUnusedAuto();
                SetHint(_hintJump, null, "");
            }
            Render();
        }

        /// <summary>跳板自动切换 added in this session but no longer picked: taken out again, so it is no change.</summary>
        void DropUnusedAuto()
        {
            if (_ed == null || !_ed.AutoJumpAddedNow || AfterJump == _ed.AutoJumpGroup) return;
            try { _ed.RemoveAutoJump(); }
            catch (Exception e) { App.Log("auto jump: " + e.Message); }
        }

        string JumpLabel(string name)
        {
            if (name != null && _ed != null && name == _ed.AutoJumpGroup) return L.T("跳板自动切换", "automatic jump switching");
            return (_directView ? L.T("节点「", "node \"") : L.T("跳板「", "jump \"")) + name + L.T("」", "\"");
        }

        /// <summary>A jump switch as one pending change.</summary>
        string SwitchJumpText(string name)
        {
            if (_ed != null && name == _ed.AutoJumpGroup) return ProfileEditor.AutoOnText;
            return (AutoLive ? L.T("关闭跳板自动切换，改用", "Turn automatic jump switching off and use ") : L.T("切换到", "Switch to ")) + JumpLabel(name);
        }

        /// <summary>The first real jump: what 自动切换 uses now when known, else the first in the list.</summary>
        string ConcreteJump()
        {
            if (_liveAutoNow != null && _ed.Jumps.Any(x => x.Name == _liveAutoNow && x.IsProxy && !x.Dead)) return _liveAutoNow;
            JumpEntry first = _ed.Jumps.FirstOrDefault(x => x.IsProxy && !x.Dead && !x.Auto);
            return first != null ? first.Name : null;
        }

        /// <summary>
        /// 使用 on a jump: the jump the residentials (and 直连) go through, after 保存并生效; on the
        /// one in use it takes back a pending switch. 自动切换 then is off.
        /// </summary>
        void UseJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (!CanUseJump(j)) return;
            _switchJumpAfterSave = _liveState == 1 && j.Name == _liveJumpNow ? null : j.Name;
            DropUnusedAuto();
            SetHint(_hintJump, null, "");
            Render();
        }

        bool ConfirmJumpOnly()
        {
            return Dialog.Show(this,
                L.T("本机 → 节点 → 网站，不经过住宅。\n\n", "PC → node → site, without the residential.\n\n") +
                L.T("• 网站看到的是节点服务器的 IP（通常为机房 IP，而非住宅 IP），对 IP 有要求的网站和账号可能受到影响\n", "• Sites see the node server's IP (usually a datacenter IP, not a residential one), which may affect sites and accounts that care about the IP\n") +
                L.T("• 「跳板节点」将显示为「直连节点」，在其中选择要使用的节点（默认为当前标记「使用中」的节点）\n", "• Jump nodes become Direct nodes; pick the one to use there (the one marked In use now)\n") +
                L.T("• 住宅出口会保留，选择「链式代理」并点击「保存并生效」即可切换回来\n\n", "• The residential exits all stay; pick Chained and click Save and apply to switch back\n\n") +
                L.T("切换过程中断网保护始终开启，真实 IP 不会泄漏。", "Protection stays on throughout, so the real IP does not leak."),
                L.T("ClashGuard · 切换到直连？", "ClashGuard · Switch to Direct?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                L.T("切换到直连", "Switch to Direct"), L.T("取消", "Cancel")) == DialogResult.Yes;
        }

        /// <summary>
        /// The 出口方式 radios pick, for 保存并生效: 只用跳板 the jump group in the exit group
        /// (added to the profile first, the first time); 经过住宅 the residential in use
        /// before, else the one selected in the list, or the first one.
        /// </summary>
        void UseMode(bool jumpOnly, bool confirm)
        {
            if (_busy || _ed == null || _ed.Problem != null || !_ed.Chain || _ed.JumpProblem != null) return;
            if (!jumpOnly)
            {
                if (_rbVia.Checked) return;
                if (_ed.Exits.Count == 0) { SetHint(_hintMode, false, L.T("尚未添加住宅，请先在下方「住宅出口」中添加", "No residential yet: add one under Residential exits below")); return; }
                bool liveVia = _liveState == 1 && _ed.Exits.Any(x => x.Name == _liveNow);
                PickExit(liveVia ? _liveNow : (_lstExits.SelectedItem as ExitEntry ?? _ed.Exits[0]).Name);
                return;
            }
            if (_rbOnly.Checked) return;
            if (!_ed.JumpOnlyOption)
            {
                if (confirm && !ConfirmJumpOnly()) return;
                try { _ed.AddJumpOnlyOption(); }
                catch (Exception e) { SetHint(_hintMode, false, e.Message); Render(); return; }
            }
            // 直连: the node is the exit, so it must not switch by itself. 自动切换 in use (or
            // picked) gives way to the jump it uses now.
            string jp = _switchJumpAfterSave ?? (_liveState == 1 ? _liveJumpNow : null);
            string fixedJump = jp != null && jp == _ed.AutoJumpGroup ? ConcreteJump() : null;
            if (fixedJump != null) _switchJumpAfterSave = fixedJump == _liveJumpNow ? null : fixedJump;
            DropUnusedAuto();
            PickExit(_ed.JumpGroup);
            if (fixedJump != null)
                SetHint(_hintMode, null, L.T("直连模式不使用跳板自动切换，保存后固定使用", "Direct does not use automatic jump switching; after saving it stays on ") + JumpLabel(fixedJump));
        }

        /// <summary>Picks the exit-group member to use after 保存并生效; the one in use takes back a pending switch.</summary>
        void PickExit(string member)
        {
            _switchExitAfterSave = _liveState == 1 && member == _liveNow ? null : member;
            SetHint(_hintMode, null, "");
            SetHint(_hintExit, null, "");
            Render();
        }

        /// <summary>A share link of a jump (hysteria2:// etc.), not a residential socks5:// address.</summary>
        static bool IsJumpLink(string t)
        {
            int i = (t ?? "").IndexOf("://", StringComparison.Ordinal);
            if (i <= 0) return false;
            string scheme = t.Substring(0, i).Trim().ToLowerInvariant();
            return scheme != "socks5" && scheme != "socks" && scheme != "socks5h";
        }

        void PreviewExit()
        {
            string t = _tbExit.Text.Trim();
            if (t.Length == 0) { SetHint(_hintExit, null, ""); return; }
            if (IsJumpLink(t)) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try { SetHint(_hintExit, true, LinkParser.ParseResidential(t).Summary); }
            catch (Exception e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
        }

        static readonly string JumpLinkHere = L.T("这是跳板链接，请粘贴到上方「跳板节点」的输入框中", "This is a jump link: paste it into the Jump nodes box above");

        /// <summary>The exit to replace: the selected one, or the only one.</summary>
        ExitEntry TargetExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null && _ed != null && _ed.Exits.Count == 1) x = _ed.Exits[0];
            return x;
        }

        /// <summary>更换 on a residential row: the box below the list takes its new address.</summary>
        void OpenReplace()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy) return;
            _replaceExit = x.Name;
            _btnAddExit.Text = L.T("更换", "Replace");
            _btnAddExit.Glyph = Theme.GlyphSwitch;
            ShowInput(1, true);
            SetHint(_hintExit, null, L.T("更换「", "Replace \"") + x.Name + L.T("」的地址", "\" with a new address"));
        }

        void ReplaceExit()
        {
            if (!_btnAddExit.Enabled) return;
            ExitEntry x = _replaceExit != null ? _ed.Exits.FirstOrDefault(e => e.Name == _replaceExit) : TargetExit();
            if (x == null) { SetHint(_hintExit, false, L.T("请先在上方列表中选中要更换的住宅出口", "First select the residential exit to replace in the list above")); return; }
            if (IsJumpLink(_tbExit.Text.Trim())) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try
            {
                Residential r = LinkParser.ParseResidential(_tbExit.Text);
                _ed.ReplaceExit(x.Name, r);
                ShowInput(1, false);
                SetHint(_hintExit, true, (_ed.Exits.Count > 1 ? L.T("「", "\"") + x.Name + L.T("」", "\"") : L.T("住宅出口", "The residential exit")) + L.T("将更换为 ", " becomes ") + r.Host + ":" + r.Port);
            }
            catch (FormatException e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        void AddExit()
        {
            if (!_btnAddExit.Enabled) return;
            if (IsJumpLink(_tbExit.Text.Trim())) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try
            {
                Residential r = LinkParser.ParseResidential(_tbExit.Text);
                bool first = _ed.Exits.Count == 0;
                string name = _ed.AddExit(r);
                _addedExits.Add(name);
                ShowInput(1, false);
                // The first residential of a 「只用跳板」 deploy is what it was added for: use it
                // after the save (picking 「只用跳板」 again takes that back).
                if (first) _switchExitAfterSave = name;
                SetHint(_hintExit, true, L.T("已加入「", "Added \"") + name + L.T("」", "\"") +
                    (first ? L.T("，保存后改为链式代理", "; after saving it switches to Chained") : ""));
            }
            catch (FormatException e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        void RemoveExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy || _ed == null || !(_ed.Exits.Count > 1 || _ed.JumpOnlyOption)) return;
            try
            {
                bool inUse = x.InUse;
                _ed.RemoveExit(x.Name);
                _addedExits.Remove(x.Name);
                if (_switchExitAfterSave == x.Name) _switchExitAfterSave = null;
                if (_replaceExit == x.Name) ShowInput(1, false);
                SetHint(_hintExit, true, L.T("已删除「", "Deleted \"") + x.Name + L.T("」", "\"") +
                    (!inUse ? "" : _ed.Exits.Count > 0 ? L.T("，保存后改用「", "; after saving, uses \"") + _ed.Exits[0].Name + L.T("」", "\"") : L.T("，保存后改为直连", "; after saving, switches to Direct")));
            }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        /// <summary>「用这个」 on a residential: use it (经过住宅, also when 只用跳板 was on) after 保存并生效.</summary>
        void UseExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy || _ed == null || _ed.Problem != null || AfterExit == x.Name) return;
            PickExit(x.Name);
        }

        /// <summary>
        /// 保存并生效 with only a jump or exit picked: selects them in the running core (like
        /// clicking them in Clash Verge's 代理 page; the profile file does not change), closes
        /// the connections still on the old path, makes sure Clash Verge will not put the old
        /// ones back when it starts, and reports the new exit IP.
        /// </summary>
        void ApplySwitches()
        {
            if (_liveState == 0) { Status(L.T("正在读取当前线路，请稍后再点击「保存并生效」。", "Reading the current route; click Save and apply in a moment.")); return; }
            if (_liveState != 1 || _liveExits == null) { Status(L.T("无法连接内核，暂时无法切换线路，请稍后重试。", "Cannot reach the core, so the route cannot be switched. Try again in a moment."), false); QueryLive(); return; }
            string jumpGroup = _ed.JumpGroup, exitGroup = _ed.ExitGroup;
            string jump = _switchJumpAfterSave, exit = _switchExitAfterSave;
            string reload = L.T("：内核尚未加载，请稍后重试", ": the core has not loaded it yet; try again in a moment");
            if (jump != null && (_liveJumps == null || !_liveJumps.Contains(jump))) { Status(JumpLabel(jump) + reload, false); return; }
            if (exit != null && !_liveExits.Contains(exit)) { Status(ExitLabel(exit) + reload, false); return; }

            var picks = new List<KeyValuePair<string, string>>();
            if (jump != null) picks.Add(new KeyValuePair<string, string>(jumpGroup, jump));
            if (exit != null) picks.Add(new KeyValuePair<string, string>(exitGroup, exit));
            List<string> residentials = _ed.Exits.Select(x => x.Name).ToList();
            string exitAfter = exit ?? _liveNow;
            string done = Applied(PendingItems()) + "\n";
            string unreachable = L.T("海外出口测试未通过：", "The overseas exit did not test through: ") +
                (jump != null || IsJumpOnly(exitAfter) ? L.T("该跳板可能无法连接", "this jump may be unreachable") : L.T("该住宅可能无法连接（账号密码错误或已过期）", "this residential may be unreachable (wrong or expired username and password)")) +
                L.T("，建议切换回原线路。断网保护已开启，真实 IP 不会泄漏。", ". Try switching back to the previous route. Protection is on, so the real IP does not leak.");

            if (_app != null) _app.ExpectExitChange(); // a switch here is no surprise: no IP-change alert
            SetBusy(true);
            Status(L.T("正在切换…", "Switching…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> all;
                // A new jump moves every residential and 只用跳板; a new exit moves what went through the old one.
                var closeVia = new List<string>();
                int switched = 0;
                foreach (var p in picks)
                {
                    string old = Verge.GroupNow(p.Key, out all);
                    string err = Verge.Select(p.Key, p.Value);
                    if (err != null)
                    {
                        string head = switched > 0 ? L.T("切换未完成：", "The switch did not finish: ") : L.T("未切换：", "Not switched: ");
                        OnUi(() => { SetBusy(false); Status(head + err, false); QueryLive(); });
                        return;
                    }
                    switched++;
                    App.Log("nodes: " + (p.Key == exitGroup ? "exit" : "jump") + " switched");
                    if (old == null || old == p.Value) continue;
                    if (p.Key == jumpGroup) { closeVia.AddRange(residentials); closeVia.Add(jumpGroup); }
                    else closeVia.Add(old);
                }
                int closed = closeVia.Count > 0 ? Math.Max(0, Verge.CloseConnectionsVia(closeVia.Distinct().ToList())) : 0;

                // Clash Verge selects the node it recorded for each group again whenever it
                // starts; when that record disagrees, drop it (Clash Verge stopped meanwhile).
                string note = "";
                var stale = new List<KeyValuePair<string, string>>();
                foreach (var p in CoreHost.Current.IsVerge ? picks : new List<KeyValuePair<string, string>>()) // (the built-in core keeps the choice itself)
                {
                    bool unknown;
                    string rec = Verge.RecordedSelection(p.Key, out unknown);
                    if (unknown) note = L.T("\n注意：无法识别 Clash Verge 的 profiles.yaml 格式，", "\nNote: Clash Verge's profiles.yaml has an unknown format, so ") + Redo(picks);
                    else if (rec != null && rec != p.Value) stale.Add(p);
                }
                if (stale.Count > 0 && CoreHost.Current.IsVerge)
                {
                    OnUi(() => Status(L.T("已切换。Clash Verge 仍记录着原来的选择，正在清除（将重启 Clash Verge，断网保护不受影响）…", "Switched. Clash Verge still remembers the old choice; clearing it (Clash Verge restarts; protection is not affected)…")));
                    int forgot = 0;
                    string rerr = Verge.Restart(() => { foreach (var p in stale) if (Verge.ForgetRecordedSelection(p.Key)) forgot++; }, m => OnUi(() => Status(m)));
                    if (rerr != null) note = "\n" + rerr;
                    else if (forgot < stale.Count) note = L.T("\n注意：未能修改 Clash Verge 的记录，", "\nNote: Clash Verge's record could not be changed, so ") + Redo(stale);
                    // The core may have restarted with Clash Verge: wait for it and make sure the choices held.
                    var sw = Stopwatch.StartNew();
                    string now2 = null;
                    while (now2 == null && sw.Elapsed.TotalSeconds < 45)
                    {
                        Thread.Sleep(3000);
                        now2 = Verge.GroupNow(picks[0].Key, out all);
                    }
                    foreach (var p in picks)
                    {
                        string n = Verge.GroupNow(p.Key, out all);
                        if (n != null && n != p.Value) Verge.Select(p.Key, p.Value);
                    }
                }

                ExitState xs = null;
                try { xs = Probe.Exits(); } catch { }
                bool good = xs != null && xs.Overseas != null && xs.Overseas.Ok && !Probe.IsLeak(xs);
                string ip = xs != null && xs.Overseas != null && xs.Overseas.Ok
                    ? L.T("海外出口：", "Overseas exit: ") + xs.Overseas.Country + " " + xs.Overseas.Ip + (Probe.IsLeak(xs) ? L.T("  ✗ 疑似国内 IP，请检查", "  ✗ looks like a domestic IP: check it!") : "")
                    : unreachable;
                string msg = done + ip +
                    (closed > 0 ? L.T("\n旧连接已断开，刷新网页即可", "\nOld connections were dropped; reload the page") : "") + note;
                OnUi(() =>
                {
                    _switchJumpAfterSave = _switchExitAfterSave = null;
                    SetBusy(false);
                    Status(msg, good);
                    QueryLive();
                    Render();
                    if (_app != null) { _app.ExpectExitChange(); _app.RefreshNow(); }
                });
            });
        }

        static string Redo(IEnumerable<KeyValuePair<string, string>> picks)
        {
            return L.T("Clash Verge 重启后可能恢复原来的选择，届时请在其「代理」页将", "Clash Verge may switch back after a restart; then, on its Proxies page, set ") +
                string.Join(L.T("、", ", "), picks.Select(p => L.T("「", "\"") + p.Key + L.T("」选为「", "\" to \"") + p.Value + L.T("」", "\""))) + L.T("。", ".");
        }

        void PreviewRoute()
        {
            string t = _tbRoute.Text.Trim();
            if (t.Length == 0) { SetHint(_hintRoute, null, ""); return; }
            try { SetHint(_hintRoute, true, L.T("地址 ", "Address ") + ProfileEditor.RouteHost(t)); }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
        }

        void AddRoute()
        {
            if (!_btnAddRoute.Enabled) return;
            try
            {
                string host = _ed.AddRoute(_tbRoute.Text);
                ShowInput(2, false);
                SetHint(_hintRoute, true, L.T("已加入 ", "Added ") + host);
            }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
            Render();
        }

        void RemoveRoute()
        {
            var r = _lstRoutes.SelectedItem as RouteEntry;
            if (r == null || r.IsExit || _busy) return;
            try
            {
                _ed.RemoveRoute(r.Host);
                SetHint(_hintRoute, true, L.T("已删除 ", "Deleted ") + r.Host);
            }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
            Render();
        }

        void Undo()
        {
            Reload();
            _lbStatus.Set(Mark.None, L.T("改动已撤销，已重新读取配置文件。", "Changes undone; the profile was read again."));
        }

        // ------------------------------------------------------------ save

        void Status(string text, bool? ok = null)
        {
            _pendingShown = false;
            // null: still working (a result is true or false)
            _lbStatus.Set(ok == true ? Mark.Ok : ok == false ? Mark.Fail : Mark.Wait, text);
        }

        /// <summary>
        /// Runs <paramref name="a"/> on the UI thread. The core answers in a few milliseconds, often
        /// before the window handle exists (the form is built, then hosted and shown): BeginInvoke
        /// throws then, so such actions wait in a queue until the handle is created.
        /// </summary>
        void OnUi(Action a)
        {
            lock (_uiQueue)
            {
                if (!_uiReady) { _uiQueue.Add(a); return; }
            }
            try { if (!IsDisposed) BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            List<Action> queued;
            lock (_uiQueue)
            {
                _uiReady = true;
                queued = new List<Action>(_uiQueue);
                _uiQueue.Clear();
            }
            foreach (Action a in queued)
                try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _liveRetry.Stop();
            _clipTimer.Stop();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _liveRetry.Dispose(); _clipTimer.Dispose(); _tips.Dispose(); }
            base.Dispose(disposing);
        }

        // ------------------------------------------------------------ the clipboard

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        uint _clipSeq;          // the clipboard looked at last (0: not yet)
        string _clipFilled;     // what was put into a box from it (replaced by a newer copy while still there)

        /// <summary>
        /// A node link newly on the clipboard goes into its box (a jump link above, a residential below), for
        /// 添加 to take: only while this page is in view in the active window, only into an empty box (or one
        /// still holding the last such fill), and not when the profile has that node already. Nothing is
        /// added by itself, and the clipboard is not read again until it changes.
        /// </summary>
        void CheckClipboard()
        {
            if (_busy || _ed == null || _ed.Problem != null || !Visible) return;
            Form top = TopLevelControl as Form;
            if (top == null || Form.ActiveForm != top) return;
            uint seq = GetClipboardSequenceNumber();
            if (seq == _clipSeq) return;
            _clipSeq = seq;
            string t;
            try { t = Clipboard.ContainsText() ? (Clipboard.GetText() ?? "").Trim() : ""; }
            catch { _clipSeq = 0; return; } // held by another program: try again
            OfferLink(t);
        }

        /// <summary>Puts <paramref name="t"/> into the jump or residential box when it is a node link not in the profile yet.</summary>
        void OfferLink(string t)
        {
            t = (t ?? "").Trim();
            if (t.Length < 8 || t.Length > 4096 || t.IndexOf('\n') >= 0) return; // one link
            if (t == _tbJump.Text.Trim() || t == _tbExit.Text.Trim()) return;
            if (IsJumpLink(t))
            {
                JumpNode n;
                try { n = LinkParser.ParseJump(t); }
                catch { return; }
                if (_ed.Jumps.Any(j => j.IsProxy && string.Equals(j.Server, n.Host, StringComparison.OrdinalIgnoreCase) && j.Port == n.Port && j.Name == n.Name)) return;
                if (!_tbJump.Enabled || (_tbJump.Text.Trim().Length > 0 && _tbJump.Text != _clipFilled)) return;
                _clipFilled = t;
                if (!_inputs[0].Visible) ShowInput(0, true);
                _tbJump.Text = t; // (its preview line says what it is)
                SetHint(_hintJump, true, L.T("已从剪贴板填入：", "From the clipboard: ") + n.Summary + (n.Name.Length > 0 ? " · " + n.Name : ""));
                _body.ScrollControlIntoView(_tbJump.Parent ?? _tbJump);
                return;
            }
            // a residential: a socks5:// link, or host:port:username:password with a dotted host (not any "a:b" text)
            if (!t.StartsWith("socks", StringComparison.OrdinalIgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(t, @"^[A-Za-z0-9.-]+\.[A-Za-z0-9-]+:\d{2,5}:[^\s:]+:\S+$")) return;
            Residential r;
            try { r = LinkParser.ParseResidential(t); }
            catch { return; }
            if (_ed.Exits.Any(x => string.Equals(x.Host, r.Host, StringComparison.OrdinalIgnoreCase) && x.Port == r.Port && x.User == r.Username)) return;
            if (!_tbExit.Enabled || (_tbExit.Text.Trim().Length > 0 && _tbExit.Text != _clipFilled)) return;
            _clipFilled = t;
            if (!_inputs[1].Visible || _replaceExit != null) { _replaceExit = null; ShowInput(1, true); }
            _tbExit.Text = t;
            SetHint(_hintExit, true, L.T("已从剪贴板填入：", "From the clipboard: ") + r.Summary);
            _body.ScrollControlIntoView(_tbExit.Parent ?? _tbExit);
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            _body.Enabled = !busy && _ed != null && _ed.Problem == null;
            UpdateButtons();
        }

        void Save()
        {
            if (!Pending || _busy) return;
            if (_preview)
            {
                Dialog.Show(this, L.T("预览模式不写入。改动：\n• ", "Preview mode writes nothing. Changes:\n• ") + string.Join("\n• ", PendingItems()), "ClashGuard");
                return;
            }
            // Only a jump or exit picked: the profile stays as it is.
            if (!_ed.Dirty) { ApplySwitches(); return; }
            if (_ed.ChangedOnDisk())
            {
                Dialog.Show(this,
                    L.T("配置文件刚被其他程序修改过，本次未保存。\n\n请点击「撤销改动」重新读取后再修改。", "The profile was just changed by another program, so nothing was saved.\n\nClick Undo changes to read it again, then make your changes once more."),
                    "ClashGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_app != null) _app.ExpectExitChange();
            SetBusy(true);
            Status(L.T("正在校验新配置…", "Checking the new profile…"));
            byte[] next = _ed.ToBytes(), prev = _ed.OriginalBytes;
            List<string> needles = _ed.Needles();
            List<string> added = new List<string>(_addedJumps);
            List<string> addedExits = new List<string>(_addedExits);
            List<string> expectMembers = _ed.Chain ? _ed.Jumps.Select(j => j.Name).ToList() : null;
            string exitGroup = _ed.ExitGroup;
            // Every member of the exit group (the residentials, and the jump group for 只用跳板).
            List<string> exits = new List<string>(_ed.ExitMembers);
            List<string> residentials = _ed.Exits.Select(x => x.Name).ToList();
            string jumpGroup = _ed.Chain && _ed.JumpProblem == null ? _ed.JumpGroup : null;
            string switchJump = jumpGroup != null && _ed.Jumps.Any(j => j.Name == _switchJumpAfterSave && !j.Dead) ? _switchJumpAfterSave : null;
            string switchExit = _switchExitAfterSave != null && exits.Contains(_switchExitAfterSave) ? _switchExitAfterSave : null;
            string switchExitLabel = switchExit != null ? ExitLabel(switchExit) : null;
            bool switchExitIsJump = switchExit != null && switchExit == jumpGroup;
            var expect = new Dictionary<string, List<string>> { { exitGroup, exits } };
            if (expectMembers != null) expect[_ed.JumpGroup] = expectMembers;
            bool exitChanged = _ed.Changes.Any(c => c.StartsWith(L.T("住宅出口", "Residential exit"), StringComparison.Ordinal));
            string applied = Applied(PendingItems());
            int changeCount = _ed.Changes.Count;
            List<SubscriptionEntry> subsPending = new List<SubscriptionEntry>(_subsPending);
            ProfileEditor saved = _ed;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> tmp;
                string prevNow = Verge.GroupNow(exitGroup, out tmp);
                string prevJump = jumpGroup != null ? Verge.GroupNow(jumpGroup, out tmp) : null;

                // 1. Validate a copy with the core; nothing on disk changes if it fails.
                string pending = Path.Combine(Paths.DataDir, "nodes-pending.yaml");
                string err = null, skipped = null;
                try
                {
                    File.WriteAllBytes(pending, next);
                    err = CoreCheck.Validate(pending);
                }
                catch (Exception e) { skipped = e.Message; }
                finally { try { File.Delete(pending); } catch { } }
                if (err != null)
                {
                    OnUi(() => { SetBusy(false); Render(); Status(L.T("内核校验未通过，配置未写入，没有任何更改：\n", "The core check failed. The profile was not written, and nothing changed:\n") + err, false); });
                    return;
                }

                // 2. Back up, write, load it into the core (Clash Verge restarts; the built-in core reloads).
                string backup = _path + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                DateTime t0 = DateTime.Now;
                try
                {
                    File.Copy(_path, backup, true);
                    File.WriteAllBytes(_path, next);
                }
                catch (Exception e)
                {
                    OnUi(() => { SetBusy(false); Render(); Status(L.T("写入配置失败（未作更改）：", "Writing the profile failed (nothing changed): ") + e.Message, false); });
                    return;
                }
                App.Log("nodes: profile written (" + changeCount + " changes), loading it into " + CoreHost.Current.Name);
                // the subscriptions the jumps came from, for 订阅更新 (only jumps that are in the written profile)
                try
                {
                    List<SubscriptionEntry> subs = SubscriptionSync.Read();
                    SubscriptionSync.Merge(subs, subsPending);
                    SubscriptionSync.Prune(subs, saved);
                    SubscriptionSync.Write(subs);
                }
                catch (Exception e) { App.Log("subscriptions: " + e.Message); }
                OnUi(() => Status((skipped != null ? L.T("（未进行内核校验：", "(no core check: ") + skipped + L.T("）\n", ")\n") : "") + L.T("正在加载新配置…", "Loading the new profile…")));
                // A queued switch: drop Clash Verge's record of that group while it is stopped,
                // when it names another member (it would put that one back on every start).
                Action whileStopped = null;
                if (switchJump != null || switchExit != null)
                    whileStopped = () =>
                    {
                        foreach (var g in new[] { new[] { jumpGroup, switchJump }, new[] { exitGroup, switchExit } })
                        {
                            if (g[1] == null) continue;
                            try
                            {
                                bool unknown;
                                string rec = Verge.RecordedSelection(g[0], out unknown);
                                if (rec != null && rec != g[1]) Verge.ForgetRecordedSelection(g[0]);
                            }
                            catch (Exception e) { App.Log("forget selection: " + e.Message); }
                        }
                    };
                string restartErr = CoreHost.ApplyProfile(_path, whileStopped, m => OnUi(() => Status(m)));
                if (restartErr != null)
                {
                    OnUi(() => Done(false, L.T("配置已写入（旧配置备份在 ", "The profile is written (the old one is backed up at ") + Path.GetFileName(backup) + L.T("），但：", "), but: ") + restartErr));
                    return;
                }

                // 3. Wait until the regenerated runtime config has the new nodes and the internet works.
                OnUi(() => Status(L.T("正在测试外网…", "Testing overseas access…")));
                Outcome o = WaitLive(t0, needles, expect);
                if (!o.Loaded || !o.Egress)
                {
                    OnUi(() => OfferRollback(o, prev, backup));
                    return;
                }

                // 4. Report: latency of each new jump, and the exit IP when the exit changed.
                var sb = new StringBuilder(applied);
                foreach (string name in added)
                {
                    if (expectMembers == null || !expectMembers.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n跳板「", "\nJump \"") + name + L.T("」", "\"") + (ms.HasValue ? L.T("延迟 ", " latency ") + ms.Value + " ms" : L.T("测速未通过：", " failed the speed test: ") + why + L.T("（链接可能有误，或节点未运行）", " (the link may be wrong, or the node is down)")));
                }
                foreach (string name in addedExits)
                {
                    if (!exits.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n住宅「", "\nResidential \"") + name + L.T("」", "\"") + (ms.HasValue
                        ? L.T("延迟 ", " latency ") + ms.Value + " ms"
                        : L.T("测速未通过：", "Speed test failed: ") + why + L.T("（账号密码可能有误、住宅已过期，或不支持经跳板连接）", " (the username or password may be wrong, the residential may have expired, or it does not accept connections through the jump)")));
                }
                // The queued jump switch; otherwise keep the jump in use.
                bool switched = false;
                if (switchJump != null)
                {
                    string serr = Verge.Select(jumpGroup, switchJump);
                    if (serr != null) sb.Append(L.T("\n未能切换到", "\nCould not switch to ") + JumpLabel(switchJump) + L.T("：", ": ") + serr);
                    else
                    {
                        App.Log("nodes: jump switched after save");
                        Verge.CloseConnectionsVia(new List<string>(residentials) { jumpGroup });
                        switched = exitChanged = true;
                    }
                }
                else if (prevJump != null)
                {
                    string nowJump = Verge.GroupNow(jumpGroup, out tmp);
                    if (nowJump != null && nowJump != prevJump && tmp.Contains(prevJump)) Verge.Select(jumpGroup, prevJump);
                }
                // The queued exit switch; otherwise keep the exit in use. If that was deleted,
                // the core falls back to the first one: say so.
                if (switchExit != null)
                {
                    string serr = Verge.Select(exitGroup, switchExit);
                    if (serr != null) sb.Append(L.T("\n未能切换到", "\nCould not switch to ") + switchExitLabel + L.T("：", ": ") + serr);
                    else
                    {
                        App.Log("nodes: exit switched after save");
                        if (prevNow != null && prevNow != switchExit) Verge.CloseConnectionsVia(prevNow);
                        switched = exitChanged = true;
                    }
                }
                else
                {
                    string nowAfter = Verge.GroupNow(exitGroup, out tmp);
                    if (prevNow != null && nowAfter != null && nowAfter != prevNow)
                    {
                        if (exits.Contains(prevNow)) Verge.Select(exitGroup, prevNow);
                        else
                        {
                            sb.Append(L.T("\n已删除正在使用的出口，当前使用「", "\nThe deleted exit was in use; now it is \"") + nowAfter + L.T("」", "\""));
                            exitChanged = true;
                        }
                    }
                }
                bool good = true;
                if (exitChanged)
                {
                    try
                    {
                        ExitState x = Probe.Exits();
                        bool seen = x.Overseas != null && x.Overseas.Ok;
                        sb.Append(seen
                            ? L.T("\n海外出口：", "\nOverseas exit: ") + x.Overseas.Country + " " + x.Overseas.Ip + (Probe.IsLeak(x) ? L.T("  ✗ 疑似国内 IP，请检查", "  ✗ looks like a domestic IP: check it!") : "")
                            : switched && switchExitIsJump
                            ? L.T("\n海外出口测试未通过：该跳板可能无法连接，建议切换回原线路。断网保护已开启，真实 IP 不会泄漏。", "\nThe overseas exit did not test through: this jump may be unreachable. Try switching back to the previous route. Protection is on, so the real IP does not leak.")
                            : L.T("\n暂未测得海外出口", "\nThe overseas exit has not tested yet"));
                        if (switched && (!seen || Probe.IsLeak(x))) good = false;
                    }
                    catch { }
                }
                string report = sb.ToString();
                OnUi(() => Done(good, report));
            });
        }

        sealed class Outcome
        {
            public bool Loaded, Egress;
            public string Detail = "";
        }

        static Outcome WaitLive(DateTime since, List<string> needles, Dictionary<string, List<string>> expect)
        {
            var o = new Outcome();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < WaitSeconds)
            {
                Thread.Sleep(3000);
                if (!o.Loaded)
                {
                    o.Loaded = Verge.RuntimeHas(since, needles);
                    if (o.Loaded && expect != null)
                    {
                        // Best effort: when the API answers, the running core must list exactly these members.
                        foreach (var g in expect)
                        {
                            List<string> live = Verge.GroupMembers(g.Key);
                            if (live != null && !live.SequenceEqual(g.Value)) o.Loaded = false;
                        }
                    }
                    if (!o.Loaded) continue;
                }
                CoreCheck.Readiness r = CoreCheck.Ready();
                o.Egress = r.Service && r.Tun && r.Egress;
                o.Detail = !r.Service ? (CoreHost.Current.IsVerge ? L.T("Clash Verge 服务未运行", "The Clash Verge service is not running") : CoreHost.Current.DisplayStart + L.T("未运行", " is not running")) : !r.Tun ? L.T("虚拟网卡（TUN）未连接", "The virtual adapter (TUN) is not connected") : r.EgressDetail;
                if (o.Egress) break;
            }
            return o;
        }

        void OfferRollback(Outcome o, byte[] prev, string backup)
        {
            string what = !o.Loaded
                ? CoreHost.Current.DisplayStart + L.T("在 ", " did not load the new profile within ") + WaitSeconds + L.T(" 秒内未加载新配置。", " seconds.")
                : L.T("新配置已加载，但 ", "The new profile loaded, but overseas access stayed down for ") + WaitSeconds + L.T(" 秒内始终无法访问外网（", " seconds (") + o.Detail + L.T("）。", ").");
            DialogResult r = Dialog.Show(this,
                what + L.T("\n断网保护始终开启，不会泄漏真实 IP，但目前海外网站可能无法访问。\n\n是否恢复为修改前的配置？（推荐）", "\nProtection stays on, so the real IP does not leak, but overseas sites may be unreachable now.\n\nGo back to the profile from before the change? (recommended)"),
                "ClashGuard", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1,
                L.T("恢复修改前的配置", "Go back"), L.T("保留当前配置", "Keep this one"));
            if (r != DialogResult.Yes)
            {
                Done(false, what + L.T("\n已保留新配置。修改前的配置备份于 ", "\nThe new profile is kept. The previous one is backed up at ") + Path.GetFileName(backup) + L.T("。", "."));
                return;
            }
            Status(L.T("正在恢复修改前的配置…", "Putting back the previous profile…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try
                {
                    File.WriteAllBytes(_path, prev);
                    App.Log("nodes: rolled back");
                    DateTime t0 = DateTime.Now;
                    string err = CoreHost.ApplyProfile(_path, null, m => OnUi(() => Status(m)));
                    if (err != null) msg = L.T("已恢复修改前的配置，但：", "The previous profile is back, but: ") + err;
                    else
                    {
                        Outcome back = WaitLive(t0, new List<string>(), null);
                        msg = back.Egress ? L.T("已恢复修改前的配置，本次改动未保留。", "The previous profile is back; the changes were not kept.")
                                          : L.T("已恢复修改前的配置，但仍无法访问外网（", "The previous profile is back, but overseas access is still down (") + back.Detail + L.T("）。排查步骤见主界面的「遇到问题」页。", "). See the Help page in ClashGuard for what to try.");
                    }
                }
                catch (Exception e) { msg = L.T("恢复失败：", "Going back failed: ") + e.Message + L.T("。备份位于 ", ". The backup is at ") + backup; }
                OnUi(() => Done(false, msg));
            });
        }

        void Done(bool ok, string message)
        {
            Reload();
            SetBusy(false);
            Status(message, ok);
            if (_app != null) { _app.ExpectExitChange(); _app.RefreshNow(); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = null; // no focus ring on the first card until the keyboard is used
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing)
            {
                Dialog.Show(this, L.T("正在保存并检查，请等待完成后再关闭。", "Saving and checking; wait for it to finish before closing."), "ClashGuard");
                e.Cancel = true;
                return;
            }
            if (Pending && !_preview && e.CloseReason == CloseReason.UserClosing)
            {
                DialogResult r = Dialog.Show(this, L.T("以下改动尚未生效：\n• ", "These changes are not applied yet:\n• ") + string.Join("\n• ", PendingItems()),
                    L.T("ClashGuard · 不保存并关闭？", "ClashGuard · Close without saving?"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2,
                    L.T("不保存，关闭", "Close without saving"), L.T("返回", "Back"));
                if (r != DialogResult.Yes) { e.Cancel = true; return; }
            }
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ preview

        /// <summary>
        /// The scrolling body. Scrolling (wheel or bar) moves child windows by copying
        /// pixels, and a section that moved while the body re-laid out could leave a
        /// stale copy behind; repaint everything after a scroll.
        /// </summary>
        sealed class RepaintingFlowPanel : FlowLayoutPanel
        {
            public RepaintingFlowPanel() { DoubleBuffered = true; ResizeRedraw = true; Theme.DarkScroll(this); }

            protected override void OnScroll(ScrollEventArgs se)
            {
                base.OnScroll(se);
                Invalidate(true);
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                Invalidate(true);
            }
        }

        void SelectExit(string name)
        {
            for (int i = 0; i < _lstExits.Items.Count; i++)
                if (((ExitEntry)_lstExits.Items[i]).Name == name) _lstExits.SelectedIndex = i;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        readonly List<string> _wheelReport = new List<string>();

        /// <summary>ClashGuard.exe --preview-nodes &lt;profile&gt; [png]: no tray, never writes.</summary>
        public static NodesForm Preview(string profile, int column = 0)
        {
            return new NodesForm(null, profile, column);
        }

        // ------------------------------------------------------------ expiry

        void ToggleSaver()
        {
            if (_ed == null || _ed.Problem != null) return;
            try
            {
                if (_ed.SaverOn) _ed.RemoveSaver(); else _ed.AddSaver();
                SetHint(_hintMode, null, "");
            }
            catch (Exception e) { SetHint(_hintMode, false, e.Message); }
            Render();
        }

        /// <summary>A title and a line of text on the left, a switch on the right.</summary>
        static Control SwitchRow(int width, string title, string text, ToggleSwitch toggle)
        {
            var row = new Panel { Width = width, Margin = Ui.Pad(0, 10, 0, 4) };
            int tw = width - toggle.Width - Ui.Px(16);
            var t = new Label { Text = title, AutoSize = true, Font = Theme.Strong, UseMnemonic = false, Location = new Point(0, 0) };
            var d = Ui.Text(text, tw, Theme.Muted, Padding.Empty, Theme.Small);
            row.Controls.Add(t);
            row.Controls.Add(d);
            d.Location = new Point(0, t.Bottom + Ui.Px(2));
            row.Controls.Add(toggle);
            row.Height = Math.Max(d.Bottom, toggle.Height);
            toggle.Location = new Point(width - toggle.Width, Math.Max(0, (t.Height - toggle.Height) / 2));
            return row;
        }

        /// <summary>Applies edit ops (same syntax as --edit-profile) in memory, for screenshots.</summary>
        public void PreviewEdits(IEnumerable<string> ops)
        {
            foreach (string op in ops)
            {
                int eq = op.IndexOf('=');
                if (eq < 0) continue;
                string k = op.Substring(0, eq).Trim(), v = op.Substring(eq + 1).Trim();
                if (k == "add-jump" || k == "to-chain") { _tbJump.Text = v; AddJump(); }
                else if (k == "to-direct") { _ed.SwitchToDirect(); SetHint(_hintJump, true, L.T("将改为只用住宅，点击「保存并生效」后写入配置", "Switches to Residential only; click Save and apply to write it")); Render(); }
                else if (k == "jump-now")
                {
                    // Pretend the core uses this jump-group member (screenshots only).
                    _liveJumpNow = v;
                    _liveJumps = _ed.Jumps.Select(j => j.Name).ToList();
                    if (_liveState != 1) { _liveNow = _ed.ExitName ?? _ed.JumpGroup; _liveExits = new List<string>(_ed.ExitMembers); _liveState = 1; }
                    Render();
                }
                else if (k == "use-jump")
                {
                    for (int i = 0; i < _lstJumps.Items.Count; i++)
                        if (((JumpEntry)_lstJumps.Items[i]).Name == v) _lstJumps.SelectedIndex = i;
                    UseJump();
                }
                else if (k == "use-exit") { SelectExit(v); UseExit(); }
                else if (k == "mode") UseMode(v == "only", false);
                else if (k == "select-jump")
                {
                    for (int i = 0; i < _lstJumps.Items.Count; i++)
                        if (((JumpEntry)_lstJumps.Items[i]).Name == v) _lstJumps.SelectedIndex = i;
                }
                else if (k == "exit") { _tbExit.Text = v; ReplaceExit(); }
                else if (k == "add-exit") { _tbExit.Text = v; AddExit(); }
                else if (k == "select-exit") { SelectExit(v); }
                else if (k == "remove-exit") { SelectExit(v); RemoveExit(); }
                else if (k == "saver") ToggleSaver();
                else if (k == "now")
                {
                    // Pretend the core uses this residential (screenshots only).
                    _liveNow = v;
                    _liveExits = new List<string>(_ed.ExitMembers);
                    _liveState = 1;
                    Render();
                }
                else if (k == "scroll")
                {
                    // Scroll the page down by this many pixels (at 100%), to see the cards further down.
                    int px;
                    if (int.TryParse(v, out px)) { _body.AutoScrollPosition = new Point(0, Ui.Px(px)); _body.Invalidate(true); }
                }
                else if (k == "wheel")
                {
                    // Turn the wheel 3 notches down over a control and note whether the page
                    // scrolled (checks that no control keeps the wheel; previews only).
                    Control c = v == "jumps" ? _lstJumps : v == "exits" ? _lstExits : v == "routes" ? _lstRoutes :
                                v == "input" ? _tbJump : v == "mode" ? (Control)_rbVia : v == "card" ? _secJump : null;
                    if (c == null) continue;
                    int before = _body.VerticalScroll.Value;
                    Point at = c.PointToScreen(new Point(c.Width / 2, Math.Min(c.Height / 2, Ui.Px(20))));
                    SendMessage(c.Handle, 0x020A, (IntPtr)((-120 * 3) << 16), (IntPtr)((at.Y << 16) | (at.X & 0xFFFF)));
                    Application.DoEvents();
                    _wheelReport.Add(v + " " + before + "->" + _body.VerticalScroll.Value);
                    _body.AutoScrollPosition = new Point(0, 0);
                    Application.DoEvents();
                }
                else if (k == "wheel-report") File.WriteAllLines(v, _wheelReport);
                else if (k == "delay")
                {
                    // Pretend a 测速 result, "name:123" or "name:fail" (screenshots only).
                    int c = v.LastIndexOf(':');
                    if (c <= 0) continue;
                    string name = v.Substring(0, c), r = v.Substring(c + 1);
                    int ms;
                    _delays[name] = int.TryParse(r, out ms)
                        ? new DelayResult { Mark = ms < 500 ? Mark.Ok : Mark.Warn, Text = ms + " ms" }
                        : new DelayResult { Mark = Mark.Fail, Text = L.T("不可用", "Down"), Tip = L.T("测速未通过：", "Speed test failed: ") + r };
                    _lstJumps.Invalidate();
                    _lstExits.Invalidate();
                }
                else if (k == "add-route") { _tbRoute.Text = v; AddRoute(); }
                else if (k == "clip") OfferLink(v); // as if copied (screenshots only; the real clipboard is left alone)
                else if (k == "type-jump") { ShowInput(0, true); _tbJump.Text = v; }
                else if (k == "auto") ToggleAuto();
                else if (k == "move-jump")
                {
                    int c = v.LastIndexOf(':');
                    int to;
                    int from = c > 0 ? _ed.JumpOrder.IndexOf(v.Substring(0, c)) : -1;
                    if (from >= 0 && int.TryParse(v.Substring(c + 1), out to)) MoveJump(from, to);
                }
                else if (k == "open") ShowInput(v == "exit" ? 1 : v == "route" ? 2 : 0, true);
                else if (k == "replace-exit") { SelectExit(v); OpenReplace(); }
                else if (k == "hover-jump" || k == "hover-exit")
                {
                    // Show a row's buttons as if the mouse were over it (screenshots only).
                    EntryList l = k == "hover-jump" ? _lstJumps : _lstExits;
                    for (int i = 0; i < l.Items.Count; i++)
                    {
                        var je = l.Items[i] as JumpEntry;
                        var xe = l.Items[i] as ExitEntry;
                        if ((je != null && je.Name == v) || (xe != null && xe.Name == v)) l.PreviewHover(i);
                    }
                }
            }
        }
    }
}
