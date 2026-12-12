using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ExitLock
{
    sealed partial class NodesForm
    {
        // ------------------------------------------------------------ the clipboard

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        uint _clipSeq;          // the clipboard looked at last (0: not yet)
        string _clipFilled;     // what was put into a box from it (replaced by a newer copy while still there)

        /// <summary>
        /// A node link newly on the clipboard goes into its box (a jump link above, a residential below), for
        /// 添加 to take: only while this page is in view in the active window, only into an empty box (or one
        /// still holding the last such fill), and not when the profile has that node already. Nothing is
        /// added by itself, and the clipboard is not read again until it changes.
        /// </summary>
        void CheckClipboard()
        {
            if (_busy || _ed == null || _ed.Problem != null || !Visible) return;
            Form top = TopLevelControl as Form;
            if (top == null || Form.ActiveForm != top) return;
            uint seq = GetClipboardSequenceNumber();
            if (seq == _clipSeq) return;
            _clipSeq = seq;
            string t;
            try { t = Clipboard.ContainsText() ? (Clipboard.GetText() ?? "").Trim() : ""; }
            catch { _clipSeq = 0; return; } // held by another program: try again
            OfferLink(t);
        }

        /// <summary>Puts <paramref name="t"/> into the jump or residential box when it is a node link not in the profile yet.</summary>
        void OfferLink(string t)
        {
            t = (t ?? "").Trim();
            if (t.Length < 8 || t.Length > 4096 || t.IndexOf('\n') >= 0) return; // one link
            if (t == _tbJump.Text.Trim() || t == _tbExit.Text.Trim()) return;
            if (IsJumpLink(t))
            {
                JumpNode n;
                try { n = LinkParser.ParseJump(t); }
                catch { return; }
                if (_ed.Jumps.Any(j => j.IsProxy && string.Equals(j.Server, n.Host, StringComparison.OrdinalIgnoreCase) && j.Port == n.Port && j.Name == n.Name)) return;
                if (!_tbJump.Enabled || (_tbJump.Text.Trim().Length > 0 && _tbJump.Text != _clipFilled)) return;
                _clipFilled = t;
                if (!_inputs[0].Visible) ShowInput(0, true);
                _tbJump.Text = t; // (its preview line says what it is)
                SetHint(_hintJump, true, L.T("已从剪贴板填入：", "From the clipboard: ") + n.Summary + (n.Name.Length > 0 ? " · " + n.Name : ""));
                _body.ScrollControlIntoView(_tbJump.Parent ?? _tbJump);
                return;
            }
            // a residential: a socks5:// link, an http(s):// proxy with a user (not any web address), or
            // host:port:username:password with a dotted host (not any "a:b" text)
            if (!t.StartsWith("socks", StringComparison.OrdinalIgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(t, @"^https?://[^/@\s]+@[A-Za-z0-9.\-_]+:\d{1,5}/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(t, @"^[A-Za-z0-9.-]+\.[A-Za-z0-9-]+:\d{2,5}:[^\s:]+:\S+$")) return;
            Residential r;
            try { r = LinkParser.ParseResidential(t); }
            catch { return; }
            if (_ed.Exits.Any(x => string.Equals(x.Host, r.Host, StringComparison.OrdinalIgnoreCase) && x.Port == r.Port && x.User == r.Username)) return;
            if (!_tbExit.Enabled || (_tbExit.Text.Trim().Length > 0 && _tbExit.Text != _clipFilled)) return;
            _clipFilled = t;
            if (!_inputs[1].Visible || _replaceExit != null) { _replaceExit = null; ShowInput(1, true); }
            _tbExit.Text = t;
            SetHint(_hintExit, true, L.T("已从剪贴板填入：", "From the clipboard: ") + r.Summary);
            _body.ScrollControlIntoView(_tbExit.Parent ?? _tbExit);
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            _body.Enabled = !busy && _ed != null && _ed.Problem == null;
            UpdateButtons();
        }

        void Save()
        {
            if (!Pending || _busy) return;
            if (_preview)
            {
                Dialog.Show(this, L.T("预览模式不写入。改动：\n• ", "Preview mode writes nothing. Changes:\n• ") + string.Join("\n• ", PendingItems()), "ExitLock");
                return;
            }
            // the subscription rules for the jumps as they are now (imported, refreshed, deleted)
            SyncSubscriptionRoutes();
            // Only a jump or exit picked: the profile stays as it is.
            if (!_ed.Dirty) { ApplySwitches(); return; }
            if (_ed.ChangedOnDisk())
            {
                Dialog.Show(this,
                    L.T("配置文件刚被其他程序修改过，本次未保存。\n\n请点击「撤销改动」重新读取后再修改。", "The profile was just changed by another program, so nothing was saved.\n\nClick Undo changes to read it again, then make your changes once more."),
                    "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_app != null) _app.ExpectExitChange();
            SetBusy(true);
            Status(L.T("正在校验新配置…", "Checking the new profile…"));
            byte[] next = _ed.ToBytes(), prev = _ed.OriginalBytes;
            List<string> needles = _ed.Needles();
            List<string> added = new List<string>(_addedJumps);
            List<string> addedExits = new List<string>(_addedExits);
            List<string> expectMembers = _ed.Chain ? _ed.Jumps.Select(j => j.Name).ToList() : null;
            string exitGroup = _ed.ExitGroup;
            // Every member of the exit group (the residentials, and the jump group for 只用跳板).
            List<string> exits = new List<string>(_ed.ExitMembers);
            List<string> residentials = _ed.Exits.Select(x => x.Name).ToList();
            string jumpGroup = _ed.Chain && _ed.JumpProblem == null ? _ed.JumpGroup : null;
            string switchJump = jumpGroup != null && _ed.Jumps.Any(j => j.Name == _switchJumpAfterSave && !j.Dead) ? _switchJumpAfterSave : null;
            string switchExit = _switchExitAfterSave != null && exits.Contains(_switchExitAfterSave) ? _switchExitAfterSave : null;
            string switchExitLabel = switchExit != null ? ExitLabel(switchExit) : null;
            bool switchExitIsJump = switchExit != null && switchExit == jumpGroup;
            var expect = new Dictionary<string, List<string>> { { exitGroup, exits } };
            if (expectMembers != null) expect[_ed.JumpGroup] = expectMembers;
            bool exitChanged = _ed.Changes.Any(c => c.StartsWith(L.T("住宅出口", "Residential exit"), StringComparison.Ordinal));
            string applied = Applied(PendingItems());
            int changeCount = _ed.Changes.Count;
            List<SubscriptionEntry> subsPending = new List<SubscriptionEntry>(_subsPending);
            ProfileEditor saved = _ed;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> tmp;
                string prevNow = Verge.GroupNow(exitGroup, out tmp);
                string prevJump = jumpGroup != null ? Verge.GroupNow(jumpGroup, out tmp) : null;

                // 1. Validate a copy with the core; nothing on disk changes if it fails.
                string pending = Path.Combine(Paths.DataDir, "nodes-pending.yaml");
                string err = null, skipped = null;
                try
                {
                    File.WriteAllBytes(pending, next);
                    err = CoreCheck.Validate(pending);
                }
                catch (Exception e) { skipped = e.Message; }
                finally { try { File.Delete(pending); } catch { } }
                if (err != null)
                {
                    OnUi(() => { SetBusy(false); Render(); Status(L.T("内核校验未通过，配置未写入，没有任何更改：\n", "The core check failed. The profile was not written, and nothing changed:\n") + err, false); });
                    return;
                }

                // 2. Back up, write, load it into the core (Clash Verge restarts; the built-in core reloads).
                string backup = _path + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                DateTime t0 = DateTime.Now;
                try
                {
                    File.Copy(_path, backup, true);
                    File.WriteAllBytes(_path, next);
                }
                catch (Exception e)
                {
                    OnUi(() => { SetBusy(false); Render(); Status(L.T("写入配置失败（未作更改）：", "Writing the profile failed (nothing changed): ") + e.Message, false); });
                    return;
                }
                App.Log("nodes: profile written (" + changeCount + " changes), loading it into " + CoreHost.Current.Name);
                // the subscriptions the jumps came from, for 订阅更新 (only jumps that are in the written profile)
                try
                {
                    List<SubscriptionEntry> subs = SubscriptionSync.Read();
                    SubscriptionSync.Merge(subs, subsPending);
                    SubscriptionSync.Prune(subs, saved);
                    SubscriptionSync.Write(subs);
                }
                catch (Exception e) { App.Log("subscriptions: " + e.Message); }
                OnUi(() => Status((skipped != null ? L.T("（未进行内核校验：", "(no core check: ") + skipped + L.T("）\n", ")\n") : "") + L.T("正在加载新配置…", "Loading the new profile…")));
                // A queued switch: drop Clash Verge's record of that group while it is stopped,
                // when it names another member (it would put that one back on every start).
                Action whileStopped = null;
                if (switchJump != null || switchExit != null)
                    whileStopped = () =>
                    {
                        foreach (var g in new[] { new[] { jumpGroup, switchJump }, new[] { exitGroup, switchExit } })
                        {
                            if (g[1] == null) continue;
                            try
                            {
                                bool unknown;
                                string rec = Verge.RecordedSelection(g[0], out unknown);
                                if (rec != null && rec != g[1]) Verge.ForgetRecordedSelection(g[0]);
                            }
                            catch (Exception e) { App.Log("forget selection: " + e.Message); }
                        }
                    };
                string restartErr = CoreHost.ApplyProfile(_path, whileStopped, m => OnUi(() => Status(m)));
                if (restartErr != null)
                {
                    OnUi(() => Done(false, L.T("配置已写入（旧配置备份在 ", "The profile is written (the old one is backed up at ") + Path.GetFileName(backup) + L.T("），但：", "), but: ") + restartErr));
                    return;
                }

                // 3. Wait until the regenerated runtime config has the new nodes and the internet works.
                OnUi(() => Status(L.T("正在测试外网…", "Testing overseas access…")));
                Outcome o = WaitLive(t0, needles, expect);
                if (!o.Loaded || !o.Egress)
                {
                    OnUi(() => OfferRollback(o, prev, backup));
                    return;
                }

                // 4. Report: latency of each new jump, and the exit IP when the exit changed.
                var sb = new StringBuilder(applied);
                foreach (string name in added)
                {
                    if (expectMembers == null || !expectMembers.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n跳板「", "\nJump \"") + name + L.T("」", "\"") + (ms.HasValue ? L.T("延迟 ", " latency ") + ms.Value + " ms" : L.T("测速未通过：", " failed the speed test: ") + why + L.T("（链接可能有误，或节点未运行）", " (the link may be wrong, or the node is down)")));
                }
                foreach (string name in addedExits)
                {
                    if (!exits.Contains(name)) continue;
                    string why;
                    int? ms = Verge.Delay(name, out why);
                    sb.Append(L.T("\n住宅「", "\nResidential \"") + name + L.T("」", "\"") + (ms.HasValue
                        ? L.T("延迟 ", " latency ") + ms.Value + " ms"
                        : L.T("测速未通过：", "Speed test failed: ") + why + L.T("（账号密码可能有误、住宅已过期，或不支持经跳板连接）", " (the username or password may be wrong, the residential may have expired, or it does not accept connections through the jump)")));
                }
                // The queued jump switch; otherwise keep the jump in use.
                bool switched = false;
                if (switchJump != null)
                {
                    string serr = Verge.Select(jumpGroup, switchJump);
                    if (serr != null) sb.Append(L.T("\n未能切换到", "\nCould not switch to ") + JumpLabel(switchJump) + L.T("：", ": ") + serr);
                    else
                    {
                        App.Log("nodes: jump switched after save");
                        Verge.CloseConnectionsVia(new List<string>(residentials) { jumpGroup });
                        switched = exitChanged = true;
                    }
                }
                else if (prevJump != null)
                {
                    string nowJump = Verge.GroupNow(jumpGroup, out tmp);
                    if (nowJump != null && nowJump != prevJump && tmp.Contains(prevJump)) Verge.Select(jumpGroup, prevJump);
                }
                // The queued exit switch; otherwise keep the exit in use. If that was deleted,
                // the core falls back to the first one: say so.
                if (switchExit != null)
                {
                    string serr = Verge.Select(exitGroup, switchExit);
                    if (serr != null) sb.Append(L.T("\n未能切换到", "\nCould not switch to ") + switchExitLabel + L.T("：", ": ") + serr);
                    else
                    {
                        App.Log("nodes: exit switched after save");
                        if (prevNow != null && prevNow != switchExit) Verge.CloseConnectionsVia(prevNow);
                        switched = exitChanged = true;
                    }
                }
                else
                {
                    string nowAfter = Verge.GroupNow(exitGroup, out tmp);
                    if (prevNow != null && nowAfter != null && nowAfter != prevNow)
                    {
                        if (exits.Contains(prevNow)) Verge.Select(exitGroup, prevNow);
                        else
                        {
                            sb.Append(L.T("\n已删除正在使用的出口，当前使用「", "\nThe deleted exit was in use; now it is \"") + nowAfter + L.T("」", "\""));
                            exitChanged = true;
                        }
                    }
                }
                bool good = true;
                if (exitChanged)
                {
                    try
                    {
                        ExitState x = Probe.Exits();
                        bool seen = x.Overseas != null && x.Overseas.Ok;
                        sb.Append(seen
                            ? L.T("\n海外出口：", "\nOverseas exit: ") + x.Overseas.Country + " " + x.Overseas.Ip + (Probe.IsLeak(x) ? L.T("  ✗ 疑似国内 IP，请检查", "  ✗ looks like a domestic IP: check it!") : "")
                            : switched && switchExitIsJump
                            ? L.T("\n海外出口测试未通过：该跳板可能无法连接，建议切换回原线路。断网保护已开启，真实 IP 不会泄漏。", "\nThe overseas exit did not test through: this jump may be unreachable. Try switching back to the previous route. Protection is on, so the real IP does not leak.")
                            : L.T("\n暂未测得海外出口", "\nThe overseas exit has not tested yet"));
                        if (switched && (!seen || Probe.IsLeak(x))) good = false;
                    }
                    catch { }
                }
                string report = sb.ToString();
                OnUi(() => Done(good, report));
            });
        }

        sealed class Outcome
        {
            public bool Loaded, Egress;
            public string Detail = "";
        }

        static Outcome WaitLive(DateTime since, List<string> needles, Dictionary<string, List<string>> expect)
        {
            var o = new Outcome();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < WaitSeconds)
            {
                Thread.Sleep(3000);
                if (!o.Loaded)
                {
                    o.Loaded = Verge.RuntimeHas(since, needles);
                    if (o.Loaded && expect != null)
                    {
                        // Best effort: when the API answers, the running core must list exactly these members.
                        foreach (var g in expect)
                        {
                            List<string> live = Verge.GroupMembers(g.Key);
                            if (live != null && !live.SequenceEqual(g.Value)) o.Loaded = false;
                        }
                    }
                    if (!o.Loaded) continue;
                }
                CoreCheck.Readiness r = CoreCheck.Ready();
                o.Egress = r.Service && r.Tun && r.Egress;
                o.Detail = !r.Service ? (CoreHost.Current.IsVerge ? L.T("Clash Verge 服务未运行", "The Clash Verge service is not running") : CoreHost.Current.DisplayStart + L.T("未运行", " is not running")) : !r.Tun ? L.T("虚拟网卡（TUN）未连接", "The virtual adapter (TUN) is not connected") : r.EgressDetail;
                if (o.Egress) break;
            }
            return o;
        }

        void OfferRollback(Outcome o, byte[] prev, string backup)
        {
            string what = !o.Loaded
                ? CoreHost.Current.DisplayStart + L.T("在 ", " did not load the new profile within ") + WaitSeconds + L.T(" 秒内未加载新配置。", " seconds.")
                : L.T("新配置已加载，但 ", "The new profile loaded, but overseas access stayed down for ") + WaitSeconds + L.T(" 秒内始终无法访问外网（", " seconds (") + o.Detail + L.T("）。", ").");
            DialogResult r = Dialog.Show(this,
                what + L.T("\n断网保护始终开启，不会泄漏真实 IP，但目前海外网站可能无法访问。\n\n是否恢复为修改前的配置？（推荐）", "\nProtection stays on, so the real IP does not leak, but overseas sites may be unreachable now.\n\nGo back to the profile from before the change? (recommended)"),
                "ExitLock", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1,
                L.T("恢复修改前的配置", "Go back"), L.T("保留当前配置", "Keep this one"));
            if (r != DialogResult.Yes)
            {
                Done(false, what + L.T("\n已保留新配置。修改前的配置备份于 ", "\nThe new profile is kept. The previous one is backed up at ") + Path.GetFileName(backup) + L.T("。", "."));
                return;
            }
            Status(L.T("正在恢复修改前的配置…", "Putting back the previous profile…"));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try
                {
                    File.WriteAllBytes(_path, prev);
                    App.Log("nodes: rolled back");
                    DateTime t0 = DateTime.Now;
                    string err = CoreHost.ApplyProfile(_path, null, m => OnUi(() => Status(m)));
                    if (err != null) msg = L.T("已恢复修改前的配置，但：", "The previous profile is back, but: ") + err;
                    else
                    {
                        Outcome back = WaitLive(t0, new List<string>(), null);
                        msg = back.Egress ? L.T("已恢复修改前的配置，本次改动未保留。", "The previous profile is back; the changes were not kept.")
                                          : L.T("已恢复修改前的配置，但仍无法访问外网（", "The previous profile is back, but overseas access is still down (") + back.Detail + L.T("）。排查步骤见主界面的「遇到问题」页。", "). See the Help page in ExitLock for what to try.");
                    }
                }
                catch (Exception e) { msg = L.T("恢复失败：", "Going back failed: ") + e.Message + L.T("。备份位于 ", ". The backup is at ") + backup; }
                OnUi(() => Done(false, msg));
            });
        }

        void Done(bool ok, string message)
        {
            Reload();
            SetBusy(false);
            Status(message, ok);
            if (_app != null) { _app.ExpectExitChange(); _app.RefreshNow(); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = null; // no focus ring on the first card until the keyboard is used
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing)
            {
                Dialog.Show(this, L.T("正在保存并检查，请等待完成后再关闭。", "Saving and checking; wait for it to finish before closing."), "ExitLock");
                e.Cancel = true;
                return;
            }
            if (Pending && !_preview && e.CloseReason == CloseReason.UserClosing)
            {
                DialogResult r = Dialog.Show(this, L.T("以下改动尚未生效：\n• ", "These changes are not applied yet:\n• ") + string.Join("\n• ", PendingItems()),
                    L.T("ExitLock · 不保存并关闭？", "ExitLock · Close without saving?"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2,
                    L.T("不保存，关闭", "Close without saving"), L.T("返回", "Back"));
                if (r != DialogResult.Yes) { e.Cancel = true; return; }
            }
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ preview

        /// <summary>
        /// The scrolling body. Scrolling (wheel or bar) moves child windows by copying
        /// pixels, and a section that moved while the body re-laid out could leave a
        /// stale copy behind; repaint everything after a scroll.
        /// </summary>
        sealed class RepaintingFlowPanel : FlowLayoutPanel
        {
            public RepaintingFlowPanel() { DoubleBuffered = true; ResizeRedraw = true; Theme.DarkScroll(this); }

            protected override void OnScroll(ScrollEventArgs se)
            {
                base.OnScroll(se);
                Invalidate(true);
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                Invalidate(true);
            }
        }

        void SelectExit(string name)
        {
            for (int i = 0; i < _lstExits.Items.Count; i++)
                if (((ExitEntry)_lstExits.Items[i]).Name == name) _lstExits.SelectedIndex = i;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        readonly List<string> _wheelReport = new List<string>();

        /// <summary>ExitLock.exe --preview-nodes &lt;profile&gt; [png]: no tray, never writes.</summary>
        public static NodesForm Preview(string profile, int column = 0)
        {
            return new NodesForm(null, profile, column);
        }

        // ------------------------------------------------------------ expiry

        void ToggleSaver()
        {
            if (_ed == null || _ed.Problem != null) return;
            try
            {
                if (_ed.SaverOn) _ed.RemoveSaver(); else _ed.AddSaver();
                SetHint(_hintMode, null, "");
            }
            catch (Exception e) { SetHint(_hintMode, false, e.Message); }
            Render();
        }

        /// <summary>A title and a line of text on the left, a switch on the right.</summary>
        static Control SwitchRow(int width, string title, string text, ToggleSwitch toggle)
        {
            var row = new Panel { Width = width, Margin = Ui.Pad(0, 10, 0, 4) };
            int tw = width - toggle.Width - Ui.Px(16);
            var t = new Label { Text = title, AutoSize = true, Font = Theme.Strong, UseMnemonic = false, Location = new Point(0, 0) };
            var d = Ui.Text(text, tw, Theme.Muted, Padding.Empty, Theme.Small);
            row.Controls.Add(t);
            row.Controls.Add(d);
            d.Location = new Point(0, t.Bottom + Ui.Px(2));
            row.Controls.Add(toggle);
            row.Height = Math.Max(d.Bottom, toggle.Height);
            toggle.Location = new Point(width - toggle.Width, Math.Max(0, (t.Height - toggle.Height) / 2));
            return row;
        }

        /// <summary>Applies edit ops (same syntax as --edit-profile) in memory, for screenshots.</summary>
        public void PreviewEdits(IEnumerable<string> ops)
        {
            foreach (string op in ops)
            {
                int eq = op.IndexOf('=');
                if (eq < 0) continue;
                string k = op.Substring(0, eq).Trim(), v = op.Substring(eq + 1).Trim();
                if (k == "add-jump" || k == "to-chain") { _tbJump.Text = v; AddJump(); }
                else if (k == "to-direct") { _ed.SwitchToDirect(); SetHint(_hintJump, true, L.T("将改为只用住宅，点击「保存并生效」后写入配置", "Switches to Residential only; click Save and apply to write it")); Render(); }
                else if (k == "jump-now")
                {
                    // Pretend the core uses this jump-group member (screenshots only).
                    _liveJumpNow = v;
                    _liveJumps = _ed.Jumps.Select(j => j.Name).ToList();
                    if (_liveState != 1) { _liveNow = _ed.ExitName ?? _ed.JumpGroup; _liveExits = new List<string>(_ed.ExitMembers); _liveState = 1; }
                    Render();
                }
                else if (k == "use-jump")
                {
                    for (int i = 0; i < _lstJumps.Items.Count; i++)
                        if (((JumpEntry)_lstJumps.Items[i]).Name == v) _lstJumps.SelectedIndex = i;
                    UseJump();
                }
                else if (k == "use-exit") { SelectExit(v); UseExit(); }
                else if (k == "mode") UseMode(v == "only", false);
                else if (k == "select-jump")
                {
                    for (int i = 0; i < _lstJumps.Items.Count; i++)
                        if (((JumpEntry)_lstJumps.Items[i]).Name == v) _lstJumps.SelectedIndex = i;
                }
                else if (k == "exit") { _tbExit.Text = v; ReplaceExit(); }
                else if (k == "add-exit") { _tbExit.Text = v; AddExit(); }
                else if (k == "select-exit") { SelectExit(v); }
                else if (k == "remove-exit") { SelectExit(v); RemoveExit(); }
                else if (k == "saver") ToggleSaver();
                else if (k == "now")
                {
                    // Pretend the core uses this residential (screenshots only).
                    _liveNow = v;
                    _liveExits = new List<string>(_ed.ExitMembers);
                    _liveState = 1;
                    Render();
                }
                else if (k == "scroll")
                {
                    // Scroll the page down by this many pixels (at 100%), to see the cards further down.
                    int px;
                    if (int.TryParse(v, out px)) { _body.AutoScrollPosition = new Point(0, Ui.Px(px)); _body.Invalidate(true); }
                }
                else if (k == "wheel")
                {
                    // Turn the wheel 3 notches down over a control and note whether the page
                    // scrolled (checks that no control keeps the wheel; previews only).
                    Control c = v == "jumps" ? _lstJumps : v == "exits" ? _lstExits : v == "routes" ? _lstRoutes :
                                v == "input" ? _tbJump : v == "mode" ? (Control)_rbVia : v == "card" ? _secJump : null;
                    if (c == null) continue;
                    int before = _body.VerticalScroll.Value;
                    Point at = c.PointToScreen(new Point(c.Width / 2, Math.Min(c.Height / 2, Ui.Px(20))));
                    SendMessage(c.Handle, 0x020A, (IntPtr)((-120 * 3) << 16), (IntPtr)((at.Y << 16) | (at.X & 0xFFFF)));
                    Application.DoEvents();
                    _wheelReport.Add(v + " " + before + "->" + _body.VerticalScroll.Value);
                    _body.AutoScrollPosition = new Point(0, 0);
                    Application.DoEvents();
                }
                else if (k == "wheel-report") File.WriteAllLines(v, _wheelReport);
                else if (k == "delay")
                {
                    // Pretend a 测速 result, "name:123" or "name:fail" (screenshots only).
                    int c = v.LastIndexOf(':');
                    if (c <= 0) continue;
                    string name = v.Substring(0, c), r = v.Substring(c + 1);
                    int ms;
                    _delays[name] = int.TryParse(r, out ms)
                        ? new DelayResult { Mark = ms < 500 ? Mark.Ok : Mark.Warn, Text = ms + " ms" }
                        : new DelayResult { Mark = Mark.Fail, Text = L.T("不可用", "Down"), Tip = L.T("测速未通过：", "Speed test failed: ") + r };
                    _lstJumps.Invalidate();
                    _lstExits.Invalidate();
                }
                else if (k == "add-route") { _tbRoute.Text = v; AddRoute(); }
                else if (k == "clip") OfferLink(v); // as if copied (screenshots only; the real clipboard is left alone)
                else if (k == "type-jump") { ShowInput(0, true); _tbJump.Text = v; }
                else if (k == "auto") ToggleAuto();
                else if (k == "move-jump")
                {
                    int c = v.LastIndexOf(':');
                    int to;
                    int from = c > 0 ? _ed.JumpOrder.IndexOf(v.Substring(0, c)) : -1;
                    if (from >= 0 && int.TryParse(v.Substring(c + 1), out to)) MoveJump(from, to);
                }
                else if (k == "open") ShowInput(v == "exit" ? 1 : v == "route" ? 2 : 0, true);
                else if (k == "replace-exit") { SelectExit(v); OpenReplace(); }
                else if (k == "hover-jump" || k == "hover-exit")
                {
                    // Show a row's buttons as if the mouse were over it (screenshots only).
                    EntryList l = k == "hover-jump" ? _lstJumps : _lstExits;
                    for (int i = 0; i < l.Items.Count; i++)
                    {
                        var je = l.Items[i] as JumpEntry;
                        var xe = l.Items[i] as ExitEntry;
                        if ((je != null && je.Name == v) || (xe != null && xe.Name == v)) l.PreviewHover(i);
                    }
                }
            }
        }
    }
}
