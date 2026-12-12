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
        // ------------------------------------------------------------ parsing

        void Analyze()
        {
            Problem = null; JumpProblem = null; Chain = false; JumpOnlyOption = false; UdpGuardMissing = false; SnifferMissing = false;
            SaverOn = false; _saverLines.Clear();
            _subLines.Clear(); _subRuleLines.Clear(); SubscriptionRoutes.Clear();
            AiGroups = new List<AiGroupInfo>();
            ExitGroup = JumpGroup = RouteTarget = ExitName = ExitHost = ExitUser = AutoJumpGroup = null;
            ExitPort = 0;
            Jumps.Clear(); Routes.Clear(); Exits.Clear(); _ruleLines.Clear(); _rules.Clear(); AutoJumpMembers.Clear();
            LegacyJumpExits.Clear(); ExitMembers.Clear();
            _res = null;
            _exits = new List<YamlItem>();
            _proxies = _groups = null;

            int pk = FindTop("proxies"), gk = FindTop("proxy-groups");
            _rulesKey = FindTop("rules");
            if (pk < 0 || gk < 0 || _rulesKey < 0)
            {
                Problem = L.T("配置中找不到 proxies / proxy-groups / rules 三段（或使用了单行格式）", "The profile lacks the proxies / proxy-groups / rules sections (or they are written on one line)");
                return;
            }
            _proxies = Items(pk, SectionEnd(pk), false);
            _groups = Items(gk, SectionEnd(gk), true);
            if (_proxies == null || _groups == null)
            {
                _proxies = _proxies ?? new List<YamlItem>();
                _groups = _groups ?? new List<YamlItem>();
                Problem = L.T("无法识别 proxies / proxy-groups 的缩进格式", "Unknown indentation in proxies / proxy-groups");
                return;
            }
            int re = SectionEnd(_rulesKey);
            for (int i = _rulesKey + 1; i < re; i++)
            {
                string l = _lines[i];
                if (Blank(l)) continue;
                int ind = IndentOf(l);
                if (!IsDash(l, ind)) { Problem = L.T("无法识别 rules 段的格式", "Unknown format in the rules section"); return; }
                _ruleLines.Add(i);
                _rules.Add(Scalar(l.Substring(ind + 1)));
            }
            if (_rules.Count == 0) { Problem = L.T("rules 段为空", "The rules section is empty"); return; }
            FindSubscriptionLines(re);
            UdpGuardMissing = !_rules.Any(IsUdpReject);
            SnifferMissing = !_lines.Any(l => Regex.IsMatch(l, @"^sniffer\s*:"));

            Match mm = Regex.Match(_rules[_rules.Count - 1], @"^MATCH\s*,\s*(.+?)\s*$");
            if (!mm.Success) { Problem = L.T("最后一条规则不是 MATCH，不符合 ExitLock 的配置结构", "The last rule is not MATCH, so this is not ExitLock's profile layout"); return; }
            ExitGroup = mm.Groups[1].Value;
            YamlItem eg = Group(ExitGroup);
            if (eg == null || eg.Members.Count == 0)
            {
                Problem = L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」中没有住宅节点，不符合 ExitLock 的配置结构", "\" has no residential node, so this is not ExitLock's profile layout");
                return;
            }
            if (eg.Members.Distinct().Count() != eg.Members.Count)
            {
                Problem = L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」中有重复的节点", "\" has a duplicate node");
                return;
            }
            // Members: residential SOCKS5 / HTTP nodes, and optionally the group the residentials dial
            // through (「只用跳板」: 本机 → 跳板 → 网站). Jump nodes of that group listed one by one
            // are the legacy form of the same.
            string jumpGroupName = null;
            var jumpMembers = new HashSet<string>(StringComparer.Ordinal);
            foreach (string m in eg.Members)
            {
                YamlItem p = Proxy(m);
                string d = IsSocks(p) ? DialerOf(p) : "";
                YamlItem dg = d.Length > 0 ? Group(d) : null;
                if (dg != null) { jumpGroupName = d; jumpMembers.UnionWith(dg.Members); break; }
            }
            // Deployed with 「只用跳板」 and no residential yet: no SOCKS5 member at all, and the jump
            // group is the member that holds ExitLock's dead node (acceptance test 9 switches to
            // it). Any other group there (a subscription's node picker) is not ours.
            if (jumpGroupName == null && !eg.Members.Any(m => IsSocks(Proxy(m))))
            {
                foreach (string m in eg.Members)
                {
                    YamlItem g = Proxy(m) == null ? Group(m) : null;
                    if (g == null || !g.Members.Any(x => { YamlItem p = Proxy(x); return p != null && IsDeadNode(p); })) continue;
                    jumpGroupName = m;
                    jumpMembers.UnionWith(g.Members);
                    break;
                }
            }
            var exits = new List<YamlItem>();
            foreach (string m in eg.Members)
            {
                ExitMembers.Add(m);
                if (m == jumpGroupName) { JumpOnlyOption = true; continue; }
                YamlItem p = Proxy(m);
                if (p != null && jumpMembers.Contains(m) && !IsDeadNode(p))
                {
                    LegacyJumpExits.Add(m);
                    continue;
                }
                if (!IsSocks(p))
                {
                    Problem = L.T("海外出口组中的「", "The overseas exit group's \"") + m + L.T("」既不是 SOCKS5 / HTTP 住宅节点，也不是跳板组（海外出口组只能包含住宅和跳板组，不能包含 DIRECT、其他组或其他节点）", "\" is neither a SOCKS5 / HTTP residential node nor the jump group (the overseas exit group may hold only residentials and the jump group, not DIRECT, other groups or other nodes)");
                    return;
                }
                exits.Add(p);
            }
            // No residential is fine only with 「只用跳板」 (本机 → 跳板 → 网站).
            if (exits.Count == 0 && !JumpOnlyOption)
            {
                Problem = L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」中没有住宅节点，不符合 ExitLock 的配置结构", "\" has no residential node, so this is not ExitLock's profile layout");
                return;
            }
            // Several exits: only a select group, so the IP never changes by itself.
            if (eg.Members.Count > 1 && !string.Equals(eg.Get("type"), "select", StringComparison.OrdinalIgnoreCase))
            {
                Problem = L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」是 ", "\" is of type ") + eg.Get("type") + L.T(" 类型，会在多个住宅之间自动切换 IP，请在 Clash Verge 中改为 select（手动选择）", ", which switches IP among its residentials by itself; change it to select (manual) in Clash Verge");
                return;
            }
            List<string> dialers = exits.Count > 0 ? exits.Select(DialerOf).Distinct().ToList() : new List<string> { jumpGroupName };
            if (dialers.Count > 1)
            {
                Problem = L.T("各住宅出口的连接方式不一致（", "The residential exits connect in different ways (") + string.Join(L.T("、", ", "), dialers.Select(d => d.Length == 0 ? L.T("不经过跳板", "not through a jump") : L.T("经过「", "through \"") + d + L.T("」", "\""))) +
                          L.T("），此类配置请在 Clash Verge 中手动修改", "); change a profile like this in Clash Verge by hand");
                return;
            }
            _exits = exits;
            _res = exits.Count > 0 ? exits[0] : null;
            foreach (YamlItem p in exits)
                Exits.Add(new ExitEntry { Name = p.Name, Host = p.Get("server"), Port = p.Port, User = p.Get("username"), Kind = Residential.KindOf(p.Get("type"), p.Get("tls") == "true") });
            if (_res != null)
            {
                ExitName = _res.Name;
                ExitHost = _res.Get("server");
                ExitPort = _res.Port;
                ExitUser = _res.Get("username");
            }
            string dialer = dialers[0];
            Chain = dialer.Length > 0;
            RouteTarget = Chain ? dialer : "DIRECT";

            if (Chain)
            {
                YamlItem jg = Group(dialer);
                if (jg == null) JumpProblem = L.T("住宅的 dialer-proxy 指向单个节点「", "The residential's dialer-proxy points at the single node \"") + dialer + L.T("」而非代理组，无法在此添加或删除跳板", "\" rather than a group, so jumps cannot be added or removed here");
                else
                {
                    JumpGroup = dialer;
                    foreach (string m in jg.Members)
                    {
                        YamlItem p = Proxy(m);
                        var e = new JumpEntry { Name = m, IsProxy = p != null };
                        if (p != null) { e.Type = p.Get("type"); e.Server = p.Get("server"); e.Port = p.Port; }
                        e.Dead = (p != null && IsDeadNode(p)) || m == "Dead" || m == "死节点";
                        Jumps.Add(e);
                    }
                    // 跳板自动切换: a member group that picks among the jump group's own jump nodes
                    // by itself (fallback, or url-test / load-balance written by hand). The first one.
                    foreach (JumpEntry e in Jumps)
                    {
                        YamlItem g = e.IsProxy ? null : Group(e.Name);
                        if (g == null || g == jg || g.Members.Count == 0) continue;
                        string t = g.Get("type").ToLowerInvariant();
                        if (t != "fallback" && t != "url-test" && t != "load-balance") continue;
                        if (!g.Members.All(x => Jumps.Any(j => j.Name == x && j.IsProxy && !j.Dead))) continue;
                        e.Auto = true;
                        e.Type = t;
                        AutoJumpGroup = e.Name;
                        AutoJumpMembers.AddRange(g.Members);
                        break;
                    }
                }
            }

            for (int i = 0; i < _rules.Count; i++)
            {
                string[] parts = _rules[i].Split(',');
                if (parts.Length < 3 || parts[2].Trim() != RouteTarget) continue;
                if (_subRuleLines.Contains(_ruleLines[i])) continue; // a subscription address (ExitLock's own block), not a residential
                string kind = parts[0].Trim().ToUpperInvariant(), val = parts[1].Trim();
                string host = null;
                if (kind == "IP-CIDR" && val.EndsWith("/32", StringComparison.Ordinal)) host = val.Substring(0, val.Length - 3);
                else if (kind == "DOMAIN") host = val;
                if (host == null) continue;
                Routes.Add(new RouteEntry { Line = _ruleLines[i], Host = host, IsExit = Exits.Any(x => SameHost(host, x.Host)) });
            }

            // 省流: our DOMAIN-SUFFIX rules to the jump group.
            if (JumpGroup != null)
                for (int i = 0; i < _rules.Count; i++)
                {
                    string[] parts = _rules[i].Split(',');
                    if (parts.Length >= 3 && parts[0].Trim().ToUpperInvariant() == "DOMAIN-SUFFIX" && parts[2].Trim() == JumpGroup &&
                        SaverDomains.Contains(parts[1].Trim().ToLowerInvariant())) _saverLines.Add(_ruleLines[i]);
                }
            SaverOn = _saverLines.Count > 0;

            // AI 闸门: where each service's rules go. All to the exit group: its group is missing. All
            // to one select group of exactly [the exit group, REJECT]: that is it. None (a service after
            // Claude): missing too, in an ExitLock profile (its Claude rules go to the exit or a gate group).
            foreach (AiService s in AiService.All)
            {
                var info = new AiGroupInfo { Service = s };
                List<string> targets = _rules.Where(s.IsRule).Select(RuleTarget).Distinct().ToList();
                if (targets.Count == 1 && ExitGroup != null)
                {
                    string t = targets[0];
                    YamlItem cg = t == ExitGroup ? null : Group(t);
                    if (t == ExitGroup) info.Missing = true;
                    else if (cg != null && string.Equals(cg.Get("type"), "select", StringComparison.OrdinalIgnoreCase) && cg.Members.Count == 2 &&
                             cg.Members.Contains(ExitGroup) && cg.Members.Contains("REJECT")) info.Group = t;
                }
                else if (targets.Count == 0 && s != AiService.Claude && ExitGroup != null) info.NoRules = true;
                AiGroups.Add(info);
            }
            bool ours = AiGroups[0].Group != null || AiGroups[0].Missing;
            foreach (AiGroupInfo a in AiGroups.Where(a => a.NoRules))
            {
                a.Missing = ours;
                a.NoRules = ours;
            }
        }

        /// <summary>A residential node: SOCKS5, or an HTTP(S) proxy (the name is from when only SOCKS5 was taken).</summary>
        static bool IsSocks(YamlItem p)
        {
            return p != null && Residential.IsResidentialType(p.Get("type"));
        }

        static bool IsDeadNode(YamlItem p)
        {
            return (p.Get("server") == "127.0.0.1" && p.Port == 1) || p.Name == "Dead" || p.Name == "死节点";
        }

        // ------------------------------------------------------------ subscriptions

        static readonly HashSet<string> NodeTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ss", "ssr", "vmess", "vless", "trojan", "hysteria", "hysteria2", "tuic", "wireguard", "anytls", "snell", "mieru", "ssh", "http", "socks5",
        };

        /// <summary>
        /// The nodes of a Clash subscription (a YAML document with a top-level proxies list), as jumps that
        /// keep the provider's YAML; null when it has no such list. Items that are not proxy nodes are left out.
        /// </summary>
        public static List<JumpNode> ParseSubscription(string text)
        {
            var ed = new ProfileEditor("(subscription)", new UTF8Encoding(false).GetBytes(text ?? ""));
            int pk = ed.FindTop("proxies");
            if (pk < 0) return null;
            List<YamlItem> items = ed.Items(pk, ed.SectionEnd(pk), false);
            if (items == null) return null;
            var nodes = new List<JumpNode>();
            foreach (YamlItem it in items)
            {
                JumpNode n = ed.NodeOf(it);
                if (n != null) nodes.Add(n);
            }
            return nodes;
        }

        // Keys of a subscription's node not kept: the name (written from Name), and a dialer-proxy, which
        // names a group of the provider's profile (the jump connects directly, like one from a share link).
        const string OwnKeys = @"^[""']?(name|dialer-proxy)[""']?\s*:";

        JumpNode NodeOf(YamlItem it)
        {
            string type = it.Get("type");
            if (!NodeTypes.Contains(type) || it.Name.Length == 0 || it.Get("server").Length == 0 || it.Port <= 0 || it.Port > 65535) return null;
            var n = new JumpNode { Name = it.Name, Protocol = type.ToLowerInvariant(), Host = it.Get("server"), Port = it.Port };
            foreach (KeyValuePair<string, string> k in it.Keys)
                if (k.Key != "name" && k.Key != "type" && k.Key != "server" && k.Key != "port" && k.Key != "dialer-proxy") n.Add(k.Key, Yaml.Q(k.Value));
            string first = _lines[it.Start];
            int ci = it.Indent + 1;
            while (ci < first.Length && first[ci] == ' ') ci++;
            string rest = first.Substring(Math.Min(ci, first.Length));
            if (it.Flow)
            {
                int close = MatchingBracket(rest, 0);
                if (close < 0) return null;
                n.RawFlow = SplitFlow(rest.Substring(1, close - 1)).Select(p => p.Trim())
                    .Where(p => p.Length > 0 && !Regex.IsMatch(p, OwnKeys)).ToList();
                return n;
            }
            var lines = new List<string>();
            int from = it.Start;
            if (rest.Trim().Length == 0)
            {
                // "-" alone on its line, the keys below it
                from = -1;
                for (int i = it.Start + 1; i < it.ContentEnd; i++)
                    if (!Blank(_lines[i])) { from = i; ci = IndentOf(_lines[i]); break; }
                if (from < 0) return null;
            }
            bool skipping = false;
            for (int i = from; i < it.ContentEnd; i++)
            {
                string l = i == it.Start ? new string(' ', ci) + rest : _lines[i];
                if (Blank(l) || l.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                int ind = IndentOf(l);
                if (ind <= ci) skipping = Regex.IsMatch(l.Substring(ind), OwnKeys);
                if (skipping) continue;
                lines.Add("    " + (ind >= ci ? l.Substring(ci) : l.TrimStart()));
            }
            n.RawBlock = lines;
            return n;
        }

        static int IndentOf(string l)
        {
            int i = 0;
            while (i < l.Length && l[i] == ' ') i++;
            return i;
        }

        static bool Blank(string l)
        {
            string t = l.Trim();
            return t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal);
        }

        static bool IsDash(string l, int ind)
        {
            return ind < l.Length && l[ind] == '-' && (ind + 1 == l.Length || l[ind + 1] == ' ');
        }

        int FindTop(string key)
        {
            var re = new Regex("^" + Regex.Escape(key) + @":\s*(#.*)?$");
            for (int i = 0; i < _lines.Count; i++) if (re.IsMatch(_lines[i])) return i;
            return -1;
        }

        int SectionEnd(int key)
        {
            for (int i = key + 1; i < _lines.Count; i++)
            {
                string l = _lines[i];
                if (l.Length > 0 && l[0] != ' ' && l[0] != '#' && l[0] != '-') return i;
            }
            return _lines.Count;
        }

        List<YamlItem> Items(int key, int end, bool groups)
        {
            var items = new List<YamlItem>();
            int indent = -1;
            for (int i = key + 1; i < end; i++)
            {
                string l = _lines[i];
                if (Blank(l)) continue;
                if (l.Contains("\t")) return null;
                int ind = IndentOf(l);
                bool dash = IsDash(l, ind);
                if (indent < 0)
                {
                    if (!dash) return null;
                    indent = ind;
                }
                if (ind < indent || (ind == indent && !dash)) return null;
                if (dash && ind == indent)
                {
                    if (items.Count > 0) items[items.Count - 1].End = i;
                    items.Add(new YamlItem { Start = i, Indent = ind });
                }
            }
            if (items.Count > 0) items[items.Count - 1].End = end;
            foreach (YamlItem it in items)
            {
                it.ContentEnd = it.Start + 1;
                for (int i = it.Start + 1; i < it.End; i++) if (!Blank(_lines[i])) it.ContentEnd = i + 1;
                ParseItem(it, groups);
            }
            return items;
        }

        void ParseItem(YamlItem it, bool groups)
        {
            string first = _lines[it.Start];
            int ci = it.Indent + 1;
            while (ci < first.Length && first[ci] == ' ') ci++;
            string rest = first.Substring(ci);
            if (rest.StartsWith("{", StringComparison.Ordinal))
            {
                it.Flow = true;
                int close = MatchingBracket(rest, 0);
                if (close < 0) return;
                foreach (string part in SplitFlow(rest.Substring(1, close - 1)))
                {
                    Match m = Regex.Match(part, @"^([^:\s]+)\s*:\s*(.*)$", RegexOptions.Singleline);
                    if (!m.Success) continue;
                    string k = Scalar(m.Groups[1].Value), v = m.Groups[2].Value.Trim();
                    if (groups && k == "proxies" && v.StartsWith("[", StringComparison.Ordinal))
                    {
                        it.MembersFlowLine = it.Start;
                        it.Members.AddRange(FlowList(v));
                    }
                    else it.Keys[k] = Scalar(v);
                }
                return;
            }
            int from = it.Start;
            if (rest.Trim().Length == 0)
            {
                // "-" alone on its line, keys below it.
                from = -1;
                for (int i = it.Start + 1; i < it.ContentEnd; i++)
                {
                    if (Blank(_lines[i])) continue;
                    ci = IndentOf(_lines[i]);
                    from = i;
                    break;
                }
                if (from < 0) return;
            }
            else KeyLine(it, rest, it.Start, ci, groups);
            for (int i = from == it.Start ? it.Start + 1 : from; i < it.ContentEnd; i++)
            {
                string l = _lines[i];
                if (Blank(l)) continue;
                if (IndentOf(l) == ci && !IsDash(l, ci)) KeyLine(it, l.Substring(ci), i, ci, groups);
            }
        }

        void KeyLine(YamlItem it, string s, int line, int ci, bool groups)
        {
            Match m = Regex.Match(s, @"^(""[^""]*""|'[^']*'|[^\s:#""'][^:#]*?)\s*:(?:\s+(.*))?$");
            if (!m.Success) return;
            string key = Scalar(m.Groups[1].Value);
            string raw = m.Groups[2].Value;
            if (groups && key == "proxies")
            {
                string v = raw.Trim();
                if (v.StartsWith("[", StringComparison.Ordinal))
                {
                    it.MembersFlowLine = line;
                    it.Members.AddRange(FlowList(v));
                    return;
                }
                for (int j = line + 1; j < it.ContentEnd; j++)
                {
                    string l = _lines[j];
                    if (Blank(l)) continue;
                    int ind = IndentOf(l);
                    if (!IsDash(l, ind) || ind < ci) break;
                    it.Members.Add(Scalar(l.Substring(ind + 1)));
                    it.MemberLines.Add(j);
                }
                return;
            }
            it.Keys[key] = Scalar(raw);
        }

        static List<string> FlowList(string v)
        {
            int close = MatchingBracket(v, 0);
            if (close < 0) return new List<string>();
            return SplitFlow(v.Substring(1, close - 1)).Select(Scalar).Where(s => s.Length > 0).ToList();
        }

        static int MatchingBracket(string s, int open)
        {
            int depth = 0;
            char q = '\0';
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (q != '\0')
                {
                    if (q == '"' && c == '\\') { i++; continue; }
                    if (c == q) q = '\0';
                    continue;
                }
                if (c == '"' || c == '\'') { q = c; continue; }
                if (c == '[' || c == '{') depth++;
                else if (c == ']' || c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        static List<string> SplitFlow(string inner)
        {
            var parts = new List<string>();
            var sb = new StringBuilder();
            int depth = 0;
            char q = '\0';
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (q != '\0')
                {
                    sb.Append(c);
                    if (q == '"' && c == '\\' && i + 1 < inner.Length) { sb.Append(inner[++i]); continue; }
                    if (c == q) q = '\0';
                    continue;
                }
                if (c == '"' || c == '\'') { q = c; sb.Append(c); continue; }
                if (c == '[' || c == '{') depth++;
                if (c == ']' || c == '}') depth--;
                if (c == ',' && depth == 0) { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
                sb.Append(c);
            }
            if (sb.ToString().Trim().Length > 0) parts.Add(sb.ToString().Trim());
            return parts;
        }

        /// <summary>A YAML scalar as text: unquotes "..." / '...', drops a trailing " # comment".</summary>
        public static string Scalar(string raw)
        {
            string v = (raw ?? "").Trim();
            if (v.StartsWith("\"", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                for (int i = 1; i < v.Length; i++)
                {
                    char c = v[i];
                    if (c == '"') return sb.ToString();
                    if (c != '\\' || i + 1 >= v.Length) { sb.Append(c); continue; }
                    char n = v[++i];
                    int hex = n == 'x' ? 2 : n == 'u' ? 4 : 0;
                    if (hex > 0 && i + hex < v.Length)
                    {
                        int code;
                        if (int.TryParse(v.Substring(i + 1, hex), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                        {
                            sb.Append((char)code);
                            i += hex;
                            continue;
                        }
                    }
                    sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n);
                }
                return sb.ToString();
            }
            if (v.StartsWith("'", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                for (int i = 1; i < v.Length; i++)
                {
                    if (v[i] != '\'') { sb.Append(v[i]); continue; }
                    if (i + 1 < v.Length && v[i + 1] == '\'') { sb.Append('\''); i++; continue; }
                    return sb.ToString();
                }
                return sb.ToString();
            }
            int h = v.IndexOf(" #", StringComparison.Ordinal);
            if (h >= 0) v = v.Substring(0, h);
            return v.Trim();
        }

        // ------------------------------------------------------------ locating the profile

        /// <summary>The profile Clash Verge is using (profiles.yaml "current"), or null with a reason.</summary>
        public static string CurrentProfilePath(out string error)
        {
            error = null;
            CoreHost host = CoreHost.Current;
            if (host.IsBuiltin)
            {
                // The built-in core: the profile ExitLock keeps next to its config.
                if (File.Exists(CoreHost.BuiltinProfilePath)) return CoreHost.BuiltinProfilePath;
                error = L.T("未找到内置内核的配置，请通过部署向导安装。", "The built-in core's profile was not found. Install it with the setup wizard.");
                return null;
            }
            if (host.IsClient)
            {
                // Another client: the config its core runs, read only (its nodes are edited in that client).
                if (host.Config.Length > 0 && File.Exists(host.Config)) return host.Config;
                error = L.T("未找到 ", "The config of ") + host.Name + L.T(" 正在使用的配置文件。", " was not found.");
                return null;
            }
            string py = Path.Combine(Paths.VergeDataDir, "profiles.yaml");
            if (!File.Exists(py)) { error = L.T("未找到 Clash Verge 的配置列表（profiles.yaml），请先通过部署向导安装配置。", "Clash Verge's profile list (profiles.yaml) was not found. Install the profile with the setup wizard first."); return null; }
            string current = null, uid = null, file = null, type = null, foundFile = null, foundType = null;
            bool found = false;
            var keys = new HashSet<string>();
            foreach (string raw in File.ReadAllLines(py, Encoding.UTF8).Concat(new[] { "- uid: " }))
            {
                Match m;
                // Clash Verge cannot read a file with a top-level key twice (ExitLock up to 0.8.0 wrote a
                // second "items:" into a fresh install's file) and then runs with no profile at all.
                if ((m = Regex.Match(raw, @"^([^\s#-][^:]*):")).Success && !keys.Add(m.Groups[1].Value))
                {
                    error = L.T("Clash Verge 的配置列表（profiles.yaml）已损坏：「", "Clash Verge's profile list (profiles.yaml) is broken: \"") + m.Groups[1].Value +
                            L.T("」出现了两次，Clash Verge 无法读取，因此未加载任何配置。请在部署向导中重新写入配置。", "\" appears twice, so Clash Verge cannot read it and runs with no profile. Write the profile again in the setup wizard.");
                    return null;
                }
                if ((m = Regex.Match(raw, @"^current:\s*(.*)$")).Success) { current = Scalar(m.Groups[1].Value); continue; }
                if ((m = Regex.Match(raw, @"^\s*-\s*uid:\s*(.*)$")).Success)
                {
                    if (!found && uid != null && uid == current) { found = true; foundFile = file; foundType = type; }
                    uid = Scalar(m.Groups[1].Value); file = null; type = null;
                    continue;
                }
                if ((m = Regex.Match(raw, @"^\s+file:\s*(.*)$")).Success) file = Scalar(m.Groups[1].Value);
                else if ((m = Regex.Match(raw, @"^\s+type:\s*(.*)$")).Success) type = Scalar(m.Groups[1].Value);
            }
            if (string.IsNullOrEmpty(current)) { error = L.T("Clash Verge 中没有选中的配置，请先通过部署向导安装配置。", "No profile is selected in Clash Verge. Install the profile with the setup wizard first."); return null; }
            if (!found || string.IsNullOrEmpty(foundFile)) { error = L.T("在 profiles.yaml 中找不到当前配置「", "The current profile \"") + current + L.T("」。", "\" is not in profiles.yaml."); return null; }
            if (foundType != "local")
            {
                error = L.T("Clash Verge 当前使用的是订阅配置「", "Clash Verge uses the subscription profile \"") + current + L.T("」，更新订阅时改动会被覆盖。此处仅修改本地配置（即部署向导安装的配置）。", "\" now, and a subscription update would overwrite changes. Only the local profile (the one the setup wizard installed) can be changed here.");
                return null;
            }
            string path = Path.Combine(Paths.VergeDataDir, "profiles", foundFile);
            if (!File.Exists(path)) { error = L.T("配置文件不存在：", "The profile file is gone: ") + foundFile; return null; }
            return path;
        }
    }
}
