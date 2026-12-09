using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ClashGuard
{
    /// <summary>
    /// 连接: the Clash core's open connections per program (which rule, which chain), every 2 s while
    /// the page is in view, with a warning when an AI service's connection does not pass the residential
    /// exit; and 查询网址, where one address goes. Lists of fixed height: the page does not move as
    /// connections come and go.
    /// </summary>
    sealed class ConnectionsView
    {
        public readonly CardPage Page;
        readonly Func<string, string> _mask;
        readonly Timer _timer = new Timer { Interval = 2000 };
        bool _busy, _tracing, _filling;
        ConnSnapshot _snap;
        TraceResult _trace;
        string _pick;

        EntryList _apps, _conns;
        StatusLine _summary, _traceLine;
        Section _connCard;
        TextBox _traceBox;
        FlatButton _traceBtn;

        /// <summary>One program's connections.</summary>
        sealed class AppGroup
        {
            public string Name = "";
            public List<Conn> List = new List<Conn>();
            public List<ConnWay> Ways = new List<ConnWay>();
        }

        List<AppGroup> _groups = new List<AppGroup>();

        public ConnectionsView(Func<string, string> mask)
        {
            _mask = mask ?? (s => s);
            Page = new CardPage(L.T("连接", "Connections"),
                L.T("Clash 内核当前的连接：每个程序访问的网站、命中的规则和经过的节点。仅在此页面显示时每 2 秒刷新。",
                    "The Clash core's open connections: the sites each program reaches, the rule each matched and the nodes it passes. Refreshed every 2 seconds while this page is shown."))
            { Fill = Fill };
            _timer.Tick += (s, e) => Tick();
            _timer.Start();
            Page.VisibleChanged += (s, e) => { if (Page.Visible) Tick(); };
            Page.Disposed += (s, e) => _timer.Dispose();
            if (Conns.Preview != null) _snap = Conns.Preview;
        }

        string M(string s) { return _mask(s ?? ""); }

        void Fill(FlowLayoutPanel col, int w)
        {
            // where one address goes
            var query = new Section(w, L.T("查询网址", "Check an address"),
                L.T("经代理端口访问一次该网址，显示命中的规则和实际经过的节点。", "Opens one connection to it through the proxy port and shows the rule it matched and the nodes it passed."));
            _traceBtn = new FlatButton(L.T("查询", "Check"), ButtonKind.Primary);
            _traceBtn.Click += (s, e) => Trace();
            _traceBtn.Margin = Ui.Pad(8, 1, 0, 0);
            var box = new InputBox(query.ContentWidth - _traceBtn.Width - Ui.Px(8), L.T("例如 claude.ai", "For example claude.ai")) { Margin = Padding.Empty };
            _traceBox = box.Box;
            _traceBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Trace(); } };
            var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Ui.Pad(0, 0, 0, 8) };
            row.Controls.Add(box);
            row.Controls.Add(_traceBtn);
            query.Add(row);
            _traceLine = new StatusLine(query.ContentWidth) { AutoHide = false, QuietTail = true, Margin = Ui.Pad(0, 2, 0, 0) };
            _traceLine.MinHeight = _traceLine.LineHeight * 2;
            // the room the result takes, not empty before the first one
            _traceLine.TextColor = Theme.Faint;
            _traceLine.Set(Mark.None, L.T("查询结果显示在此处：命中的规则和经过的节点。", "The result shows here: the rule it matched and the nodes it passed."));
            _traceLine.Fit();
            query.Add(_traceLine);
            col.Controls.Add(query);

            // per program
            var live = new Section(w, L.T("按程序", "By program"));
            _summary = new StatusLine(live.ContentWidth) { AutoHide = false, QuietTail = true, Margin = Ui.Pad(0, 0, 0, 8) };
            _summary.MinHeight = _summary.LineHeight * 2;
            _apps = new EntryList(live.ContentWidth, 6) { Describe = o => AppRow((AppGroup)o), EmptyText = L.T("没有连接", "No connections") };
            _apps.SelectedIndexChanged += (s, e) =>
            {
                if (_filling || _apps.SelectedIndex < 0) return;
                _pick = ((AppGroup)_apps.SelectedItem).Name;
                FillConns();
            };
            live.Add(_summary, _apps);
            col.Controls.Add(live);

            // the picked program's connections
            _connCard = new Section(w, L.T("连接明细", "Its connections")) { Margin = Padding.Empty };
            _conns = new EntryList(_connCard.ContentWidth, 8) { Describe = o => ConnRow((Conn)o), EmptyText = L.T("在上方选择一个程序", "Pick a program above") };
            _connCard.Add(_conns);
            col.Controls.Add(_connCard);

            if (_trace != null) ShowTrace(_trace);
            Apply();
        }

        // ------------------------------------------------------------ refreshing

        void Tick()
        {
            if (_busy || Page.IsDisposed || !Page.Visible) return;
            Form f = Page.FindForm();
            if (f == null || !f.Visible || f.WindowState == FormWindowState.Minimized) return;
            _busy = true;
            Task.Run(() => Conns.Snapshot()).ContinueWith(t =>
            {
                ConnSnapshot snap = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                try
                {
                    if (Page.IsDisposed || !Page.IsHandleCreated) { _busy = false; return; }
                    Page.BeginInvoke(new Action(() =>
                    {
                        _busy = false;
                        if (snap != null) _snap = snap;
                        Apply();
                    }));
                }
                catch { _busy = false; }
            });
        }

        static int Rank(ConnWay w) { return w == ConnWay.AiOff ? 0 : w == ConnWay.Proxy ? 1 : w == ConnWay.Direct ? 2 : 3; }

        /// <summary>Shows the last snapshot: the summary, the programs (the picked one kept), its connections.</summary>
        void Apply()
        {
            if (_apps == null || _apps.IsDisposed) return;
            ConnSnapshot s = _snap;
            if (s == null)
            {
                _summary.Set(Mark.Wait, L.T("正在读取连接…", "Reading the connections…") + "\n ");
                return;
            }
            if (s.Error != null)
            {
                _summary.Set(Mark.Warn, s.Error + "\n" + L.T("更新于 ", "As of ") + s.Time.ToString("HH:mm:ss"));
                _groups = new List<AppGroup>();
            }
            else
            {
                _groups = s.List.GroupBy(c => c.Process)
                    .Select(g =>
                    {
                        var a = new AppGroup { Name = g.Key };
                        a.List = g.OrderBy(c => Rank(Conns.Way(c, s.ExitGroup))).ThenBy(c => c.Target, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Port).ThenBy(c => c.Id).ToList();
                        a.Ways = a.List.Select(c => Conns.Way(c, s.ExitGroup)).Distinct().OrderBy(Rank).ToList();
                        return a;
                    })
                    .OrderBy(a => a.Ways.Contains(ConnWay.AiOff) ? 0 : 1).ThenByDescending(a => a.List.Count).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<ConnWay> ways = s.List.Select(c => Conns.Way(c, s.ExitGroup)).ToList();
                int off = ways.Count(x => x == ConnWay.AiOff);
                // which services, in their usual order: those off the exit, else those seen
                Func<Func<Conn, bool>, string> names = pick => AiService.Names(AiService.All.Where(a => s.List.Any(c => pick(c) && AiService.ForHost(c.Host) == a)));
                string offNames = names(c => Conns.Way(c, s.ExitGroup) == ConnWay.AiOff), aiNames = names(c => true);
                string tail = L.T("代理 " + ways.Count(x => x == ConnWay.Proxy) + " · 直连 " + ways.Count(x => x == ConnWay.Direct) + " · 拒绝 " + ways.Count(x => x == ConnWay.Reject) +
                                  " · 更新于 " + s.Time.ToString("HH:mm:ss"),
                                  "Proxy " + ways.Count(x => x == ConnWay.Proxy) + " · direct " + ways.Count(x => x == ConnWay.Direct) + " · rejected " + ways.Count(x => x == ConnWay.Reject) +
                                  " · as of " + s.Time.ToString("HH:mm:ss"));
                if (off > 0)
                    _summary.Set(Mark.Fail, L.T(off + " 个 " + offNames + " 连接未经过住宅出口", off + " " + offNames + (off == 1 ? " connection does" : " connections do") + " not pass the residential exit") + "\n" + tail);
                else if (aiNames.Length > 0)
                    _summary.Set(Mark.Ok, L.T("共 " + s.List.Count + " 个连接，" + aiNames + " 连接均经过住宅出口", s.List.Count + " connections; the " + aiNames + " ones all pass the residential exit") + "\n" + tail);
                else
                    _summary.Set(Mark.None, L.T("共 " + s.List.Count + " 个连接", s.List.Count + (s.List.Count == 1 ? " connection" : " connections")) + "\n" + tail);
            }

            _filling = true;
            try
            {
                int top = _apps.TopIndex;
                _apps.BeginUpdate();
                _apps.Items.Clear();
                foreach (AppGroup a in _groups) _apps.Items.Add(a);
                int i = _groups.FindIndex(a => a.Name == _pick);
                if (i < 0 && _groups.Count > 0) { i = 0; _pick = _groups[0].Name; }
                if (i >= 0) _apps.SelectedIndex = i;
                if (top > 0 && top < _apps.Items.Count) _apps.TopIndex = top;
                _apps.EndUpdate();
            }
            finally { _filling = false; }
            FillConns();
        }

        void FillConns()
        {
            if (_conns == null || _conns.IsDisposed) return;
            AppGroup g = _groups.FirstOrDefault(a => a.Name == _pick);
            _connCard.Title = g == null ? L.T("连接明细", "Its connections") : AppName(g.Name) + L.T(" 的连接", "'s connections");
            int top = _conns.TopIndex;
            _conns.BeginUpdate();
            _conns.Items.Clear();
            if (g != null) foreach (Conn c in g.List) _conns.Items.Add(c);
            if (top > 0 && top < _conns.Items.Count) _conns.TopIndex = top;
            _conns.EndUpdate();
        }

        // ------------------------------------------------------------ rows

        static string AppName(string process)
        {
            return string.IsNullOrEmpty(process) ? L.T("未知程序", "Unknown program")
                 : process == Conn.CoreProcess ? L.T("Clash 内核", "Clash core") : process;
        }

        static string WayText(ConnWay w)
        {
            switch (w)
            {
                case ConnWay.Proxy: return L.T("代理", "Proxy");
                case ConnWay.Direct: return L.T("直连", "Direct");
                case ConnWay.Reject: return L.T("拒绝", "Rejected");
                default: return L.T("未走住宅", "Not residential");
            }
        }

        static Mark WayMark(ConnWay w)
        {
            return w == ConnWay.AiOff ? Mark.Fail : w == ConnWay.Proxy ? Mark.Ok : w == ConnWay.Direct ? Mark.Info : Mark.None;
        }

        EntryRow AppRow(AppGroup a)
        {
            List<string> targets = a.List.GroupBy(c => c.Target, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Key).ToList();
            string detail = string.Join(L.T("、", ", "), targets.Take(3).Select(M));
            if (targets.Count > 3) detail += L.T(" 等 " + targets.Count + " 个目标", " and " + (targets.Count - 3) + " more");
            long up = a.List.Sum(c => c.Up), down = a.List.Sum(c => c.Down);
            ConnWay first = a.Ways.Count > 0 ? a.Ways[0] : ConnWay.Proxy;
            return new EntryRow
            {
                Title = AppName(a.Name) + L.T(" · " + a.List.Count + " 个连接", " · " + a.List.Count + (a.List.Count == 1 ? " connection" : " connections")),
                Detail = detail,
                Badge = first == ConnWay.AiOff ? WayText(first) : string.Join(" + ", a.Ways.Select(WayText)),
                BadgeMark = a.Ways.Count == 1 || first == ConnWay.AiOff ? WayMark(first) : Mark.None,
                Note = Conns.Bytes(up + down),
                NoteTip = L.T("下载 ", "Down ") + Conns.Bytes(down) + L.T("，上传 ", ", up ") + Conns.Bytes(up),
            };
        }

        EntryRow ConnRow(Conn c)
        {
            ConnWay w = Conns.Way(c, _snap != null ? _snap.ExitGroup : null);
            return new EntryRow
            {
                Title = M(c.Target) + ":" + c.Port + (c.Network == "udp" ? " · UDP" : ""),
                Detail = L.T("规则 ", "Rule ") + Conns.RuleText(c) + L.T(" · 线路 ", " · via ") + M(Conns.ChainText(c)),
                Badge = WayText(w),
                BadgeMark = WayMark(w),
                Note = Conns.Bytes(c.Up + c.Down),
                NoteTip = L.T("下载 ", "Down ") + Conns.Bytes(c.Down) + L.T("，上传 ", ", up ") + Conns.Bytes(c.Up),
            };
        }

        // ------------------------------------------------------------ 查询网址

        void Trace()
        {
            if (_tracing || _traceBox == null) return;
            string input = _traceBox.Text;
            _tracing = true;
            _traceBtn.Enabled = false;
            _traceLine.TextColor = null;
            _traceLine.Set(Mark.Wait, L.T("正在查询…", "Checking…") + "\n ");
            Task.Run(() => Conns.Trace(input)).ContinueWith(t =>
            {
                TraceResult r = t.Status == TaskStatus.RanToCompletion ? t.Result : new TraceResult { Error = L.T("查询失败。", "The check failed.") };
                try
                {
                    if (Page.IsDisposed || !Page.IsHandleCreated) return;
                    Page.BeginInvoke(new Action(() =>
                    {
                        _tracing = false;
                        _trace = r;
                        if (_traceBtn != null && !_traceBtn.IsDisposed) _traceBtn.Enabled = true;
                        ShowTrace(r);
                        Tick();
                    }));
                }
                catch { _tracing = false; }
            });
        }

        void ShowTrace(TraceResult r)
        {
            if (_traceLine == null || _traceLine.IsDisposed) return;
            _traceLine.TextColor = null;
            if (r.Conn == null)
            {
                _traceLine.Set(Mark.Fail, (r.Host.Length > 0 ? M(r.Host) + L.T("：", ": ") : "") + (r.Error ?? "") + "\n ");
                return;
            }
            Conn c = r.Conn;
            ConnWay w = Conns.Way(c, r.ExitGroup);
            string host = M(r.Host);
            string head;
            switch (w)
            {
                case ConnWay.Proxy: head = L.T(host + " 经代理访问，出口节点：", host + " goes through the proxy; exit node: ") + M(c.Node); break;
                case ConnWay.Direct: head = L.T(host + " 直连访问，使用本机的真实 IP", host + " goes direct, with this PC's real IP"); break;
                case ConnWay.Reject: head = L.T(host + " 被规则拒绝", host + " is rejected by the rules"); break;
                default: head = L.T(host + " 未经过住宅出口：", host + " does not pass the residential exit: ") + M(c.Node); break;
            }
            Mark mark = w == ConnWay.AiOff ? Mark.Fail : w == ConnWay.Proxy ? Mark.Ok : Mark.Info;
            _traceLine.Set(mark, head + "\n" + L.T("规则 ", "Rule ") + Conns.RuleText(c) + L.T(" · 线路 ", " · via ") + M(Conns.ChainText(c)));
        }

        /// <summary>Previews: 查询网址 with <paramref name="input"/>, answered at once.</summary>
        public void PreviewTrace(string input)
        {
            if (_traceBox == null) return;
            _traceBox.Text = input;
            _trace = Conns.Trace(input);
            ShowTrace(_trace);
        }
    }
}
