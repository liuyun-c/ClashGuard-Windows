using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ExitLock
{
    sealed partial class ProfileEditor
    {
        // ------------------------------------------------------------ edit helpers

        void RequireOk()
        {
            if (Problem != null) throw new InvalidOperationException(Problem);
        }

        void RequireJumps()
        {
            RequireOk();
            if (!Chain) throw new InvalidOperationException(L.T("当前为只用住宅（本机直接连接住宅），没有跳板", "It is Residential only now (this PC connects to the residential directly), with no jump"));
            if (JumpProblem != null) throw new InvalidOperationException(JumpProblem);
        }

        IEnumerable<string> AllNames()
        {
            return _proxies.Select(p => p.Name).Concat(_groups.Select(g => g.Name)).Where(s => s.Length > 0);
        }

        /// <summary>Runs an edit on the lines; on any exception puts every line back and re-analyzes.</summary>
        void Mutate(Action edit)
        {
            var saved = new List<string>(_lines);
            int changes = Changes.Count;
            try { edit(); }
            catch
            {
                _lines.Clear();
                _lines.AddRange(saved);
                if (Changes.Count > changes) Changes.RemoveRange(changes, Changes.Count - changes);
                Analyze();
                throw;
            }
        }

        /// <summary>The column of the keys of a block-style item ("  - name: x" → 4).</summary>
        int KeyCol(YamlItem it)
        {
            string first = _lines[it.Start];
            int ki = it.Indent + 1;
            while (ki < first.Length && first[ki] == ' ') ki++;
            return ki;
        }

        /// <summary>A residential node (SOCKS5 or HTTP) named <paramref name="name"/>, indented and routed like <paramref name="like"/>.</summary>
        List<string> ExitBlock(YamlItem like, string name, Residential r)
        {
            string pad = new string(' ', like.Indent), pad2 = new string(' ', KeyCol(like));
            var block = new List<string>
            {
                pad + "- name: " + Yaml.Q(name),
                pad2 + "type: " + r.Type,
                pad2 + "server: " + Yaml.Q(r.Host),
                pad2 + "port: " + r.Port.ToString(CultureInfo.InvariantCulture),
            };
            if (r.Tls) block.Add(pad2 + "tls: true");
            if (r.Username.Length > 0)
            {
                block.Add(pad2 + "username: " + Yaml.Q(r.Username));
                block.Add(pad2 + "password: " + Yaml.Q(r.Password));
            }
            block.Add(pad2 + "udp: " + (like.Get("udp") == "true" ? "true" : "false"));
            if (like.Get("dialer-proxy").Length > 0) block.Add(pad2 + "dialer-proxy: " + Yaml.Q(like.Get("dialer-proxy")));
            return block;
        }

        static bool SameServer(YamlItem p, Residential r)
        {
            return string.Equals(p.Get("server"), r.Host, StringComparison.OrdinalIgnoreCase) && p.Port == r.Port && p.Get("username") == r.Username;
        }

        /// <summary>The dialer-proxy of a node, with "DIRECT" (the same as none) as "".</summary>
        static string DialerOf(YamlItem p)
        {
            string d = p.Get("dialer-proxy");
            return string.Equals(d, "DIRECT", StringComparison.OrdinalIgnoreCase) ? "" : d;
        }

        static string UniqueName(string name, HashSet<string> used)
        {
            string n = name;
            for (int k = 2; used.Contains(n); k++) n = name + "-" + k;
            used.Add(n);
            return n;
        }

        /// <summary>The line of a top-level key of a block-style item, or -1.</summary>
        int KeyLineIndex(YamlItem it, string key)
        {
            var re = new Regex(@"^(-\s+)?[""']?" + Regex.Escape(key) + @"[""']?\s*:");
            int ki = -1;
            for (int i = it.Start; i < it.ContentEnd; i++)
            {
                string l = _lines[i];
                if (Blank(l)) continue;
                int ind = IndentOf(l);
                if (i == it.Start)
                {
                    ki = it.Indent + 1;
                    while (ki < l.Length && l[ki] == ' ') ki++;
                    if (re.IsMatch(l.Substring(ind))) return i;
                    continue;
                }
                if (ind == ki && re.IsMatch(l.Substring(ind))) return i;
            }
            return -1;
        }

        /// <summary>True when a name is used anywhere but as a member of <paramref name="except"/> (or of <paramref name="also"/>).</summary>
        bool UsedElsewhere(string name, YamlItem except, YamlItem also = null)
        {
            if (_groups.Any(g => g != except && g != also && (g.Name == name || g.Members.Contains(name)))) return true;
            if (_proxies.Any(p => p.Get("dialer-proxy") == name)) return true;
            if (_rules.Any(r => RuleTarget(r) == name)) return true;
            return UsedOutsideSections(name);
        }

        /// <summary>DNS "url#proxy" or a rule-provider "proxy: name" outside proxies / groups / rules.</summary>
        bool UsedOutsideSections(string name)
        {
            int pk = FindTop("proxies"), gk = FindTop("proxy-groups");
            var skip = new List<KeyValuePair<int, int>>
            {
                new KeyValuePair<int, int>(pk, SectionEnd(pk)),
                new KeyValuePair<int, int>(gk, SectionEnd(gk)),
                new KeyValuePair<int, int>(_rulesKey, SectionEnd(_rulesKey)),
            };
            string n = Regex.Escape(name);
            var hash = new Regex("#" + n + @"[""']?\s*(#.*)?$");
            var proxy = new Regex(@"^\s*(-\s+)?[""']?proxy[""']?\s*:\s*[""']?" + n + @"[""']?\s*(#.*)?$");
            for (int i = 0; i < _lines.Count; i++)
            {
                if (skip.Any(s => i >= s.Key && i < s.Value)) continue;
                string l = _lines[i];
                if (l.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                if (hash.IsMatch(l) || proxy.IsMatch(l)) return true;
            }
            return false;
        }

        /// <summary>Rewrites the target (third field) of a "- TYPE,value,target[,opts]" rule line.</summary>
        void RetargetRule(int line, string target)
        {
            string l = _lines[line];
            string prefix = Regex.Match(l, @"^\s*-\s*").Value;
            string[] parts = Scalar(l.Substring(prefix.Length)).Split(',');
            if (parts.Length < 3) throw new InvalidOperationException(L.T("无法识别规则格式：", "Unknown rule format: ") + l.Trim());
            parts[2] = target;
            string rule = string.Join(",", parts);
            if (rule.Contains("#") || rule.Contains(": ")) rule = Yaml.Q(rule);
            _lines[line] = prefix + rule;
        }

        YamlItem Proxy(string name) { return _proxies.FirstOrDefault(p => p.Name == name); }

        /// <summary>The residential SOCKS5 nodes of the exit group, as written (server, port, username, password).</summary>
        public IList<YamlItem> ExitItems { get { return _exits.AsReadOnly(); } }

        /// <summary>
        /// The text with proxy <paramref name="name"/>'s type set to <paramref name="type"/>: only its own
        /// "type:" line changes. Null when there is no such proxy written in block style.
        /// </summary>
        public string WithProxyType(string name, string type)
        {
            YamlItem p = _proxies == null ? null : Proxy(name);
            if (p == null || p.Flow) return null;
            // the item's keys start after "- " on its first line, or at the first key's indent below a bare "-"
            int keyCol = -1;
            for (int i = p.Start; i < p.ContentEnd; i++)
            {
                string l = _lines[i];
                if (Blank(l)) continue;
                int ind = IndentOf(l);
                int col = i == p.Start ? ind + 1 + (l.Length > ind + 1 ? IndentOf(l.Substring(ind + 1)) : 0) : ind;
                if (i == p.Start && col >= l.Length) continue; // "-" alone
                if (keyCol < 0) keyCol = col;
                if (col != keyCol) continue;
                Match m = Regex.Match(l.Substring(col), @"^type\s*:\s*(""[^""]*""|'[^']*'|[^\s#]+)(.*)$");
                if (!m.Success) continue;
                if (string.Equals(Scalar(m.Groups[1].Value), type, StringComparison.OrdinalIgnoreCase)) return ToText();
                var lines = new List<string>(_lines);
                lines[i] = l.Substring(0, col) + "type: " + type + m.Groups[2].Value;
                return string.Join(_newline, lines);
            }
            return null;
        }
        YamlItem Group(string name) { return _groups.FirstOrDefault(g => g.Name == name); }

        int JumpInsertPoint()
        {
            YamlItem last = null;
            foreach (YamlItem p in _proxies)
                if (Jumps.Any(j => j.Name == p.Name && !j.Dead)) last = p;
            if (last != null) return last.ContentEnd;
            return _res.Start;
        }

        /// <summary>Adds a member to a group, before member index <paramref name="before"/> (or last when -1).</summary>
        void AddMember(YamlItem g, string name, int before)
        {
            if (g.MembersFlowLine >= 0)
            {
                var list = new List<string>(g.Members);
                if (before >= 0) list.Insert(before, name); else list.Add(name);
                RewriteFlowMembers(g.MembersFlowLine, list);
                return;
            }
            if (g.MemberLines.Count == 0) throw new InvalidOperationException(L.T("组「", "The group \"") + g.Name + L.T("」没有节点列表", "\" has no node list"));
            string prefix = Regex.Match(_lines[g.MemberLines[0]], @"^\s*-\s*").Value;
            int at = before >= 0 ? g.MemberLines[before] : g.MemberLines[g.MemberLines.Count - 1] + 1;
            _lines.Insert(at, prefix + Yaml.Q(name));
        }

        void RewriteFlowMembers(int line, List<string> members)
        {
            string l = _lines[line];
            Match m = Regex.Match(l, @"(^|[\s{,])proxies\s*:\s*\[");
            if (!m.Success) throw new InvalidOperationException(L.T("无法识别节点列表格式", "Unknown node list format"));
            int open = m.Index + m.Length - 1;
            int close = MatchingBracket(l, open);
            if (close < 0) throw new InvalidOperationException(L.T("无法识别节点列表格式", "Unknown node list format"));
            _lines[line] = l.Substring(0, open) + "[" + string.Join(", ", members.Select(Yaml.Q)) + "]" + l.Substring(close + 1);
        }

        void InsertRoute(string host)
        {
            string rule = IsIPv4(host)
                ? "IP-CIDR," + host + "/32," + RouteTarget + ",no-resolve"
                : "DOMAIN," + host + "," + RouteTarget;
            if (rule.Contains("#") || rule.Contains(": ")) rule = Yaml.Q(rule);
            string prefix = _ruleLines.Count > 0 ? Regex.Match(_lines[_ruleLines[0]], @"^\s*-\s*").Value : "  - ";
            int at = Routes.Count > 0 ? Routes.Max(r => r.Line) + 1 : (_ruleLines.Count > 0 ? _ruleLines[0] : _rulesKey + 1);
            _lines.Insert(at, prefix + rule);
        }

        static string RuleTarget(string rule)
        {
            string[] parts = rule.Split(',');
            string kind = parts[0].Trim().ToUpperInvariant();
            if (kind == "AND" || kind == "OR" || kind == "NOT" || kind == "SUB-RULE") return null;
            if (kind == "MATCH") return parts.Length > 1 ? parts[1].Trim() : null;
            return parts.Length > 2 ? parts[2].Trim() : null;
        }

        static bool SameHost(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        public static bool IsIPv4(string s)
        {
            IPAddress a;
            return Regex.IsMatch(s ?? "", @"^\d{1,3}(\.\d{1,3}){3}$") && IPAddress.TryParse(s, out a);
        }

        /// <summary>The server address out of "host", "host:port", "host:port:user:pass" or "socks5://...".</summary>
        public static string RouteHost(string input)
        {
            string s = (input ?? "").Trim();
            if (s.Length == 0) throw new InvalidOperationException(L.T("为空", "It is empty"));
            string host;
            if (s.Contains(":") || s.Contains("@"))
            {
                try { host = LinkParser.ParseResidential(s).Host; }
                catch (FormatException e) { throw new InvalidOperationException(e.Message); }
            }
            else host = s;
            host = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (IsIPv4(host))
            {
                byte[] b = IPAddress.Parse(host).GetAddressBytes();
                bool lan = b[0] == 0 || b[0] == 10 || b[0] == 127 || (b[0] == 169 && b[1] == 254) ||
                           (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
                           (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] >= 224;
                if (lan) throw new InvalidOperationException(host + L.T(" 是内网或保留地址，不是住宅服务器", " is a private or reserved address, not a residential server"));
                return host;
            }
            if (!Regex.IsMatch(host, @"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$"))
                throw new InvalidOperationException(L.T("地址无效：需要 IPv4 地址或域名", "Wrong address: it needs an IPv4 address or a domain name"));
            return host;
        }
    }
}
