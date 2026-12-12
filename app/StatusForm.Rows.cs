using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace ExitLock
{
    sealed partial class StatusForm
    {
        // ------------------------------------------------------------ the figures

        static Color ScoreColor(int score) { return score < 30 ? Theme.Good : score < IpPure.RiskyScore ? Theme.Warn : Theme.Bad; }

        static Color TrustColor(int score) { return score >= 50 ? Theme.Good : score >= 25 ? Theme.Warn : Theme.Bad; }

        /// <summary>Why there is nothing to show yet, for a figure that needs the overseas exit.</summary>
        static string Pending(ExitState x, bool busy)
        {
            if (x == null || x.Overseas == null) return busy ? L.T("检查中…", "Checking…") : L.T("等待检查", "Waiting for a check");
            if (!x.Overseas.Ok) return L.T("海外出口无法连接", "The overseas exit cannot connect");
            if (Probe.IsLeak(x)) return L.T("出口泄漏时暂停查询", "Lookups pause while the exit leaks");
            return busy ? L.T("检查中…", "Checking…") : L.T("尚无结果", "No result yet");
        }

        static string When(DateTime t)
        {
            TimeSpan ago = DateTime.Now - t;
            return ago.TotalMinutes < 1 ? L.T("刚刚", "just now") : t.Date == DateTime.Today ? L.T("今天 ", "today ") + t.ToString("HH:mm") : t.ToString("MM-dd HH:mm");
        }

        /// <summary>IPSuper's score, as its page showed it last for the exit in use now.</summary>
        void DrawSuper(ExitState x)
        {
            IpSuperResult r = IpSuperResult.Last;
            bool current = r != null && x != null && x.Overseas != null && x.Overseas.Ok && r.Ip == x.Overseas.Ip;
            if (!current && x != null && Probe.IsLeak(x))
            {
                // The exit is the real IP now (a leak, or direct while Clash Verge is quit): nothing to look up.
                _kSuper.Set("—", Theme.Faint, L.T("出口泄漏时暂停查询", "Lookups pause while the exit leaks"));
                return;
            }
            if (!current)
            {
                // no score for this exit yet: the same dash as the other tiles, the way to get one under it
                _kSuper.Set("—", Theme.Faint, r == null ? L.T("尚未查询当前出口，点击查询", "Not looked up yet; click to look up") : L.T("出口已变化，点击重新查询", "The exit changed; click to look it up again"));
                return;
            }
            var parts = new List<string>();
            if (r.Badge.Length > 0) parts.Add(r.BadgeText);
            if (r.Threats.Length > 0) parts.Add(L.T("威胁 ", "Threats ") + r.Threats);
            parts.Add(L.T(When(r.Time) + " 查询", "looked up " + When(r.Time)));
            _kSuper.Set(r.Score, r.Color, string.Join(" · ", parts), "/ 100", r.ScoreValue);
        }

        void DrawPure(ExitState x, bool busy)
        {
            IpPure p = Probe.CurrentPure(x);
            if (p == null) { _kPure.Set("—", Theme.Faint, Pending(x, busy)); return; }
            if (!p.Ok) { _kPure.Set("—", Theme.Faint, L.T("IPPure 查询失败（", "IPPure lookup failed (") + p.Error + L.T("）", ")")); return; }
            if (p.Score < 0) { _kPure.Set("—", Theme.Faint, L.T("IPPure 不对此 IP 评分（IPv6）", "IPPure does not score this IP (IPv6)")); return; }
            _kPure.Set(p.Score.ToString(), ScoreColor(p.Score),
                L.T("风险系数 · ", "Risk score · ") + p.ScoreWord + (p.Ip != p.ForIp ? L.T(" · 其看到的 IP 不同", " · it saw a different IP") : ""), "/ 100", p.Score);
        }

        void DrawTrust(ExitState x, bool busy)
        {
            IpTrust t = Probe.CurrentTrust(x);
            if (t == null) { _kTrust.Set("—", Theme.Faint, Pending(x, busy)); return; }
            if (!t.Ok) { _kTrust.Set("—", Theme.Faint, L.T("查询失败（", "Lookup failed (") + t.Error + L.T("）", ")")); return; }
            if (t.Score < 0) { _kTrust.Set("—", Theme.Faint, L.T("ip.net.coffee 未对此 IP 评分", "ip.net.coffee did not score this IP")); return; }
            List<string> flags = t.Flags;
            _kTrust.Set(t.Score.ToString(), TrustColor(t.Score),
                t.ScoreWord + " · " + (flags.Count > 0 ? L.T("标记为 ", "Flagged as ") + string.Join(L.T("、", ", "), flags) : L.T("无 VPN、代理、滥用记录", "No VPN, proxy or abuse record")), "/ 100", t.Score);
        }

        // ------------------------------------------------------------ the rows

        void SetExit(SourceRow row, ExitInfo e, bool busy, bool leak)
        {
            if (e == null) { row.Set(Mark.Wait, busy ? L.T("检查中…", "Checking…") : "—"); return; }
            if (!e.Ok) { row.Set(Mark.Fail, L.T("无法连接（", "Cannot connect (") + e.Error + L.T("）", ")")); return; }
            row.Set(leak ? Mark.Fail : Mark.Ok, M(e.Ip) + (string.IsNullOrEmpty(e.Where) ? "" : " · " + e.Where));
        }

        /// <summary>The overseas exit, with where it is and whose network (IPPure, else ip-api.com) under it.</summary>
        void SetOverseasRow(ExitState x, bool busy)
        {
            ExitInfo e = x == null ? null : x.Overseas;
            bool leak = x != null && Probe.IsLeak(x);
            SetExit(_rOverseas, e, busy, leak);
            if (e == null || !e.Ok || leak) return;
            var where = new List<string>();
            IpPure p = Probe.CurrentPure(x);
            IpType t = Probe.CurrentType(x);
            if (p != null && p.Ok && p.Ip == p.ForIp)
            {
                string place = p.Place;
                if (place.Length > 0) where.Add(place);
                if (p.Asn > 0) where.Add("AS" + p.Asn + (p.AsOrg.Length > 0 ? " " + p.AsOrg : ""));
            }
            else if (t != null && t.Ok)
            {
                string who = t.As.Length > 0 ? t.As : t.Isp;
                if (who.Length > 0) where.Add(who);
            }
            if (where.Count > 0)
                _rOverseas.Set(Mark.Ok, M(e.Ip) + (string.IsNullOrEmpty(e.Where) ? "" : " · " + e.Where) + "\n" + string.Join(" · ", where));
        }

        /// <summary>时区: Taipei, or the exit's own UTC offset, is fine; Beijing time or another offset offers Taipei.</summary>
        void SetTimeZoneRow(ExitState x)
        {
            TimeZoneCheck.Result r = TimeZoneCheck.Now(Probe.CurrentType(x));
            _tzLine.Set(r.Mark, r.Text);
            if (_tzFixShown != r.OfferTaipei)
            {
                _tzFixShown = r.OfferTaipei;
                _tzFix.Visible = r.OfferTaipei;
            }
        }

        void FixTimeZone()
        {
            if (Dialog.Show(this, L.T("将 Windows 的时区改为台北时间（UTC+08:00）？\n\n时间显示不变，网页读到的时区由 Asia/Shanghai 变为 Asia/Taipei。以后可在 Windows 设置 → 时间和语言 → 日期和时间 中改回。",
                                      "Set Windows to Taipei time (UTC+08:00)?\n\nThe clock stays the same; pages read the zone as Asia/Taipei instead of Asia/Shanghai. Windows Settings → Time & language → Date & time changes it back."),
                    L.T("ExitLock · 改为台北时区", "ExitLock · Use Taipei time"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1, L.T("改为台北时区", "Use Taipei time"), L.T("取消", "Cancel")) != DialogResult.OK) return;
            if (_tzFixBusy) return;
            // tzutil can take a while (up to 15 s before it counts as not answering): not on the UI thread
            _tzFixBusy = true;
            _tzFix.Enabled = false;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string err;
                try { err = TimeZoneCheck.SetTaipei(); }
                catch (Exception e) { err = e.Message; }
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke(new Action(() => TimeZoneFixed(err)));
                }
                catch (InvalidOperationException) { } // the window went away meanwhile
            });
        }

        /// <summary>After 改为台北时区: what came of it (<paramref name="err"/> null: done).</summary>
        void TimeZoneFixed(string err)
        {
            _tzFixBusy = false;
            if (_tzFix != null && !_tzFix.IsDisposed) _tzFix.Enabled = true;
            if (err != null)
            {
                Dialog.Show(this, L.T("未能修改时区：", "The time zone was not changed: ") + err + L.T("\n\n可在 Windows 设置 → 时间和语言 → 日期和时间 中手动选择「(UTC+08:00) 台北」。", "\n\nPick (UTC+08:00) Taipei in Windows Settings → Time & language → Date & time instead."),
                    "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Dialog.Show(this, L.T("已改为台北时区。已打开的网页需要刷新后才会读到新的时区。", "Windows now uses Taipei time. Pages already open read the new zone once reloaded.") +
                (TimeZoneCheck.AutoZone() ? L.T("\n\nWindows 已开启「自动设置时区」，可能会改回北京时间：请在 Windows 设置 → 时间和语言 → 日期和时间 中关闭此项。", "\n\nSet time zone automatically is on in Windows and may put Beijing time back: turn it off in Windows Settings → Time & language → Date & time.") : ""),
                L.T("ExitLock · 时区已修改", "ExitLock · Time zone changed"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            Draw();
        }

        /// <summary>
        /// 定位: Windows' location and the browsers' all off is fine; any of them on offers to turn it off.
        /// Read with the local state, off the UI thread (registry and Firefox files); previews use their sample.
        /// </summary>
        void SetLocationRow(LocalState l)
        {
            LocationCheck.Result r = LocationCheck.Preview != null ? LocationCheck.Now() : l != null ? l.Location : null;
            if (r == null) r = new LocationCheck.Result { Mark = Mark.Wait, Text = L.T("检查中…", "Checking…") };
            _locLine.Set(r.Mark, r.Text);
            if (_locFixShown != r.OfferFix)
            {
                _locFixShown = r.OfferFix;
                _locFix.Visible = r.OfferFix;
            }
        }

        /// <summary>Turns location off for Windows and the browsers (scripts\location_off.ps1, elevated).</summary>
        void FixLocation()
        {
            if (_app == null) return;
            if (Dialog.Show(this, L.T("关闭定位，网站将无法读取本机的真实位置：\n\n", "Turn location off, so sites cannot read this PC's real position:\n\n") +
                                  L.T("• Windows：关闭本机的定位服务（可在 Windows 设置 → 隐私和安全性 → 定位 中重新开启）\n", "• Windows: location services off for this PC (Windows Settings → Privacy & security → Location turns them back on)\n") +
                                  L.T("• Chrome、Edge：设置策略，网站无法获取位置\n", "• Chrome and Edge: a policy so sites cannot get the location\n") +
                                  L.T("• Firefox：在每个配置文件的 user.js 中加入一行关闭定位，原有的设置保持不变\n\n", "• Firefox: one line in each profile's user.js turning location off; your own lines are kept\n\n") +
                                  L.T("此后 Windows 的天气、地图、查找我的设备和自动设置时区将无法获取位置。浏览器的改动在重启浏览器后生效；设置中的「恢复到部署前」会还原浏览器的设置。接下来将弹出管理员确认（UAC）。",
                                      "Windows' weather, maps, Find my device and automatic time zone can no longer get the location then. The browser changes apply after a browser restart; Restore the pre-install state (Settings) puts the browser settings back. Windows asks for administrator approval (UAC) next."),
                    L.T("ExitLock · 关闭定位？", "ExitLock · Turn off location?"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1, L.T("关闭定位", "Turn off"), L.T("取消", "Cancel")) != DialogResult.OK) return;
            _app.RunAction(ScriptAction.LocationOff(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)), this);
        }

        /// <summary>Puts the browsers' WebRTC, secure DNS and QUIC settings in place again (scripts\browsers_fix.ps1, elevated).</summary>
        void FixBrowsers()
        {
            if (_app == null) return;
            if (Dialog.Show(this, L.T("补全浏览器的防泄漏设置，与开启断网保护时所做的相同：\n\n", "Put the browsers' leak settings in place, the same as turning protection on does:\n\n") +
                                  L.T("• Chrome、Edge：设置策略，WebRTC 只经代理发送 UDP，关闭浏览器自带的安全 DNS，并关闭 QUIC（网页直接使用 TCP，不再等 QUIC 失败）\n", "• Chrome and Edge: a policy so WebRTC sends UDP through the proxy only, their own secure DNS off, and QUIC off (pages use TCP at once instead of waiting for QUIC to fail)\n") +
                                  L.T("• Firefox：在每个配置文件的 user.js 中加入一段设置，WebRTC 只经中继服务器，并关闭自带的安全 DNS，原有的设置保持不变\n\n", "• Firefox: a few lines in each profile's user.js, so WebRTC goes through relay servers only and its own secure DNS is off; your own lines are kept\n\n") +
                                  L.T("断网保护不中断。浏览器的改动在重启浏览器后生效；设置中的「恢复到部署前」会还原浏览器的设置。接下来将弹出管理员确认（UAC）。",
                                      "Protection stays on. The browser changes apply after a browser restart; Restore the pre-install state (Settings) puts the browser settings back. Windows asks for administrator approval (UAC) next."),
                    L.T("ExitLock · 补全浏览器设置？", "ExitLock · Fix browser settings?"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1, L.T("补全设置", "Fix"), L.T("取消", "Cancel")) != DialogResult.OK) return;
            _app.RunAction(ScriptAction.BrowsersFix(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)), this);
        }

        /// <summary>
        /// An AI service's row: what its own edge saw (Claude, ChatGPT: through its rules, not the
        /// catch-all), or, for Gemini, the route the core gave a connection to it.
        /// </summary>
        void SetAiRow(AiService a, ExitState x, bool busy)
        {
            SourceRow row = _rAi[a];
            // only the services on in 设置 (AI 服务) are checked and shown
            row.Visible = AiGate.ServiceOn(a);
            if (_v != null && _v.Gated.Contains(a)) { row.Set(Mark.Warn, L.T("已暂停：确认出口 IP 后恢复", "Paused until the exit IP is confirmed")); return; }
            if (a.Trace == null) { SetRouteRow(row, a, x, busy); return; }
            ExitInfo c = x == null ? null : x.Edge(a);
            if (c == null) { row.Set(Mark.Wait, busy ? L.T("检查中…", "Checking…") : L.T("每 5 分钟检查一次", "Checked every 5 minutes")); return; }
            if (!c.Ok) { row.Set(Mark.Warn, L.T("查询失败（", "Lookup failed (") + c.Error + L.T("）", ")")); return; }
            bool leak = Probe.EdgeLeak(x, c);
            bool region = AiService.UnsupportedRegion(c.Country);
            bool differs = !leak && x.Overseas != null && x.Overseas.Ok && x.Overseas.Ip != c.Ip;
            string note = leak ? L.T("（并非住宅出口）", " (not the residential exit!)") : region ? L.T("（不支持该地区）", " (not offered in this region)") : differs ? L.T("（与海外网站看到的不同）", " (not what overseas sites see)") : "";
            row.Set(leak ? Mark.Fail : region || differs ? Mark.Warn : Mark.Ok,
                M(c.Ip) + (c.Country.Length > 0 ? " · " + c.Country : "") + note);
        }

        /// <summary>A service without a trace: which rule and which nodes a connection to it got.</summary>
        void SetRouteRow(SourceRow row, AiService a, ExitState x, bool busy)
        {
            TraceResult t = x == null ? null : x.Gemini;
            if (t == null) { row.Set(Mark.Wait, busy ? L.T("检查中…", "Checking…") : L.T("每 5 分钟检查一次", "Checked every 5 minutes")); return; }
            if (t.Error != null || t.Conn == null) { row.Set(Mark.Warn, L.T("查询失败（", "Lookup failed (") + (t.Error ?? L.T("无连接", "no connection")).TrimEnd('。', '.') + L.T("）", ")")); return; }
            if (Probe.RouteLeak(t)) { row.Set(Mark.Fail, L.T("未经过住宅出口：", "Not through the residential exit: ") + Conns.ChainText(t.Conn)); return; }
            if (t.Conn.Node.StartsWith("REJECT", StringComparison.Ordinal)) { row.Set(Mark.Warn, L.T("连接被拒绝（规则 ", "Refused (rule ") + Conns.RuleText(t.Conn) + L.T("）", ")")); return; }
            string country = x.Overseas != null && x.Overseas.Ok ? x.Overseas.Country : "";
            bool region = AiService.UnsupportedRegion(country);
            bool residential = x.Route == null || x.Route.Residential != null; // 只用跳板: the jump is the exit
            row.Set(region ? Mark.Warn : Mark.Ok, (residential ? L.T("经过住宅出口 ", "Through the residential exit ") : L.T("经过 ", "Through ")) + t.Conn.Node +
                (region ? L.T("（不支持该地区）", " (not offered in this region)") : ""));
        }

        /// <summary>Residential or data center by IPPure and ip-api.com together, and native or announced.</summary>
        void SetTypeRow(ExitState x, bool busy)
        {
            IpPure p = Probe.CurrentPure(x);
            IpType t = Probe.CurrentType(x);
            bool pureOk = p != null && p.Ok && p.Ip == p.ForIp, apiOk = t != null && t.Ok;
            if (!pureOk && !apiOk)
            {
                _rType.Set(Mark.Wait, t != null && !t.Ok ? L.T("查询失败（", "Lookup failed (") + t.Error + L.T("）", ")") : Pending(x, busy));
                return;
            }
            bool? pureRes = pureOk ? p.Residential : (bool?)null;
            bool? apiRes = apiOk ? !t.Hosting : (bool?)null;
            string what, why;
            Mark mark;
            string by = pureOk && apiOk ? L.T("IPPure、ip-api 结论一致", "IPPure and ip-api agree") : pureOk ? L.T("依据 IPPure", "Per IPPure") : L.T("依据 ip-api", "Per ip-api");
            if (pureRes != false && apiRes != false) { what = apiOk && t.Mobile ? L.T("移动网络", "Mobile network") : L.T("住宅", "Residential"); mark = Mark.Ok; why = by; }
            else if (pureRes != true && apiRes != true) { what = L.T("机房 IP（数据中心）", "Datacenter IP"); mark = Mark.Warn; why = by; }
            else
            {
                what = L.T("结论不一致", "They disagree");
                mark = Mark.Warn;
                why = L.T("IPPure 判断为", "IPPure says ") + (pureRes == true ? L.T("住宅", "Residential") : L.T("机房", "Datacenter")) + L.T("，ip-api 判断为", ", ip-api says ") + (apiRes == true ? L.T("住宅", "Residential") : L.T("机房", "Datacenter"));
            }
            if (pureOk) what += " · " + (p.Broadcast ? L.T("广播 IP", "Broadcast IP") : L.T("原生 IP", "Native IP"));
            if (apiOk && t.Proxy) { why += L.T(" · 被标记为代理", " · flagged as a proxy"); mark = Mark.Warn; }
            _rType.Set(mark, what + "\n" + why);
        }

        /// <summary>
        /// The DNS leak test: which DNS servers looked up names visited through the proxy (none
        /// may be in China), and whether this PC's resolver is answered by Clash (fake-ip).
        /// </summary>
        void SetDnsRow(ExitState x, bool busy)
        {
            DnsState d = Probe.CurrentDns(x);
            if (d == null) { _dnsLine.Set(Mark.Wait, Pending(x, busy)); return; }
            string local = d.FakeIp == true ? L.T("本机 DNS 由 Clash 接管（fake-ip）", "Clash handles this PC's DNS (fake-ip)") :
                           d.FakeIp == false ? L.T("本机 DNS 未经过 Clash（解析结果为 ", "This PC's DNS does not go through Clash (the answer is ") + M(d.FakeIpAnswer) + L.T("）", ")") :
                           L.T("本机 DNS 无应答（", "This PC's DNS does not answer (") + d.FakeIpAnswer + L.T("）", ")");
            if (!d.Ok)
            {
                _dnsLine.Set(d.FakeIp == true ? Mark.Ok : Mark.Warn, (d.FakeIp == true ? L.T("未经过运营商 DNS", "Not through the ISP's DNS") : L.T("无法确认", "Cannot confirm")) + "\n" + local + L.T("\n泄漏测试未完成（", "\nThe leak test did not finish (") + d.Error + L.T("），稍后将重试", "); it will be retried"));
                return;
            }
            // one line per country and network, the domestic ones first
            string[] seen = d.Servers.GroupBy(v => v.Country + "|" + v.Org).OrderBy(g => g.First().Country == "CN" ? 0 : 1).Select(g =>
            {
                DnsServer v = g.First();
                return (v.Country.Length > 0 ? v.Country : "?") + (v.Org.Length > 0 ? " · " + v.Org : "") + (g.Count() > 1 ? L.T("（" + g.Count() + " 个）", " (" + g.Count() + ")") : "");
            }).ToArray();
            string who = seen.Length > 1 ? "\n" + string.Join("\n", seen) : string.Join("", seen);
            if (d.Leak) { _dnsLine.Set(Mark.Fail, L.T("泄漏：国内 DNS 服务器参与了解析\n解析服务器：", "Leak: domestic DNS servers took part\nResolvers: ") + who); return; }
            if (d.Servers.Count == 0) { _dnsLine.Set(Mark.Warn, L.T("无法确认：测试未发现任何 DNS 服务器\n", "Cannot confirm: the test found no DNS server\n") + local); return; }
            string cc = x.Overseas.Country;
            // Warn only when none of them is in the exit's country: public DNS such as Google's is
            // anycast and answers from several countries at once (JP and US for a Tokyo server).
            bool elsewhere = cc.Length > 0 && d.Servers.Any(v => v.Country.Length > 0) && !d.Servers.Any(v => v.Country == cc);
            _dnsLine.Set(d.FakeIp != true || elsewhere ? Mark.Warn : Mark.Ok,
                (elsewhere ? L.T("无泄漏，但 DNS 服务器与出口不在同一国家", "No leak, but the DNS servers are not in the exit's country") : L.T("无泄漏：网站域名在出口一侧解析", "No leak: site names are resolved on the exit's side")) +
                L.T("\n解析服务器：", "\nResolvers: ") + who + "\n" + local);
        }

        /// <summary>
        /// WebRTC: what overseas STUN servers saw (WebRTC and QUIC go this way): nothing (refused,
        /// the residential is TCP only), the residential exit, or the real IP; then each browser's
        /// setting (Chrome and Edge policies, Firefox user.js), for the browsers on this PC.
        /// </summary>
        /// <summary>
        /// The browser's own secure DNS, after its WebRTC setting. Not a leak either way (its DoH goes
        /// through the TUN too), so it does not change the row's mark: on, the core sees addresses
        /// only (the sniffer still reads most names), off, every name goes through fake-ip.
        /// </summary>
        static string DohNote(bool off)
        {
            return off ? L.T("，自带安全 DNS 已关闭", ", own secure DNS off") : L.T("，自带安全 DNS 未关闭（重新开启保护后关闭）", ", own secure DNS on (turned off when protection is turned on again)");
        }

        /// <summary>
        /// Chrome's and Edge's QuicAllowed policy (0: no QUIC). Not a leak (the profile rejects overseas
        /// UDP either way), only speed: with QUIC on, pages wait for it to fail before using TCP.
        /// </summary>
        static string QuicNote(bool off)
        {
            return off ? L.T("，QUIC 已关闭", ", QUIC off") : L.T("，QUIC 未关闭（网页会先等 QUIC 失败再改用 TCP，打开较慢）", ", QUIC on (pages wait for it to fail before using TCP, so they open slowly)");
        }

        /// <summary>The WebRTC row's tooltip: what the row checks, then each browser's setting (<paramref name="browsers"/>, may be null).</summary>
        static string RtcTip(List<string> browsers)
        {
            string tip = L.T("每 5 分钟经虚拟网卡向海外 STUN 服务器发送请求（浏览器的 WebRTC、QUIC 正是这样使用 UDP），并以国内 STUN 作对照：海外服务器只应看到住宅出口，或没有响应。", "Every 5 minutes, sends requests through the virtual adapter to overseas STUN servers (the way browsers' WebRTC and QUIC use UDP), with a domestic STUN server for comparison: overseas servers should see only the residential exit, or not answer. ") +
                         L.T("同时检查部署时为 Chrome、Edge 和 Firefox 设置的 WebRTC 限制，以及 Chrome、Edge 的 QUIC 是否已关闭（海外 UDP 被拦截，开着 QUIC 时网页要等它失败才改用 TCP）。", "It also checks the WebRTC limits set for Chrome, Edge and Firefox at install time, and that QUIC is off in Chrome and Edge (overseas UDP is blocked, so with QUIC on pages wait for it to fail before using TCP).");
            if (browsers != null && browsers.Count > 0) tip += "\n\n" + string.Join("\n", browsers);
            return tip;
        }

        /// <summary>
        /// WebRTC: the STUN result, then the browsers' settings. All in place: one line naming them (each
        /// browser's own line in the tooltip); one missing (QuicAllowed in Chrome or Edge too): each browser's
        /// line, and 补全浏览器设置 under the row. A missing QuicAllowed alone keeps the row's mark: speed, not a leak.
        /// </summary>
        void SetWebRtcRow(ExitState x, LocalState l, bool busy)
        {
            var lines = new List<string>();     // one per browser
            var names = new List<string>();     // the browsers checked
            var dohOn = new List<string>();     // of them, with their own secure DNS still on
            bool policyOk = true;               // WebRTC limited in every browser
            bool quicOk = true;                 // QUIC off in Chrome and Edge (speed only: not a warning)
            if (l != null)
            {
                if (l.ChromeInstalled || l.ChromeWebRtc != null)
                {
                    bool ok = l.ChromeWebRtc == Browsers.Wanted;
                    policyOk &= ok;
                    names.Add("Chrome");
                    if (l.ChromeDoh != Browsers.DohWanted) dohOn.Add("Chrome");
                    bool quic = l.ChromeQuic == Browsers.QuicWanted;
                    quicOk &= quic;
                    lines.Add(L.T("Chrome：", "Chrome: ") + (ok ? L.T("WebRTC 只经代理", "WebRTC through the proxy only") : l.ChromeWebRtc == null ? L.T("WebRTC 未限制", "WebRTC not limited") : L.T("WebRTC 策略为 ", "WebRTC policy is ") + l.ChromeWebRtc) +
                              DohNote(l.ChromeDoh == Browsers.DohWanted) + QuicNote(quic));
                }
                if (l.EdgeInstalled || l.EdgeWebRtc != null)
                {
                    bool ok = l.EdgeWebRtc == Browsers.Wanted;
                    policyOk &= ok;
                    names.Add("Edge");
                    if (l.EdgeDoh != Browsers.DohWanted) dohOn.Add("Edge");
                    bool quic = l.EdgeQuic == Browsers.QuicWanted;
                    quicOk &= quic;
                    lines.Add(L.T("Edge：", "Edge: ") + (ok ? L.T("WebRTC 只经代理", "WebRTC through the proxy only") : l.EdgeWebRtc == null ? L.T("WebRTC 未限制", "WebRTC not limited") : L.T("WebRTC 策略为 ", "WebRTC policy is ") + l.EdgeWebRtc) +
                              DohNote(l.EdgeDoh == Browsers.DohWanted) + QuicNote(quic));
                }
                if (l.FirefoxProfiles > 0)
                {
                    bool ok = l.FirefoxRelayOnly == l.FirefoxProfiles;
                    policyOk &= ok;
                    names.Add("Firefox");
                    if (l.FirefoxTrrOff != l.FirefoxProfiles) dohOn.Add("Firefox");
                    lines.Add(L.T("Firefox：", "Firefox: ") + (ok ? L.T("WebRTC 只经中继服务器", "WebRTC through relay servers only") :
                        l.FirefoxRelayOnly == 0 ? L.T("WebRTC 未限制", "WebRTC not limited") : L.T("已限制 " + l.FirefoxRelayOnly + "/" + l.FirefoxProfiles + " 个配置文件", "limited in " + l.FirefoxRelayOnly + "/" + l.FirefoxProfiles + " profiles")) +
                        DohNote(l.FirefoxTrrOff == l.FirefoxProfiles));
                }
            }
            // Fully set: WebRTC limited everywhere and QUIC off in Chrome and Edge. 补全浏览器设置: only once
            // installed (until then the install makes them) and with the scripts at hand
            bool allSet = policyOk && quicOk;
            bool offerFix = l != null && !allSet && l.Deployed && Paths.ScriptsDir != null;
            string tail = "";
            if (lines.Count > 0)
            {
                if (allSet)
                    tail = "\n" + string.Join(L.T("、", ", "), names) + L.T(" 已限制", " restricted") +
                           (dohOn.Count > 0 ? L.T("；" + string.Join("、", dohOn) + " 自带安全 DNS 未关闭", "; own secure DNS on in " + string.Join(", ", dohOn)) : "");
                else
                {
                    tail = "\n" + string.Join("\n", lines);
                    if (!l.Deployed) tail += "\n" + L.T("浏览器设置将在部署时完成", "The browser settings are made at install time");
                    else if (!offerFix) tail += "\n" + L.T("关闭后重新开启断网保护即可补全浏览器设置", "Turn protection off and on again to put the browser settings in place");
                }
            }
            if (_rtcFixShown != offerFix)
            {
                _rtcFixShown = offerFix;
                _rtcFix.Visible = offerFix;
            }
            string tip = RtcTip(lines);
            if (tip != _rtcTipShown)
            {
                _rtcTipShown = tip;
                _pageTips.SetToolTip(_rtcLine, tip);
            }
            bool warnPolicy = !policyOk && l != null && l.Deployed;
            if (x == null || x.Udp == null) { _rtcLine.Set(Mark.Wait, (busy ? L.T("检查中…", "Checking…") : L.T("每 5 分钟检查一次", "Checked every 5 minutes")) + tail); return; }
            StunReply leak = Probe.UdpLeak(x);
            if (leak != null)
            {
                int i = leak.Server.LastIndexOf(':');
                _rtcLine.Set(Mark.Fail, L.T("泄漏：", "Leak: ") + (i > 0 ? leak.Server.Substring(0, i) : leak.Server) + L.T(" 看到了 ", " saw ") + M(leak.Mapped) + tail);
                return;
            }
            StunReply via = Array.Find(x.Udp.Overseas, o => o.Ok);
            if (via != null)
                _rtcLine.Set(warnPolicy ? Mark.Warn : Mark.Ok, L.T("无泄漏：海外 UDP 经住宅出口\n海外 STUN 服务器看到的是住宅出口（", "No leak: overseas UDP goes through the residential exit\nOverseas STUN servers see the residential exit (") + M(via.Mapped) + L.T("）", ")") + tail);
            else if (Array.Exists(x.Udp.Domestic, d => d.Ok))
                _rtcLine.Set(warnPolicy ? Mark.Warn : Mark.Ok, L.T("无泄漏：海外 UDP 已被拦截\n海外 STUN 无响应，浏览器会改用 TCP", "No leak: overseas UDP is blocked\nOverseas STUN does not answer, so browsers fall back to TCP") + tail);
            else _rtcLine.Set(Mark.Warn, L.T("无法确认：国内 STUN 服务器也无响应\n开机或网络切换时较常见，稍后自动重新检测", "Cannot confirm: no STUN server answers\nUsual right after boot or a network change; checked again soon") + tail);
        }

        // ------------------------------------------------------------ 直连程序

        /// <summary>The programs set to go direct, each with 移除; rebuilt only when something it shows changed.</summary>
        void DrawDirect(LocalState l)
        {
            List<string> apps = l == null ? new List<string>() : l.DirectApps;
            bool deployed = l != null && l.Deployed;
            bool on = deployed && !l.OffFlag && l.KillSwitchOn;
            int filters = l != null && l.Wfp != null && l.Wfp.Known ? l.Wfp.DirectFilters : -1;
            bool busy = RunBusy("direct");
            bool can = deployed && Paths.ScriptsDir != null && !busy;
            _directAdd.Enabled = can;
            bool quit = l != null && l.VergeQuit;
            string key = string.Join("|", apps) + "#" + deployed + on + quit + filters + busy + (Paths.ScriptsDir != null) + (l == null);
            if (key == _directShown) return;
            _directShown = key;

            _directList.SuspendLayout();
            foreach (Control c in _directList.Controls.Cast<Control>().ToArray()) c.Dispose();
            _directList.Controls.Clear();
            int w = _directCard.ContentWidth;
            if (l == null) _directList.Controls.Add(Line(w, Mark.Wait, L.T("检查中…", "Checking…")));
            else if (!deployed) _directList.Controls.Add(Line(w, Mark.None, L.T("完成部署后即可添加。", "You can add programs once setup is done.")));
            else if (apps.Count == 0) _directList.Controls.Add(Line(w, Mark.None, L.T("尚未添加任何程序。", "No programs added yet.")));
            else
            {
                for (int i = 0; i < apps.Count; i++)
                {
                    if (i > 0) _directList.Controls.Add(new Panel { Width = w, Height = 1, BackColor = Theme.Border, Margin = Ui.Pad(0, 6, 0, 6) });
                    _directList.Controls.Add(DirectRow(apps[i], w, can));
                }
                // The list is saved but the filters do not let these programs out (yet).
                if (on && l.Wfp != null && l.Wfp.On && filters == 0 && apps.Any(DirectApps.Exists))
                {
                    StatusLine warn = Line(w, Mark.Warn, L.T("过滤规则中尚无这些程序的放行规则\n自愈任务通常会在 1 分钟内补全；如持续存在，请关闭后重新开启断网保护。", "The filters do not let these programs through yet\nThe watchdog usually adds them within a minute; if it stays like this, turn protection off and on again."));
                    warn.Margin = Ui.Pad(0, 12, 0, 0);
                    _directList.Controls.Add(warn);
                }
                else if (deployed && !on)
                {
                    StatusLine note = Line(w, Mark.None, quit
                        ? CoreHost.For(L.T("Clash Verge 已退出，目前所有程序均直接联网。重新打开后，列表中的程序仍保持直连。", "Clash Verge is quit, so every program goes online directly now. Once it runs again, the programs on the list still go direct."))
                        : L.T("断网保护已关闭，目前所有程序均可直接联网。重新开启后，列表中的程序仍保持直连。", "Protection is off, so every program can go online directly now. Once it is back on, the programs on the list still go direct."));
                    note.Margin = Ui.Pad(0, 12, 0, 0);
                    _directList.Controls.Add(note);
                }
            }
            _directList.ResumeLayout(true);
        }

        /// <summary>One program: its icon, its name and path, and 移除.</summary>
        Control DirectRow(string path, int w, bool can)
        {
            bool exists = DirectApps.Exists(path);
            var row = new Panel { Width = w, Margin = Ui.Pad(0, 2, 0, 2) };
            int icon = Ui.Px(28);
            var pic = new PictureBox { Size = new Size(icon, icon), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            if (File.Exists(path))
            {
                try
                {
                    using (Icon ic = Icon.ExtractAssociatedIcon(path))
                        if (ic != null) pic.Image = new Bitmap(ic.ToBitmap(), icon, icon);
                }
                catch { }
            }
            if (pic.Image == null) pic.Image = Theme.GlyphBitmap(Theme.GlyphOpen, Theme.Muted, icon);
            pic.Disposed += (s, e) => { if (pic.Image != null) pic.Image.Dispose(); };
            var remove = new FlatButton(L.T("移除", "Remove"), ButtonKind.Ghost, Theme.GlyphDelete) { Margin = Padding.Empty, Enabled = can };
            remove.Click += (s, e) => RemoveDirectApp(path);
            // Gone (an update moved it): point the entry at the new file in one step.
            FlatButton reselect = null;
            if (!exists)
            {
                reselect = new FlatButton(L.T("重新选择…", "Choose again…"), ButtonKind.Secondary, Theme.GlyphFolder) { Margin = Padding.Empty, Enabled = can };
                reselect.Click += (s, e) => ReselectDirectApp(path);
            }
            int buttons = remove.Width + (reselect != null ? reselect.Width + Ui.Px(8) : 0);
            int tx = icon + Ui.Px(12), tw = w - tx - buttons - Ui.Px(12);
            var name = new Label
            {
                Text = exists ? DirectApps.Name(path) : Path.GetFileName(path), AutoSize = false, AutoEllipsis = true, UseMnemonic = false,
                Font = Theme.Body, ForeColor = Theme.Text, BackColor = Color.Transparent,
                Width = tw, Height = TextRenderer.MeasureText("中", Theme.Body).Height, Location = new Point(tx, 0),
            };
            var where = new Label
            {
                Text = exists ? path : L.T("文件不存在，未放行", "The file is gone, so it is not let through"), AutoSize = false, AutoEllipsis = true, UseMnemonic = false,
                Font = Theme.Small, ForeColor = exists ? Theme.Muted : Theme.WarnText, BackColor = Color.Transparent,
                Width = tw, Height = TextRenderer.MeasureText("中", Theme.Small).Height, Location = new Point(tx, name.Bottom + Ui.Px(2)),
            };
            _pageTips.SetToolTip(where, path);
            row.Height = Math.Max(Math.Max(where.Bottom, icon), remove.Height) + Ui.Px(2);
            pic.Location = new Point(0, (row.Height - icon) / 2);
            row.Height = Math.Max(row.Height, (reselect != null ? reselect.Height : 0) + Ui.Px(2));
            remove.Location = new Point(w - remove.Width, (row.Height - remove.Height) / 2);
            row.Controls.Add(pic);
            row.Controls.Add(name);
            row.Controls.Add(where);
            row.Controls.Add(remove);
            if (reselect != null)
            {
                reselect.Location = new Point(remove.Left - Ui.Px(8) - reselect.Width, (row.Height - reselect.Height) / 2);
                row.Controls.Add(reselect);
            }
            return row;
        }

        /// <summary>A direct program whose file is gone: pick where it is now, and put that in its place.</summary>
        void ReselectDirectApp(string oldPath)
        {
            if (_app == null || _l == null) return;
            string path;
            using (var d = new OpenFileDialog
            {
                Title = L.T("「", "\"") + Path.GetFileName(oldPath) + L.T("」的新位置", "\" has moved. Where is it now?"), Filter = L.T("程序 (*.exe)|*.exe", "Programs (*.exe)|*.exe"), CheckFileExists = true, DereferenceLinks = true,
                FileName = Path.GetFileName(oldPath),
            })
            {
                // Start where it used to be, or as close to that as still exists.
                string near = Path.GetDirectoryName(oldPath);
                while (!string.IsNullOrEmpty(near) && !Directory.Exists(near)) near = Path.GetDirectoryName(near);
                if (!string.IsNullOrEmpty(near)) d.InitialDirectory = near;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = Path.GetFullPath(d.FileName);
            }
            string why = DirectApps.Refuse(path);
            if (why != null)
            {
                Dialog.Show(this, why, L.T("ExitLock · 无法添加该程序", "ExitLock · Cannot add this program"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<string> list = _l.DirectApps
                .Select(p => string.Equals(p, oldPath, StringComparison.OrdinalIgnoreCase) ? path : p)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            DialogResult r = Dialog.Show(this,
                L.T("「", "\"") + DirectApps.Name(path) + L.T("」\n", "\"\n") + path + "\n\n" +
                L.T("将替换已不存在的 ", "It replaces the missing ") + oldPath + L.T("。\n设为直连后，该程序不再受断网保护限制：绕过代理联网或代理断开时，对方看到的是真实 IP。\n\n", ".\nOnce direct, the program is no longer held by protection: when it goes around the proxy, or the proxy drops, the other side sees your real IP.\n\n") +
                L.T("接下来将弹出管理员确认（UAC）。", "Windows asks for administrator approval (UAC) next."),
                L.T("ExitLock · 更换直连程序的位置？", "ExitLock · Change the direct program's location?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, L.T("更换", "Change"), L.T("取消", "Cancel"));
            if (r != DialogResult.Yes) return;
            _app.SetDirectApps(this, list);
        }

        void AddDirectApp()
        {
            if (_app == null || _l == null) return;
            string path;
            using (var d = new OpenFileDialog { Title = L.T("选择要设为直连的程序", "Pick the program to go direct"), Filter = L.T("程序 (*.exe)|*.exe", "Programs (*.exe)|*.exe"), CheckFileExists = true, DereferenceLinks = true })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = Path.GetFullPath(d.FileName);
            }
            string why = DirectApps.Refuse(path);
            if (why != null)
            {
                Dialog.Show(this, why, L.T("ExitLock · 无法添加该程序", "ExitLock · Cannot add this program"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var list = new List<string>(_l.DirectApps);
            string name = DirectApps.Name(path);
            if (list.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                Dialog.Show(this, L.T("「", "\"") + name + L.T("」已在直连程序列表中。", "\" is already on the direct program list."), "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult r = Dialog.Show(this,
                L.T("「", "\"") + name + L.T("」\n", "\"\n") + path + "\n\n" +
                L.T("设为直连后，该程序不再受断网保护限制：绕过代理联网或代理断开时，对方看到的是真实 IP。", "Once direct, the program is no longer held by protection: when it goes around the proxy, or the proxy drops, the other side sees your real IP. ") +
                L.T("请只添加确实需要直连、且可以接受暴露真实 IP 的程序。\n\n", "Add only programs that really need to go direct and may show your real IP.\n\n") +
                L.T("放行按程序路径匹配，接下来将弹出管理员确认（UAC）。", "It is let through by its path. Windows asks for administrator approval (UAC) next."),
                L.T("ExitLock · 添加直连程序？", "ExitLock · Add a direct program?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, L.T("添加", "Add"), L.T("取消", "Cancel"));
            if (r != DialogResult.Yes) return;
            list.Add(path);
            _app.SetDirectApps(this, list);
        }

        void RemoveDirectApp(string path)
        {
            if (_app == null || _l == null) return;
            string name = DirectApps.Exists(path) ? DirectApps.Name(path) : Path.GetFileName(path);
            DialogResult r = Dialog.Show(this,
                L.T("将「", "Once \"") + name + L.T("」移出直连程序后，该程序将重新受断网保护限制：只能经代理联网，代理断开时无法联网。\n\n接下来将弹出管理员确认（UAC）。", "\" is off the direct list, protection holds it again: it can only go online through the proxy, and not at all when the proxy drops.\n\nWindows asks for administrator approval (UAC) next."),
                L.T("ExitLock · 移除直连程序？", "ExitLock · Remove the direct program?"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1, L.T("移除", "Remove"), L.T("取消", "Cancel"));
            if (r != DialogResult.Yes) return;
            _app.SetDirectApps(this, _l.DirectApps.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToList());
        }

        static StatusLine Line(int width, Mark mark, string text)
        {
            var l = new StatusLine(width) { AutoHide = false, QuietTail = true, Margin = Ui.Pad(0, 2, 0, 4) };
            l.Set(mark, text);
            return l;
        }

        static string Watchdog(LocalState l, out Mark mark)
        {
            mark = Mark.Ok;
            if (!l.Deployed) { mark = Mark.Wait; return "—"; }
            if (l.OffFlag) { mark = Mark.Wait; return L.T("已暂停（保护已关闭）", "Paused (protection is off)"); }
            if (l.Paused) { mark = Mark.Wait; return L.T("等待恢复（" + l.PauseUntil.Value.ToString("HH:mm") + "）", "Waiting to resume (" + l.PauseUntil.Value.ToString("HH:mm") + ")"); }
            if (l.VergeQuit) { mark = Mark.Wait; return CoreHost.For(L.T("等待 Clash Verge 重新打开", "Waiting for Clash Verge to run again")); }
            if (!l.WatchdogLast.HasValue) { mark = Mark.Warn; return L.T("无运行记录", "No runs recorded"); }
            TimeSpan ago = DateTime.Now - l.WatchdogLast.Value;
            int sec = (int)Math.Max(0, ago.TotalSeconds), min = (int)ago.TotalMinutes;
            string when = ago.TotalSeconds < 90 ? L.T(sec + " 秒前", sec + " s ago") :
                          ago.TotalMinutes < 120 ? L.T(min + " 分钟前", min + " min ago") :
                          l.WatchdogLast.Value.ToString("MM-dd HH:mm");
            if (l.WatchdogFailed) { mark = Mark.Fail; return L.T("上次运行出错（", "Last run failed (") + when + L.T("）", ")"); }
            if (Probe.WatchdogStale(l)) { mark = Mark.Warn; return L.T("超过 " + Probe.WatchdogStaleMinutes + " 分钟未运行（" + when + "）", "Not run for over " + Probe.WatchdogStaleMinutes + " min (" + when + ")"); }
            return L.T("正常（", "OK (") + when + L.T("）", ")");
        }
    }
}
