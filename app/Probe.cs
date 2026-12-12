using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ExitLock
{
    /// <summary>Machine state that can be read quickly without admin rights.</summary>
    sealed class LocalState
    {
        public DateTime Time;
        public bool Deployed;          // off.ps1 installed in the guard dir
        public bool RestoreAvailable;  // restore.ps1 installed in the guard dir
        public bool OffFlag;
        public bool FirewallBlock;     // all three profiles Enabled + outbound Block
        public string FirewallDetail = "";
        public string FirewallError;   // set when the state could not be read at all
        public string FirewallSource = "防火墙接口"; // or 注册表 when the COM API was blocked
        public int GuardRules = -1;    // rules in group ExitLock (persistent store)
        public int OtherOutboundAllow = -1; // enabled outbound Allow outside ExitLock
        public ExitLockWfp.State Wfp;    // the WFP kill switch (scripts\wfp.cs), read without admin
        public bool TunUp;
        public string TunName = "Meta"; // the adapter's name (Meta unless renamed in Clash Verge)
        public bool ServiceInstalled;
        public bool ServiceRunning;
        public bool ClientRunning;
        public DateTime? WatchdogLast;
        public string WatchdogLastLine = "";
        public bool WatchdogFailed;
        public string ChromeWebRtc;    // Chrome's WebRtcIPHandling policy; null when not set
        public string EdgeWebRtc;      // Edge's WebRtcLocalhostIpHandling policy; null when not set
        public bool ChromeInstalled, EdgeInstalled;
        public int FirefoxProfiles;    // this user's Firefox profiles
        public int FirefoxRelayOnly;   // of them, with relay_only in user.js
        public string ChromeDoh, EdgeDoh; // their DnsOverHttpsMode policies; null when not set
        public string ChromeQuic, EdgeQuic; // their QuicAllowed policies ("0": QUIC off); null when not set
        public int FirefoxTrrOff;      // Firefox profiles with network.trr.mode 5 in user.js
        public List<string> DirectApps = new List<string>(); // programs set to go direct (direct-apps.txt)
        public FolderAcl.Result Folder;   // who else can change the program folder; null for a dev build
        public DateTime? PauseUntil;      // local time a pause (暂停保护) ends; null when there is none
        public string VergeVersion = "";  // clash-verge.exe's file version; "" when not found
        public List<string> OtherClients = new List<string>(); // other proxy clients running (v2rayN, sing-box, xray...)
        public string ForeignProxy;       // the system proxy when it points somewhere other than Clash Verge; else null
        public bool HelpersOutdated;      // the watchdog (or another helper) in the guard dir is not this version's: 更新自愈任务
        public DateTime? VergeQuitSince;  // local time the watchdog took the filters off because Clash Verge was quit; null otherwise
        public bool StrictVerge;          // 退出 Clash Verge 后直接联网 is off (strict-verge.txt): the filters stay while it is quit
        public bool CoreConflict;         // the watchdog found Clash Verge's core beside the chosen core lately (verge-core-conflict.txt)
        public bool VergeUninstalled;     // the watchdog keeps the filters because Clash Verge is uninstalled (verge-uninstalled.txt)
        public LocationCheck.Result Location; // 定位 (registry and Firefox files, read here off the UI thread); null when not read

        /// <summary>
        /// Paused (暂停保护): a pause is set and the filters are off. Once the time has come the
        /// watchdog puts them back within a minute; until then this still reads true.
        /// </summary>
        public bool Paused { get { return PauseUntil.HasValue && !OffFlag && !KillSwitchOn; } }

        /// <summary>
        /// Direct because Clash Verge is quit (退出 Clash Verge 后直接联网): the watchdog took the filters
        /// off and puts them back within a minute of Clash Verge running again. Protection itself stays on.
        /// </summary>
        public bool VergeQuit { get { return VergeQuitSince.HasValue && !OffFlag && !Paused && !KillSwitchOn; } }

        /// <summary>Protection is switched on: the filters are in place, or off only for a pause or a quit Clash Verge.</summary>
        public bool ProtectionOn { get { return Deployed && !OffFlag && (KillSwitchOn || VergeQuit); } }

        /// <summary>Direct programs whose file is gone (an update moved them): they cannot go direct now.</summary>
        public List<string> MissingDirectApps { get { return DirectApps.Where(p => !ExitLock.DirectApps.Exists(p)).ToList(); } }

        /// <summary>The Windows Firewall kill switch of ExitLock 0.4 and earlier (outbound Block plus its rule group).</summary>
        public bool LegacyFirewall { get { return FirewallBlock && GuardRules > 0; } }

        /// <summary>The kill switch is in place: the WFP filters, or the old Windows Firewall kill switch.</summary>
        public bool KillSwitchOn { get { return (Wfp != null && Wfp.On) || LegacyFirewall; } }

        /// <summary>Known to be missing: both the WFP filters and the firewall were read, and neither blocks.</summary>
        public bool KillSwitchMissing { get { return !KillSwitchOn && Wfp != null && Wfp.Known && FirewallError == null; } }

        /// <summary>Why it is not known whether the kill switch is in place; null when it is known.</summary>
        public string KillSwitchReadError
        {
            get
            {
                if (KillSwitchOn) return null;
                if (Wfp == null || !Wfp.Known) return L.T("WFP：", "WFP: ") + (Wfp == null ? L.T("未读取", "not read") : Wfp.Error);
                if (FirewallError != null) return L.T("防火墙：", "Firewall: ") + FirewallError;
                return null;
            }
        }

        /// <summary>One line for the UI: what blocks the traffic that gets around the proxy.</summary>
        public string KillSwitchDetail
        {
            get
            {
                if (Wfp != null && Wfp.On)
                    return L.T("WFP 过滤规则 ", "WFP filters ") + Wfp.Filters + "/" + Wfp.Slots + L.T(" 条，开机副本 ", ", boot copies ") + Wfp.BootFilters + L.T(" 条", "");
                if (LegacyFirewall) return L.T("旧版防火墙方案：出站默认阻断 · 放行规则 ", "Old firewall scheme: outbound blocked by default · allow rules ") + GuardRules + L.T(" 条", "");
                if (Wfp != null && Wfp.Known && (Wfp.SubLayer || Wfp.Filters > 0)) return L.T("WFP 过滤规则不全（", "WFP filters incomplete (") + Wfp.Filters + "/" + Wfp.Slots + L.T(" 条）", ")");
                return L.T("未找到断网保护的过滤规则", "No protection filters found");
            }
        }
    }

    sealed class ExitInfo
    {
        public bool Ok;
        public string Ip = "";
        public string Where = "";   // human readable location
        public string Country = ""; // ISO code when known
        public string Error = "";
        public int Ms;              // how long the request took (overseas: through the jump and the residential)
    }

    sealed class ExitState
    {
        public DateTime Time;
        public ExitInfo Domestic;
        public ExitInfo Overseas;
        public UdpState Udp;    // null until the first slow check (STUN and Claude run less often than the exits)
        public ExitInfo Claude; // what claude.ai's edge saw (its own rules, not MATCH); null like Udp
        public ExitInfo ChatGpt;   // what chatgpt.com's edge saw; same schedule
        public TraceResult Gemini; // the rule and chain the core gave a connection to gemini.google.com (no trace there); same schedule
        public IpType Type;     // ip-api.com on the overseas exit; looked up again when that IP changes
        public IpPure Pure;     // IPPure on the overseas exit; same schedule as Type
        public IpTrust Trust;   // ip.net.coffee's Claude trust score for the overseas exit; same schedule
        public RouteInfo Route; // the nodes in use, read with the exits; null when unknown
        public DnsState Dns;    // the DNS leak test (DnsLeak); null until the first one, then every 30 minutes
        public bool Guarded;    // protection was on when these checks ran (a DNS test from the other state does not count)
        public string Timing = ""; // when each part was in, ms from the start ("domestic=310 overseas=420 …"), for --selftest and diagnostics

        /// <summary>What a service's own edge saw (Claude, ChatGPT), or null (none yet, or no trace for it).</summary>
        public ExitInfo Edge(AiService s)
        {
            return s == AiService.Claude ? Claude : s == AiService.ChatGpt ? ChatGpt : null;
        }

        /// <summary>The AI service checks of <paramref name="from"/> where this one has none (not checked this time).</summary>
        public void CarryAi(ExitState from)
        {
            if (from == null) return;
            if (Claude == null) Claude = from.Claude;
            if (ChatGpt == null) ChatGpt = from.ChatGpt;
            if (Gemini == null) Gemini = from.Gemini;
        }

        /// <summary>Drops a service's last check (it was off in 设置 and is on again: shown as 检查中 until checked).</summary>
        public void Forget(AiService s)
        {
            if (s == AiService.Claude) Claude = null;
            else if (s == AiService.ChatGpt) ChatGpt = null;
            else if (s == AiService.Gemini) Gemini = null;
        }
    }

    /// <summary>The nodes overseas traffic goes through now, by name.</summary>
    sealed class RouteInfo
    {
        public string Jump;         // the jump node in use; null with 只用住宅
        public bool JumpAuto;       // picked by 跳板自动切换 (the jump group uses its fallback group)
        public string JumpType;     // its protocol (hysteria2, vless, ...); null when unknown
        public string Residential;  // the residential node in use; null with 直连 (只走跳板)
        public string ExitGroup;    // the overseas exit group (the MATCH target)
        public bool Saver;          // 省流 is on
        public List<AiRoute> Ai = new List<AiRoute>(); // AI 闸门's groups, one per AiService.All (see ProfileEditor.AiGroups)

        /// <summary>A group AI 闸门 can add (in 管理节点): a service's rules go to the exit group itself, or it has none yet.</summary>
        public bool GateMissing { get { return Ai.Any(a => a.Missing); } }

        public AiRoute For(AiService s) { return Ai.FirstOrDefault(a => a.Service == s); }

        public sealed class AiRoute
        {
            public AiService Service;
            public string Group;  // its gate group, or null
            public string Now;    // what that group uses in the core now (the exit group, or REJECT); null when unknown
            public bool Missing;  // the group can be added
        }
    }

    /// <summary>What ip-api.com says about the IP a request came from (the overseas exit).</summary>
    sealed class IpType
    {
        public DateTime Time;
        public bool Ok;
        public string Ip = "", Country = "", Isp = "", As = "", Error = "";
        public bool Hosting, Proxy, Mobile;
        public string TimeZone = "";  // the IP's place, as an IANA zone (America/Los_Angeles)
        public int? Offset;           // its UTC offset now, in seconds (summer time included)

        /// <summary>A data center, or listed as a proxy/VPN: sites may treat it as one.</summary>
        public bool Suspect { get { return Ok && (Hosting || Proxy); } }
    }

    /// <summary>
    /// What IPPure's public API (my.ippure.com/v1/info) says about the IP a request came
    /// from: its risk score, residential or data center, native or announced elsewhere.
    /// </summary>
    sealed class IpPure
    {
        public const int RiskyScore = 60;

        public DateTime Time;
        public bool Ok;
        public string ForIp = "";  // the overseas exit when it was looked up (keys the schedule)
        public string Ip = "", CountryCode = "", Country = "", Region = "", City = "", AsOrg = "", Error = "";
        public int Asn;
        public int Score = -1;     // 风险系数 0-100, larger is riskier; -1 when not given (IPPure skips IPv6)
        public bool? Residential;  // null when the answer does not say (no conclusion is drawn then)
        public bool Broadcast;

        public bool Risky { get { return Ok && Score >= RiskyScore; } }

        /// <summary>纯净 / 一般 / 高风险 for the score; "" without one.</summary>
        public string ScoreWord { get { return Score < 0 ? "" : Score < 30 ? L.T("纯净", "clean") : Score < RiskyScore ? L.T("一般", "fair") : L.T("高风险", "high risk"); } }

        /// <summary>City, region (the country is shown as a code elsewhere).</summary>
        public string Place
        {
            get
            {
                var parts = new List<string>();
                if (City.Length > 0) parts.Add(City);
                if (Region.Length > 0 && Region != City) parts.Add(Region);
                return string.Join(", ", parts);
            }
        }
    }

    /// <summary>
    /// What ip.net.coffee's Claude check (its /api/iprisk, the data behind ip.net.coffee/claude/)
    /// says about an IP: a trust score for Claude, and VPN / proxy / Tor / abuse flags.
    /// </summary>
    sealed class IpTrust
    {
        public const int RiskyScore = 50;  // below this the site says 中性 / 可疑

        public DateTime Time;
        public bool Ok;
        public string ForIp = "";          // the IP looked up (the overseas exit)
        public string CountryCode = "", Country = "", Region = "", City = "", AsOrg = "", Company = "", CompanyType = "", Error = "";
        public int Asn;
        public int Score = -1;             // trust_score 0-100, larger is more trusted; -1 when not given
        public bool? Residential;          // null when the site does not say
        public bool Datacenter, Vpn, Proxy, Tor, Crawler, Abuser, Mobile;

        public bool Risky { get { return Ok && Score >= 0 && Score < RiskyScore; } }

        /// <summary>The site's own words for the score.</summary>
        public string ScoreWord
        {
            get { return Score < 0 ? "" : Score >= 95 ? L.T("极度纯净", "very clean") : Score >= 80 ? L.T("纯净", "clean") : Score >= 50 ? L.T("良好", "good") : Score >= 25 ? L.T("中性", "neutral") : L.T("可疑", "suspicious"); }
        }

        /// <summary>VPN / 代理 / Tor / 爬虫 / 滥用记录: what the site flagged, or an empty list.</summary>
        public List<string> Flags
        {
            get
            {
                var f = new List<string>();
                if (Vpn) f.Add("VPN");
                if (Proxy) f.Add(L.T("代理", "proxy"));
                if (Tor) f.Add("Tor");
                if (Crawler) f.Add(L.T("爬虫", "crawler"));
                if (Abuser) f.Add(L.T("滥用记录", "abuse record"));
                return f;
            }
        }
    }

    enum Overall
    {
        Checking,
        NotDeployed,
        Protected,
        Off,
        Leak,
        TunDown,
        OverseasDown,
        AllDown,
        Abnormal,
    }

    enum Severity { Good, Info, Warn, Bad, Neutral }

    sealed class Verdict
    {
        public Overall State;
        public Severity Severity;
        public string Headline = "";
        public string Advice = "";
        /// <summary>TunDown because Clash Verge is not running (quit, or not started at login): the overview offers to open it.</summary>
        public bool VergeClosed;
        /// <summary>Off for now because Clash Verge is quit (LocalState.VergeQuit): direct, back when it runs again.</summary>
        public bool VergeQuit;
        /// <summary>Protected, but the helper scripts in the guard dir are older than this version: the overview offers 更新自愈任务.</summary>
        public bool UpdateHelpers;
        /// <summary>Protected, but these AI services wait on a new exit IP (AI 闸门): the overview offers 确认使用此 IP. Empty when not.</summary>
        public List<AiService> Gated = new List<AiService>();
        public bool IsGated { get { return Gated.Count > 0; } }
    }

    static class Probe
    {
        public const int WatchdogStaleMinutes = 5;

        /// <summary>
        /// Which jump and which residential node overseas traffic uses now: the groups from Clash
        /// Verge's current profile (as 管理节点 reads it), the members from the running core.
        /// Only reads; null when the profile or the core cannot tell.
        /// </summary>
        public static RouteInfo Route()
        {
            string err;
            string path = ProfileEditor.CurrentProfilePath(out err);
            if (path == null || !File.Exists(path)) return null;
            ProfileEditor ed = ProfileEditor.Load(path);
            if (ed.Problem != null || string.IsNullOrEmpty(ed.ExitGroup)) return null;
            List<string> all;
            string now = Verge.GroupNow(ed.ExitGroup, out all);
            if (string.IsNullOrEmpty(now)) return null;
            string jg = ed.JumpProblem == null ? ed.JumpGroup : null;
            var r = new RouteInfo();
            if (jg != null && now == jg) r.Jump = Verge.GroupNow(jg, out all) ?? jg; // 直连: the jump group itself
            else if (ed.Jumps.Any(j => j.Name == now)) r.Jump = now;                   // an old-style jump node in the exit group
            else
            {
                r.Residential = now;
                if (ed.Chain && jg != null) r.Jump = Verge.GroupNow(jg, out all);
            }
            // 跳板自动切换: the jump group uses its fallback group, which uses one of the jumps.
            if (r.Jump != null && r.Jump == ed.AutoJumpGroup)
            {
                string inner = Verge.GroupNow(r.Jump, out all);
                r.JumpAuto = true;
                if (!string.IsNullOrEmpty(inner)) r.Jump = inner;
            }
            JumpEntry used = r.Jump == null ? null : ed.Jumps.FirstOrDefault(j => j.Name == r.Jump && j.IsProxy);
            if (used != null) r.JumpType = used.Type;
            r.ExitGroup = ed.ExitGroup;
            r.Saver = ed.SaverOn;
            foreach (ProfileEditor.AiGroupInfo g in ed.AiGroups)
            {
                var a = new RouteInfo.AiRoute { Service = g.Service, Group = g.Group, Missing = g.Missing };
                if (a.Group != null) a.Now = Verge.GroupNow(a.Group, out all);
                r.Ai.Add(a);
            }
            return r;
        }

        // ---------------------------------------------------------------- local

        public static LocalState Local()
        {
            var s = new LocalState { Time = DateTime.Now };
            s.Deployed = File.Exists(Paths.OffScript);
            s.RestoreAvailable = File.Exists(Paths.RestoreScript);
            s.OffFlag = File.Exists(Paths.OffFlag);
            // The WFP filters first: with them in place the firewall rules are read less often (ReadFirewall).
            try { s.Wfp = ExitLockWfp.Guard.Read(); }
            catch (Exception e)
            {
                s.Wfp = new ExitLockWfp.State { Error = e.GetType().Name + " " + e.Message };
            }

            try { ReadFirewall(s); }
            catch (Exception e)
            {
                // Some antivirus (seen with Kingsoft/金山毒霸) denies the firewall COM API to
                // unknown exes in user folders such as the Desktop. The local policy store in
                // the registry holds the same profile and rule settings and stays readable.
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                App.Log("firewall COM read failed, using registry: " + inner.GetType().Name + " " + inner.Message);
                try
                {
                    FirewallRegistry.Read(s);
                    s.FirewallSource = "注册表";
                }
                catch (Exception e2)
                {
                    s.FirewallError = inner.GetType().Name + " " + inner.Message + L.T(" / 注册表：", " / registry: ") + e2.Message;
                    s.FirewallDetail = L.T("读取失败", "could not read");
                }
            }

            // Set up also when ExitLock's filters are there without off.ps1 (an install cut short
            // between putting them in and copying its helpers): the filters are what count.
            if (!s.Deployed && s.Wfp != null && s.Wfp.Known && s.Wfp.SubLayer) s.Deployed = true;

            try
            {
                NetworkInterface tun = Verge.FindTun();
                s.TunUp = tun != null && tun.OperationalStatus == OperationalStatus.Up;
                if (tun != null) s.TunName = tun.Name;
            }
            catch { s.TunUp = false; }

            CoreHost host = CoreHost.Current;
            if (host.IsVerge || host.Service.Length > 0)
            {
                try
                {
                    using (var sc = new ServiceController(host.IsVerge ? "clash_verge_service" : host.Service))
                    {
                        ServiceControllerStatus st = sc.Status;
                        s.ServiceInstalled = true;
                        s.ServiceRunning = st == ServiceControllerStatus.Running;
                    }
                }
                catch (InvalidOperationException) { s.ServiceInstalled = false; }
                catch { }
            }
            else
            {
                // The built-in core (its task) or a client that runs its core itself: the core is the "service".
                s.ServiceInstalled = true;
                s.ServiceRunning = host.CoreRunning();
            }

            if (host.IsVerge)
            {
                try
                {
                    Process[] ps = Process.GetProcessesByName("clash-verge");
                    s.ClientRunning = ps.Length > 0;
                    foreach (Process p in ps) p.Dispose();
                }
                catch { }
            }
            else s.ClientRunning = host.GuiRunning();
            try { s.OtherClients = CoreCheck.OtherProxyClientsCached(); } catch { }
            try { s.ForeignProxy = CoreCheck.ForeignSystemProxy(); } catch { }

            ReadWatchdog(s);

            s.ChromeWebRtc = Browsers.Chrome;
            s.EdgeWebRtc = Browsers.Edge;
            s.ChromeInstalled = Browsers.Installed("chrome.exe");
            s.EdgeInstalled = Browsers.Installed("msedge.exe");
            List<string> ff = Browsers.FirefoxProfiles();
            s.FirefoxProfiles = ff.Count;
            s.FirefoxRelayOnly = Browsers.FirefoxRelayOnly(ff);
            s.ChromeDoh = Browsers.ChromeDoh;
            s.EdgeDoh = Browsers.EdgeDoh;
            s.ChromeQuic = Browsers.ChromeQuic;
            s.EdgeQuic = Browsers.EdgeQuic;
            s.FirefoxTrrOff = Browsers.FirefoxTrrOff(ff);
            try { s.Location = LocationCheck.Now(); }
            catch (Exception e) { App.Log("location check: " + e.Message); }
            s.DirectApps = DirectApps.Read();
            try { s.Folder = FolderAcl.Cached(); }
            catch (Exception e) { App.Log("folder acl: " + e.Message); }
            s.PauseUntil = ReadPause();
            s.VergeQuitSince = ReadVergeQuit();
            s.StrictVerge = File.Exists(Paths.StrictVergeFile);
            ReadWatchdogFlags(s);
            s.VergeVersion = VergeVersion();
            s.HelpersOutdated = s.Deployed && HelpersOutdated();
            return s;
        }

        static string _helpersKey;
        static bool _helpersOld;

        /// <summary>
        /// A helper script in the guard dir differs from this version's (scripts\pause.ps1 -Helpers
        /// copies the same five). Read again only when a file's size or time changes.
        /// </summary>
        static bool HelpersOutdated()
        {
            string sd = Paths.ScriptsDir;
            if (sd == null) return false;
            string[,] pairs =
            {
                { "killswitch_watchdog.ps1", "watchdog.ps1" }, { "wfp.cs", "wfp.cs" }, { "killswitch_off.ps1", "off.ps1" },
                { "acceptance.ps1", "acceptance.ps1" }, { "restore.ps1", "restore.ps1" }, { "corehost.ps1", "corehost.ps1" },
            };
            try
            {
                var key = new StringBuilder();
                var both = new List<KeyValuePair<string, string>>();
                for (int i = 0; i < pairs.GetLength(0); i++)
                {
                    var mine = new FileInfo(Path.Combine(sd, pairs[i, 0]));
                    var theirs = new FileInfo(Path.Combine(Paths.GuardDir, pairs[i, 1]));
                    key.Append(mine.Exists ? mine.Length + ":" + mine.LastWriteTimeUtc.Ticks : "-").Append('|')
                       .Append(theirs.Exists ? theirs.Length + ":" + theirs.LastWriteTimeUtc.Ticks : "-").Append('|');
                    if (mine.Exists && theirs.Exists) both.Add(new KeyValuePair<string, string>(mine.FullName, theirs.FullName));
                    else if (i == 0) return false; // no watchdog on one side: not deployed from this folder, nothing to compare
                }
                string k = key.ToString();
                if (k == _helpersKey) return _helpersOld;
                bool old = both.Any(p => !File.ReadAllBytes(p.Key).SequenceEqual(File.ReadAllBytes(p.Value)));
                if (old != _helpersOld || _helpersKey == null) App.Log("helper scripts in the guard dir: " + (old ? "older than this version" : "up to date"));
                _helpersKey = k;
                _helpersOld = old;
                return old;
            }
            catch (Exception e)
            {
                App.Log("helper scripts check: " + e.Message);
                return false;
            }
        }

        /// <summary>When the pause in pause-until.txt ends (local time), or null.</summary>
        static DateTime? ReadPause()
        {
            try
            {
                if (!File.Exists(Paths.PauseFile)) return null;
                DateTime t;
                if (DateTime.TryParse(File.ReadAllText(Paths.PauseFile).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t))
                    return t.ToLocalTime();
                return DateTime.Now; // unreadable: the watchdog ends it at its next run
            }
            catch { return null; }
        }

        /// <summary>
        /// What the watchdog notes for the app: Clash Verge's core running beside the chosen core
        /// (verge-core-conflict.txt, rewritten each minute it is found: recent means now), and the
        /// filters kept because Clash Verge is uninstalled (verge-uninstalled.txt).
        /// </summary>
        static void ReadWatchdogFlags(LocalState s)
        {
            try
            {
                var conflict = new FileInfo(Path.Combine(Paths.GuardDir, "verge-core-conflict.txt"));
                s.CoreConflict = conflict.Exists && (DateTime.UtcNow - conflict.LastWriteTimeUtc).TotalMinutes < 20;
                s.VergeUninstalled = File.Exists(Path.Combine(Paths.GuardDir, "verge-uninstalled.txt"));
            }
            catch { }
        }

        static DateTime? ReadVergeQuit()
        {
            try
            {
                if (!File.Exists(Paths.VergeClosedFile)) return null;
                DateTime t;
                if (DateTime.TryParse(File.ReadAllText(Paths.VergeClosedFile).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t))
                    return t.ToLocalTime();
                return DateTime.Now;
            }
            catch { return null; }
        }

        static string _vergeExe, _vergeVersion = "";
        static DateTime _vergeChecked;

        /// <summary>Clash Verge's version (clash-verge.exe's file version), looked up at most once a minute.</summary>
        static string VergeVersion()
        {
            if ((DateTime.Now - _vergeChecked).TotalSeconds < 60 && _vergeExe != null) return _vergeVersion;
            _vergeChecked = DateTime.Now;
            try
            {
                _vergeExe = Paths.FindClashVergeExe() ?? "";
                _vergeVersion = _vergeExe.Length > 0 ? (FileVersionInfo.GetVersionInfo(_vergeExe).FileVersion ?? "").Trim() : "";
            }
            catch (Exception e)
            {
                App.Log("clash verge version: " + e.Message);
                _vergeExe = "";
                _vergeVersion = "";
            }
            return _vergeVersion;
        }

        static object GetProp(Type t, object o, string name, params object[] args)
        {
            return t.InvokeMember(name, BindingFlags.GetProperty, null, o, args);
        }

        /// <summary>
        /// Calls <paramref name="visit"/> for each rule of an INetFwRules collection,
        /// releasing every rule and the enumerator. Do not foreach over the collection:
        /// that never releases the enumerator, which holds a native copy of all rules
        /// (about 3.5 MB per call; gigabytes a day at the 10-second status refresh).
        /// Exceptions from <paramref name="visit"/> skip that rule.
        /// </summary>
        public static void EachRule(object rules, Action<object> visit)
        {
            object enumerator = null;
            try
            {
                enumerator = rules.GetType().InvokeMember("_NewEnum", BindingFlags.GetProperty, null, rules, null);
                var adapter = enumerator as ICustomAdapter;
                if (adapter != null) enumerator = adapter.GetUnderlyingObject();
                var ev = (System.Runtime.InteropServices.ComTypes.IEnumVARIANT)enumerator;
                var buf = new object[1];
                while (ev.Next(1, buf, IntPtr.Zero) == 0)
                {
                    object r = buf[0];
                    buf[0] = null;
                    if (r == null) continue;
                    try { visit(r); }
                    catch { }
                    finally { Marshal.ReleaseComObject(r); }
                }
            }
            finally
            {
                if (enumerator != null && Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
            }
        }

        // Enumerating every firewall rule through COM is the costly part of the 10-second local check.
        // While the WFP filters are in place the kill switch does not rest on those rules (their counts
        // are shown, and the legacy ones looked for), so they are read again at most once a minute;
        // the profiles' block / allow is read every time, and a change there reads the rules at once.
        static readonly object RulesLock = new object();
        static DateTime _rulesAt = DateTime.MinValue;
        static int _rulesGuard, _rulesOther;
        static bool _rulesBlock;
        static readonly TimeSpan RulesMaxAge = TimeSpan.FromMinutes(1);

        static void ReadFirewall(LocalState s)
        {
            Type t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            object pol = Activator.CreateInstance(t);
            try
            {
                bool allBlock = true;
                var sb = new StringBuilder();
                int[] ids = { 1, 2, 4 };
                string[] names = { L.T("域", "Domain"), L.T("专用", "Private"), L.T("公用", "Public") };
                for (int i = 0; i < ids.Length; i++)
                {
                    bool en = Convert.ToBoolean(GetProp(t, pol, "FirewallEnabled", ids[i]));
                    int outAct = Convert.ToInt32(GetProp(t, pol, "DefaultOutboundAction", ids[i]));
                    bool block = en && outAct == 0; // NET_FW_ACTION_BLOCK = 0
                    if (!block) allBlock = false;
                    if (sb.Length > 0) sb.Append(L.T("，", ", "));
                    sb.Append(names[i]).Append(en ? (outAct == 0 ? L.T("阻断", "block") : L.T("放行", "allow")) : L.T("防火墙关", "firewall off"));
                }
                s.FirewallBlock = allBlock;
                s.FirewallDetail = sb.ToString();

                bool wfpOn = s.Wfp != null && s.Wfp.On;
                lock (RulesLock)
                {
                    DateTime now = DateTime.Now;
                    if (wfpOn && _rulesBlock == allBlock && _rulesAt <= now && now - _rulesAt < RulesMaxAge)
                    {
                        s.GuardRules = _rulesGuard;
                        s.OtherOutboundAllow = _rulesOther;
                        return;
                    }
                }
                int guard = 0, other = 0;
                object rules = GetProp(t, pol, "Rules");
                try
                {
                    EachRule(rules, r =>
                    {
                        Type rt = r.GetType();
                        string g = GetProp(rt, r, "Grouping") as string;
                        if (g == FirewallRegistry.LegacyGroup) guard++;
                        else if (Convert.ToInt32(GetProp(rt, r, "Direction")) == 2 && Convert.ToInt32(GetProp(rt, r, "Action")) == 1 &&
                                 Convert.ToBoolean(GetProp(rt, r, "Enabled")) && g != FirewallRegistry.LegacyRepairGroup) other++;
                    });
                }
                finally { Marshal.ReleaseComObject(rules); }
                s.GuardRules = guard;
                s.OtherOutboundAllow = other;
                lock (RulesLock)
                {
                    _rulesAt = DateTime.Now;
                    _rulesGuard = guard;
                    _rulesOther = other;
                    _rulesBlock = allBlock;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(pol);
            }
        }

        static void ReadWatchdog(LocalState s)
        {
            try
            {
                string tail = ReadTail(Paths.WatchdogLog, 4096);
                if (tail == null) return;
                string last = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
                s.WatchdogLastLine = last;
                s.WatchdogFailed = last.Contains("FAIL:");
                Match m = Regex.Match(last, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}");
                DateTime dt;
                if (m.Success && DateTime.TryParseExact(m.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                    s.WatchdogLast = dt;
            }
            catch { }
        }

        /// <summary>Last <paramref name="bytes"/> of a file that another process may be writing.</summary>
        public static string ReadTail(string path, int bytes)
        {
            if (!File.Exists(path)) return null;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - bytes);
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[fs.Length - start];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                string text = new UTF8Encoding(false).GetString(buf, 0, read);
                if (start > 0)
                {
                    int nl = text.IndexOf('\n');
                    if (nl >= 0) text = text.Substring(nl + 1); // drop the partial first line
                }
                return text.TrimStart('﻿');
            }
        }

        // ---------------------------------------------------------------- exits

        // Same sources as acceptance.ps1 (tests 3 and 6). 1.1.1.1 needs no DNS and
        // falls through to MATCH, so it shows the residential exit.
        const string DomesticUrl = "https://myip.ipip.net";
        const string OverseasUrl = "https://1.1.1.1/cdn-cgi/trace";
        const string OverseasFallbackUrl = "https://cf.ipsuper.com/cdn-cgi/trace";
        // The AI services' own edges (AiService.Trace): these go through their domain rules at the
        // top, so this is the address the service really sees. Checked with the slow checks only
        // (every 5 minutes). Gemini has no trace: the route the core gives a connection to it.
        // Residential or data center. Free, HTTP only; the request leaves through the overseas
        // exit, so ip-api.com learns nothing but that exit's IP, which every site sees anyway.
        const string IpTypeUrl = "http://ip-api.com/json/?fields=status,message,countryCode,timezone,offset,isp,as,mobile,proxy,hosting,query";
        // IPPure's documented public API: the score, residential and native of the calling IP.
        // Like ip-api it learns only the overseas exit, which every site sees anyway.
        const string IpPureUrl = "https://my.ippure.com/v1/info";
        // ip.net.coffee's lookup behind its Claude check page; asked about the overseas exit only
        // (its page would also send the domestic IP, which this never does).
        const string IpTrustUrl = "https://ip.net.coffee/api/iprisk/";

        /// <summary>
        /// The hosts the exit checks ask. A rule must not send them around the exit they check, so the
        /// subscription rules (ProfileEditor.SetSubscriptionRoutes) leave them out.
        /// </summary>
        internal static string[] CheckHosts
        {
            get { return new[] { DomesticUrl, OverseasUrl, OverseasFallbackUrl, IpTypeUrl, IpPureUrl, IpTrustUrl }.Select(u => new Uri(u).Host.ToLowerInvariant()).ToArray(); }
        }

        /// <param name="slow">also ask STUN servers and the AI services (in parallel with the web checks)</param>
        /// <param name="known">the last type lookup; reused while the overseas IP stays the same</param>
        /// <param name="knownPure">the last IPPure lookup; reused the same way</param>
        /// <param name="knownTrust">the last ip.net.coffee lookup; reused the same way</param>
        /// <param name="knownDns">the last DNS leak test; run again with the slow checks when due (DnsLeak.Due), and at once when protection went on or off</param>
        /// <param name="force">立即检查: a DNS leak or failure is tested again at once</param>
        /// <param name="early">
        /// given the two exits as soon as they are known and clean (no leak), with the lookups
        /// still good for that IP, before the slower checks (STUN, Claude, DNS, the IP lookups)
        /// end: the overview shows the verdict in a second or two instead of after all of them
        /// </param>
        /// <param name="lookups">
        /// false: no IP lookup (ip-api, IPPure, ip.net.coffee) for a new IP, the known ones are kept: the
        /// exit rotates (ExitWatch.Rotating), and a lookup of an IP that is gone at the next request says nothing
        /// </param>
        public static ExitState Exits(bool slow = true, IpType known = null, IpPure knownPure = null, IpTrust knownTrust = null, DnsState knownDns = null, bool force = false,
                                      Action<ExitState> early = null, bool lookups = true)
        {
            var st = new ExitState { Time = DateTime.Now, Guarded = DnsLeak.GuardOnNow() };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var done = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
            Func<string, Func<object>, Func<object>> timed = (name, f) => () => { object r = f(); done[name] = clock.ElapsedMilliseconds; return r; };
            Task<UdpState> stun = slow ? Task.Run(() => (UdpState)timed("stun", () => Stun.Check())()) : null;
            // the AI services on in 设置 only (the others are neither shown nor checked)
            Func<AiService, Task<ExitInfo>> edge = s => slow && AiGate.ServiceOn(s) ? Task.Run(() => (ExitInfo)timed(s.Id, () =>
            {
                ExitInfo c = CheckOverseas(s.Trace);
                return c.Ok ? c : CheckOverseas(s.TraceFallback);
            })()) : null;
            Task<ExitInfo> claude = edge(AiService.Claude), chatgpt = edge(AiService.ChatGpt);
            Task<TraceResult> gemini = slow && AiGate.ServiceOn(AiService.Gemini) ? Task.Run(() => (TraceResult)timed("gemini", () => Conns.Trace(AiService.Gemini.RouteHost))()) : null;
            // the two ways out at the same time (they do not depend on each other)
            Task<ExitInfo> domestic = Task.Run(() => (ExitInfo)timed("domestic", () => CheckDomestic())());
            st.Overseas = CheckOverseas(OverseasUrl);
            if (!st.Overseas.Ok)
            {
                ExitInfo fb = CheckOverseas(OverseasFallbackUrl);
                if (fb.Ok) st.Overseas = fb;
            }
            done["overseas"] = clock.ElapsedMilliseconds;
            try { st.Domestic = domestic.Result; }
            catch (Exception e) { st.Domestic = new ExitInfo { Ok = false, Error = e.GetBaseException().Message }; }
            if (early != null && st.Overseas.Ok && !IsLeak(st))
            {
                string ip0 = st.Overseas.Ip;
                var e0 = new ExitState
                {
                    Time = st.Time, Guarded = st.Guarded, Domestic = st.Domestic, Overseas = st.Overseas,
                    Type = known != null && known.Ip == ip0 ? known : null,
                    Pure = knownPure != null && knownPure.ForIp == ip0 ? knownPure : null,
                    Trust = knownTrust != null && knownTrust.ForIp == ip0 ? knownTrust : null,
                    Dns = knownDns != null && knownDns.ForIp == ip0 ? knownDns : null,
                };
                done["early"] = clock.ElapsedMilliseconds;
                try { early(e0); }
                catch (Exception e) { App.Log("early exits: " + e.Message); }
            }
            st.Type = known;
            st.Pure = knownPure;
            st.Trust = knownTrust;
            st.Dns = knownDns;
            if (st.Overseas.Ok && !IsLeak(st))
            {
                string ip = st.Overseas.Ip;
                bool guarded = st.Guarded;
                bool flipped = knownDns != null && knownDns.Guarded != guarded;
                Task<DnsState> dns = (slow || flipped) && DnsLeak.Due(knownDns, ip, guarded, force) ? Task.Run(() => (DnsState)timed("dns", () => DnsLeak.Check(ip, guarded))()) : null;
                bool pureDue = lookups && (knownPure == null || Due(knownPure.ForIp, knownPure.Time, knownPure.Ok, ip));
                Task<IpPure> pure = pureDue ? Task.Run(() => (IpPure)timed("ippure", () => CheckIpPure(ip))()) : null;
                bool trustDue = lookups && (knownTrust == null || Due(knownTrust.ForIp, knownTrust.Time, knownTrust.Ok, ip));
                Task<IpTrust> trust = trustDue ? Task.Run(() => (IpTrust)timed("netcoffee", () => CheckIpTrust(ip))()) : null;
                if (lookups && TypeDue(known, ip))
                {
                    // A failed lookup keeps the last good answer for the same IP.
                    IpType t = (IpType)timed("ipapi", () => CheckIpType())();
                    st.Type = t.Ok || known == null || known.Ip != ip ? t : known;
                }
                if (pure != null)
                {
                    try
                    {
                        IpPure p = pure.Result;
                        st.Pure = p.Ok || knownPure == null || knownPure.ForIp != ip || !knownPure.Ok ? p : knownPure;
                    }
                    catch (Exception e) { App.Log("ippure: " + e.GetBaseException().Message); }
                }
                if (trust != null)
                {
                    try
                    {
                        IpTrust t = trust.Result;
                        st.Trust = t.Ok || knownTrust == null || knownTrust.ForIp != ip || !knownTrust.Ok ? t : knownTrust;
                    }
                    catch (Exception e) { App.Log("ip.net.coffee: " + e.GetBaseException().Message); }
                }
                if (early != null && dns != null && !dns.IsCompleted)
                {
                    // The DNS leak test takes 5-7 s more: the lookups (and STUN and Claude, when in) first.
                    var e1 = new ExitState
                    {
                        Time = st.Time, Guarded = st.Guarded, Domestic = st.Domestic, Overseas = st.Overseas,
                        Type = st.Type, Pure = st.Pure, Trust = st.Trust,
                        Dns = knownDns != null && knownDns.ForIp == ip ? knownDns : null,
                        Udp = stun != null && stun.Status == TaskStatus.RanToCompletion ? stun.Result : null,
                        Claude = claude != null && claude.Status == TaskStatus.RanToCompletion ? claude.Result : null,
                        ChatGpt = chatgpt != null && chatgpt.Status == TaskStatus.RanToCompletion ? chatgpt.Result : null,
                        Gemini = gemini != null && gemini.Status == TaskStatus.RanToCompletion ? gemini.Result : null,
                    };
                    done["early2"] = clock.ElapsedMilliseconds;
                    try { early(e1); }
                    catch (Exception e) { App.Log("early exits: " + e.Message); }
                }
                if (dns != null)
                {
                    try
                    {
                        DnsState d = dns.Result;
                        // A failed test keeps the last good result for the same exit.
                        st.Dns = d.Ok || knownDns == null || knownDns.ForIp != ip || knownDns.Guarded != guarded || !knownDns.Ok ? d : knownDns;
                        if (d.Ok && (d.Leak || d.FakeIp != true))
                            App.Log("dns leak test: leak=" + d.Leak + " fakeIp=" + d.FakeIp + " servers=" + string.Join(",", d.Servers.Select(v => v.Country)));
                    }
                    catch (Exception e) { App.Log("dns leak test: " + e.GetBaseException().Message); }
                }
            }
            if (stun != null)
            {
                try { st.Udp = stun.Result; }
                catch (Exception e) { App.Log("stun: " + e.GetBaseException().Message); }
            }
            if (claude != null)
            {
                try { st.Claude = claude.Result; }
                catch (Exception e) { App.Log("claude trace: " + e.GetBaseException().Message); }
            }
            if (chatgpt != null)
            {
                try { st.ChatGpt = chatgpt.Result; }
                catch (Exception e) { App.Log("chatgpt trace: " + e.GetBaseException().Message); }
            }
            if (gemini != null)
            {
                try { st.Gemini = gemini.Result; }
                catch (Exception e) { App.Log("gemini route: " + e.GetBaseException().Message); }
            }
            st.Timing = string.Join(" ", done.OrderBy(kv => kv.Value).Select(kv => kv.Key + "=" + kv.Value)) + " total=" + clock.ElapsedMilliseconds;
            return st;
        }

        /// <summary>Look the type up for a new IP, once a day for the same one, and retry failures after 10 minutes.</summary>
        static bool TypeDue(IpType known, string ip)
        {
            return known == null || Due(known.Ip, known.Time, known.Ok, ip);
        }

        static bool Due(string lastIp, DateTime lastTime, bool lastOk, string ip)
        {
            if (lastIp != ip) return true;
            double age = (DateTime.Now - lastTime).TotalMinutes;
            return lastOk ? age >= 24 * 60 : age >= 10;
        }

        static IpPure CheckIpPure(string forIp)
        {
            var p = new IpPure { Time = DateTime.Now, ForIp = forIp };
            try
            {
                string body = HttpGet(IpPureUrl, 8000);
                p.Ip = JsonField(body, "ip");
                if (p.Ip.Length == 0) { p.Error = L.T("返回内容无法识别", "Unrecognized response"); return p; }
                p.Ok = true;
                p.CountryCode = JsonField(body, "countryCode");
                p.Country = JsonField(body, "country");
                p.Region = JsonField(body, "region");
                p.City = JsonField(body, "city");
                p.AsOrg = JsonField(body, "asOrganization");
                int n;
                if (int.TryParse(JsonField(body, "asn"), out n)) p.Asn = n;
                if (int.TryParse(JsonField(body, "fraudScore"), out n)) p.Score = Math.Max(0, Math.Min(100, n));
                string res = JsonField(body, "isResidential");
                p.Residential = res == "true" ? true : res == "false" ? false : (bool?)null;
                p.Broadcast = JsonField(body, "isBroadcast") == "true";
            }
            catch (Exception ex) { p.Error = Short(ex); }
            return p;
        }

        static IpTrust CheckIpTrust(string ip)
        {
            var t = new IpTrust { Time = DateTime.Now, ForIp = ip };
            try
            {
                string body = HttpGet(IpTrustUrl + Uri.EscapeDataString(ip), 10000);
                int n;
                if (!int.TryParse(JsonField(body, "trust_score"), out n) && JsonField(body, "cidr").Length == 0)
                {
                    t.Error = L.T("返回内容无法识别", "Unrecognized response");
                    return t;
                }
                t.Ok = true;
                if (int.TryParse(JsonField(body, "trust_score"), out n)) t.Score = Math.Max(0, Math.Min(100, n));
                t.CountryCode = JsonField(body, "countryCode").ToUpperInvariant();
                t.Country = JsonField(body, "country");
                t.Region = JsonField(body, "region");
                t.City = JsonField(body, "city");
                t.AsOrg = JsonField(body, "asOrganization");
                t.Company = JsonField(body, "company_name");
                t.CompanyType = JsonField(body, "company_type");
                if (int.TryParse(JsonField(body, "asn"), out n)) t.Asn = n;
                string res = JsonField(body, "isResidential");
                t.Residential = res == "true" ? true : res == "false" ? false : (bool?)null;
                t.Datacenter = JsonField(body, "is_datacenter") == "true";
                t.Vpn = JsonField(body, "is_vpn") == "true";
                t.Proxy = JsonField(body, "is_proxy") == "true";
                t.Tor = JsonField(body, "is_tor") == "true";
                t.Crawler = JsonField(body, "is_crawler") == "true";
                t.Abuser = JsonField(body, "is_abuser") == "true";
                t.Mobile = JsonField(body, "is_mobile") == "true";
            }
            catch (Exception ex) { t.Error = Short(ex); }
            return t;
        }

        static IpType CheckIpType()
        {
            var t = new IpType { Time = DateTime.Now };
            try
            {
                string body = HttpGet(IpTypeUrl, 8000);
                if (JsonField(body, "status") != "success")
                {
                    t.Error = JsonField(body, "message");
                    if (t.Error.Length == 0) t.Error = L.T("返回内容无法识别", "Unrecognized response");
                    return t;
                }
                t.Ok = true;
                t.Ip = JsonField(body, "query");
                t.Country = JsonField(body, "countryCode");
                t.Isp = JsonField(body, "isp");
                t.As = JsonField(body, "as");
                t.Hosting = JsonField(body, "hosting") == "true";
                t.Proxy = JsonField(body, "proxy") == "true";
                t.Mobile = JsonField(body, "mobile") == "true";
                t.TimeZone = JsonField(body, "timezone");
                int off;
                if (int.TryParse(JsonField(body, "offset"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out off)) t.Offset = off;
            }
            catch (Exception ex) { t.Error = Short(ex); }
            return t;
        }

        /// <summary>A string or literal field of a flat JSON object ("" when missing).</summary>
        static string JsonField(string json, string name)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*(?:\"((?:[^\"\\\\]|\\\\.)*)\"|([A-Za-z0-9.+-]+))");
            if (!m.Success) return "";
            if (m.Groups[2].Success) return m.Groups[2].Value;
            return Regex.Unescape(m.Groups[1].Value);
        }

        static ExitInfo CheckDomestic()
        {
            var e = new ExitInfo();
            try
            {
                string body = HttpGet(DomesticUrl, 8000);
                Match ip = Regex.Match(body, @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (!ip.Success) { e.Error = L.T("返回内容无法识别", "Unrecognized response"); return e; }
                e.Ok = true;
                e.Ip = ip.Value;
                Match where = Regex.Match(body, "来自于[：:](.*)");
                if (where.Success) e.Where = Regex.Replace(where.Groups[1].Value, @"\s+", " ").Trim();
                if (e.Where.StartsWith("中国")) e.Country = "CN";
            }
            catch (Exception ex) { e.Error = Short(ex); }
            return e;
        }

        static ExitInfo CheckOverseas(string url)
        {
            var e = new ExitInfo();
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string body = HttpGet(url, 8000);
                e.Ms = (int)sw.ElapsedMilliseconds;
                Match ip = Regex.Match(body, @"(?m)^ip=(\S+)");
                Match loc = Regex.Match(body, @"(?m)^loc=([A-Z]{2})");
                if (!ip.Success) { e.Error = L.T("返回内容无法识别", "Unrecognized response"); return e; }
                e.Ok = true;
                e.Ip = ip.Groups[1].Value;
                e.Country = loc.Success ? loc.Groups[1].Value : "";
                e.Where = e.Country;
            }
            catch (Exception ex) { e.Error = Short(ex); }
            return e;
        }

        public static string HttpGet(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null; // TUN carries everything; never use the system proxy
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = false;
            req.UserAgent = "ExitLock/" + App.Version;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (var rd = new StreamReader(s, Encoding.UTF8))
            {
                return rd.ReadToEnd();
            }
        }

        public static string Short(Exception ex)
        {
            var we = ex as WebException;
            if (we != null)
            {
                switch (we.Status)
                {
                    case WebExceptionStatus.Timeout: return L.T("超时", "timed out");
                    case WebExceptionStatus.NameResolutionFailure: return L.T("域名解析失败", "DNS lookup failed");
                    case WebExceptionStatus.ConnectFailure: return L.T("连接失败", "connection failed");
                    case WebExceptionStatus.ConnectionClosed:
                    case WebExceptionStatus.ReceiveFailure:
                    case WebExceptionStatus.SendFailure: return L.T("连接被断开", "connection dropped");
                    case WebExceptionStatus.TrustFailure:
                    case WebExceptionStatus.SecureChannelFailure: return L.T("TLS 失败", "TLS failed");
                    case WebExceptionStatus.ProtocolError:
                        var r = we.Response as HttpWebResponse;
                        return r != null ? "HTTP " + (int)r.StatusCode : L.T("HTTP 错误", "HTTP error");
                }
            }
            return ex.GetType().Name;
        }

        // ---------------------------------------------------------------- verdict

        public static bool IsLeak(ExitState x)
        {
            if (x == null || x.Overseas == null || !x.Overseas.Ok) return false;
            if (x.Overseas.Country == "CN") return true;
            return x.Domestic != null && x.Domestic.Ok && x.Domestic.Ip == x.Overseas.Ip;
        }

        /// <summary>
        /// The overseas STUN server that saw the real IP (what a domestic STUN server or
        /// myip sees), or an address other than the residential exit; null when none did.
        /// No answer at all is fine: overseas UDP is refused (the residential is TCP only).
        /// </summary>
        public static StunReply UdpLeak(ExitState x)
        {
            if (x == null || x.Udp == null) return null;
            var real = new HashSet<string>(x.Udp.Domestic.Where(d => d.Ok).Select(d => d.Mapped));
            if (x.Domestic != null && x.Domestic.Ok) real.Add(x.Domestic.Ip);
            string residential = x.Overseas != null && x.Overseas.Ok && x.Overseas.Country != "CN" ? x.Overseas.Ip : null;
            return x.Udp.Overseas.FirstOrDefault(o => o.Ok && (real.Contains(o.Mapped) || (residential != null && o.Mapped != residential)));
        }

        /// <summary>
        /// No STUN server answered, not even a domestic one (the DIRECT control): UDP itself was
        /// not working, so the check says nothing about leaks. Seen right after boot or a network
        /// change, while the TUN and the core are still coming up.
        /// </summary>
        public static bool UdpUnsure(UdpState u)
        {
            return u != null && !u.Domestic.Any(d => d.Ok) && !u.Overseas.Any(o => o.Ok);
        }

        /// <summary>
        /// An AI service's edge saw a mainland address or the real IP, or the core sent a connection to
        /// it around the overseas exit (Gemini's route): that service's rules at the top of the profile
        /// do not lead to the residential exit, even when everything else does. The first such service,
        /// or null. Only the services on in 设置 count (the others are not shown).
        /// </summary>
        public static AiService AiLeak(ExitState x) { return AiLeak(x, AiService.Watched); }

        public static AiService AiLeak(ExitState x, IEnumerable<AiService> services)
        {
            if (x == null) return null;
            foreach (AiService s in services)
                if (s.Trace != null ? EdgeLeak(x, x.Edge(s)) : RouteLeak(x.Gemini)) return s;
            return null;
        }

        /// <summary>An edge check that saw a mainland address or this PC's real IP.</summary>
        public static bool EdgeLeak(ExitState x, ExitInfo e)
        {
            if (x == null || e == null || !e.Ok) return false;
            if (e.Country == "CN") return true;
            if (x.Domestic != null && x.Domestic.Ok && x.Domestic.Ip == e.Ip) return true;
            return x.Udp != null && x.Udp.Domestic.Any(d => d.Ok && d.Mapped == e.Ip);
        }

        /// <summary>
        /// Every AI service checked and on the overseas exit: the edges saw the overseas IP, and the
        /// route check went through the exit group (not refused). False while any is not checked yet,
        /// and when none is on in 设置.
        /// </summary>
        public static bool AiSameExit(ExitState x, IEnumerable<AiService> services)
        {
            if (x == null || x.Overseas == null || !x.Overseas.Ok || !services.Any()) return false;
            foreach (AiService s in services)
            {
                if (s.Trace == null)
                {
                    TraceResult t = x.Gemini;
                    if (t == null || t.Error != null || t.Conn == null || RouteLeak(t) || t.Conn.Node.StartsWith("REJECT", StringComparison.Ordinal)) return false;
                    continue;
                }
                ExitInfo e = x.Edge(s);
                if (e == null || !e.Ok || e.Ip != x.Overseas.Ip || EdgeLeak(x, e)) return false;
            }
            return true;
        }

        /// <summary>A route check whose connection went direct, or not through the overseas exit group.</summary>
        public static bool RouteLeak(TraceResult t)
        {
            return t != null && t.Error == null && t.Conn != null && Conns.Way(t.Conn, t.ExitGroup) == ConnWay.AiOff;
        }

        /// <summary>The type lookup is about the overseas exit in use now (not one from before a switch).</summary>
        public static IpType CurrentType(ExitState x)
        {
            if (x == null || x.Type == null || x.Overseas == null || !x.Overseas.Ok) return null;
            return x.Type.Ok && x.Type.Ip != x.Overseas.Ip ? null : x.Type;
        }

        /// <summary>The IPPure lookup made for the overseas exit in use now.</summary>
        public static IpPure CurrentPure(ExitState x)
        {
            if (x == null || x.Pure == null || x.Overseas == null || !x.Overseas.Ok) return null;
            return x.Pure.ForIp == x.Overseas.Ip ? x.Pure : null;
        }

        /// <summary>The ip.net.coffee lookup made for the overseas exit in use now.</summary>
        public static IpTrust CurrentTrust(ExitState x)
        {
            if (x == null || x.Trust == null || x.Overseas == null || !x.Overseas.Ok) return null;
            return x.Trust.ForIp == x.Overseas.Ip ? x.Trust : null;
        }

        /// <summary>The DNS leak test made for the overseas exit in use now.</summary>
        public static DnsState CurrentDns(ExitState x)
        {
            if (x == null || x.Dns == null || x.Overseas == null || !x.Overseas.Ok) return null;
            return x.Dns.ForIp == x.Overseas.Ip && x.Dns.Guarded == x.Guarded ? x.Dns : null;
        }

        /// <summary>
        /// Why sites may not treat the exit as a home connection (ip-api.com, IPPure and
        /// ip.net.coffee), as one clause; null when none says so.
        /// </summary>
        public static string QualityConcern(ExitState x)
        {
            var why = new List<string>();
            IpType type = CurrentType(x);
            if (type != null && type.Suspect) why.Add(L.T("ip-api.com 将其识别为", "ip-api.com sees it as ") + (type.Hosting ? L.T("机房 IP", "a datacenter IP") : L.T("代理 / VPN", "a proxy / VPN")));
            IpPure pure = CurrentPure(x);
            if (pure != null && pure.Ok && pure.Ip == pure.ForIp)
            {
                if (pure.Residential == false) why.Add(L.T("IPPure 将其识别为机房 IP", "IPPure sees it as a datacenter IP"));
                if (pure.Risky) why.Add(L.T("IPPure 风险系数 ", "IPPure risk score ") + pure.Score + L.T("（", " (") + pure.ScoreWord + L.T("）", ")"));
            }
            IpTrust trust = CurrentTrust(x);
            if (trust != null && trust.Risky) why.Add(L.T("ip.net.coffee 的 Claude 信任评分仅为 ", "ip.net.coffee gives a Claude trust score of only ") + trust.Score + L.T("（", " (") + trust.ScoreWord + L.T("）", ")"));
            return why.Count == 0 ? null : string.Join(L.T("，", ", "), why);
        }

        public static bool WatchdogStale(LocalState l)
        {
            return !l.WatchdogLast.HasValue ||
                   (DateTime.Now - l.WatchdogLast.Value).TotalMinutes > WatchdogStaleMinutes;
        }

        /// <param name="overseasFailStreak">consecutive overseas failures; one miss is not enough to alarm</param>
        /// <param name="gatePending">the exit IP AI 闸门 waits on, or null</param>
        /// <param name="held">the services a closed gate holds (AiGate.Held)</param>
        /// <param name="gateMissing">services the gate is on for, with no group in the profile yet</param>
        public static Verdict Evaluate(LocalState l, ExitState x, int overseasFailStreak, string gatePending = null, IList<AiService> held = null, IList<AiService> gateMissing = null)
        {
            var v = new Verdict();
            if (l == null)
            {
                v.State = Overall.Checking; v.Severity = Severity.Neutral; v.Headline = L.T("正在检查…", "Checking…");
                return v;
            }
            bool leak = IsLeak(x);

            if (!l.Deployed)
            {
                v.State = Overall.NotDeployed; v.Severity = Severity.Neutral;
                v.Headline = L.T("尚未开启断网保护", "Protection is not set up yet");
                v.Advice = L.T("点击「开始部署」，按向导步骤完成配置，约需 10 分钟。\n恢复到部署前后如需重新开启，同样点击「开始部署」。", "Click Start setup and follow the wizard; it takes about 10 minutes.\nAfter restoring the pre-install state, click Start setup again to turn it back on.");
                if (leak) v.Advice = L.T("海外网站目前看到的是国内 IP。\n", "Overseas sites see the domestic IP right now.\n") + v.Advice;
                return v;
            }
            if (l.OffFlag)
            {
                v.State = Overall.Off; v.Severity = Severity.Warn;
                v.Headline = L.T("断网保护已关闭", "Protection is off");
                v.Advice = L.T("此时代理一旦断开，程序会直接使用真实 IP 联网。\n使用完毕后请重新打开「断网保护」开关。", "Programs now use your real IP as soon as the proxy drops.\nSwitch Protection back on when you are done.");
                if (leak) v.Advice = L.T("海外网站目前看到的是国内 IP（真实 IP）。\n", "Overseas sites see the domestic IP (your real IP) right now.\n") + v.Advice;
                return v;
            }
            if (l.Paused)
            {
                v.State = Overall.Off; v.Severity = Severity.Warn;
                v.Headline = PauseHeadline(l.PauseUntil.Value);
                v.Advice = L.T("暂停期间，代理一旦断开，程序会直接使用真实 IP 联网。\n", "While paused, programs use your real IP as soon as the proxy drops.\n") +
                           ((DateTime.Now - l.PauseUntil.Value).TotalMinutes > 3
                               ? L.T("自愈任务未按时恢复保护，请点击「立即恢复」。", "The watchdog did not bring protection back on time: click Resume now.")
                               : L.T("到时间后自愈任务将自动恢复保护（最多延迟 1 分钟），也可随时点击「立即恢复」。",
                                     "The watchdog turns it back on by then (at most a minute late). You can also click Resume now at any time."));
                if (leak) v.Advice = L.T("海外网站目前看到的是国内 IP（真实 IP）。\n", "Overseas sites currently see your domestic (real) IP.\n") + v.Advice;
                return v;
            }
            if (l.VergeQuit)
            {
                v.State = Overall.Off; v.Severity = Severity.Warn; v.VergeQuit = true;
                v.Headline = CoreHost.For(L.T("Clash Verge 已退出，当前直连", "Clash Verge is quit: direct access"));
                v.Advice = CoreHost.For(L.T("Clash Verge 退出期间，断网保护暂时放行，所有程序均使用真实 IP 联网。\n", "With Clash Verge quit, protection lets traffic through for now: every program uses your real IP.\n") +
                           L.T("重新打开 Clash Verge 后，1 分钟内自动恢复保护。需要住宅 IP 的程序（例如 Claude）请在 Clash Verge 连接后再使用。",
                               "Open Clash Verge again and protection is back within a minute. Wait until it connects before using anything that needs the residential IP, such as Claude."));
                return v;
            }
            // Unreadable is not the same as open: judge by the other signals instead of alarming.
            if (l.KillSwitchMissing)
            {
                v.State = Overall.Abnormal; v.Severity = Severity.Bad;
                v.Headline = L.T("保护异常：断网保护的过滤规则缺失", "Protection fault: the protection filters are missing");
                v.Advice = L.T("自愈任务每分钟检查并补全一次。如 2 分钟后仍未恢复，请关闭后重新开启「断网保护」。", "The watchdog checks and repairs them every minute. If it is still like this after 2 minutes, turn Protection off and on again.");
                return v;
            }
            if (leak)
            {
                v.State = Overall.Leak; v.Severity = Severity.Bad;
                v.Headline = L.T("检测到泄漏：海外网站看到的是国内 IP", "Leak: overseas sites see the domestic IP");
                v.Advice = L.T("请暂时不要登录重要账号。点击「导出诊断包」，并将诊断包提交到 GitHub Issues。", "Hold off on signing in to important accounts. Click Export diagnostics and send the package to GitHub Issues.");
                return v;
            }
            AiService aiLeak = AiLeak(x);
            if (aiLeak != null)
            {
                string n = aiLeak.Name;
                v.State = Overall.Leak; v.Severity = Severity.Bad;
                v.Headline = aiLeak.Trace != null
                    ? L.T("检测到泄漏：" + n + " 看到的是国内 IP", "Leak: " + n + " sees the domestic IP")
                    : L.T("检测到泄漏：" + n + " 未经过住宅出口", "Leak: " + n + " does not go through the residential exit");
                v.Advice = L.T(n + " 的流量未经过住宅出口（其他海外网站正常），请暂时不要登录 " + n + "。\n", n + "'s traffic does not go through the residential exit (other overseas sites are fine). Hold off on signing in to " + n + ".\n") +
                           L.T("打开「管理节点」，点击「保存并生效」重新写入规则；如仍未解决，请导出诊断包并提交到 GitHub Issues。", "Open Nodes and click Save and apply to write the rules again. If it stays like this, export diagnostics and send them to GitHub Issues.");
                return v;
            }
            StunReply udpLeak = UdpLeak(x);
            if (udpLeak != null)
            {
                bool real = (x.Domestic != null && x.Domestic.Ok && x.Domestic.Ip == udpLeak.Mapped) ||
                            x.Udp.Domestic.Any(d => d.Mapped == udpLeak.Mapped);
                v.State = Overall.Leak; v.Severity = Severity.Bad;
                v.Headline = L.T("检测到泄漏：海外网站经 UDP 看到的是", "Leak: over UDP, overseas sites see ") + (real ? L.T("真实 IP", "the real IP") : L.T("非住宅 IP", "a non-residential IP"));
                v.Advice = L.T("QUIC（HTTP/3）、WebRTC 等 UDP 流量绕过了住宅出口，请暂时不要登录重要账号。\n", "UDP traffic such as QUIC (HTTP/3) and WebRTC goes around the residential exit. Hold off on signing in to important accounts.\n") +
                           L.T("打开「管理节点」：配置缺少 UDP 防泄漏规则时会自动补全，点击「保存并生效」即可。如补全后仍未解决，请导出诊断包并提交到 GitHub Issues。", "Open Nodes: missing UDP leak rules are added there; click Save and apply. If it stays like this afterwards, export diagnostics and send them to GitHub Issues.");
                return v;
            }
            DnsState dns = CurrentDns(x);
            if (dns != null && dns.Leak)
            {
                v.State = Overall.Leak; v.Severity = Severity.Bad;
                v.Headline = L.T("检测到泄漏：DNS 查询经过了国内服务器", "Leak: DNS queries go through domestic servers");
                v.Advice = L.T("IP 未泄漏，但国内 DNS 服务器可以看到访问了哪些网站，网站也能判断出 DNS 位于国内。\n", "The IP does not leak, but domestic DNS servers see which sites you visit, and sites can tell your DNS is domestic.\n") +
                           (CoreHost.Current.IsBuiltin
                               ? L.T("请打开「管理节点」点击「保存并生效」；如仍未解决，请导出诊断包并提交到 GitHub Issues。", "Open Nodes and click Save and apply. If it stays like this, export diagnostics and send them to GitHub Issues.")
                               : CoreHost.For(L.T("请在 Clash Verge 中确认「DNS 覆写」已关闭，再打开「管理节点」点击「保存并生效」；如仍未解决，请导出诊断包并提交到 GitHub Issues。", "Make sure DNS override is off in Clash Verge, then open Nodes and click Save and apply. If it stays like this, export diagnostics and send them to GitHub Issues.")));
                return v;
            }
            if (!l.ClientRunning && !l.TunUp)
            {
                // Quit on purpose (to go online without the proxy) or not started at login: the
                // filters let nothing out without its TUN. Say so, rather than send people to its
                // settings. Unless strict, the watchdog takes them off once it has seen it quit.
                v.State = Overall.TunDown; v.Severity = Severity.Warn; v.VergeClosed = true;
                v.Headline = L.T("Clash Verge 未运行，网络已断开", "Clash Verge is not running: offline");
                if (l.VergeUninstalled)
                {
                    v.Headline = L.T("Clash Verge 已卸载，网络已断开", "Clash Verge is uninstalled: offline");
                    v.Advice = L.T("断网保护只放行经过 Clash Verge 的流量，Clash Verge 卸载后网络保持断开，真实 IP 不会泄漏。\n", "Protection only lets traffic out through Clash Verge, so with Clash Verge uninstalled the network stays cut and your real IP cannot leak.\n") +
                               L.T("请重新安装 Clash Verge；如不再使用，请关闭断网保护，或在「设置」中「恢复到部署前」。", "Install Clash Verge again. If you no longer use it, turn protection off, or use Restore the pre-install state in Settings.");
                }
                else if (l.StrictVerge)
                    v.Advice = L.T("断网保护只放行经过 Clash Verge 的流量，且设置中已关闭「退出 Clash Verge 后直接联网」，因此 Clash Verge 退出后网络保持断开，真实 IP 不会泄漏。\n", "Protection only lets traffic out through Clash Verge, and \"Go online directly when Clash Verge is quit\" is off in Settings, so the network stays cut while Clash Verge is closed and your real IP cannot leak.\n") +
                               L.T("点击「打开 Clash Verge」，连接后网络自动恢复。如需不经代理直接上网，请先关闭断网保护，或在设置中开启该选项。", "Click Open Clash Verge; the network comes back once it connects. To go online without the proxy, turn protection off, or turn that setting on.");
                else if (l.HelpersOutdated)
                {
                    v.UpdateHelpers = true;
                    v.Advice = L.T("系统中的自愈任务为旧版本，Clash Verge 退出后会持续断网。点击「更新自愈任务」（将弹出管理员确认）后，退出 Clash Verge 约 1 分钟即自动放行直连。\n", "The watchdog on this PC is an older version, which keeps the network cut while Clash Verge is closed. Click Update the watchdog (Windows asks for administrator approval); after that, quitting Clash Verge lets traffic through directly in about a minute.\n") +
                               L.T("如需使用代理，请点击「打开 Clash Verge」，连接后网络自动恢复。", "To use the proxy, click Open Clash Verge; the network comes back once it connects.");
                }
                else
                    v.Advice = L.T("如已主动退出 Clash Verge，断网保护将在 1-2 分钟后自动放行，直接使用真实 IP 上网（仅当本次登录 Windows 后 Clash Verge 运行过；尚未启动过时网络保持断开，等待它启动）。\n", "If you quit Clash Verge, protection lets traffic through directly (your real IP) in 1-2 minutes. That needs Clash Verge to have run since you signed in to Windows; until it has, the network stays cut while it starts.\n") +
                               L.T("如需使用代理，请点击「打开 Clash Verge」，连接后网络自动恢复。", "To use the proxy, click Open Clash Verge; the network comes back once it connects.");
                v.Headline = CoreHost.For(v.Headline);
                v.Advice = CoreHost.For(v.Advice) + OthersAdvice(l, "\n");
                return v;
            }
            if (!l.ServiceRunning || !l.TunUp)
            {
                v.State = Overall.TunDown; v.Severity = Severity.Warn;
                CoreHost host = CoreHost.Current;
                v.Headline = l.ServiceRunning ? L.T("虚拟网卡（TUN）未连接", "The virtual adapter (TUN) is not connected")
                           : host.IsBuiltin ? L.T("内置内核未运行", "The built-in core is not running")
                           : host.IsClient && host.Service.Length == 0 ? host.Name + L.T(" 的内核未运行", "'s core is not running")
                           : CoreHost.For(L.T("Clash Verge 服务未运行", "The Clash Verge service is not running"));
                v.Advice = L.T("目前所有程序均无法联网，这是断网保护在生效，IP 不会泄漏。\n", "No program can get online right now. That is protection at work, and the IP does not leak.\n") +
                           (host.IsBuiltin
                               ? L.T("自愈任务每分钟检查一次，会自动重新启动内置内核；如数分钟后仍未恢复，请在「遇到问题」页点击「重启内核」。", "The watchdog checks every minute and starts the built-in core again; if it is not back within a few minutes, click Restart the core on the Help page.")
                               : CoreHost.For(L.T("请打开 Clash Verge → 设置 → 虚拟网卡模式，确认已开启；如提示安装服务，点击「安装服务」。", "Open Clash Verge → Settings → TUN mode and make sure it is on; if it asks to install the service, click Install service."))) +
                           OthersAdvice(l, "\n");
                return v;
            }
            if (x != null && x.Domestic != null && x.Overseas != null && !x.Domestic.Ok && !x.Overseas.Ok && overseasFailStreak >= 2)
            {
                v.State = Overall.AllDown; v.Severity = Severity.Warn;
                v.Headline = L.T("国内外网站均无法连接", "Neither domestic nor overseas sites can be reached");
                v.Advice = OthersAdvice(l, "") ?? "";
                v.Advice += (v.Advice.Length > 0 ? "\n" : "") + (CoreHost.Current.IsBuiltin
                    ? L.T("内置内核可能已停止响应，请在「遇到问题」页点击「重启内核」。\n断网保护仍在生效，IP 不会泄漏。", "The built-in core may have stopped responding: click Restart the core on the Help page.\nProtection is still on, and the IP does not leak.")
                    : CoreHost.For(L.T("Clash Verge 内核可能已停止响应，请在 Clash Verge 中重启内核，或退出后重新打开。\n断网保护仍在生效，IP 不会泄漏。", "The Clash Verge core may have stopped responding: restart the core in Clash Verge, or quit and open it again.\nProtection is still on, and the IP does not leak."))) +
                    "\n" + CaptivePortalHint();
                return v;
            }
            if (x != null && x.Overseas != null && !x.Overseas.Ok && overseasFailStreak >= 2)
            {
                v.State = Overall.OverseasDown; v.Severity = Severity.Warn;
                v.Headline = L.T("海外网站无法连接", "Overseas sites cannot be reached");
                v.Advice = OthersAdvice(l, "") ?? "";
                v.Advice += (v.Advice.Length > 0 ? "\n" : "") + L.T("跳板节点或住宅代理可能不可用（或住宅已到期）。断网保护正常，真实 IP 不会泄漏。\n请在「管理节点」中更换跳板或住宅，或检查住宅代理的状态。", "The jump node or the residential proxy may be down (or the residential has expired). Protection works, and the real IP does not leak.\nChange the jump or the residential in Nodes, or check the residential proxy's status.") +
                    "\n" + CaptivePortalHint();
                return v;
            }

            v.State = Overall.Protected;
            v.Severity = Severity.Good;
            v.Headline = L.T("保护中", "Protected");
            if (x == null || x.Overseas == null) v.Advice = L.T("正在检查出口 IP…", "Checking the exit IP…");
            else if (!x.Overseas.Ok) v.Advice = L.T("海外检测失败一次，正在重新检测…", "One overseas check failed; checking again…");
            else
            {
                v.Advice = L.T("海外出口 ", "Overseas exit ") + x.Overseas.Country + " " + x.Overseas.Ip;
                AiService[] ai = AiService.Watched;
                if (AiSameExit(x, ai)) v.Advice += L.T(" · " + AiService.Names(ai) + " 与海外网站出口一致", " · " + AiService.Names(ai) + (ai.Length > 1 ? " use" : " uses") + " the same exit");
                if (ai.Length > 0 && AiService.UnsupportedRegion(x.Overseas.Country))
                {
                    v.Severity = Severity.Info;
                    v.Advice += L.T("\n出口位于" + (x.Overseas.Country == "HK" ? "香港" : "澳门") + "：" + AiService.Names(ai) + (ai.Length > 1 ? " 均" : " ") + "不支持该地区，请在「管理节点」中更换住宅。",
                                    "\nThe exit is in " + (x.Overseas.Country == "HK" ? "Hong Kong" : "Macao") + ", where " + AiService.Names(ai) + (ai.Length > 1 ? " are" : " is") + " not offered: change the residential in Nodes.");
                }
            }

            string concern = QualityConcern(x);
            if (concern != null)
            {
                v.Severity = Severity.Info;
                v.Advice += "\n" + concern + L.T("，网站可能作出相同判断。使用住宅时，请咨询服务商或在「管理节点」中更换；直连（只经过跳板）时属于正常现象（跳板通常为机房 IP）。", "; sites may judge it the same way. With a residential, ask the provider or change it in Nodes. Going direct (through the jump only), this is normal: jumps usually have datacenter IPs.");
            }
            if (l.KillSwitchReadError != null)
            {
                v.Severity = Severity.Info;
                v.Advice += L.T("\n无法读取断网保护规则的状态（", "\nThe protection filters cannot be read (") + l.KillSwitchReadError + L.T("），目前依据其他检测结果判断。", "); the state is judged from the other checks for now.");
            }
            else if (l.LegacyFirewall && !(l.Wfp != null && l.Wfp.On))
            {
                v.Severity = Severity.Info;
                v.Advice += L.T("\n当前仍在使用旧版防火墙方案，关闭后重新开启「断网保护」即可切换到新的 WFP 方案。", "\nThe old firewall scheme is still in use. Turn Protection off and on again to move to the new WFP scheme.");
            }
            else if (l.WatchdogFailed)
            {
                v.Severity = Severity.Info;
                v.Advice += L.T("\n自愈任务上次运行出错，详情见诊断包。", "\nThe watchdog's last run hit an error; the diagnostics have the details.");
            }
            else if (WatchdogStale(l))
            {
                v.Severity = Severity.Info;
                v.Advice += L.T("\n自愈任务已超过 ", "\nThe watchdog has not run for more than ") + WatchdogStaleMinutes + L.T(" 分钟未运行，请先运行普通验收；如需重新部署，关闭后重新开启「断网保护」即可。", " minutes: run the acceptance first. To set it up again, turn Protection off and on again.");
            }
            if (l.HelpersOutdated && l.KillSwitchReadError == null)
            {
                v.Severity = Severity.Info;
                v.UpdateHelpers = true;
                v.Advice += L.T("\n自愈任务仍在使用旧版本的脚本（更新 ExitLock 不会替换这些脚本），请点击「更新自愈任务」，将弹出管理员确认。", "\nThe watchdog still runs the scripts of an older version (updating ExitLock does not replace them): click Update the watchdog; Windows asks for administrator approval.");
            }
            string others = OthersAdvice(l, "");
            if (others != null)
            {
                v.Severity = Severity.Info;
                v.Advice += "\n" + others;
            }
            List<string> missing = l.MissingDirectApps;
            if (missing.Count > 0)
            {
                v.Severity = Severity.Info;
                v.Advice += "\n" + MissingDirectText(missing);
            }
            if (l.Folder != null && l.Folder.Writers.Count > 0)
            {
                v.Severity = Severity.Info;
                v.Advice += "\n" + FolderText(l.Folder);
            }
            if (gatePending != null && held != null && held.Count > 0)
            {
                // AI 闸门 closed: the services wait on a new exit IP; the rest of the advice stays under it.
                string cc = x != null && x.Overseas != null && x.Overseas.Ip == gatePending ? x.Overseas.Country : "";
                string names = AiService.Names(held);
                v.Severity = Severity.Warn;
                v.Gated = new List<AiService>(held);
                v.Headline = held.Count == 1
                    ? L.T(names + " 已暂停：出口 IP 待确认", names + " waits: confirm the exit IP")
                    : L.T("AI 服务已暂停：出口 IP 待确认", "AI services wait: confirm the exit IP");
                string rest = v.Advice.Contains("\n") ? v.Advice.Substring(v.Advice.IndexOf('\n')) : "";
                v.Advice = L.T("海外出口 IP 已变为 ", "The overseas exit IP is now ") + gatePending + (cc.Length > 0 ? L.T("（" + cc + "）", " (" + cc + ")") : "") +
                           L.T("，确认之前 " + names + " 的连接被拒绝，其他网站不受影响。\n请核对下方的 IP 类型和评分，无误后点击「确认使用此 IP」。",
                               ". Until it is confirmed, " + names + (held.Count == 1 ? "'s" : "") + " connections are refused; other sites carry on.\nCheck the IP's type and scores below, then click Use this IP.") + rest;
            }
            else if (gateMissing != null && gateMissing.Count > 0)
            {
                string names = AiService.Names(gateMissing);
                v.Severity = Severity.Info;
                v.Advice += L.T("\n「出口 IP 变化后暂停」尚未对 " + names + " 生效：打开「管理节点」，点击「保存并生效」即可添加所需的策略组。",
                                "\nPausing " + names + " when the exit IP changes is not in effect yet: open Nodes and click Save and apply to add the groups it needs.");
            }
            return v;
        }

        /// <summary>
        /// Another proxy client runs, or the system proxy points away from Clash Verge: with protection on,
        /// that client's own traffic is blocked, and its TUN or system proxy takes other programs' traffic
        /// with it, so they lose the network (or, before protection, it fights Clash Verge's TUN). Null when
        /// neither; else the advice, after <paramref name="lead"/>.
        /// </summary>
        public static string OthersAdvice(LocalState l, string lead)
        {
            string conflict = CoreConflictText(l);
            string others = OtherClientsAdvice(l, lead);
            if (conflict == null) return others;
            return lead + conflict + (others == null ? "" : "\n" + others.Substring(lead.Length));
        }

        /// <summary>
        /// A network that wants a web sign-in first (campus, hotel): its login page is reached
        /// directly, which the filters refuse (DNS outside the TUN too, on purpose), so the proxy
        /// never connects. Said where the proxy is down, as it cannot be told apart from here.
        /// </summary>
        static string CaptivePortalHint()
        {
            return L.T("如在校园网、酒店等需要网页登录的网络：请点击「暂停…」暂停保护几分钟完成登录，或把登录客户端加入「直连程序」。",
                       "On a network that needs a web sign-in first (campus, hotel): click Pause… for a few minutes to sign in, or add its login client to Direct programs.");
        }

        /// <summary>
        /// Clash Verge's core keeps running beside the chosen core (its service or its start at login
        /// starts it), and the two take the virtual adapter from each other: the watchdog stops it, at
        /// most twice in 10 minutes (scripts\killswitch_watchdog.ps1, step 2a). Null when not seen lately.
        /// </summary>
        static string CoreConflictText(LocalState l)
        {
            if (!l.CoreConflict) return null;
            CoreHost host = CoreHost.Current;
            if (host.IsVerge) return null;
            string mine = host.IsBuiltin ? L.T("内置内核", "the built-in core") : L.T(host.Name + " 的内核", host.Name + "'s core");
            return L.T("Clash Verge 的内核在和" + mine + "抢虚拟网卡：请退出 Clash Verge，或关闭它的开机自启。",
                       "Clash Verge's core is fighting " + mine + " for the virtual adapter: quit Clash Verge, or turn off its start at login.");
        }

        static string OtherClientsAdvice(LocalState l, string lead)
        {
            string what = l.OtherClients.Count > 0
                ? string.Join(L.T("、", ", "), l.OtherClients) + L.T(" 正在运行", (l.OtherClients.Count > 1 ? " are" : " is") + " running")
                : l.ForeignProxy != null ? L.T("系统代理指向 ", "The system proxy points to ") + l.ForeignProxy + L.T("（不是代理内核的端口 " + Verge.MixedPort + "）", " (not the proxy core's port " + Verge.MixedPort + ")") : null;
            if (what == null) return null;
            return lead + what + L.T("：此类代理软件的虚拟网卡和系统代理会接管其他程序的流量，而断网保护开启时其自身流量又会被拦截，因此会出现间歇性断网。",
                                     ": such proxy software takes other programs' traffic with its virtual adapter and system proxy, and with protection on its own traffic is blocked, so the network comes and goes.") +
                   (l.OtherClients.Count > 0
                       ? L.T("请右键托盘图标退出此类软件，并在其设置中关闭开机自启（v2rayN：设置 → 参数设置 → 开机启动）。", " Quit it from its tray icon, and turn off its start at login in its settings (v2rayN: Settings → Option settings → Start at login).")
                       : L.T("请在 Windows 设置 → 网络和 Internet → 代理中关闭「使用代理服务器」。", " Turn off Use a proxy server in Windows Settings → Network & internet → Proxy."));
        }

        /// <summary>"断网保护已暂停，16:30 自动恢复", or that it is coming back once the time has passed.</summary>
        public static string PauseHeadline(DateTime until)
        {
            if (until <= DateTime.Now) return L.T("暂停结束，正在恢复断网保护…", "Pause over, turning protection back on…");
            return L.T("断网保护已暂停，" + until.ToString("HH:mm") + " 自动恢复", "Protection paused until " + until.ToString("HH:mm"));
        }

        /// <summary>"还剩 23 分钟" / "1 小时 5 分钟".</summary>
        public static string PauseLeft(DateTime until)
        {
            int min = (int)Math.Ceiling(Math.Max(0, (until - DateTime.Now).TotalMinutes));
            if (min >= 60)
                return L.T("还剩 " + min / 60 + " 小时" + (min % 60 > 0 ? " " + min % 60 + " 分钟" : ""),
                           min / 60 + " h" + (min % 60 > 0 ? " " + min % 60 + " min" : "") + " left");
            return L.T("还剩 " + min + " 分钟", min + " min left");
        }

        /// <summary>The direct programs whose file is gone, and what to do.</summary>
        public static string MissingDirectText(List<string> missing)
        {
            return L.T("直连程序 ", "The direct program ") + string.Join(L.T("、", ", "), missing.Take(3).Select(p => L.T("「", "\"") + Path.GetFileName(p) + L.T("」", "\""))) + (missing.Count > 3 ? L.T(" 等", " etc.") : "") +
                   L.T(" 的文件已不存在（可能更新后位置发生变化），目前无法直连。请在概览的「直连程序」中点击「重新选择」。", " no longer exists (an update may have moved it), so it cannot go direct now. Click Choose again under Direct programs on the overview.");
        }

        /// <summary>Other accounts can change the program folder, and what to do.</summary>
        public static string FolderText(FolderAcl.Result f)
        {
            return L.T("其他账户（", "Other accounts (") + string.Join(L.T("、", ", "), f.Writers.Take(3)) + (f.Writers.Count > 3 ? L.T(" 等", " etc.") : "") + L.T("）也可以修改程序文件夹 ", ") can change the program folder ") + f.Dir +
                   L.T("，而 ExitLock 会以管理员身份运行其中的脚本。请在「设置」中点击「收紧权限」。", ", and ExitLock runs its scripts as administrator. Click Tighten in Settings.");
        }
    }
}
