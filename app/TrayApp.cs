using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace ExitLock
{
    /// <summary>
    /// Tray icon + menu. Polls local state every 10 s and the exit IPs every 60 s (3 minutes
    /// once the exit has been steady for a while, see <see cref="ExitPace"/>), all off the UI
    /// thread, and never needs admin rights itself.
    /// </summary>
    sealed class TrayApp : ApplicationContext
    {
        const int LocalIntervalMs = 10 * 1000;
        const int SlowIntervalSec = 5 * 60; // STUN and the AI services; also on 立即检查 (not on the 15-second confirming re-checks)

        readonly Control _ui; // marshals background results onto the UI thread
        readonly NotifyIcon _tray;
        readonly ContextMenuStrip _menu;
        readonly ToolStripMenuItem _miHeadline, _miToggle, _miPause, _miRestore, _miAcceptance, _miAutostart, _miIpAlert, _miUpdate, _miOpenClient;

        /// <summary>How long 暂停保护 can pause, in minutes (the menu's choices).</summary>
        public static readonly int[] PauseChoices = { 5, 15, 30, 60, 120 };
        readonly Timer _timer;
        readonly EventWaitHandle _showSignal;
        RegisteredWaitHandle _showWait;
        StatusForm _form;
        RunnerForm _runner;

        LocalState _local;
        ExitState _exits;
        Verdict _verdict = new Verdict { State = Overall.Checking, Severity = Severity.Neutral, Headline = L.T("正在检查…", "Checking…") };
        int _overseasFailStreak;
        int _udpRetries; // slow checks brought forward in a row because no STUN server answered
        DateTime _lastExitCheck = DateTime.MinValue, _lastSlowCheck = DateTime.MinValue;
        readonly ExitPace _pace = new ExitPace(); // how often the overseas exit is checked
        int _localBusy, _exitBusy;
        Overall? _notified;
        // Traffic may leave directly (protection off, paused, not set up, or Clash Verge quit) or
        // not, as last read; null before the first read. When it flips, exit results from before
        // no longer hold: one from before 开启保护 still shows the real IP, which with protection
        // on reads as a leak until the next check (seen on 2026-12-07: "IP 泄漏" 10-14 s after
        // each 开启保护 that followed 关闭保护并退出 Clash Verge). _exitEpoch counts the flips;
        // a check started before one is not used.
        bool? _direct;
        int _exitEpoch;
        ExitState _carry; // the results before the last flip: only their IP lookups are reused

        readonly AiGate _gate = new AiGate();
        TrafficMeter _meter;
        readonly DateTime _started = DateTime.Now;

        public TrayApp(EventWaitHandle showSignal, bool firstRun)
        {
            _ui = new Control();
            _ui.CreateControl();
            IntPtr unused = _ui.Handle;

            // Right-click menu: what people do often on top, the rest under 更多.
            _menu = new ContextMenuStrip();
            MenuRenderer.Apply(_menu);
            _miHeadline = Item(L.T("正在检查…", "Checking…"), '\0', ShowStatus);
            _miHeadline.Font = Theme.Strong;
            _menu.Items.Add(_miHeadline);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(Item(L.T("打开主界面", "Open ExitLock"), Theme.GlyphHome, ShowStatus));
            _menu.Items.Add(Item(L.T("管理节点（更换住宅 / 添加跳板）…", "Manage nodes (change the residential / add jumps)…"), Theme.GlyphSwitch, ShowNodes));
            _menu.Items.Add(Item(L.T("立即检查", "Check now"), Theme.GlyphRefresh, RefreshNow));
            _miUpdate = Item(L.T("更新", "Update"), Theme.GlyphDownload, () => StartUpdate(null));
            _miUpdate.Visible = false; // once a newer release is found
            _menu.Items.Add(_miUpdate);
            _menu.Items.Add(new ToolStripSeparator());
            _miToggle = Item(L.T("关闭断网保护（临时）", "Turn protection off (for now)"), Theme.GlyphPower, () => ToggleProtection(null));
            _menu.Items.Add(_miToggle);
            _miPause = Item(L.T("暂停断网保护", "Pause protection"), Theme.GlyphPause, null);
            _miPause.DropDown.Renderer = new MenuRenderer();
            _miPause.DropDown.BackColor = Theme.Surface;
            foreach (int m in PauseChoices)
            {
                int minutes = m;
                _miPause.DropDownItems.Add(Item(ScriptAction.Duration(minutes), '\0', () => PauseProtection(null, minutes)));
            }
            _menu.Items.Add(_miPause);
            _miAcceptance = Item(L.T("运行普通验收", "Run the acceptance"), Theme.GlyphTasks, () => RunAcceptance(null));
            _menu.Items.Add(_miAcceptance);
            _menu.Items.Add(new ToolStripSeparator());
            var sub = Item(L.T("更多", "More"), Theme.GlyphMore, null);
            sub.DropDown.Renderer = new MenuRenderer();
            sub.DropDown.BackColor = Theme.Surface;
            sub.DropDownItems.Add(Item(L.T("部署向导（首次使用 / 重新部署）…", "Setup wizard (first use / set up again)…"), Theme.GlyphSettings, ShowWizard));
            sub.DropDownItems.Add(Item(L.T("导出诊断包", "Export diagnostics"), Theme.GlyphPackage, () => ExportDiagnostics(null)));
            _miOpenClient = Item(L.T("打开 Clash Verge", "Open Clash Verge"), Theme.GlyphOpen, OpenClashVerge);
            sub.DropDownItems.Add(_miOpenClient);
            _miRestore = Item(L.T("恢复到部署前…", "Restore the pre-install state…"), Theme.GlyphUndo, () => ConfirmRestore(null));
            sub.DropDownItems.Add(_miRestore);
            sub.DropDownItems.Add(new ToolStripSeparator());
            _miAutostart = Item(L.T("开机自动启动", "Start at login"), '\0', ToggleAutostart);
            sub.DropDownItems.Add(_miAutostart);
            _miIpAlert = Item(L.T("海外出口 IP 变化提醒", "Alert when the overseas exit IP changes"), '\0', ToggleIpAlert);
            sub.DropDownItems.Add(_miIpAlert);
            sub.DropDownItems.Add(Item(L.T("在桌面创建「恢复网络」快捷方式", "Create a \"Get the network back\" desktop shortcut"), Theme.GlyphLink, () => CreateShortcut(true)));
            sub.DropDownItems.Add(Item(L.T("检查更新", "Check for updates"), Theme.GlyphRefresh, () => CheckForUpdate(true, null)));
            sub.DropDownItems.Add(Item(L.T("关于 ExitLock ", "About ExitLock ") + App.Version, Theme.GlyphInfo, () => Shell.Open(Paths.RepoUrl)));
            _menu.Items.Add(sub);
            _menu.Items.Add(Item(L.T("遇到问题", "Help"), Theme.GlyphHelp, () => ShowOfflineHelp(null)));
            _menu.Items.Add(Item(L.T("退出 ExitLock", "Quit ExitLock"), Theme.GlyphCancel, () => Quit(null)));
            foreach (ToolStripItem it in _menu.Items) MenuRenderer.Item(it);
            _menu.Opening += (s, e) => UpdateMenu();

            _tray = new NotifyIcon
            {
                Icon = IconFor(_verdict, SystemInformation.SmallIconSize.Width),
                Text = "ExitLock",
                ContextMenuStrip = _menu,
                Visible = true,
            };
            _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowStatus(); };
            _tray.BalloonTipClicked += (s, e) =>
            {
                Action a = _balloonClick;
                _balloonClick = null;
                if (a != null) a(); else ShowStatus();
            };

            _timer = new Timer { Interval = LocalIntervalMs };
            _timer.Tick += (s, e) => Tick(false);
            _timer.Start();

            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.TimeChanged += OnTimeChanged;

            _showSignal = showSignal;
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal,
                (o, timedOut) => Post(ShowStatus), null, Timeout.Infinite, false);

            Shell.RefreshAutostartPath();
            if (firstRun) FirstRun();
            // Not deployed yet (a fresh machine, or the wizard was left before 开启保护): every
            // start opens the main window on the wizard's welcome page until it is done; it
            // picks up where the earlier run stopped once the profile is written. Not after
            // 恢复到部署前: undoing it was a choice, and 开始部署 stays in the main window.
            if (Legacy.Installed)
            {
                // Installed by the old version (ClashGuard): taken over in place, not set up again.
                App.Log("ClashGuard install found: offering to take it over");
                Post(() => OfferTakeover(null));
            }
            else if (!File.Exists(Paths.OffScript) && !File.Exists(Paths.RestoreLog))
            {
                App.Log("not deployed: opening the deploy wizard");
                Post(ShowWizard);
            }
            History.Mark("start", App.Version);
            SystemEvents.SessionEnding += OnSessionEnding;
            // read faster while the main window is on screen (it shows the numbers); Visible needs no handle, so any thread may read it
            _meter = new TrafficMeter(() => { StatusForm f = _form; return f != null && !f.IsDisposed && f.Visible; });
            Tick(true);
            StartUpdateChecks();
            ThreadPool.QueueUserWorkItem(_ => Shell.RepairShortcuts());
            // then each residential tried both ways (HTTP asks once, SOCKS5 three times); the core may still be starting
            ThreadPool.QueueUserWorkItem(_ => { CoreHost.DropStoredFakeIp(); Thread.Sleep(5000); ResidentialHttp.Check(3); });
            ShowOnTaskbar(0);
        }

        /// <summary>
        /// Windows 11 hides a new tray icon (see <see cref="Shell.PromoteTrayIcon"/>). Explorer
        /// writes the icon's settings key a moment after it first shows, so look a few times.
        /// </summary>
        void ShowOnTaskbar(int attempt)
        {
            int[] delays = { 3000, 15000, 60000 };
            if (attempt >= delays.Length) return;
            var t = new Timer { Interval = delays[attempt] };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                if (Shell.PromoteTrayIcon()) return;
                ShowOnTaskbar(attempt + 1);
            };
            t.Start();
        }

        /// <summary>
        /// The main window was closed: ExitLock keeps running in the tray. Say so once, so
        /// closing the window is not taken for quitting.
        /// </summary>
        public void WindowClosed()
        {
            try
            {
                string flag = Path.Combine(Paths.DataDir, "tray-tip.done");
                if (File.Exists(flag)) return;
                File.WriteAllText(flag, DateTime.Now.ToString("s"));
            }
            catch { return; }
            Balloon(8000, L.T("ExitLock 仍在后台运行", "ExitLock is still running"),
                L.T("窗口已关闭，断网保护和检查照常进行。单击右下角的盾牌图标可打开窗口，右键选择「退出 ExitLock」可退出程序。", "The window is closed; protection and checks go on as usual. Click the shield icon at the bottom right to open the window, or right-click it and choose Quit ExitLock to quit."), ToolTipIcon.Info);
        }

        void FirstRun()
        {
            try { Shell.SetAutostart(true); } catch (Exception e) { App.Log("autostart: " + e.Message); }
            if (File.Exists(Paths.OffScript) && !File.Exists(Shell.EmergencyShortcutPath)) CreateShortcut(false);
            Balloon(8000, L.T("ExitLock 已在右下角运行", "ExitLock is running at the bottom right"),
                L.T("盾牌的颜色表示状态：绿色为保护中，橙色为需要注意，红色为存在问题。单击查看详情，右键打开菜单。", "The shield's color shows the state: green is protected, orange needs attention, red is a problem. Click it for details, right-click for the menu."), ToolTipIcon.Info);
        }

        void Post(Action a)
        {
            try { if (!_ui.IsDisposed) _ui.BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        Action _balloonClick;

        /// <summary>A tray balloon; clicking it runs <paramref name="click"/> (default: open the main window).</summary>
        void Balloon(int ms, string title, string text, ToolTipIcon icon, Action click = null)
        {
            _balloonClick = click;
            _tray.ShowBalloonTip(ms, title, text, icon);
        }

        void OnNetworkChanged(object sender, EventArgs e)
        {
            // TUN up/down shows up here; re-check soon, including exits.
            Post(() => { _pace.Reset(); CheckSoon(3000, false); });
        }

        void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            History.Mark("stop"); // signing out or shutting down: ExitThread may not get to run
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) History.Mark("sleep");
            // Back from sleep: the TUN and the core may still be coming up, and the last
            // results are from before the sleep. Check everything, the slow checks too.
            if (e.Mode == PowerModes.Resume) Post(() => { _pace.Reset(); CheckSoon(5000, true); });
        }

        void OnTimeChanged(object sender, EventArgs e)
        {
            // Clock or time zone changed. DateTime.Now keeps the old zone until the cache is
            // cleared, and the watchdog log is written in local time: without this its age
            // would be off by the zone difference ("自愈任务超过 5 分钟没运行").
            TimeZoneInfo.ClearCachedData();
            Post(() => CheckSoon(1000, false));
        }

        void CheckSoon(int delayMs, bool all)
        {
            _lastExitCheck = DateTime.MinValue;
            var t = new Timer { Interval = delayMs };
            t.Tick += (s, a) => { t.Stop(); t.Dispose(); Tick(all); };
            t.Start();
        }

        public void RefreshNow()
        {
            _lastExitCheck = DateTime.MinValue;
            Tick(true);
        }

        /// <summary>
        /// The exits again in <paramref name="delayMs"/>, to confirm what the last check saw (a new IP, a
        /// failure): the exit check alone, not the slow ones (STUN, the AI services, the DNS leak test),
        /// unless they are due anyway.
        /// </summary>
        void RecheckExits(int delayMs)
        {
            var t = new Timer { Interval = delayMs };
            t.Tick += (s, a) =>
            {
                t.Stop();
                t.Dispose();
                _lastExitCheck = DateTime.MinValue;
                Tick(false);
            };
            t.Start();
        }

        /// <summary>Traffic may leave without the filters: protection off, paused, not set up, or Clash Verge quit.</summary>
        static bool LetsDirect(LocalState l)
        {
            return !l.Deployed || l.OffFlag || l.Paused || l.VergeQuit;
        }

        void OnLocal(LocalState l)
        {
            _local = l;
            bool direct = LetsDirect(l);
            bool flipped = _direct.HasValue && _direct.Value != direct;
            _direct = direct;
            if (flipped)
            {
                _exitEpoch++;
                if (_exits != null) _carry = _exits;
                _exits = null; // 正在检查出口 IP… until a check from after the flip comes back
                _overseasFailStreak = 0;
                App.Log("protection " + (direct ? "lets traffic out directly" : "filters traffic again") + ": exit results from before dropped, checking again");
                _pace.Reset();
                Update();
                _lastExitCheck = DateTime.MinValue;
                Tick(true, false); // busy: the check under way is dropped when it comes back, and starts this one
                return;
            }
            Update();
        }

        void Tick(bool forceExits, bool local = true)
        {
            if (local && Interlocked.CompareExchange(ref _localBusy, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    LocalState l = null;
                    try { l = Probe.Local(); }
                    catch (Exception e) { App.Log("probe local: " + e); }
                    finally { Interlocked.Exchange(ref _localBusy, 0); }
                    if (l != null) Post(() => OnLocal(l));
                });
            }
            // (the slow checks keep their own 5 minutes when the exit check is spaced wider)
            bool due = forceExits || (DateTime.Now - _lastExitCheck).TotalSeconds >= _pace.IntervalSec(DateTime.Now) ||
                       (DateTime.Now - _lastSlowCheck).TotalSeconds >= SlowIntervalSec;
            if (due && Interlocked.CompareExchange(ref _exitBusy, 1, 0) == 0)
            {
                _lastExitCheck = DateTime.Now;
                bool slow = forceExits || (DateTime.Now - _lastSlowCheck).TotalSeconds >= SlowIntervalSec;
                if (slow) _lastSlowCheck = DateTime.Now;
                ExitState k = _exits ?? _carry; // the lookups are per IP: they still hold after a flip
                IpType known = k != null ? k.Type : null;
                IpPure knownPure = k != null ? k.Pure : null;
                IpTrust knownTrust = k != null ? k.Trust : null;
                DnsState knownDns = k != null ? k.Dns : null;
                int epoch = _exitEpoch;
                bool lookups = _watch == null || !_watch.Rotating; // no IP lookups for each IP of a rotating exit
                // Nothing shown yet (just started, or protection went on or off) or 立即检查: the two
                // exits as soon as they are in, the slower checks after. Otherwise one update at the end.
                Action<ExitState> early = null;
                if (_exits == null || forceExits)
                    early = e =>
                    {
                        try { e.Route = Probe.Route(); }
                        catch (Exception ex) { App.Log("route: " + ex.Message); }
                        Post(() => OnEarlyExits(e, epoch));
                    };
                if (_form != null && _form.Visible) Render();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    ExitState x = null;
                    try
                    {
                        x = Probe.Exits(slow, known, knownPure, knownTrust, knownDns, forceExits, early, lookups);
                        try { x.Route = Probe.Route(); }
                        catch (Exception e) { App.Log("route: " + e.Message); }
                    }
                    catch (Exception e) { App.Log("probe exits: " + e); }
                    finally { Interlocked.Exchange(ref _exitBusy, 0); }
                    if (x != null) Post(() => OnExits(x, epoch));
                });
            }
        }

        // ------------------------------------------------------------ exit IP changes

        static string LastExitPath { get { return Path.Combine(Paths.DataDir, "last-exit.txt"); } }
        static string IpAlertOffPath { get { return Path.Combine(Paths.DataDir, "ip-alert.off"); } }

        ExitWatch _watch;                     // the overseas IP last seen working (kept across restarts)
        DateTime _expectExitChangeUntil;
        string _exitNotice;

        static bool IpAlertEnabled { get { return !File.Exists(IpAlertOffPath); } }

        public bool IpAlertOn { get { return IpAlertEnabled; } }

        public void ToggleIpAlert()
        {
            try
            {
                if (IpAlertEnabled) File.WriteAllText(IpAlertOffPath, "");
                else File.Delete(IpAlertOffPath);
            }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        /// <summary>管理节点 is about to switch or save: an IP change in the next few minutes is expected.</summary>
        public void ExpectExitChange()
        {
            _expectExitChangeUntil = DateTime.Now.AddMinutes(3);
            _pace.Reset();
        }

        public void DismissExitNotice()
        {
            _exitNotice = null;
            if (_form != null && _form.Visible) Render();
        }

        static string Where(string ip, string country)
        {
            return ip + (string.IsNullOrEmpty(country) ? "" : L.T("（", " (") + country + L.T("）", ")"));
        }

        /// <summary>
        /// The overseas exit IP changed without a switch in 管理节点 (the residential
        /// provider rotated it, or a node was picked elsewhere): sites and accounts now see
        /// another IP. A new IP counts once a second check (15 s later) sees it too.
        /// </summary>
        void CheckExitChange(ExitState x)
        {
            ExitInfo o = x.Overseas;
            if (o == null || !o.Ok || string.IsNullOrEmpty(o.Ip) || Probe.IsLeak(x)) return; // a leak has its own alarm
            if (_watch == null)
            {
                _watch = new ExitWatch();
                try
                {
                    string[] saved = File.Exists(LastExitPath) ? File.ReadAllLines(LastExitPath) : new string[0];
                    if (saved.Length > 0 && saved[0].Trim().Length > 0)
                    {
                        _watch.LastIp = saved[0].Trim();
                        _watch.LastCountry = saved.Length > 1 ? saved[1].Trim() : "";
                    }
                }
                catch (Exception e) { App.Log("last exit: " + e.Message); }
            }
            ExitEvent ev = _watch.Observe(o.Ip, o.Country, DateTime.Now < _expectExitChangeUntil);
            if (ev == ExitEvent.Rotating)
            {
                OnExitRotating();
                return;
            }
            if (_watch.Rotating) return; // told once: no confirming re-check and no balloon for each IP
            if (_rotatingNotice != null)
            {
                // one IP for a whole window again: the notice goes, that IP is confirmed as usual
                App.Log("exit ip: no longer rotating");
                if (_exitNotice == _rotatingNotice) _exitNotice = null;
                _rotatingNotice = null;
            }
            if (ev == ExitEvent.Unconfirmed)
            {
                RecheckExits(15000);
                return;
            }
            if (ev != ExitEvent.Recorded && ev != ExitEvent.Changed && ev != ExitEvent.ChangedExpected) return;
            App.Log("exit ip " + ev + " country=" + (ev == ExitEvent.Recorded ? "" : _watch.PrevCountry + "->") + _watch.LastCountry);
            try { File.WriteAllLines(LastExitPath, new[] { _watch.LastIp, _watch.LastCountry }); } catch (Exception e) { App.Log("last exit: " + e.Message); }
            if (ev != ExitEvent.Recorded) History.Mark("exit", ev == ExitEvent.ChangedExpected ? "switched" : "");
            if (ev != ExitEvent.Changed || !IpAlertEnabled) return;
            if (_gate.Pending == _watch.LastIp) return; // the AI services wait on it: the overview and that balloon say so already
            string from = Where(_watch.PrevIp, _watch.PrevCountry), to = Where(_watch.LastIp, _watch.LastCountry);
            _exitNotice = DateTime.Now.ToString("HH:mm") + L.T(" 海外出口 IP 发生变化：", " The overseas exit IP changed: ") + from + " → " + to + "\n" +
                          CoreHost.For(L.T("如非本人切换，请暂时不要登录重要账号：可能是住宅服务商更换了 IP，或在 Clash Verge 中选择了其他节点。", "If you did not switch it yourself, hold off on signing in to important accounts: the residential provider may have changed the IP, or another node was picked in Clash Verge."));
            Balloon(10000, L.T("海外出口 IP 发生变化", "The overseas exit IP changed"), from + " → " + to + L.T("\n如非本人切换，请暂时不要登录重要账号，并打开主界面查看。", "\nIf you did not switch it yourself, hold off on signing in to important accounts, and open ExitLock to look."), ToolTipIcon.Warning);
        }

        string _rotatingNotice; // the notice shown while the exit rotates, or null

        /// <summary>
        /// The residential hands out another IP every few requests or minutes (a rotating session):
        /// said once, on the overview and in a balloon. Until it holds one IP again there is no
        /// confirming re-check, no balloon per IP and no IP lookup per IP, and the AI gate stays as it is.
        /// </summary>
        void OnExitRotating()
        {
            App.Log("exit ip: rotating (" + ExitWatch.RotateIps + "+ ips within " + ExitWatch.RotateWindow.TotalMinutes + " minutes)");
            string text = L.T("住宅出口 IP 一直在变（轮换型住宅）：AI 服务的出口无法固定，建议在住宅服务商处改用固定（sticky）会话。",
                              "The residential exit IP keeps changing (a rotating residential): the AI services cannot keep one exit IP. Switch to a fixed (sticky) session at your residential provider.");
            _rotatingNotice = DateTime.Now.ToString("HH:mm") + " " + text;
            _exitNotice = _rotatingNotice;
            Balloon(15000, L.T("住宅出口 IP 一直在变", "The residential exit IP keeps changing"), text, ToolTipIcon.Warning);
        }

        // ------------------------------------------------------------ AI 闸门

        public bool GateOn { get { return AiGate.Enabled; } }
        /// <summary>The exit IP the AI services wait on, or null.</summary>
        public string GatePending { get { return _gate.Pending; } }
        RouteInfo _gateRoute; // the groups as the last exit check read them

        public void ToggleGate()
        {
            try { AiGate.SetEnabled(!AiGate.Enabled); }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); return; }
            if (!AiGate.Enabled) _gate.Clear();
            SwitchGates();
            Update();
            RefreshNow();
        }

        /// <summary>One service in or out of the gate; a closed gate lets it through, or holds it, at once.</summary>
        public void ToggleGateService(AiService s)
        {
            try { AiGate.SetService(s, !AiGate.ServiceOn(s)); }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); return; }
            if (AiGate.Held(_gateRoute).Count == 0) _gate.Clear();
            SwitchGates();
            if (AiGate.ServiceOn(s))
            {
                // on again: its overview row waits for a check of its own now, not a result from before it was off
                if (_exits != null) _exits.Forget(s);
                _lastSlowCheck = DateTime.MinValue;
                RefreshNow();
                return;
            }
            Update();
        }

        /// <summary>「确认使用此 IP」: the IP the services wait on becomes a confirmed one, and they go through again.</summary>
        public void ConfirmGate()
        {
            if (_gate.Confirm() == null) return;
            SwitchGates();
            Update();
            RefreshNow(); // the services' own checks again, now that they go through
        }

        /// <summary>
        /// Each gate group to what it should use now: REJECT (and its open connections closed) for a
        /// service the closed gate holds, the exit group for the rest. <paramref name="all"/> false: only
        /// the groups the core says use something else (null: unknown, left alone).
        /// </summary>
        void SwitchGates(bool all = true)
        {
            RouteInfo r = _gateRoute;
            if (r == null || r.ExitGroup == null) return;
            List<AiService> held = _gate.Pending != null ? AiGate.Held(r) : new List<AiService>();
            var moves = new List<KeyValuePair<string, string>>();
            foreach (RouteInfo.AiRoute a in r.Ai.Where(a => a.Group != null))
            {
                string want = held.Contains(a.Service) ? "REJECT" : r.ExitGroup;
                if (all || (a.Now != null && a.Now != want)) moves.Add(new KeyValuePair<string, string>(a.Group, want));
            }
            if (moves.Count == 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (KeyValuePair<string, string> m in moves)
                {
                    string err = Verge.Select(m.Key, m.Value);
                    App.Log("ai gate: " + m.Key + " -> " + m.Value + (err != null ? " failed: " + err : ""));
                    if (m.Value == "REJECT" && err == null) App.Log("ai gate: " + Verge.CloseConnectionsVia(m.Key) + " connections via " + m.Key + " closed");
                }
            });
        }

        /// <summary>
        /// After each exit check: the gate decides on the overseas IP seen (none when the check failed or
        /// leaked), and the gate groups in the core are put right when they differ (a core restarted
        /// without its memory, or the gate or a service turned off while closed).
        /// </summary>
        void ApplyGate(ExitState x)
        {
            RouteInfo r = x.Route;
            if (r == null) return; // the profile or the core could not tell: leave it
            _gateRoute = r;
            ExitInfo o = x.Overseas;
            bool seen = o != null && o.Ok && !string.IsNullOrEmpty(o.Ip) && !Probe.IsLeak(x) && o.Country != "CN";
            // A rotating exit with the gate closed: it stays closed on the IP it waits on, instead of a
            // new close, balloon and record for each IP of the rotation (null: "no IP seen", unchanged).
            if (seen && _gate.Pending != null && _watch != null && _watch.Rotating) seen = false;
            List<AiService> held = AiGate.Held(r);
            AiGate.Step step = _gate.Observe(held.Count > 0, seen ? o.Ip : null, seen ? o.Country : null);
            if (!r.Ai.Any(a => a.Group != null)) return;
            // (Now null: the core did not answer; asking it again every minute would only fill the log)
            SwitchGates(step == AiGate.Step.Close || step == AiGate.Step.Open);
            if (step != AiGate.Step.Close || (_watch != null && _watch.Rotating)) return;
            string names = AiService.Names(held);
            Balloon(15000, held.Count == 1 ? L.T("出口 IP 已变化，" + names + " 已暂停", "The exit IP changed: " + names + " waits") : L.T("出口 IP 已变化，AI 服务已暂停", "The exit IP changed: the AI services wait"),
                Where(o.Ip, o.Country) + L.T("\n确认之前 " + names + " 的连接被拒绝，其他网站不受影响。核对无误后，请在主界面点击「确认使用此 IP」。",
                                             "\nUntil it is confirmed, " + names + (held.Count == 1 ? "'s" : "") + " connections are refused; other sites carry on. Once it looks right, click Use this IP on the overview."),
                ToolTipIcon.Warning);
        }

        /// <summary>
        /// The two exits of a check still running (Probe.Exits' early; again with the lookups when
        /// the DNS leak test is still on): the verdict at once; the full result follows and replaces it. Only what is still true is carried over: UDP (this
        /// PC's network) always, Claude's exit while the overseas IP is the same.
        /// </summary>
        void OnEarlyExits(ExitState e, int epoch)
        {
            if (epoch != _exitEpoch) return;
            ExitState prev = _exits ?? _carry;
            if (prev != null)
            {
                if (e.Udp == null) e.Udp = prev.Udp;
                if (prev.Overseas != null && prev.Overseas.Ok && prev.Overseas.Ip == e.Overseas.Ip) e.CarryAi(prev);
            }
            _exits = e;
            ApplyGate(e);
            // No CheckExitChange here: the full result of the same check follows (OnExits), and a
            // second look at the same IP would turn an unconfirmed new IP into a change at once.
            Update();
        }

        void OnExits(ExitState x, int epoch)
        {
            // Started before protection went on or off: what it saw may be the other way out.
            // Still good when it ran with the filters in place and they are meant to be now.
            if (epoch != _exitEpoch && !(x.Guarded && _direct == false))
            {
                App.Log("exit check from before the protection change dropped");
                _lastExitCheck = DateTime.MinValue;
                Tick(true, false);
                return;
            }
            _carry = null;
            if (x.Udp != null)
            {
                // No STUN server answered, not even the domestic control (UDP was not up yet,
                // as right after boot): 无法确认 would stay for 5 minutes. Make the next exit
                // check (1 minute) a slow one, at most 3 times in a row.
                if (!Probe.UdpUnsure(x.Udp)) _udpRetries = 0;
                else if (_udpRetries < 3)
                {
                    _udpRetries++;
                    _lastSlowCheck = DateTime.MinValue;
                    App.Log("stun: no server answered, checking again at the next exit check (" + _udpRetries + "/3)");
                }
            }
            if (_exits != null)
            {
                // not re-checked this time
                if (x.Udp == null) x.Udp = _exits.Udp;
                x.CarryAi(_exits);
            }
            _exits = x;
            // 出口质量: only while protection is on (otherwise the check may not go through the exit at all)
            if (x.Guarded && x.Overseas != null && !Probe.IsLeak(x)) Quality.Record(x.Time, x.Overseas.Ok, x.Overseas.Ms);
            ApplyGate(x);
            CheckExitChange(x);
            _pace.Result(x.Overseas != null && x.Overseas.Ok && !Probe.IsLeak(x), x.Overseas != null ? x.Overseas.Ip : null, DateTime.Now);
            if (x.Overseas != null && !x.Overseas.Ok)
            {
                _overseasFailStreak++;
                // One miss can be a blip: confirm in 15 s (the exit check alone) instead of alarming.
                if (_overseasFailStreak == 1) RecheckExits(15000);
            }
            else _overseasFailStreak = 0;
            Update();
        }

        bool _restrictedNotified;

        /// <summary>
        /// Antivirus (seen with Kingsoft/金山毒霸) boxes in unknown exes on the Desktop and
        /// every process they start: no AppData writes, no firewall API, no Clash pipe.
        /// We do not try to get around it; we tell the user to move the folder.
        /// </summary>
        public bool Restricted
        {
            get { return Paths.DataDirIsFallback || (_local != null && _local.FirewallSource == "注册表"); }
        }

        public static string RestrictedText
        {
            get
            {
                return (Paths.OnDesktop ? L.T("ExitLock 放在桌面上，", "ExitLock is on the Desktop, which ") : L.T("ExitLock 所在的位置", "ExitLock's location ")) +
                       L.T("受到安全软件（例如金山毒霸）的限制：无法读取防火墙接口，其启动的脚本也会被拦截。\n", "is restricted by security software (such as Kingsoft Antivirus): the firewall interface cannot be read, and the scripts it starts get blocked too.\n") +
                       L.T("请将整个 ExitLock 文件夹（包括 scripts）移动到 D:\\ExitLock 等位置后重新打开。", "Move the whole ExitLock folder (with scripts) somewhere like D:\\ExitLock and open it again.");
            }
        }

        void Update()
        {
            if (Restricted && !_restrictedNotified)
            {
                _restrictedNotified = true;
                App.Log("restricted environment: dataFallback=" + Paths.DataDirIsFallback + " fw=" + (_local == null ? "?" : _local.FirewallSource) + " exe=" + Paths.ExeDir);
                Balloon(10000, L.T("ExitLock 受到安全软件限制", "ExitLock is restricted by security software"), FirstLine(RestrictedText.Replace("\n", " ")), ToolTipIcon.Warning);
            }
            _verdict = Probe.Evaluate(_local, _exits, _overseasFailStreak, _gate.Pending, AiGate.Held(_gateRoute),
                                      _gateRoute != null && AiGate.Enabled ? _gateRoute.Ai.Where(a => a.Missing && AiGate.ServiceOn(a.Service)).Select(a => a.Service).ToList() : null);
            History.State(_verdict.State, _local == null ? "" : _local.Paused ? "paused" : _local.VergeQuit ? "verge" : "");
            _tray.Icon = IconFor(_verdict, SystemInformation.SmallIconSize.Width);
            string tip = "ExitLock · " + _verdict.Headline;
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
            if (!Notify()) NotifyOnce();
            CheckVergeUpdate();
            CheckWeekly();
            CheckSubscriptions();
            if (_form != null && _form.Visible) Render();
        }

        // ------------------------------------------------------------ Clash Verge updates

        static string VergeSeenPath { get { return Path.Combine(Paths.DataDir, "verge-version.txt"); } }
        static string VergeAcceptanceOffPath { get { return Path.Combine(Paths.DataDir, "verge-acceptance.off"); } }

        string _vergeNew;          // a Clash Verge version not checked yet
        DateTime _vergeNewSeen;
        QuietRun _quiet;           // the acceptance that runs after a Clash Verge update

        /// <summary>设置 → Clash Verge 更新后自动验收 (on unless turned off).</summary>
        public bool VergeAcceptanceOn { get { return !File.Exists(VergeAcceptanceOffPath); } }

        public void ToggleVergeAcceptance()
        {
            try
            {
                if (VergeAcceptanceOn) File.WriteAllText(VergeAcceptanceOffPath, "");
                else File.Delete(VergeAcceptanceOffPath);
            }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        static void SaveVergeSeen(string version)
        {
            try { File.WriteAllText(VergeSeenPath, version, new UTF8Encoding(false)); }
            catch (Exception e) { App.Log("verge-version.txt: " + e.Message); }
        }

        /// <summary>
        /// Clash Verge was updated (its exe has another version than last time, also when the update
        /// happened while ExitLock was not running): once it has settled (2 minutes, and protected
        /// again, or 10 minutes whatever the state), run 普通验收 in the background and tell the
        /// result. An update can turn off TUN or service mode, or move the core.
        /// </summary>
        void CheckVergeUpdate()
        {
            LocalState l = _local;
            if (l == null || string.IsNullOrEmpty(l.VergeVersion) || _quiet != null || !CoreHost.Current.IsVerge) return;
            string seen;
            try { seen = File.Exists(VergeSeenPath) ? File.ReadAllText(VergeSeenPath, Encoding.UTF8).Trim() : ""; }
            catch { return; }
            if (seen == l.VergeVersion) { _vergeNew = null; return; }
            Overall s = _verdict.State;
            // The first time, or nothing to check: protection is off or not deployed, the feature is off.
            if (seen.Length == 0 || !VergeAcceptanceOn || s == Overall.Off || s == Overall.NotDeployed || Paths.ScriptsDir == null)
            {
                if (seen.Length > 0)
                {
                    App.Log("clash verge " + seen + " -> " + l.VergeVersion + ": no acceptance (state " + s + ", auto " + VergeAcceptanceOn + ")");
                    History.Mark("verge", l.VergeVersion);
                }
                SaveVergeSeen(l.VergeVersion);
                _vergeNew = null;
                return;
            }
            if (_vergeNew != l.VergeVersion)
            {
                _vergeNew = l.VergeVersion;
                _vergeNewSeen = DateTime.Now;
                App.Log("clash verge " + seen + " -> " + l.VergeVersion + ": acceptance once it has settled");
                History.Mark("verge", l.VergeVersion);
                return;
            }
            double waited = (DateTime.Now - _vergeNewSeen).TotalMinutes;
            if (waited < 2 || s == Overall.Checking || (s != Overall.Protected && waited < 10)) return;
            if (_runner != null && !_runner.IsDisposed && _runner.Busy) return; // after the user's own run
            SaveVergeSeen(l.VergeVersion); // once per version, whatever the result
            _vergeNew = null;
            string to = l.VergeVersion;
            try
            {
                _quiet = QuietRun.Start(ScriptAction.Acceptance(), r => { _quiet = null; OnVergeAcceptance(to, r); });
            }
            catch (Exception e)
            {
                App.Log("verge acceptance: " + e.Message);
                return;
            }
            Balloon(8000, L.T("Clash Verge 已更新到 " + to, "Clash Verge was updated to " + to),
                L.T("正在自动运行普通验收（不断网，通常不到 1 分钟），检查断网保护和防泄漏设置是否仍然有效。",
                    "Running the quiet acceptance tests now (no outage, usually under a minute) to check that protection and the leak settings still hold."),
                ToolTipIcon.Info, OpenAcceptance);
        }

        // ------------------------------------------------------------ 订阅更新

        DateTime _subsCheck = DateTime.MinValue;
        bool _subsChecking;

        /// <summary>
        /// Once a day per subscription the jumps came from: downloaded through the proxy and compared with
        /// the profile, nothing written. When a jump changed there (or is gone) a balloon says so, and a
        /// click opens 管理节点, which makes the changes (pending) for 保存并生效. While protected, and
        /// also while only the overseas exit is down: a jump whose password the provider changed is
        /// exactly what takes it down, and what the subscription would tell.
        /// The download goes through the TUN and the profile's rules like any other request: most
        /// subscription hosts match the overseas rules (jump and residential), so with the exit down it
        /// gets through only when the host is reached another way (a domestic or DIRECT rule, or a
        /// jump that still works when the residential is what failed). A rule that sends the
        /// subscription hosts through the jump group alone would need a profile change in 管理节点
        /// (saved by the user); that is not done here.
        /// </summary>
        void CheckSubscriptions()
        {
            if ((DateTime.Now - _subsCheck).TotalMinutes < 10) return;
            _subsCheck = DateTime.Now;
            if (_subsChecking || !SubscriptionSync.CheckOn || (DateTime.Now - _started).TotalMinutes < 5) return;
            if ((_verdict.State != Overall.Protected && _verdict.State != Overall.OverseasDown) || CoreHost.Current.IsClient) return;
            List<SubscriptionEntry> due = SubscriptionSync.Read().Where(s => s.Nodes.Count > 0 && Due(s.Checked)).ToList();
            if (due.Count == 0) return;
            _subsChecking = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int changed = 0;
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                try
                {
                    string err;
                    string path = ProfileEditor.CurrentProfilePath(out err);
                    ProfileEditor ed = path == null ? null : ProfileEditor.Load(path);
                    if (ed == null || ed.Problem != null || !ed.Chain) return;
                    foreach (SubscriptionEntry s in due)
                    {
                        try
                        {
                            int unknown;
                            List<JumpNode> nodes = Subscription.Parse(Subscription.Fetch(s.Url), out unknown);
                            if (nodes.Count == 0) continue; // an empty answer says nothing; tried again tomorrow
                            SyncResult r = SubscriptionSync.Sync(ed, s, nodes);
                            changed += r.Updated + r.Removed;
                            s.Checked = stamp;
                        }
                        catch (Exception e) { App.Log("subscription check " + s.Host + ": " + e.Message); }
                    }
                    // only the times: the jump lists change in 管理节点, when the user saves
                    List<SubscriptionEntry> all = SubscriptionSync.Read();
                    foreach (SubscriptionEntry s in due.Where(d => d.Checked == stamp))
                    {
                        SubscriptionEntry had = all.FirstOrDefault(a => a.Url == s.Url);
                        if (had != null) had.Checked = stamp;
                    }
                    SubscriptionSync.Write(all);
                    App.Log("subscription check: " + due.Count + " checked, " + changed + " jump changes");
                }
                catch (Exception e) { App.Log("subscription check: " + e.Message); }
                finally
                {
                    _subsChecking = false;
                    if (changed > 0)
                    {
                        int c = changed;
                        Post(() => Balloon(15000, L.T("订阅中的跳板有更新", "Jumps changed in your subscription"),
                            L.T(c + " 个跳板的设置已变化或已被删除。点击打开「管理节点」查看，确认后点击「保存并生效」。",
                                c + (c == 1 ? " jump was" : " jumps were") + " changed or removed. Click to open Nodes, look it over and click Save and apply."),
                            ToolTipIcon.Info, ShowNodes));
                    }
                }
            });
        }

        static bool Due(string checkedAt)
        {
            DateTime t;
            return !DateTime.TryParseExact(checkedAt ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ||
                   (DateTime.Now - t).TotalHours >= SubscriptionSync.CheckHours;
        }

        public bool SubscriptionCheckOn { get { return SubscriptionSync.CheckOn; } }

        public void ToggleSubscriptionCheck()
        {
            try { SubscriptionSync.SetCheckOn(!SubscriptionSync.CheckOn); }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        // ------------------------------------------------------------ 每周自动验收

        static string WeeklyOffPath { get { return Path.Combine(Paths.DataDir, "weekly-acceptance.off"); } }
        public const int WeeklyDays = 7;
        DateTime _weeklyCheck = DateTime.MinValue;

        public bool WeeklyAcceptanceOn { get { return !File.Exists(WeeklyOffPath); } }

        public void ToggleWeeklyAcceptance()
        {
            try
            {
                if (WeeklyAcceptanceOn) File.WriteAllText(WeeklyOffPath, "");
                else File.Delete(WeeklyOffPath);
            }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        /// <summary>
        /// The quiet tests, once the last run of them (by hand, after 开启保护, after a Clash Verge update
        /// or by this) is 7 days old: only while protected with Claude going through (test 4 opens
        /// claude.ai), not in the first 10 minutes after start, and never beside another run.
        /// A balloon only when something failed.
        /// </summary>
        void CheckWeekly()
        {
            if ((DateTime.Now - _weeklyCheck).TotalMinutes < 10) return;
            _weeklyCheck = DateTime.Now;
            if (!WeeklyAcceptanceOn || _quiet != null || Paths.ScriptsDir == null || (DateTime.Now - _started).TotalMinutes < 10) return;
            if (_verdict.State != Overall.Protected || _verdict.IsGated) return;
            if (_runner != null && !_runner.IsDisposed && _runner.Busy) return;
            LastRun last = LastRun.Read();
            if (last != null && (DateTime.Now - last.Time).TotalDays < WeeklyDays) return;
            try
            {
                _quiet = QuietRun.Start(ScriptAction.Acceptance(), r => { _quiet = null; OnWeeklyAcceptance(r); });
                App.Log("weekly acceptance: started (last run " + (last == null ? "never" : last.Time.ToString("yyyy-MM-dd HH:mm")) + ")");
            }
            catch (Exception e) { App.Log("weekly acceptance: " + e.Message); }
        }

        void OnWeeklyAcceptance(QuietRun r)
        {
            int fail = r.Tests.Count(t => t.State == "FAIL");
            if (r.Tests.Count == 0)
                Balloon(10000, L.T("每周自动验收未完成", "The weekly acceptance did not finish"),
                    L.T("点击打开「验收」页查看日志，或手动运行普通验收。", "Click to open the Acceptance page and see the log, or run the quiet tests yourself."),
                    ToolTipIcon.Warning, OpenAcceptance);
            else if (fail > 0)
            {
                TestResult first = r.Tests.First(t => t.State == "FAIL");
                Balloon(15000, L.T("每周自动验收：" + fail + " 项未通过", "Weekly acceptance: " + fail + " test" + (fail == 1 ? "" : "s") + " failed"),
                    RunnerForm.TestLabel(first.Number) + ". " + RunnerForm.TestName(first.Number) + "\n" + L.T("点击查看详情。", "Click for details."),
                    ToolTipIcon.Warning, OpenAcceptance);
            }
            RefreshNow();
        }

        void OnVergeAcceptance(string version, QuietRun r)
        {
            int pass = r.Tests.Count(t => t.State == "PASS"), fail = r.Tests.Count(t => t.State == "FAIL");
            if (r.Tests.Count == 0)
                Balloon(10000, L.T("Clash Verge 更新后的自动验收未完成", "The acceptance run after the Clash Verge update did not finish"),
                    L.T("点击打开「验收」页查看日志，或手动运行普通验收。", "Click to open the Acceptance page and see the log, or run the quiet tests yourself."),
                    ToolTipIcon.Warning, OpenAcceptance);
            else if (fail == 0)
                Balloon(8000, L.T("Clash Verge " + version + "：普通验收全部通过", "Clash Verge " + version + ": all quiet tests passed"),
                    L.T("更新后断网保护和防泄漏设置均正常（通过 " + pass + " 项）。", "Protection and the leak settings work after the update (" + pass + " passed)."),
                    ToolTipIcon.Info, OpenAcceptance);
            else
            {
                TestResult first = r.Tests.First(t => t.State == "FAIL");
                Balloon(15000, L.T("Clash Verge 更新后，普通验收有 " + fail + " 项未通过", "After the Clash Verge update, " + fail + " quiet test" + (fail == 1 ? "" : "s") + " failed"),
                    RunnerForm.TestLabel(first.Number) + ". " + RunnerForm.TestName(first.Number) + "\n" +
                    L.T("点击查看详情。更新可能关闭了虚拟网卡或服务模式，请在 Clash Verge 中检查。", "Click for details. The update may have turned off TUN or service mode: check them in Clash Verge."),
                    ToolTipIcon.Warning, OpenAcceptance);
            }
            RefreshNow();
        }

        void OpenAcceptance()
        {
            ShowStatus();
            _form.OpenAcceptancePage();
        }

        /// <summary>Starts ExitLock again (after 设置 → 语言): a new process waits for this one to exit.</summary>
        public void Restart()
        {
            if (_runner != null && !_runner.IsDisposed && _runner.Busy)
            {
                Dialog.Show(L.T("仍有脚本正在运行，请等待其结束后再重新启动。", "A script is still running. Restart once it has finished."), "ExitLock");
                return;
            }
            try
            {
                using (System.Diagnostics.Process me = System.Diagnostics.Process.GetCurrentProcess())
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, "--relaunch " + me.Id) { UseShellExecute = false });
            }
            catch (Exception e)
            {
                App.Log("restart: " + e.Message);
                Dialog.Show(L.T("无法重新启动：", "Could not restart: ") + e.Message, "ExitLock");
                return;
            }
            ExitThread();
        }

        static string DirectMissingNotifiedPath { get { return Path.Combine(Paths.DataDir, "direct-missing-notified.txt"); } }
        static string FolderNotifiedPath { get { return Path.Combine(Paths.DataDir, "folder-acl-notified.txt"); } }

        /// <summary>
        /// Things to fix that do not change the state, one balloon each: a direct program whose
        /// file is gone (again after it came back), and other accounts able to change the program
        /// folder (once per folder). Not while protection is off or broken: that has its own.
        /// </summary>
        void NotifyOnce()
        {
            LocalState l = _local;
            if (l == null || _runner != null || _verdict.State != Overall.Protected) return;
            try
            {
                List<string> missing = l.MissingDirectApps;
                var told = new List<string>(File.Exists(DirectMissingNotifiedPath) ? File.ReadAllLines(DirectMissingNotifiedPath, Encoding.UTF8) : new string[0]);
                List<string> fresh = missing.Where(p => !told.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
                // Forget the ones that are back, so they are mentioned again if they go missing again.
                List<string> keep = told.Where(p => missing.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
                if (fresh.Count > 0 || keep.Count != told.Count)
                    File.WriteAllLines(DirectMissingNotifiedPath, keep.Concat(fresh), new UTF8Encoding(false));
                if (fresh.Count > 0)
                {
                    App.Log("direct apps missing: " + string.Join(", ", fresh));
                    Balloon(10000, L.T("直连程序文件不存在", "A direct program is missing"), Probe.MissingDirectText(fresh), ToolTipIcon.Warning);
                    return;
                }

                FolderAcl.Result f = l.Folder;
                if (f == null || f.Writers.Count == 0) return;
                string key = f.Dir + "|" + string.Join(",", f.Writers);
                if (File.Exists(FolderNotifiedPath) && File.ReadAllText(FolderNotifiedPath, Encoding.UTF8).Trim() == key) return;
                File.WriteAllText(FolderNotifiedPath, key, new UTF8Encoding(false));
                App.Log("program folder writable by others: " + key);
                Balloon(10000, L.T("程序文件夹的权限需要收紧", "The program folder's permissions need tightening"), Probe.FolderText(f), ToolTipIcon.Warning);
            }
            catch (Exception e) { App.Log("notify once: " + e.Message); }
        }

        void Render()
        {
            _form.Render(_local, _exits, _verdict, _exitBusy == 1, Restricted, _exitNotice);
        }

        /// <summary>A balloon when the state changes; true when one was shown.</summary>
        bool Notify()
        {
            Overall s = _verdict.State;
            if (s == Overall.Checking || _notified == s) return false;
            Overall? prev = _notified;
            _notified = s;
            if (_runner != null) return false; // the runner window already tells the story
            switch (s)
            {
                case Overall.Leak:
                case Overall.Abnormal:
                    Balloon(10000, _verdict.Headline, FirstLine(_verdict.Advice), ToolTipIcon.Error);
                    return true;
                case Overall.TunDown:
                case Overall.OverseasDown:
                case Overall.AllDown:
                case Overall.Off:
                    if (!prev.HasValue) return false;
                    Balloon(8000, _verdict.Headline, FirstLine(_verdict.Advice), ToolTipIcon.Warning);
                    return true;
                case Overall.Protected:
                    if (!prev.HasValue || prev.Value == Overall.Checking || prev.Value == Overall.NotDeployed) return false;
                    Balloon(5000, L.T("已恢复：保护中", "Back to normal: protected"), _verdict.Advice, ToolTipIcon.Info);
                    return true;
            }
            return false;
        }

        static string FirstLine(string s)
        {
            int i = s.IndexOf('\n');
            return i < 0 ? s : s.Substring(0, i);
        }

        // ------------------------------------------------------------ styling

        static void StyleFor(Verdict v, out Color color, out Glyph glyph)
        {
            switch (v.Severity)
            {
                case Severity.Good: color = Icons.Green; glyph = Glyph.Check; break;
                case Severity.Info: color = Icons.Green; glyph = Glyph.Bang; break;
                case Severity.Warn: color = Icons.Amber; glyph = v.State == Overall.Off ? Glyph.Dash : Glyph.Bang; break;
                case Severity.Bad: color = Icons.Red; glyph = Glyph.Bang; break;
                default: color = Icons.Gray; glyph = Glyph.Dash; break;
            }
        }

        public static Icon IconFor(Verdict v, int size)
        {
            Color c; Glyph g;
            StyleFor(v, out c, out g);
            return Icons.Get(c, g, size);
        }

        public static Bitmap BitmapFor(Verdict v, int size)
        {
            Color c; Glyph g;
            StyleFor(v, out c, out g);
            return Icons.Draw(c, g, size);
        }

        public static Color ColorFor(Verdict v)
        {
            Color c; Glyph g;
            StyleFor(v, out c, out g);
            return c == Icons.Gray ? Theme.Text : c;
        }

        // ------------------------------------------------------------ actions

        static ToolStripMenuItem Item(string text, char glyph, Action click)
        {
            var mi = new ToolStripMenuItem(text);
            if (glyph != '\0') mi.Image = Theme.GlyphBitmap(glyph, Theme.Muted, Ui.Px(16));
            if (click != null) mi.Click += (s, e) => click();
            return mi;
        }

        void UpdateMenu()
        {
            LocalState l = _local;
            bool deployed = l != null && l.Deployed;
            bool on = l != null && l.ProtectionOn;
            _miHeadline.Text = _verdict.Headline;
            Image old = _miHeadline.Image;
            _miHeadline.Image = BitmapFor(_verdict, Ui.Px(16));
            if (old != null) old.Dispose();
            bool paused = deployed && l.Paused;
            // One item: off while protected, resume while paused, on otherwise (on a fresh machine it opens the wizard).
            _miToggle.Text = on ? L.T("关闭断网保护（临时）…", "Turn protection off (for now)…") : paused ? L.T("立即恢复断网保护", "Resume protection now") : deployed ? L.T("开启断网保护", "Turn protection on") : L.T("开始部署…", "Start setup…");
            _miToggle.Enabled = on ? deployed : Paths.ScriptsDir != null;
            _miPause.Visible = on && !l.VergeQuit;
            _miPause.Enabled = Paths.ScriptsDir != null;
            _miRestore.Enabled = RestoreAvailable;
            _miAcceptance.Enabled = Paths.ScriptsDir != null;
            CoreHost host = CoreHost.Current;
            _miOpenClient.Visible = !host.IsBuiltin; // the built-in core has no window
            _miOpenClient.Text = L.T("打开 ", "Open ") + host.Name;
            bool auto = false;
            try { auto = Shell.AutostartEnabled; } catch { }
            _miAutostart.Checked = auto;
            _miIpAlert.Checked = IpAlertEnabled;
            _miUpdate.Visible = _update != null;
            if (_update != null) _miUpdate.Text = L.T("更新到 ", "Update to ") + _update.Tag + "…";
        }

        public void RunAcceptance(IWin32Window owner)
        {
            RunAction(ScriptAction.Acceptance(), owner);
        }

        /// <summary>破坏性验收 (the scripts' 9-11; briefly offline), after a confirmation.</summary>
        public void RunDisruptive(IWin32Window owner)
        {
            if (!CoreHost.Current.IsVerge)
            {
                Dialog.Show(owner, L.T("破坏性验收目前仅适用于 Clash Verge。", "The disruptive acceptance works with Clash Verge only for now."), "ExitLock");
                return;
            }
            DialogResult r = Dialog.Show(owner,
                L.T("破坏性验收将依次模拟三种故障，检查程序是否会绕过代理、使用真实 IP 联网：\n\n", "The disruptive acceptance causes three faults one after another and checks that no program goes around the proxy with the real IP:\n\n") +
                L.T("• 1：将出口临时切换到不可用的节点（只用住宅时临时屏蔽住宅），结束后切换回原节点。\n", "• 1: switches the exit to a dead node for a while (with residential only, blocks the residential for a while), then switches back.\n") +
                L.T("• 2：停止 Clash Verge 服务，结束后重新启动。\n", "• 2: stops the Clash Verge service, then starts it again.\n") +
                L.T("• 3：退出 Clash Verge 界面，结束后重新打开。\n\n", "• 3: closes the Clash Verge window, then opens it again.\n\n") +
                L.T("约需 2-5 分钟，期间短暂断网，每项结束后自动恢复。需要管理员确认（UAC），开始后无法中途停止。", "It takes about 2-5 minutes. The network drops for short spells and comes back after each step. It needs administrator approval (UAC) and cannot be stopped once started."),
                L.T("ExitLock · 运行破坏性验收？", "ExitLock · Run the disruptive acceptance?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                L.T("开始验收", "Start"), L.T("暂不运行", "Not now"));
            if (r == DialogResult.Yes) RunAction(ScriptAction.Disruptive(), owner);
        }

        /// <summary>
        /// Saves the programs set to go direct and puts the filters in place with them
        /// (scripts\direct_apps.ps1, elevated). The list goes through a file the script reads.
        /// </summary>
        public void SetDirectApps(IWin32Window owner, List<string> list)
        {
            string file = Path.Combine(Paths.DataDir, "direct-apps-request.txt");
            try { File.WriteAllLines(file, list, new UTF8Encoding(false)); }
            catch (Exception e)
            {
                Dialog.Show(owner, L.T("无法保存程序列表：", "Could not save the program list: ") + e.Message, "ExitLock");
                return;
            }
            RunAction(ScriptAction.DirectApps(file), owner);
        }

        public void ShowStatus()
        {
            if (_form == null || _form.IsDisposed)
            {
                _form = new StatusForm(this);
            }
            Render();
            if (!_form.Visible) _form.ShowRestored();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }

        public LocalState Local { get { return _local; } }

        public bool RestoreAvailable { get { return _local != null && _local.RestoreAvailable; } }

        public void ToggleProtection(IWin32Window owner)
        {
            LocalState l = _local;
            bool on = l != null && l.ProtectionOn;
            if (on) TurnOff(owner);
            else if (l != null && l.Deployed && l.Paused) ResumeProtection(owner);
            else TurnOn(owner);
        }

        /// <summary>
        /// 暂停保护: after a confirmation, removes the filters for <paramref name="minutes"/>; the
        /// SYSTEM watchdog puts them back then, whether or not ExitLock is still running.
        /// </summary>
        public void PauseProtection(IWin32Window owner, int minutes)
        {
            string d = ScriptAction.Duration(minutes), at = DateTime.Now.AddMinutes(minutes).ToString("HH:mm");
            DialogResult r = Dialog.Show(owner,
                L.T("暂停 " + d + "，约 " + at + " 自动恢复：\n\n" +
                    L.T("• 暂停期间，代理一旦断开，所有程序将直接使用真实 IP 联网。\n", "• While paused, every program uses your real IP as soon as the proxy drops.\n") +
                    L.T("• 到时间后由系统的自愈任务恢复保护，即使 ExitLock 已退出或电脑已重启也会恢复。\n", "• When the time is up, the system watchdog task turns protection back on, even if ExitLock was closed or the PC restarted.\n") +
                    L.T("• 如需提前结束，点击「立即恢复」即可。\n\n", "• To end it early, click Resume now.\n\n") +
                    L.T("接下来将弹出管理员确认（UAC）。", "Windows asks for administrator approval (UAC) next."),
                    "Pause for " + d + ", until about " + at + ":\n\n" +
                    "• While paused, every program uses your real IP as soon as the proxy drops.\n" +
                    "• The system watchdog task turns protection back on by then, even if ExitLock has quit or the PC has restarted.\n" +
                    "• To end the pause early, click Resume now.\n\n" +
                    "An administrator prompt (UAC) comes next."),
                L.T("ExitLock · 暂停断网保护？", "ExitLock · Pause protection?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2, L.T("暂停 " + d, "Pause " + d), L.T("取消", "Cancel"));
            if (r == DialogResult.Yes) RunAction(ScriptAction.Pause(minutes), owner);
        }

        /// <summary>立即恢复: ends a pause now.</summary>
        public void ResumeProtection(IWin32Window owner)
        {
            RunAction(ScriptAction.Resume(), owner);
        }

        /// <summary>
        /// 设置 → 退出 Clash Verge 后直接联网 (UAC). The script brings the helper scripts up to date
        /// first, so the watchdog knows the setting; <paramref name="done"/> runs on the UI thread after.
        /// </summary>
        public void SetVergeQuit(IWin32Window owner, bool direct, Action done)
        {
            if (!RunAction(ScriptAction.VergeQuit(direct), owner, code => { if (done != null) Post(done); }) && done != null) done();
        }

        /// <summary>更新自愈任务: this version's helper scripts into the guard dir (UAC), protection stays on.</summary>
        public void UpdateHelpers(IWin32Window owner)
        {
            RunAction(ScriptAction.UpdateHelpers(), owner);
        }

        /// <summary>
        /// Asks before turning protection off: once UAC is accepted the script cannot be
        /// stopped midway (it is rewriting the firewall). "No" is the default button.
        /// </summary>
        public bool ConfirmOff(IWin32Window owner)
        {
            DialogResult r = Dialog.Show(owner,
                L.T("关闭后，代理一旦断开，所有程序将直接使用真实 IP 联网，不再自动断网。\n\n", "Once it is off, every program uses your real IP as soon as the proxy drops, and the network is no longer cut.\n\n") +
                L.T("• 接下来将弹出管理员确认（UAC），选择「是」后立即执行，中途无法停止。\n", "• Windows asks for administrator approval (UAC) next; after Yes it runs at once and cannot be stopped.\n") +
                L.T("• 如为误操作，可在执行页面点击「重新开启保护」，约 30 秒即可恢复。\n\n", "• If this is a mistake, the run page has Turn protection back on, which takes about 30 seconds.\n\n") +
                (CoreHost.Current.IsBuiltin ? L.T("如仅为无法上网，请先等待约 1 分钟，自愈任务会自动重新启动内置内核。", "If you only cannot get online, wait about a minute first: the watchdog starts the built-in core again.")
                                            : CoreHost.For(L.T("如仅为无法上网，请先打开 Clash Verge 并等待约 1 分钟。", "If you only cannot get online, open Clash Verge first and wait about a minute."))),
                L.T("ExitLock · 确定要关闭断网保护吗？", "ExitLock · Turn protection off?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                L.T("关闭保护", "Turn off"), L.T("暂不关闭", "Keep it on"));
            return r == DialogResult.Yes;
        }

        public void TurnOff(IWin32Window owner)
        {
            if (ConfirmOff(owner)) RunAction(ScriptAction.Off(), owner);
        }

        /// <summary>Re-enable an existing deploy, or start the wizard on a fresh machine.</summary>
        void TurnOn(IWin32Window owner)
        {
            LocalState l = _local;
            if (Legacy.Installed) { OfferTakeover(owner); return; }
            if (l == null || !l.Deployed) { ShowWizard(); return; }
            // Clash Verge quit: its TUN (and maybe its service) is gone, which deploy.ps1 needs; opened
            // here as the user, deploy.ps1 waits for them.
            if (CoreHost.Current.IsVerge && !CoreCheck.Running("clash-verge"))
            {
                string exe = Paths.FindClashVergeExe();
                if (exe != null) { App.Log("on: Clash Verge not running, opening it"); Shell.Open(exe); }
            }
            // Quick: the filters go in (about 10 s), and the acceptance follows in the background.
            RunAction(ScriptAction.On("auto", true), owner, code => { if (code == 0) AcceptAfterOn(); });
        }

        /// <summary>
        /// The old version (ClashGuard) is installed: deploy.ps1 takes it over first
        /// (scripts\migrate_legacy.ps1: tasks, folders and core under the new names, the filters kept
        /// in place), then turns protection on as 开启保护 does. Nodes and settings stay.
        /// </summary>
        void OfferTakeover(IWin32Window owner)
        {
            ShowStatus();
            DialogResult r = Dialog.Show(owner ?? _form,
                L.T("这台电脑上装的是改名前的旧版本（ClashGuard）。ExitLock 将直接接管它：旧的计划任务和文件夹换成新名字，节点、直连程序、设置和历史记录都会保留，无需重新部署。\n\n将弹出管理员确认，约需半分钟。期间断网保护的过滤规则一直有效，可能短暂断网，但不会经真实 IP 联网。",
                    "This PC has the old version installed, from before the rename (ClashGuard). ExitLock takes it over as it is: the old scheduled tasks and folders get the new names, and the nodes, direct programs, settings and history stay. Nothing needs setting up again.\n\nWindows asks for administrator approval; it takes about half a minute. The protection filters stay on throughout: the network may drop for a moment, but nothing goes out with the real IP."),
                L.T("ExitLock · 接管旧版安装？", "ExitLock · Take over the old install?"), MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1,
                L.T("接管", "Take over"), L.T("稍后", "Later"));
            if (r != DialogResult.Yes) { App.Log("takeover: later"); return; }
            // The old install guarded Clash Verge when it named no other core (its core-host.txt).
            if (!File.Exists(Path.Combine(Legacy.GuardDir, "core-host.txt")) && !CoreCheck.Running("clash-verge"))
            {
                string exe = Paths.FindClashVergeExe();
                if (exe != null) { App.Log("takeover: Clash Verge not running, opening it"); Shell.Open(exe); }
            }
            RunAction(ScriptAction.On("auto", true), owner ?? _form, code => { if (code == 0) { Shell.RepairShortcuts(); AcceptAfterOn(); } });
        }

        /// <summary>After a quick 开启保护: the acceptance runs quietly, and a balloon says how it went.</summary>
        void AcceptAfterOn()
        {
            if (_quiet != null || Paths.ScriptsDir == null) return;
            try
            {
                _quiet = QuietRun.Start(ScriptAction.Acceptance(), r => { _quiet = null; OnAcceptanceAfterOn(r); });
                App.Log("acceptance after on: started in the background");
            }
            catch (Exception e) { App.Log("acceptance after on: " + e.Message); }
        }

        void OnAcceptanceAfterOn(QuietRun r)
        {
            int pass = r.Tests.Count(t => t.State == "PASS"), fail = r.Tests.Count(t => t.State == "FAIL");
            App.Log("acceptance after on: exit " + r.ExitCode + ", " + pass + " passed, " + fail + " failed");
            if (r.Tests.Count == 0)
                Balloon(10000, L.T("开启保护后的普通验收未完成", "The acceptance after turning protection on did not finish"),
                    L.T("断网保护本身已开启。点击打开「验收」页查看日志，或手动运行普通验收。", "Protection itself is on. Click to open the Acceptance page and see the log, or run the quiet tests yourself."),
                    ToolTipIcon.Warning, OpenAcceptance);
            else if (fail == 0)
                Balloon(6000, L.T("断网保护已开启，普通验收全部通过", "Protection is on, and all quiet tests passed"),
                    L.T("通过 " + pass + " 项。", pass + " passed."), ToolTipIcon.Info, OpenAcceptance);
            else
            {
                TestResult first = r.Tests.First(t => t.State == "FAIL");
                Balloon(15000, L.T("开启保护后，普通验收有 " + fail + " 项未通过", "After turning protection on, " + fail + " quiet test" + (fail == 1 ? "" : "s") + " failed"),
                    RunnerForm.TestLabel(first.Number) + ". " + RunnerForm.TestName(first.Number) + "\n" +
                    L.T("断网保护本身已开启。点击查看详情。", "Protection itself is on. Click for details."),
                    ToolTipIcon.Warning, OpenAcceptance);
            }
            RefreshNow();
        }

        // The tools open as pages of the main window (no windows of their own).

        public void ShowWizard()
        {
            ShowStatus();
            _form.OpenWizard();
        }

        public void ShowNodes()
        {
            ShowStatus();
            _form.OpenNodes();
        }

        public void ConfirmRestore(IWin32Window owner)
        {
            DialogResult r = Dialog.Show(owner,
                L.T("恢复到部署 ExitLock 之前的状态：\n\n", "Restores the state from before ExitLock was installed:\n\n") +
                L.T("• 删除 ExitLock 的过滤规则、自愈任务和直连程序列表（旧版修改过的防火墙设置也一并还原）\n", "• Removes ExitLock's filters, watchdog tasks and direct program list (and undoes firewall settings changed by old versions)\n") +
                (CoreHost.Current.IsBuiltin
                    ? L.T("• 停止并移除内置内核（节点配置保留在 C:\\ProgramData\\ExitLock\\core）\n\n", "• Stops and removes the built-in core (the node profile stays in C:\\ProgramData\\ExitLock\\core)\n\n")
                    : CoreHost.Current.IsClient
                    ? CoreHost.Current.Name + L.T(" 及其设置保持不变\n\n", " and its settings stay as they are\n\n")
                    : L.T("• Clash Verge 配置恢复为部署前的备份\n", "• Puts back the Clash Verge profile from the backup made before the install\n") +
                      L.T("• 部署前使用 v2rayN 的，将切换回 v2rayN\n\n", "• Switches back to v2rayN if it was in use before the install\n\n")) +
                L.T("如只需临时关闭保护，请使用「关闭断网保护」。", "To turn protection off for a while, use Turn protection off instead."),
                L.T("ExitLock · 恢复到部署前？", "ExitLock · Restore the pre-install state?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                L.T("恢复到部署前", "Restore"), L.T("取消", "Cancel"));
            if (r == DialogResult.Yes) RunAction(ScriptAction.Restore(), owner);
        }

        /// <summary>
        /// Opens the runner window for <paramref name="a"/>. Returns false when nothing was
        /// started (another run is open, or the user declined). <paramref name="done"/> gets
        /// the exit code, or null when UAC was declined / the script never started.
        /// </summary>
        public bool RunAction(ScriptAction a, IWin32Window owner, Action<int?> done = null)
        {
            if (_runner != null && !_runner.IsDisposed)
            {
                if (_runner.Busy)
                {
                    ShowStatus();
                    _form.OpenRunner(_runner);
                    Dialog.Show(_form, L.T("上一个操作（", "The previous task (") + _runner.Action.Title + L.T("）尚未结束，请等待完成后重试。", ") has not finished yet. Wait for it, then try again."), "ExitLock");
                    return false;
                }
                _runner.Close(); // finished: its page makes way for the new run
            }
            if (Restricted)
            {
                string extra = a.Key == "off"
                    ? L.T("\n\n如需尽快恢复网络，请双击桌面上的「ExitLock 恢复网络」，该快捷方式不受此限制。", "\n\nTo get the network back quickly, double-click \"ExitLock 恢复网络\" on the Desktop; it is not restricted.")
                    : "";
                DialogResult r = Dialog.Show(owner,
                    RestrictedText + L.T("\n\n此时执行「", "\n\nRunning \"") + a.Title + L.T("」很可能被拦截或仅部分完成。", "\" now will likely be blocked, or only partly done.") + extra + L.T("\n\n仍要继续吗？", "\n\nGo on anyway?"),
                    "ExitLock", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, L.T("仍要继续", "Go on"), L.T("取消", "Cancel"));
                if (r != DialogResult.Yes) return false;
            }
            _runner = new RunnerForm(a);
            _runner.ExportDiagnostics = () => ExportDiagnostics(_form);
            if (a.Key == "off")
            {
                // Undo for a misclick: offered once protection is off.
                _runner.FollowUpText = L.T("重新开启保护", "Turn protection back on");
                _runner.FollowUp = () => TurnOn(null);
            }
            else if (a.Key == "pause")
            {
                _runner.FollowUpText = L.T("立即恢复", "Resume now");
                _runner.FollowUp = () => ResumeProtection(null);
            }
            _runner.Finished += r =>
            {
                if (a.Key == "harden" || a.Key == "on") FolderAcl.Forget(); // deploy.ps1 tightens the folder too
                RefreshNow();
                if (done != null)
                {
                    try { done(r.ExitCode); } catch (Exception e) { App.Log("run callback: " + e); }
                }
            };
            _runner.FormClosed += (s, e) => { if (s == _runner) _runner = null; RefreshNow(); };
            ShowStatus();
            _form.OpenRunner(_runner);
            return true;
        }

        /// <summary>
        /// 设置 → 收紧权限: only administrators, SYSTEM and this user may change the program folder
        /// (scripts\harden_appdir.ps1, elevated).
        /// </summary>
        public void HardenFolder(IWin32Window owner)
        {
            string dir = FolderAcl.ReleaseDir;
            if (dir == null) return;
            DialogResult r = Dialog.Show(owner,
                L.T("将把程序文件夹的权限改为：\n\n", "The program folder's permissions become:\n\n") +
                L.T("• 管理员和系统：完全控制\n", "• Administrators and SYSTEM: full control\n") +
                L.T("• 当前账户（", "• Your account (") + Environment.UserName + L.T("）：可以修改\n", "): change\n") +
                L.T("• 其他账户：只能读取和运行\n\n", "• Other accounts: read and run only\n\n") +
                dir + "\n\n" +
                L.T("日常使用和自动更新不受影响。接下来将弹出管理员确认（UAC）。", "Everyday use and automatic updates are not affected. Windows asks for administrator approval (UAC) next."),
                L.T("ExitLock · 收紧程序文件夹权限？", "ExitLock · Tighten the program folder's permissions?"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1,
                L.T("收紧权限", "Tighten"), L.T("取消", "Cancel"));
            if (r == DialogResult.Yes) RunAction(ScriptAction.HardenFolder(dir), owner);
        }

        /// <summary>The 导出诊断包 page, exporting right away.</summary>
        public void ExportDiagnostics(IWin32Window owner)
        {
            ShowStatus();
            _form.OpenDiagnostics(true);
        }

        /// <summary>Writes the diagnostics zip to the desktop and returns its path (throws on failure).</summary>
        public string ExportDiagnosticsZip()
        {
            string zip = Diagnostics.Export(_local, _exits, _verdict);
            App.Log("diagnostics " + zip);
            return zip;
        }

        public void ShowOfflineHelp(IWin32Window owner)
        {
            ShowStatus();
            _form.OpenHelp();
        }

        public void OpenClashVerge()
        {
            CoreHost h = CoreHost.Current;
            if (h.IsClient)
            {
                // the other client's window
                if (h.Gui.Length > 0 && File.Exists(h.Gui)) Shell.Open(h.Gui);
                else Dialog.Show(L.T("未找到 ", "") + h.Name + L.T(" 的程序。", " was not found."), "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string exe = Paths.FindClashVergeExe();
            if (exe == null)
            {
                Dialog.Show(L.T("未找到 Clash Verge。", "Clash Verge was not found."), "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Shell.Open(exe);
        }

        public bool AutostartOn
        {
            get
            {
                try { return Shell.AutostartEnabled; }
                catch { return false; }
            }
        }

        public void ToggleAutostart()
        {
            try { Shell.SetAutostart(!Shell.AutostartEnabled); }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        public void CreateShortcut(bool interactive)
        {
            if (!File.Exists(Paths.OffScript))
            {
                if (interactive)
                    Dialog.Show(L.T("尚未部署 ExitLock（未找到 ", "ExitLock is not installed yet (") + Paths.OffScript + L.T("），请在部署后再创建。", " not found). Create it after the install."), "ExitLock",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                Shell.CreateEmergencyShortcut();
                App.Log("emergency shortcut " + Shell.EmergencyShortcutPath);
                if (interactive)
                    Dialog.Show(L.T("已在桌面创建「ExitLock 恢复网络」。\n无法上网且托盘程序无法打开时，双击该快捷方式并在管理员确认中选择「是」。", "\"ExitLock 恢复网络\" is on the Desktop.\nIf you cannot get online and the tray program will not open, double-click it and choose Yes when Windows asks for approval."),
                        "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e)
            {
                App.Log("shortcut: " + e);
                if (interactive) Dialog.Show(L.T("创建失败：", "Could not create it: ") + e.Message, "ExitLock");
            }
        }

        bool _coreChecking;

        /// <summary>设置 → 代理内核 → 检查更新: the latest mihomo on GitHub, downloaded and swapped in after a confirmation.</summary>
        public void CheckCoreUpdate(IWin32Window owner)
        {
            if (_coreChecking) return;
            _coreChecking = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string now = CoreHost.CoreVersion(CoreHost.InstalledCore());
                CoreUpdate.Build b = null;
                string err = null;
                try { b = CoreUpdate.Latest(); }
                catch (Exception e) { err = Updater.Explain(e); App.Log("core update check: " + e.Message); }
                Post(() =>
                {
                    if (err != null)
                    {
                        _coreChecking = false;
                        Dialog.Show(owner, L.T("检查内核更新失败：", "Checking for a core update failed: ") + err, "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (!CoreUpdate.IsNewer(b, now))
                    {
                        _coreChecking = false;
                        Dialog.Show(owner, L.T("内置内核已是最新版本（", "The built-in core is up to date (") + now + L.T("）。", ")."), "ExitLock");
                        return;
                    }
                    DialogResult r = Dialog.Show(owner,
                        L.T("内核有新版本 ", "A new core version is out: ") + b.Tag + L.T("（当前 ", " (now ") + (now.Length > 0 ? now : "?") + L.T("）。\n\n", ").\n\n") +
                        L.T("下载后先使用当前配置测试，通过后替换并重启内核，网络会中断数秒；新版本无法启动时自动恢复原版本。将弹出管理员确认（UAC）。",
                            "After the download it is tested with the current config first; then it replaces the core, which restarts (the network drops for a few seconds). If the new version does not start, the old one comes back. Windows asks for administrator approval (UAC)."),
                        L.T("ExitLock · 更新内置内核？", "ExitLock · Update the built-in core?"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1,
                        L.T("下载并更新", "Download and update"), L.T("暂不更新", "Not now"));
                    if (r != DialogResult.Yes) { _coreChecking = false; return; }
                    ThreadPool.QueueUserWorkItem(__ =>
                    {
                        string exe = null, derr = null;
                        try { exe = CoreUpdate.Download(b, null); }
                        catch (Exception e) { derr = Updater.Explain(e); App.Log("core update download: " + e.Message); }
                        Post(() =>
                        {
                            _coreChecking = false;
                            if (derr != null) { Dialog.Show(owner, L.T("下载内核失败：", "Downloading the core failed: ") + derr, "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                            RunAction(ScriptAction.CoreUpdate(exe, b.Sha256), owner);
                        });
                    });
                });
            });
        }

        public static string QuitCaption { get { return L.T("ExitLock · 退出 ExitLock？", "ExitLock · Quit ExitLock?"); } }
        public static string QuitOffLabel { get { return L.T("关闭保护并退出", "Turn off and quit"); } }
        public static string QuitKeepLabel { get { return L.T("保持保护并退出", "Keep it on and quit"); } }
        /// <summary>What quitting leaves behind; <paramref name="direct"/>: 退出 Clash Verge 后直接联网 is on (and the watchdog knows it).</summary>
        public static string QuitText(bool direct)
        {
            if (CoreHost.Current.IsBuiltin)
                return L.T("退出后断网保护仍然有效，重启电脑也不会解除。内置内核由系统任务运行，退出 ExitLock 不影响上网。\n\n", "Protection stays on after you quit, even across a restart. The built-in core runs as a system task, so quitting ExitLock does not affect getting online.\n\n") +
                       L.T("选择「关闭保护并退出」：断网保护和内置内核将一并关闭，此后所有程序直接使用真实 IP 上网（将弹出管理员确认）。", "Turn off and quit switches protection off and stops the built-in core too; after that every program goes online directly with your real IP (Windows asks for administrator approval).");
            return CoreHost.For(VergeQuitText(direct));
        }

        static string VergeQuitText(bool direct)
        {
            string head = L.T("退出后断网保护仍然有效，重启电脑也不会解除：\n\n", "Protection stays on after you quit, even across a restart:\n\n") +
                          L.T("• Clash Verge 运行时：正常上网，海外流量经过代理。\n", "• With Clash Verge open: you get online as usual, overseas traffic through the proxy.\n");
            string off = L.T("选择「关闭保护并退出」：断网保护和 Clash Verge（代理）将一并关闭，此后所有程序直接使用真实 IP 上网（将弹出管理员确认）。",
                             "Turn off and quit switches protection off and quits Clash Verge (the proxy) too; after that every program goes online directly with your real IP (Windows asks for administrator approval).");
            if (direct)
                return head +
                       L.T("• Clash Verge 也退出时：1-2 分钟后自动放行，所有程序直接使用真实 IP 联网；重新打开 Clash Verge 后保护自动恢复。\n\n", "• With Clash Verge quit too: after 1-2 minutes traffic goes out directly with your real IP; open Clash Verge again and protection comes back by itself.\n\n") +
                       off;
            return head +
                   L.T("• Clash Verge 也退出时：所有程序均无法联网，真实 IP 不会泄漏。\n\n", "• With Clash Verge closed too: no program can get online, so your real IP cannot leak.\n\n") +
                   off;
        }

        /// <summary>Quitting Clash Verge gives direct access here: the setting is on and the watchdog is this version's.</summary>
        public static bool DirectOnQuit(LocalState l) { return l != null && !l.StrictVerge && !l.HelpersOutdated; }

        /// <summary>
        /// 退出 ExitLock from the menu or 设置. While protection is on it says what quitting leaves
        /// behind (the filters stay; with Clash Verge closed too nothing gets online) and offers to turn
        /// it off first, for going online without the proxy. Updates and signing out quit through
        /// ExitThread and do not ask.
        /// </summary>
        public void Quit(IWin32Window owner)
        {
            LocalState l = _local;
            bool on = l != null && l.ProtectionOn;
            if (!on) { ExitThread(); return; }
            DialogResult r = Dialog.Show(owner, QuitText(DirectOnQuit(l)), QuitCaption, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2, QuitOffLabel, QuitKeepLabel);
            if (r == DialogResult.No) { ExitThread(); return; }
            if (r != DialogResult.Yes) return;
            // Clash Verge goes too (quit_verge.ps1), so the proxy stops with it; a folder without
            // the script turns protection off only, as before.
            string script = Paths.ScriptsDir == null ? null : Path.Combine(Paths.ScriptsDir, "quit_verge.ps1");
            bool withVerge = script != null && File.Exists(script);
            RunAction(withVerge ? ScriptAction.OffAndQuitVerge() : ScriptAction.Off(), owner, code =>
            {
                // 4: protection is off, but Clash Verge's TUN is still up. Anything else that is not 0
                // left protection as it was: the runner page says what went wrong; ExitLock stays.
                bool stillProxied = withVerge && code == 4;
                if (code != 0 && !stillProxied) return;
                App.Log("quit: protection turned off first" + (withVerge ? (stillProxied ? "; Clash Verge's TUN is still up" : "; Clash Verge quit") : ""));
                bool builtin = CoreHost.Current.IsBuiltin;
                string text = builtin && withVerge
                    ? (stillProxied
                        ? L.T("断网保护已关闭，但未能停止内置内核（原因见执行页日志），网络可能仍经过代理。\n\n请重新打开 ExitLock，在「设置」→「代理内核」中查看。", "Protection is off, but the built-in core did not stop (the run log says why), so traffic may still go through the proxy.\n\nOpen ExitLock again and look under Settings → Proxy core.")
                        : L.T("断网保护和内置内核均已关闭，本机现在直接上网（真实 IP）。\n\n需要时请打开 ExitLock 重新开启断网保护，内置内核会一并启动。", "Protection and the built-in core are both off; this PC now goes online directly (your real IP).\n\nWhen you need it, open ExitLock and turn protection back on; the built-in core starts with it."))
                    : !withVerge
                    ? L.T("断网保护已关闭，现在可以退出 Clash Verge 直接上网。\n\n需要时请打开 ExitLock 重新开启断网保护。", "Protection is off. You can quit Clash Verge now and go online directly.\n\nWhen you need it again, open ExitLock and turn protection back on.")
                    : stillProxied
                    ? L.T("断网保护已关闭，但未能自动停止 Clash Verge 的代理（原因见执行页日志），网络可能仍经过代理。\n\n请打开 Clash Verge，在其托盘菜单中选择「退出」，之后即可直接上网。", "Protection is off, but Clash Verge's proxy did not stop by itself (the run log says why), so traffic may still go through it.\n\nOpen Clash Verge and choose Quit in its tray menu; after that you go online directly.")
                    : L.T("断网保护和 Clash Verge 均已关闭，本机现在直接上网（真实 IP）。\n\n需要代理时请打开 Clash Verge；需要断网保护时请打开 ExitLock 重新开启。", "Protection and Clash Verge are both off; this PC now goes online directly (your real IP).\n\nTo use the proxy, open Clash Verge; for protection, open ExitLock and turn it back on.");
                if (!builtin) text = CoreHost.For(text);
                Post(() =>
                {
                    Dialog.Show(_form, text, "ExitLock", MessageBoxButtons.OK, stillProxied ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                    ExitThread();
                });
            });
        }

        // ------------------------------------------------------------ updates

        Release _update;     // a release newer than this one, once a check found it
        bool _updateBusy;
        Timer _updateTimer;

        public Release UpdateAvailable { get { return _update; } }

        public bool UpdateCheckOn { get { return Updater.AutoCheck; } }

        public void ToggleUpdateCheck()
        {
            try { Updater.SetAutoCheck(!Updater.AutoCheck); }
            catch (Exception e) { Dialog.Show(L.T("设置失败：", "Could not save the setting: ") + e.Message, "ExitLock"); }
        }

        /// <summary>
        /// The daily check: what the last one found right away, then (90 s after start, once
        /// the network and the TUN are up, and every hour after) a new one if a day has passed.
        /// </summary>
        void StartUpdateChecks()
        {
            DateTime at;
            Release cached = Updater.Cached(out at);
            if (Updater.AutoCheck && Updater.IsNewer(cached)) _update = cached;
            // what the last update did (apply.ps1 wrote it in update.log): said once, in a balloon
            Updater.UpdateResult last = Updater.TakeLastResult();
            if (last != null)
            {
                App.Log("update result: " + last.Line);
                Post(() => Balloon(last.Done ? 8000 : 15000, last.Title, last.Text, last.Done ? ToolTipIcon.Info : ToolTipIcon.Warning,
                    last.Done ? (Action)null : () => Shell.Open(Updater.ReleasesPage)));
            }
            _updateTimer = new Timer { Interval = 90 * 1000 };
            _updateTimer.Tick += (s, e) =>
            {
                _updateTimer.Interval = 60 * 60 * 1000;
                if (Updater.Due) CheckForUpdate(false, null);
            };
            _updateTimer.Start();
        }

        /// <summary>
        /// Asks GitHub for the latest release. <paramref name="asked"/> (检查更新): says what it
        /// found, and offers the update; otherwise a balloon, once per new version.
        /// </summary>
        public void CheckForUpdate(bool asked, IWin32Window owner)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Release r = null;
                Exception err = null;
                try { r = Updater.Latest(); }
                catch (Exception e) { err = e; App.Log("update check: " + e.Message); }
                Post(() => OnUpdateChecked(r, err, asked, owner));
            });
        }

        void OnUpdateChecked(Release r, Exception err, bool asked, IWin32Window owner)
        {
            if (r != null)
            {
                _update = Updater.IsNewer(r) ? r : null;
                if (_update != null) App.Log("update: " + r.Tag + " available");
                if (_form != null && !_form.IsDisposed) _form.UpdateChanged();
            }
            if (!asked)
            {
                if (_update != null && Updater.FirstNotice(_update))
                    Balloon(10000, L.T("ExitLock 有新版本 ", "A new ExitLock is out: ") + _update.Tag,
                        L.T("右键托盘图标选择「更新到 ", "Right-click the tray icon and choose \"Update to ") + _update.Tag + L.T("」，或在主界面左侧栏点击「更新」。", "\", or click Update in the main window's sidebar."), ToolTipIcon.Info);
                return;
            }
            if (err != null)
            {
                if (Dialog.Show(owner, Updater.Explain(err) + L.T("。\n\n也可打开发布页，手动下载新版本并解压覆盖。", ".\n\nYou can also open the release page, download the new version and unpack it over the old one."), L.T("ExitLock · 检查更新失败", "ExitLock · Update check failed"),
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, L.T("打开发布页", "Open release page"), L.T("关闭", "Close")) == DialogResult.Yes)
                    Shell.Open(Updater.ReleasesPage);
                return;
            }
            if (_update == null)
                Dialog.Show(owner, L.T("当前版本 ", "This version, ") + App.Version + L.T(" 已是 GitHub 上的最新版本。", ", is the latest on GitHub."), L.T("ExitLock · 已是最新版本", "ExitLock · Up to date"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            else StartUpdate(owner);
        }

        /// <summary>
        /// 更新到 vX: asks (with what changed), downloads and checks the release, then hands over to
        /// the script that copies it over this folder and starts it, and exits.
        /// </summary>
        public void StartUpdate(IWin32Window owner)
        {
            Release r = _update;
            if (r == null || _updateBusy) return;
            if (!CanUpdateNow(owner)) return;
            string why = Updater.CannotReplace();
            if (why != null)
            {
                if (Dialog.Show(owner, why, L.T("ExitLock · 无法自动更新", "ExitLock · Cannot update automatically"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2, L.T("打开发布页", "Open release page"), L.T("关闭", "Close")) == DialogResult.Yes)
                    Shell.Open(r.Page);
                return;
            }
            string notes = Updater.Summary(r);
            DialogResult go = Dialog.Show(owner,
                L.T("当前版本为 ", "This version is ") + App.Version + L.T("。", ". ") + (notes.Length > 0 ? L.T("本次更新内容：\n", "What is new:\n") + notes : L.T("更新内容见 GitHub 发布页。", "See the GitHub release page for what is new.")) + "\n\n" +
                L.T("将从 GitHub 下载新版本，核对发布者的签名后替换程序文件夹中的文件，并自动重新启动 ExitLock，约需半分钟。期间断网保护持续有效，节点和设置均会保留。", "The new version is downloaded from GitHub, its publisher signature checked, the program folder's files replaced, and ExitLock restarted; about half a minute. Protection stays on throughout, and nodes and settings are kept."),
                L.T("ExitLock · 更新到 ", "ExitLock · Update to ") + r.Tag + L.T("？", "?"), MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1,
                L.T("下载并更新", "Download and update"), L.T("稍后", "Later"));
            if (go != DialogResult.Yes) return;
            _updateBusy = true;
            try
            {
                using (var f = new UpdateForm(r))
                {
                    DialogResult res = f.ShowDialog();
                    if (res == DialogResult.OK && f.Folder != null)
                    {
                        // a run may have started during the download: the exit would be refused then
                        if (!CanUpdateNow(owner)) return;
                        Updater.Apply(f.Folder, r);
                        ExitThread();
                        return;
                    }
                    if (res == DialogResult.Cancel) return;
                    App.Log("update download: " + f.Error);
                    if (Dialog.Show(owner, (f.Error == null ? L.T("未知错误", "Unknown error") : Updater.Explain(f.Error)) + L.T("。\n\n可再次尝试更新，或打开发布页手动下载新版本并解压覆盖。", ".\n\nTry the update again, or open the release page, download the new version and unpack it over the old one."),
                            L.T("ExitLock · 更新失败", "ExitLock · Update failed"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                            L.T("打开发布页", "Open release page"), L.T("关闭", "Close")) == DialogResult.Yes)
                        Shell.Open(r.Page);
                }
            }
            catch (Exception e)
            {
                App.Log("update: " + e);
                Dialog.Show(owner, e.Message, L.T("ExitLock · 更新失败", "ExitLock · Update failed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { _updateBusy = false; }
        }

        /// <summary>
        /// Nothing runs that keeps ExitLock from exiting for the update: a run in its window, or the
        /// acceptance run in the background. Says so when something does.
        /// </summary>
        bool CanUpdateNow(IWin32Window owner)
        {
            if (_runner != null && !_runner.IsDisposed && _runner.Busy)
            {
                Dialog.Show(owner, L.T("上一个操作（", "The previous task (") + _runner.Action.Title + L.T("）尚未结束，请等待完成后再更新。", ") has not finished yet. Wait for it, then update."), "ExitLock");
                return false;
            }
            if (_quiet != null)
            {
                Dialog.Show(owner, L.T("普通验收正在后台运行（通常不到 1 分钟），请等待完成后再更新。", "The acceptance tests are running in the background (usually under a minute). Wait for them, then update."), "ExitLock");
                return false;
            }
            return true;
        }

        protected override void ExitThreadCore()
        {
            if (_runner != null && !_runner.IsDisposed && _runner.Busy)
            {
                Dialog.Show(L.T("仍有脚本正在运行，请等待其结束后再退出。", "A script is still running. Wait for it to finish, then quit."), "ExitLock");
                return;
            }
            History.Mark("stop");
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.TimeChanged -= OnTimeChanged;
            if (_showWait != null) _showWait.Unregister(null);
            _timer.Stop();
            if (_updateTimer != null) _updateTimer.Dispose();
            if (_meter != null) _meter.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            if (_form != null) _form.Dispose();
            _ui.Dispose();
            base.ExitThreadCore();
        }
    }
}
