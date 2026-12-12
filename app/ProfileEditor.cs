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
    /// <summary>One "- ..." entry of a top-level YAML list (proxies or proxy-groups).</summary>
    sealed class YamlItem
    {
        public int Start, End, ContentEnd, Indent;
        public bool Flow;
        public readonly Dictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.Ordinal);
        // proxy-groups only: the "proxies:" member list
        public readonly List<string> Members = new List<string>();
        public readonly List<int> MemberLines = new List<int>();
        public int MembersFlowLine = -1;

        public string Get(string k) { string v; return Keys.TryGetValue(k, out v) ? v : ""; }
        public string Name { get { return Get("name"); } }
        public int Port
        {
            get { int p; int.TryParse(Get("port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out p); return p; }
        }
    }

    /// <summary>One member of the jump group (a jump node or the dead node). Which one is in use is runtime state.</summary>
    sealed class JumpEntry
    {
        public string Name = "", Type = "", Server = "";
        public int Port;
        // InUse: the core uses it now. Pending: picked, used after 保存并生效.
        public bool Dead, IsProxy, InUse, Pending;
        // Auto: the fallback group of the jumps (跳板自动切换), a member of the jump group like a jump.
        public bool Auto;

        public override string ToString()
        {
            string s = Dead ? Name + L.T("    （验收测试 9 使用的失效节点，不会被选用，不可删除）", "    (the dead node for acceptance check 9: never picked, cannot be deleted)")
                     : Auto ? Name + L.T("    （跳板自动切换）", "    (automatic jump switching)")
                     : !IsProxy ? Name + L.T("    （代理组）", "    (a group)")
                     : Name + "    " + Type + " · " + Server + ":" + Port.ToString(CultureInfo.InvariantCulture);
            return Mark(InUse, Pending, s);
        }

        internal static string Mark(bool inUse, bool pending, string s)
        {
            return (inUse ? "● " : pending ? "○ " : "    ") + s + (inUse ? L.T("    （使用中）", "    (in use)") : pending ? L.T("    （保存后使用）", "    (used after saving)") : "");
        }
    }

    sealed class RouteEntry
    {
        public int Line;
        public string Host = "";
        public bool IsExit;

        public override string ToString() { return Host + (IsExit ? L.T("    （住宅出口的地址，不可删除）", "    (a residential exit's address: cannot be deleted)") : ""); }
    }

    /// <summary>
    /// One residential (SOCKS5 or HTTP proxy) of the exit group (reached through the jump). Which one is
    /// in use is runtime state (the core's selection).
    /// </summary>
    sealed class ExitEntry
    {
        public string Name = "", Host = "", User = "";
        public string Kind = "SOCKS5"; // SOCKS5, HTTP or HTTPS (Residential.KindOf)
        public int Port;
        public bool InUse, Pending;

        public override string ToString()
        {
            string s = Name + L.T("    住宅 ", "    residential ") + Kind + " · " + Host + ":" + Port.ToString(CultureInfo.InvariantCulture) +
                       (User.Length > 0 ? L.T(" · 账号 ", " · user ") + User : L.T(" · 无账号", " · no user"));
            return JumpEntry.Mark(InUse, Pending, s);
        }
    }

    /// <summary>
    /// Edits the Clash Verge profile in use, in place: the jump nodes, the
    /// residential exits (a select group of SOCKS5 nodes that all take the same
    /// way out; one is in use at a time), and the rules that send other residential servers (the
    /// ones anti-detect browsers such as AdsPower connect to directly) through the
    /// jump. Every other line (rules, DNS, TUN, comments) stays byte-for-byte as it
    /// was. It reads the block-style YAML that ExitLock, AI deploys and Clash
    /// Verge write, and refuses anything it does not recognise instead of guessing.
    /// </summary>
    sealed partial class ProfileEditor
    {
        public readonly string FilePath;
        readonly byte[] _originalBytes;
        readonly string _newline;
        readonly bool _bom;
        readonly List<string> _lines;
        public readonly List<string> Changes = new List<string>();

        // Analysis, refreshed after every edit.
        public string Problem { get; private set; }
        public string JumpProblem { get; private set; }
        public bool Chain { get; private set; }
        public string ExitGroup { get; private set; }
        public string JumpGroup { get; private set; }
        public string RouteTarget { get; private set; }
        // The exit group may also hold the jump group itself: selecting it there is
        // 「只用跳板」 (本机 → 跳板 → 网站, no residential), through whichever jump the jump
        // group has selected. LegacyJumpExits: jump nodes put in the exit group one by one
        // (an earlier dev build did that); AddJumpOnlyOption replaces them with the group.
        public bool JumpOnlyOption { get; private set; }
        // No "NETWORK,UDP,REJECT" rule: a profile made before the templates had UDP rules,
        // where UDP to overseas sites leaves DIRECT with the real IP (see AddUdpGuard).
        public bool UdpGuardMissing { get; private set; }
        // No top-level "sniffer:" key: a profile made before the templates had one. A connection
        // to a bare IP (a browser's own secure DNS) then matches no domain rule (see AddSniffer).
        public bool SnifferMissing { get; private set; }
        // 跳板自动切换: a fallback group of the jump nodes, itself a member of the jump group.
        // Selected there, the residentials go through the first jump that answers; the exit
        // (the residential) stays, so the IP sites see does not change. Never with 只用跳板,
        // where the jump is the exit. null when the profile has none.
        public string AutoJumpGroup { get; private set; }
        public readonly List<string> AutoJumpMembers = new List<string>();
        public const string AutoJumpUrl = "https://www.gstatic.com/generate_204";
        public const int AutoJumpInterval = 60;
        public readonly List<string> LegacyJumpExits = new List<string>();
        // Every member of the exit group, in order (residentials, the jump group, legacy jumps).
        public readonly List<string> ExitMembers = new List<string>();
        // The first residential of the exit group (the only one, unless the user added more).
        public string ExitName { get; private set; }
        public string ExitHost { get; private set; }
        public int ExitPort { get; private set; }
        public string ExitUser { get; private set; }
        public readonly List<ExitEntry> Exits = new List<ExitEntry>();
        // Deployed with 「只用跳板」 and no residential added yet: the exit group holds only the jump group.
        public bool NoResidential { get { return Problem == null && Exits.Count == 0; } }
        public readonly List<JumpEntry> Jumps = new List<JumpEntry>();
        public readonly List<RouteEntry> Routes = new List<RouteEntry>();

        // 省流: rules that send video and download sites through the jump group alone, not the
        // residential (they are where residential traffic goes, and they do not need its IP).
        // Everything else, Claude and the services its pages use (sign-in, payment, Cloudflare's
        // checks) included, keeps going out through the residential.
        public bool SaverOn { get; private set; }
        public const string SaverMark = "# ExitLock saver (省流)";

        /// <summary>The comment above the saving rules, as written here or by the old version (ClashGuard).</summary>
        static bool IsSaverMark(string line)
        {
            string t = line.TrimStart();
            return t.StartsWith(SaverMark, StringComparison.Ordinal) || t.StartsWith(Legacy.SaverMark, StringComparison.Ordinal);
        }
        public static readonly string[] SaverDomains =
        {
            // video
            "youtube.com", "googlevideo.com", "ytimg.com", "youtu.be", "youtube-nocookie.com", "youtubei.googleapis.com",
            "netflix.com", "netflix.net", "nflxvideo.net", "nflximg.net", "nflxso.net", "nflxext.com",
            "twitch.tv", "ttvnw.net", "jtvnw.net", "vimeo.com", "vimeocdn.com",
            "disneyplus.com", "dssott.com", "bamgrid.com", "hbomax.com", "primevideo.com", "aiv-cdn.net",
            "spotify.com", "scdn.co", "spotifycdn.com",
            // downloads
            "githubusercontent.com", "codeload.github.com", "ghcr.io", "docker.io", "docker.com",
            "huggingface.co", "hf.co", "pythonhosted.org", "npmjs.org", "steamcontent.com", "steamstatic.com",
        };
        readonly List<int> _saverLines = new List<int>();

        /// <summary>
        /// AI 闸门: each AI service's rules go to a select group of [the exit group, REJECT]. Selecting
        /// REJECT there (through the core API; the profile stays) stops that service's connections
        /// alone, until a new exit IP is confirmed. Group: that group, or null. Missing: the group can be
        /// added: the rules go to the exit group itself (a profile from before the group), or, for a
        /// service after Claude, there are no rules for it yet (a profile from before it, where its sites
        /// went through the catch-all rules to the same exit).
        /// </summary>
        public sealed class AiGroupInfo
        {
            public AiService Service;
            public string Group;
            public bool Missing;
            public bool NoRules;
        }

        /// <summary>One per <see cref="AiService.All"/>, in that order.</summary>
        public List<AiGroupInfo> AiGroups { get; private set; }
        public string ClaudeGroup { get { return AiGroups.Count > 0 ? AiGroups[0].Group : null; } }
        public bool AiGateMissing { get { return AiGroups.Any(a => a.Missing); } }

        YamlItem _res;
        List<YamlItem> _exits = new List<YamlItem>();
        List<YamlItem> _proxies, _groups;
        readonly List<int> _ruleLines = new List<int>();
        readonly List<string> _rules = new List<string>();
        int _rulesKey;

        public bool Dirty { get { return Changes.Count > 0; } }
        public IEnumerable<string> ProxyNames { get { return (_proxies ?? new List<YamlItem>()).Select(p => p.Name); } }
        public IEnumerable<string> GroupNames { get { return (_groups ?? new List<YamlItem>()).Select(g => g.Name); } }

        public ProfileEditor(string path, byte[] bytes)
        {
            FilePath = path;
            _originalBytes = bytes;
            _bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string text = new UTF8Encoding(false).GetString(bytes, _bom ? 3 : 0, bytes.Length - (_bom ? 3 : 0));
            _newline = text.Contains("\r\n") ? "\r\n" : "\n";
            _lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            Analyze();
        }

        public static ProfileEditor Load(string path) { return new ProfileEditor(path, File.ReadAllBytes(path)); }

        public string ToText() { return string.Join(_newline, _lines); }

        public byte[] ToBytes()
        {
            byte[] body = new UTF8Encoding(false).GetBytes(ToText());
            if (!_bom) return body;
            var all = new byte[body.Length + 3];
            all[0] = 0xEF; all[1] = 0xBB; all[2] = 0xBF;
            Buffer.BlockCopy(body, 0, all, 3, body.Length);
            return all;
        }

        public byte[] OriginalBytes { get { return _originalBytes; } }

        /// <summary>True when the file on disk is no longer what this editor loaded.</summary>
        public bool ChangedOnDisk()
        {
            try { return !File.ReadAllBytes(FilePath).SequenceEqual(_originalBytes); }
            catch { return true; }
        }

        // ------------------------------------------------------------ edits

        /// <summary>
        /// Adds a jump. The same account on the same server is refused; another account on
        /// the same server (its own password or uuid) is added, since one account can expire
        /// or run out while the other still works. Returns the jump it shares the server with, or null.
        /// </summary>
        public string AddJump(JumpNode n)
        {
            RequireJumps();
            string sameServer = null;
            foreach (JumpEntry j in Jumps)
            {
                if (!j.IsProxy || j.Dead || !string.Equals(j.Server, n.Host, StringComparison.OrdinalIgnoreCase) ||
                    j.Port != n.Port || !string.Equals(j.Type, n.Protocol, StringComparison.OrdinalIgnoreCase)) continue;
                if (SameAccount(Proxy(j.Name), n))
                    throw new InvalidOperationException(L.T("该跳板已在列表中（「", "This jump is on the list already (\"") + j.Name + L.T("」，服务器和密码均相同）", "\", same server and password)"));
                if (sameServer == null) sameServer = j.Name;
            }
            var used = new HashSet<string>(AllNames(), StringComparer.OrdinalIgnoreCase);
            foreach (string r in new[] { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" }) used.Add(r);
            string baseName = Regex.Replace(n.Name ?? "", @"\s+", " ").Trim();
            if (baseName.Length == 0) baseName = "跳板";
            if (baseName.Length > 40) baseName = baseName.Substring(0, 40).Trim();
            string name = baseName;
            for (int k = 2; used.Contains(name); k++) name = baseName + "-" + k;
            n.Name = name;

            int indent = _proxies.Count > 0 ? _proxies[0].Indent : 2;
            List<string> block = n.ToYaml().TrimEnd('\n').Split('\n')
                .Select(l => new string(' ', indent) + l.Substring(2)).ToList();
            _lines.InsertRange(JumpInsertPoint(), block);
            Analyze();
            YamlItem jg = Group(JumpGroup);
            // before the auto group and the dead node: the real jumps stay together at the top
            AddMember(jg, name, jg.Members.FindIndex(m => Jumps.Any(j => (j.Dead || j.Auto) && j.Name == m)));
            Analyze();
            // a new jump joins 跳板自动切换 too (last: the order is the order of preference)
            if (AutoJumpGroup != null)
            {
                AddMember(Group(AutoJumpGroup), name, -1);
                Analyze();
            }
            Changes.Add(L.T("添加跳板「", "Add jump \"") + name + L.T("」（", "\" (") + n.Summary + (sameServer != null ? L.T("，与「", ", on the same server as \"") + sameServer + L.T("」为同一服务器、不同账号", "\" with another account") : "") + L.T("）", ")"));
            return sameServer;
        }

        /// <summary>
        /// A jump's settings replaced by a newer copy of it (its subscription was downloaded again): same
        /// name and the same place in every group, only the node's own lines change. False when they
        /// are the same already. <paramref name="n"/>'s name is not used and is left as it was.
        /// </summary>
        public bool UpdateJump(string name, JumpNode n)
        {
            RequireJumps();
            JumpEntry e = Jumps.FirstOrDefault(j => j.Name == name);
            YamlItem p = e != null && e.IsProxy && !e.Dead && !e.Auto ? Proxy(name) : null;
            if (p == null) throw new InvalidOperationException(L.T("跳板组中没有节点「", "The jump group has no node \"") + name + L.T("」", "\""));
            string own = n.Name;
            List<string> block;
            try
            {
                n.Name = name;
                block = n.ToYaml().TrimEnd('\n').Split('\n').Select(l => new string(' ', p.Indent) + l.Substring(2)).ToList();
            }
            finally { n.Name = own; }
            if (_lines.GetRange(p.Start, p.ContentEnd - p.Start).SequenceEqual(block)) return false;
            int start = p.Start, count = p.ContentEnd - p.Start;
            Mutate(() =>
            {
                _lines.RemoveRange(start, count);
                _lines.InsertRange(start, block);
                Analyze();
                if (Problem != null || !Jumps.Any(j => j.Name == name && j.IsProxy))
                    throw new InvalidOperationException(L.T("更新跳板失败：", "Updating the jump failed: ") + (Problem ?? name));
            });
            Changes.Add(L.T("更新跳板「", "Update jump \"") + name + L.T("」（订阅中的设置已变化：", "\" (its settings changed in the subscription: ") + n.Summary + L.T("）", ")"));
            return true;
        }

        /// <summary>Same credential: the uuid (vless, vmess) or the password (the others).</summary>
        static bool SameAccount(YamlItem p, JumpNode n)
        {
            if (p == null) return true;
            foreach (string key in new[] { "uuid", "password" })
            {
                string mine = n.Field(key);
                if (mine != null) return mine == p.Get(key);
            }
            return true;
        }

        /// <summary>
        /// Makes 「只用跳板」 possible: puts the jump group itself into the exit group, so
        /// selecting it there sends traffic out through the jump in use (本机 → 跳板 → 网站),
        /// without a residential. Which jump stays one choice, in the jump group. The
        /// residentials stay. Jump nodes an earlier build put in the exit group one by one
        /// are replaced by the group.
        /// </summary>
        public void AddJumpOnlyOption()
        {
            RequireJumps();
            if (JumpOnlyOption && LegacyJumpExits.Count == 0) throw new InvalidOperationException(L.T("已支持「直连」（只经过跳板）", "Direct (through the jump only) is available already"));
            YamlItem eg = Group(ExitGroup);
            string type = eg.Get("type");
            if (!string.Equals(type, "select", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」是 ", "\" is of type ") + (type.Length > 0 ? type : L.T("未知", "unknown")) +
                    L.T(" 类型，包含多项时会自动切换 IP。如需「直连」（只经过跳板），请先在 Clash Verge 中将该组改为 select（手动选择）", ", which changes IP by itself when it holds several. For Direct (through the jump only), first change this group to select (manual) in Clash Verge"));
            var legacy = new List<string>(LegacyJumpExits);
            bool had = JumpOnlyOption;
            Mutate(() =>
            {
                if (legacy.Count > 0)
                {
                    RemoveExitMembers(legacy);
                    Analyze();
                    if (Problem != null) throw new InvalidOperationException(L.T("添加「直连」失败：", "Adding Direct failed: ") + Problem);
                }
                if (!had) AddMember(Group(ExitGroup), JumpGroup, -1);
                Analyze();
                if (Problem != null || !JumpOnlyOption || LegacyJumpExits.Count > 0)
                    throw new InvalidOperationException(L.T("添加「直连」失败：", "Adding Direct failed: ") + (Problem ?? L.T("海外出口组不匹配", "the overseas exit group does not match")));
            });
            if (!had) Changes.Add(L.T("添加出口方式「直连」（只经过跳板：在海外出口组中加入「", "Add the Direct mode (through the jump only: the overseas exit group gets the \"") + JumpGroup + L.T("」组）", "\" group)"));
            if (legacy.Count > 0)
                Changes.Add(L.T("海外出口组中单独放置的跳板「", "Jumps placed on their own in the overseas exit group (\"") + string.Join(L.T("」「", "\", \""), legacy) + L.T("」已移除（旧写法，现由「", "\") removed (the old way; now the \"") + JumpGroup + L.T("」组代替）", "\" group does it)"));
        }

        /// <summary>Takes 「只用跳板」 out again: the jump group (and any jump node) leaves the exit group.</summary>
        public void RemoveJumpOnlyOption()
        {
            RequireOk();
            if (!JumpOnlyOption && LegacyJumpExits.Count == 0) throw new InvalidOperationException(L.T("当前没有「直连」", "There is no Direct now"));
            if (_exits.Count == 0) throw new InvalidOperationException(L.T("尚未添加住宅出口，无法移除「直连」（请先在「住宅出口」中添加住宅）", "There is no residential exit yet, so Direct cannot go (add a residential under Residential exits first)"));
            var names = new List<string>(LegacyJumpExits);
            if (JumpOnlyOption) names.Add(JumpGroup);
            Mutate(() =>
            {
                RemoveExitMembers(names);
                Analyze();
                if (Problem != null || JumpOnlyOption || LegacyJumpExits.Count > 0)
                    throw new InvalidOperationException(L.T("移除「直连」失败：", "Removing Direct failed: ") + (Problem ?? L.T("仍在海外出口组中", "it is still in the overseas exit group")));
            });
            Changes.Add(L.T("移除出口方式「直连」（海外出口组中只保留住宅）", "Remove the Direct mode (only residentials stay in the overseas exit group)"));
        }

        /// <summary>Removes members from the exit group (the nodes and groups themselves stay).</summary>
        void RemoveExitMembers(ICollection<string> names)
        {
            YamlItem g = Group(ExitGroup);
            if (g.MembersFlowLine >= 0) RewriteFlowMembers(g.MembersFlowLine, g.Members.Where(m => !names.Contains(m)).ToList());
            else
                for (int i = g.Members.Count - 1; i >= 0; i--)
                    if (names.Contains(g.Members[i])) _lines.RemoveAt(g.MemberLines[i]);
        }

        public void RemoveJump(string name)
        {
            RequireJumps();
            JumpEntry e = Jumps.FirstOrDefault(j => j.Name == name);
            if (e == null) throw new InvalidOperationException(L.T("跳板组中没有「", "The jump group has no \"") + name + L.T("」", "\""));
            if (e.Dead) throw new InvalidOperationException(L.T("「", "\"") + name + L.T("」是验收测试 9 使用的失效节点，不可删除", "\" is the dead node for acceptance check 9 and cannot be deleted"));
            if (e.Auto) { RemoveAutoJump(); return; }
            if (Jumps.Count(j => !j.Dead && !j.Auto) <= 1) throw new InvalidOperationException(L.T("至少需要保留一个跳板", "At least one jump must stay"));
            if (_rules.Any(r => RuleTarget(r) == name))
                throw new InvalidOperationException(L.T("有规则直接指向「", "A rule points straight at \"") + name + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            YamlItem p = e.IsProxy ? Proxy(name) : null;
            if (p != null && _proxies.Any(x => x != p && x.Get("dialer-proxy") == name))
                throw new InvalidOperationException(L.T("有节点将「", "A node uses \"") + name + L.T("」用作 dialer-proxy，此类配置请在 Clash Verge 中手动修改", "\" as its dialer-proxy; change a profile like this in Clash Verge by hand"));

            var deletes = new List<int>();
            foreach (YamlItem g in _groups)
            {
                if (!g.Members.Contains(name)) continue;
                if (g.Members.Count == 1) throw new InvalidOperationException(L.T("组「", "The group \"") + g.Name + L.T("」中只剩「", "\" holds only \"") + name + L.T("」，删除后该组将为空", "\", so deleting it would leave the group empty"));
                if (g.MembersFlowLine >= 0) RewriteFlowMembers(g.MembersFlowLine, g.Members.Where(m => m != name).ToList());
                else for (int i = 0; i < g.Members.Count; i++) if (g.Members[i] == name) deletes.Add(g.MemberLines[i]);
            }
            if (p != null) for (int i = p.Start; i < p.ContentEnd; i++) deletes.Add(i);
            bool wasExit = LegacyJumpExits.Contains(name);
            foreach (int i in deletes.Distinct().OrderByDescending(x => x)) _lines.RemoveAt(i);
            Analyze();
            Changes.Add(L.T("删除跳板「", "Delete jump \"") + name + L.T("」", "\"") + (wasExit ? L.T("（同时从海外出口组移除）", " (also out of the overseas exit group)") : ""));
        }

        /// <summary>
        /// 跳板自动切换: adds a fallback group of the jump nodes (in the jump group's order) right
        /// after the jump group, and puts it into the jump group before the dead node. Selecting
        /// it there is what turns it on; the jump group stays a select group, so acceptance
        /// check 9 can still pick the dead node. Returns the group's name.
        /// </summary>
        public string AddAutoJump()
        {
            RequireJumps();
            if (AutoJumpGroup != null) throw new InvalidOperationException(L.T("已启用跳板自动切换", "Automatic jump switching is there already"));
            YamlItem jg = Group(JumpGroup);
            if (!string.Equals(jg.Get("type"), "select", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.T("跳板组「", "The jump group \"") + JumpGroup + L.T("」不是 select 类型，无法添加自动切换", "\" is not a select group, so automatic switching cannot be added"));
            List<string> real = Jumps.Where(j => !j.Dead && !j.Auto && j.IsProxy).Select(j => j.Name).ToList();
            if (real.Count < 2) throw new InvalidOperationException(L.T("至少需要两个跳板才能自动切换", "Automatic switching needs at least two jumps"));
            if (jg.Flow) throw new InvalidOperationException(L.T("跳板组的写法无法识别，此类配置请在 Clash Verge 中手动修改", "The jump group is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
            var used = new HashSet<string>(AllNames(), StringComparer.OrdinalIgnoreCase);
            foreach (string r in new[] { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" }) used.Add(r);
            bool cn = Regex.IsMatch(JumpGroup, @"[^\x00-\x7F]");
            string name = UniqueName(cn ? "自动跳板" : "JumpAuto", used);
            string pad = new string(' ', jg.Indent), pad2 = new string(' ', KeyCol(jg));
            var block = new List<string>
            {
                pad + "- name: " + Yaml.Q(name),
                pad2 + "type: fallback",
                pad2 + "url: " + Yaml.Q(AutoJumpUrl),
                pad2 + "interval: " + AutoJumpInterval.ToString(CultureInfo.InvariantCulture),
                pad2 + "proxies:",
            };
            foreach (string j in real) block.Add(pad2 + "  - " + Yaml.Q(j));
            int at = jg.ContentEnd;
            string before = ToText();
            Mutate(() =>
            {
                _lines.InsertRange(at, block);
                Analyze();
                YamlItem g = Group(JumpGroup);
                AddMember(g, name, g.Members.FindIndex(m => Jumps.Any(j => j.Dead && j.Name == m)));
                Analyze();
                if (Problem != null || JumpProblem != null || AutoJumpGroup != name)
                    throw new InvalidOperationException(L.T("添加跳板自动切换失败：", "Adding automatic jump switching failed: ") + (Problem ?? JumpProblem ?? L.T("跳板组不匹配", "the jump group does not match")));
            });
            Changes.Add(AutoOnText);
            _autoAdded = Tuple.Create(before, Changes[Changes.Count - 1]);
            return name;
        }

        public static readonly string AutoOnText = L.T("开启跳板自动切换", "Turn automatic jump switching on");

        /// <summary>跳板自动切换 was added in this session and not taken out again (its change is listed).</summary>
        public bool AutoJumpAddedNow { get { return _autoAdded != null && AutoJumpGroup != null; } }

        /// <summary>The jumps in their order (not the dead node, not 自动切换): the order 自动切换 tries them in.</summary>
        public List<string> JumpOrder { get { return Jumps.Where(j => !j.Dead && !j.Auto).Select(j => j.Name).ToList(); } }

        // The order before the first move in this session, and the change that lists the new one.
        List<string> _orderBefore;
        string _orderChange;

        /// <summary>
        /// Moves a jump to place <paramref name="to"/> of <see cref="JumpOrder"/>: in the jump group
        /// and in 跳板自动切换 (which uses the first that works, in this order). Other members (the
        /// auto group, the dead node) keep their places.
        /// </summary>
        public void MoveJump(string name, int to)
        {
            RequireJumps();
            List<string> order = JumpOrder;
            int from = order.IndexOf(name);
            if (from < 0) throw new InvalidOperationException(L.T("跳板组中没有「", "The jump group has no \"") + name + L.T("」", "\""));
            to = Math.Max(0, Math.Min(order.Count - 1, to));
            if (to == from) return;
            if (_orderBefore == null) _orderBefore = order.ToList();
            order.RemoveAt(from);
            order.Insert(to, name);
            Mutate(() =>
            {
                foreach (string gname in new[] { JumpGroup, AutoJumpGroup })
                {
                    if (gname == null) continue;
                    YamlItem g = Group(gname);
                    if (g.Flow) throw new InvalidOperationException(L.T("「", "\"") + gname + L.T("」的写法无法识别，此类配置请在 Clash Verge 中手动修改", "\" is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
                    // the members that are jumps take the new order, in the places jumps had
                    Queue<string> next = new Queue<string>(order.Where(g.Members.Contains));
                    List<string> members = g.Members.Select(m => order.Contains(m) ? next.Dequeue() : m).ToList();
                    if (g.MembersFlowLine >= 0) RewriteFlowMembers(g.MembersFlowLine, members);
                    else
                        for (int i = 0; i < members.Count; i++)
                        {
                            if (members[i] == g.Members[i]) continue;
                            int line = g.MemberLines[i];
                            _lines[line] = Regex.Match(_lines[line], @"^\s*-\s*").Value + Yaml.Q(members[i]);
                        }
                }
                Analyze();
                if (Problem != null || JumpProblem != null || !JumpOrder.SequenceEqual(order))
                    throw new InvalidOperationException(L.T("调整跳板顺序失败：", "Moving the jump failed: ") + (Problem ?? JumpProblem ?? L.T("顺序不匹配", "the order does not match")));
            });
            // One change for all the moves; none when the jumps from before are back in their order.
            if (_orderChange != null) Changes.Remove(_orderChange);
            _orderChange = null;
            List<string> now = JumpOrder.Where(_orderBefore.Contains).ToList();
            if (!now.SequenceEqual(_orderBefore.Where(now.Contains)))
            {
                _orderChange = L.T("调整跳板顺序：", "Jump order: ") + string.Join(L.T("、", ", "), JumpOrder);
                Changes.Add(_orderChange);
            }
        }

        /// <summary>Takes 跳板自动切换 out: its group leaves the jump group and the profile (the jumps stay).</summary>
        public void RemoveAutoJump()
        {
            RequireJumps();
            string name = AutoJumpGroup;
            if (name == null) throw new InvalidOperationException(L.T("当前没有跳板自动切换", "There is no automatic jump switching now"));
            YamlItem auto = Group(name), jg = Group(JumpGroup);
            if (_rules.Any(r => RuleTarget(r) == name) || _proxies.Any(p => p.Get("dialer-proxy") == name) ||
                _groups.Any(g => g != jg && g.Members.Contains(name)) || UsedOutsideSections(name))
                throw new InvalidOperationException(L.T("配置中其他位置也引用了「", "Another part of the profile uses \"") + name + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            if (auto.Flow) throw new InvalidOperationException(L.T("「", "\"") + name + L.T("」的写法无法识别，此类配置请在 Clash Verge 中手动修改", "\" is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
            Mutate(() =>
            {
                var deletes = new List<int>();
                for (int i = auto.Start; i < auto.ContentEnd; i++) deletes.Add(i);
                if (jg.MembersFlowLine >= 0) RewriteFlowMembers(jg.MembersFlowLine, jg.Members.Where(m => m != name).ToList());
                else for (int i = 0; i < jg.Members.Count; i++) if (jg.Members[i] == name) deletes.Add(jg.MemberLines[i]);
                foreach (int i in deletes.Distinct().OrderByDescending(x => x)) _lines.RemoveAt(i);
                Analyze();
                if (Problem != null || JumpProblem != null || AutoJumpGroup != null)
                    throw new InvalidOperationException(L.T("移除跳板自动切换失败：", "Removing automatic jump switching failed: ") + (Problem ?? JumpProblem ?? L.T("仍在跳板组中", "it is still in the jump group")));
            });
            // Added and taken out again in this session: no change at all.
            if (_autoAdded != null && Changes.Remove(_autoAdded.Item2))
            {
                _autoAdded = null;
                return;
            }
            Changes.Add(L.T("移除跳板自动切换", "Remove automatic jump switching"));
        }

        // The text before AddAutoJump and the change it listed (see RemoveAutoJump).
        Tuple<string, string> _autoAdded;

        /// <summary>
        /// 省流 on: a rule per <see cref="SaverDomains"/> entry to the jump group, right before the
        /// geolocation-!cn rule (after the UDP rules, so overseas UDP is still refused first), or
        /// before MATCH when there is none. Chained only: without a jump there is nothing cheaper.
        /// </summary>
        public void AddSaver()
        {
            RequireJumps();
            if (SaverOn) throw new InvalidOperationException(L.T("已开启省流", "Saving is on already"));
            string before = ToText();
            Mutate(() =>
            {
                string prefix = Regex.Match(_lines[_ruleLines[0]], @"^\s*-\s*").Value;
                string pad = Regex.Match(prefix, @"^\s*").Value;
                int at = _ruleLines[_ruleLines.Count - 1];
                for (int i = 0; i < _rules.Count; i++)
                    if (Regex.IsMatch(_rules[i], @"^GEOSITE\s*,\s*geolocation-!cn\s*,", RegexOptions.IgnoreCase)) { at = _ruleLines[i]; break; }
                var block = new List<string> { pad + SaverMark + ": video and download sites go through the jump only, not the residential" };
                foreach (string d in SaverDomains)
                {
                    string rule = "DOMAIN-SUFFIX," + d + "," + JumpGroup;
                    block.Add(prefix + (rule.Contains("#") || rule.Contains(": ") ? Yaml.Q(rule) : rule));
                }
                _lines.InsertRange(at, block);
                Analyze();
                if (Problem != null || !SaverOn) throw new InvalidOperationException(L.T("开启省流失败：", "Turning saving on failed: ") + (Problem ?? L.T("规则未写入", "the rules did not go in")));
            });
            Changes.Add(L.T("开启省流：视频和下载网站只经过跳板，不经过住宅", "Turn saving on: video and download sites go through the jump only, not the residential"));
            _saverAdded = Tuple.Create(before, Changes[Changes.Count - 1]);
        }

        /// <summary>省流 off: its rules (and the comment above them) leave the profile.</summary>
        public void RemoveSaver()
        {
            RequireOk();
            if (!SaverOn) throw new InvalidOperationException(L.T("当前未开启省流", "Saving is not on"));
            Mutate(() =>
            {
                DeleteSaverLines();
                Analyze();
                if (Problem != null || SaverOn) throw new InvalidOperationException(L.T("关闭省流失败：", "Turning saving off failed: ") + (Problem ?? L.T("规则仍在配置中", "the rules are still there")));
            });
            if (_saverAdded != null && ToText() == _saverAdded.Item1 && Changes.Count > 0 && Changes[Changes.Count - 1] == _saverAdded.Item2)
            {
                Changes.RemoveAt(Changes.Count - 1);
                _saverAdded = null;
                return;
            }
            Changes.Add(L.T("关闭省流：视频和下载网站恢复经过住宅", "Turn saving off: video and download sites go through the residential again"));
        }

        Tuple<string, string> _saverAdded;

        void DeleteSaverLines()
        {
            var deletes = new HashSet<int>(_saverLines);
            int rulesEnd = SectionEnd(_rulesKey);
            for (int i = _rulesKey + 1; i < rulesEnd; i++)
                if (IsSaverMark(_lines[i])) deletes.Add(i);
            foreach (int i in deletes.OrderByDescending(x => x)) _lines.RemoveAt(i);
        }

        /// <summary>
        /// AI 闸门 for a profile from before it (or from before some of its services): for each missing
        /// service a select group named after it of [the exit group, REJECT], after the group of the
        /// service before it (or right after the exit group), and its rules pointed at it: the rules
        /// there, or new ones after the other AI rules at the top. The exit group comes first, so a core
        /// that starts without a remembered choice lets them through as before.
        /// </summary>
        public List<string> AddAiGates()
        {
            RequireOk();
            List<AiService> missing = AiGroups.Where(a => a.Missing).Select(a => a.Service).ToList();
            if (missing.Count == 0)
                throw new InvalidOperationException(ClaudeGroup != null ? L.T("已存在 AI 服务策略组", "The AI service groups are there already") : L.T("Claude 的规则不指向海外出口组，此类配置请在 Clash Verge 中手动修改", "The Claude rules do not point at the overseas exit group; change a profile like this in Clash Verge by hand"));
            YamlItem eg = Group(ExitGroup);
            if (eg == null || eg.Flow) throw new InvalidOperationException(L.T("海外出口组的写法无法识别，此类配置请在 Clash Verge 中手动修改", "The overseas exit group is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
            var names = new List<string>();
            Mutate(() =>
            {
                foreach (AiService s in missing) names.Add(AddAiGate(s));
            });
            Changes.Add(L.T("添加 AI 服务策略组（", "Add the AI service groups (") + AiService.Names(missing) +
                        L.T("）：出口 IP 变化后可单独暂停这些服务的连接，确认新 IP 后恢复", "): when the exit IP changes, their connections alone can wait until the new IP is confirmed"));
            return names;
        }

        /// <summary>One service's group and rules (inside <see cref="Mutate"/>); its group's name.</summary>
        string AddAiGate(AiService s)
        {
            AiGroupInfo info = AiGroups.First(a => a.Service == s);
            YamlItem eg = Group(ExitGroup);
            var used = new HashSet<string>(AllNames(), StringComparer.OrdinalIgnoreCase);
            foreach (string r in new[] { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" }) used.Add(r);
            string name = UniqueName(s.Name, used);
            string pad = new string(' ', eg.Indent), pad2 = new string(' ', KeyCol(eg));
            var block = new List<string>
            {
                pad + "- name: " + Yaml.Q(name),
                pad2 + "type: select",
                pad2 + "proxies:",
                pad2 + "  - " + Yaml.Q(ExitGroup),
                pad2 + "  - REJECT",
            };
            // after the group of the nearest service before this one that has a group, else the exit group
            YamlItem anchor = eg;
            foreach (AiGroupInfo a in AiGroups)
            {
                if (a.Service == s) break;
                if (a.Group != null && Group(a.Group) != null && !Group(a.Group).Flow) anchor = Group(a.Group);
            }
            int groupAt = anchor.ContentEnd;
            if (info.NoRules)
            {
                // after the last rule of any AI service (the top of the rules), else first
                int ruleAt = _ruleLines[0];
                for (int i = 0; i < _rules.Count; i++)
                    if (AiService.All.Any(x => x.IsRule(_rules[i]))) ruleAt = _ruleLines[i] + 1;
                string prefix = Regex.Match(_lines[_ruleLines[0]], @"^\s*-\s*").Value;
                var rules = s.Domains.Select(d => prefix + "DOMAIN-SUFFIX," + d + "," + name).ToList();
                // the later place first, so the earlier insert does not move it
                if (ruleAt >= groupAt) { _lines.InsertRange(ruleAt, rules); _lines.InsertRange(groupAt, block); }
                else { _lines.InsertRange(groupAt, block); _lines.InsertRange(ruleAt, rules); }
            }
            else
            {
                // the rules first: they come after the groups, so inserting the block does not move them
                for (int i = 0; i < _rules.Count; i++)
                    if (s.IsRule(_rules[i]) && RuleTarget(_rules[i]) == ExitGroup) RetargetRule(_ruleLines[i], name);
                _lines.InsertRange(groupAt, block);
            }
            Analyze();
            AiGroupInfo now = AiGroups.First(a => a.Service == s);
            if (Problem != null || now.Group != name)
                throw new InvalidOperationException(L.T("添加 " + s.Name + " 策略组失败：", "Adding the " + s.Name + " group failed: ") + (Problem ?? L.T("规则未指向新组", "the rules do not point at the new group")));
            return name;
        }

        /// <summary>Replaces the first (usually the only) residential exit.</summary>
        public void ReplaceExit(Residential r)
        {
            RequireOk();
            if (_exits.Count == 0) throw new InvalidOperationException(L.T("没有可更换的住宅出口（当前为直连，只经过跳板），请使用「添加为新出口」", "There is no residential exit to replace (it is Direct now, through the jump only); use Add as new exit"));
            ReplaceExit(ExitName, r);
        }

        /// <summary>
        /// Points one residential exit at another SOCKS5. Keeps its name and its
        /// dialer-proxy, so the exit group, the chain, the selection and the tests stay the same.
        /// The old address keeps its route rule (a browser may still use it).
        /// </summary>
        public void ReplaceExit(string name, Residential r)
        {
            RequireOk();
            YamlItem p = _exits.FirstOrDefault(x => x.Name == name);
            if (p == null) throw new InvalidOperationException(L.T("住宅出口中没有「", "Residential exits have no \"") + name + L.T("」", "\""));
            if (SameServer(p, r) && r.Password == p.Get("password") && string.Equals(p.Get("type"), r.Type, StringComparison.OrdinalIgnoreCase) && (p.Get("tls") == "true") == r.Tls)
                throw new InvalidOperationException(L.T("与「", "It is set up exactly like \"") + name + L.T("」当前的设置完全相同", "\" already"));
            YamlItem dup = _exits.FirstOrDefault(x => x != p && SameServer(x, r));
            if (dup != null) throw new InvalidOperationException(L.T("该住宅已是住宅出口「", "This residential is already the residential exit \"") + dup.Name + L.T("」", "\""));
            List<string> block = ExitBlock(p, p.Name, r);
            Mutate(() =>
            {
                _lines.RemoveRange(p.Start, p.ContentEnd - p.Start);
                _lines.InsertRange(p.Start, block);
                Analyze();
                if (!Routes.Any(x => SameHost(x.Host, r.Host)))
                {
                    InsertRoute(r.Host);
                    Analyze();
                }
                if (Problem != null) throw new InvalidOperationException(L.T("更换住宅出口失败：", "Replacing the residential exit failed: ") + Problem);
            });
            string hp = r.Host + ":" + r.Port.ToString(CultureInfo.InvariantCulture);
            Changes.Add(Exits.Count > 1 ? L.T("住宅出口「", "Residential exit \"") + name + L.T("」更换为 ", "\" becomes ") + hp : L.T("住宅出口更换为 ", "Residential exit becomes ") + hp);
        }

        /// <summary>
        /// Adds another residential to the exit group, written like the first one
        /// (same dialer-proxy, so the same chain). It is not used until it is selected;
        /// the exit group must be a select group so nothing switches IP by itself.
        /// The first one of a 「只用跳板」 deploy goes through the jump group, after the jumps.
        /// </summary>
        public string AddExit(Residential r)
        {
            RequireOk();
            if (_exits.Count == 0) RequireJumps();
            YamlItem eg = Group(ExitGroup);
            string type = eg.Get("type");
            if (!string.Equals(type, "select", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.T("海外出口组「", "The overseas exit group \"") + ExitGroup + L.T("」是 ", "\" is of type ") + (type.Length > 0 ? type : L.T("未知", "unknown")) +
                    L.T(" 类型，包含多个住宅时会自动切换 IP。如需添加住宅出口，请先在 Clash Verge 中将该组改为 select（手动选择）", ", which changes IP by itself when it holds several residentials. To add a residential exit, first change this group to select (manual) in Clash Verge"));
            YamlItem dup = _exits.FirstOrDefault(x => SameServer(x, r));
            if (dup != null) throw new InvalidOperationException(L.T("该住宅已是住宅出口「", "This residential is already the residential exit \"") + dup.Name + L.T("」", "\""));

            var used = new HashSet<string>(AllNames(), StringComparer.OrdinalIgnoreCase);
            foreach (string s in new[] { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" }) used.Add(s);
            // The template's name, or 住宅 when the deploy used Chinese names (跳板 / 海外出口).
            string baseName = _res != null ? Regex.Replace(ExitName, @"-\d+$", "")
                            : Regex.IsMatch(ExitGroup + JumpGroup, @"[^\x00-\x7F]") ? "住宅" : "ResidentialSOCKS5";
            string name = UniqueName(baseName.Length > 0 ? baseName : "住宅", used);
            int at;
            List<string> block;
            if (_res != null)
            {
                at = _exits.OrderBy(x => x.Start).Last().ContentEnd;
                block = ExitBlock(_res, name, r);
            }
            else
            {
                YamlItem like = _proxies.First(p => Jumps.Any(j => j.Name == p.Name && !j.Dead));
                at = JumpInsertPoint();
                block = ExitBlock(like, name, r);
                block.RemoveAll(l => Regex.IsMatch(l, @"^\s*(udp|dialer-proxy):"));
                string pad2 = new string(' ', KeyCol(like));
                block.Add(pad2 + "udp: false");
                block.Add(pad2 + "dialer-proxy: " + Yaml.Q(JumpGroup));
            }
            Mutate(() =>
            {
                _lines.InsertRange(at, block);
                Analyze();
                YamlItem g = Group(ExitGroup);
                // After the last residential, before 「只用跳板」.
                AddMember(g, name, g.Members.FindIndex(m => !Exits.Any(x => x.Name == m)));
                Analyze();
                if (Problem == null && !Routes.Any(x => SameHost(x.Host, r.Host)))
                {
                    InsertRoute(r.Host);
                    Analyze();
                }
                if (Problem != null || !Exits.Any(x => x.Name == name))
                    throw new InvalidOperationException(L.T("添加住宅出口失败：", "Adding the residential exit failed: ") + (Problem ?? L.T("海外出口组不匹配", "the overseas exit group does not match")));
            });
            Changes.Add(L.T("添加住宅出口「", "Add residential exit \"") + name + L.T("」（", "\" (") + r.Host + ":" + r.Port.ToString(CultureInfo.InvariantCulture) + L.T("）", ")"));
            return name;
        }

        /// <summary>
        /// Removes one residential from the exit group (at least one stays, unless
        /// 「只用跳板」 is there to fall back on). Its address keeps its route rule, like a
        /// replaced exit.
        /// </summary>
        public void RemoveExit(string name)
        {
            RequireOk();
            if (name == JumpGroup || LegacyJumpExits.Contains(name)) { RemoveJumpOnlyOption(); return; }
            YamlItem p = _exits.FirstOrDefault(x => x.Name == name);
            if (p == null) throw new InvalidOperationException(L.T("住宅出口中没有「", "Residential exits have no \"") + name + L.T("」", "\""));
            if (_exits.Count <= 1 && !JumpOnlyOption)
                throw new InvalidOperationException(L.T("至少需要保留一个住宅出口（如需更换为其他住宅，请使用「更换选中的」）", "At least one residential exit must stay (to switch to another residential, use Replace selected)"));
            YamlItem eg = Group(ExitGroup);
            if (UsedElsewhere(name, eg))
                throw new InvalidOperationException(L.T("「", "\"") + name + L.T("」在其他位置也被引用（其他组、规则或 DNS），此类配置请在 Clash Verge 中手动修改", "\" is used elsewhere too (other groups, rules or DNS); change a profile like this in Clash Verge by hand"));
            string hp = p.Get("server") + ":" + p.Port.ToString(CultureInfo.InvariantCulture);
            Mutate(() =>
            {
                var deletes = new List<int>();
                if (eg.MembersFlowLine >= 0) RewriteFlowMembers(eg.MembersFlowLine, eg.Members.Where(m => m != name).ToList());
                else deletes.Add(eg.MemberLines[eg.Members.IndexOf(name)]);
                for (int i = p.Start; i < p.ContentEnd; i++) deletes.Add(i);
                foreach (int i in deletes.Distinct().OrderByDescending(x => x)) _lines.RemoveAt(i);
                Analyze();
                if (Problem != null || Exits.Any(x => x.Name == name))
                    throw new InvalidOperationException(L.T("删除住宅出口失败：", "Deleting the residential exit failed: ") + (Problem ?? L.T("仍在海外出口组中", "it is still in the overseas exit group")));
            });
            Changes.Add(L.T("删除住宅出口「", "Delete residential exit \"") + name + L.T("」（", "\" (") + hp + L.T("）", ")"));
        }

        public string AddRoute(string input)
        {
            RequireOk();
            string host = RouteHost(input);
            if (Routes.Any(x => SameHost(x.Host, host))) throw new InvalidOperationException(host + L.T(" 已在列表中", " is on the list already"));
            InsertRoute(host);
            Analyze();
            Changes.Add(L.T("添加住宅地址 ", "Add residential address ") + host);
            return host;
        }

        public const string UdpNtpRule = "AND,((NETWORK,UDP),(DST-PORT,123)),DIRECT";
        public const string UdpOverseasRule = "AND,((NETWORK,UDP),(GEOSITE,geolocation-!cn)),REJECT";
        public const string UdpRejectRule = "NETWORK,UDP,REJECT";

        static bool IsUdpReject(string rule)
        {
            return Regex.IsMatch(rule, @"^NETWORK\s*,\s*UDP\s*,\s*REJECT(-DROP)?\s*$", RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// Adds the UDP rules of config\guard*.example.yaml to a profile made before them. The
        /// residential SOCKS5 is TCP only, and the core skips a rule whose proxy cannot carry
        /// UDP; past the last rule it sends the packet DIRECT. So QUIC, WebRTC and game traffic
        /// to overseas sites left with the real IP. After this, UDP that would go overseas is
        /// refused (right before the geolocation-!cn rule, and right before MATCH for the rest);
        /// NTP stays direct so Windows keeps its clock.
        /// </summary>
        public void AddUdpGuard()
        {
            RequireOk();
            if (!UdpGuardMissing) throw new InvalidOperationException(L.T("已存在 UDP 防泄漏规则", "The UDP leak rules are there already"));
            Mutate(() =>
            {
                string prefix = Regex.Match(_lines[_ruleLines[0]], @"^\s*-\s*").Value;
                int geo = -1;
                for (int i = 0; i < _rules.Count; i++)
                    if (Regex.IsMatch(_rules[i], @"^GEOSITE\s*,\s*geolocation-!cn\s*,", RegexOptions.IgnoreCase)) { geo = _ruleLines[i]; break; }
                int match = _ruleLines[_ruleLines.Count - 1];
                _lines.Insert(match, prefix + UdpRejectRule);
                if (geo >= 0 && geo < match)
                {
                    _lines.Insert(geo, prefix + UdpOverseasRule);
                    _lines.Insert(geo, prefix + UdpNtpRule);
                }
                else _lines.Insert(match, prefix + UdpNtpRule);
                Analyze();
                if (Problem != null || UdpGuardMissing)
                    throw new InvalidOperationException(L.T("添加 UDP 规则失败：", "Adding the UDP rules failed: ") + (Problem ?? L.T("规则未写入", "the rules did not go in")));
            });
            Changes.Add(L.T("添加 UDP 防泄漏规则：拒绝发往海外的 UDP（QUIC、WebRTC 等），防止其绕过住宅或在代理之外泄漏真实 IP；时间同步（NTP）仍为直连", "Add the UDP leak rules: overseas UDP (QUIC, WebRTC and so on) is rejected, so it no longer goes around the residential or leaks the real IP outside the proxy; time sync (NTP) still goes direct"));
        }

        /// <summary>The sniffer block of config\guard*.example.yaml, one line each.</summary>
        public static readonly string[] SnifferBlock =
        {
            "sniffer:",
            "  enable: true",
            "  force-dns-mapping: true",
            "  parse-pure-ip: true",
            "  override-destination: false",
            "  sniff:",
            "    HTTP:",
            "      ports: [80, 8080-8880]",
            "    TLS:",
            "      ports: [443, 8443]",
            "    QUIC:",
            "      ports: [443, 8443]",
            "  skip-domain:",
            "    - \"+.push.apple.com\"",
        };

        /// <summary>
        /// Adds the templates' sniffer block to a profile made before it. Without it, a connection
        /// to a bare IP (a browser's own secure DNS, a program with hard-coded addresses) carries
        /// no domain: the Claude / ChatGPT / Gemini rules, saving and domestic DIRECT do not see
        /// it and it falls to MATCH. The core then reads the name from the TLS / HTTP / QUIC
        /// handshake for the rules; the destination address is left unchanged. Goes right
        /// before "dns:" (as in the templates), or at the end.
        /// </summary>
        public void AddSniffer()
        {
            RequireOk();
            if (!SnifferMissing) throw new InvalidOperationException(L.T("已存在嗅探设置", "The sniffer settings are there already"));
            Mutate(() =>
            {
                int at = FindTop("dns");
                var block = new List<string>(SnifferBlock);
                if (at < 0)
                {
                    while (_lines.Count > 0 && _lines[_lines.Count - 1].Trim().Length == 0) _lines.RemoveAt(_lines.Count - 1);
                    block.Insert(0, "");
                    block.Add("");
                    _lines.AddRange(block);
                }
                else
                {
                    block.Add("");
                    _lines.InsertRange(at, block);
                }
                Analyze();
                if (Problem != null || SnifferMissing)
                    throw new InvalidOperationException(L.T("添加嗅探设置失败：", "Adding the sniffer settings failed: ") + (Problem ?? L.T("设置未写入", "the settings did not go in")));
            });
            Changes.Add(L.T("开启域名嗅探：直连 IP 的连接（如浏览器自带的安全 DNS）也按域名匹配 Claude、ChatGPT、Gemini、省流和国内直连规则", "Turn on sniffing: connections made to a bare IP (such as a browser's own secure DNS) are matched by domain too, for the Claude, ChatGPT, Gemini, saving and domestic direct rules"));
        }

        public void RemoveRoute(string host)
        {
            RequireOk();
            RouteEntry r = Routes.FirstOrDefault(x => SameHost(x.Host, host));
            if (r == null) throw new InvalidOperationException(L.T("列表中没有 ", "The list has no ") + host);
            if (r.IsExit)
            {
                ExitEntry x = Exits.First(e => SameHost(e.Host, r.Host));
                throw new InvalidOperationException(L.T("这是住宅出口「", "This is the address of residential exit \"") + x.Name + L.T("」的地址，不可删除（更换或删除该住宅出口后方可删除）", "\" and cannot be deleted (replace or delete that residential exit first)"));
            }
            _lines.RemoveAt(r.Line);
            Analyze();
            Changes.Add(L.T("删除住宅地址 ", "Delete residential address ") + host);
        }

        /// <summary>
        /// Chain → direct, giving the layout of config\guard.direct.example.yaml: the
        /// residential exit loses its dialer-proxy, the residential route rules go
        /// DIRECT, and the jump group with its nodes and the dead node is removed (a
        /// node something else still uses stays). Refuses when anything other than
        /// the exit and those route rules uses the jump group.
        /// </summary>
        public void SwitchToDirect()
        {
            RequireJumps();
            if (_exits.Count == 0) throw new InvalidOperationException(L.T("尚未添加住宅出口，无法改为只用住宅（即本机直接连接住宅）。请先在「住宅出口」中添加住宅", "There is no residential exit yet, so Residential only is not possible (it means this PC connects to the residential directly). Add a residential under Residential exits first"));
            // 省流 sends sites to the jump group, which goes: its rules go first.
            bool saver = SaverOn;
            bool jumpOnly = JumpOnlyOption || LegacyJumpExits.Count > 0;
            // the subscription addresses' rules go to the jump group too: they go first (nothing better without a jump)
            bool subs = _subLines.Count > 0;
            Mutate(() =>
            {
                if (subs)
                {
                    DeleteSubscriptionLines();
                    Analyze();
                    if (Problem != null || _subLines.Count > 0) throw new InvalidOperationException(L.T("改为只用住宅失败：", "Switching to Residential only failed: ") + (Problem ?? L.T("订阅地址规则未能移除", "the subscription address rules could not be removed")));
                }
                if (saver)
                {
                    DeleteSaverLines();
                    Analyze();
                    if (Problem != null || SaverOn) throw new InvalidOperationException(L.T("改为只用住宅失败：", "Switching to Residential only failed: ") + (Problem ?? L.T("省流规则未能移除", "the saving rules could not be removed")));
                }
                if (jumpOnly)
                {
                    // 「只用跳板」 goes with the jumps.
                    var names = new List<string>(LegacyJumpExits);
                    if (JumpOnlyOption) names.Add(JumpGroup);
                    RemoveExitMembers(names);
                    Analyze();
                    if (Problem != null) throw new InvalidOperationException(L.T("改为只用住宅失败：", "Switching to Residential only failed: ") + Problem);
                }
                SwitchToDirectNow();
            });
            if (jumpOnly) Changes[Changes.Count - 1] += L.T("，同时移除出口方式「直连」", ", and the Direct mode goes too");
            if (saver) Changes[Changes.Count - 1] += L.T("，同时关闭省流", ", and saving goes off");
            if (subs) DropSubscriptionChange();
        }

        void SwitchToDirectNow()
        {
            RequireJumps();
            string g = JumpGroup;
            YamlItem jg = Group(g);
            // 跳板自动切换 goes with the jump group (its members are the jumps that go too).
            YamlItem auto = AutoJumpGroup != null ? Group(AutoJumpGroup) : null;
            if (auto != null && (_rules.Any(r => RuleTarget(r) == auto.Name) || _proxies.Any(p => p.Get("dialer-proxy") == auto.Name) ||
                                 _groups.Any(x => x != jg && x.Members.Contains(auto.Name)) || UsedOutsideSections(auto.Name)))
                throw new InvalidOperationException(L.T("配置中其他位置也引用了「", "Another part of the profile uses \"") + auto.Name + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            var routeLines = new HashSet<int>(Routes.Select(r => r.Line));
            for (int i = 0; i < _rules.Count; i++)
                if (RuleTarget(_rules[i]) == g && !routeLines.Contains(_ruleLines[i]))
                    throw new InvalidOperationException(L.T("规则「", "The rule \"") + _rules[i] + L.T("」指向跳板组「", "\" points at the jump group \"") + g + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            YamlItem other = _groups.FirstOrDefault(x => x != jg && x.Members.Contains(g));
            if (other != null) throw new InvalidOperationException(L.T("组「", "The group \"") + other.Name + L.T("」中引用了跳板组「", "\" uses the jump group \"") + g + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            YamlItem dialing = _proxies.FirstOrDefault(p => !_exits.Contains(p) && p.Get("dialer-proxy") == g);
            if (dialing != null) throw new InvalidOperationException(L.T("节点「", "The node \"") + dialing.Name + L.T("」同样经过跳板组「", "\" also goes through the jump group \"") + g + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            if (UsedOutsideSections(g)) throw new InvalidOperationException(L.T("DNS 或规则集中引用了跳板组「", "DNS or a rule set uses the jump group \"") + g + L.T("」，此类配置请在 Clash Verge 中手动修改", "\"; change a profile like this in Clash Verge by hand"));
            var dialerLines = new List<int>();
            foreach (YamlItem x in _exits)
            {
                int dl = KeyLineIndex(x, "dialer-proxy");
                if (x.Flow || dl <= x.Start) throw new InvalidOperationException(L.T("住宅节点「", "The residential node \"") + x.Name + L.T("」的写法无法识别，此类配置请在 Clash Verge 中手动修改", "\" is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
                dialerLines.Add(dl);
            }

            var removed = new List<string>();
            Mutate(() =>
            {
                var deletes = new List<int>(dialerLines);
                for (int i = jg.Start; i < jg.ContentEnd; i++) deletes.Add(i);
                if (auto != null) for (int i = auto.Start; i < auto.ContentEnd; i++) deletes.Add(i);
                foreach (string m in jg.Members.Distinct())
                {
                    YamlItem p = Proxy(m);
                    if (p == null || _exits.Contains(p) || UsedElsewhere(m, jg, auto)) continue;
                    for (int i = p.Start; i < p.ContentEnd; i++) deletes.Add(i);
                    if (!Jumps.Any(j => j.Name == m && j.Dead)) removed.Add(m);
                }
                foreach (RouteEntry r in Routes) RetargetRule(r.Line, "DIRECT");
                foreach (int i in deletes.Distinct().OrderByDescending(x => x)) _lines.RemoveAt(i);
                Analyze();
                if (Problem != null || Chain) throw new InvalidOperationException(L.T("改为只用住宅失败：", "Switching to Residential only failed: ") + (Problem ?? L.T("住宅仍经过跳板", "the residential still goes through the jump")));
            });
            Changes.Add(L.T("改为只用住宅（本机直接连接住宅，不经过跳板）", "Switch to Residential only (this PC connects to the residential directly, not through a jump)") + (removed.Count > 0 ? L.T("，删除跳板「", ", deleting jumps \"") + string.Join(L.T("」「", "\", \""), removed) + L.T("」", "\"") : ""));
        }

        /// <summary>
        /// Direct → chain, giving the layout of config\guard.example.yaml: the jump
        /// nodes go before the residential exit and a dead node after it, a select
        /// group with them is added first in proxy-groups, the exit gets a
        /// dialer-proxy to that group, and the residential route rules go through it.
        /// </summary>
        public void SwitchToChain(IList<JumpNode> nodes)
        {
            RequireOk();
            if (Chain) throw new InvalidOperationException(L.T("当前已是链式代理", "It is Chained already"));
            if (nodes == null || nodes.Count == 0) throw new InvalidOperationException(L.T("至少需要一个跳板节点", "At least one jump node is needed"));
            foreach (YamlItem x in _exits)
                if (x.Flow || KeyLineIndex(x, "dialer-proxy") == x.Start)
                    throw new InvalidOperationException(L.T("住宅节点「", "The residential node \"") + x.Name + L.T("」的写法无法识别，此类配置请在 Clash Verge 中手动修改", "\" is written in a way ExitLock does not know; change a profile like this in Clash Verge by hand"));
            if (_groups.Count == 0) throw new InvalidOperationException(L.T("配置中没有 proxy-groups", "The profile has no proxy-groups"));

            // Chinese names when the deploy used them (跳板 / 死节点), template names otherwise.
            bool cn = Regex.IsMatch(ExitGroup + ExitName, @"[^\x00-\x7F]");
            var used = new HashSet<string>(AllNames(), StringComparer.OrdinalIgnoreCase);
            foreach (string r in new[] { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" }) used.Add(r);
            string group = UniqueName(cn ? "跳板" : "Jump", used);
            string dead = UniqueName(cn ? "死节点" : "Dead", used);
            foreach (JumpNode n in nodes)
            {
                string b = Regex.Replace(n.Name ?? "", @"\s+", " ").Trim();
                if (b.Length > 40) b = b.Substring(0, 40).Trim();
                n.Name = UniqueName(b.Length > 0 ? b : "跳板", used);
            }

            int gi = _groups[0].Indent;
            string gpad = new string(' ', gi), gpad2 = new string(' ', gi + 2);
            List<YamlItem> byPos = _exits.OrderBy(x => x.Start).ToList();
            YamlItem firstExit = byPos[0], lastExit = byPos[byPos.Count - 1];

            Mutate(() =>
            {
                foreach (RouteEntry r in Routes) RetargetRule(r.Line, group);

                // Inserted lines by position; several at one position keep their order.
                var inserts = new SortedDictionary<int, List<string>>();
                Action<int, IEnumerable<string>> add = (at, ls) =>
                {
                    List<string> l;
                    if (!inserts.TryGetValue(at, out l)) inserts[at] = l = new List<string>();
                    l.AddRange(ls);
                };

                var groupBlock = new List<string> { gpad + "- name: " + Yaml.Q(group), gpad2 + "type: select", gpad2 + "proxies:" };
                foreach (JumpNode n in nodes) groupBlock.Add(gpad2 + "  - " + Yaml.Q(n.Name));
                groupBlock.Add(gpad2 + "  - " + Yaml.Q(dead));
                add(_groups[0].Start, groupBlock);

                // Jumps go before the first residential, the dead node after the last one (as in the template).
                string pad = new string(' ', firstExit.Indent);
                var jumps = new List<string>();
                foreach (JumpNode n in nodes)
                    jumps.AddRange(n.ToYaml().TrimEnd('\n').Split('\n').Select(l => pad + l.Substring(2)));
                add(firstExit.Start, jumps);

                foreach (YamlItem x in byPos)
                {
                    string dialerLine = new string(' ', KeyCol(x)) + "dialer-proxy: " + Yaml.Q(group);
                    int dl = KeyLineIndex(x, "dialer-proxy");
                    if (dl > 0) _lines[dl] = dialerLine;
                    else add(x.ContentEnd, new[] { dialerLine });
                }
                string lpad = new string(' ', lastExit.Indent), lpad2 = new string(' ', KeyCol(lastExit));
                add(lastExit.ContentEnd, new[]
                {
                    lpad + "- name: " + Yaml.Q(dead), lpad2 + "type: socks5", lpad2 + "server: 127.0.0.1", lpad2 + "port: 1", lpad2 + "udp: false",
                });

                // Bottom-up, so earlier positions stay valid.
                foreach (var ins in inserts.Reverse()) _lines.InsertRange(ins.Key, ins.Value);
                Analyze();
                if (Problem != null || !Chain || JumpGroup != group || JumpProblem != null)
                    throw new InvalidOperationException(L.T("改为链式代理失败：", "Switching to Chained failed: ") + (Problem ?? JumpProblem ?? L.T("跳板组不匹配", "the jump group does not match")));
            });
            Changes.Add(L.T("改为链式代理（本机 → 跳板 → 住宅），跳板「", "Switch to Chained (PC → jump → residential), jumps \"") + string.Join(L.T("」「", "\", \""), nodes.Select(n => n.Name)) + L.T("」（", "\" (") +
                        string.Join(L.T("；", "; "), nodes.Select(n => n.Summary)) + L.T("）", ")"));
        }

        /// <summary>Strings the regenerated Clash Verge runtime config must contain once this profile is live.</summary>
        public List<string> Needles()
        {
            var n = new List<string>();
            foreach (ExitEntry x in Exits) { n.Add(x.Name); n.Add(x.Host); }
            n.AddRange(Jumps.Where(j => !j.Dead).Select(j => j.Name));
            n.AddRange(Routes.Select(r => r.Host));
            return n;
        }
    }
}
