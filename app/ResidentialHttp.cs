using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ExitLock
{
    /// <summary>
    /// 住宅握手: mihomo's SOCKS5 client asks the residential three times in turn (greeting, password,
    /// target), each a round trip through the jump; HTTP CONNECT asks once, password and target
    /// together. Measured here: SOCKS5 was through after 1.4-4.3 s, HTTP after 0.6-0.7 s, so a new
    /// connection through the residential had TLS done at 1.0-1.2 s instead of 2.1-4.7 s. Many
    /// residential servers take both on the same port. Each residential of the built-in core's profile
    /// is tried both ways through the core (the way the core itself reaches it); where HTTP works and
    /// a site sees the same exit IP as through SOCKS5, the core's config has the node as type http.
    /// profile.yaml keeps socks5, so 管理节点 is unchanged. The results are kept in
    /// residential-http.txt by a hash of server, port and account, and tried again at each start: a
    /// server that stops taking HTTP goes back to SOCKS5.
    /// </summary>
    static class ResidentialHttp
    {
        static string RecordPath { get { return Path.Combine(CoreHost.BuiltinHome, "residential-http.txt"); } }
        // a site that answers with the IP it sees, and nothing else
        const string IpHost = "api.ipify.org";
        const int Tries = 2;

        sealed class Rec
        {
            public string Key = "", Where = "";
            public bool Http;
            public DateTime When;
        }

        public sealed class Outcome
        {
            /// <summary>SOCKS5 worked each time with one exit IP, so the HTTP result counts.</summary>
            public bool Conclusive;
            /// <summary>HTTP CONNECT worked each time, with that same exit IP.</summary>
            public bool Http;
            /// <summary>From asking the residential to its yes (medians); -1 when it never said yes.</summary>
            public long SocksMs = -1, HttpMs = -1;
            public string Note = "";
        }

        /// <summary>A residential's record key: a hash of server, port and account (no secret in the file).</summary>
        public static string Key(string server, int port, string user, string pass)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes((server ?? "").Trim().ToLowerInvariant() + "\n" + port.ToString(CultureInfo.InvariantCulture) + "\n" + (user ?? "") + "\n" + (pass ?? "")));
                return string.Concat(h.Take(12).Select(b => b.ToString("x2")));
            }
        }

        static string Key(YamlItem x) { return Key(x.Get("server"), x.Port, x.Get("username"), x.Get("password")); }

        /// <summary>A SOCKS5 residential in the profile: only those are tried and rewritten (an HTTP or HTTPS one is used as written).</summary>
        static bool IsSocks(YamlItem x)
        {
            string t = (x.Get("type") ?? "").Trim().Trim('"', '\'');
            return string.Equals(t, "socks5", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The keys of the residentials HTTP was confirmed for.</summary>
        public static HashSet<string> Confirmed()
        {
            return new HashSet<string>(Read().Values.Where(r => r.Http).Select(r => r.Key), StringComparer.Ordinal);
        }

        /// <summary>
        /// <paramref name="config"/> (a composed config) with each residential of <paramref name="profile"/>
        /// as type http when its key is in <paramref name="httpOk"/>, else socks5. Only those lines change;
        /// a node written on one line ({...}) stays as it is.
        /// </summary>
        public static string Apply(string config, ProfileEditor profile, ICollection<string> httpOk)
        {
            if (config == null || profile == null || profile.Problem != null) return config;
            string text = config;
            foreach (YamlItem x in profile.ExitItems)
            {
                if (!IsSocks(x)) continue; // an HTTP(S) residential in the profile stays as it is
                string want = httpOk != null && httpOk.Contains(Key(x)) ? "http" : "socks5";
                string t = new ProfileEditor(null, new UTF8Encoding(false).GetBytes(text)).WithProxyType(x.Name, want);
                if (t != null) text = t;
            }
            return text;
        }

        /// <summary>
        /// Tries each residential of the built-in core's profile both ways, keeps the results, and has the
        /// core use HTTP where it works (SOCKS5 again where it no longer does). While the core does not
        /// answer yet (at start), up to <paramref name="rounds"/> rounds a minute apart. Off the UI thread.
        /// </summary>
        public static void Check(int rounds)
        {
            for (int r = 0; r < rounds; r++)
            {
                if (r > 0) Thread.Sleep(60000);
                try { if (CheckOnce()) return; }
                catch (Exception e) { App.Log("residential handshake: " + e.Message); return; }
            }
        }

        /// <summary>One round; false when some residential could not be tried (the core not answering).</summary>
        static bool CheckOnce()
        {
            CoreHost h = CoreHost.Current;
            if (!h.IsBuiltin || !File.Exists(CoreHost.BuiltinProfilePath) || !File.Exists(CoreHost.BuiltinConfigPath)) return true;
            ProfileEditor prof = ProfileEditor.Load(CoreHost.BuiltinProfilePath);
            if (prof.Problem != null || prof.ExitItems.Count == 0) return true;
            Dictionary<string, Rec> rec = Read();
            var now = new Dictionary<string, Rec>(StringComparer.Ordinal);
            bool all = true;
            foreach (YamlItem x in prof.ExitItems)
            {
                if (x.Flow) continue; // cannot be rewritten (see Apply)
                if (!IsSocks(x)) continue; // already HTTP(S) in the profile: nothing to try
                string key = Key(x), where = x.Get("server") + ":" + x.Port.ToString(CultureInfo.InvariantCulture);
                Outcome o = Probe(x.Get("server"), x.Port, x.Get("username"), x.Get("password"), h.MixedPort);
                App.Log("residential handshake " + x.Name + ": " + Describe(o));
                Rec old;
                if (o.Conclusive) now[key] = new Rec { Key = key, Where = where, Http = o.Http, When = DateTime.UtcNow };
                else
                {
                    all = false;
                    if (rec.TryGetValue(key, out old)) now[key] = old; // kept until it can be tried
                }
            }
            Write(now); // only the residentials of the profile now
            ApplyToLive(prof, new HashSet<string>(now.Values.Where(r => r.Http).Select(r => r.Key), StringComparer.Ordinal));
            return all;
        }

        static string Describe(Outcome o)
        {
            if (!o.Conclusive) return "not tried (" + o.Note + ")";
            string t = "SOCKS5 " + o.SocksMs + " ms" + (o.HttpMs >= 0 ? ", HTTP " + o.HttpMs + " ms" : "");
            return t + (o.Http ? ": HTTP used" : ": SOCKS5 kept (" + o.Note + ")");
        }

        /// <summary>The built-in core's config with the residentials as <paramref name="ok"/> says; reloaded when it changed.</summary>
        static void ApplyToLive(ProfileEditor prof, ICollection<string> ok)
        {
            string text, upd;
            lock (CoreHost.ConfigGate)
            {
                text = File.ReadAllText(CoreHost.BuiltinConfigPath, Encoding.UTF8);
                upd = Apply(text, prof, ok);
                if (upd == text) return;
                string tmp = CoreHost.BuiltinConfigPath + ".new";
                File.WriteAllText(tmp, upd, new UTF8Encoding(false));
                File.Replace(tmp, CoreHost.BuiltinConfigPath, null);
            }
            string err = ExitLock.Verge.ReloadConfig(CoreHost.BuiltinConfigPath);
            App.Log("residential handshake: the built-in core's config now has " +
                    string.Join(", ", prof.ExitItems.Select(x => x.Name + " " + (!IsSocks(x) ? "as written" : ok.Contains(Key(x)) ? "HTTP" : "SOCKS5"))) +
                    (err == null ? "; reloaded" : "; reload: " + err));
        }

        // ------------------------------------------------------------ trying a residential

        /// <summary>
        /// Both ways, <see cref="Tries"/> times each, through the core's proxy port: the core's own rule
        /// for the residential's address sends that connection the way it reaches the residential.
        /// </summary>
        public static Outcome Probe(string server, int port, string user, string pass, int mixedPort)
        {
            var o = new Outcome();
            var sIps = new List<string>(); var hIps = new List<string>();
            var sMs = new List<long>(); var hMs = new List<long>();
            string sErr = null, hErr = null;
            for (int i = 0; i < Tries; i++)
            {
                long ms;
                try { sIps.Add(Fetch(server, port, user, pass, mixedPort, false, out ms)); sMs.Add(ms); } catch (Exception e) { sErr = e.Message; }
                try { hIps.Add(Fetch(server, port, user, pass, mixedPort, true, out ms)); hMs.Add(ms); } catch (Exception e) { hErr = e.Message; }
            }
            o.Conclusive = sIps.Count == Tries && sIps.Distinct().Count() == 1;
            if (!o.Conclusive)
            {
                o.Note = "SOCKS5: " + (sErr ?? "the exit IP changed between tries");
                return o;
            }
            o.SocksMs = Median(sMs);
            o.HttpMs = hMs.Count > 0 ? Median(hMs) : -1;
            o.Http = hIps.Count == Tries && hIps.All(ip => ip == sIps[0]);
            if (!o.Http) o.Note = hErr != null ? "HTTP: " + hErr : "HTTP: another exit IP";
            return o;
        }

        static long Median(List<long> v)
        {
            var s = v.OrderBy(x => x).ToList();
            return s[s.Count / 2];
        }

        /// <summary>The exit IP <see cref="IpHost"/> sees through the residential. <paramref name="handshakeMs"/>: from asking the residential to its yes.</summary>
        static string Fetch(string server, int port, string user, string pass, int mixedPort, bool http, out long handshakeMs)
        {
            using (var tc = new TcpClient())
            {
                tc.NoDelay = true;
                tc.ReceiveTimeout = tc.SendTimeout = 15000;
                IAsyncResult ar = tc.BeginConnect("127.0.0.1", mixedPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(5000)) throw new TimeoutException("the core's port " + mixedPort + " does not answer");
                tc.EndConnect(ar);
                NetworkStream s = tc.GetStream();
                string hp = (server.Contains(":") ? "[" + server + "]" : server) + ":" + port.ToString(CultureInfo.InvariantCulture);
                Send(s, "CONNECT " + hp + " HTTP/1.1\r\nHost: " + hp + "\r\n\r\n");
                string head = ReadHead(s);
                if (!Ok(head)) throw new IOException("the core did not reach the residential (" + FirstLine(head) + ")");
                Stopwatch sw = Stopwatch.StartNew();
                if (http)
                {
                    string auth = user.Length > 0 || pass.Length > 0
                        ? "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass)) + "\r\n" : "";
                    Send(s, "CONNECT " + IpHost + ":443 HTTP/1.1\r\nHost: " + IpHost + ":443\r\n" + auth + "\r\n");
                    head = ReadHead(s);
                    if (!Ok(head)) throw new IOException(FirstLine(head));
                }
                else Socks5(s, user, pass, IpHost, 443);
                handshakeMs = sw.ElapsedMilliseconds;
                using (var ssl = new SslStream(s, false))
                {
                    ssl.AuthenticateAsClient(IpHost);
                    byte[] get = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\nHost: " + IpHost + "\r\nUser-Agent: ExitLock\r\n\r\n");
                    ssl.Write(get, 0, get.Length);
                    var ms = new MemoryStream();
                    var buf = new byte[4096];
                    int n;
                    while (ms.Length < 16384 && (n = ssl.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    string resp = Encoding.ASCII.GetString(ms.ToArray());
                    int b = resp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    string body = b < 0 ? "" : resp.Substring(b + 4).Trim();
                    if (!Ok(resp) || !Regex.IsMatch(body, @"^[0-9A-Fa-f:.]{3,45}$")) throw new IOException(IpHost + ": " + FirstLine(resp));
                    return body;
                }
            }
        }

        static void Socks5(Stream s, string user, string pass, string host, int port)
        {
            bool auth = user.Length > 0 || pass.Length > 0;
            s.Write(new byte[] { 5, 1, (byte)(auth ? 2 : 0) }, 0, 3);
            byte[] r = ReadN(s, 2);
            if (r[0] != 5 || r[1] != (auth ? 2 : 0)) throw new IOException("SOCKS5 method " + r[1]);
            if (auth)
            {
                byte[] u = Encoding.UTF8.GetBytes(user), p = Encoding.UTF8.GetBytes(pass);
                var a = new List<byte> { 1, (byte)u.Length };
                a.AddRange(u); a.Add((byte)p.Length); a.AddRange(p);
                s.Write(a.ToArray(), 0, a.Count);
                r = ReadN(s, 2);
                if (r[1] != 0) throw new IOException("SOCKS5 password refused");
            }
            byte[] h = Encoding.ASCII.GetBytes(host);
            var c = new List<byte> { 5, 1, 0, 3, (byte)h.Length };
            c.AddRange(h); c.Add((byte)(port >> 8)); c.Add((byte)(port & 0xff));
            s.Write(c.ToArray(), 0, c.Count);
            r = ReadN(s, 4);
            if (r[1] != 0) throw new IOException("SOCKS5 connect refused (" + r[1] + ")");
            int rest = r[3] == 1 ? 4 : r[3] == 4 ? 16 : ReadN(s, 1)[0];
            ReadN(s, rest + 2);
        }

        static void Send(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        static byte[] ReadN(Stream s, int n)
        {
            var b = new byte[n];
            int o = 0;
            while (o < n)
            {
                int r = s.Read(b, o, n - o);
                if (r <= 0) throw new IOException("closed");
                o += r;
            }
            return b;
        }

        /// <summary>An HTTP answer's head, up to its empty line.</summary>
        static string ReadHead(Stream s)
        {
            var sb = new StringBuilder();
            while (sb.Length < 8192)
            {
                int c = s.ReadByte();
                if (c < 0) break;
                sb.Append((char)c);
                if (sb.Length >= 4 && sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r') break;
            }
            return sb.ToString();
        }

        static bool Ok(string head) { return Regex.IsMatch(head ?? "", @"^HTTP/1\.[01] 200\b"); }

        static string FirstLine(string t)
        {
            string l = (t ?? "").Split('\n')[0].Trim();
            return l.Length == 0 ? "no answer" : l.Length > 80 ? l.Substring(0, 80) : l;
        }

        // ------------------------------------------------------------ the record

        static Dictionary<string, Rec> Read()
        {
            var d = new Dictionary<string, Rec>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(RecordPath)) return d;
                foreach (string line in File.ReadAllLines(RecordPath, Encoding.UTF8))
                {
                    // key http|socks5 2026-12-12T15:00:00Z server:port
                    string[] f = line.Trim().Split(' ');
                    if (f.Length < 3 || f[0].StartsWith("#", StringComparison.Ordinal) || !Regex.IsMatch(f[0], "^[0-9a-f]{24}$")) continue;
                    DateTime when;
                    DateTime.TryParse(f[2], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out when);
                    d[f[0]] = new Rec { Key = f[0], Http = f[1] == "http", When = when, Where = f.Length > 3 ? f[3] : "" };
                }
            }
            catch { }
            return d;
        }

        static void Write(Dictionary<string, Rec> d)
        {
            try
            {
                var sb = new StringBuilder("# ExitLock: how the built-in core asks each residential (ResidentialHttp.cs); tried again at each start\n");
                foreach (Rec r in d.Values)
                    sb.Append(r.Key).Append(' ').Append(r.Http ? "http" : "socks5").Append(' ')
                      .Append(r.When.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append(' ').Append(r.Where).Append('\n');
                File.WriteAllText(RecordPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { App.Log("residential handshake: record not written: " + e.Message); }
        }
    }
}
