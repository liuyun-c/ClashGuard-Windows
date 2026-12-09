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
        readonly Control _jumpListRow, _modeRow;
        readonly EntryList _lstJumps, _lstExits, _lstRoutes;
        readonly TextBox _tbJump, _tbExit, _tbRoute, _tbExpiry, _tbQuota;
        readonly ToggleSwitch _tgSaver;   // 省流: heavy sites through the jump only
        readonly Control _saverRow;
        readonly Label _lbPath, _lbAfter, _lbRouteHelp, _lbJumpHelp, _lbJumpAdd, _lbModeTitle, _lbExitHelp;
        readonly RouteView _routeNow, _routeAfter;
        readonly Section _secJump, _secExit;
        // 直连 is picked (in use, or waiting for 保存并生效): the jumps are the exits themselves,
        // listed as one set, 直连节点; the residentials stay in the profile but are not shown.
        bool _directView;
        readonly StatusLine _hintMode, _hintJump, _hintExit, _hintRoute;
        readonly ChoiceCard _rbVia, _rbOnly;
        readonly FlatButton _btnUseJump, _btnRemoveJump, _btnAddJump, _btnUseExit, _btnRemoveExit, _btnAddExit, _btnExit,
                        _btnRemoveRoute, _btnAddRoute, _btnSave, _btnUndo, _btnClose, _btnTestJumps, _btnTestExits, _btnExpiry, _btnQuota;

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
                L.T("视频和下载网站（YouTube、Netflix、Steam、GitHub 下载等）只经过跳板、不经过住宅，以节省住宅流量；这些网站看到的是跳板的 IP。Claude 和其他网站不受影响。仅链式代理时可用。",
                    "Video and download sites (YouTube, Netflix, Steam, GitHub downloads and the like) go through the jump only, not the residential, to save its traffic; they see the jump's IP. Claude and other sites are not affected. Chained only."),
                _tgSaver);
            mode.Add(_saverRow);
            _hintMode = Hint(mw, false);
            mode.Add(_hintMode);
            _body.Controls.Add(mode);

            // 2. jumps (chain mode), or the way to switch to chain (direct mode)
            var jump = _secJump = new Section(cw, L.T("跳板节点", "Jump nodes"));
            int jw = jump.ContentWidth;
            _lbJumpHelp = Ui.Text("", jw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            jump.Add(_lbJumpHelp);
            _lstJumps = List(jw, 3, L.T("尚未添加跳板", "No jumps yet"));
            jump.Add(_lstJumps);
            _btnUseJump = Btn(L.T("使用", "Use this"), (s, e) => UseJump(), ButtonKind.Primary, Theme.GlyphCheck);
            _btnRemoveJump = Btn(L.T("删除", "Delete"), (s, e) => RemoveJump(), ButtonKind.Danger, Theme.GlyphDelete);
            _btnTestJumps = Btn(L.T("测速", "Test speed"), (s, e) => TestDelays(true), ButtonKind.Secondary, Theme.GlyphSpeed);
            _jumpListRow = Row(_btnUseJump, _btnRemoveJump, _btnTestJumps);
            jump.Add(_jumpListRow);
            _lbJumpAdd = Ui.Text("", jw, Theme.Muted, Ui.Pad(0, 10, 0, 4), Theme.Small);
            jump.Add(_lbJumpAdd);
            _btnAddJump = Btn(L.T("添加", "Add"), (s, e) => AddJump(), ButtonKind.Secondary, Theme.GlyphAdd);
            _btnAddJump.MinimumSize = new Size(Ui.Px(130), 0);
            _tbJump = Input(jump, L.T("粘贴分享链接：hysteria2:// vless:// trojan:// ss:// vmess://", "Paste a share link: hysteria2:// vless:// trojan:// ss:// vmess://"), _btnAddJump);
            _hintJump = Hint(jw);
            jump.Add(_hintJump);
            _body.Controls.Add(jump);

            // 3. residential exits (through the jump); one in use
            var exit = _secExit = new Section(cw, L.T("住宅出口", "Residential exits"));
            int xw = exit.ContentWidth;
            // one line in both modes (in 直连 the card stays, so the page does not jump when switching)
            _lbExitHelp = Ui.Text("", xw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            exit.Add(_lbExitHelp);
            _lstExits = List(xw, 3, L.T("尚未添加住宅出口", "No residential exits yet"));
            exit.Add(_lstExits);
            _btnUseExit = Btn(L.T("使用", "Use this"), (s, e) => UseExit(), ButtonKind.Primary, Theme.GlyphCheck);
            _btnRemoveExit = Btn(L.T("删除", "Delete"), (s, e) => RemoveExit(), ButtonKind.Danger, Theme.GlyphDelete);
            _btnTestExits = Btn(L.T("测速", "Test speed"), (s, e) => TestDelays(false), ButtonKind.Secondary, Theme.GlyphSpeed);
            exit.Add(Row(_btnUseExit, _btnRemoveExit, _btnTestExits));
            // the selected residential's service end: a tray reminder 3 days before (kept by ClashGuard, not in the profile)
            exit.Add(Ui.Text(L.T("选中住宅的到期日：到期前 3 天在托盘提醒，留空则不提醒", "The selected residential's expiry date: a tray reminder 3 days before; leave empty for none"), xw, Theme.Muted, Ui.Pad(0, 10, 0, 4), Theme.Small));
            _btnExpiry = Btn(L.T("记录到期日", "Save the date"), (s, e) => SaveExpiry(), ButtonKind.Secondary, Theme.GlyphCalendar);
            var expiryBox = new InputBox(Ui.Px(240), L.T("例如 2027-01-15 或 30 天", "e.g. 2027-01-15 or 30 days")) { Margin = Padding.Empty };
            _tbExpiry = expiryBox.Box;
            _btnExpiry.Margin = Ui.Pad(8, 1, 0, 0);
            exit.Add(Row(expiryBox, _btnExpiry));
            // and its traffic quota: reminders at 80% and 100% of what went through it since (Traffic counts it)
            exit.Add(Ui.Text(L.T("选中住宅的流量额度：用量达到 80% 和 100% 时在托盘提醒，留空则不提醒", "The selected residential's traffic quota: tray reminders at 80% and 100% of it; leave empty for none"), xw, Theme.Muted, Ui.Pad(0, 10, 0, 4), Theme.Small));
            _btnQuota = Btn(L.T("记录额度", "Save the quota"), (s, e) => SaveQuota(), ButtonKind.Secondary, Theme.GlyphChart);
            var quotaBox = new InputBox(Ui.Px(240), L.T("例如 50 GB，留空则不提醒", "e.g. 50 GB; empty for none")) { Margin = Padding.Empty };
            _tbQuota = quotaBox.Box;
            _btnQuota.Margin = Ui.Pad(8, 1, 0, 0);
            exit.Add(Row(quotaBox, _btnQuota));
            exit.Add(Ui.Text(L.T("添加或更换：host:端口:用户名:密码，或 socks5:// 链接", "Add or replace: host:port:username:password, or a socks5:// link"), xw, Theme.Muted, Ui.Pad(0, 10, 0, 4), Theme.Small));
            _btnAddExit = Btn(L.T("添加为新出口", "Add as new exit"), (s, e) => AddExit(), ButtonKind.Secondary, Theme.GlyphAdd);
            _btnExit = Btn(L.T("更换选中的", "Replace selected"), (s, e) => ReplaceExit(), ButtonKind.Secondary, Theme.GlyphSwitch);
            _tbExit = Input(exit, L.T("host:端口:用户名:密码", "host:port:username:password"), _btnAddExit, _btnExit);
            _hintExit = Hint(xw);
            exit.Add(_hintExit);
            _body.Controls.Add(exit);

            // 4. routes
            var routes = new Section(cw, L.T("指纹浏览器用的住宅", "Residentials used by antidetect browsers"));
            int rw = routes.ContentWidth;
            _lbRouteHelp = Ui.Text("", rw, Theme.Muted, Ui.Pad(0, 0, 0, 8));
            routes.Add(_lbRouteHelp);
            _lstRoutes = List(rw, 2, L.T("无", "None"));
            routes.Add(_lstRoutes);
            _btnRemoveRoute = Btn(L.T("删除选中的地址", "Delete the selected address"), (s, e) => RemoveRoute(), ButtonKind.Danger, Theme.GlyphDelete);
            routes.Add(Row(_btnRemoveRoute));
            routes.Add(Ui.Text(L.T("添加：住宅的 IP 或域名", "Add: the residential's IP or domain"), rw, Theme.Muted, Ui.Pad(0, 10, 0, 4), Theme.Small));
            _btnAddRoute = Btn(L.T("添加", "Add"), (s, e) => AddRoute(), ButtonKind.Secondary, Theme.GlyphAdd);
            _btnAddRoute.MinimumSize = new Size(Ui.Px(120), 0);
            _tbRoute = Input(routes, L.T("例如 203.0.113.7 或 res.example.com", "For example 203.0.113.7 or res.example.com"), _btnAddRoute);
            _hintRoute = Hint(rw);
            routes.Add(_hintRoute);
            _body.Controls.Add(routes);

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
            _tbJump.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddJump(); } };
            _tbRoute.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddRoute(); } };
            _tbExpiry.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveExpiry(); } };
            _tbQuota.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveQuota(); } };
            _lstJumps.SelectedIndexChanged += (s, e) => UpdateButtons();
            _lstExits.SelectedIndexChanged += (s, e) => { UpdateButtons(); ShowExpiry(); ShowQuota(); };
            _lstRoutes.SelectedIndexChanged += (s, e) => UpdateButtons();
            _clipTimer.Tick += (s, e) => CheckClipboard();
            _clipTimer.Start();
            _liveRetry.Tick += (s, e) =>
            {
                // Not while saving: that flow asks the core itself and reloads at the end.
                if (_liveState == 2 && !_busy && !_liveAsking && !IsDisposed) QueryLive(true);
                else if (_liveState != 2) _liveRetry.Stop();
            };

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
            if (j != null && j.Auto) return DescribeAuto(j);
            if (j != null)
                return WithDelay(new EntryRow
                {
                    Title = j.Name,
                    Detail = j.Dead ? L.T("验收测试 9 使用的失效节点，不会被选用，不可删除", "The dead node for acceptance check 9: never picked, cannot be deleted") : !j.IsProxy ? L.T("代理组", "A group") :
                             j.Type + " · " + j.Server + ":" + j.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Badge = j.InUse ? L.T("使用中", "In use") : j.Pending ? L.T("保存后使用", "After saving") : null,
                    BadgeMark = j.InUse ? Mark.Ok : Mark.Info,
                    Dim = j.Dead,
                }, j.Name);
            var x = o as ExitEntry;
            if (x != null)
                return WithDelay(new EntryRow
                {
                    Title = x.Name,
                    Detail = L.T("住宅 SOCKS5 · ", "Residential SOCKS5 · ") + x.Host + ":" + x.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                             (x.User.Length > 0 ? L.T(" · 账号 ", " · user ") + x.User : L.T(" · 无账号", " · no user")) + ExpiryNote(x),
                    Badge = x.InUse ? L.T("使用中", "In use") : x.Pending ? L.T("保存后使用", "After saving") : null,
                    BadgeMark = x.InUse ? Mark.Ok : Mark.Info,
                }, x.Name);
            var r = o as RouteEntry;
            if (r != null)
                return new EntryRow { Title = r.Host, Detail = r.IsExit ? L.T("住宅出口的地址，不可删除", "A residential exit's address: cannot be deleted") : L.T("经跳板连接", "Goes through the jump to reach it"), Badge = r.IsExit ? L.T("出口", "Exit") : null, BadgeMark = Mark.None };
            return null;
        }

        /// <summary>The real jump nodes of the jump group (not the dead node, not 自动切换).</summary>
        int RealJumps { get { return _ed == null ? 0 : _ed.Jumps.Count(x => x.IsProxy && !x.Dead && !x.Auto); } }

        /// <summary>
        /// 跳板自动切换 in the jump list: shown in 链式代理 even before the profile has it (使用
        /// adds it), dimmed in 直连, where the jump is the exit and switching would change its IP.
        /// </summary>
        EntryRow DescribeAuto(JumpEntry j)
        {
            string how = L.T("跳板失效时按顺序换用下一个，住宅出口 IP 不变", "When a jump fails, the next one is used in order; the residential exit IP stays");
            string detail =
                _directView ? L.T("直连模式下不可用：自动切换会改变出口 IP", "Not in Direct: switching would change the exit IP") :
                j.Virtual && RealJumps < 2 ? L.T("添加第二个跳板后可用", "Available once there are two jumps") :
                j.InUse && j.AutoNow != null ? L.T("当前经过「", "Now through \"") + j.AutoNow + L.T("」；", "\"; ") + how :
                how;
            return new EntryRow
            {
                Title = L.T("自动切换", "Automatic"),
                Detail = detail,
                Badge = j.InUse ? L.T("使用中", "In use") : j.Pending ? L.T("保存后使用", "After saving") : null,
                BadgeMark = j.InUse ? Mark.Ok : Mark.Info,
                Dim = _directView || (j.Virtual && RealJumps < 2),
            };
        }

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
            if (_liveState != 1) { SetHint(hint, false, L.T("无法连接 Clash 内核，暂时无法测速，请确认 Clash Verge 已启动。", "Cannot reach the Clash core, so speed tests cannot run. Make sure Clash Verge is running.")); return; }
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
            SetHint(hint, null, started == 0 ? L.T("没有可测速的节点（新添加的节点需先「保存并生效」）。", "No node to test (new ones need Save and apply first).") :
                jumps ? L.T("测量经该跳板访问网站的耗时，仅测速，不切换线路。", "Measures how long a site takes to open through this jump. It only tests and does not switch the jump in use.")
                      : L.T("测量经当前跳板和该住宅访问网站的耗时，仅测速，不切换线路。", "Measures how long a site takes to open through the current jump and then this residential. It only tests and does not switch the residential in use."));
            _lstJumps.Invalidate();
            _lstExits.Invalidate();
            UpdateButtons();
        }

        /// <summary>A text box with its buttons on the right, filling the section width.</summary>
        static TextBox Input(Section s, string placeholder, params FlatButton[] buttons)
        {
            int bw = 0;
            foreach (FlatButton b in buttons) bw += b.Width + Ui.Px(8);
            var box = new InputBox(s.ContentWidth - bw, placeholder) { Margin = Padding.Empty };
            var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 2) };
            row.Controls.Add(box);
            foreach (FlatButton b in buttons) { b.Margin = Ui.Pad(8, 1, 0, 0); row.Controls.Add(b); }
            s.Add(row);
            return box.Box;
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
            // Claude 闸门 is on but Claude's rules go straight to the exit group: add the group it
            // switches (pending too; Claude keeps going through the same exit until it acts).
            if (_ed != null && _ed.Problem == null && ClaudeGate.Enabled && _ed.ClaudeGateMissing)
            {
                try { _ed.AddClaudeGate(); }
                catch (Exception e) { App.Log("claude gate group: " + e.Message); }
            }
            SetHint(_hintJump, null, "");
            SetHint(_hintExit, null, "");
            SetHint(_hintRoute, null, "");
            Render();
            QueryLive();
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
            if (_switchJumpAfterSave != null) items.Add(L.T("切换到", "Switch to ") + JumpLabel(_switchJumpAfterSave));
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
            if (_preview && _liveState != 1) return L.T("预览模式，不读取 Clash 内核", "Preview mode: the Clash core is not read");
            if (_liveState == 0) return L.T("正在读取…", "Reading…");
            if (_liveState == 2) return L.T("无法连接 Clash 内核，连接恢复后自动刷新", "Cannot reach the Clash core; refreshes once it connects");
            if (_liveNow == null) return L.T("Clash 内核未返回正在使用的节点", "The Clash core did not return the node in use");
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
            _jumpListRow.Visible = !direct;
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
                // 自动切换 not in the profile yet: offered in its place, before the dead node.
                bool virt = jumpsOk && _ed.AutoJumpGroup == null;
                foreach (JumpEntry j in _ed.Jumps)
                {
                    if (virt && j.Dead) { _lstJumps.Items.Add(new JumpEntry { Auto = true, Virtual = true }); virt = false; }
                    j.InUse = _liveState == 1 && _liveJumpNow != null && j.Name == _liveJumpNow;
                    j.Pending = j.Name == _switchJumpAfterSave;
                    if (j.Auto) j.AutoNow = _liveAutoNow;
                    _lstJumps.Items.Add(j);
                }
                if (virt) _lstJumps.Items.Add(new JumpEntry { Auto = true, Virtual = true });
            }
            if (jsel >= 0 && jsel < _lstJumps.Items.Count) _lstJumps.SelectedIndex = jsel;
            _lstJumps.EndUpdate();
            if (direct)
            {
                _lbJumpHelp.Text = L.T("当前没有跳板。粘贴跳板的分享链接，点击「改成链式代理」并保存后，线路变为 本机 → 跳板 → 住宅。", "There is no jump now. Paste a jump's share link, click Switch to Chained and save, and it becomes PC → jump → residential.");
                _lbJumpHelp.ForeColor = Theme.Muted;
                _lbJumpAdd.Text = L.T("跳板分享链接", "Jump share link");
                _btnAddJump.Text = L.T("改成链式代理", "Switch to Chained");
            }
            else
            {
                // Only a problem is shown here (also in 直连, where a line of help would move the
                // list): the route rows and 「使用中」 say the rest.
                _lbJumpHelp.Text = ok && _ed.JumpProblem != null ? _ed.JumpProblem : "";
                _lbJumpHelp.ForeColor = Theme.BadText;
                _lbJumpAdd.Text = _directView ? L.T("添加节点：粘贴分享链接", "Add a node: paste a share link") : L.T("添加跳板：粘贴分享链接", "Add a jump: paste a share link");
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
            _lstExits.EmptyText = ok && _ed.JumpOnlyOption ? L.T("尚未添加住宅出口。在下方粘贴住宅地址后点击「添加为新出口」", "No residential exit yet. Paste a residential below and click Add as new exit") : L.T("尚未添加住宅出口", "No residential exits yet");
            _lstExits.EndUpdate();

            _lstRoutes.BeginUpdate();
            _lstRoutes.Items.Clear();
            if (ok) foreach (RouteEntry r in _ed.Routes) _lstRoutes.Items.Add(r);
            _lstRoutes.EndUpdate();
            _lbRouteHelp.Text = L.T("AdsPower 等指纹浏览器中直接配置了住宅代理时，在此添加该住宅的地址，浏览器连接它时将先经过跳板。","If a browser like AdsPower has a residential proxy filled in directly, add that residential's address here, and the browser goes through the jump to reach it.");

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
            var j = _lstJumps.SelectedItem as JumpEntry;
            var x = _lstExits.SelectedItem as ExitEntry;
            var r = _lstRoutes.SelectedItem as RouteEntry;
            // 用这个 on the one in use takes back a pending switch.
            _btnUseJump.Enabled = jumps && j != null && !j.Dead &&
                                  (j.Auto ? !_directView && (j.Virtual ? RealJumps >= 2 : true) : true) &&
                                  (j.InUse ? _switchJumpAfterSave != null : j.Virtual || j.Name != _switchJumpAfterSave);
            _btnRemoveJump.Enabled = jumps && j != null && !j.Dead && !j.Virtual;
            _btnAddJump.Enabled = jumps || (ok && !_ed.Chain);
            _tbJump.Enabled = _btnAddJump.Enabled;
            _rbOnly.Enabled = jumps;
            _rbVia.Enabled = jumps && _ed.Exits.Count > 0;
            _btnUseExit.Enabled = ok && x != null && (x.InUse ? _switchExitAfterSave != null : x.Name != _switchExitAfterSave);
            // The last residential may go when 「只用跳板」 is there to fall back on.
            _btnRemoveExit.Enabled = ok && x != null && (_ed.Exits.Count > 1 || _ed.JumpOnlyOption);
            _btnAddExit.Enabled = ok;
            _btnExit.Enabled = ok && (x != null || _ed.Exits.Count == 1);
            _btnExpiry.Enabled = _tbExpiry.Enabled = ok && x != null;
            _btnQuota.Enabled = _tbQuota.Enabled = ok && x != null;
            _tgSaver.Enabled = jumps && !_directView;
            _btnRemoveRoute.Enabled = ok && r != null && !r.IsExit;
            _btnAddRoute.Enabled = ok;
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
            try
            {
                JumpNode n = LinkParser.ParseJump(_tbJump.Text);
                bool toChain = !_ed.Chain;
                string sameServer = null;
                if (toChain) _ed.SwitchToChain(new[] { n });
                else sameServer = _ed.AddJump(n);
                _addedJumps.Add(n.Name);
                _tbJump.Clear();
                SetHint(_hintJump, true, toChain
                    ? L.T("将改为链式代理（跳板「", "Switches to Chained (jump \"") + n.Name + L.T("」），点击「保存并生效」后写入配置", "\"); click Save and apply to write it")
                    : L.T("已加入「", "Added \"") + n.Name + L.T("」", "\"") + (sameServer != null ? L.T("（与「", " (on the same server as \"") + sameServer + L.T("」为同一服务器、不同账号）", "\" with another account)") : "") +
                      L.T("，点击「保存并生效」后写入配置", "; click Save and apply to write it"));
            }
            catch (FormatException e) { SetHint(_hintJump, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        void RemoveJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (j == null || !_btnRemoveJump.Enabled) return;
            if (j.Auto) { RemoveAuto(j); return; }
            try
            {
                _ed.RemoveJump(j.Name);
                _addedJumps.Remove(j.Name);
                if (_switchJumpAfterSave == j.Name) _switchJumpAfterSave = null;
                JumpEntry next = _ed.Jumps.FirstOrDefault(x => !x.Dead);
                SetHint(_hintJump, true, L.T("已删除「", "Deleted \"") + j.Name + L.T("」，点击「保存并生效」后写入配置", "\"; click Save and apply to write it") +
                    (j.InUse && next != null && _switchJumpAfterSave == null ? L.T("（保存后改用", " (after saving, uses ") + JumpLabel(next.Name) + L.T("）", ")") : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        string JumpLabel(string name)
        {
            if (name != null && _ed != null && name == _ed.AutoJumpGroup) return L.T("「跳板自动切换」", "\"automatic jump switching\"");
            return (_directView ? L.T("节点「", "node \"") : L.T("跳板「", "jump \"")) + name + L.T("」", "\"");
        }

        /// <summary>The first real jump: what 自动切换 uses now when known, else the first in the list.</summary>
        string ConcreteJump()
        {
            if (_liveAutoNow != null && _ed.Jumps.Any(x => x.Name == _liveAutoNow && x.IsProxy && !x.Dead)) return _liveAutoNow;
            JumpEntry first = _ed.Jumps.FirstOrDefault(x => x.IsProxy && !x.Dead && !x.Auto);
            return first != null ? first.Name : null;
        }

        /// <summary>
        /// 使用 on 自动切换: the first time it adds the fallback group to the profile (pending, like
        /// every edit); then it is picked like a jump. With an IP-whitelisted residential, every
        /// jump's IP must be on the list: said in the hint.
        /// </summary>
        void UseAuto(JumpEntry j)
        {
            if (_directView) { SetHint(_hintJump, false, L.T("直连模式下不可使用自动切换：节点即出口，切换会改变出口 IP", "Not in Direct: the node is the exit, so switching would change the exit IP")); return; }
            string name = j.Name;
            if (j.Virtual)
            {
                try { name = _ed.AddAutoJump(); }
                catch (Exception e) { SetHint(_hintJump, false, e.Message); Render(); return; }
            }
            _switchJumpAfterSave = j.InUse ? null : name;
            bool whitelist = _ed.Exits.Any(x => x.User.Length == 0);
            SetHint(_hintJump, true, j.InUse ? "" :
                L.T("保存并生效后，跳板失效时按顺序自动换用下一个，住宅出口 IP 不变", "After Save and apply, a failed jump is replaced by the next one in order; the residential exit IP stays") +
                (whitelist ? L.T("；住宅使用 IP 白名单时，需将所有跳板的 IP 加入白名单", "; with an IP-whitelisted residential, every jump's IP must be on the list") : ""));
            Render();
        }

        /// <summary>删除 on 自动切换: its group leaves the profile; if it was in use, the jump it used stays in use.</summary>
        void RemoveAuto(JumpEntry j)
        {
            try
            {
                _ed.RemoveAutoJump();
                if (_switchJumpAfterSave == j.Name) _switchJumpAfterSave = null;
                string keep = j.InUse ? ConcreteJump() : null;
                if (keep != null) _switchJumpAfterSave = keep;
                SetHint(_hintJump, true, L.T("已移除跳板自动切换", "Automatic jump switching removed") +
                    (keep != null ? L.T("，保存后固定使用", "; after saving it stays on ") + JumpLabel(keep) : "") +
                    (_ed.Dirty ? L.T("，点击「保存并生效」后写入配置", "; click Save and apply to write it") : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        /// <summary>
        /// 「用这个」 on a jump: the jump the residentials (and 只用跳板) go through. It waits
        /// for 保存并生效; the one in use takes back a pending switch.
        /// </summary>
        void UseJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (j == null || !_btnUseJump.Enabled) return;
            if (j.Auto) { UseAuto(j); return; }
            _switchJumpAfterSave = j.InUse ? null : j.Name;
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

        void ReplaceExit()
        {
            if (!_btnExit.Enabled) return;
            ExitEntry x = TargetExit();
            if (x == null) { SetHint(_hintExit, false, L.T("请先在上方列表中选中要更换的住宅出口", "First select the residential exit to replace in the list above")); return; }
            if (IsJumpLink(_tbExit.Text.Trim())) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try
            {
                Residential r = LinkParser.ParseResidential(_tbExit.Text);
                _ed.ReplaceExit(x.Name, r);
                _tbExit.Clear();
                SetHint(_hintExit, true, (_ed.Exits.Count > 1 ? L.T("「", "\"") + x.Name + L.T("」", "\"") : L.T("住宅出口", "The residential exit")) + L.T("将更换为 ", " becomes ") + r.Host + ":" + r.Port +
                    L.T("，点击「保存并生效」后写入配置", "; click Save and apply to write it"));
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
                _tbExit.Clear();
                // The first residential of a 「只用跳板」 deploy is what it was added for: use it
                // after the save (picking 「只用跳板」 again takes that back).
                if (first) _switchExitAfterSave = name;
                SetHint(_hintExit, true, L.T("已加入「", "Added \"") + name + L.T("」，点击「保存并生效」后写入配置", "\"; click Save and apply to write it") +
                    (first ? L.T("，保存后改为链式代理（本机 → 跳板 → 住宅 → 网站）", "; after saving it switches to Chained (PC → jump → residential → site)") : ""));
            }
            catch (FormatException e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        void RemoveExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || !_btnRemoveExit.Enabled) return;
            try
            {
                bool inUse = x.InUse;
                _ed.RemoveExit(x.Name);
                _addedExits.Remove(x.Name);
                if (_switchExitAfterSave == x.Name) _switchExitAfterSave = null;
                SetHint(_hintExit, true, L.T("已删除「", "Deleted \"") + x.Name + L.T("」，点击「保存并生效」后写入配置", "\"; click Save and apply to write it") +
                    (!inUse ? "" : _ed.Exits.Count > 0 ? L.T("（保存后改用「", " (after saving, uses \"") + _ed.Exits[0].Name + L.T("」）", "\")") : L.T("（保存后改为直连）", " (after saving, switches to Direct)")));
            }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        /// <summary>「用这个」 on a residential: use it (经过住宅, also when 只用跳板 was on) after 保存并生效.</summary>
        void UseExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || !_btnUseExit.Enabled) return;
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
            if (_liveState != 1 || _liveExits == null) { Status(L.T("无法连接 Clash 内核，暂时无法切换线路，请确认 Clash Verge 已启动后重试。", "Cannot reach the Clash core, so the route cannot be switched. Make sure Clash Verge is running and try again."), false); QueryLive(); return; }
            string jumpGroup = _ed.JumpGroup, exitGroup = _ed.ExitGroup;
            string jump = _switchJumpAfterSave, exit = _switchExitAfterSave;
            string reload = L.T("尚未加载到 Clash：Clash Verge 可能仍在使用旧配置，请重启 Clash Verge 后重试", "Not loaded into Clash yet: Clash Verge may still use the old profile. Restart it and try again");
            if (jump != null && (_liveJumps == null || !_liveJumps.Contains(jump))) { Status(JumpLabel(jump) + reload, false); return; }
            if (exit != null && !_liveExits.Contains(exit)) { Status(ExitLabel(exit) + reload, false); return; }

            var picks = new List<KeyValuePair<string, string>>();
            if (jump != null) picks.Add(new KeyValuePair<string, string>(jumpGroup, jump));
            if (exit != null) picks.Add(new KeyValuePair<string, string>(exitGroup, exit));
            List<string> residentials = _ed.Exits.Select(x => x.Name).ToList();
            string exitAfter = exit ?? _liveNow;
            string done = (exitAfter != null ? L.T("已切换：", "Switched: ") + Route(exitAfter, jump ?? _liveJumpNow) : L.T("已切换到", "Switched to ") + JumpLabel(jump)) + "\n";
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
                foreach (var p in picks)
                {
                    bool unknown;
                    string rec = Verge.RecordedSelection(p.Key, out unknown);
                    if (unknown) note = L.T("\n注意：无法识别 Clash Verge 的 profiles.yaml 格式，", "\nNote: Clash Verge's profiles.yaml has an unknown format, so ") + Redo(picks);
                    else if (rec != null && rec != p.Value) stale.Add(p);
                }
                if (stale.Count > 0)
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
                    (closed > 0 ? L.T("\n旧连接已断开，刷新网页即可使用新线路。", "\nOld connections were dropped; reload the page to use the new route.") : "") + note;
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
                _tbRoute.Clear();
                SetHint(_hintRoute, true, L.T("已加入 ", "Added ") + host + L.T("，点击「保存并生效」后写入配置", "; click Save and apply to write it"));
            }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
            Render();
        }

        void RemoveRoute()
        {
            var r = _lstRoutes.SelectedItem as RouteEntry;
            if (r == null) return;
            try
            {
                _ed.RemoveRoute(r.Host);
                SetHint(_hintRoute, true, L.T("已删除 ", "Deleted ") + r.Host + L.T("，点击「保存并生效」后写入配置", "; click Save and apply to write it"));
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
            if (disposing) { _liveRetry.Dispose(); _clipTimer.Dispose(); }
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
                    L.T("配置文件刚被其他程序修改过（例如在 Clash Verge 中编辑）。\n为避免覆盖这些修改，本次未保存。\n\n请点击「撤销改动」重新读取配置后再修改。", "The profile was just changed by another program (edited in Clash Verge, for example).\nTo avoid overwriting that, nothing was saved.\n\nClick Undo changes to read the profile again, then make your changes once more."),
                    "ClashGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_app != null) _app.ExpectExitChange();
            SetBusy(true);
            Status(L.T("正在使用 Clash Verge 内核校验新配置…", "Checking the new profile with Clash Verge's core…"));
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
            string summary = string.Join("\n• ", _ed.Changes);
            int changeCount = _ed.Changes.Count;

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

                // 2. Back up, write, restart Clash Verge.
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
                App.Log("nodes: profile written (" + changeCount + " changes), restarting Clash Verge");
                OnUi(() => Status((skipped != null ? L.T("（未进行内核校验：", "(no core check: ") + skipped + L.T("）\n", ")\n") : L.T("内核校验通过，已写入。", "The core check passed; written.")) + L.T("正在重启 Clash Verge 加载新配置…", "Restarting Clash Verge to load the new profile…")));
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
                string restartErr = Verge.Restart(whileStopped, m => OnUi(() => Status(m)));
                if (restartErr != null)
                {
                    OnUi(() => Done(false, L.T("配置已写入（旧配置备份在 ", "The profile is written (the old one is backed up at ") + Path.GetFileName(backup) + L.T("），但：", "), but: ") + restartErr));
                    return;
                }

                // 3. Wait until the regenerated runtime config has the new nodes and the internet works.
                OnUi(() => Status(L.T("Clash Verge 已重启，正在等待加载新配置并测试外网（最长 ", "Clash Verge restarted; waiting for it to load the new profile and testing overseas access (up to ") + WaitSeconds + L.T(" 秒）…", " seconds)…")));
                Outcome o = WaitLive(t0, needles, expect);
                if (!o.Loaded || !o.Egress)
                {
                    OnUi(() => OfferRollback(o, prev, backup));
                    return;
                }

                // 4. Report: latency of each new jump, and the exit IP when the exit changed.
                var sb = new StringBuilder(L.T("已生效（Clash Verge 已加载新配置，外网正常）：\n• ", "Applied (Clash Verge loaded the new profile, and overseas access works):\n• ") + summary);
                foreach (string name in added)
                {
                    if (expectMembers == null || !expectMembers.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n跳板「", "\nJump \"") + name + L.T("」", "\"") + (ms.HasValue ? L.T("延迟 ", "latency ") + ms.Value + " ms ✓" : L.T("测速未通过：", "Speed test failed: ") + why + L.T("（链接可能有误，或节点未运行）", " (the link may be wrong, or the node is down)")));
                }
                foreach (string name in addedExits)
                {
                    if (!exits.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n住宅出口「", "\nResidential exit \"") + name + L.T("」", "\"") + (ms.HasValue
                        ? L.T("延迟 ", "latency ") + ms.Value + " ms ✓"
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
                        sb.Append(L.T("\n已切换到", "\nSwitched to ") + JumpLabel(switchJump));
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
                        sb.Append(L.T("\n已切换到", "\nSwitched to ") + switchExitLabel);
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
                            : L.T("\n暂未测得海外出口，托盘图标稍后更新。", "\nThe overseas exit has not tested yet; the tray icon updates later."));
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
                o.Detail = !r.Service ? L.T("Clash Verge 服务未运行", "The Clash Verge service is not running") : !r.Tun ? L.T("虚拟网卡（TUN）未连接", "The virtual adapter (TUN) is not connected") : r.EgressDetail;
                if (o.Egress) break;
            }
            return o;
        }

        void OfferRollback(Outcome o, byte[] prev, string backup)
        {
            string what = !o.Loaded
                ? L.T("Clash Verge 在 ", "Clash Verge did not load the new profile within ") + WaitSeconds + L.T(" 秒内未加载新配置。", " seconds.")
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
            Status(L.T("正在恢复修改前的配置并重启 Clash Verge…", "Putting back the previous profile and restarting Clash Verge…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try
                {
                    File.WriteAllBytes(_path, prev);
                    App.Log("nodes: rolled back");
                    DateTime t0 = DateTime.Now;
                    string err = Verge.Restart(null, m => OnUi(() => Status(m)));
                    if (err != null) msg = L.T("已恢复修改前的配置，但：", "The previous profile is back, but: ") + err;
                    else
                    {
                        Outcome back = WaitLive(t0, new List<string>(), null);
                        msg = back.Egress ? L.T("已恢复修改前的配置，外网正常。本次改动未保留。", "The previous profile is back, and overseas access works. The changes were not kept.")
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
            if (Expiry.Preview == null) Expiry.Preview = new Dictionary<string, DateTime>(); // never the real file
            if (Expiry.PreviewQuota == null) Expiry.PreviewQuota = new Dictionary<string, Tuple<double, DateTime>>();
            if (Traffic.PreviewUsed == null) Traffic.PreviewUsed = new Dictionary<string, long>();
            return new NodesForm(null, profile, column);
        }

        // ------------------------------------------------------------ expiry

        static string ExpiryNote(ExitEntry x)
        {
            DateTime? d = Expiry.Get(x);
            DateTime since;
            double? q = Expiry.Quota(x, out since);
            return (d.HasValue ? " · " + Expiry.Describe(d.Value) : "") +
                   (q.HasValue ? L.T(" · 流量 ", " · traffic ") + Traffic.Size(Traffic.UsedSince(Expiry.Key(x), since)) + " / " + Expiry.QuotaText(q.Value) : "");
        }

        /// <summary>The selected residential's quota in the box.</summary>
        void ShowQuota()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            DateTime since;
            double? q = x == null ? null : Expiry.Quota(x, out since);
            _tbQuota.Text = q.HasValue ? Expiry.QuotaText(q.Value) : "";
        }

        void SaveQuota()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null) { SetHint(_hintExit, false, L.T("请先在上方选择一个住宅。", "Select a residential above first.")); return; }
            double? gb;
            if (!Expiry.TryParseQuota(_tbQuota.Text, out gb))
            {
                SetHint(_hintExit, false, L.T("无法识别的额度：请输入 50、50 GB、1.5 TB 或 800 MB。", "Not a quota: enter 50, 50 GB, 1.5 TB or 800 MB."));
                return;
            }
            try { Expiry.SetQuota(x, gb); }
            catch (Exception e)
            {
                SetHint(_hintExit, false, L.T("未能记录：", "Could not save it: ") + e.Message);
                return;
            }
            _tbQuota.Text = gb.HasValue ? Expiry.QuotaText(gb.Value) : "";
            _lstExits.Invalidate();
            SetHint(_hintExit, true, gb.HasValue
                ? L.T("已记录：住宅「" + x.Name + "」的额度为 " + Expiry.QuotaText(gb.Value) + "，从今天起计算用量。续费或重置额度后请重新记录。", "Saved: the residential \"" + x.Name + "\" has " + Expiry.QuotaText(gb.Value) + "; use is counted from today. Save it again after a top-up.")
                : L.T("已清除住宅「" + x.Name + "」的流量额度。", "The quota of \"" + x.Name + "\" is cleared."));
        }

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

        /// <summary>The selected residential's date in the box.</summary>
        void ShowExpiry()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            DateTime? d = x == null ? null : Expiry.Get(x);
            _tbExpiry.Text = d.HasValue ? d.Value.ToString("yyyy-MM-dd") : "";
        }

        void SaveExpiry()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null) { SetHint(_hintExit, false, L.T("请先在上方选择一个住宅。", "Select a residential above first.")); return; }
            DateTime? d;
            if (!Expiry.TryParse(_tbExpiry.Text, out d))
            {
                SetHint(_hintExit, false, L.T("无法识别的日期：请输入 2027-01-15、1-15 或 30 天。", "Not a date: enter 2027-01-15, 1-15 or 30 days."));
                return;
            }
            try { Expiry.Set(x, d); }
            catch (Exception e)
            {
                SetHint(_hintExit, false, L.T("未能记录：", "Could not save it: ") + e.Message);
                return;
            }
            _tbExpiry.Text = d.HasValue ? d.Value.ToString("yyyy-MM-dd") : "";
            _lstExits.Invalidate();
            SetHint(_hintExit, true, d.HasValue
                ? L.T("已记录：住宅「" + x.Name + "」" + Expiry.Describe(d.Value) + ((d.Value - DateTime.Today).Days > Expiry.RemindDays ? "，到期前 3 天在托盘提醒。" : "。"), "Saved: the residential \"" + x.Name + "\" " + Expiry.Describe(d.Value).ToLowerInvariant() + "; a tray reminder comes 3 days before.")
                : L.T("已清除住宅「" + x.Name + "」的到期日。", "The expiry date of \"" + x.Name + "\" is cleared."));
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
                else if (k == "quota") { _tbQuota.Text = v; SaveQuota(); }
                else if (k == "used")
                {
                    // Pretend this much (GB) went through the selected residential (screenshots only).
                    var x = _lstExits.SelectedItem as ExitEntry;
                    double gb;
                    if (x != null && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out gb))
                    {
                        if (Traffic.PreviewUsed == null) Traffic.PreviewUsed = new Dictionary<string, long>();
                        Traffic.PreviewUsed[Expiry.Key(x)] = (long)(gb * 1024 * 1024 * 1024);
                        _lstExits.Invalidate();
                    }
                }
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
                                v == "input" ? _tbJump : v == "mode" ? (Control)_rbVia : v == "card" ? _lbJumpAdd : null;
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
                else if (k == "expiry") { _tbExpiry.Text = v; SaveExpiry(); }
                else if (k == "clip") OfferLink(v); // as if copied (screenshots only; the real clipboard is left alone)
                else if (k == "type-jump") _tbJump.Text = v;
            }
        }
    }
}
