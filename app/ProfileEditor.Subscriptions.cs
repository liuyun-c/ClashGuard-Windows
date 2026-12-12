using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExitLock
{
    sealed partial class ProfileEditor
    {
        // ------------------------------------------------------------ subscription addresses

        // 订阅地址: the hosts the jumps' subscriptions are downloaded from go through the jump group
        // alone. Without these rules they usually fall to MATCH, the residential: metered residential
        // traffic for nothing, and no update at all while the residential is down (which is when a
        // jump's new settings may be what is needed). A block ExitLock owns, near the top of the rules
        // (right after the AI services' rules): a comment line, then one rule per host, each marked at
        // its end, so it is found, replaced and removed as a whole, wherever another edit puts lines.

        /// <summary>The end of each subscription rule (a YAML comment: the core reads the rule without it).</summary>
        public const string SubscriptionMark = "# ExitLock subscription";
        /// <summary>The start of the comment line above the subscription rules.</summary>
        public const string SubscriptionHeader = "# ExitLock subscriptions";

        /// <summary>The hosts of ExitLock's subscription rules, in their order.</summary>
        public readonly List<string> SubscriptionRoutes = new List<string>();
        // every line of the block (the comment and the rules), and the rules alone
        readonly List<int> _subLines = new List<int>();
        readonly HashSet<int> _subRuleLines = new HashSet<int>();
        // the Changes entry the last SetSubscriptionRoutes added, and the hosts when it first ran
        string _subChange;
        List<string> _subHostsAtFirst;

        static bool IsSubscriptionHeader(string line)
        {
            return line.TrimStart().StartsWith(SubscriptionHeader, StringComparison.Ordinal);
        }

        static bool IsSubscriptionRule(string line)
        {
            string t = line.Trim();
            return !t.StartsWith("#", StringComparison.Ordinal) && t.EndsWith(" " + SubscriptionMark, StringComparison.Ordinal);
        }

        /// <summary>In <see cref="Analyze"/>, once the rules are read: the block's lines and hosts.</summary>
        void FindSubscriptionLines(int rulesEnd)
        {
            for (int i = _rulesKey + 1; i < rulesEnd; i++)
            {
                string l = _lines[i];
                if (IsSubscriptionHeader(l)) { _subLines.Add(i); continue; }
                if (!IsSubscriptionRule(l)) continue;
                _subLines.Add(i);
                _subRuleLines.Add(i);
                int k = _ruleLines.IndexOf(i);
                string[] parts = k >= 0 ? _rules[k].Split(',') : new string[0];
                if (parts.Length < 2) continue;
                string val = parts[1].Trim();
                if (val.EndsWith("/32", StringComparison.Ordinal)) val = val.Substring(0, val.Length - 3);
                SubscriptionRoutes.Add(val);
            }
        }

        /// <summary>
        /// The hosts that get a rule: distinct, lower case; only a public IPv4 address or a domain name
        /// (no LAN address, no IPv6, no single-label name such as localhost), and never a host of an AI
        /// service (their rules and the AI gate decide those) or one the exit checks ask (they must see
        /// the exit they check).
        /// </summary>
        public static List<string> SubscriptionRouteHosts(IEnumerable<string> hosts)
        {
            var skip = new HashSet<string>(Probe.CheckHosts, StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (string raw in hosts ?? new string[0])
            {
                string h = (raw ?? "").Trim();
                if (h.Length == 0 || h.IndexOfAny(new[] { ':', '@', '/', '[', ' ' }) >= 0) continue;
                try { h = RouteHost(h); }
                catch (InvalidOperationException) { continue; }
                if (AiService.ForHost(h) != null || skip.Contains(h)) continue;
                if (!result.Contains(h, StringComparer.OrdinalIgnoreCase)) result.Add(h);
            }
            return result;
        }

        /// <summary>
        /// Puts ExitLock's subscription rules in line with <paramref name="hosts"/> (the hosts of the
        /// subscriptions that jumps came from): one rule per host to the jump group (IP-CIDR /32 for an
        /// address), right after the AI services' rules (first when there are none), the block there
        /// before replaced, not added to. No rules (the block removed) with no host, and when there is no
        /// jump group, or only the jump (no residential: everything goes through the jump anyway). A
        /// pending change like any other; false when the profile stays as it is.
        /// </summary>
        public bool SetSubscriptionRoutes(IEnumerable<string> hosts)
        {
            if (Problem != null) return false;
            List<string> want = Chain && JumpGroup != null && JumpProblem == null && !NoResidential
                ? SubscriptionRouteHosts(hosts) : new List<string>();
            if (_subHostsAtFirst == null) _subHostsAtFirst = new List<string>(SubscriptionRoutes);
            string before = ToText();
            Mutate(() =>
            {
                DeleteSubscriptionLines();
                Analyze();
                if (Problem != null) throw new InvalidOperationException(L.T("更新订阅地址规则失败：", "Updating the subscription address rules failed: ") + Problem);
                if (want.Count > 0)
                {
                    string prefix = Regex.Match(_lines[_ruleLines[0]], @"^\s*-\s*").Value;
                    string pad = Regex.Match(prefix, @"^\s*").Value;
                    // after the last rule of any AI service (they stay first), else first
                    int at = _ruleLines[0];
                    for (int i = 0; i < _rules.Count; i++)
                        if (AiService.All.Any(x => x.IsRule(_rules[i]))) at = _ruleLines[i] + 1;
                    var block = new List<string> { pad + SubscriptionHeader + ": the subscription addresses go through the jump only, not the residential" };
                    foreach (string h in want)
                    {
                        string rule = IsIPv4(h) ? "IP-CIDR," + h + "/32," + JumpGroup + ",no-resolve" : "DOMAIN," + h + "," + JumpGroup;
                        block.Add(prefix + (rule.Contains("#") || rule.Contains(": ") ? Yaml.Q(rule) : rule) + " " + SubscriptionMark);
                    }
                    _lines.InsertRange(at, block);
                    Analyze();
                }
                if (Problem != null || !SubscriptionRoutes.SequenceEqual(want))
                    throw new InvalidOperationException(L.T("更新订阅地址规则失败：", "Updating the subscription address rules failed: ") + (Problem ?? L.T("规则未写入", "the rules did not go in")));
            });
            if (ToText() == before) return false;
            // one entry for the block, whatever it was before in this session; none when it has the
            // hosts it had at the first call (only moved, or put back)
            DropSubscriptionChange();
            if (!SubscriptionRoutes.SequenceEqual(_subHostsAtFirst))
            {
                _subChange = want.Count > 0
                    ? L.T("订阅地址只经过跳板，不经过住宅（", "Subscription addresses go through the jump only, not the residential (") + string.Join(L.T("、", ", "), want) + L.T("）", ")")
                    : L.T("移除订阅地址的跳板规则", "Remove the jump rules of the subscription addresses");
                Changes.Add(_subChange);
            }
            return true;
        }

        /// <summary>Takes back the Changes entry of the last <see cref="SetSubscriptionRoutes"/> (the block went another way).</summary>
        void DropSubscriptionChange()
        {
            if (_subChange != null) Changes.Remove(_subChange);
            _subChange = null;
        }

        void DeleteSubscriptionLines()
        {
            foreach (int i in _subLines.Distinct().OrderByDescending(x => x)) _lines.RemoveAt(i);
        }
    }
}
