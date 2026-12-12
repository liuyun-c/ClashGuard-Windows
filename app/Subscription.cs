using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ExitLock
{
    /// <summary>
    /// 管理节点 → 添加跳板 with a subscription address: the provider's list downloaded once (a Clash YAML
    /// document, or share links, plain or in Base64), and the nodes picked become jumps. Nothing is
    /// fetched again on its own: importing the address once more adds what is new.
    /// </summary>
    static class Subscription
    {
        const int MaxBytes = 8 * 1024 * 1024;

        public static bool IsUrl(string t)
        {
            t = (t ?? "").Trim();
            return (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
                   t.IndexOfAny(new[] { ' ', '\n', '\t' }) < 0;
        }

        /// <summary>
        /// The subscription's text (network; throws on failure). Through the TUN, like every other check;
        /// the profile sends the subscription hosts to the jump group alone (ProfileEditor.SetSubscriptionRoutes,
        /// written by 管理节点): no residential traffic, and it still works while only the residential is down.
        /// </summary>
        public static string Fetch(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            // "clash" in it (the old name had it): providers then answer with their Clash YAML, and
            // with "clash.meta" / "mihomo" with the mihomo kind (VLESS, Hysteria2, TUIC ...).
            req.UserAgent = "ExitLock/" + App.Version + " (clash.meta; mihomo)";
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                var buf = new byte[64 * 1024];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > MaxBytes) throw new InvalidDataException(L.T("订阅内容过大（超过 8 MB）", "The subscription is too large (over 8 MB)"));
                }
                return new UTF8Encoding(false).GetString(ms.ToArray()).TrimStart('\uFEFF');
            }
        }

        /// <summary>The nodes in a subscription's text; <paramref name="unknown"/>: entries that were not understood.</summary>
        public static List<JumpNode> Parse(string text, out int unknown)
        {
            unknown = 0;
            text = text ?? "";
            if (Regex.IsMatch(text, @"(?m)^proxies\s*:"))
            {
                List<JumpNode> yaml = ProfileEditor.ParseSubscription(text);
                if (yaml != null) return yaml;
            }
            string links = text.Trim();
            if (links.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                string b = Regex.Replace(links, @"\s+", "").Replace('-', '+').Replace('_', '/');
                b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
                try { links = Encoding.UTF8.GetString(Convert.FromBase64String(b)); }
                catch (FormatException) { return new List<JumpNode>(); }
            }
            var nodes = new List<JumpNode>();
            foreach (string raw in links.Split('\n'))
            {
                string l = raw.Trim();
                if (l.IndexOf("://", StringComparison.Ordinal) < 0) continue;
                try { nodes.Add(LinkParser.ParseJump(l)); }
                catch (Exception) { unknown++; }
            }
            return nodes;
        }
    }

    /// <summary>A subscription the user took jumps from, and which jumps (their name in the profile and in the subscription).</summary>
    sealed class SubscriptionEntry
    {
        public string Url = "";
        public List<KeyValuePair<string, string>> Nodes = new List<KeyValuePair<string, string>>(); // profile name → name in the subscription
        public string Checked = "";  // when it was last downloaded (yyyy-MM-dd HH:mm), "" never

        public string Host
        {
            get { try { return new Uri(Url).Host; } catch { return Url; } }
        }
    }

    /// <summary>What <see cref="SubscriptionSync.Sync"/> did to the profile.</summary>
    sealed class SyncResult
    {
        public int Updated, Removed, Unchanged;
        public readonly List<string> Gone = new List<string>(); // no longer in the subscription, but kept (the last jump, or used elsewhere)
        public bool Any { get { return Updated + Removed > 0; } }
    }

    /// <summary>
    /// 订阅更新: the subscriptions jumps came from are remembered (subscriptions.json in the data folder,
    /// with the addresses: they often carry a token, so only there, like the profile with the nodes), and
    /// downloaded again: a jump whose settings changed there (a new password, port or server) gets them,
    /// one the subscription no longer has is removed. Nodes not picked when importing stay out. The
    /// changes are pending in 管理节点 like any other and go in with 保存并生效 (checked by the core first).
    /// </summary>
    static class SubscriptionSync
    {
        public const int CheckHours = 24;
        static string FilePath { get { return Path.Combine(Paths.DataDir, "subscriptions.json"); } }
        static string OffPath { get { return Path.Combine(Paths.DataDir, "subscription-check.off"); } }
        static readonly object Lock = new object();

        /// <summary>The daily check in the tray (Settings).</summary>
        public static bool CheckOn { get { return !File.Exists(OffPath); } }

        public static void SetCheckOn(bool on)
        {
            if (on) File.Delete(OffPath);
            else File.WriteAllText(OffPath, "");
        }

        public static string ToJson(List<SubscriptionEntry> subs)
        {
            var list = subs.Select(s => new Dictionary<string, object>
            {
                { "url", s.Url },
                { "checked", s.Checked ?? "" },
                { "nodes", s.Nodes.Select(n => new Dictionary<string, object> { { "name", n.Key }, { "source", n.Value } }).ToArray() },
            }).ToArray();
            return new JavaScriptSerializer().Serialize(list);
        }

        public static List<SubscriptionEntry> FromJson(string json)
        {
            var result = new List<SubscriptionEntry>();
            object[] list;
            try { list = new JavaScriptSerializer().DeserializeObject(json ?? "") as object[]; }
            catch (ArgumentException) { return result; } // not JSON: as if there were none
            catch (InvalidOperationException) { return result; }
            if (list == null) return result;
            foreach (var d in list.OfType<Dictionary<string, object>>())
            {
                object url, nodes, chk;
                if (!d.TryGetValue("url", out url) || !Subscription.IsUrl(url as string)) continue;
                var e = new SubscriptionEntry { Url = ((string)url).Trim(), Checked = d.TryGetValue("checked", out chk) ? chk as string ?? "" : "" };
                if (d.TryGetValue("nodes", out nodes) && nodes is object[])
                    foreach (var n in ((object[])nodes).OfType<Dictionary<string, object>>())
                    {
                        object name, source;
                        if (n.TryGetValue("name", out name) && name is string && ((string)name).Length > 0)
                            e.Nodes.Add(new KeyValuePair<string, string>((string)name, n.TryGetValue("source", out source) && source is string ? (string)source : (string)name));
                    }
                result.Add(e);
            }
            return result;
        }

        public static List<SubscriptionEntry> Read()
        {
            lock (Lock)
            {
                try { return File.Exists(FilePath) ? FromJson(File.ReadAllText(FilePath, Encoding.UTF8)) : new List<SubscriptionEntry>(); }
                catch (Exception e) { App.Log("subscriptions: " + e.Message); return new List<SubscriptionEntry>(); }
            }
        }

        public static void Write(List<SubscriptionEntry> subs)
        {
            lock (Lock)
            {
                subs = subs.Where(s => s.Nodes.Count > 0).ToList();
                if (subs.Count == 0) { File.Delete(FilePath); return; }
                File.WriteAllText(FilePath, ToJson(subs), new UTF8Encoding(false));
            }
        }

        /// <summary>
        /// <paramref name="changes"/> into <paramref name="into"/>, by address: the nodes of one already there are
        /// replaced by its new list (an import adds its nodes to the list first; a refresh gives the list it kept).
        /// </summary>
        public static void Merge(List<SubscriptionEntry> into, IEnumerable<SubscriptionEntry> changes)
        {
            foreach (SubscriptionEntry c in changes)
            {
                SubscriptionEntry had = into.FirstOrDefault(s => string.Equals(s.Url, c.Url, StringComparison.Ordinal));
                if (had == null) into.Add(c);
                else { had.Nodes = c.Nodes; if (c.Checked.Length > 0) had.Checked = c.Checked; }
            }
        }

        /// <summary>Only the jumps still in the profile (one deleted by hand is forgotten).</summary>
        public static void Prune(List<SubscriptionEntry> subs, ProfileEditor ed)
        {
            foreach (SubscriptionEntry s in subs)
                s.Nodes = s.Nodes.Where(n => ed.Jumps.Any(j => j.Name == n.Key && j.IsProxy && !j.Dead && !j.Auto)).ToList();
        }

        /// <summary>
        /// The hosts of the subscriptions that still have a jump in <paramref name="ed"/>, in order, each
        /// once: <paramref name="pending"/> (imported or refreshed, not saved yet) over <paramref name="stored"/>,
        /// by address, as <see cref="Merge"/> does. Nothing is changed. For <see cref="ProfileEditor.SetSubscriptionRoutes"/>.
        /// </summary>
        public static List<string> Hosts(IEnumerable<SubscriptionEntry> stored, IEnumerable<SubscriptionEntry> pending, ProfileEditor ed)
        {
            var byUrl = new Dictionary<string, SubscriptionEntry>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (SubscriptionEntry s in (stored ?? new SubscriptionEntry[0]).Concat(pending ?? new SubscriptionEntry[0]))
            {
                if (!byUrl.ContainsKey(s.Url)) order.Add(s.Url);
                byUrl[s.Url] = s;
            }
            var hosts = new List<string>();
            foreach (string url in order)
            {
                SubscriptionEntry s = byUrl[url];
                if (!s.Nodes.Any(n => ed.Jumps.Any(j => j.Name == n.Key && j.IsProxy && !j.Dead && !j.Auto))) continue;
                string h = s.Host;
                if (!hosts.Contains(h, StringComparer.OrdinalIgnoreCase)) hosts.Add(h);
            }
            return hosts;
        }

        /// <summary>
        /// The jumps <paramref name="sub"/> gave, brought in line with <paramref name="fresh"/> (the subscription
        /// downloaded again): updated, or removed when it no longer has them. A node is found by its name there,
        /// else by the same protocol, server and port (providers often rename nodes, e.g. with the traffic left).
        /// When none of them is found the answer is taken for a provider's mistake and nothing is removed.
        /// Pending edits on <paramref name="ed"/>; <paramref name="sub"/>'s list is what stays. Nothing is fetched here.
        /// </summary>
        public static SyncResult Sync(ProfileEditor ed, SubscriptionEntry sub, List<JumpNode> fresh)
        {
            var r = new SyncResult();
            var owned = new List<KeyValuePair<KeyValuePair<string, string>, JumpEntry>>();
            foreach (KeyValuePair<string, string> n in sub.Nodes)
            {
                JumpEntry j = ed.Jumps.FirstOrDefault(x => x.Name == n.Key && x.IsProxy && !x.Dead && !x.Auto);
                if (j != null) owned.Add(new KeyValuePair<KeyValuePair<string, string>, JumpEntry>(n, j)); // deleted by hand: forgotten
            }
            var taken = new HashSet<JumpNode>();
            var match = new Dictionary<string, JumpNode>();
            foreach (var o in owned) // by name first, for all of them, so a rename does not take another's node
            {
                JumpNode f = fresh.FirstOrDefault(x => x.Name == o.Key.Value && !taken.Contains(x));
                if (f != null) { taken.Add(f); match[o.Key.Key] = f; }
            }
            foreach (var o in owned.Where(x => !match.ContainsKey(x.Key.Key)))
            {
                JumpNode f = fresh.FirstOrDefault(x => !taken.Contains(x) && x.Port == o.Value.Port &&
                    string.Equals(x.Host, o.Value.Server, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Protocol, o.Value.Type, StringComparison.OrdinalIgnoreCase));
                if (f != null) { taken.Add(f); match[o.Key.Key] = f; }
            }
            bool noneFound = match.Count == 0;
            var keep = new List<KeyValuePair<string, string>>();
            foreach (var o in owned)
            {
                string name = o.Key.Key;
                JumpNode now;
                if (!match.TryGetValue(name, out now))
                {
                    if (!noneFound)
                    {
                        try { ed.RemoveJump(name); r.Removed++; continue; }
                        catch (InvalidOperationException) { }
                    }
                    r.Gone.Add(name);
                    keep.Add(o.Key);
                    continue;
                }
                if (ed.UpdateJump(name, now)) r.Updated++; else r.Unchanged++;
                keep.Add(new KeyValuePair<string, string>(name, now.Name)); // its name there now
            }
            sub.Nodes = keep;
            return r;
        }
    }

    /// <summary>The nodes of a subscription, to tick the ones to add.</summary>
    sealed class SubscriptionPicker : Form
    {
        readonly CheckedListBox _list;
        readonly List<JumpNode> _nodes;

        SubscriptionPicker(List<JumpNode> nodes, string source)
        {
            _nodes = nodes;
            Text = L.T("ExitLock · 从订阅导入", "ExitLock · Import from a subscription");
            Theme.Window(this);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = MaximizeBox = false;
            ClientSize = Ui.Size(620, 520);
            MinimumSize = Ui.Size(520, 420);

            var head = new Label
            {
                Dock = DockStyle.Top, Height = Ui.Px(64), Padding = Ui.Pad(20, 14, 20, 0), ForeColor = Theme.Text,
                Text = source + L.T("\n共 ", "\n") + nodes.Count + L.T(" 个节点，请勾选要添加的节点。", " nodes. Tick the ones to add."),
            };
            _list = new CheckedListBox
            {
                Dock = DockStyle.Fill, CheckOnClick = true, BorderStyle = BorderStyle.None, IntegralHeight = false,
                BackColor = Theme.Surface, ForeColor = Theme.Text, Font = Theme.Body,
            };
            foreach (JumpNode n in nodes) _list.Items.Add(n.Name + "    " + n.Summary);
            var listHost = new Panel { Dock = DockStyle.Fill, Padding = Ui.Pad(20, 4, 20, 8) };
            listHost.Controls.Add(_list);

            var bar = new Panel { Dock = DockStyle.Bottom, Height = Ui.Px(64), BackColor = Theme.Rail };
            var all = new FlatButton(L.T("全选", "Select all"), ButtonKind.Ghost);
            var ok = new FlatButton(L.T("添加所选", "Add selected"), ButtonKind.Primary) { Enabled = false };
            var cancel = new FlatButton(L.T("取消", "Cancel"));
            all.Click += (s, e) =>
            {
                bool every = _list.CheckedItems.Count < _list.Items.Count;
                for (int i = 0; i < _list.Items.Count; i++) _list.SetItemChecked(i, every);
            };
            _list.ItemCheck += (s, e) => ok.Enabled = _list.CheckedItems.Count + (e.NewValue == CheckState.Checked ? 1 : 0) - (e.CurrentValue == CheckState.Checked ? 1 : 0) > 0;
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            bar.Controls.Add(all);
            bar.Controls.Add(ok);
            bar.Controls.Add(cancel);
            bar.Resize += (s, e) =>
            {
                int y = (bar.Height - ok.Height) / 2, pad = Ui.Px(20);
                all.Location = new Point(pad, y);
                ok.Location = new Point(bar.Width - pad - ok.Width, y);
                cancel.Location = new Point(ok.Left - Ui.Px(10) - cancel.Width, y);
            };
            Controls.Add(listHost);
            Controls.Add(head);
            Controls.Add(bar);
            AcceptButton = null;
            CancelButton = null;
        }

        /// <summary>For --preview-dialog subscription: made-up nodes, two of them ticked.</summary>
        internal static Form Preview()
        {
            var nodes = new List<JumpNode>();
            string[] names = { "香港 01", "香港 02 IPLC", "日本 东京 01", "新加坡 01", "美国 洛杉矶 01", "台湾 01", "韩国 首尔 01", "英国 伦敦 01", "德国 法兰克福 01", "美国 圣何塞 02", "日本 大阪 02", "香港 03 专线" };
            string[] types = { "ss", "trojan", "vmess", "hysteria2", "vless", "ss" };
            for (int i = 0; i < names.Length; i++)
                nodes.Add(new JumpNode { Name = names[i], Protocol = types[i % types.Length], Host = "n" + (i + 1) + ".example.com", Port = 443 + i });
            var f = new SubscriptionPicker(nodes, L.T("订阅：", "Subscription: ") + "sub.example.com");
            f._list.SetItemChecked(0, true);
            f._list.SetItemChecked(2, true);
            return f;
        }

        /// <summary>The nodes ticked, or null when cancelled.</summary>
        public static List<JumpNode> Pick(IWin32Window owner, List<JumpNode> nodes, string source)
        {
            using (var f = new SubscriptionPicker(nodes, source))
            {
                if (f.ShowDialog(owner) != DialogResult.OK) return null;
                return f._list.CheckedIndices.Cast<int>().Select(i => f._nodes[i]).ToList();
            }
        }
    }
}
