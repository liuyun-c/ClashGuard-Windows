using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ExitLock
{
    /// <summary>One line of the 记录 page's event list.</summary>
    sealed class RecordEvent
    {
        public DateTime Time;
        public Mark Mark;
        public string Text = "";
        /// <summary>The gray line under it, or "".</summary>
        public string Detail = "";
        /// <summary>A script run's log (查看日志), or null.</summary>
        public string LogPath;
        /// <summary>Where it came from, for merging: state:ok, state:off:paused, run:pause, wd:repaired...</summary>
        public string Kind = "";

        public RecordEvent Copy() { return (RecordEvent)MemberwiseClone(); }
    }

    /// <summary>
    /// 记录: what happened on one day, put together from what ExitLock keeps anyway:
    /// history.log (protection states, starts and exits, sleep, exit IP changes, Clash Verge
    /// updates), the script runs' logs in runs\ (acceptance, turning protection on and off,
    /// pauses...) and the watchdog's log in the guard dir (repairs, the end of a pause, errors).
    /// Nothing is written for it. No IPs: history.log has none, and the page masks the rest
    /// when 隐藏 IP is on.
    /// </summary>
    static class Records
    {
        /// <summary>Previews: these besides the preview history, instead of this machine's run and watchdog logs.</summary>
        public static List<RecordEvent> PreviewExtra;
        /// <summary>Previews: these lines instead of this machine's blocked.log.</summary>
        public static List<BlockedLine> PreviewBlocked;

        /// <summary>The events of <paramref name="day"/>, newest first.</summary>
        public static List<RecordEvent> Day(DateTime day)
        {
            DateTime from = day.Date, to = from.AddDays(1);
            var list = new List<RecordEvent>();
            try { FromHistory(list, from, to); }
            catch (Exception e) { App.Log("records history: " + e.Message); }
            if (PreviewExtra != null) list.AddRange(PreviewExtra.Where(e => e.Time >= from && e.Time < to));
            else
            {
                try { FromRuns(list, from, to); }
                catch (Exception e) { App.Log("records runs: " + e.Message); }
                try { list.AddRange(WatchdogEvents().Where(e => e.Time >= from && e.Time < to)); }
                catch (Exception e) { App.Log("records watchdog: " + e.Message); }
            }
            try { list.AddRange(BlockedEvents(from, to)); }
            catch (Exception e) { App.Log("records blocked: " + e.Message); }
            Merge(list);
            // newest first; at one second, the order they were added in
            return list.Select((e, i) => new { e, i }).OrderByDescending(x => x.e.Time).ThenByDescending(x => x.i).Select(x => x.e).ToList();
        }

        /// <summary>
        /// One line for one thing: a state change that a script run caused goes into the run's line
        /// (暂停 and 已暂停, 关闭 and 已关闭, 开启 / 立即恢复 and 保护正常), the end of a pause the watchdog
        /// logged stands for the state change, and the watchdog putting filters back right after a run
        /// that changes them (开启, 恢复, 直连程序) is that run's doing, not a repair.
        /// </summary>
        static void Merge(List<RecordEvent> list)
        {
            List<RecordEvent> runs = list.Where(e => e.Kind.StartsWith("run:", StringComparison.Ordinal)).ToList();
            List<RecordEvent> backs = list.Where(e => e.Kind == "wd:back" || e.Kind == "wd:vback").ToList();
            List<RecordEvent> quits = list.Where(e => e.Kind == "wd:quit").ToList();
            // the newest run of these that started at most 5 minutes before t (or a minute after: the check that saw the state may come first)
            Func<DateTime, string[], RecordEvent> runBefore = (t, keys) => runs
                .Where(r => keys.Contains(r.Kind.Substring(4)) && r.Time <= t.AddMinutes(1) && (t - r.Time).TotalMinutes <= 5)
                .OrderByDescending(r => r.Time).FirstOrDefault();
            list.RemoveAll(e =>
            {
                RecordEvent r = null;
                if (e.Kind == "state:off:paused") r = runBefore(e.Time, new[] { "pause" });
                else if (e.Kind == "state:off:verge") return quits.Any(q => Math.Abs((e.Time - q.Time).TotalMinutes) <= 3); // the watchdog's line says it
                else if (e.Kind == "state:off") r = runBefore(e.Time, new[] { "off", "pause" }); // (before 0.8 a pause was written as plain off)
                else if (e.Kind == "state:ok")
                {
                    r = runBefore(e.Time, new[] { "on", "resume" });
                    if (r == null && backs.Any(b => Math.Abs((e.Time - b.Time).TotalMinutes) <= 3)) return true;
                }
                else if (e.Kind == "wd:repaired") return runBefore(e.Time, new[] { "on", "resume", "direct", "pause", "harden" }) != null;
                if (r == null) return false;
                if (r.Detail.Length == 0) r.Detail = e.Detail;
                return true;
            });
        }

        // ------------------------------------------------------------ history.log

        static void FromHistory(List<RecordEvent> list, DateTime from, DateTime to)
        {
            List<HistoryEvent> all = History.Events();
            string state = null, stateArg = "";   // the last protection state written
            bool broke = false;                   // a start / stop / sleep since then: the state is written again
            string version = null;                // the version of the last start that had one
            for (int i = 0; i < all.Count; i++)
            {
                HistoryEvent e = all[i];
                bool today = e.Time >= from && e.Time < to;
                if (e.Kind == "start")
                {
                    if (today)
                    {
                        bool updated = version != null && e.Arg.Length > 0 && e.Arg != version;
                        list.Add(new RecordEvent
                        {
                            Time = e.Time, Mark = updated ? Mark.Info : Mark.None, Kind = "start",
                            Text = updated ? L.T("ExitLock 已更新到 " + e.Arg, "ExitLock updated to " + e.Arg) : L.T("ExitLock 启动", "ExitLock started"),
                            Detail = updated ? L.T("从 " + version + " 更新", "From " + version) : e.Arg.Length > 0 ? L.T("版本 ", "Version ") + e.Arg : "",
                        });
                    }
                    if (e.Arg.Length > 0) version = e.Arg;
                    broke = true;
                }
                else if (e.Kind == "stop" || e.Kind == "sleep")
                {
                    if (today)
                        list.Add(new RecordEvent
                        {
                            Time = e.Time, Mark = Mark.None, Kind = e.Kind,
                            Text = e.Kind == "stop" ? L.T("ExitLock 退出", "ExitLock quit") : L.T("电脑进入睡眠", "The PC went to sleep"),
                            Detail = e.Kind == "stop" ? L.T("断网保护和自愈任务不受影响，继续运行", "Protection and the watchdog keep running") : "",
                        });
                    broke = true;
                }
                else if (e.Kind == "exit")
                {
                    if (today)
                        list.Add(e.Arg == "switched"
                            ? new RecordEvent { Time = e.Time, Mark = Mark.Info, Text = L.T("在「管理节点」中切换了出口", "The exit was switched in Nodes") }
                            : new RecordEvent
                            {
                                Time = e.Time, Mark = Mark.Info, Text = L.T("海外出口 IP 已变化", "The overseas exit IP changed"),
                                Detail = CoreHost.For(L.T("非「管理节点」中的切换：可能是住宅服务商更换了 IP，或在 Clash Verge 中选择了其他节点", "Not switched in Nodes: the residential provider may have changed the IP, or another node was picked in Clash Verge")),
                            });
                }
                else if (e.Kind == "gate" || e.Kind == "gate-ok" || e.Kind == "gate-back")
                {
                    if (today)
                        list.Add(e.Kind == "gate"
                            ? new RecordEvent
                            {
                                Time = e.Time, Mark = Mark.Warn, Kind = e.Kind, Text = L.T("出口 IP 变化，AI 服务的连接已暂停", "The exit IP changed: the AI services' connections wait"),
                                Detail = L.T("新 IP 确认之前，设置中选择的 AI 服务的连接被拒绝，其他网站不受影响", "Until the new IP is confirmed, the connections of the AI services picked in Settings are refused; other sites carry on"),
                            }
                            : new RecordEvent
                            {
                                Time = e.Time, Mark = Mark.Ok, Kind = e.Kind,
                                Text = e.Kind == "gate-ok" ? L.T("已确认新的出口 IP，AI 服务恢复连接", "The new exit IP was confirmed: the AI services connect again")
                                                           : L.T("出口恢复为已确认的 IP，AI 服务恢复连接", "The exit is back on a confirmed IP: the AI services connect again"),
                            });
                }
                else if (e.Kind == "verge")
                {
                    if (today)
                        list.Add(new RecordEvent
                        {
                            Time = e.Time, Mark = Mark.Info, Text = L.T("Clash Verge 更新到 " + e.Arg, "Clash Verge updated to " + e.Arg),
                            Detail = L.T("已开启自动验收时，保护恢复后将在后台运行一次普通验收", "With automatic acceptance on, the quiet tests run in the background once protection is back"),
                        });
                }
                else if (History.IsState(e.Kind))
                {
                    // A cut or warning under 20 seconds is a check catching up (as 保护记录 counts cuts): as if it had not been.
                    if ((e.Kind == History.Cut || e.Kind == History.Warn) && Lasted(all, i).TotalSeconds < 20) continue;
                    bool same = e.Kind == state && e.Arg == stateArg;
                    if (today && !(broke && same)) list.Add(StateEvent(e, state, stateArg, all, i));
                    state = e.Kind;
                    stateArg = e.Arg;
                    broke = false;
                }
            }
        }

        /// <summary>When the state at <paramref name="i"/> ended (the next state, start, stop or sleep), or null while it lasts.</summary>
        static DateTime? End(List<HistoryEvent> all, int i)
        {
            for (int j = i + 1; j < all.Count; j++)
                if (History.IsState(all[j].Kind) || History.IsBreak(all[j].Kind)) return all[j].Time;
            return null;
        }

        static TimeSpan Lasted(List<HistoryEvent> all, int i)
        {
            DateTime? end = End(all, i);
            return end.HasValue ? end.Value - all[i].Time : TimeSpan.MaxValue;
        }

        static RecordEvent StateEvent(HistoryEvent e, string before, string beforeArg, List<HistoryEvent> all, int i)
        {
            DateTime? end = End(all, i);
            string lasted = end.HasValue ? L.T("持续 ", "Lasted ") + History.Duration(end.Value - e.Time) : L.T("持续到现在", "Still so now");
            var r = new RecordEvent { Time = e.Time, Kind = "state:" + e.Kind + (e.Arg.Length > 0 ? ":" + e.Arg : "") };
            switch (e.Kind)
            {
                case History.Ok:
                    r.Mark = Mark.Ok;
                    r.Text = before == History.Cut ? L.T("代理恢复，保护正常", "The proxy is back, protected")
                           : before == History.Off && beforeArg == "paused" ? L.T("暂停结束，保护恢复正常", "The pause is over, protected")
                           : before == History.Off && beforeArg == "verge" ? CoreHost.For(L.T("Clash Verge 重新打开，保护恢复正常", "Clash Verge is running again, protected"))
                           : before == History.Off ? L.T("断网保护已开启", "Protection is on")
                           : before == History.Leak ? L.T("不再泄漏，保护正常", "No longer leaking, protected")
                           : before == History.Warn ? L.T("保护恢复完整", "Protection is complete again")
                           : L.T("保护正常", "Protected");
                    break;
                case History.Cut:
                    r.Mark = Mark.Warn;
                    r.Text = L.T("代理不可用，已断网", "The proxy failed, cut off");
                    r.Detail = L.T("保护生效，未泄漏 IP · ", "Protection worked, the IP did not leak · ") + lasted;
                    break;
                case History.Leak:
                    r.Mark = Mark.Fail;
                    r.Text = L.T("IP 泄漏：海外网站看到了国内 IP", "IP leak: overseas sites saw the domestic IP");
                    r.Detail = lasted;
                    break;
                case History.Warn:
                    r.Mark = Mark.Warn;
                    r.Text = L.T("保护不完整", "Protection incomplete");
                    r.Detail = L.T("例如过滤规则缺失、自愈任务停止 · ", "Filters missing or the watchdog stopped, for example · ") + lasted;
                    break;
                default: // off
                    r.Mark = Mark.Warn;
                    r.Text = e.Arg == "paused" ? L.T("断网保护已暂停", "Protection paused") : e.Arg == "verge" ? CoreHost.For(L.T("Clash Verge 已退出，放行直连", "Clash Verge quit, direct access")) : L.T("断网保护已关闭", "Protection is off");
                    r.Detail = (e.Arg == "verge" ? L.T("期间所有程序均直接使用真实 IP 联网 · ", "Every program used the real IP meanwhile · ")
                                                 : L.T("期间代理断开时，程序会直接使用真实 IP 联网 · ", "Programs used the real IP whenever the proxy dropped · ")) + lasted;
                    break;
            }
            return r;
        }

        // ------------------------------------------------------------ runs\run-<key>-<yyyyMMdd-HHmmss>.log

        static readonly Regex RunName = new Regex(@"^run-(.+)-(\d{8}-\d{6})\.log$");
        static readonly Dictionary<string, KeyValuePair<string, RecordEvent>> RunCache = new Dictionary<string, KeyValuePair<string, RecordEvent>>();

        static void FromRuns(List<RecordEvent> list, DateTime from, DateTime to)
        {
            var dir = new DirectoryInfo(Paths.RunsDir);
            if (!dir.Exists) return;
            foreach (FileInfo f in dir.GetFiles("run-*.log"))
            {
                Match m = RunName.Match(f.Name);
                DateTime t;
                if (!m.Success || !DateTime.TryParseExact(m.Groups[2].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                if (t < from || t >= to) continue;
                string key = f.Length + ":" + f.LastWriteTimeUtc.Ticks;
                KeyValuePair<string, RecordEvent> hit;
                lock (RunCache)
                    if (RunCache.TryGetValue(f.FullName, out hit) && hit.Key == key) { list.Add(hit.Value.Copy()); continue; }
                RecordEvent e = RunEvent(m.Groups[1].Value, t, f);
                lock (RunCache) RunCache[f.FullName] = new KeyValuePair<string, RecordEvent>(key, e);
                list.Add(e.Copy());
            }
        }

        static string RunTitle(string key)
        {
            switch (key)
            {
                case "acceptance": return L.T("普通验收", "Acceptance");
                case "disruptive": return L.T("破坏性验收", "Disruptive acceptance");
                case "on": return L.T("开启断网保护", "Turn protection on");
                case "off": return L.T("关闭断网保护", "Turn protection off");
                case "offquit": return CoreHost.Current.IsBuiltin ? L.T("关闭保护并停止内置内核", "Turn protection off and stop the built-in core") : CoreHost.For(L.T("关闭保护并退出 Clash Verge", "Turn protection off and quit Clash Verge"));
                case "core-install": return L.T("安装内置内核", "Install the built-in core");
                case "core-update": return L.T("更新内置内核", "Update the built-in core");
                case "core-restart": return L.T("重启内置内核", "Restart the built-in core");
                case "core-client": return L.T("识别其他客户端的内核", "Find another client's core");
                case "core-remove": return L.T("改用 Clash Verge", "Use Clash Verge");
                case "pause": return L.T("暂停断网保护", "Pause protection");
                case "resume": return L.T("立即恢复断网保护", "Resume protection now");
                case "helpers": return L.T("更新自愈任务", "Update the watchdog");
                case "vergequit": return L.T("更改「退出 Clash Verge 后直接联网」", "Change \"Go online directly when Clash Verge is quit\"");
                case "restore": return L.T("恢复到部署前", "Restore the pre-install state");
                case "install-profile": return L.T("写入 Clash Verge 配置", "Write the Clash Verge profile");
                case "winget-clash-verge": return L.T("安装 Clash Verge Rev", "Install Clash Verge Rev");
                case "harden": return L.T("收紧程序文件夹权限", "Tighten the program folder's permissions");
                case "direct": return L.T("设置直连程序", "Set direct programs");
                case "location": return L.T("关闭定位", "Turn off location");
                case "browsers": return L.T("补全浏览器设置", "Fix browser settings");
                default: return key;
            }
        }

        static readonly Regex ExitLine = new Regex(@"__(?:EXITLOCK|CLASHGUARD)_EXIT__\s+(-?\d+)"); // (CLASHGUARD: logs from before the rename)
        static readonly Regex PauseLine = new Regex(@"pause start: (\d+) min, until \d{4}-\d\d-\d\d (\d\d:\d\d)");
        static readonly Regex FailLine = new Regex(@"(?m)^(?:\d\d:\d\d:\d\d )?(?:FAIL|ERROR)\b[:\s]*(.+?)\s*$");

        static RecordEvent RunEvent(string key, DateTime t, FileInfo f)
        {
            var e = new RecordEvent { Time = t, Text = RunTitle(key), LogPath = f.FullName, Kind = "run:" + key };
            string text = Probe.ReadTail(f.FullName, 256 * 1024) ?? "";
            Match exit = ExitLine.Match(text);
            if (!exit.Success)
            {
                bool running = (DateTime.Now - f.LastWriteTime).TotalMinutes < 15;
                e.Mark = running ? Mark.Wait : Mark.Warn;
                e.Detail = running ? L.T("正在运行", "Running") : L.T("未运行完成（窗口被关闭或电脑关机）", "Did not finish (the window was closed, or the PC shut down)");
                return e;
            }
            int code;
            int.TryParse(exit.Groups[1].Value, out code);

            Match p = PauseLine.Match(text);
            if (key == "pause" && p.Success)
            {
                int min;
                int.TryParse(p.Groups[1].Value, out min);
                string len = min % 60 == 0 ? L.T(min / 60 + " 小时", min / 60 + " h") : L.T(min + " 分钟", min + " min");
                e.Text = L.T("暂停断网保护 " + len + "，" + p.Groups[2].Value + " 自动恢复", "Paused protection for " + len + ", back at " + p.Groups[2].Value);
            }

            List<TestResult> tests = RunnerForm.ParseTests(text);
            if (key == "acceptance" || key == "on") tests = tests.Where(x => RunnerForm.QuietTests.Contains(x.Number)).ToList();
            int pass = tests.Count(x => x.State == "PASS"), fail = tests.Count(x => x.State == "FAIL");
            if (fail > 0)
            {
                TestResult first = tests.First(x => x.State == "FAIL");
                e.Mark = Mark.Fail;
                e.Detail = L.T("失败 " + fail + " 项，通过 " + pass + " 项 · 第 " + RunnerForm.TestLabel(first.Number) + " 项：", fail + " failed, " + pass + " passed · " + RunnerForm.TestLabel(first.Number) + ". ") +
                           RunnerForm.TestName(first.Number);
            }
            else if (code != 0)
            {
                e.Mark = Mark.Fail;
                Match why = FailLine.Matches(text).Cast<Match>().LastOrDefault();
                string reason = why != null ? why.Groups[1].Value : "";
                if (reason.Length > 160) reason = reason.Substring(0, 160) + "…";
                e.Detail = L.T("失败（退出码 " + code + "）", "Failed (exit code " + code + ")") + (reason.Length > 0 ? L.T("：", ": ") + reason : "");
            }
            else
            {
                e.Mark = Mark.Ok;
                if (pass > 0) e.Detail = L.T("通过 " + pass + " 项", pass + " passed");
            }
            return e;
        }

        // ------------------------------------------------------------ the watchdog's log

        static string _wdKey;
        static List<RecordEvent> _wd;

        public static string WatchdogLog { get { return Path.Combine(Paths.GuardDir, "watchdog.log"); } }

        /// <summary>What the watchdog did besides "all is well": repairs, the end of a pause, errors. Repeats a minute apart are one event.</summary>
        static List<RecordEvent> WatchdogEvents()
        {
            FileInfo[] files = new[] { WatchdogLog + ".old", WatchdogLog }.Where(File.Exists).Select(x => new FileInfo(x)).ToArray();
            string key = string.Join("|", files.Select(x => x.Name + ":" + x.Length + ":" + x.LastWriteTimeUtc.Ticks));
            lock (RunCache) if (key == _wdKey && _wd != null) return _wd;
            var events = new List<RecordEvent>();
            RecordEvent last = null;
            string lastMsg = null, lastBase = "";
            DateTime lastAt = DateTime.MinValue;
            int count = 0;
            foreach (FileInfo f in files)
                using (var r = new StreamReader(new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length < 21) continue;
                        string msg = line.Substring(20);
                        bool repaired = msg.StartsWith("WFP filters repaired", StringComparison.Ordinal),
                             back = msg.StartsWith("WFP filters back after the pause", StringComparison.Ordinal),
                             quit = msg.StartsWith("Clash Verge was quit: WFP filters removed", StringComparison.Ordinal),
                             vback = msg.StartsWith("WFP filters back (", StringComparison.Ordinal),
                             task = msg.StartsWith("task registered/repaired: ", StringComparison.Ordinal),
                             failed = msg.StartsWith("FAIL: ", StringComparison.Ordinal);
                        if (!repaired && !back && !quit && !vback && !task && !failed) continue;
                        DateTime t;
                        if (!DateTime.TryParseExact(line.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                        // the same message every minute (a fault that stays): one event, with how long
                        string same = repaired ? "repaired" : msg;
                        if (last != null && same == lastMsg && (t - lastAt).TotalMinutes <= 3)
                        {
                            count++;
                            lastAt = t;
                            last.Detail = (lastBase.Length > 0 ? lastBase + "\n" : "") +
                                          L.T("每分钟一次，共 " + count + " 次，到 " + t.ToString("HH:mm"), "Every minute, " + count + " times, until " + t.ToString("HH:mm"));
                            continue;
                        }
                        last = new RecordEvent { Time = t, Kind = repaired ? "wd:repaired" : back ? "wd:back" : quit ? "wd:quit" : vback ? "wd:vback" : task ? "wd:task" : "wd:fail" };
                        if (repaired)
                        {
                            last.Mark = Mark.Warn;
                            last.Text = L.T("自愈任务补回了断网保护的过滤规则", "The watchdog put the protection filters back");
                            last.Detail = L.T("发现过滤规则缺失或不完整", "It found them missing or incomplete");
                        }
                        else if (back)
                        {
                            last.Mark = Mark.Ok;
                            last.Text = L.T("暂停结束，自愈任务恢复了断网保护", "The pause ended; the watchdog turned protection back on");
                        }
                        else if (quit)
                        {
                            last.Mark = Mark.Warn;
                            last.Text = CoreHost.For(L.T("Clash Verge 已退出，自愈任务放行直连", "Clash Verge was quit; the watchdog let traffic through directly"));
                            last.Detail = CoreHost.For(L.T("此后所有程序直接使用真实 IP 联网，直到 Clash Verge 重新运行", "From then on every program used the real IP, until Clash Verge ran again"));
                        }
                        else if (vback)
                        {
                            last.Mark = Mark.Ok;
                            last.Text = L.T("自愈任务恢复了断网保护（直连结束）", "The watchdog turned protection back on (direct access over)");
                        }
                        else if (task)
                        {
                            last.Mark = Mark.Info;
                            last.Text = L.T("自愈任务重新注册了计划任务 ", "The watchdog registered its scheduled task again: ") + msg.Substring(26).Trim();
                        }
                        else
                        {
                            last.Mark = Mark.Fail;
                            last.Text = L.T("自愈任务出错", "The watchdog failed");
                            last.Detail = msg.Substring(6).Trim();
                        }
                        events.Add(last);
                        lastBase = last.Detail;
                        lastMsg = same;
                        lastAt = t;
                        count = 1;
                    }
                }
            lock (RunCache)
            {
                _wdKey = key;
                _wd = events;
            }
            return events;
        }

        // ------------------------------------------------------------ what the filters stopped

        public static string BlockedLog { get { return Path.Combine(Paths.GuardDir, "blocked.log"); } }

        static string _blKey;
        static List<BlockedLine> _bl;

        /// <summary>
        /// blocked.log, which the watchdog writes once a minute: per program, how many connections
        /// ExitLock's block filters stopped since its last run (local times here). Oldest first.
        /// </summary>
        public static List<BlockedLine> BlockedLines()
        {
            if (PreviewBlocked != null) return PreviewBlocked;
            var fi = new FileInfo(BlockedLog);
            if (!fi.Exists) return new List<BlockedLine>();
            string key = fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
            lock (RunCache) if (key == _blKey && _bl != null) return _bl;
            List<BlockedLine> list;
            using (var r = new StreamReader(new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                list = ParseBlocked(r);
            lock (RunCache)
            {
                _blKey = key;
                _bl = list;
            }
            return list;
        }

        /// <summary>blocked.log's lines (see killswitch_watchdog.ps1's Format-Blocked), oldest first, in local time.</summary>
        public static List<BlockedLine> ParseBlocked(TextReader r)
        {
            var list = new List<BlockedLine>();
            string line;
            while ((line = r.ReadLine()) != null)
            {
                string[] f = line.Split('\t');
                if (f.Length < 5) continue;
                DateTime a, b;
                int n;
                if (!DateTime.TryParse(f[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out a) ||
                    !DateTime.TryParse(f[4], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out b) ||
                    !int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n <= 0) continue;
                list.Add(new BlockedLine { From = a.ToLocalTime(), To = b.ToLocalTime(), App = f[1].Trim(), Count = n, Sample = f[3].Trim() });
            }
            return list.OrderBy(x => x.From).ToList();
        }

        /// <summary>
        /// The blocked connections of one day as events: lines less than 10 minutes apart are one
        /// spell (a program that keeps trying, or the minutes Clash Verge was down), with the programs
        /// that tried most.
        /// </summary>
        static List<RecordEvent> BlockedEvents(DateTime from, DateTime to)
        {
            var events = new List<RecordEvent>();
            List<BlockedLine> day = BlockedLines().Where(x => x.From >= from && x.From < to).ToList();
            int i = 0;
            while (i < day.Count)
            {
                var spell = new List<BlockedLine> { day[i] };
                DateTime end = day[i].To;
                for (i++; i < day.Count && (day[i].From - end).TotalMinutes <= 10; i++)
                {
                    spell.Add(day[i]);
                    if (day[i].To > end) end = day[i].To;
                }
                events.Add(BlockedEvent(spell, end));
            }
            return events;
        }

        static RecordEvent BlockedEvent(List<BlockedLine> spell, DateTime end)
        {
            var apps = spell.GroupBy(x => x.App).Select(g => new { App = g.Key, Count = g.Sum(x => x.Count) }).OrderByDescending(x => x.Count).ToList();
            int total = apps.Sum(x => x.Count);
            DateTime start = spell[0].From;
            string who = string.Join(L.T("、", ", "), apps.Take(3).Select(x => AppLabel(x.App) + " " + x.Count + L.T(" 次", "")));
            if (apps.Count > 3) who += L.T(" 等 " + apps.Count + " 个程序", " and " + (apps.Count - 3) + " more");
            string span = (end - start).TotalMinutes >= 1 ? L.T("，", "; ") + start.ToString("HH:mm") + "–" + end.ToString("HH:mm") : "";
            return new RecordEvent
            {
                Time = start,
                Kind = "wd:blocked",
                Mark = Mark.Info,
                Text = L.T("断网保护拦截了 " + total + " 次连接", "Protection stopped " + total + (total == 1 ? " connection" : " connections")),
                Detail = who + span,
            };
        }

        /// <summary>A program for people: the file name, or 系统服务 when WFP had none.</summary>
        public static string AppLabel(string app)
        {
            return string.IsNullOrEmpty(app) || app == "?" ? L.T("系统服务", "a system service") : app;
        }

        /// <summary>Per program over the last <paramref name="days"/> days: how often, when last, one address it wanted. Most first.</summary>
        public static List<BlockedApp> BlockedTop(int days)
        {
            DateTime since = DateTime.Today.AddDays(1 - days);
            return BlockedLines().Where(x => x.From >= since).GroupBy(x => x.App)
                .Select(g => new BlockedApp
                {
                    App = g.Key,
                    Count = g.Sum(x => x.Count),
                    Last = g.Max(x => x.To),
                    Sample = g.OrderByDescending(x => x.To).First().Sample,
                    Days = g.Select(x => x.From.Date).Distinct().Count(),
                })
                .OrderByDescending(x => x.Count).ToList();
        }
    }

    /// <summary>One line of blocked.log: a program's blocked connections in one watchdog run.</summary>
    sealed class BlockedLine
    {
        public DateTime From, To; // local
        public string App = "", Sample = "";
        public int Count;
    }

    /// <summary>A program's blocked connections over some days (记录's 拦截 card).</summary>
    sealed class BlockedApp
    {
        public string App = "", Sample = "";
        public int Count, Days;
        public DateTime Last;
    }
}
