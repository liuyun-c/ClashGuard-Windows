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
    sealed partial class StatusForm
    {
        // ------------------------------------------------------------ layout

        void Measure(out bool collapsed, out int w)
        {
            collapsed = ClientSize.Width < Ui.Px(940);
            int side = collapsed ? SideNarrow : SideWide;
            w = PageWidth.For(ClientSize.Width - side);
        }

        /// <summary>Collapses or widens the side bar, rebuilds the overview when its width changes, then centers it.</summary>
        public void LayoutNow()
        {
            bool collapsed;
            int w;
            Measure(out collapsed, out w);
            if (!_sideDone || collapsed != _collapsed)
            {
                _sideDone = true;
                _collapsed = collapsed;
                _side.Width = collapsed ? SideNarrow : SideWide;
                LayoutSide();
            }
            if (_main == null || w != _w)
            {
                Build(w);
                if (_v != null) Draw();
            }
            Arrange();
            var cards = _current as CardPage;
            if (cards != null) cards.Relayout();
            if (_current != null && _current == _nodesHost) RefitNodes();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_scroll == null || WindowState == FormWindowState.Minimized) return;
            if (!Visible) { LayoutNow(); return; }
            Arrange();
            _relayout.Stop();
            _relayout.Start();
        }

        void Build(int w)
        {
            _w = w;
            _runShown = null;
            bool three = w >= Ui.Px(540);      // the three scores side by side
            bool wide = w >= Ui.Px(700);       // the two cards under them side by side
            int colW = wide ? (w - Gap) / 2 : w;

            _scroll.SuspendLayout();
            if (_icon != null && _icon.Image != null) _icon.Image.Dispose();
            foreach (Control c in _scroll.Controls.Cast<Control>().ToArray()) c.Dispose();
            _scroll.Controls.Clear();
            // A tooltip keeps every control it was given: start a new one with the new page.
            if (_pageTips != null) _pageTips.Dispose();
            _pageTips = NewTips();
            _scroll.AutoScrollPosition = Point.Empty;

            _main = Column();

            // Shown only when antivirus is boxing the exe in (see TrayApp.Restricted).
            _banner = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 8), Visible = false };
            var bannerText = new Callout(w);
            bannerText.Set(Mark.Warn, TrayApp.RestrictedText);
            bannerText.Margin = Ui.Pad(0, 0, 0, 4);
            var bannerLink = new FlatButton(L.T("打开 ExitLock 所在文件夹", "Open ExitLock's folder"), ButtonKind.Ghost, Theme.GlyphFolder) { Margin = Padding.Empty };
            bannerLink.Click += (s, e) => Shell.Open(Paths.ExeDir);
            _banner.Controls.Add(bannerText);
            _banner.Controls.Add(bannerLink);
            _main.Controls.Add(_banner);

            // Shown when the overseas exit IP changed without a switch in 管理节点, until dismissed.
            _notice = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 8), Visible = false };
            _noticeText = new Callout(w) { Margin = Ui.Pad(0, 0, 0, 4) };
            var noticeRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty };
            var noticeOk = new FlatButton(L.T("知道了", "Got it"), ButtonKind.Ghost, Theme.GlyphCheck) { Margin = Ui.Pad(0, 0, 4, 0) };
            noticeOk.Click += (s, e) => { if (_app != null) _app.DismissExitNotice(); };
            var noticeNodes = new FlatButton(L.T("打开管理节点", "Open Nodes"), ButtonKind.Ghost, Theme.GlyphSwitch) { Margin = Padding.Empty };
            noticeNodes.Click += (s, e) => OpenNodes();
            noticeRow.Controls.Add(noticeOk);
            noticeRow.Controls.Add(noticeNodes);
            _notice.Controls.Add(_noticeText);
            _notice.Controls.Add(noticeRow);
            _main.Controls.Add(_notice);

            // the verdict, with 隐藏 IP / 立即检查 and when it was checked (laid out in LayoutHero once the text is known)
            _hero = new HeroCard { Width = w, Height = Ui.Px(100), Margin = new Padding(0, 0, 0, Gap) };
            _icon = new PictureBox { Size = Ui.Size(40, 40), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            _headline = new WrapLabel { AutoSize = true, Font = Theme.Display, BackColor = Color.Transparent, UseMnemonic = false };
            _route = new RouteMap { Width = w - Ui.Px(48) };
            _advice = new WrapLabel { AutoSize = true, ForeColor = Theme.Text2, BackColor = Color.Transparent, UseMnemonic = false };
            _checked = new Label { AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Color.Transparent };
            _refresh = new FlatButton(L.T("立即检查", "Check now"), ButtonKind.Ghost, Theme.GlyphRefresh) { Margin = Padding.Empty };
            _refresh.Click += (s, e) => { if (_app != null) _app.RefreshNow(); };
            _hide = new FlatButton(_hideIps ? L.T("显示 IP", "Show IP") : L.T("隐藏 IP", "Hide IP"), ButtonKind.Ghost, _hideIps ? Theme.GlyphView : Theme.GlyphHide) { Margin = Padding.Empty };
            _hide.Click += (s, e) => ToggleHideIps();
            _pageTips.SetToolTip(_hide, L.T("隐藏界面上的 IP 地址，便于截图分享", "Hides IP addresses on screen, for sharing screenshots"));
            _heroVerge = new FlatButton(L.T("打开 Clash Verge", "Open Clash Verge"), ButtonKind.Primary, Theme.GlyphOpen) { Margin = Padding.Empty, Visible = false };
            _heroVerge.Click += (s, e) => { if (_app != null) _app.OpenClashVerge(); };
            _heroOff = new FlatButton(L.T("关闭断网保护…", "Turn protection off…"), ButtonKind.Ghost, Theme.GlyphPower) { Margin = Padding.Empty, Visible = false };
            _heroOff.Click += (s, e) => { if (_app != null) _app.TurnOff(this); };
            _pageTips.SetToolTip(_heroOff, L.T("需要不经代理直接上网时使用，使用完毕后请重新开启", "For going online without the proxy; turn it back on when you are done"));
            _heroHelpers = new FlatButton(L.T("更新自愈任务", "Update the watchdog"), ButtonKind.Secondary, Theme.GlyphRefresh) { Margin = Padding.Empty, Visible = false };
            _heroHelpers.Click += (s, e) => { if (_app != null) _app.UpdateHelpers(this); };
            _pageTips.SetToolTip(_heroHelpers, L.T("将系统中的自愈任务和应急脚本更新为当前版本，约需 10 秒，断网保护不中断", "Replaces the system's watchdog and emergency scripts with this version's; about 10 seconds, protection stays on"));
            _heroGate = new FlatButton(L.T("确认使用此 IP", "Use this IP"), ButtonKind.Primary, Theme.GlyphCheck) { Margin = Padding.Empty, Visible = false };
            _heroGate.Click += (s, e) => { if (_app != null) _app.ConfirmGate(); };
            _pageTips.SetToolTip(_heroGate, L.T("记录此出口 IP 为已确认，AI 服务恢复连接；以后出口变回此 IP 时不再暂停", "Records this exit IP as confirmed and lets the AI services through again; they are not paused for this IP again"));
            _hero.Controls.Add(_icon);
            _hero.Controls.Add(_headline);
            _hero.Controls.Add(_advice);
            _hero.Controls.Add(_checked);
            _hero.Controls.Add(_hide);
            _hero.Controls.Add(_refresh);
            _hero.Controls.Add(_heroVerge);
            _hero.Controls.Add(_heroOff);
            _hero.Controls.Add(_heroHelpers);
            _hero.Controls.Add(_heroGate);
            _hero.Controls.Add(_route);
            _main.Controls.Add(_hero);

            // the three sites' scores, IPSuper first, in one card; each opens its site's page
            int per = three ? 3 : 1;
            var figures = new Card { Padding = Ui.Pad(4, 4, 4, 4), Margin = new Padding(0, 0, 0, Gap) };
            int inner = w - figures.Padding.Horizontal;
            int tw = inner / per;
            _kSuper = SiteTile(SiteSuper, L.T("IPSuper 安全分", "IPSuper safety score"), tw, L.T("查看报告", "View report"));
            _kSuper.HigherIsBetter = true;
            _kPure = SiteTile(SitePure, L.T("IPPure 纯净度", "IPPure cleanliness"), tw, L.T("打开", "Open"));
            _kTrust = SiteTile(SiteCoffee, L.T("Claude 信任评分", "Claude trust score"), tw, L.T("打开", "Open"));
            _kTrust.HigherIsBetter = true;
            StatTile[] tiles = { _kSuper, _kPure, _kTrust };
            int th = tiles[0].Height;
            for (int i = 0; i < tiles.Length; i++)
            {
                int c = i % per, r = i / per;
                tiles[i].Flat = true;
                tiles[i].DividerLeft = c > 0;
                tiles[i].DividerTop = r > 0;
                tiles[i].Width = c == per - 1 ? inner - tw * (per - 1) : tw;
                tiles[i].Location = new Point(figures.Padding.Left + c * tw, figures.Padding.Top + r * th);
                figures.Controls.Add(tiles[i]);
            }
            figures.Size = new Size(w, figures.Padding.Vertical + th * ((tiles.Length + per - 1) / per));
            _pageTips.SetToolTip(_kSuper, L.T("IPSuper 综合安全分：由多个 IP 数据库加权得出，0-100，越高越好（80 以上为安全，50 以下为危险）。其查询接口有防机器人校验，程序不直接调用：点击后在右侧打开其页面（自动查询当前出口），结果记录在此处", "IPSuper's overall safety score, weighted from several IP databases: 0-100, higher is better (80 and up is safe, under 50 dangerous). Its lookup has a bot check, so ExitLock does not call it directly: click to open its page on the right (it looks up the current exit), and the result is recorded here"));
            _pageTips.SetToolTip(_kPure, L.T("IPPure 风险系数：0-100，越低越纯净（my.ippure.com 公开接口）。点击后在右侧打开 ippure.com", "IPPure risk score: 0-100, lower is cleaner (my.ippure.com's public API). Click to open ippure.com on the right"));
            _pageTips.SetToolTip(_kTrust, L.T("ip.net.coffee 的 Claude 信任评分：0-100，越高越可信，同时检查 VPN、代理、Tor 和滥用记录。点击后在右侧打开其 Claude 检测页", "ip.net.coffee's Claude trust score: 0-100, higher is more trusted; it also checks for VPN, proxy, Tor and abuse records. Click to open its Claude check page on the right"));
            _main.Controls.Add(figures);

            // what each site sees
            int lw = LabelWidth(new[] { L.T("海外网站", "Overseas sites"), L.T("国内网站", "Domestic sites"), L.T("IP 类型", "IP type") }.Concat(AiService.All.Select(a => a.Name)).ToArray(), Theme.Body,
                                new[] { "IPPure · ip-api", "Cloudflare" }.Concat(AiService.All.Select(a => a.Site)).ToArray(), Theme.Small);
            _exitCard = new Section(colW, L.T("各网站看到的出口", "The exit each site sees")) { Margin = Padding.Empty };
            int cw = _exitCard.ContentWidth;
            _rOverseas = Row(_exitCard, cw, lw, L.T("海外网站", "Overseas sites"), "Cloudflare");
            foreach (AiService a in AiService.All) _rAi[a] = Row(_exitCard, cw, lw, a.Name, a.Site);
            _rType = Row(_exitCard, cw, lw, L.T("IP 类型", "IP type"), "IPPure · ip-api");
            _rDomestic = Row(_exitCard, cw, lw, L.T("国内网站", "Domestic sites"), "ipip.net");
            _rDomestic.Last = true;
            _pageTips.SetToolTip(_rType, L.T("住宅还是机房：由 IPPure 和 ip-api.com 分别查询。原生 IP：注册地与所在国家一致；广播 IP：从其他地区宣告而来", "Residential or datacenter: looked up at IPPure and ip-api.com separately. Native IP: registered in the country where it is; broadcast IP: announced from elsewhere"));

            // the protection switch, what keeps it running, the DNS and WebRTC leak checks
            _protCard = new Section(colW) { Margin = Padding.Empty };
            int pw = _protCard.ContentWidth;
            _protRow = new Panel { Width = pw, Margin = Padding.Empty };
            _protTitle = new Label { Text = L.T("断网保护", "Protection"), AutoSize = true, Font = Theme.H2, Location = new Point(0, 0) };
            _protText = new WrapLabel { AutoSize = true, ForeColor = Theme.Muted, MaximumSize = new Size(pw - Ui.Px(64), 0), UseMnemonic = false };
            _toggle = new ToggleSwitch();
            _toggle.Click += (s, e) => { if (_app != null) _app.ToggleProtection(this); };
            _deploy = new FlatButton(L.T("开始部署", "Start setup"), ButtonKind.Primary, Theme.GlyphPlay) { Visible = false, Margin = Padding.Empty };
            _deploy.Click += (s, e) => { if (_app != null) _app.ToggleProtection(this); };
            _pause = new FlatButton(L.T("暂停…", "Pause…"), ButtonKind.Secondary, Theme.GlyphPause) { Visible = false, Margin = Padding.Empty };
            _pause.Click += (s, e) => PauseClicked();
            _pageTips.SetToolTip(_pause, L.T("暂时关闭断网保护，到时间后自动恢复（例如更新系统、使用需要直连的程序时）",
                                             "Turn protection off for a while; it comes back on by itself (for a system update, or a program that needs a direct connection)"));
            _protRow.Controls.Add(_protTitle);
            _protRow.Controls.Add(_protText);
            _protRow.Controls.Add(_toggle);
            _protRow.Controls.Add(_deploy);
            _protRow.Controls.Add(_pause);
            _protCard.Add(_protRow);
            _protCard.Add(Divider(pw));
            _states = new StatusLine[StateRows.Length];
            // room also for Clash Verge's label: the core may change while the window is open
            int slw = LabelWidth(StateRows.Concat(new[] { CoreHost.Verge().ServiceLabel }).ToArray(), Theme.Body, new string[0], Theme.Small);
            // the leak rows under their own heading: a label column of their own (short labels), so the
            // findings get the room and wrap less
            int llw = LabelWidth(new[] { "DNS", "WebRTC", L.T("时区", "Time zone"), L.T("定位", "Location") }, Theme.Body, new string[0], Theme.Small);
            for (int i = 0; i < StateRows.Length; i++) _states[i] = AddRow(_protCard, StateRows[i], slw);
            _protCard.Add(Divider(pw));

            var leakHead = new Panel { Width = pw, Height = Ui.Px(32), Margin = Ui.Pad(0, 0, 0, 2) };
            leakHead.Controls.Add(new Label { Text = L.T("防泄漏", "Leak guards"), AutoSize = true, Font = Theme.Strong, Location = new Point(0, Ui.Px(7)) });
            var recheck = new FlatButton(L.T("网页复查", "Check on the web"), ButtonKind.Ghost, Theme.GlyphGlobe) { Margin = Padding.Empty };
            recheck.Click += (s, e) => OpenSite(SiteCoffee.Key);
            _pageTips.SetToolTip(recheck, L.T("在右侧打开 ip.net.coffee 的检测页，该页同样检测 DNS 和 WebRTC 泄漏", "Opens ip.net.coffee's check page on the right; it checks DNS and WebRTC leaks too"));
            leakHead.Height = Math.Max(leakHead.Height, recheck.Height); // (33 px at 100%)
            recheck.Location = new Point(pw - recheck.Width, (leakHead.Height - recheck.Height) / 2);
            leakHead.Controls.Add(recheck);
            _protCard.Add(leakHead);
            _dnsLine = AddRow(_protCard, "DNS", llw);
            _rtcLine = AddRow(_protCard, "WebRTC", llw);
            _rtcFix = new FlatButton(L.T("补全浏览器设置…", "Fix browser settings…"), ButtonKind.Secondary, Theme.GlyphGlobe) { Margin = Ui.Pad(0, 2, 0, 4), Visible = false };
            _rtcFix.Margin = new Padding(llw, _rtcFix.Margin.Top, 0, _rtcFix.Margin.Bottom);
            _rtcFix.Click += (s, e) => FixBrowsers();
            _protCard.Add(_rtcFix);
            _rtcFixShown = false; // a new, hidden button: SetWebRtcRow shows it again
            _tzLine = AddRow(_protCard, L.T("时区", "Time zone"), llw);
            _tzFix = new FlatButton(L.T("改为台北时区…", "Use Taipei time…"), ButtonKind.Secondary, Theme.GlyphClock) { Margin = Ui.Pad(0, 2, 0, 4), Visible = false };
            _tzFix.Margin = new Padding(llw, _tzFix.Margin.Top, 0, _tzFix.Margin.Bottom);
            _tzFix.Click += (s, e) => FixTimeZone();
            _tzFix.Enabled = !_tzFixBusy;
            _protCard.Add(_tzFix);
            _tzFixShown = false; // a new, hidden button: SetTimeZoneRow shows it again
            _locLine = AddRow(_protCard, L.T("定位", "Location"), llw);
            _locFix = new FlatButton(L.T("关闭定位…", "Turn off location…"), ButtonKind.Secondary, Theme.GlyphPin2) { Margin = Ui.Pad(0, 2, 0, 4), Visible = false };
            _locFix.Margin = new Padding(llw, _locFix.Margin.Top, 0, _locFix.Margin.Bottom);
            _locFix.Click += (s, e) => FixLocation();
            _protCard.Add(_locFix);
            _locFixShown = false; // a new, hidden button: SetLocationRow shows it again
            _dnsLine.QuietTail = _rtcLine.QuietTail = true;
            _pageTips.SetToolTip(_tzLine, L.T("网页可通过浏览器读取 Windows 的时区。北京时间对应 Asia/Shanghai（中国大陆）；台北时间与北京时间相同（UTC+8），网页读到的是 Asia/Taipei，因此视为正常。与出口所在地的时区一致同样视为正常。",
                                          "Pages can read Windows' time zone through the browser. Beijing time reads as Asia/Shanghai (mainland China); Taipei time is the same clock (UTC+8) but reads as Asia/Taipei, so it counts as fine. A zone matching the exit's place counts as fine too."));
            _pageTips.SetToolTip(_locLine, L.T("网站获得定位权限后，可通过浏览器读取 Windows 定位得到的真实位置（依据附近的 Wi-Fi，不依据 IP），代理无法隐藏。检查 Windows 定位服务，以及 Chrome、Edge、Firefox 是否禁止网站获取位置。",
                                           "A site given the location permission can read, through the browser, the real position Windows finds (from the Wi-Fi networks nearby, not the IP), which the proxy does not hide. Checks Windows' location service, and whether Chrome, Edge and Firefox keep the location from sites."));
            _pageTips.SetToolTip(_dnsLine, L.T("DNS 泄漏测试（bash.ws，每 30 分钟一次）：经代理访问几个一次性域名，查看是哪些 DNS 服务器解析了它们；出现国内 DNS 服务器即为泄漏。", "DNS leak test (bash.ws, every 30 minutes): looks up a few one-off domains through the proxy and sees which DNS servers resolved them; a domestic DNS server means a leak. ") +
                                           L.T("另外通过一个随机域名确认本机 DNS 由 Clash 接管（fake-ip），查询不会直接发给运营商。", "A random domain also confirms that Clash handles this PC's DNS (fake-ip), so queries do not go straight to the ISP."));
            _rtcTipShown = RtcTip(null);
            _pageTips.SetToolTip(_rtcLine, _rtcTipShown);

            // the programs set to go direct, around the proxy and with the real IP
            _directAdd = new FlatButton(L.T("添加程序…", "Add program…"), ButtonKind.Ghost, Theme.GlyphAdd) { Margin = Padding.Empty };
            _directAdd.Click += (s, e) => AddDirectApp();
            _pageTips.SetToolTip(_directAdd, L.T("选择一个程序（.exe），允许它绕过断网保护直接联网", "Pick a program (.exe) to let it go online directly, around protection"));
            _directCard = new Section(colW, L.T("直连程序", "Direct programs"),
                L.T("列表中的程序不受断网保护限制，可绕过代理、使用真实 IP 联网。适用于 ToDesk、Steam 等被断网保护拦截后无法正常使用的程序。", "Programs on this list are not held by protection: they may bypass the proxy and use the real IP. For programs like ToDesk and Steam that do not work when protection blocks them."),
                _directAdd) { Margin = Padding.Empty };
            _directList = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
            _directCard.Add(_directList);
            _directShown = null;

            _sideBySide = wide;
            if (wide)
            {
                // left: what the sites see, then the direct programs; right: the protection
                var cols = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty };
                FlowLayoutPanel left = Column(), right = Column();
                left.Margin = new Padding(0, 0, Gap, 0);
                _exitCard.Margin = new Padding(0, 0, 0, Gap);
                left.Controls.Add(_exitCard);
                left.Controls.Add(_directCard);
                right.Controls.Add(_protCard);
                cols.Controls.Add(left);
                cols.Controls.Add(right);
                _main.Controls.Add(cols);
            }
            else
            {
                _protCard.Margin = new Padding(0, 0, 0, Gap);
                _exitCard.Margin = new Padding(0, 0, 0, Gap);
                _main.Controls.Add(_protCard);
                _main.Controls.Add(_exitCard);
                _main.Controls.Add(_directCard);
            }

            _scroll.Controls.Add(_main);
            _scroll.ResumeLayout(true);
        }

        StatTile SiteTile(WebSite site, string label, int width, string link)
        {
            var t = new StatTile(site.Glyph, label, width) { Tint = site.Tint, Link = link };
            t.Click += (s, e) => OpenSite(site.Key);
            return t;
        }

        static FlowLayoutPanel Column()
        {
            return new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Margin = Padding.Empty,
            };
        }

        /// <summary>Centers the overview in the area right of the side bar.</summary>
        void Arrange()
        {
            if (_main == null) return;
            Point o = _scroll.AutoScrollPosition;
            _main.Location = new Point(o.X + PageWidth.Left(_scroll.Width, _w), o.Y + Pad);
        }

        /// <summary>
        /// Side by side, the two columns under the scores end on the same line: the last card
        /// of the shorter one grows (again whenever what they show changes).
        /// </summary>
        void Balance()
        {
            if (!_sideBySide || _exitCard == null) return;
            var free = new Size(_exitCard.Width, 0);
            _directCard.MinimumSize = free;
            _protCard.MinimumSize = free;
            int direct = _directCard.GetPreferredSize(Size.Empty).Height;
            int left = _exitCard.GetPreferredSize(Size.Empty).Height + _exitCard.Margin.Vertical + direct;
            int right = _protCard.GetPreferredSize(Size.Empty).Height;
            if (left < right) _directCard.MinimumSize = new Size(free.Width, direct + right - left);
            else _protCard.MinimumSize = new Size(free.Width, left);
        }

        /// <summary>The label column for rows: the widest label in its font, and some room after it.</summary>
        static int LabelWidth(IEnumerable<string> labels, Font font, IEnumerable<string> small, Font smallFont)
        {
            int w = 0;
            foreach (string t in labels) w = Math.Max(w, TextRenderer.MeasureText(t, font).Width);
            foreach (string t in small) w = Math.Max(w, TextRenderer.MeasureText(t, smallFont).Width);
            return w + Ui.Px(20);
        }

        static SourceRow Row(Section s, int width, int labelWidth, string what, string source)
        {
            var r = new SourceRow(width, what, source, labelWidth);
            s.Add(r);
            return r;
        }

        /// <summary>One label / value row in a section.</summary>
        static StatusLine AddRow(Section s, string label, int lw)
        {
            var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Ui.Pad(0, 4, 0, 4) };
            row.Controls.Add(new Label { Text = label, AutoSize = false, Width = lw, Height = Ui.Px(20), ForeColor = Theme.Muted, Margin = Padding.Empty, TextAlign = ContentAlignment.TopLeft });
            var v = new StatusLine(s.ContentWidth - lw) { AutoHide = false, Margin = Padding.Empty };
            v.Set(Mark.Wait, L.T("检查中…", "Checking…"));
            row.Controls.Add(v);
            s.Add(row);
            return v;
        }

        /// <summary>A thin line between the parts of a card.</summary>
        static Panel Divider(int width)
        {
            return new Panel { Width = width, Height = 1, BackColor = Theme.Border, Margin = Ui.Pad(0, 12, 0, 12) };
        }

        // ------------------------------------------------------------ window

        /// <summary>Shows the window where it was last time (or centered), maximized if it was.</summary>
        public void ShowRestored()
        {
            bool max = false;
            try
            {
                string[] p = File.Exists(BoundsPath) ? File.ReadAllText(BoundsPath).Split(' ') : new string[0];
                int x, y, w, h;
                if (p.Length >= 5 && int.TryParse(p[0], out x) && int.TryParse(p[1], out y) && int.TryParse(p[2], out w) && int.TryParse(p[3], out h))
                {
                    var r = new Rectangle(x, y, Math.Max(w, MinimumSize.Width), Math.Max(h, MinimumSize.Height));
                    // Only where a screen still is (a monitor may be gone): its title bar must be reachable.
                    var grip = new Rectangle(r.X + Ui.Px(40), r.Y, Math.Max(1, r.Width - Ui.Px(80)), Ui.Px(30));
                    if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(grip)))
                    {
                        Bounds = r;
                        max = p[4] == "1";
                    }
                    else Center();
                }
                else Center();
            }
            catch { Center(); }
            Show();
            if (max) WindowState = FormWindowState.Maximized;
        }

        void Center()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(Math.Max(wa.Left, wa.Left + (wa.Width - Width) / 2), Math.Max(wa.Top, wa.Top + (wa.Height - Height) / 2));
        }

        void SaveBounds()
        {
            if (!IsHandleCreated || WindowState == FormWindowState.Minimized) return;
            Rectangle b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            try
            {
                File.WriteAllText(BoundsPath, b.X + " " + b.Y + " " + b.Width + " " + b.Height + " " +
                                              (WindowState == FormWindowState.Maximized ? "1" : "0"));
            }
            catch { }
        }

        FormWindowState _lastState = FormWindowState.Normal;

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            SaveBounds();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (WindowState != _lastState)
            {
                _lastState = WindowState;
                if (Visible) SaveBounds();
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = null; // the switch would otherwise open with a focus ring
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // A web page's browser takes a lot of memory: free it while the window is hidden.
            if (!Visible) foreach (WebPage p in _webPages.Values) p.Unload();
            else
            {
                var web = _current as WebPage;
                if (web != null) web.Load();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveBounds();
            // Closing the window only hides it; the tray keeps running (and so does a script run).
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (_app != null) _app.WindowClosed();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _relayout.Dispose();
                _tips.Dispose();
                if (_pageTips != null) _pageTips.Dispose();
                if (_logo != null && _logo.Image != null) _logo.Image.Dispose();
            }
            base.Dispose(disposing);
        }

        void ToggleHideIps()
        {
            _hideIps = !_hideIps;
            try
            {
                if (_hideIps) File.WriteAllText(HideIpsPath, "");
                else File.Delete(HideIpsPath);
            }
            catch { }
            ShowHideButton();
            _runShown = null;
            if (_v != null) Draw();
        }

        void ShowHideButton()
        {
            _hide.Text = _hideIps ? L.T("显示 IP", "Show IP") : L.T("隐藏 IP", "Hide IP");
            _hide.Glyph = _hideIps ? Theme.GlyphView : Theme.GlyphHide;
        }

        /// <summary>For previews: mask the IPs without touching the saved setting.</summary>
        public void PreviewHideIps(bool on)
        {
            _hideIps = on;
            ShowHideButton();
            _runShown = null;
        }

        /// <summary>Text as shown: with the IPs masked while 「隐藏 IP」 is on (for screenshots).</summary>
        string M(string s) { return _hideIps ? Redactor.MaskIps(s) : s; }

        // ------------------------------------------------------------ state

        public void Render(LocalState l, ExitState x, Verdict v, bool busy, bool restricted, string exitNotice = null)
        {
            _l = l; _x = x; _v = v; _busy = busy; _restricted = restricted; _exitNotice = exitNotice;
            Draw();
        }

        void Draw()
        {
            LocalState l = _l;
            ExitState x = _x;
            Verdict v = _v;
            bool busy = _busy;
            _scroll.SuspendLayout();
            _banner.Visible = _restricted;
            bool notice = !string.IsNullOrEmpty(_exitNotice); // (Visible reads false until the window is shown)
            _notice.Visible = notice;
            if (notice) _noticeText.Set(Mark.Warn, M(_exitNotice));

            _refresh.Enabled = !busy;
            _checked.Text = busy ? L.T("正在检查…", "Checking…") : x != null ? L.T("上次检查 ", "Last check ") + x.Time.ToString("HH:mm:ss") : "";
            DrawHero(v);

            // the three sites' scores
            DrawSuper(x);
            DrawPure(x, busy);
            DrawTrust(x, busy);

            // what each site sees
            SetOverseasRow(x, busy);
            foreach (AiService a in AiService.All) SetAiRow(a, x, busy);
            SetTypeRow(x, busy);
            SetExit(_rDomestic, x == null ? null : x.Domestic, busy, false);
            SetTimeZoneRow(x);
            SetLocationRow(l);

            DrawProtection(l);
            ShowWizardNav();
            DrawSideStatus();
            DrawRecords();

            // runtime
            if (l != null)
            {
                // the core's row is named after the core in use now (it may have changed since the window was made)
                var coreLabel = _states[1].Parent != null && _states[1].Parent.Controls.Count > 0 ? _states[1].Parent.Controls[0] as Label : null;
                string coreName = CoreHost.Current.ServiceLabel;
                if (coreLabel != null && coreLabel.Text != coreName) coreLabel.Text = coreName;
                _states[0].Set(l.TunUp ? Mark.Ok : Mark.Fail, l.TunUp ? L.T("已连接（" + l.TunName + "）", "Connected (" + l.TunName + ")") : L.T("未连接", "Not connected"));
                _states[1].Set(!l.ServiceInstalled ? Mark.Fail : l.ServiceRunning ? Mark.Ok : Mark.Fail,
                    !l.ServiceInstalled ? L.T("未安装", "Not installed") : l.ServiceRunning ? L.T("运行中", "Running") : L.T("已停止", "Stopped"));
                Mark wm;
                string wt = Watchdog(l, out wm);
                _states[2].Set(wm, wt);
            }
            SetDnsRow(x, busy);
            SetWebRtcRow(x, l, busy);
            DrawDirect(l);
            DrawAcceptance();
            _scroll.ResumeLayout(true);
            Balance();
            Arrange();
        }

        void DrawHero(Verdict v)
        {
            Color soft, edge;
            switch (v.Severity)
            {
                case Severity.Good: case Severity.Info: soft = Theme.GoodSoft2; edge = Theme.Mix(Theme.GoodSoft2, Theme.Good, 0.25f); break;
                case Severity.Warn: soft = Theme.WarnSoft2; edge = Theme.Mix(Theme.WarnSoft2, Theme.Warn, 0.3f); break;
                case Severity.Bad: soft = Theme.BadSoft2; edge = Theme.Mix(Theme.BadSoft2, Theme.Bad, 0.3f); break;
                default: soft = Theme.Hover; edge = Theme.Border; break;
            }
            _hero.Tint = soft;
            _hero.BorderColor = edge;
            Image old = _icon.Image;
            _icon.Image = TrayApp.BitmapFor(v, Ui.Px(52));
            if (old != null) old.Dispose();
            _headline.Text = v.Headline;
            Color hc = TrayApp.ColorFor(v);
            // the tray's state colors, as text on the dark card
            _headline.ForeColor = hc == Icons.Green ? Theme.GoodText : hc == Icons.Amber ? Theme.WarnText : hc == Icons.Red ? Theme.BadText :
                                  hc == Icons.Brand ? Theme.Info : Theme.Text;
            _advice.Text = M(v.Advice);
            _heroShown.Clear();
            if (v.VergeClosed) { _heroShown.Add(_heroVerge); if (!v.UpdateHelpers) _heroShown.Add(_heroOff); } // (updating the watchdog is the way to go direct then)
            if (v.VergeQuit) _heroShown.Add(_heroVerge);
            if (v.IsGated) _heroShown.Add(_heroGate);
            if (v.UpdateHelpers) _heroShown.Add(_heroHelpers);
            _heroVerge.Text = L.T("打开 ", "Open ") + CoreHost.Current.Name;
            foreach (FlatButton b in new[] { _heroVerge, _heroOff, _heroHelpers, _heroGate }) b.Visible = _heroShown.Contains(b);
            DrawRoute(_l, _x);
            LayoutHero();
            _hero.Invalidate(true);
        }

        void LayoutHero()
        {
            int w = _hero.Width, p = Ui.Px(24);
            _icon.Location = new Point(p, p);
            int tx = _icon.Right + Ui.Px(14);
            bool side = w >= Ui.Px(640); // buttons on the right; below the text when narrow
            int bw = _hide.Width + Ui.Px(4) + _refresh.Width;
            int tw = side ? w - tx - bw - p - Ui.Px(12) : w - tx - p;
            // One line: a verdict that would wrap (a long one, or in English) takes the title size instead.
            Font hf = TextRenderer.MeasureText(_headline.Text, Theme.Display).Width <= tw ? Theme.Display : Theme.Title;
            if (_headline.Font != hf) _headline.Font = hf;
            _headline.MaximumSize = new Size(tw, 0);
            _advice.MaximumSize = new Size(tw, 0);
            _headline.Location = new Point(tx, p - Ui.Px(5));
            _icon.Top = _headline.Top + Math.Max(0, (_headline.Height - _icon.Height) / 2);
            _advice.Location = new Point(tx, _headline.Bottom + Ui.Px(4));
            int bottom = Math.Max(_icon.Bottom, _advice.Bottom);
            // 打开 Clash Verge / 关闭断网保护 / 更新自愈任务 in a row under the advice, lined up with its text
            int hx = tx;
            foreach (FlatButton b in _heroShown)
            {
                b.Location = new Point(hx, _advice.Bottom + Ui.Px(12));
                hx = b.Right + Ui.Px(8);
                bottom = Math.Max(bottom, b.Bottom);
            }
            if (side)
            {
                // the buttons top right, when it was checked under them (lined up with the text in the button)
                _refresh.Location = new Point(w - p + Ui.Px(8) - _refresh.Width, p - Ui.Px(6));
                _hide.Location = new Point(_refresh.Left - Ui.Px(4) - _hide.Width, _refresh.Top);
                _checked.Location = new Point(_refresh.Right - Ui.Px(14) - _checked.PreferredWidth, _refresh.Bottom + Ui.Px(2));
                bottom = Math.Max(bottom, _checked.Bottom);
            }
            else
            {
                _hide.Location = new Point(tx - Ui.Px(14), bottom + Ui.Px(8));
                _refresh.Location = new Point(_hide.Right + Ui.Px(4), _hide.Top);
                _checked.Location = new Point(_refresh.Right + Ui.Px(6), _refresh.Top + (_refresh.Height - _checked.PreferredHeight) / 2);
                bottom = _refresh.Bottom - Ui.Px(6);
            }
            // the route map under it all, across the card
            _route.Width = w - p * 2;
            _route.Location = new Point(p, bottom + Ui.Px(22));
            _hero.Height = _route.Bottom + p - Ui.Px(6);
        }

        /// <summary>
        /// The route map in the banner, from what was measured: this PC (the domestic IP), the TUN
        /// adapter, the proxy exit (the overseas IP, residential or data center), and what
        /// overseas sites see. Where traffic gets through, dots run along the line.
        /// </summary>
        void DrawRoute(LocalState l, ExitState x)
        {
            bool deployed = l != null && l.Deployed;
            bool tun = l != null && l.TunUp;
            bool guard = deployed && !l.OffFlag && l.KillSwitchOn;
            ExitInfo dom = x == null ? null : x.Domestic, ovs = x == null ? null : x.Overseas;
            bool leak = x != null && Probe.IsLeak(x);
            bool exitOk = ovs != null && ovs.Ok && !leak;
            bool quit = l != null && l.VergeQuit; // direct on purpose: the real IP is expected

            var pc = new RouteMap.Stop { Glyph = Theme.GlyphPc, Title = L.T("本机", "This PC") };
            if (dom != null && dom.Ok) { pc.Mark = Mark.Ok; pc.Line1 = M(dom.Ip); pc.Line2 = dom.Where; }
            else { pc.Line1 = dom == null ? L.T("检查中…", "Checking…") : L.T("国内网站无法访问", "Domestic sites unreachable"); pc.Line2 = L.T("国内 IP", "Domestic IP"); }

            var nic = new RouteMap.Stop { Glyph = Theme.GlyphLock, Title = L.T("虚拟网卡 TUN", "Virtual adapter TUN") };
            if (l == null) nic.Line1 = L.T("检查中…", "Checking…");
            else if (quit && !tun) { nic.Mark = Mark.Wait; nic.Line1 = L.T("未使用", "Not in use"); nic.Line2 = CoreHost.For(L.T("Clash Verge 已退出", "Clash Verge is quit")); }
            else if (tun)
            {
                nic.Mark = Mark.Ok; nic.Line1 = L.T("已连接", "Connected");
                // The service keeps a core whose window was closed (or starts one again): still the proxy.
                nic.Line2 = !l.ClientRunning ? L.T("界面已关闭，内核仍在运行", "Window closed, core running")
                          : CoreHost.Current.ServiceLabel + (l.ServiceRunning ? L.T("运行中", " running") : L.T("未运行", " not running"));
            }
            else { nic.Mark = deployed ? Mark.Fail : Mark.Wait; nic.Line1 = L.T("未连接", "Not connected"); nic.Line2 = !deployed ? L.T("尚未部署", "Not installed") : !l.ClientRunning ? CoreHost.For(L.T("Clash Verge 未运行", "Clash Verge is not running"))
                : CoreHost.Current.IsBuiltin ? (l.ServiceRunning ? L.T("内置内核未开启虚拟网卡", "The built-in core has no TUN") : L.T("内置内核未运行", "The built-in core is not running"))
                : CoreHost.For(L.T("请在 Clash Verge 中开启虚拟网卡模式", "Turn on TUN mode in Clash Verge")); }

            var exit = new RouteMap.Stop { Glyph = Theme.GlyphPin2, Title = L.T("代理出口", "Proxy exit") };
            string kind = ExitKind(x);
            if (exitOk)
            {
                exit.Mark = kind == L.T("机房", "Datacenter") ? Mark.Warn : Mark.Ok;
                exit.Line1 = M(ovs.Ip);
                exit.Line2 = ovs.Country + (ovs.Country.Length > 0 && kind.Length > 0 ? " · " : "") + kind;
            }
            else if (leak) { exit.Mark = quit ? Mark.Wait : Mark.Fail; exit.Line1 = quit ? L.T("未使用", "Not in use") : L.T("已被绕过", "Bypassed"); }
            else if (ovs != null) { exit.Mark = tun ? Mark.Fail : Mark.Wait; exit.Line1 = L.T("无法连接", "Cannot connect"); exit.Line2 = ovs.Error; }
            else exit.Line1 = L.T("检查中…", "Checking…");

            var site = new RouteMap.Stop { Glyph = Theme.GlyphGlobe, Title = L.T("海外网站", "Overseas sites") };
            if (leak) { site.Mark = quit ? Mark.Warn : Mark.Fail; site.Line1 = quit ? L.T("看到的是真实 IP", "Sees the real IP") : L.T("看到的是国内 IP", "Sees the domestic IP"); }
            else if (exitOk)
            {
                StunReply udp = x.Udp == null ? null : Probe.UdpLeak(x);
                site.Mark = udp != null ? Mark.Fail : Mark.Ok;
                site.Line1 = L.T("只看到出口 IP", "Sees only the exit IP");
                site.Line2 = x.Udp == null ? "" : udp != null ? L.T("WebRTC 泄漏了真实 IP", "WebRTC leaked the real IP") : L.T("WebRTC、QUIC 无泄漏", "WebRTC, QUIC: no leak");
            }
            else { site.Line1 = ovs == null ? L.T("检查中…", "Checking…") : L.T("无法访问", "Unreachable"); site.Line2 = ovs != null && guard ? L.T("真实 IP 同样无法外出", "The real IP cannot get out either") : ""; }

            var links = new RouteMap.Link[3];
            var marks = new Mark[3];
            var notes = new string[3];
            if (tun) links[0] = RouteMap.Link.Flow;
            else if (quit) { links[0] = RouteMap.Link.Cut; marks[0] = Mark.Warn; notes[0] = L.T("不经代理", "Not through the proxy"); }
            else if (guard) { links[0] = RouteMap.Link.Cut; marks[0] = Mark.Warn; notes[0] = L.T("已断网，未泄漏 IP", "Cut off, the IP did not leak"); }
            else if (deployed) { links[0] = RouteMap.Link.Cut; marks[0] = Mark.Fail; notes[0] = L.T("未连接", "Not connected"); }
            if (tun && exitOk) links[1] = RouteMap.Link.Flow;
            else if (tun && ovs != null && !ovs.Ok) { links[1] = RouteMap.Link.Cut; marks[1] = guard ? Mark.Warn : Mark.Fail; notes[1] = L.T("出口无法连接", "The exit cannot connect"); }
            if (exitOk) links[2] = RouteMap.Link.Flow;
            _route.LeakExpected = quit;
            _route.Set(new[] { pc, nic, exit, site }, links, marks, notes,
                !leak ? null : quit ? CoreHost.For(L.T("直连：Clash Verge 已退出，海外网站看到的是真实 IP", "Direct: Clash Verge is quit, overseas sites see the real IP"))
                                    : L.T("流量绕过了代理：海外网站看到的是国内 IP", "Traffic went around the proxy: overseas sites see the domestic IP"));
            RouteInfo nodes = x == null ? null : x.Route;
            _route.SetHops(nodes == null || nodes.Jump == null ? null : nodes.Jump + (nodes.JumpAuto ? L.T("（自动）", " (auto)") : ""),
                           nodes == null ? null : nodes.JumpType, nodes == null ? null : nodes.Residential);
        }

        /// <summary>住宅, 移动网络, 机房, or "" for the overseas exit (IPPure and ip-api.com, as in the 类型 row).</summary>
        static string ExitKind(ExitState x)
        {
            IpPure p = Probe.CurrentPure(x);
            IpType t = Probe.CurrentType(x);
            bool pureOk = p != null && p.Ok && p.Ip == p.ForIp, apiOk = t != null && t.Ok;
            if (!pureOk && !apiOk) return "";
            bool? pureRes = pureOk ? p.Residential : (bool?)null;
            bool? apiRes = apiOk ? !t.Hosting : (bool?)null;
            if (pureRes != false && apiRes != false) return apiOk && t.Mobile ? L.T("移动网络", "Mobile network") : L.T("住宅", "Residential");
            if (pureRes != true && apiRes != true) return L.T("机房", "Datacenter");
            return L.T("住宅或机房", "Residential or datacenter");
        }

        /// <summary>暂停…: a menu of durations; 立即恢复 while paused.</summary>
        void PauseClicked()
        {
            if (_app == null) return;
            LocalState l = _app.Local;
            if (l != null && l.Deployed && l.Paused)
            {
                _app.ResumeProtection(this);
                return;
            }
            if (_pauseMenu == null)
            {
                _pauseMenu = new ContextMenuStrip();
                MenuRenderer.Apply(_pauseMenu);
                foreach (int m in TrayApp.PauseChoices)
                {
                    int minutes = m;
                    var it = new ToolStripMenuItem(L.T("暂停 ", "Pause for ") + ScriptAction.Duration(minutes));
                    it.Click += (s, e) => { if (_app != null) _app.PauseProtection(this, minutes); };
                    _pauseMenu.Items.Add(it);
                    MenuRenderer.Item(it);
                }
            }
            _pauseMenu.Show(_pause, new Point(0, _pause.Height));
        }

        void DrawProtection(LocalState l)
        {
            bool deployed = l != null && l.Deployed;
            bool on = l != null && l.ProtectionOn;
            bool paused = deployed && l.Paused;
            bool quit = deployed && l.VergeQuit;
            _protText.Text = l == null ? L.T("正在检查…", "Checking…") :
                !l.Deployed ? L.T("尚未部署。部署后，代理一旦断开即自动断网，真实 IP 不会泄漏。", "Not installed yet. Once installed, the network is cut as soon as the proxy drops, so the real IP does not leak.") :
                l.OffFlag ? L.T("已关闭：代理断开时，程序会直接使用真实 IP 联网。\n打开开关即可重新开启保护。", "Off: when the proxy drops, programs use your real IP.\nTurn the switch on to protect again.") :
                paused ? (l.PauseUntil.Value > DateTime.Now
                             ? L.T("已暂停，" + l.PauseUntil.Value.ToString("HH:mm") + " 自动恢复（" + Probe.PauseLeft(l.PauseUntil.Value) + "）。\n暂停期间代理断开时，程序会直接使用真实 IP 联网。",
                                   "Paused until " + l.PauseUntil.Value.ToString("HH:mm") + " (" + Probe.PauseLeft(l.PauseUntil.Value) + ").\nWhile paused, programs use your real IP if the proxy drops.")
                             : L.T("暂停已结束，自愈任务正在恢复保护…", "The pause is over; the watchdog is turning protection back on…")) :
                quit ? CoreHost.For(L.T("已开启，Clash Verge 退出期间暂时放行直连（真实 IP）。\n重新打开 Clash Verge 后 1 分钟内自动恢复。", "On; direct access (real IP) while Clash Verge is quit.\nOpen Clash Verge again and it is back within a minute.")) :
                l.KillSwitchOn ? L.T("已开启：代理断开时自动断网。\n", "On: the network is cut when the proxy drops.\n") + l.KillSwitchDetail :
                l.KillSwitchReadError != null ? L.T("无法读取断网保护规则的状态（", "The protection filters cannot be read (") + l.KillSwitchReadError + L.T("）。", ").") :
                L.T("异常：", "Fault: ") + l.KillSwitchDetail + L.T("。\n打开开关即可重新开启保护。", ".\nTurn the switch on to protect again.");
            _protText.ForeColor = l != null && l.Deployed && !l.OffFlag && !paused && !quit && l.KillSwitchMissing ? Theme.BadText : Theme.Muted;
            // (Visible reads false until the window is shown, so decide from the state.)
            bool showDeploy = l != null && !deployed;
            _toggle.Visible = !showDeploy;
            _toggle.Checked = on;
            _toggle.Enabled = l != null && (on ? l.Deployed : Paths.ScriptsDir != null);
            _deploy.Visible = showDeploy;
            _deploy.Enabled = Paths.ScriptsDir != null;
            Control right = showDeploy ? (Control)_deploy : _toggle;
            _protText.MaximumSize = new Size(Math.Max(Ui.Px(120), _protRow.Width - right.Width - Ui.Px(20)), 0);
            _protText.Location = new Point(0, _protTitle.Bottom + Ui.Px(4));
            // 暂停… while on, 立即恢复 while paused: under the text. (Nothing to pause while Clash Verge is quit.)
            bool showPause = (on && !quit) || paused;
            _pause.Visible = showPause;
            if (showPause)
            {
                _pause.Text = paused ? L.T("立即恢复", "Resume now") : L.T("暂停…", "Pause…");
                _pause.Glyph = paused ? Theme.GlyphPlay : Theme.GlyphPause;
                _pause.Kind = paused ? ButtonKind.Primary : ButtonKind.Secondary;
                _pause.Enabled = Paths.ScriptsDir != null;
                _pause.Location = new Point(0, _protText.Bottom + Ui.Px(10));
            }
            int h = Math.Max(showPause ? _pause.Bottom : _protText.Bottom, right.Height);
            right.Location = new Point(_protRow.Width - right.Width, Math.Max(0, (h - right.Height) / 2));
            _protRow.Height = h + Ui.Px(2);
        }
    }
}
