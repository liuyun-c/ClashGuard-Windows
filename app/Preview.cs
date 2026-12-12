using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ExitLock
{
    /// <summary>
    /// Screenshots of the windows with sample data, for checking the layout:
    /// nothing runs, nothing is written, and the windows open off screen.
    /// </summary>
    static class Previews
    {
        /// <summary>Opens <paramref name="f"/> off screen, renders it to <paramref name="png"/>, closes it.</summary>
        public static int Shot(Form f, string png, Action afterShow = null)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-20000, -20000);
            f.ShowInTaskbar = false;
            f.Show();
            Application.DoEvents();
            if (afterShow != null) afterShow();
            for (int i = 0; i < 3; i++) Application.DoEvents();
            // EXITLOCK_CLIPCHECK=1: also list what sticks out of its parent (the screen cuts it off), next to the picture.
            if (Environment.GetEnvironmentVariable("EXITLOCK_CLIPCHECK") == "1")
            {
                var found = new List<string>();
                Clipped(f, found);
                File.WriteAllLines(png + ".clip.txt", found);
            }
            // The window's content only (the title bar renders in an old style off screen), framed.
            Point origin = f.PointToScreen(Point.Empty);
            var client = new Rectangle(origin.X - f.Left, origin.Y - f.Top, f.ClientSize.Width, f.ClientSize.Height);
            using (var whole = new Bitmap(f.Width, f.Height))
            using (var bmp = new Bitmap(client.Width, client.Height))
            {
                // EXITLOCK_SHOT=print: as the screen shows it. DrawToBitmap does not clip a control to its parent,
                // so something cut off at a card's edge looks whole in the default capture.
                if (Environment.GetEnvironmentVariable("EXITLOCK_SHOT") == "print")
                    using (Graphics g = Graphics.FromImage(whole))
                    {
                        IntPtr hdc = g.GetHdc();
                        PrintWindow(f.Handle, hdc, 2); // PW_RENDERFULLCONTENT
                        g.ReleaseHdc(hdc);
                    }
                else f.DrawToBitmap(whole, new Rectangle(0, 0, f.Width, f.Height));
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.DrawImage(whole, new Rectangle(0, 0, client.Width, client.Height), client, GraphicsUnit.Pixel);
                    using (var pen = new Pen(Theme.BorderStrong)) g.DrawRectangle(pen, 0, 0, client.Width - 1, client.Height - 1);
                }
                bmp.Save(png, ImageFormat.Png);
            }
            f.Dispose();
            return 0;
        }

        /// <summary>Visible controls that reach outside their parent's client area (scrolling panels aside).</summary>
        static void Clipped(Control parent, List<string> found)
        {
            var sp = parent as ScrollableControl;
            bool scrolls = sp != null && sp.AutoScroll;
            foreach (Control c in parent.Controls)
            {
                if (!c.Visible) continue;
                Rectangle b = c.Bounds, room = parent.ClientRectangle;
                if (!scrolls && !(parent is Form) && c.Width > 0 && c.Height > 0 && !room.Contains(b))
                {
                    var over = new List<string>();
                    if (b.Left < 0) over.Add("left " + (-b.Left));
                    if (b.Top < 0) over.Add("top " + (-b.Top));
                    if (b.Right > room.Width) over.Add("right " + (b.Right - room.Width));
                    if (b.Bottom > room.Height) over.Add("bottom " + (b.Bottom - room.Height));
                    found.Add(Name(c) + " in " + Name(parent) + " < " + Name(parent.Parent) + ": " + string.Join(", ", over) + " px");
                }
                Clipped(c, found);
            }
            // Text over text: two shown siblings with text that overlap.
            var texts = new List<Control>();
            foreach (Control c in parent.Controls)
                if (c.Visible && c.Width > 0 && c.Height > 0 && !string.IsNullOrEmpty(c.Text)) texts.Add(c);
            for (int i = 0; i < texts.Count; i++)
                for (int j = i + 1; j < texts.Count; j++)
                {
                    Rectangle r = Rectangle.Intersect(texts[i].Bounds, texts[j].Bounds);
                    if (r.Width > 0 && r.Height > 0)
                        found.Add("overlap " + Name(texts[i]) + " / " + Name(texts[j]) + " in " + Name(parent) + ": " + r.Width + "x" + r.Height + " px");
                }
        }

        static string Name(Control c)
        {
            if (c == null) return "-";
            string t = (c.Text ?? "").Replace("\n", " ");
            if (t.Length > 24) t = t.Substring(0, 24) + "…";
            return c.GetType().Name + (t.Length > 0 ? " \"" + t + "\"" : "");
        }

        [DllImport("user32.dll")]
        static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        /// <summary>
        /// Gives <paramref name="f"/> the client size <paramref name="client"/> also when that is larger than this
        /// screen (a layout at another scaling): setting Size keeps a form within the screen, SetWindowPos only
        /// within MaximumSize. Creates the window.
        /// </summary>
        static void Grow(Form f, Size client)
        {
            IntPtr hwnd = f.Handle;
            if (f.ClientSize == client) return;
            Size outer = f.Size - f.ClientSize + client;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, outer.Width, outer.Height, 0x0002 | 0x0004 | 0x0010); // NOMOVE NOZORDER NOACTIVATE
        }

        /// <summary>
        /// Like <see cref="Shot"/> for a window showing a web page: it stays open for
        /// <paramref name="waitMs"/> so the page can load, and is captured as the screen shows it
        /// (a web page draws outside what DrawToBitmap sees).
        /// </summary>
        public static int ShotLive(Form f, string png, int waitMs, Action afterShow = null)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-20000, -20000);
            f.ShowInTaskbar = false;
            f.Show();
            Application.DoEvents();
            if (afterShow != null) afterShow();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(30);
            }
            Point origin = f.PointToScreen(Point.Empty);
            var client = new Rectangle(origin.X - f.Left, origin.Y - f.Top, f.ClientSize.Width, f.ClientSize.Height);
            using (var whole = new Bitmap(f.Width, f.Height))
            using (var live = new Bitmap(f.Width, f.Height))
            using (var bmp = new Bitmap(client.Width, client.Height))
            {
                // The window's own controls as DrawToBitmap paints them, the browser as the compositor shows it.
                f.DrawToBitmap(whole, new Rectangle(0, 0, f.Width, f.Height));
                using (Graphics g = Graphics.FromImage(live))
                {
                    IntPtr hdc = g.GetHdc();
                    PrintWindow(f.Handle, hdc, 2); // PW_RENDERFULLCONTENT
                    g.ReleaseHdc(hdc);
                }
                using (Graphics g = Graphics.FromImage(whole))
                    foreach (Control web in Browsers(f))
                    {
                        Point p = web.PointToScreen(Point.Empty);
                        var r = new Rectangle(p.X - f.Left, p.Y - f.Top, web.Width, web.Height);
                        g.DrawImage(live, r, r, GraphicsUnit.Pixel);
                    }
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.DrawImage(whole, new Rectangle(0, 0, client.Width, client.Height), client, GraphicsUnit.Pixel);
                    using (var pen = new Pen(Theme.BorderStrong)) g.DrawRectangle(pen, 0, 0, client.Width - 1, client.Height - 1);
                }
                bmp.Save(png, ImageFormat.Png);
            }
            f.Dispose();
            return 0;
        }

        static System.Collections.Generic.IEnumerable<Control> Browsers(Control c)
        {
            foreach (Control child in c.Controls)
            {
                if (child is Microsoft.Web.WebView2.WinForms.WebView2 && child.Visible) yield return child;
                foreach (Control b in Browsers(child)) yield return b;
            }
        }

        /// <summary>
        /// ExitLock.exe --preview-status &lt;png&gt; [good|off|bad|new|leak|udpleak|udpunsure|claudeleak|hosting|mixed|checking|failrun|norun|hideip|restricted|ipchange|risky|dnsleak|nopolicy|folder|folderok|directgone|others|othersdown|vergeclosed|vergestrict|vergeold|vergequit|helpers|gate|gatemissing|tzbeijing|tzdiff|tzmatch|location|browsersmissing|quicmissing|builtin|builtindown|client|clientquit]
        /// [WxH] [page] [arg]: the window at that client size in 96-DPI pixels (default 1140x800; narrower than 940
        /// shrinks the side bar to icons, and a narrow overview stacks in one column), showing page:
        /// overview (default), ipsuper|ippure|netcoffee (loads the real site; arg = milliseconds to wait,
        /// default 20000; what the IPSuper page showed goes to &lt;png&gt;.probe.txt), nodes (arg = a profile.yaml),
        /// run, wizard, accept (验收), help (遇到问题), diag (遇到问题 scrolled to 导出诊断包) or settings.
        /// </summary>
        public static int Status(string png, string state, string size = null, string page = null, string arg = null)
        {
            if (state == "builtin" || state == "builtindown") CoreHost.Override = CoreHost.SampleBuiltin();
            else if (state == "client" || state == "clientquit") CoreHost.Override = CoreHost.SampleClient();
            else CoreHost.Override = CoreHost.Verge(); // not whatever this PC runs
            var l = new LocalState
            {
                Time = DateTime.Now, Deployed = true, RestoreAvailable = true, FirewallBlock = false, GuardRules = 0,
                FirewallDetail = "域放行，专用放行，公用放行", TunUp = true,
                Wfp = new ExitLockWfp.State { Known = true, SubLayer = true, Filters = 22, BootFilters = 22, Slots = 22, BlockAll = true, DirectFilters = 4, DirectBootFilters = 4 },
                ServiceInstalled = true, ServiceRunning = true, ClientRunning = true,
                WatchdogLast = DateTime.Now.AddSeconds(-40), OtherOutboundAllow = 0, ChromeWebRtc = "disable_non_proxied_udp",
                EdgeWebRtc = "disable_non_proxied_udp", ChromeInstalled = true, EdgeInstalled = true, FirefoxProfiles = 1, FirefoxRelayOnly = 1,
                ChromeDoh = "off", EdgeDoh = "off", FirefoxTrrOff = 1, ChromeQuic = "0", EdgeQuic = "0",
                DirectApps = new System.Collections.Generic.List<string> { @"C:\Program Files\ToDesk\ToDesk.exe", @"D:\Steam\steam.exe" },
            };
            DirectApps.PreviewNames = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { @"C:\Program Files\ToDesk\ToDesk.exe", "ToDesk" }, { @"D:\Steam\steam.exe", "Steam" },
            };
            var x = new ExitState
            {
                Time = DateTime.Now,
                Domestic = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "中国 上海 电信", Country = "CN" },
                Overseas = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "US", Country = "US" },
                Claude = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "US", Country = "US" },
                ChatGpt = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "US", Country = "US" },
                Gemini = new TraceResult
                {
                    Host = "gemini.google.com", Port = 443, ExitGroup = "Overseas",
                    Conn = new Conn { Host = "gemini.google.com", Port = 443, Rule = "DomainSuffix", RulePayload = "gemini.google.com", Chains = { "US-Residential-NJ", "Overseas", "Gemini" } },
                },
                Type = new IpType { Time = DateTime.Now, Ok = true, Ip = "203.0.113.45", Country = "US", Isp = "Example Cable", As = "AS64500 Example Cable Communications" },
                Pure = new IpPure
                {
                    Time = DateTime.Now, Ok = true, ForIp = "203.0.113.45", Ip = "203.0.113.45", CountryCode = "US", Country = "United States",
                    Region = "New Jersey", City = "Newark", Asn = 64500, AsOrg = "Example Cable", Score = 3, Residential = true,
                },
                Trust = new IpTrust
                {
                    Time = DateTime.Now, Ok = true, ForIp = "203.0.113.45", CountryCode = "US", Country = "United States", Region = "New Jersey", City = "Newark",
                    Asn = 64500, AsOrg = "Example Cable", Score = 92, Residential = true,
                },
                Udp = new UdpState
                {
                    Time = DateTime.Now,
                    Domestic = new[] { new StunReply { Server = "stun.miwifi.com:3478", Mapped = "198.51.100.23" } },
                    Overseas = new[] { new StunReply { Server = "stun.l.google.com:19302", Error = "无响应" }, new StunReply { Server = "stun.cloudflare.com:3478", Error = "无响应" } },
                },
                Dns = new DnsState
                {
                    Time = DateTime.Now.AddMinutes(-8), ForIp = "203.0.113.45", FakeIp = true, FakeIpAnswer = "198.18.0.77", Ok = true, SeenIp = "203.0.113.45",
                    Servers = new System.Collections.Generic.List<DnsServer> { new DnsServer { Ip = "203.0.113.45", Country = "US", CountryName = "USA", Org = "Example Cable Communications" } },
                },
            };
            x.Route = state == "jumponly" ? new RouteInfo { Jump = "HY2-Tokyo", JumpType = "hysteria2" }
                                          : new RouteInfo { Jump = "HY2-Tokyo", JumpType = "hysteria2", Residential = "US-Residential-NJ" };
            x.Route.ExitGroup = "Overseas";
            if (state == "jumponly") x.Gemini.Conn.Chains = new System.Collections.Generic.List<string> { "HY2-Tokyo", "Jump", "Overseas", "Gemini" };
            foreach (AiService a in AiService.All)
            {
                // gatemissing: a profile from 0.9.0, with the Claude group only
                bool missing = state == "gatemissing" && a != AiService.Claude;
                x.Route.Ai.Add(new RouteInfo.AiRoute { Service = a, Group = missing ? null : a.Name, Now = "Overseas", Missing = missing });
            }
            History.PreviewEvents = SampleHistory(state);
            Records.PreviewExtra = SampleRecords();
            Records.PreviewBlocked = state == "new" || state == "helpers" ? new System.Collections.Generic.List<BlockedLine>() : SampleBlocked();
            Quality.Preview = SampleQuality(state);
            Traffic.Preview = SampleTraffic(state);
            // 时区: Taipei by default (fine whatever the exit); tzbeijing / tzdiff offer Taipei; tzmatch is the exit's own
            x.Type.TimeZone = "America/New_York";
            x.Type.Offset = (int)TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time").GetUtcOffset(DateTime.UtcNow).TotalSeconds;
            TimeZoneCheck.PreviewId = state == "tzbeijing" ? TimeZoneCheck.Beijing : state == "tzdiff" ? "Tokyo Standard Time" : state == "tzmatch" ? "Eastern Standard Time" : TimeZoneCheck.Taipei;
            TimeZoneCheck.PreviewAuto = false;
            // 定位: all off by default; location has Windows' and Chrome's on (Edge's and Firefox's off)
            LocationCheck.Preview = state == "location"
                ? new LocationCheck.Sample { WindowsOn = true, ChromeOn = true, EdgeOn = false, FirefoxProfiles = 1, FirefoxOff = 1 }
                : new LocationCheck.Sample { WindowsOn = false, ChromeOn = false, EdgeOn = false, FirefoxProfiles = 1, FirefoxOff = 1 };
            string gatePending = null;
            int streak = 0;
            switch (state)
            {
                case "off": l.OffFlag = true; l.Wfp = new ExitLockWfp.State { Known = true, Slots = 22 }; break;
                // 暂停保护: the filters are off until 23 minutes from now.
                case "paused": l.PauseUntil = DateTime.Now.AddMinutes(23); l.Wfp = new ExitLockWfp.State { Known = true, Slots = 22 }; break;
                case "new":
                    l.Deployed = false; l.RestoreAvailable = false; l.Wfp = new ExitLockWfp.State { Known = true, Slots = 22 }; l.WatchdogLast = null;
                    l.DirectApps.Clear(); l.ChromeWebRtc = l.EdgeWebRtc = null; l.FirefoxRelayOnly = 0; l.ChromeDoh = l.EdgeDoh = null; l.FirefoxTrrOff = 0;
                    l.ChromeQuic = l.EdgeQuic = null;
                    break;
                case "bad": x.Overseas = new ExitInfo { Ok = false, Error = "超时" }; streak = 2; l.TunUp = false; break;
                case "leak": x.Overseas = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "中国 上海 电信", Country = "CN" }; break;
                case "udpunsure": x.Udp.Domestic[0] = new StunReply { Server = "stun.miwifi.com:3478", Error = "无响应" }; break;
                case "udpleak": x.Udp.Overseas[0] = new StunReply { Server = "stun.l.google.com:19302", Mapped = "198.51.100.23" }; break;
                case "claudeleak": x.Claude = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "CN", Country = "CN" }; break;
                case "chatgptleak": x.ChatGpt = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "CN", Country = "CN" }; break;
                case "geminileak": x.Gemini.Conn.Chains = new System.Collections.Generic.List<string> { "DIRECT" }; x.Gemini.Conn.Rule = "GeoSite"; x.Gemini.Conn.RulePayload = "cn"; break;
                // a Hong Kong exit: the AI services do not serve it
                case "hk":
                    x.Overseas = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "HK", Country = "HK" };
                    x.Claude = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "HK", Country = "HK" };
                    x.ChatGpt = new ExitInfo { Ok = true, Ip = "203.0.113.45", Where = "HK", Country = "HK" };
                    break;
                case "hosting":
                    x.Type.Hosting = true; x.Type.Isp = "Example Hosting"; x.Type.As = "AS64501 Example Hosting LLC";
                    x.Pure.Residential = false; x.Pure.Score = 78; x.Pure.Asn = 64501; x.Pure.AsOrg = "Example Hosting LLC"; x.Pure.Region = "Virginia"; x.Pure.City = "Ashburn";
                    break;
                case "mixed": x.Pure.Score = 41; x.Pure.Broadcast = true; x.Type.Hosting = true; x.Trust.Score = 58; break;
                case "risky": x.Trust.Score = 18; x.Trust.Vpn = true; x.Trust.Abuser = true; x.Trust.Residential = false; x.Trust.Datacenter = true; break;
                case "checking": x.Udp = null; x.Claude = null; x.ChatGpt = null; x.Gemini = null; x.Pure = null; x.Type = null; x.Trust = null; x.Dns = null; break;
                case "dnsleak": x.Dns.Servers.Add(new DnsServer { Ip = "198.51.100.53", Country = "CN", CountryName = "China", Org = "Example Telecom" }); break;
                // Chrome's WebRTC, secure DNS and QUIC policies missing (Edge's and Firefox's in place): 补全浏览器设置
                case "browsersmissing": l.ChromeWebRtc = null; l.ChromeDoh = null; l.ChromeQuic = null; break;
                // Only QuicAllowed missing (an install from before it): the row stays green, with 补全浏览器设置
                case "quicmissing": l.ChromeQuic = l.EdgeQuic = null; break;
                case "nopolicy": l.ChromeWebRtc = null; l.EdgeWebRtc = null; l.FirefoxRelayOnly = 0; l.ChromeDoh = l.EdgeDoh = null; l.FirefoxTrrOff = 0; l.ChromeQuic = l.EdgeQuic = null; x.Dns.FakeIp = false; x.Dns.FakeIpAnswer = "93.184.215.14"; break;
                // Other accounts can change the program folder (设置 → 程序文件夹权限, and the overview's advice).
                case "folder": l.Folder = new FolderAcl.Result { Dir = @"D:\ExitLock", Writers = { @"NT AUTHORITY\Authenticated Users" } }; break;
                case "folderok": l.Folder = new FolderAcl.Result { Dir = @"D:\ExitLock" }; break;
                // A direct program an update moved (its old path is gone): 重新选择.
                case "directgone": l.DirectApps[1] = @"D:\Steam-old\steam.exe"; break;
                // v2rayN and its core still run after setup (it starts at login): the network comes and goes.
                case "others": l.OtherClients = new System.Collections.Generic.List<string> { "v2rayN", "xray" }; break;
                case "othersdown": l.OtherClients = new System.Collections.Generic.List<string> { "v2rayN", "xray" }; x.Overseas = new ExitInfo { Ok = false, Error = "超时" }; streak = 2; break;
                // Clash Verge was quit (or did not start at login) while protection is on: nothing gets online.
                // After an update: the watchdog in the guard dir is still the old version's.
                case "helpers": l.HelpersOutdated = true; break;
                case "vergeclosed":
                case "vergestrict":
                case "vergeold":
                    l.ClientRunning = false; l.TunUp = false;
                    l.StrictVerge = state == "vergestrict"; l.HelpersOutdated = state == "vergeold";
                    x.Domestic = new ExitInfo { Ok = false, Error = "超时" }; x.Overseas = new ExitInfo { Ok = false, Error = "超时" }; streak = 2;
                    break;
                // The window was closed, but the service keeps its core (and the TUN): still the proxy.
                case "guiclosed": l.ClientRunning = false; break;
                // ExitLock's own core / another client's (core-host.txt as the scripts write it)
                case "builtin": l.TunName = CoreHost.BuiltinTun; break;
                case "builtindown":
                    l.TunName = CoreHost.BuiltinTun; l.ServiceRunning = false; l.TunUp = false;
                    x.Domestic = new ExitInfo { Ok = false, Error = "超时" }; x.Overseas = new ExitInfo { Ok = false, Error = "超时" }; streak = 2;
                    break;
                case "client": l.TunName = "Mihomo"; break;
                case "clientquit":
                    l.TunName = "Mihomo"; l.ClientRunning = false; l.TunUp = false;
                    x.Domestic = new ExitInfo { Ok = false, Error = "超时" }; x.Overseas = new ExitInfo { Ok = false, Error = "超时" }; streak = 2;
                    break;
                // Clash Verge was quit and the watchdog took the filters off: direct, the real IP everywhere.
                case "vergequit":
                    l.ClientRunning = false; l.TunUp = false; l.VergeQuitSince = DateTime.Now.AddMinutes(-12);
                    l.Wfp = new ExitLockWfp.State { Known = true, Slots = 22 };
                    x.Overseas = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "中国 上海 电信", Country = "CN" };
                    x.Claude = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "CN", Country = "CN" };
                    x.ChatGpt = new ExitInfo { Ok = true, Ip = "198.51.100.23", Where = "CN", Country = "CN" };
                    x.Gemini = new TraceResult { Host = "gemini.google.com", Port = 443, Error = "无法连接 Clash Verge 的代理端口 7897。" };
                    break;
            }
            var held = new System.Collections.Generic.List<AiService>();
            if (state == "gate" || state == "gateone")
            {
                // AI 闸门 closed: the residential changed its IP, the services wait for it to be confirmed
                // (gateone: ChatGPT and Gemini were left out in 设置, Claude alone waits)
                gatePending = "203.0.113.88";
                held.AddRange(state == "gate" ? AiService.All : new[] { AiService.Claude });
                x.Overseas = new ExitInfo { Ok = true, Ip = gatePending, Where = "US", Country = "US" };
                x.Claude = new ExitInfo { Ok = false, Error = "REJECT" };
                x.ChatGpt = held.Contains(AiService.ChatGpt) ? new ExitInfo { Ok = false, Error = "REJECT" } : new ExitInfo { Ok = true, Ip = gatePending, Where = "US", Country = "US" };
                x.Type.Ip = x.Pure.Ip = x.Pure.ForIp = x.Trust.ForIp = gatePending;
                foreach (RouteInfo.AiRoute a in x.Route.Ai) a.Now = held.Contains(a.Service) ? "REJECT" : "Overseas";
            }
            Verdict v = Probe.Evaluate(l, x, streak, gatePending, held,
                                       state == "gatemissing" ? new System.Collections.Generic.List<AiService> { AiService.ChatGpt, AiService.Gemini } : null);
            var run = new LastRun { LogPath = "run-acceptance.log", Time = DateTime.Now.AddMinutes(-42), Finished = true, Tests = new System.Collections.Generic.List<TestResult>() };
            foreach (int n in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 12 })
                run.Tests.Add(new TestResult { Number = n, State = state == "failrun" && n == 4 ? "FAIL" : "PASS", Detail = state == "failrun" && n == 4 ? "ipify=timeout ipinfo=203.0.113.45 httpbin=203.0.113.45" : "" });
            foreach (int n in new[] { 9, 10, 11 }) run.Tests.Add(new TestResult { Number = n, State = "SKIP", Detail = "not run" });
            var hard = new LastRun { LogPath = "run-disruptive.log", Time = DateTime.Now.AddDays(-1).AddMinutes(-20), Finished = true, Tests = new System.Collections.Generic.List<TestResult>() };
            foreach (int n in new[] { 11, 9, 10 })
                hard.Tests.Add(new TestResult { Number = n, State = state == "failrun" && n == 9 ? "FAIL" : "PASS", Detail = state == "failrun" && n == 9 ? "claude=000/28 ipify=000/28 baidu=000/28 baiduTries=3" : "" });
            LastRun.Preview = true;
            LastRun.OverrideDisruptive = state == "norun" ? null : hard;
            RouteMap.Still = true; // one still frame of the moving dots
            LastRun.Override = state == "norun" ? null : run;
            IpSuperResult.PreviewOut = png + ".probe.txt";
            WebPage.DataFolder = Path.Combine(Path.GetTempPath(), "ExitLock-preview-webview2");
            bool web = page == "ipsuper" || page == "ippure" || page == "netcoffee";
            if (!web && state != "new" && state != "checking")
                IpSuperResult.Last = new IpSuperResult { Time = DateTime.Now.AddMinutes(-12), Ip = "203.0.113.45", Score = "96", Badge = "安全", Threats = "0" };
            var f = new StatusForm(null);
            int w = 1140, h = 800;
            if (!string.IsNullOrEmpty(size))
            {
                string[] p = size.Split('x');
                if (p.Length == 2) { int.TryParse(p[0], out w); int.TryParse(p[1], out h); }
            }
            // At another scaling (EXITLOCK_SCALE) the window can be larger than this screen, which Windows
            // allows only up to MaximumSize.
            f.MaximumSize = new Size(20000, 20000);
            f.ClientSize = Ui.Size(w, h);
            Grow(f, Ui.Size(w, h));
            f.PreviewHideIps(state == "hideip");
            if (state == "update") f.PreviewUpdate(new Release { Tag = "v0.4.2", Version = new Version(0, 4, 2) });
            string notice = state == "ipchange"
                ? "14:05 海外出口 IP 变了：203.0.113.12（US）→ 203.0.113.45（US）\n不是你切换的话，先别登录重要账号：可能是住宅服务商换了 IP，或者在 Clash Verge 里选了别的节点。"
                : null;
            f.Render(l, x, v, false, state == "restricted", notice);
            Action open = () => { };
            switch (page ?? "")
            {
                case "ipsuper": case "ippure": case "netcoffee": open = () => f.OpenSite(page); break;
                case "nodes": open = () => { if (CoreHost.Current.IsClient) f.OpenNodes(); else f.OpenNodes(NodesForm.Preview(arg, f.PageColumn)); }; break;
                case "run": open = () => f.OpenRunner(RunnerForm.Preview("pass")); break;
                case "wizard": open = () => f.OpenWizard(WizardForm.Preview(0)); break;
                case "diag": open = () => f.OpenDiagnostics(false); break;
                case "help": open = () => f.OpenHelp(); break;
                case "settings": open = () => { f.OpenSettings(); if (arg == "core") f.PreviewSettingsAt(L.T("代理内核", "Proxy core")); }; break;
                case "accept": open = () => f.OpenAcceptancePage(); break;
                case "records": open = () => f.OpenRecords(arg == "yesterday" ? DateTime.Today.AddDays(-1) : (DateTime?)null); break;
                case "conns": Conns.Preview = SampleConns(state, arg); open = () => { f.OpenConnections(); if (arg == "trace" || arg == "leak") f.PreviewTrace("claude.ai"); }; break;
                case "end": open = f.PreviewScrollToEnd; break;
            }
            if (web)
            {
                int wait;
                if (!int.TryParse(arg, out wait)) wait = 20000;
                return ShotLive(f, png, wait, open);
            }
            return Shot(f, png, open);
        }

        /// <summary>
        /// A month of sample history: most days from morning to late at night, a few days off, short
        /// cuts now and then, an exit change and a switch; today up to now.
        /// </summary>
        /// <summary>记录: today's script runs and watchdog lines, as SampleHistory's day goes.</summary>
        static System.Collections.Generic.List<RecordEvent> SampleRecords()
        {
            DateTime n = DateTime.Now;
            return new System.Collections.Generic.List<RecordEvent>
            {
                new RecordEvent { Time = n.AddHours(-6.35), Mark = Mark.Ok, Text = L.T("普通验收", "Acceptance"), Detail = L.T("通过 9 项", "9 passed"), LogPath = "run-acceptance.log", Kind = "run:acceptance" },
                new RecordEvent { Time = n.AddHours(-4.2), Mark = Mark.Ok, Text = L.T("暂停断网保护 15 分钟，" + n.AddHours(-3.95).ToString("HH:mm") + " 自动恢复", "Paused protection for 15 min, back at " + n.AddHours(-3.95).ToString("HH:mm")), LogPath = "run-pause.log", Kind = "run:pause" },
                new RecordEvent { Time = n.AddHours(-3.95), Mark = Mark.Ok, Text = L.T("暂停结束，自愈任务恢复了断网保护", "The pause ended; the watchdog turned protection back on"), Kind = "wd:back" },
                new RecordEvent { Time = n.AddHours(-0.7), Mark = Mark.Warn, Text = L.T("自愈任务补回了断网保护的过滤规则", "The watchdog put the protection filters back"), Detail = L.T("发现过滤规则缺失或不完整", "It found them missing or incomplete"), Kind = "wd:repaired" },
            };
        }

        /// <summary>连接: a browser, Claude's desktop app, a chat program and a system service; arg "leak" sends one Claude connection direct, "down" has no core.</summary>
        static ConnSnapshot SampleConns(string state, string arg)
        {
            var s = new ConnSnapshot { Time = DateTime.Now, ExitGroup = "Overseas" };
            if (arg == "down")
            {
                s.Error = L.T("无法读取连接：Clash Verge 未运行，或其内核未启动。", "Cannot read the connections: Clash Verge is not running, or its core has not started.");
                return s;
            }
            int id = 0;
            Action<string, string, int, string, string, string, long, long> add = (proc, host, port, rule, payload, chain, up, down) =>
                s.List.Add(new Conn
                {
                    Id = (++id).ToString(), Process = proc, Host = host.Contains(".") && !char.IsDigit(host[0]) ? host : "", DestIp = char.IsDigit(host[0]) ? host : "198.18.0." + id,
                    Port = port, Network = port == 443 && rule == "AND" ? "udp" : "tcp", Rule = rule, RulePayload = payload,
                    Chains = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Reverse(chain.Split('>'))), Up = up, Down = down,
                });
            string res = "Overseas>US-Residential-NJ";
            add("chrome.exe", "claude.ai", 443, "DomainSuffix", "claude.ai", res, 182000, 4310000);
            add("chrome.exe", "claude.ai", 443, "DomainSuffix", "claude.ai", res, 9100, 88000);
            add("chrome.exe", "api.anthropic.com", 443, "DomainSuffix", "anthropic.com", res, 51000, 1220000);
            add("chrome.exe", "chatgpt.com", 443, "DomainSuffix", "chatgpt.com", "ChatGPT>" + res, 41000, 820000);
            add("chrome.exe", "www.google.com", 443, "GeoSite", "geolocation-!cn", res, 12000, 340000);
            add("chrome.exe", "www.bilibili.com", 443, "DomainSuffix", "bilibili.com", "DIRECT", 8000, 2600000);
            add("chrome.exe", "www.youtube.com", 443, "AND", "(NETWORK,UDP),(GEOSITE,geolocation-!cn)", "REJECT", 1200, 0);
            add("Claude.exe", "claude.ai", 443, "DomainSuffix", "claude.ai", arg == "leak" ? "DIRECT" : res, 64000, 905000);
            add("Claude.exe", "statsig.anthropic.com", 443, "DomainSuffix", "anthropic.com", res, 3000, 9000);
            add("WeChat.exe", "weixin.qq.com", 443, "DomainSuffix", "weixin.qq.com", "DIRECT", 22000, 160000);
            add("WeChat.exe", "203.119.205.56", 8080, "GeoIP", "CN", "DIRECT", 1400, 5100);
            add("", "time.windows.com", 123, "AND", "(NETWORK,UDP),(DST-PORT,123)", "DIRECT", 90, 90);
            return s;
        }

        /// <summary>记录's 出口质量: 30 days as SampleHistory's go (the days off without checks, a bad afternoon).</summary>
        /// <summary>记录's 住宅流量: a few GB most days, a heavy one now and then, nothing on the days off.</summary>
        static TrafficDay[] SampleTraffic(string state)
        {
            var list = new TrafficDay[HistoryView.Days];
            DateTime today = DateTime.Today;
            const long Mb = 1024L * 1024;
            for (int i = 0; i < list.Length; i++)
            {
                int k = list.Length - 1 - i; // days back
                var d = new TrafficDay { Day = today.AddDays(-k) };
                if (state != "new" && k != 23 && k != 16 && k != 9)
                {
                    d.Down = (900 + (k * 263) % 1700 + (k == 5 ? 6200 : 0) + (k == 19 ? 3900 : 0)) * Mb;
                    d.Up = d.Down / (8 + k % 5);
                    if (k == 0) { d.Down = d.Down * Math.Max(1, (int)DateTime.Now.TimeOfDay.TotalHours) / 24; d.Up = d.Down / 9; }
                }
                list[i] = d;
            }
            return list;
        }

        static QualityDay[] SampleQuality(string state)
        {
            var list = new QualityDay[HistoryView.Days];
            DateTime today = DateTime.Today;
            for (int i = 0; i < list.Length; i++)
            {
                int k = list.Length - 1 - i; // days back
                var d = new QualityDay { Day = today.AddDays(-k) };
                if (state != "new" && k != 23 && k != 16 && k != 9)
                {
                    d.Checks = k == 0 ? Math.Max(1, (int)DateTime.Now.TimeOfDay.TotalMinutes) : 900 + (k * 37) % 300;
                    d.Fails = k % 5 == 2 ? 4 + k % 3 : k == 12 ? 19 : (k * 7) % 11 == 0 ? 1 : 0;
                    d.Median = 380 + (k * 53) % 140 + (k == 12 ? 310 : 0);
                    d.P90 = d.Median + 260 + (k * 31) % 200;
                }
                list[i] = d;
            }
            return list;
        }

        /// <summary>记录's 拦截 card and events: a few programs the block filters stopped (blocked.log).</summary>
        static System.Collections.Generic.List<BlockedLine> SampleBlocked()
        {
            DateTime n = DateTime.Now;
            Func<double, double, string, int, string, BlockedLine> b = (ago, len, app, c, to) =>
                new BlockedLine { From = n.AddHours(-ago), To = n.AddHours(-ago + len), App = app, Count = c, Sample = to };
            var list = new System.Collections.Generic.List<BlockedLine>
            {
                b(2.05, 0.06, "chrome.exe", 41, "142.250.72.14:443/TCP"),
                b(2.05, 0.05, "Telegram.exe", 12, "149.154.167.51:443/TCP"),
                b(2.04, 0.02, "?", 6, "203.0.113.9:123/UDP"),
                b(26.4, 0.01, "WeChat.exe", 3, "198.51.100.80:80/TCP"),
                b(98.2, 0.2, "chrome.exe", 17, "142.250.72.14:443/TCP"),
            };
            list.Sort((x, y) => x.From.CompareTo(y.From));
            return list;
        }

        static System.Collections.Generic.List<HistoryEvent> SampleHistory(string state)
        {
            DateTime n = DateTime.Now, today = n.Date;
            var list = new System.Collections.Generic.List<HistoryEvent>();
            Action<DateTime, string, string> add = (t, k, a) => { if (t < n) list.Add(new HistoryEvent { Time = t, Kind = k, Arg = a ?? "" }); };
            for (int k = 30; k >= 1; k--)
            {
                if (k == 23 || k == 16 || k == 9) continue; // the PC stayed off
                DateTime d = today.AddDays(-k);
                add(d.AddHours(8 + (k % 3) * 0.5), "start", "0.7.0");
                add(d.AddHours(8.01 + (k % 3) * 0.5), "ok", null);
                if (k % 5 == 2) { add(d.AddHours(14.2), "cut", null); add(d.AddHours(14.25), "ok", null); }
                if (k == 12) { add(d.AddHours(20.1), "cut", null); add(d.AddHours(20.4), "ok", null); }
                if (k == 11) add(d.AddHours(10.5), "exit", "");
                if (k == 4) add(d.AddHours(16), "exit", "switched");
                add(d.AddHours(23.5 - (k % 4) * 0.25), "sleep", null);
            }
            add(today.AddHours(0.02), "start", App.Version);
            add(today.AddHours(0.03), "ok", null);
            add(n.AddHours(-6.4), "verge", "2.5.11");
            add(n.AddHours(-4.2), "off", "paused");
            add(n.AddHours(-3.95), "ok", null);
            add(n.AddHours(-2.05), "cut", null);
            add(n.AddHours(-1.98), "ok", null);
            if (state == "leak") add(n.AddHours(-0.3), "leak", null);
            if (state == "new") list.Clear();
            list.Sort((a, b) => a.Time.CompareTo(b.Time));
            return list;
        }

        /// <summary>ExitLock.exe --preview-run &lt;png&gt; [running|pass|fail|off]</summary>
        public static int Runner(string png, string state)
        {
            return Shot(RunnerForm.Preview(state), png);
        }

        /// <summary>ExitLock.exe --preview-dialog &lt;png&gt; [off|close|quit|quitstrict|info|error]: the themed message box with sample text.</summary>
        public static int Dialog(string png, string kind)
        {
            if (kind == "subscription") return Shot(SubscriptionPicker.Preview(), png);
            DialogForm f;
            switch (kind)
            {
                case "close":
                    f = new DialogForm("这些改动还没生效：\n• 新增住宅「美国 住宅 2」\n• 出口方式改成链式代理", "ExitLock · 不保存就关闭吗？",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, "不保存，关闭", "返回");
                    break;
                case "update":
                    var r = new Release { Tag = "v0.4.2", Notes = "## 新功能\n- **一键更新**：有新版本时在左边和托盘菜单提示\n- 部署向导卡住时可以直接导出诊断包\n- 深色界面，概览改成线路图\n\n## 修复\n- 直连（只走跳板）部署时不再要求住宅" };
                    f = new DialogForm("当前版本为 0.4.1。本次更新内容：\n" + Updater.Summary(r) + "\n\n将从 GitHub 下载新版本，校验后替换程序文件夹中的文件，并自动重新启动 ExitLock，约需半分钟。期间断网保护持续有效，节点和设置均会保留。",
                        "ExitLock · 更新到 v0.4.2？", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, "下载并更新", "稍后再说");
                    break;
                case "quit":
                case "quitstrict":
                    f = new DialogForm(TrayApp.QuitText(kind == "quit"), TrayApp.QuitCaption, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2, TrayApp.QuitOffLabel, TrayApp.QuitKeepLabel);
                    break;
                case "info":
                    f = new DialogForm("已在桌面创建「ExitLock 恢复网络」。\n无法上网且托盘程序无法打开时，双击它并在管理员确认中选择「是」。", "ExitLock",
                        MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, null, null);
                    break;
                case "error":
                    f = new DialogForm("ExitLock 出错了：未将对象引用设置到对象的实例。\n\n详情记在 C:\\Users\\me\\AppData\\Roaming\\ExitLock\\app.log\n断网保护本身不受影响（它由系统计划任务维持）。",
                        "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1, null, null);
                    break;
                default:
                    f = new DialogForm(
                        "关闭后，代理一旦断开，所有程序都会直接使用你的真实 IP 联网，不再自动断网。\n\n" +
                        "• 接下来会弹出管理员确认（UAC），选择「是」后立即执行，中途不能停止。\n" +
                        "• 如果是误操作，执行页面中有「重新开启保护」，约 30 秒即可恢复。\n\n" +
                        "如果只是无法上网，请先打开 Clash Verge 并等待约 1 分钟。",
                        "ExitLock · 确定要关闭断网保护吗？", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                        "关闭保护", "暂不关闭");
                    break;
            }
            return Shot(f, png);
        }

        /// <summary>ExitLock.exe --preview-menu &lt;png&gt;: the tray menu items on a white strip.</summary>
        public static int Menu(string png)
        {
            var strip = new ContextMenuStrip();
            MenuRenderer.Apply(strip);
            foreach (string t in new[] { "保护中", "-", "打开主界面", "管理节点（换住宅 / 加跳板）…", "立即检查", "-", "关闭断网保护（临时）…", "运行普通验收", "-", "更多", "断网了怎么办？", "退出 ExitLock" })
            {
                if (t == "-") { strip.Items.Add(new ToolStripSeparator()); continue; }
                var mi = new ToolStripMenuItem(t) { Image = Theme.GlyphBitmap(Theme.GlyphHome, Theme.Muted, Ui.Px(16)) };
                if (t == L.T("更多", "More")) mi.DropDownItems.Add("x");
                strip.Items.Add(mi);
                MenuRenderer.Item(mi);
            }
            strip.Items[2].Select();
            var host = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Theme.Bg };
            strip.Show(new Point(-20000, -20000));
            Application.DoEvents();
            using (var bmp = new Bitmap(strip.Width, strip.Height))
            {
                strip.DrawToBitmap(bmp, new Rectangle(0, 0, strip.Width, strip.Height));
                bmp.Save(png, ImageFormat.Png);
            }
            strip.Close();
            host.Dispose();
            return 0;
        }

        /// <summary>ExitLock.exe --preview-glyphs &lt;png&gt;: the icon font code points in use.</summary>
        public static int Glyphs(string png)
        {
            char[] glyphs =
            {
                Theme.GlyphRefresh, Theme.GlyphSettings, Theme.GlyphHelp, Theme.GlyphShield, Theme.GlyphNetwork, Theme.GlyphCheck,
                Theme.GlyphCancel, Theme.GlyphAdd, Theme.GlyphDelete, Theme.GlyphOpen, Theme.GlyphFolder, Theme.GlyphMore,
                Theme.GlyphDown, Theme.GlyphRight, Theme.GlyphPower, Theme.GlyphRepair, Theme.GlyphSwitch, Theme.GlyphWarning,
                Theme.GlyphInfo, Theme.GlyphPackage, Theme.GlyphTasks, Theme.GlyphHome, Theme.GlyphUndo, Theme.GlyphSave,
                Theme.GlyphRocket, Theme.GlyphLink, Theme.GlyphLog, Theme.GlyphPlay, Theme.GlyphHistory, Theme.GlyphPin,
                Theme.GlyphGlobe, Theme.GlyphServer, Theme.GlyphSpeed, Theme.GlyphConnections, Theme.GlyphCalendar, Theme.GlyphChart,
                Theme.GlyphPaste,
            };
            int cell = 64;
            using (var bmp = new Bitmap(cell * 8, cell * ((glyphs.Length + 7) / 8)))
            using (Graphics g = Graphics.FromImage(bmp))
            using (Font f = Theme.IconFont(18f))
            using (var small = new Font("Consolas", 8f))
            {
                g.Clear(Color.White);
                for (int i = 0; i < glyphs.Length; i++)
                {
                    var r = new Rectangle(i % 8 * cell, i / 8 * cell, cell, cell - 14);
                    Theme.DrawGlyph(g, glyphs[i], f, Color.Black, r);
                    TextRenderer.DrawText(g, ((int)glyphs[i]).ToString("X4"), small, new Rectangle(r.X, r.Bottom, cell, 14), Color.Gray,
                        TextFormatFlags.HorizontalCenter);
                }
                bmp.Save(png, ImageFormat.Png);
            }
            return 0;
        }
    }
}
