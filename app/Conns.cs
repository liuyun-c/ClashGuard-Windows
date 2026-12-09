using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ClashGuard
{
    /// <summary>One open connection of the Clash core (GET /connections).</summary>
    sealed class Conn
    {
        /// <summary><see cref="Process"/> of the connections the core makes itself (its Inner inbound): health checks, rule downloads, the hop to the residential.</summary>
        public const string CoreProcess = ":core";

        public string Id = "", Process = "", Host = "", DestIp = "", Network = "", Inbound = "", Rule = "", RulePayload = "", SourceIp = "", SourcePort = "";
        public int Port;
        /// <summary>As the core gives them: the node that carries it first, the rule's target last.</summary>
        public List<string> Chains = new List<string>();
        public long Up, Down;

        public string Target { get { return Host.Length > 0 ? Host : DestIp; } }
        public string Node { get { return Chains.Count > 0 ? Chains[0] : ""; } }
    }

    /// <summary>Where a connection goes, for people.</summary>
    enum ConnWay { Proxy, Direct, Reject, ClaudeOff }

    /// <summary>The core's connections at one moment.</summary>
    sealed class ConnSnapshot
    {
        public DateTime Time;
        public List<Conn> List = new List<Conn>();
        /// <summary>The profile's overseas exit group (the Claude rules' target), or null when unknown.</summary>
        public string ExitGroup;
        /// <summary>Why there is no list, or null.</summary>
        public string Error;
    }

    /// <summary>What 查询网址 found: the rule and the chain one connection to the address got.</summary>
    sealed class TraceResult
    {
        public string Host = "", Error;
        public int Port;
        public Conn Conn;
        public string ExitGroup;
    }

    /// <summary>
    /// The program behind a connection the core lists without one. Clash Verge's core looks the
    /// program up only when a rule needs it (find-process-mode strict), and ClashGuard's profile
    /// has no program rules; so this does what it would: the connection's source address and port
    /// are a socket of that program in Windows' TCP or UDP table (on the TUN address, or 127.0.0.1
    /// for the proxy port).
    /// </summary>
    static class Owners
    {
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1;

        delegate uint TableFn(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        /// <summary>Reads one table: rows of <paramref name="rowSize"/> bytes after a 4-byte count (4-byte aligned).</summary>
        static void Read(TableFn fn, int af, int cls, int rowSize, Action<IntPtr> row)
        {
            int size = 0;
            fn(IntPtr.Zero, ref size, false, af, cls, 0);
            for (int attempt = 0; attempt < 3 && size > 0; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint r = fn(buf, ref size, false, af, cls, 0);
                    if (r == 122) continue; // ERROR_INSUFFICIENT_BUFFER: it grew meanwhile
                    if (r != 0) return;
                    int n = Marshal.ReadInt32(buf);
                    for (int i = 0; i < n; i++) row(new IntPtr(buf.ToInt64() + 4 + (long)i * rowSize));
                    return;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }

        static int Port(IntPtr p, int offset)
        {
            uint v = (uint)Marshal.ReadInt32(p, offset);
            return (int)(((v & 0xFF) << 8) | ((v >> 8) & 0xFF));
        }

        static string V4(IntPtr p, int offset)
        {
            var b = new byte[4];
            Marshal.Copy(new IntPtr(p.ToInt64() + offset), b, 0, 4);
            return new IPAddress(b).ToString();
        }

        static string V6(IntPtr p, int offset)
        {
            var b = new byte[16];
            Marshal.Copy(new IntPtr(p.ToInt64() + offset), b, 0, 16);
            return new IPAddress(b).ToString();
        }

        public static void Fill(List<Conn> list)
        {
            // "tcp|address|port" -> pid; UDP sockets are often bound to any address: "udp||port" too
            var owner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Read(GetExtendedTcpTable, AF_INET, TCP_TABLE_OWNER_PID_ALL, 24, r => owner["tcp|" + V4(r, 4) + "|" + Port(r, 8)] = Marshal.ReadInt32(r, 20));
            Read(GetExtendedTcpTable, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 56, r => owner["tcp|" + V6(r, 0) + "|" + Port(r, 20)] = Marshal.ReadInt32(r, 52));
            Read(GetExtendedUdpTable, AF_INET, UDP_TABLE_OWNER_PID, 12, r =>
            {
                string a = V4(r, 0);
                int port = Port(r, 4), pid = Marshal.ReadInt32(r, 8);
                owner["udp|" + (a == "0.0.0.0" ? "" : a) + "|" + port] = pid;
            });
            Dictionary<int, string> names = null;
            foreach (Conn c in list)
            {
                if (c.Process.Length > 0 || c.SourcePort.Length == 0) continue;
                string net = c.Network == "udp" ? "udp" : "tcp";
                int pid;
                if (!owner.TryGetValue(net + "|" + c.SourceIp + "|" + c.SourcePort, out pid) &&
                    !(net == "udp" && owner.TryGetValue("udp||" + c.SourcePort, out pid))) continue;
                if (pid <= 0) continue;
                if (names == null)
                {
                    names = new Dictionary<int, string>();
                    foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses())
                        using (p)
                        {
                            try { names[p.Id] = p.Id == 4 ? "System" : p.ProcessName + ".exe"; }
                            catch { }
                        }
                }
                string name;
                if (names.TryGetValue(pid, out name)) c.Process = name;
            }
        }
    }

    /// <summary>
    /// 连接: the Clash core's open connections, and where an address goes. Read through Clash
    /// Verge's controller; nothing here changes a selection.
    /// </summary>
    static class Conns
    {
        /// <summary>The domains of the profile's Claude rules (the top of its rules: always the overseas exit).</summary>
        public static readonly string[] ClaudeDomains = { "claude.ai", "claude.com", "anthropic.com", "claudeusercontent.com", "claudemcpclient.com" };

        /// <summary>Previews: this instead of the running core's connections.</summary>
        public static ConnSnapshot Preview;

        public static bool IsClaude(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string h = host.TrimEnd('.').ToLowerInvariant();
            return ClaudeDomains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal));
        }

        /// <summary>
        /// Where <paramref name="c"/> goes. A Claude connection that does not pass the overseas exit group (or
        /// goes direct) is <see cref="ConnWay.ClaudeOff"/>; one the rules reject is not a leak.
        /// </summary>
        public static ConnWay Way(Conn c, string exitGroup)
        {
            if (c.Node.StartsWith("REJECT", StringComparison.Ordinal)) return ConnWay.Reject;
            bool claude = IsClaude(c.Host);
            if (c.Node == "DIRECT") return claude ? ConnWay.ClaudeOff : ConnWay.Direct;
            if (claude && !string.IsNullOrEmpty(exitGroup) && !c.Chains.Contains(exitGroup)) return ConnWay.ClaudeOff;
            return ConnWay.Proxy;
        }

        /// <summary>The rule as the core names it, with its value: DomainSuffix,claude.ai.</summary>
        public static string RuleText(Conn c)
        {
            if (c.Rule.Length == 0) return "—";
            return c.RulePayload.Length > 0 ? c.Rule + "," + c.RulePayload : c.Rule;
        }

        /// <summary>The chain from the rule's target to the node: Overseas → US-Residential.</summary>
        public static string ChainText(Conn c)
        {
            return c.Chains.Count == 0 ? "—" : string.Join(" → ", Enumerable.Reverse(c.Chains));
        }

        /// <summary>12.3 MB</summary>
        public static string Bytes(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString(n < 10 * 1024 ? "0.0" : "0", CultureInfo.InvariantCulture) + " KB";
            if (n < 1024L * 1024 * 1024) return (n / 1048576.0).ToString(n < 10L * 1048576 ? "0.0" : "0", CultureInfo.InvariantCulture) + " MB";
            return (n / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        }

        /// <summary>The core's connections now. Never throws: a failure is in <see cref="ConnSnapshot.Error"/>.</summary>
        public static ConnSnapshot Snapshot()
        {
            if (Preview != null) return Preview;
            var s = new ConnSnapshot { Time = DateTime.Now };
            try
            {
                s.ExitGroup = ExitGroup();
                object[] raw = Verge.Connections();
                if (raw == null)
                {
                    s.Error = L.T("无法读取连接：Clash Verge 未运行，或其内核未启动。", "Cannot read the connections: Clash Verge is not running, or its core has not started.");
                    return s;
                }
                foreach (object o in raw)
                {
                    Conn c = Parse(o as Dictionary<string, object>);
                    if (c != null) s.List.Add(c);
                }
                if (s.List.Any(c => c.Process.Length == 0))
                {
                    try { Owners.Fill(s.List); }
                    catch (Exception e) { App.Log("connections owners: " + e.GetType().Name + ": " + e.Message); }
                }
            }
            catch (Exception e)
            {
                App.Log("connections: " + e.GetType().Name + ": " + e.Message);
                s.Error = L.T("读取连接失败：", "Reading the connections failed: ") + e.Message;
            }
            return s;
        }

        static Conn Parse(Dictionary<string, object> j)
        {
            if (j == null) return null;
            var m = Obj(j, "metadata");
            var c = new Conn
            {
                Id = Str(j, "id"), Rule = Str(j, "rule"), RulePayload = Str(j, "rulePayload"),
                Up = Num(j, "upload"), Down = Num(j, "download"),
            };
            object chains;
            if (j.TryGetValue("chains", out chains) && chains is object[])
                c.Chains = ((object[])chains).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList();
            if (m != null)
            {
                c.Process = Str(m, "process");
                if (c.Process.Length == 0)
                {
                    string path = Str(m, "processPath");
                    c.Process = path.Length > 0 ? Path.GetFileName(path) : "";
                }
                c.Host = Str(m, "host");
                if (c.Host.Length == 0) c.Host = Str(m, "sniffHost");
                c.DestIp = Str(m, "destinationIP");
                c.Network = Str(m, "network");
                c.Inbound = Str(m, "type");
                if (c.Process.Length == 0 && c.Inbound == "Inner") c.Process = Conn.CoreProcess;
                c.SourceIp = Str(m, "sourceIP");
                c.SourcePort = Str(m, "sourcePort");
                int port;
                if (int.TryParse(Str(m, "destinationPort"), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)) c.Port = port;
            }
            return c;
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> j, string key)
        {
            object v;
            return j.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        static string Str(Dictionary<string, object> j, string key)
        {
            object v;
            return j.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture).Trim() : "";
        }

        static long Num(Dictionary<string, object> j, string key)
        {
            object v;
            if (!j.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        static readonly object ExitLock = new object();
        static string _exitKey, _exitGroup;

        /// <summary>The current profile's overseas exit group, read again only when the profile changed; null when unknown.</summary>
        static string ExitGroup()
        {
            string err;
            string path = ProfileEditor.CurrentProfilePath(out err);
            if (path == null || !File.Exists(path)) return null;
            string key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
            lock (ExitLock)
            {
                if (key == _exitKey) return _exitGroup;
                ProfileEditor ed = ProfileEditor.Load(path);
                _exitGroup = ed.Problem == null && !string.IsNullOrEmpty(ed.ExitGroup) ? ed.ExitGroup : null;
                _exitKey = key;
                return _exitGroup;
            }
        }

        /// <summary>
        /// Where <paramref name="input"/> (a host or an http/https address) goes: opens one connection to it
        /// through Clash Verge's proxy port (HTTP CONNECT) and reads the rule and chain the core gave that
        /// connection. Sends nothing past the CONNECT. Never throws.
        /// </summary>
        public static TraceResult Trace(string input)
        {
            var r = new TraceResult();
            string s = (input ?? "").Trim();
            if (s.Length == 0) { r.Error = L.T("请输入网址或域名。", "Enter an address or a domain."); return r; }
            if (s.IndexOf("://", StringComparison.Ordinal) < 0) s = "https://" + s;
            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u) || string.IsNullOrEmpty(u.DnsSafeHost) || (u.Scheme != "http" && u.Scheme != "https"))
            {
                r.Error = L.T("网址无效。", "Not a valid address.");
                return r;
            }
            r.Host = u.DnsSafeHost;
            r.Port = u.Port;
            if (Preview != null)
            {
                r.ExitGroup = Preview.ExitGroup;
                r.Conn = Preview.List.FirstOrDefault(c => string.Equals(c.Host, r.Host, StringComparison.OrdinalIgnoreCase)) ?? Preview.List.FirstOrDefault();
                return r;
            }
            try
            {
                r.ExitGroup = ExitGroup();
                string hp = (u.HostNameType == UriHostNameType.IPv6 ? "[" + u.DnsSafeHost + "]" : u.IdnHost) + ":" + u.Port;
                using (var tcp = new TcpClient(AddressFamily.InterNetwork))
                {
                    int proxyPort = Verge.MixedPort;
                    if (!tcp.ConnectAsync(IPAddress.Loopback, proxyPort).Wait(3000))
                    {
                        r.Error = L.T("无法连接 Clash Verge 的代理端口 " + proxyPort + "。", "Cannot reach Clash Verge's proxy port " + proxyPort + ".");
                        return r;
                    }
                    string local = ((IPEndPoint)tcp.Client.LocalEndPoint).Port.ToString(CultureInfo.InvariantCulture);
                    NetworkStream ns = tcp.GetStream();
                    ns.ReadTimeout = 15000;
                    byte[] req = Encoding.ASCII.GetBytes("CONNECT " + hp + " HTTP/1.1\r\nHost: " + hp + "\r\n\r\n");
                    ns.Write(req, 0, req.Length);
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (head.Length < 8192)
                    {
                        if (ns.Read(one, 0, 1) <= 0) break;
                        head.Append((char)one[0]);
                        if (head.Length >= 4 && head[head.Length - 1] == '\n' && head.ToString(head.Length - 4, 4) == "\r\n\r\n") break;
                    }
                    string status = head.ToString();
                    int sp = status.IndexOf(' ');
                    string code = sp > 0 && status.Length >= sp + 4 ? status.Substring(sp + 1, 3) : "";
                    // The core answers 200 before it dials, and lists the connection once the outbound is up
                    // (through the jump and the residential: a few seconds).
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; r.Conn == null; i++)
                    {
                        if (i > 0) Thread.Sleep(300);
                        object[] raw = Verge.Connections();
                        if (raw == null) break;
                        r.Conn = raw.Select(o => Parse(o as Dictionary<string, object>))
                                    .FirstOrDefault(c => c != null && c.SourcePort == local && c.Port == u.Port);
                        if (code != "200" || waited.ElapsedMilliseconds > 12000) break;
                        // closed by the core: the dial failed
                        if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Client.Available == 0) { code = "closed"; break; }
                    }
                    if (r.Conn == null)
                        r.Error = code == "200"
                            ? L.T("12 秒内未连通：目标无法访问，或所经节点不可用。", "Not through within 12 seconds: the site is unreachable or the node is down.")
                            : code == "closed"
                            ? L.T("Clash 未能连接到该网址：目标无法访问，或所经节点不可用。", "Clash could not connect to it: the site is unreachable or the node is down.")
                            : code.Length > 0
                                ? L.T("Clash 未能连接到该网址（HTTP " + code + "）：目标无法访问，或所经节点不可用。", "Clash could not connect to it (HTTP " + code + "): the site is unreachable or the node is down.")
                                : L.T("Clash 未响应。", "Clash did not answer.");
                }
            }
            catch (Exception e)
            {
                Exception x = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                r.Error = x is IOException
                    ? L.T("连接超时：目标无法访问，或所经节点不可用。", "Timed out: the site is unreachable or the node is down.")
                    : L.T("查询失败：", "The check failed: ") + x.Message;
            }
            return r;
        }
    }
}
