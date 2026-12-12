using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ExitLock
{
    /// <summary>
    /// The Clash core ExitLock guards: Clash Verge's (the default, no core-host.txt), ExitLock's own
    /// (内置内核, scripts\core_install.ps1) or another client's such as Mihomo Party or FlClash. The
    /// scripts read the same core-host.txt in the guard dir (scripts\corehost.ps1, which documents
    /// the keys); only an elevated script writes it.
    /// </summary>
    sealed class CoreHost
    {
        public enum HostKind { Verge, Builtin, Client }

        public HostKind Kind = HostKind.Verge;
        public string Name = "Clash Verge";
        public string Gui = "", Service = "", Task = "", Tun = "", Config = "", Controller = "", Setup = "";
        public int Port;
        public List<string> Allow = new List<string>(), CoreProcs = new List<string>(), GuiProcs = new List<string>();

        public bool IsVerge { get { return Kind == HostKind.Verge; } }
        public bool IsBuiltin { get { return Kind == HostKind.Builtin; } }
        public bool IsClient { get { return Kind == HostKind.Client; } }

        /// <summary>管理节点 can write and apply the profile: Clash Verge's local one, or the built-in core's.</summary>
        public bool CanEditProfile { get { return !IsClient; } }

        public const string BuiltinDir = @"C:\Program Files\ExitLock\core";
        public const string BuiltinHome = @"C:\ProgramData\ExitLock\core";
        public const string BuiltinExe = "exitlock-mihomo.exe";
        public const string BuiltinTask = "ExitLockCore";
        public const string BuiltinTun = "ExitLock";
        public const int BuiltinControllerPort = 47897;

        public static string FilePath { get { return Path.Combine(Paths.GuardDir, "core-host.txt"); } }

        /// <summary>The core's name as the user sees it: 内置内核 for ExitLock's own.</summary>
        public string Display { get { return IsBuiltin ? L.T("内置内核", "the built-in core") : Name; } }
        /// <summary>The same at the start of a sentence.</summary>
        public string DisplayStart { get { return IsBuiltin ? L.T("内置内核", "The built-in core") : Name; } }

        // ------------------------------------------------------------ reading

        public static CoreHost Verge() { return new CoreHost(); }

        /// <summary>For previews and tests: the host to use instead of the file.</summary>
        public static CoreHost Override;

        static readonly object Lock = new object();
        static CoreHost _cached;
        static DateTime _stamp = DateTime.MinValue, _checked = DateTime.MinValue;

        /// <summary>The host core-host.txt names (read again when the file changes), or Clash Verge.</summary>
        public static CoreHost Current
        {
            get
            {
                if (Override != null) return Override;
                lock (Lock)
                {
                    if (_cached != null && (DateTime.UtcNow - _checked).TotalSeconds < 2) return _cached;
                    _checked = DateTime.UtcNow;
                    DateTime stamp = DateTime.MinValue;
                    try { if (File.Exists(FilePath)) stamp = File.GetLastWriteTimeUtc(FilePath); } catch { }
                    if (_cached != null && stamp == _stamp) return _cached;
                    _stamp = stamp;
                    CoreHost h = null;
                    if (stamp != DateTime.MinValue)
                    {
                        try { h = Parse(File.ReadAllLines(FilePath, Encoding.UTF8)); }
                        catch (Exception e) { App.Log("core-host.txt: " + e.Message); }
                    }
                    _cached = h ?? Verge();
                    return _cached;
                }
            }
        }

        /// <summary>Reads core-host.txt again on the next use (a script just changed it).</summary>
        public static void Refresh()
        {
            lock (Lock) { _cached = null; _stamp = DateTime.MinValue; }
        }

        /// <summary>Previews: the built-in core as core_install.ps1 records it.</summary>
        public static CoreHost SampleBuiltin()
        {
            return Parse(new[]
            {
                "kind=builtin", "name=ExitLock", "task=" + BuiltinTask, "tun=" + BuiltinTun, "port=7897",
                "controller=http:127.0.0.1:" + BuiltinControllerPort, "config=" + Path.Combine(BuiltinHome, "config.yaml"),
                "allow=" + Path.Combine(BuiltinDir, BuiltinExe), "coreproc=" + Path.GetFileNameWithoutExtension(BuiltinExe),
            });
        }

        /// <summary>Previews: Mihomo Party as Find-ClientCore records it.</summary>
        public static CoreHost SampleClient()
        {
            return Parse(new[]
            {
                "kind=client", "name=Mihomo Party", @"gui=C:\Program Files\Mihomo Party\Mihomo Party.exe", "tun=Mihomo", "port=7890",
                @"controller=pipe:MihomoParty\mihomo", @"allow=C:\Program Files\Mihomo Party\resources\sidecar\mihomo.exe",
                "coreproc=mihomo", "guiproc=Mihomo Party",
            });
        }

        /// <summary>core-host.txt's lines as corehost.ps1 reads them; null when they name no other core.</summary>
        public static CoreHost Parse(IEnumerable<string> lines)
        {
            var h = new CoreHost { Name = "" };
            string kind = "";
            foreach (string raw in lines)
            {
                string t = (raw ?? "").Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                int i = t.IndexOf('=');
                if (i < 1) continue;
                string k = t.Substring(0, i).Trim().ToLowerInvariant(), v = t.Substring(i + 1).Trim();
                if (v.Length == 0) continue;
                switch (k)
                {
                    case "kind": kind = v; break;
                    case "name": h.Name = v; break;
                    case "gui": h.Gui = v; break;
                    case "service": h.Service = v; break;
                    case "task": h.Task = v; break;
                    case "tun": h.Tun = v; break;
                    case "config": h.Config = v; break;
                    case "controller": h.Controller = v; break;
                    case "setup": h.Setup = v; break;
                    case "port": int p; if (int.TryParse(v, out p) && p > 0 && p < 65536) h.Port = p; break;
                    case "allow": h.Allow.Add(v); break;
                    case "coreproc": h.CoreProcs.Add(v); break;
                    case "guiproc": h.GuiProcs.Add(v); break;
                }
            }
            if (kind == "builtin") h.Kind = HostKind.Builtin;
            else if (kind == "client") h.Kind = HostKind.Client;
            else return null;
            if (h.Name.Length == 0) h.Name = h.IsBuiltin ? "ExitLock" : "Clash";
            return h;
        }

        /// <summary>The core's config (the client's runtime config, the built-in core's config.yaml); "" when unreadable.</summary>
        public string ConfigText()
        {
            try { return Config.Length > 0 && File.Exists(Config) ? File.ReadAllText(Config, Encoding.UTF8) : ""; }
            catch { return ""; }
        }

        /// <summary>A top-level scalar of a YAML text ("" when absent).</summary>
        public static string YamlTop(string text, string key)
        {
            Match m = Regex.Match(text ?? "", "(?m)^" + Regex.Escape(key) + @":[ \t]*[""']?([^""'\r\n#]*?)[""']?[ \t]*(?:#.*)?\r?$");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        /// <summary>
        /// Where this core's API listens: "pipe:&lt;name&gt;" or "http:&lt;host:port&gt;" (false when unknown),
        /// with its secret from the config.
        /// </summary>
        public bool Endpoint(out string endpoint, out string secret)
        {
            string t = ConfigText();
            secret = YamlTop(t, "secret");
            endpoint = Controller;
            if (endpoint.Length == 0)
            {
                string pipe = YamlTop(t, "external-controller-pipe"), http = YamlTop(t, "external-controller");
                if (pipe.Length > 0) endpoint = "pipe:" + Regex.Replace(pipe, @"^\\\\\.\\pipe\\", "");
                else if (http.Length > 0) endpoint = "http:" + Regex.Replace(Regex.Replace(http, @"^0\.0\.0\.0:", "127.0.0.1:"), "^:", "127.0.0.1:");
            }
            return endpoint.Length > 0;
        }

        /// <summary>The proxy port: core-host.txt's, else the config's mixed-port, else 7897.</summary>
        public int MixedPort
        {
            get
            {
                if (Port > 0) return Port;
                int p;
                if (int.TryParse(YamlTop(ConfigText(), "mixed-port"), out p) && p > 0 && p < 65536) return p;
                return 7897;
            }
        }

        /// <summary>The core runs: one of its processes is there.</summary>
        public bool CoreRunning()
        {
            foreach (string n in CoreProcs)
            {
                try { if (System.Diagnostics.Process.GetProcessesByName(n).Length > 0) return true; } catch { }
            }
            return false;
        }

        /// <summary>The client's window runs (always for the built-in core, which has none).</summary>
        public bool GuiRunning()
        {
            if (GuiProcs.Count == 0) return true;
            foreach (string n in GuiProcs)
            {
                try { if (System.Diagnostics.Process.GetProcessesByName(n).Length > 0) return true; } catch { }
            }
            return false;
        }

        /// <summary>The label of the thing that runs the core: Clash Verge 服务, 内置内核, Mihomo Party 内核 …</summary>
        public string ServiceLabel
        {
            get
            {
                if (IsVerge) return L.T("Clash Verge 服务", "Clash Verge service");
                if (IsBuiltin) return L.T("内置内核", "Built-in core");
                return Name + (Service.Length > 0 ? L.T(" 服务", " service") : L.T(" 内核", " core"));
            }
        }

        /// <summary>A text written for Clash Verge, as it reads for another client: that client's name in place of Clash Verge.</summary>
        public static string For(string text)
        {
            CoreHost h = Current;
            return h.IsClient && text != null ? text.Replace("Clash Verge", h.Name) : text;
        }

        /// <summary>The argument deploy.ps1 -Core gets to keep what is chosen.</summary>
        public const string KeepArg = "keep";

        // ------------------------------------------------------------ other clients on this PC

        /// <summary>A client other than Clash Verge, as far as a non-elevated look can tell.</summary>
        public sealed class Found
        {
            public string Name = "", Core = "";
            public bool Running;
        }

        static readonly string[] CoreNames = { "mihomo", "mihomo-alpha", "mihomo-meta", "clash", "clash-meta", "clash-rs", "FlClashCore" };
        static readonly string[][] Guis =
        {
            new[] { "Mihomo Party", "Mihomo Party", "mihomo-party" },
            new[] { "Clash Party", "Clash Party", "clash-party" },
            new[] { "FlClash", "FlClash" },
            new[] { "Clash Nyanpasu", "Clash Nyanpasu", "clash-nyanpasu" },
        };

        /// <summary>A process of a Clash client other than Clash Verge (Mihomo Party, FlClash, Clash Nyanpasu, their cores and helpers).</summary>
        public static bool IsClientProcess(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.StartsWith("clash-verge", StringComparison.Ordinal) || n.StartsWith("verge-mihomo", StringComparison.Ordinal)) return false;
            return n.Contains("mihomo") || n.Contains("clash") || n.Contains("nyanpasu") || n.Contains("party");
        }

        /// <summary>
        /// The other client running now (its window or a core of the names corehost.ps1 knows), or
        /// null. The elevated deploy finds the exact programs (Find-ClientCore).
        /// </summary>
        public static Found FindClient()
        {
            try
            {
                foreach (string[] g in Guis)
                    for (int i = 1; i < g.Length; i++)
                        if (System.Diagnostics.Process.GetProcessesByName(g[i]).Length > 0)
                            return new Found { Name = g[0], Running = true, Core = CoreNames.FirstOrDefault(c => System.Diagnostics.Process.GetProcessesByName(c).Length > 0) ?? "" };
                foreach (string c in CoreNames)
                    if (System.Diagnostics.Process.GetProcessesByName(c).Length > 0)
                        return new Found { Name = "Clash (" + c + ".exe)", Core = c, Running = true };
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------ the built-in core

        public static string BuiltinProfilePath { get { return Path.Combine(BuiltinHome, "profile.yaml"); } }
        public static string BuiltinConfigPath { get { return Path.Combine(BuiltinHome, "config.yaml"); } }

        /// <summary>The core next to ExitLock.exe (core\exitlock-mihomo.exe in the release zip), or null.</summary>
        public static string BundledCore()
        {
            // Windows on ARM: the arm64 build (core\arm64\); an x64 core would run emulated, but its TUN driver would not load.
            string sub = CoreCheck.Arm64 ? Path.Combine("core", "arm64") : "core";
            foreach (string dir in new[] { Paths.ExeDir, Paths.RootDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string p = Path.Combine(dir, sub, BuiltinExe);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        /// <summary>The installed built-in core's program (null when not installed).</summary>
        public static string InstalledCore()
        {
            string p = Path.Combine(BuiltinDir, BuiltinExe);
            return File.Exists(p) ? p : null;
        }

        /// <summary>A core's version (from -v: "Mihomo Meta v1.19.33 windows amd64 ..."): "v1.19.33", or "".</summary>
        public static string CoreVersion(string exe)
        {
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "";
            string key;
            try { key = Path.GetFullPath(exe).ToLowerInvariant() + "|" + File.GetLastWriteTimeUtc(exe).Ticks; } catch { return ""; }
            lock (Versions)
            {
                string known;
                if (Versions.TryGetValue(key, out known)) return known;
            }
            string v = ReadVersion(exe);
            lock (Versions) Versions[key] = v;
            return v;
        }

        static readonly Dictionary<string, string> Versions = new Dictionary<string, string>();

        static string ReadVersion(string exe)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, "-v") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    Match m = Regex.Match(o, @"\bv\d+\.\d+\.\d+\S*");
                    return m.Success ? m.Value : "";
                }
            }
            catch { return ""; }
        }

        static readonly HashSet<string> BuiltinKeys = new HashSet<string>
        {
            "mixed-port", "port", "socks-port", "redir-port", "tproxy-port", "allow-lan", "bind-address", "external-controller",
            "external-controller-pipe", "external-controller-unix", "external-controller-tls", "external-controller-cors",
            "external-ui", "external-ui-url", "external-ui-name", "secret", "profile", "geox-url", "geo-auto-update",
            "geo-update-interval", "geodata-mode", "geodata-loader", "unified-delay",
        };

        /// <summary>
        /// The built-in core's config: the profile (as 管理节点 writes it) with what the core needs on its
        /// own over it: the proxy port, its API on 127.0.0.1 with a secret, the chosen nodes kept across
        /// restarts, geo databases from a mirror reachable in China (updated weekly), and its own TUN adapter's name.
        /// Two speed defaults unless the profile sets them itself: tcp-concurrent (see <see cref="WithTcpConcurrent"/>)
        /// and the TUN's mtu 1500 (mihomo's own default is 9000; Clash Verge uses 1500 too: packets the
        /// adapter takes in fit the real network's, instead of being split or dropped on the way).
        /// </summary>
        const string ComposedHeader = "# ExitLock built-in core:";

        public static string ComposeBuiltin(string profile, string secret, int port)
        {
            var blocks = new List<KeyValuePair<string, List<string>>>();
            var cur = new KeyValuePair<string, List<string>>("", new List<string>());
            blocks.Add(cur);
            foreach (string line in (profile ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                if (line.StartsWith(ComposedHeader, StringComparison.Ordinal) || line.StartsWith(Legacy.ComposedHeader, StringComparison.Ordinal)) continue; // composed before
                Match m = Regex.Match(line, @"^([A-Za-z0-9_-]+):");
                if (m.Success)
                {
                    cur = new KeyValuePair<string, List<string>>(m.Groups[1].Value, new List<string>());
                    blocks.Add(cur);
                }
                cur.Value.Add(line);
            }
            var sb = new StringBuilder();
            sb.Append(ComposedHeader).Append(" written by ExitLock from profile.yaml (管理节点). Edit the nodes there.\n");
            // the profile's own lines before its first key (its comments), then what the core needs
            foreach (string l in blocks[0].Value) sb.Append(l).Append('\n');
            sb.Append("mixed-port: ").Append(port).Append('\n');
            sb.Append("allow-lan: false\n");
            sb.Append("external-controller: 127.0.0.1:").Append(BuiltinControllerPort).Append('\n');
            sb.Append("secret: '").Append(secret).Append("'\n");
            sb.Append("unified-delay: true\n");
            // the profile's own tcp-concurrent, here so a composed config composes to itself; else on
            KeyValuePair<string, List<string>> tcp = blocks.Skip(1).FirstOrDefault(b => b.Key == "tcp-concurrent");
            if (tcp.Value != null) foreach (string l in tcp.Value) sb.Append(l).Append('\n');
            else sb.Append("tcp-concurrent: true\n");
            // Not store-fake-ip: see WithoutStoredFakeIp.
            sb.Append("profile:\n  store-selected: true\n");
            sb.Append("geodata-mode: false\n");
            // weekly, so GEOSITE,cn / geolocation-!cn keep up with the lists (the core itself is let through the kill switch)
            sb.Append("geo-auto-update: true\n");
            sb.Append("geo-update-interval: 168\n");
            sb.Append("geox-url:\n");
            sb.Append("  geoip: https://cdn.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geoip.dat\n");
            sb.Append("  geosite: https://cdn.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geosite.dat\n");
            sb.Append("  mmdb: https://cdn.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/country.mmdb\n");
            sb.Append("  asn: https://cdn.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/GeoLite2-ASN.mmdb\n");
            bool tun = false;
            foreach (KeyValuePair<string, List<string>> b in blocks.Skip(1))
            {
                if (BuiltinKeys.Contains(b.Key) || b.Key == "tcp-concurrent") continue;
                if (b.Key == "tun")
                {
                    tun = true;
                    sb.Append(b.Value[0]).Append('\n');
                    sb.Append("  device: ").Append(BuiltinTun).Append('\n');
                    // a user's own mtu stays (where it is)
                    if (!b.Value.Skip(1).Any(l => Regex.IsMatch(l, @"^\s+mtu\s*:"))) sb.Append("  mtu: 1500\n");
                    foreach (string l in b.Value.Skip(1)) if (!Regex.IsMatch(l, @"^\s+device:")) sb.Append(l).Append('\n');
                    continue;
                }
                foreach (string l in b.Value) sb.Append(l).Append('\n');
            }
            if (!tun)
                sb.Append("tun:\n  device: ").Append(BuiltinTun).Append("\n  mtu: 1500\n  enable: true\n  stack: mixed\n  auto-route: true\n  strict-route: true\n  auto-detect-interface: true\n  dns-hijack:\n    - any:53\n");
            return Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n");
        }

        /// <summary>
        /// A composed config without profile.store-fake-ip (0.13.0 and earlier wrote it). With it, mihomo
        /// writes each new name's fake-ip to cache.db and waits for the disk while it holds the fake-ip
        /// pool's lock, so every DNS answer queues behind those writes: 30 new names at once took up to
        /// 0.7 s here, against 22 ms without it. Clash Verge does not set it either. Other text is unchanged.
        /// </summary>
        public static string WithoutStoredFakeIp(string config)
        {
            if (config == null || !(config.StartsWith(ComposedHeader, StringComparison.Ordinal) || config.StartsWith(Legacy.ComposedHeader, StringComparison.Ordinal)))
                return config;
            return Regex.Replace(config, @"(?m)^  store-fake-ip: true\r?\n", "");
        }

        /// <summary>
        /// A composed config with tcp-concurrent: true after unified-delay, where <see cref="ComposeBuiltin"/>
        /// puts it, when it has no tcp-concurrent of its own (configs composed by earlier versions have none). The core then
        /// dials every address a name resolves to at once and keeps the first that connects, instead of one
        /// after another, each waiting for the last to time out. Other text is unchanged; a config not
        /// composed by ExitLock, or without that unified-delay line, is returned as it is.
        /// </summary>
        public static string WithTcpConcurrent(string config)
        {
            if (config == null || !(config.StartsWith(ComposedHeader, StringComparison.Ordinal) || config.StartsWith(Legacy.ComposedHeader, StringComparison.Ordinal)))
                return config;
            if (Regex.IsMatch(config, @"(?m)^tcp-concurrent\s*:")) return config;
            return new Regex(@"(?m)^(unified-delay: true(\r?\n))").Replace(config, "${1}tcp-concurrent: true${2}", 1);
        }

        /// <summary>
        /// At start: takes store-fake-ip out of the built-in core's config (see <see cref="WithoutStoredFakeIp"/>),
        /// adds tcp-concurrent to it (see <see cref="WithTcpConcurrent"/>), and has the core load it. The TUN,
        /// the kill switch and the chosen nodes stay as they are. Not the TUN's mtu: on a reload the core
        /// makes its TUN adapter anew when the tun section changed, which would cut every connection at
        /// an arbitrary start (after an update too), and any later reload (ResidentialHttp) would do the
        /// same if it were only written here. The mtu comes with the next composition instead (管理节点 →
        /// 保存并生效, turning protection on), which the user starts.
        /// </summary>
        public static void DropStoredFakeIp()
        {
            try
            {
                if (!Current.IsBuiltin || !File.Exists(BuiltinConfigPath)) return;
                bool fakeIp, tcp;
                lock (ConfigGate)
                {
                    string text = File.ReadAllText(BuiltinConfigPath, Encoding.UTF8);
                    string noFakeIp = WithoutStoredFakeIp(text);
                    string fixedText = WithTcpConcurrent(noFakeIp);
                    fakeIp = noFakeIp != text;
                    tcp = fixedText != noFakeIp;
                    if (fixedText == text) return;
                    string tmp = BuiltinConfigPath + ".new";
                    File.WriteAllText(tmp, fixedText, new UTF8Encoding(false));
                    File.Replace(tmp, BuiltinConfigPath, null);
                }
                string err = ExitLock.Verge.ReloadConfig(BuiltinConfigPath);
                App.Log("built-in core: " + (fakeIp ? "store-fake-ip taken out of its config" : "") + (fakeIp && tcp ? ", " : "") +
                        (tcp ? "tcp-concurrent added to its config" : "") + (err == null ? ", reloaded" : "; reload: " + err));
            }
            catch (Exception e) { App.Log("built-in core: config not updated at start: " + e.Message); }
        }

        /// <summary>
        /// After 管理节点 wrote the profile: Clash Verge restarts to load it (<paramref name="whileStopped"/>
        /// runs while it is down), the built-in core reloads its config. Another client's profile is
        /// not ExitLock's to change. Returns an error, or null.
        /// </summary>
        public static string ApplyProfile(string profilePath, Action whileStopped, Action<string> progress)
        {
            CoreHost h = Current;
            if (h.IsVerge) return ExitLock.Verge.Restart(whileStopped, progress);
            if (h.IsBuiltin) return ApplyBuiltin(profilePath, progress);
            return L.T("节点请在 ", "Change the nodes in ") + h.Name + L.T(" 中修改。", " itself.");
        }

        /// <summary>A new API secret (32 hex digits).</summary>
        public static string NewSecret()
        {
            var b = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return string.Concat(b.Select(x => x.ToString("x2")));
        }

        /// <summary>The built-in core's API secret: the one in its config now, else a new one.</summary>
        public static string BuiltinSecret()
        {
            string s = "";
            try { if (File.Exists(BuiltinConfigPath)) s = YamlTop(File.ReadAllText(BuiltinConfigPath, Encoding.UTF8), "secret"); } catch { }
            return s.Length >= 16 ? s : NewSecret();
        }

        /// <summary>
        /// Writes the built-in core's config from <paramref name="profilePath"/> and has the running core load
        /// it (PUT /configs, no restart: the TUN and the kill switch stay as they are). Returns an error, or null.
        /// </summary>
        public static string ApplyBuiltin(string profilePath, Action<string> progress = null)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(profilePath);
                string profile = new UTF8Encoding(false).GetString(bytes).TrimStart('﻿');
                string text = ComposeBuiltin(profile, BuiltinSecret(), Current.MixedPort);
                // the residentials HTTP was confirmed for (ResidentialHttp)
                text = ResidentialHttp.Apply(text, new ProfileEditor(profilePath, bytes), ResidentialHttp.Confirmed());
                lock (ConfigGate)
                {
                    if (!string.Equals(Path.GetFullPath(profilePath), Path.GetFullPath(BuiltinProfilePath), StringComparison.OrdinalIgnoreCase))
                        File.Copy(profilePath, BuiltinProfilePath, true);
                    string tmp = BuiltinConfigPath + ".new";
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    if (File.Exists(BuiltinConfigPath)) File.Replace(tmp, BuiltinConfigPath, null);
                    else File.Move(tmp, BuiltinConfigPath);
                }
            }
            catch (Exception e) { return L.T("无法写入内置内核的配置：", "Could not write the built-in core's config: ") + e.Message; }
            if (progress != null) progress(L.T("正在让内置内核加载新配置…", "Having the built-in core load the new config…"));
            string err = ExitLock.Verge.ReloadConfig(BuiltinConfigPath);
            // a residential added or changed here is tried at once, not at the next start
            if (err == null) System.Threading.ThreadPool.QueueUserWorkItem(_ => ResidentialHttp.Check(1));
            return err;
        }

        /// <summary>Held while the built-in core's config is read and written in place.</summary>
        internal static readonly object ConfigGate = new object();
    }
}
