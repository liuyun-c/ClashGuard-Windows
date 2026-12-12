using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace ExitLock
{
    /// <summary>
    /// The main window (tray icon click): an ordinary window that can be resized and
    /// maximized and remembers where it was. The side bar on the left switches what the
    /// right shows, all in this one window: the overview (verdict, the three sites' scores,
    /// what each site sees, the protection switch with what keeps it running and the DNS and
    /// WebRTC leak checks), 验收 (the last runs of the tests, each test by name), the three
    /// sites' own pages, 管理节点, 遇到问题 (offline steps and the diagnostics zip) and
    /// settings (部署向导 and 恢复到部署前 among them). Narrow, the side bar shrinks to icons
    /// and the overview stacks.
    /// </summary>
    sealed partial class StatusForm : Form
    {
        readonly TrayApp _app;
        readonly SideBar _side;
        readonly Panel _pages;            // right of the side bar: one page shown at a time
        readonly ScrollPanel _scroll;     // the overview page
        readonly Timer _relayout;
        readonly ToolTip _tips = NewTips();                           // side bar (built once)
        ToolTip _pageTips;                                             // the overview (replaced with it)
        ToolTip _settingsTips;                                         // 设置 (replaced with it)

        static ToolTip NewTips()
        {
            var t = new ToolTip { InitialDelay = 400 };
            Theme.Tips(t);
            return t;
        }

        // side bar (built once; collapses to icons when the window is narrow)
        PictureBox _logo;
        Label _brand, _ver, _sitesLabel, _proxyLabel;
        NavItem _navUpdate;
        SideStatus _sideStatus;           // above 遇到问题: the state and the overseas exit, on every page
        Release _previewUpdate; // preview only: as if a check had found one
        NavItem _navHome, _navAccept, _navRecords, _navTask, _navWizard, _navNodes, _navConns, _navVerge, _navHelp, _navSettings;
        ConnectionsView _connsView;
        readonly List<NavItem> _navSites = new List<NavItem>();
        readonly Dictionary<NavItem, string> _navTips = new Dictionary<NavItem, string>();
        bool _collapsed, _sideDone;
        bool _taskOn, _wizardOn;          // whether 执行中 / 部署向导 are in the side bar (Visible reads false until shown)

        // the pages other than the overview (made when first opened)
        Control _current;
        readonly Dictionary<string, WebPage> _webPages = new Dictionary<string, WebPage>();
        FormHost _nodesHost, _wizardHost, _runnerHost;
        Control _runnerBack;              // what was shown when the run started; shown again when it closes
        CardPage _nodesError, _helpPage, _settingsPage, _acceptPage, _recordsPage;
        // 记录: the 30 days (picking a day shows its events under them)
        HistoryView _recHistory;
        Section _recEventsCard;
        FlowLayoutPanel _recEvents;
        DateTime _recDay = DateTime.Today;
        string _recShown;
        string _diagZip, _diagError;
        bool _diagBusy;                   // 导出诊断包 is writing the zip (in the background)

        // the overview, built for the current width (see Build)
        FlowLayoutPanel _main;
        FlowLayoutPanel _banner, _notice;
        Callout _noticeText;
        HeroCard _hero;
        RouteMap _route;
        PictureBox _icon;
        Label _headline, _advice, _checked;
        FlatButton _refresh, _hide;
        FlatButton _heroVerge, _heroOff, _heroHelpers, _heroGate; // under the advice: Clash Verge not running / old helper scripts / Claude waits
        readonly List<FlatButton> _heroShown = new List<FlatButton>(); // which of them (Visible reads false until the window is shown)
        StatTile _kSuper, _kPure, _kTrust;
        SourceRow _rOverseas, _rType, _rDomestic;
        readonly Dictionary<AiService, SourceRow> _rAi = new Dictionary<AiService, SourceRow>(); // one per AiService.All
        StatusLine _tzLine;       // 时区: Taipei, or the exit's own offset
        FlatButton _tzFix;        // 改为台北时区, when it is neither
        bool _tzFixShown;
        bool _tzFixBusy;          // tzutil is running (in the background)
        StatusLine _locLine;      // 定位: Windows' and the browsers' location off
        FlatButton _locFix;       // 关闭定位, when any of them gives it out
        bool _locFixShown;
        FlatButton _rtcFix;       // 补全浏览器设置, when a browser's WebRTC setting is missing
        bool _rtcFixShown;
        string _rtcTipShown;      // the WebRTC row's tooltip as last set (it holds the per-browser lines)
        Section _exitCard, _protCard;     // side by side when wide: the two columns end on one line
        Section _directCard;              // 直连程序: under 各网站看到的出口
        FlowLayoutPanel _directList;
        FlatButton _directAdd;
        string _directShown;              // what _directList shows (rebuilt when it changes)
        bool _sideBySide;
        Panel _protRow;
        Label _protTitle, _protText;
        ToggleSwitch _toggle;
        FlatButton _deploy;
        FlatButton _pause;            // 暂停… (menu of durations) while on; 立即恢复 while paused
        ContextMenuStrip _pauseMenu;
        StatusLine[] _states;
        StatusLine _dnsLine, _rtcLine;    // 防泄漏: DNS and WebRTC
        string _runShown;                 // the test runs the 验收 page shows (rebuilt when they change)
        int _w;

        // The last Render arguments, drawn again after a rebuild.
        LocalState _l;
        ExitState _x;
        Verdict _v;
        bool _busy, _restricted;
        string _exitNotice;

        bool _hideIps;

        static string[] StateRows { get { return new[] { L.T("虚拟网卡（TUN）", "Virtual adapter (TUN)"), CoreHost.Current.ServiceLabel, L.T("自愈任务", "Watchdog") }; } }

        // ------------------------------------------------------------ the sites

        // What IPSuper's report shows, read from the page once it has rendered (its own
        // lookup API is guarded against bots, so the app never calls it directly).
        // Opened with its own ?ip= link it looks the exit up by itself; until a lookup has
        // finished the card holds placeholders and no IP address.
        const string IpSuperProbe =
            "(function(){function t(s){var e=document.querySelector(s);return e?(e.innerText||'').replace(/\\s+/g,' ').trim():'';}" +
            "var m=t('.basic-info-card').match(/IP\\s*地址[^0-9a-fA-F:]{0,16}([0-9]{1,3}(?:\\.[0-9]{1,3}){3}|[0-9a-fA-F]{0,4}:[0-9a-fA-F:]+)/);if(!m)return null;" +
            "return JSON.stringify({score:t('.score-center-text'),badge:t('.score-sidebar .status-badge')||t('.status-badge'),threats:t('.threat-num'),ip:m[1]});})()";

        static readonly WebSite SiteSuper = new WebSite
        {
            Key = "ipsuper", Name = "IPSuper", Host = "ipsuper.com", Url = "https://ipsuper.com/", Glyph = Theme.GlyphShield, Tint = Theme.Info,
            Blurb = L.T("打开后查询当前海外出口，结果显示在概览中。汇总 IPQualityScore、Scamalytics、AbuseIPDB、IP2Location 等多个数据库", "Opens on the current overseas exit, and the result goes to the overview. Combines IPQualityScore, Scamalytics, AbuseIPDB, IP2Location and more"),
            Probe = IpSuperProbe,
        };

        static readonly WebSite SitePure = new WebSite
        {
            Key = "ippure", Name = "IPPure", Host = "ippure.com", Url = "https://ippure.com/", Glyph = Theme.GlyphDiagnostic, Tint = Theme.Good,
            Blurb = L.T("IPPure 风险系数（越小越干净）、住宅还是机房、原生还是广播 IP", "IPPure risk score (lower is cleaner), residential or datacenter, native or broadcast IP"),
            Zoom = 0.7, // its ad columns cover the report below about 1400 px
        };

        static readonly WebSite SiteCoffee = new WebSite
        {
            Key = "netcoffee", Name = "ip.net.coffee", Host = "ip.net.coffee", Url = "https://ip.net.coffee/claude/", Glyph = Theme.GlyphGlobe,
            Tint = Color.FromArgb(217, 119, 87),
            Blurb = L.T("Claude 信任评分、VPN / 代理 / 滥用检测、DNS 和 WebRTC 泄漏", "Claude trust score, VPN / proxy / abuse checks, DNS and WebRTC leaks"),
            // Its page reports the IPs it found (the domestic one too) back to the site; not from here.
            Block = new[] { "https://ip.net.coffee/api/session*" },
        };

        static readonly WebSite[] Sites = { SiteSuper, SitePure, SiteCoffee };

        /// <summary>IPSuper's own link for a report on the current overseas exit (its page offers the same).</summary>
        string SuperUrl()
        {
            ExitInfo o = _x == null ? null : _x.Overseas;
            return o != null && o.Ok && !string.IsNullOrEmpty(o.Ip) ? SiteSuper.Url + "?ip=" + Uri.EscapeDataString(o.Ip) : null;
        }

        static int Pad { get { return Ui.Px(24); } }
        static int Gap { get { return Ui.Px(16); } }
        static int MinContent { get { return PageWidth.Min; } }
        static int SideWide { get { return Ui.Px(216); } }
        static int SideNarrow { get { return Ui.Px(64); } }

        static string BoundsPath { get { return Path.Combine(Paths.DataDir, "window.txt"); } }
        static string HideIpsPath { get { return Path.Combine(Paths.DataDir, "hide-ip.on"); } }

        public StatusForm(TrayApp app)
        {
            _app = app;
            Text = "ExitLock";
            Theme.Window(this);
            StartPosition = FormStartPosition.Manual;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            // Never taller or wider than the screen: 1920×1080 at 150% leaves about 670 points of height, less
            // than the 640 of content plus the title bar. The pages scroll.
            Size min = SizeFromClientSize(new Size(SideNarrow + MinContent + Pad * 2 + SystemInformation.VerticalScrollBarWidth, Ui.Px(640)));
            MinimumSize = new Size(Math.Min(min.Width, wa.Width), Math.Min(min.Height, wa.Height));
            Size want = SizeFromClientSize(Ui.Size(1140, 800));
            Size = new Size(Math.Min(want.Width, wa.Width - Ui.Px(40)), Math.Min(want.Height, wa.Height - Ui.Px(40)));
            try { _hideIps = File.Exists(HideIpsPath); } catch { }

            _pages = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            _scroll = new ScrollPanel { Dock = DockStyle.Fill, AutoScrollMargin = new Size(0, Pad) };
            _pages.Controls.Add(_scroll);
            _current = _scroll;
            _side = new SideBar { Dock = DockStyle.Left, Width = SideWide };
            // (docked in reverse order: the side bar takes the left edge, the pages the rest)
            Controls.Add(_pages);
            Controls.Add(_side);
            BuildSide();
            _side.Resize += (s, e) => LayoutSide();

            // Dragging the edge resizes many times a second: rebuild once it pauses.
            _relayout = new Timer { Interval = 120 };
            _relayout.Tick += (s, e) => { _relayout.Stop(); LayoutNow(); };
            LayoutNow();
        }

        // ------------------------------------------------------------ side bar

        void BuildSide()
        {
            _logo = new PictureBox { Size = Ui.Size(32, 32), SizeMode = PictureBoxSizeMode.Zoom, Image = Icons.Draw(Theme.Accent, Glyph.Check, Ui.Px(32)), BackColor = Color.Transparent };
            _brand = new Label { Text = "ExitLock", AutoSize = true, Font = Theme.H2, ForeColor = Theme.Text, BackColor = Color.Transparent };
            _ver = new Label { Text = L.T("版本 ", "Version ") + App.Version, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Faint, BackColor = Color.Transparent };
            _side.Controls.Add(_logo);
            _side.Controls.Add(_brand);
            _side.Controls.Add(_ver);

            _navHome = Nav(Theme.GlyphDashboard, L.T("概览", "Overview"), L.T("保护状态、三个网站的评分、各网站看到的出口、断网保护、防泄漏和直连程序", "Protection state, the three sites' scores, the exit each site sees, protection, leak checks and direct programs"), ShowOverview);
            _navHome.Selected = true;
            _navAccept = Nav(Theme.GlyphTasks, L.T("验收", "Acceptance"), L.T("逐项检查保护是否到位：普通验收 1-9（不断网）和破坏性验收 1-3（会短暂断网），以及最近一次的结果", "Checks one by one that protection is in place: acceptance 1-9 (the network stays up) and disruptive acceptance 1-3 (the network drops briefly), with the latest results"), OpenAcceptancePage);
            _navRecords = Nav(Theme.GlyphHistory, L.T("记录", "Records"), L.T("最近 30 天的保护记录，以及每天的事件：断网、暂停、出口变化、验收和自愈任务的修复", "The last 30 days of protection, and what happened each day: cut-offs, pauses, exit changes, acceptance runs and the watchdog's repairs"), OpenRecords);
            // shown while a script run is open (运行验收, 关闭 / 开启保护, 恢复, 部署)
            _navTask = Nav(Theme.GlyphPlay, L.T("执行中", "Running"), L.T("正在执行或刚刚完成的操作", "The task running now or just finished"), () => { if (_runnerHost != null) Show(_runnerHost); });
            _navTask.Visible = false;
            // shown until deployed, and while the wizard is open (otherwise it is in 设置)
            _navWizard = Nav(Theme.GlyphRocket, L.T("部署向导", "Setup wizard"), L.T("首次使用：按步骤完成本机的配置", "First use: set this PC up step by step"), OpenWizard);
            _navWizard.Visible = false;

            _sitesLabel = GroupLabel(L.T("IP 检测", "IP checks"));
            foreach (WebSite site in Sites)
            {
                WebSite s = site;
                NavItem n = Nav(s.Glyph, s.Name, s.Blurb, () => OpenSite(s.Key));
                n.Tint = s.Tint;
                n.Tag = s.Key;
                _navSites.Add(n);
            }

            _proxyLabel = GroupLabel(L.T("代理", "Proxy"));
            _navNodes = Nav(Theme.GlyphSwitch, L.T("管理节点", "Nodes"), L.T("更换住宅、添加跳板、切换连接方式、测速", "Change the residential, add jumps, switch the connection mode, test speed"), OpenNodes);
            _navConns = Nav(Theme.GlyphConnections, L.T("连接", "Connections"), L.T("每个程序当前的连接走哪条规则、经过哪个节点，以及查询某个网址的走向", "Which rule and node each program's connections use now, and where an address goes"), OpenConnections);
            _navVerge = Nav(Theme.GlyphOpen, "Clash Verge", L.T("打开 Clash Verge 的窗口：节点延迟、连接和日志", "Opens the Clash Verge window: node latency, connections and logs"), () => { if (_app != null) _app.OpenClashVerge(); });

            _navHelp = Nav(Theme.GlyphHelp, L.T("遇到问题", "Help"), L.T("无法上网时的处理步骤，以及导出诊断包", "What to do when you cannot get online, and exporting diagnostics"), OpenHelp);
            _navHelp.Tint = Theme.Warn;
            _navSettings = Nav(Theme.GlyphSettings, L.T("设置", "Settings"), L.T("开机自启、IP 变化提醒、检查更新、部署向导、恢复到部署前、关于、退出", "Start at login, IP change alerts, updates, setup wizard, restore, about, quit"), OpenSettings);
            // shown while a newer release is out
            _navUpdate = Nav(Theme.GlyphDownload, L.T("更新", "Update"), L.T("有新版本：从 GitHub 下载并替换，完成后自动重新启动", "A new version is out: download it from GitHub and replace this one, then restart"), () => { if (_app != null) _app.StartUpdate(this); });
            _navUpdate.Tint = Theme.Good;
            _navUpdate.Visible = false;

            _sideStatus = new SideStatus();
            _sideStatus.Click += (s, e) => ShowOverview();
            _side.Controls.Add(_sideStatus);
            _sideStatus.Set(Theme.Faint, L.T("正在检查…", "Checking…"), "");
        }

        /// <summary>Preview only: the overview scrolled to its end.</summary>
        /// <summary>Preview only: 设置 scrolled to the section with this title.</summary>
        public void PreviewSettingsAt(string title)
        {
            if (_settingsPage == null) return;
            foreach (Section s in AllSections(_settingsPage))
                if (s.Title == title) { _settingsPage.ScrollControlIntoView(s); _settingsPage.AutoScrollPosition = new Point(0, -_settingsPage.AutoScrollPosition.Y + s.Top - Ui.Px(12)); return; }
        }

        static IEnumerable<Section> AllSections(Control c)
        {
            foreach (Control x in c.Controls)
            {
                if (x is Section) yield return (Section)x;
                foreach (Section s in AllSections(x)) yield return s;
            }
        }

        public void PreviewScrollToEnd() { _scroll.AutoScrollPosition = new Point(0, _scroll.DisplayRectangle.Height); }

        /// <summary>Preview only: as if a check had found <paramref name="r"/>.</summary>
        public void PreviewUpdate(Release r) { _previewUpdate = r; LayoutSide(); }

        /// <summary>A check found a newer release (or none): the side bar's 更新 and the 设置 page follow.</summary>
        public void UpdateChanged()
        {
            LayoutSide();
            if (_settingsPage != null && _current == _settingsPage) _settingsPage.Rebuild();
        }

        Label GroupLabel(string text)
        {
            var l = new Label { Text = text, AutoSize = true, Font = Theme.Small, ForeColor = Theme.Faint, BackColor = Color.Transparent };
            _side.Controls.Add(l);
            return l;
        }

        NavItem Nav(char glyph, string text, string tip, Action click)
        {
            var n = new NavItem(glyph, text);
            if (click != null) n.Click += (s, e) => click();
            _navTips[n] = tip;
            _side.Controls.Add(n);
            return n;
        }

        IEnumerable<NavItem> AllNav { get { return _navTips.Keys; } }

        int _pitch, _rows; // the side bar's row pitch, and the rows placed at it

        void LayoutSide()
        {
            _pitch = Ui.Px(40);
            LayoutSideAt();
            // A short window (1920×1080 at 175% and up): the rows move closer together, down to 30 points
            // apart, so that 设置 stays in view.
            int over = _navSettings.Bottom + Ui.Px(8) - _side.Height;
            if (over > 0 && _rows > 0)
            {
                _pitch = Math.Max(Ui.Px(30), _pitch - (over + _rows - 1) / _rows);
                LayoutSideAt();
            }
        }

        void LayoutSideAt()
        {
            _rows = 0;
            int sw = _side.Width;
            int x = Ui.Px(10), w = sw - x * 2;
            int y = Ui.Px(18);
            _brand.Visible = _ver.Visible = _sitesLabel.Visible = _proxyLabel.Visible = !_collapsed;
            if (_collapsed) _logo.Location = new Point((sw - _logo.Width) / 2, y);
            else
            {
                _logo.Location = new Point(Ui.Px(22), y);
                _brand.Location = new Point(_logo.Right + Ui.Px(10), y - Ui.Px(2));
                _ver.Location = new Point(_brand.Left + Ui.Px(1), _brand.Bottom);
            }
            y = _logo.Bottom + Ui.Px(20);
            Place(_navHome, x, ref y, w);
            _navWizard.Visible = _wizardOn;
            _navTask.Visible = _taskOn;
            if (_wizardOn) Place(_navWizard, x, ref y, w);
            Place(_navAccept, x, ref y, w);
            Place(_navRecords, x, ref y, w);
            if (_taskOn) Place(_navTask, x, ref y, w);
            Group(_sitesLabel, x, ref y);
            foreach (NavItem n in _navSites) Place(n, x, ref y, w);
            Group(_proxyLabel, x, ref y);
            Place(_navNodes, x, ref y, w);
            Place(_navConns, x, ref y, w);
            // the client's window (the built-in core has none)
            CoreHost host = CoreHost.Current;
            _navVerge.Visible = !host.IsBuiltin;
            if (!host.IsBuiltin)
            {
                _navVerge.Text = host.Name;
                _navTips[_navVerge] = L.T("打开 ", "Opens the ") + host.Name + L.T(" 的窗口：节点延迟、连接和日志", " window: node latency, connections and logs");
                Place(_navVerge, x, ref y, w);
            }
            // 遇到问题 and 设置 sit at the bottom (below the rest when the window is short)
            Release update = _app != null ? _app.UpdateAvailable : _previewUpdate;
            _navUpdate.Visible = update != null;
            if (update != null) _navUpdate.Text = L.T("更新到 ", "Update to ") + update.Tag;
            int bottom = Math.Max(y + Ui.Px(12), _side.Height - Ui.Px(14) - _pitch * (update != null ? 3 : 2));
            // the status just above them, when the window is tall enough
            _sideStatus.Collapsed = _collapsed;
            int sh = _sideStatus.Want, st = bottom - sh - Ui.Px(10);
            bool room = st >= y + Ui.Px(12); // (Visible reads false until the window is shown)
            _sideStatus.Visible = room;
            if (room) _sideStatus.Bounds = new Rectangle(x, st, w, sh);
            if (update != null) Place(_navUpdate, x, ref bottom, w);
            Place(_navHelp, x, ref bottom, w);
            Place(_navSettings, x, ref bottom, w);
            foreach (KeyValuePair<NavItem, string> t in _navTips)
                _tips.SetToolTip(t.Key, _collapsed ? t.Key.Text + L.T("：", ": ") + t.Value : t.Value);
            _side.Invalidate();
        }

        void Group(Label label, int x, ref int y)
        {
            if (_collapsed) { y += Ui.Px(10); return; }
            y += Ui.Px(8);
            label.Location = new Point(x + Ui.Px(14), y);
            y = label.Bottom + Ui.Px(4);
        }

        void Place(NavItem n, int x, ref int y, int w)
        {
            n.Collapsed = _collapsed;
            n.Bounds = new Rectangle(x, y, w, _pitch - Ui.Px(2));
            y += _pitch;
            _rows++;
        }

        // ------------------------------------------------------------ pages

        /// <summary>Shows <paramref name="page"/> right of the side bar and selects its entry there.</summary>
        void Show(Control page)
        {
            if (page == null || page.IsDisposed) page = _scroll;
            if (!_pages.Controls.Contains(page))
            {
                page.Dock = DockStyle.Fill;
                page.Visible = false;
                _pages.Controls.Add(page);
            }
            _pages.SuspendLayout();
            page.Visible = true;
            page.BringToFront();
            foreach (Control c in _pages.Controls) if (c != page) c.Visible = false;
            _pages.ResumeLayout(true);
            _current = page;

            NavItem nav = NavFor(page);
            foreach (NavItem n in AllNav) n.Selected = n == nav;
            Text = nav == null || nav == _navHome ? "ExitLock" : "ExitLock · " + nav.Text;

            var web = page as WebPage;
            if (web != null && Visible) web.Load();
            var cards = page as CardPage;
            if (cards != null) cards.Relayout();
            if (page == _scroll) Arrange();
        }

        NavItem NavFor(Control page)
        {
            if (page == _scroll) return _navHome;
            var web = page as WebPage;
            if (web != null) return _navSites.FirstOrDefault(n => (string)n.Tag == web.Info.Key);
            if (page == _nodesHost || page == _nodesError) return _navNodes;
            if (page == _wizardHost) return _navWizard;
            if (page == _runnerHost) return _navTask;
            if (page == _helpPage) return _navHelp;
            if (page == _acceptPage) return _navAccept;
            if (page == _recordsPage) return _navRecords;
            if (_connsView != null && page == _connsView.Page) return _navConns;
            if (page == _settingsPage) return _navSettings;
            return null;
        }

        public void ShowOverview()
        {
            Show(_scroll);
            _scroll.AutoScrollPosition = Point.Empty;
            Arrange();
        }

        public WebPage OpenSite(string key)
        {
            WebPage page;
            if (!_webPages.TryGetValue(key, out page))
            {
                WebSite site = Sites.First(s => s.Key == key);
                page = new WebPage(site);
                if (site.Probe != null) page.Probed += OnProbed;
                if (site == SiteSuper) page.StartUrl = SuperUrl;
                _webPages[key] = page;
            }
            Show(page);
            return page;
        }

        /// <summary>Sets <paramref name="f"/> into the window; when it closes, <paramref name="closed"/> runs and the page goes.</summary>
        FormHost Host(Form f, Action closed)
        {
            var host = new FormHost(f);
            f.FormClosed += (s, e) =>
            {
                bool run = host == _runnerHost;
                if (closed != null) closed();
                if (_current == host) Show(run ? Back() : _scroll);
                // (still inside the form's own close: take the page down afterwards)
                BeginInvoke(new Action(() =>
                {
                    _pages.Controls.Remove(host);
                    host.Dispose();
                }));
            };
            return host;
        }

        Control Back()
        {
            Control b = _runnerBack;
            return b != null && !b.IsDisposed && _pages.Controls.Contains(b) ? b : _scroll;
        }

        /// <summary>管理节点's column: the same as every other page's.</summary>
        public int PageColumn { get { return PageWidth.For(_pages.Width); } }

        /// <summary>
        /// 管理节点 was built for another width (the window was resized since): built again,
        /// when nothing would be lost by it; otherwise it stays as it is, centered.
        /// </summary>
        void RefitNodes()
        {
            FormHost h = _nodesHost;
            var f = h != null && !h.IsDisposed ? h.Form as NodesForm : null;
            if (f == null || _app == null || f.Column == PageColumn || !f.CanRebuild) return;
            bool shown = _current == h;
            _nodesHost = null;
            _pages.Controls.Remove(h);
            h.Dispose(); // disposed, not closed: its close action (back to the overview) does not run
            if (shown) OpenNodes();
        }

        public void OpenNodes()
        {
            RefitNodes();
            if (_nodesHost != null && !_nodesHost.IsDisposed) { Show(_nodesHost); return; }
            string err = L.T("预览模式下没有配置文件。", "Preview mode has no profile.");
            CoreHost host = CoreHost.Current;
            string path = null;
            // Another client's nodes and subscriptions are its own: ExitLock does not write them.
            if (host.IsClient) err = L.T("当前使用 ", "ExitLock guards ") + host.Name + L.T(" 的内核，节点和订阅请在 ", "'s core: manage the nodes and subscriptions in ") + host.Name + L.T(" 中管理。ExitLock 负责断网保护和出口检查。", " itself. ExitLock looks after protection and the exit checks.");
            else if (_app != null) path = ProfileEditor.CurrentProfilePath(out err);
            if (path == null)
            {
                // the reason, in place of the page (Clash Verge missing, no profile yet...)
                if (_nodesError != null) { _pages.Controls.Remove(_nodesError); _nodesError.Dispose(); }
                string reason = err;
                _nodesError = new CardPage(L.T("管理节点", "Nodes"), null)
                {
                    Fill = (col, w) =>
                    {
                        var c = new Callout(w);
                        c.Set(Mark.Info, reason);
                        col.Controls.Add(c);
                        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty };
                        var retry = new FlatButton(L.T("重试", "Retry"), ButtonKind.Primary, Theme.GlyphRefresh);
                        retry.Click += (s, e) => OpenNodes();
                        var verge = new FlatButton(L.T("打开 ", "Open ") + host.Name, host.IsClient ? ButtonKind.Primary : ButtonKind.Secondary, Theme.GlyphOpen);
                        verge.Click += (s, e) => { if (_app != null) _app.OpenClashVerge(); };
                        if (!host.IsClient) row.Controls.Add(retry);
                        if (!host.IsBuiltin) row.Controls.Add(verge);
                        col.Controls.Add(row);
                    },
                };
                Show(_nodesError);
                return;
            }
            OpenNodes(new NodesForm(_app, path, PageColumn));
        }

        /// <summary>管理节点 with a form made elsewhere (previews).</summary>
        public void OpenNodes(NodesForm f)
        {
            if (_nodesError != null) { _pages.Controls.Remove(_nodesError); _nodesError.Dispose(); _nodesError = null; }
            _nodesHost = Host(f, () => { _nodesHost = null; if (_app != null) _app.RefreshNow(); });
            Show(_nodesHost);
            f.Show();
        }

        public void OpenWizard() { OpenWizard(null); }

        /// <summary>部署向导; <paramref name="f"/> is for previews.</summary>
        public void OpenWizard(WizardForm f)
        {
            if (_wizardHost != null && !_wizardHost.IsDisposed) { Show(_wizardHost); return; }
            f = f ?? new WizardForm(_app);
            _wizardHost = Host(f, () => { _wizardHost = null; ShowWizardNav(); if (_app != null) _app.RefreshNow(); });
            ShowWizardNav();
            Show(_wizardHost);
            f.Show();
        }

        /// <summary>部署向导 in the side bar: until deployed (the first thing to do), and while it is open.</summary>
        void ShowWizardNav()
        {
            bool show = _wizardHost != null || (_l != null && !_l.Deployed);
            if (show == _wizardOn) return;
            _wizardOn = show;
            LayoutSide();
        }

        /// <summary>A script run: shown here until it is closed, then back to what was shown before.</summary>
        public void OpenRunner(RunnerForm r)
        {
            if (_runnerHost != null && !_runnerHost.IsDisposed && _runnerHost.Form == r) { Show(_runnerHost); return; }
            _runnerBack = _current == _runnerHost ? Back() : _current;
            if (_runnerBack == _wizardHost && _wizardHost != null) r.CloseText = L.T("返回部署向导", "Back to the setup wizard");
            else if (_runnerBack != _scroll) r.CloseText = L.T("返回", "Back");
            _runnerHost = Host(r, () =>
            {
                _runnerHost = null;
                _taskOn = false;
                LayoutSide();
            });
            _navTask.Text = r.Action.Title;
            _navTips[_navTask] = r.Action.Title + L.T("：正在执行或刚刚完成", ": running or just finished");
            _taskOn = true;
            LayoutSide();
            Show(_runnerHost);
            r.Show();
        }

        void OpenAcceptance()
        {
            if (_runnerHost != null && !_runnerHost.IsDisposed && ((RunnerForm)_runnerHost.Form).Action.Key == "acceptance" &&
                ((RunnerForm)_runnerHost.Form).Busy)
            {
                Show(_runnerHost);
                return;
            }
            if (_app != null) _app.RunAcceptance(this);
        }
    }

    /// <summary>
    /// What the IPSuper page showed last (score, its own word for it, threats, the IP it
    /// looked at), kept in the data folder so the overview still has it after a restart.
    /// </summary>
    sealed class IpSuperResult
    {
        public string Ip = "", Score = "", Badge = "", Threats = "";
        public DateTime Time;

        /// <summary>For previews: where to write instead of the data folder.</summary>
        public static string PreviewOut;

        static string FilePath { get { return PreviewOut ?? Path.Combine(Paths.DataDir, "ipsuper.txt"); } }
        static IpSuperResult _last;
        static bool _loaded;

        /// <summary>The newest result (read from disk the first time).</summary>
        public static IpSuperResult Last
        {
            get
            {
                if (!_loaded)
                {
                    _loaded = true;
                    if (PreviewOut != null) return null;
                    try
                    {
                        string[] p = File.Exists(FilePath) ? File.ReadAllLines(FilePath) : new string[0];
                        long ticks;
                        if (p.Length >= 5 && long.TryParse(p[0], out ticks))
                            _last = new IpSuperResult { Time = new DateTime(ticks), Ip = p[1], Score = p[2], Badge = p[3], Threats = p[4] };
                    }
                    catch (Exception e) { App.Log("ipsuper.txt: " + e.Message); }
                }
                return _last;
            }
            set { _loaded = true; _last = value; }
        }

        public void Save()
        {
            try { File.WriteAllLines(FilePath, new[] { Time.Ticks.ToString(), Ip, Score, Badge, Threats }); }
            catch (Exception e) { App.Log("ipsuper.txt: " + e.Message); }
        }

        public int ScoreValue
        {
            get
            {
                var m = System.Text.RegularExpressions.Regex.Match(Score ?? "", @"\d+");
                int n;
                return m.Success && int.TryParse(m.Value, out n) ? Math.Max(0, Math.Min(100, n)) : -1;
            }
        }

        /// <summary>
        /// IPSuper's 综合安全分 is larger-is-better: 安全 from 80, 普通 from 50, 危险 below (its
        /// own words, used when shown; the score otherwise).
        /// </summary>
        /// <summary>The badge to show: IPSuper's own word, or its English for an English UI.</summary>
        public string BadgeText
        {
            get
            {
                if (!L.English) return Badge;
                switch (Mark)
                {
                    case Mark.Fail: return "risky";
                    case Mark.Warn: return "fair";
                    case Mark.Ok: return "safe";
                    default: return Badge;
                }
            }
        }

        public Mark Mark
        {
            get
            {
                string b = Badge ?? "";
                if (b.Contains("危") || b.Contains("风险")) return Mark.Fail;
                if (b.Contains("普通") || b.Contains("一般")) return Mark.Warn;
                if (b.Contains("安全")) return Mark.Ok;
                int s = ScoreValue;
                return s < 0 ? Mark.None : s >= 80 ? Mark.Ok : s >= 50 ? Mark.Warn : Mark.Fail;
            }
        }

        public Color Color
        {
            get { Mark m = Mark; return m == Mark.Ok ? Theme.Good : m == Mark.Warn ? Theme.Warn : m == Mark.Fail ? Theme.Bad : Theme.Faint; }
        }
    }
}
