using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ClashGuard
{
    sealed partial class NodesForm
    {
        // ------------------------------------------------------------ edits

        void PreviewJump()
        {
            string t = _tbJump.Text.Trim();
            if (t.Length == 0) { SetHint(_hintJump, null, ""); return; }
            if (Subscription.IsUrl(t))
            {
                SetHint(_hintJump, true, L.T("订阅地址：点击「添加」下载，再勾选要添加的节点", "A subscription address: click Add to download it, then tick the nodes to add"));
                return;
            }
            try
            {
                JumpNode n = LinkParser.ParseJump(t);
                SetHint(_hintJump, true, n.Summary + (n.Name.Length > 0 ? " · " + n.Name : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
        }

        void AddJump()
        {
            if (!_btnAddJump.Enabled) return;
            if (Subscription.IsUrl(_tbJump.Text)) { ImportSubscription(_tbJump.Text.Trim()); return; }
            try
            {
                JumpNode n = LinkParser.ParseJump(_tbJump.Text);
                bool toChain = !_ed.Chain;
                string sameServer = null;
                if (toChain) _ed.SwitchToChain(new[] { n });
                else sameServer = _ed.AddJump(n);
                _addedJumps.Add(n.Name);
                ShowInput(0, false);
                SetHint(_hintJump, true, toChain
                    ? L.T("将改为链式代理（跳板「", "Switches to Chained (jump \"") + n.Name + L.T("」）", "\")")
                    : L.T("已加入「", "Added \"") + n.Name + L.T("」", "\"") + (sameServer != null ? L.T("（与「", " (on the same server as \"") + sameServer + L.T("」为同一服务器、不同账号）", "\" with another account)") : ""));
            }
            catch (FormatException e) { SetHint(_hintJump, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        bool _fetching;

        /// <summary>A subscription address in the jump box: downloaded, then the nodes ticked are added as jumps.</summary>
        void ImportSubscription(string url)
        {
            if (_fetching) return;
            _fetching = true;
            _btnAddJump.Enabled = false;
            SetHint(_hintJump, null, L.T("正在下载订阅…", "Downloading the subscription…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<JumpNode> nodes = null;
                int unknown = 0;
                string err = null;
                try { nodes = Subscription.Parse(Subscription.Fetch(url), out unknown); }
                catch (Exception e) { err = Updater.Explain(e); App.Log("subscription: " + e.Message); }
                if (IsDisposed) return;
                try { BeginInvoke((Action)(() => AfterFetch(url, nodes, unknown, err))); } catch (InvalidOperationException) { }
            });
        }

        void AfterFetch(string url, List<JumpNode> nodes, int unknown, string err)
        {
            _fetching = false;
            Render();
            if (err != null) { SetHint(_hintJump, false, L.T("无法下载订阅：", "Could not download the subscription: ") + err); return; }
            if (nodes.Count == 0)
            {
                SetHint(_hintJump, false, L.T("订阅中没有可识别的节点", "No node in the subscription was recognized") + (unknown > 0 ? L.T("（", " (") + unknown + L.T(" 条无法识别）", " not understood)") : ""));
                return;
            }
            string host = url;
            try { host = new Uri(url).Host; } catch { }
            List<JumpNode> picked = SubscriptionPicker.Pick(FindForm(), nodes, L.T("订阅：", "Subscription: ") + host);
            if (picked == null || picked.Count == 0) { SetHint(_hintJump, null, ""); return; }
            int added = 0, known = 0;
            bool toChain = !_ed.Chain;
            // remembered with the jumps it gave, so 订阅更新 can keep them current
            SubscriptionEntry sub = _subsPending.FirstOrDefault(s => s.Url == url) ??
                                    SubscriptionSync.Read().FirstOrDefault(s => s.Url == url) ?? new SubscriptionEntry { Url = url };
            foreach (JumpNode n in picked)
            {
                string source = n.Name;
                try
                {
                    if (toChain && added == 0) _ed.SwitchToChain(new[] { n });
                    else _ed.AddJump(n);
                    _addedJumps.Add(n.Name);
                    sub.Nodes.RemoveAll(x => x.Key == n.Name);
                    sub.Nodes.Add(new KeyValuePair<string, string>(n.Name, source));
                    added++;
                }
                catch (InvalidOperationException) { known++; }
                catch (Exception e) { App.Log("subscription node " + n.Name + ": " + e.Message); known++; }
            }
            if (added > 0)
            {
                ShowInput(0, false);
                sub.Checked = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                SubscriptionSync.Merge(_subsPending, new[] { sub });
            }
            SetHint(_hintJump, added > 0,
                added == 0 ? L.T("所选节点均已在列表中", "The ticked nodes are on the list already")
                : (toChain ? L.T("将改为链式代理，", "Switches to Chained; ") : "") + L.T("已加入 ", "added ") + added + L.T(" 个节点", added == 1 ? " node" : " nodes") +
                  (known > 0 ? L.T("（", " (") + known + L.T(" 个已在列表中）", " already on the list)") : ""));
            Render();
        }

        void RemoveJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (!CanRemoveJump(j)) return;
            try
            {
                bool direct = _liveState == 1 && j.Name == _liveJumpNow && _switchJumpAfterSave == null; // in use itself, not through 自动切换
                _ed.RemoveJump(j.Name);
                _addedJumps.Remove(j.Name);
                if (_switchJumpAfterSave == j.Name) _switchJumpAfterSave = null;
                JumpEntry next = _ed.Jumps.FirstOrDefault(x => !x.Dead && !x.Auto);
                SetHint(_hintJump, true, L.T("已删除「", "Deleted \"") + j.Name + L.T("」", "\"") +
                    (direct && next != null ? L.T("，保存后改用", "; after saving, uses ") + JumpLabel(next.Name) : ""));
            }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
        }

        /// <summary>A jump dragged to another place in the list: the order 自动切换 tries them in.</summary>
        void MoveJump(int from, int to)
        {
            var j = from >= 0 && from < _lstJumps.Items.Count ? _lstJumps.Items[from] as JumpEntry : null;
            if (j == null || !JumpsEditable) return;
            try { _ed.MoveJump(j.Name, to); }
            catch (Exception e) { SetHint(_hintJump, false, e.Message); }
            Render();
            int at = _ed.JumpOrder.IndexOf(j.Name);
            if (at >= 0 && at < _lstJumps.Items.Count) _lstJumps.SelectedIndex = at;
        }

        /// <summary>
        /// The 自动切换 switch: on, the jump group uses the fallback group of the jumps (added to the
        /// profile the first time); off, the jump it uses now (or the one in use before) stays.
        /// </summary>
        void ToggleAuto()
        {
            if (!JumpsEditable || _directView || !_tgAuto.Enabled) return;
            if (!AutoAfter)
            {
                string name = _ed.AutoJumpGroup;
                if (name == null)
                {
                    try { name = _ed.AddAutoJump(); }
                    catch (Exception e) { SetHint(_hintJump, false, e.Message); Render(); return; }
                }
                _switchJumpAfterSave = _liveState == 1 && _liveJumpNow == name ? null : name;
                // with an IP-whitelisted residential, every jump's IP must be on its list
                bool whitelist = _ed.Exits.Any(x => x.User.Length == 0);
                SetHint(_hintJump, null, L.T("跳板失效时按列表顺序换用下一个，可拖动调整顺序", "A failed jump gives way to the next in the list; drag to change the order") +
                    (whitelist ? L.T("；住宅使用 IP 白名单时，需将所有跳板的 IP 加入白名单", "; with an IP-whitelisted residential, every jump's IP must be on the list") : ""));
            }
            else
            {
                string live = _liveState == 1 ? _liveJumpNow : null;
                string keep = live != null && live != _ed.AutoJumpGroup ? live : ConcreteJump();
                _switchJumpAfterSave = keep == null || keep == live ? null : keep;
                DropUnusedAuto();
                SetHint(_hintJump, null, "");
            }
            Render();
        }

        /// <summary>跳板自动切换 added in this session but no longer picked: taken out again, so it is no change.</summary>
        void DropUnusedAuto()
        {
            if (_ed == null || !_ed.AutoJumpAddedNow || AfterJump == _ed.AutoJumpGroup) return;
            try { _ed.RemoveAutoJump(); }
            catch (Exception e) { App.Log("auto jump: " + e.Message); }
        }

        string JumpLabel(string name)
        {
            if (name != null && _ed != null && name == _ed.AutoJumpGroup) return L.T("跳板自动切换", "automatic jump switching");
            return (_directView ? L.T("节点「", "node \"") : L.T("跳板「", "jump \"")) + name + L.T("」", "\"");
        }

        /// <summary>A jump switch as one pending change.</summary>
        string SwitchJumpText(string name)
        {
            if (_ed != null && name == _ed.AutoJumpGroup) return ProfileEditor.AutoOnText;
            return (AutoLive ? L.T("关闭跳板自动切换，改用", "Turn automatic jump switching off and use ") : L.T("切换到", "Switch to ")) + JumpLabel(name);
        }

        /// <summary>The first real jump: what 自动切换 uses now when known, else the first in the list.</summary>
        string ConcreteJump()
        {
            if (_liveAutoNow != null && _ed.Jumps.Any(x => x.Name == _liveAutoNow && x.IsProxy && !x.Dead)) return _liveAutoNow;
            JumpEntry first = _ed.Jumps.FirstOrDefault(x => x.IsProxy && !x.Dead && !x.Auto);
            return first != null ? first.Name : null;
        }

        /// <summary>
        /// 使用 on a jump: the jump the residentials (and 直连) go through, after 保存并生效; on the
        /// one in use it takes back a pending switch. 自动切换 then is off.
        /// </summary>
        void UseJump()
        {
            var j = _lstJumps.SelectedItem as JumpEntry;
            if (!CanUseJump(j)) return;
            _switchJumpAfterSave = _liveState == 1 && j.Name == _liveJumpNow ? null : j.Name;
            DropUnusedAuto();
            SetHint(_hintJump, null, "");
            Render();
        }

        bool ConfirmJumpOnly()
        {
            return Dialog.Show(this,
                L.T("本机 → 节点 → 网站，不经过住宅。\n\n", "PC → node → site, without the residential.\n\n") +
                L.T("• 网站看到的是节点服务器的 IP（通常为机房 IP，而非住宅 IP），对 IP 有要求的网站和账号可能受到影响\n", "• Sites see the node server's IP (usually a datacenter IP, not a residential one), which may affect sites and accounts that care about the IP\n") +
                L.T("• 「跳板节点」将显示为「直连节点」，在其中选择要使用的节点（默认为当前标记「使用中」的节点）\n", "• Jump nodes become Direct nodes; pick the one to use there (the one marked In use now)\n") +
                L.T("• 住宅出口会保留，选择「链式代理」并点击「保存并生效」即可切换回来\n\n", "• The residential exits all stay; pick Chained and click Save and apply to switch back\n\n") +
                L.T("切换过程中断网保护始终开启，真实 IP 不会泄漏。", "Protection stays on throughout, so the real IP does not leak."),
                L.T("ClashGuard · 切换到直连？", "ClashGuard · Switch to Direct?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                L.T("切换到直连", "Switch to Direct"), L.T("取消", "Cancel")) == DialogResult.Yes;
        }

        /// <summary>
        /// The 出口方式 radios pick, for 保存并生效: 只用跳板 the jump group in the exit group
        /// (added to the profile first, the first time); 经过住宅 the residential in use
        /// before, else the one selected in the list, or the first one.
        /// </summary>
        void UseMode(bool jumpOnly, bool confirm)
        {
            if (_busy || _ed == null || _ed.Problem != null || !_ed.Chain || _ed.JumpProblem != null) return;
            if (!jumpOnly)
            {
                if (_rbVia.Checked) return;
                if (_ed.Exits.Count == 0) { SetHint(_hintMode, false, L.T("尚未添加住宅，请先在下方「住宅出口」中添加", "No residential yet: add one under Residential exits below")); return; }
                bool liveVia = _liveState == 1 && _ed.Exits.Any(x => x.Name == _liveNow);
                PickExit(liveVia ? _liveNow : (_lstExits.SelectedItem as ExitEntry ?? _ed.Exits[0]).Name);
                return;
            }
            if (_rbOnly.Checked) return;
            if (!_ed.JumpOnlyOption)
            {
                if (confirm && !ConfirmJumpOnly()) return;
                try { _ed.AddJumpOnlyOption(); }
                catch (Exception e) { SetHint(_hintMode, false, e.Message); Render(); return; }
            }
            // 直连: the node is the exit, so it must not switch by itself. 自动切换 in use (or
            // picked) gives way to the jump it uses now.
            string jp = _switchJumpAfterSave ?? (_liveState == 1 ? _liveJumpNow : null);
            string fixedJump = jp != null && jp == _ed.AutoJumpGroup ? ConcreteJump() : null;
            if (fixedJump != null) _switchJumpAfterSave = fixedJump == _liveJumpNow ? null : fixedJump;
            DropUnusedAuto();
            PickExit(_ed.JumpGroup);
            if (fixedJump != null)
                SetHint(_hintMode, null, L.T("直连模式不使用跳板自动切换，保存后固定使用", "Direct does not use automatic jump switching; after saving it stays on ") + JumpLabel(fixedJump));
        }

        /// <summary>Picks the exit-group member to use after 保存并生效; the one in use takes back a pending switch.</summary>
        void PickExit(string member)
        {
            _switchExitAfterSave = _liveState == 1 && member == _liveNow ? null : member;
            SetHint(_hintMode, null, "");
            SetHint(_hintExit, null, "");
            Render();
        }

        /// <summary>A share link of a jump (hysteria2:// etc.), not a residential socks5:// address.</summary>
        static bool IsJumpLink(string t)
        {
            int i = (t ?? "").IndexOf("://", StringComparison.Ordinal);
            if (i <= 0) return false;
            string scheme = t.Substring(0, i).Trim().ToLowerInvariant();
            return scheme != "socks5" && scheme != "socks" && scheme != "socks5h";
        }

        void PreviewExit()
        {
            string t = _tbExit.Text.Trim();
            if (t.Length == 0) { SetHint(_hintExit, null, ""); return; }
            if (IsJumpLink(t)) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try { SetHint(_hintExit, true, LinkParser.ParseResidential(t).Summary); }
            catch (Exception e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
        }

        static readonly string JumpLinkHere = L.T("这是跳板链接，请粘贴到上方「跳板节点」的输入框中", "This is a jump link: paste it into the Jump nodes box above");

        /// <summary>The exit to replace: the selected one, or the only one.</summary>
        ExitEntry TargetExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null && _ed != null && _ed.Exits.Count == 1) x = _ed.Exits[0];
            return x;
        }

        /// <summary>更换 on a residential row: the box below the list takes its new address.</summary>
        void OpenReplace()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy) return;
            _replaceExit = x.Name;
            _btnAddExit.Text = L.T("更换", "Replace");
            _btnAddExit.Glyph = Theme.GlyphSwitch;
            ShowInput(1, true);
            SetHint(_hintExit, null, L.T("更换「", "Replace \"") + x.Name + L.T("」的地址", "\" with a new address"));
        }

        void ReplaceExit()
        {
            if (!_btnAddExit.Enabled) return;
            ExitEntry x = _replaceExit != null ? _ed.Exits.FirstOrDefault(e => e.Name == _replaceExit) : TargetExit();
            if (x == null) { SetHint(_hintExit, false, L.T("请先在上方列表中选中要更换的住宅出口", "First select the residential exit to replace in the list above")); return; }
            if (IsJumpLink(_tbExit.Text.Trim())) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try
            {
                Residential r = LinkParser.ParseResidential(_tbExit.Text);
                _ed.ReplaceExit(x.Name, r);
                ShowInput(1, false);
                SetHint(_hintExit, true, (_ed.Exits.Count > 1 ? L.T("「", "\"") + x.Name + L.T("」", "\"") : L.T("住宅出口", "The residential exit")) + L.T("将更换为 ", " becomes ") + r.Host + ":" + r.Port);
            }
            catch (FormatException e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        void AddExit()
        {
            if (!_btnAddExit.Enabled) return;
            if (IsJumpLink(_tbExit.Text.Trim())) { SetHint(_hintExit, false, JumpLinkHere); return; }
            try
            {
                Residential r = LinkParser.ParseResidential(_tbExit.Text);
                bool first = _ed.Exits.Count == 0;
                string name = _ed.AddExit(r);
                _addedExits.Add(name);
                ShowInput(1, false);
                // The first residential of a 「只用跳板」 deploy is what it was added for: use it
                // after the save (picking 「只用跳板」 again takes that back).
                if (first) _switchExitAfterSave = name;
                SetHint(_hintExit, true, L.T("已加入「", "Added \"") + name + L.T("」", "\"") +
                    (first ? L.T("，保存后改为链式代理", "; after saving it switches to Chained") : ""));
            }
            catch (FormatException e) { SetHint(_hintExit, false, L.T("无法识别：", "Not recognized: ") + e.Message); }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        void RemoveExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy || _ed == null || !(_ed.Exits.Count > 1 || _ed.JumpOnlyOption)) return;
            try
            {
                bool inUse = x.InUse;
                _ed.RemoveExit(x.Name);
                _addedExits.Remove(x.Name);
                if (_switchExitAfterSave == x.Name) _switchExitAfterSave = null;
                if (_replaceExit == x.Name) ShowInput(1, false);
                SetHint(_hintExit, true, L.T("已删除「", "Deleted \"") + x.Name + L.T("」", "\"") +
                    (!inUse ? "" : _ed.Exits.Count > 0 ? L.T("，保存后改用「", "; after saving, uses \"") + _ed.Exits[0].Name + L.T("」", "\"") : L.T("，保存后改为直连", "; after saving, switches to Direct")));
            }
            catch (Exception e) { SetHint(_hintExit, false, e.Message); }
            Render();
        }

        /// <summary>「用这个」 on a residential: use it (经过住宅, also when 只用跳板 was on) after 保存并生效.</summary>
        void UseExit()
        {
            var x = _lstExits.SelectedItem as ExitEntry;
            if (x == null || _busy || _ed == null || _ed.Problem != null || AfterExit == x.Name) return;
            PickExit(x.Name);
        }

        /// <summary>
        /// 保存并生效 with only a jump or exit picked: selects them in the running core (like
        /// clicking them in Clash Verge's 代理 page; the profile file does not change), closes
        /// the connections still on the old path, makes sure Clash Verge will not put the old
        /// ones back when it starts, and reports the new exit IP.
        /// </summary>
        void ApplySwitches()
        {
            if (_liveState == 0) { Status(L.T("正在读取当前线路，请稍后再点击「保存并生效」。", "Reading the current route; click Save and apply in a moment.")); return; }
            if (_liveState != 1 || _liveExits == null) { Status(L.T("无法连接内核，暂时无法切换线路，请稍后重试。", "Cannot reach the core, so the route cannot be switched. Try again in a moment."), false); QueryLive(); return; }
            string jumpGroup = _ed.JumpGroup, exitGroup = _ed.ExitGroup;
            string jump = _switchJumpAfterSave, exit = _switchExitAfterSave;
            string reload = L.T("：内核尚未加载，请稍后重试", ": the core has not loaded it yet; try again in a moment");
            if (jump != null && (_liveJumps == null || !_liveJumps.Contains(jump))) { Status(JumpLabel(jump) + reload, false); return; }
            if (exit != null && !_liveExits.Contains(exit)) { Status(ExitLabel(exit) + reload, false); return; }

            var picks = new List<KeyValuePair<string, string>>();
            if (jump != null) picks.Add(new KeyValuePair<string, string>(jumpGroup, jump));
            if (exit != null) picks.Add(new KeyValuePair<string, string>(exitGroup, exit));
            List<string> residentials = _ed.Exits.Select(x => x.Name).ToList();
            string exitAfter = exit ?? _liveNow;
            string done = Applied(PendingItems()) + "\n";
            string unreachable = L.T("海外出口测试未通过：", "The overseas exit did not test through: ") +
                (jump != null || IsJumpOnly(exitAfter) ? L.T("该跳板可能无法连接", "this jump may be unreachable") : L.T("该住宅可能无法连接（账号密码错误或已过期）", "this residential may be unreachable (wrong or expired username and password)")) +
                L.T("，建议切换回原线路。断网保护已开启，真实 IP 不会泄漏。", ". Try switching back to the previous route. Protection is on, so the real IP does not leak.");

            if (_app != null) _app.ExpectExitChange(); // a switch here is no surprise: no IP-change alert
            SetBusy(true);
            Status(L.T("正在切换…", "Switching…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> all;
                // A new jump moves every residential and 只用跳板; a new exit moves what went through the old one.
                var closeVia = new List<string>();
                int switched = 0;
                foreach (var p in picks)
                {
                    string old = Verge.GroupNow(p.Key, out all);
                    string err = Verge.Select(p.Key, p.Value);
                    if (err != null)
                    {
                        string head = switched > 0 ? L.T("切换未完成：", "The switch did not finish: ") : L.T("未切换：", "Not switched: ");
                        OnUi(() => { SetBusy(false); Status(head + err, false); QueryLive(); });
                        return;
                    }
                    switched++;
                    App.Log("nodes: " + (p.Key == exitGroup ? "exit" : "jump") + " switched");
                    if (old == null || old == p.Value) continue;
                    if (p.Key == jumpGroup) { closeVia.AddRange(residentials); closeVia.Add(jumpGroup); }
                    else closeVia.Add(old);
                }
                int closed = closeVia.Count > 0 ? Math.Max(0, Verge.CloseConnectionsVia(closeVia.Distinct().ToList())) : 0;

                // Clash Verge selects the node it recorded for each group again whenever it
                // starts; when that record disagrees, drop it (Clash Verge stopped meanwhile).
                string note = "";
                var stale = new List<KeyValuePair<string, string>>();
                foreach (var p in CoreHost.Current.IsVerge ? picks : new List<KeyValuePair<string, string>>()) // (the built-in core keeps the choice itself)
                {
                    bool unknown;
                    string rec = Verge.RecordedSelection(p.Key, out unknown);
                    if (unknown) note = L.T("\n注意：无法识别 Clash Verge 的 profiles.yaml 格式，", "\nNote: Clash Verge's profiles.yaml has an unknown format, so ") + Redo(picks);
                    else if (rec != null && rec != p.Value) stale.Add(p);
                }
                if (stale.Count > 0 && CoreHost.Current.IsVerge)
                {
                    OnUi(() => Status(L.T("已切换。Clash Verge 仍记录着原来的选择，正在清除（将重启 Clash Verge，断网保护不受影响）…", "Switched. Clash Verge still remembers the old choice; clearing it (Clash Verge restarts; protection is not affected)…")));
                    int forgot = 0;
                    string rerr = Verge.Restart(() => { foreach (var p in stale) if (Verge.ForgetRecordedSelection(p.Key)) forgot++; }, m => OnUi(() => Status(m)));
                    if (rerr != null) note = "\n" + rerr;
                    else if (forgot < stale.Count) note = L.T("\n注意：未能修改 Clash Verge 的记录，", "\nNote: Clash Verge's record could not be changed, so ") + Redo(stale);
                    // The core may have restarted with Clash Verge: wait for it and make sure the choices held.
                    var sw = Stopwatch.StartNew();
                    string now2 = null;
                    while (now2 == null && sw.Elapsed.TotalSeconds < 45)
                    {
                        Thread.Sleep(3000);
                        now2 = Verge.GroupNow(picks[0].Key, out all);
                    }
                    foreach (var p in picks)
                    {
                        string n = Verge.GroupNow(p.Key, out all);
                        if (n != null && n != p.Value) Verge.Select(p.Key, p.Value);
                    }
                }

                ExitState xs = null;
                try { xs = Probe.Exits(); } catch { }
                bool good = xs != null && xs.Overseas != null && xs.Overseas.Ok && !Probe.IsLeak(xs);
                string ip = xs != null && xs.Overseas != null && xs.Overseas.Ok
                    ? L.T("海外出口：", "Overseas exit: ") + xs.Overseas.Country + " " + xs.Overseas.Ip + (Probe.IsLeak(xs) ? L.T("  ✗ 疑似国内 IP，请检查", "  ✗ looks like a domestic IP: check it!") : "")
                    : unreachable;
                string msg = done + ip +
                    (closed > 0 ? L.T("\n旧连接已断开，刷新网页即可", "\nOld connections were dropped; reload the page") : "") + note;
                OnUi(() =>
                {
                    _switchJumpAfterSave = _switchExitAfterSave = null;
                    SetBusy(false);
                    Status(msg, good);
                    QueryLive();
                    Render();
                    if (_app != null) { _app.ExpectExitChange(); _app.RefreshNow(); }
                });
            });
        }

        static string Redo(IEnumerable<KeyValuePair<string, string>> picks)
        {
            return L.T("Clash Verge 重启后可能恢复原来的选择，届时请在其「代理」页将", "Clash Verge may switch back after a restart; then, on its Proxies page, set ") +
                string.Join(L.T("、", ", "), picks.Select(p => L.T("「", "\"") + p.Key + L.T("」选为「", "\" to \"") + p.Value + L.T("」", "\""))) + L.T("。", ".");
        }

        void PreviewRoute()
        {
            string t = _tbRoute.Text.Trim();
            if (t.Length == 0) { SetHint(_hintRoute, null, ""); return; }
            try { SetHint(_hintRoute, true, L.T("地址 ", "Address ") + ProfileEditor.RouteHost(t)); }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
        }

        void AddRoute()
        {
            if (!_btnAddRoute.Enabled) return;
            try
            {
                string host = _ed.AddRoute(_tbRoute.Text);
                ShowInput(2, false);
                SetHint(_hintRoute, true, L.T("已加入 ", "Added ") + host);
            }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
            Render();
        }

        void RemoveRoute()
        {
            var r = _lstRoutes.SelectedItem as RouteEntry;
            if (r == null || r.IsExit || _busy) return;
            try
            {
                _ed.RemoveRoute(r.Host);
                SetHint(_hintRoute, true, L.T("已删除 ", "Deleted ") + r.Host);
            }
            catch (Exception e) { SetHint(_hintRoute, false, e.Message); }
            Render();
        }

        void Undo()
        {
            Reload();
            _lbStatus.Set(Mark.None, L.T("改动已撤销，已重新读取配置文件。", "Changes undone; the profile was read again."));
        }

        // ------------------------------------------------------------ save

        void Status(string text, bool? ok = null)
        {
            _pendingShown = false;
            // null: still working (a result is true or false)
            _lbStatus.Set(ok == true ? Mark.Ok : ok == false ? Mark.Fail : Mark.Wait, text);
        }

        /// <summary>
        /// Runs <paramref name="a"/> on the UI thread. The core answers in a few milliseconds, often
        /// before the window handle exists (the form is built, then hosted and shown): BeginInvoke
        /// throws then, so such actions wait in a queue until the handle is created.
        /// </summary>
        void OnUi(Action a)
        {
            lock (_uiQueue)
            {
                if (!_uiReady) { _uiQueue.Add(a); return; }
            }
            try { if (!IsDisposed) BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            List<Action> queued;
            lock (_uiQueue)
            {
                _uiReady = true;
                queued = new List<Action>(_uiQueue);
                _uiQueue.Clear();
            }
            foreach (Action a in queued)
                try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _liveRetry.Stop();
            _clipTimer.Stop();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _liveRetry.Dispose(); _clipTimer.Dispose(); _tips.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
