using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace ClashGuard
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

        /// <summary>The subscription's text (network; throws on failure). Through the TUN, like every other check.</summary>
        public static string Fetch(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            // "Clash" in it: providers then answer with their Clash (mihomo) YAML.
            req.UserAgent = "ClashGuard/" + App.Version + " (mihomo)";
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

    /// <summary>The nodes of a subscription, to tick the ones to add.</summary>
    sealed class SubscriptionPicker : Form
    {
        readonly CheckedListBox _list;
        readonly List<JumpNode> _nodes;

        SubscriptionPicker(List<JumpNode> nodes, string source)
        {
            _nodes = nodes;
            Text = L.T("ClashGuard · 从订阅导入", "ClashGuard · Import from a subscription");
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
