using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace ExitLock
{
    static partial class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            App.NoLog = args.Length > 0 && args[0].StartsWith("--preview-", StringComparison.Ordinal);
            // The checks block on the network in pool threads (STUN alone takes six at once, each
            // waiting up to 2.5 s). The pool starts with one thread per core and adds about one a
            // second beyond that: on a 2- or 4-core PC the checks queued behind each other.
            int minWorker, minIo;
            System.Threading.ThreadPool.GetMinThreads(out minWorker, out minIo);
            System.Threading.ThreadPool.SetMinThreads(Math.Max(minWorker, 24), minIo);
            // A web request keeps the address it looked up for a host for 2 minutes. Through the TUN
            // that address is the core's fake IP; a core started again can give the host a new one,
            // and the checks went to the old one, failing for up to 2 minutes (seen in a VM). The
            // lookup is local and instant, so it is made for every request.
            System.Net.ServicePointManager.DnsRefreshTimeout = 0;
            // ExitLock.exe --selftest <file>: write one status check to a file and exit.
            // No UI; used by maintainers and scripts to read what the tray would show.
            if (args.Length >= 2 && args[0] == "--selftest") return SelfTest(args[1]);

            // ExitLock.exe --stun-selftest <out.txt>: the STUN parser against RFC 5769's samples
            // (no network). Writes "PASS ..." or "FAIL ..."; exit code 0 or 1.
            if (args.Length >= 2 && args[0] == "--stun-selftest")
            {
                string r = Stun.SelfTest();
                File.WriteAllText(args[1], r, new System.Text.UTF8Encoding(false));
                return r.StartsWith("PASS", StringComparison.Ordinal) ? 0 : 1;
            }

            // ExitLock.exe --sign-selftest <out.txt>: the release signature checks with a throwaway key
            // (no network). Writes "PASS ..." or "FAIL ..."; exit code 0 or 1.
            if (args.Length >= 2 && args[0] == "--sign-selftest")
            {
                string r = ReleaseSignature.SelfTest();
                File.WriteAllText(args[1], r, new System.Text.UTF8Encoding(false));
                return r.StartsWith("PASS", StringComparison.Ordinal) ? 0 : 1;
            }

            // ExitLock.exe --logic-selftest <out.txt>: 0.9's pure pieces (the 连接 page's
            // classes and Claude domains). Writes "PASS ..." or "FAIL ..."; exit code 0 or 1.
            if (args.Length >= 2 && args[0] == "--logic-selftest")
            {
                string r = LogicSelfTest();
                File.WriteAllText(args[1], r, new UTF8Encoding(false));
                return r.StartsWith("PASS", StringComparison.Ordinal) ? 0 : 1;
            }

            // ExitLock.exe --core-selftest <profile.yaml> <testdata dir> <out dir>: 0.11/0.12's pure pieces
            // (core-host.txt, the built-in core's config, subscriptions). Writes result.txt ("PASS ..." or
            // "FAIL ..."), builtin.yaml and subscription-profile.yaml for the core to check; exit code 0 or 1.
            if (args.Length >= 4 && args[0] == "--core-selftest")
            {
                string r;
                try { r = CoreSelfTest(args[1], args[2], args[3]); }
                catch (Exception e) { r = "FAIL " + e.GetType().Name + ": " + e.Message; }
                File.WriteAllText(Path.Combine(args[3], "result.txt"), r, new UTF8Encoding(false));
                return r.StartsWith("PASS", StringComparison.Ordinal) ? 0 : 1;
            }

            // ExitLock.exe --core-latest <out.txt>: what 设置 → 代理内核 → 检查更新 finds on GitHub (no download).
            if (args.Length >= 2 && args[0] == "--core-latest")
            {
                string r;
                try
                {
                    CoreUpdate.Build b = CoreUpdate.Latest();
                    string bundled = CoreHost.BundledCore();
                    string have = bundled != null ? CoreHost.CoreVersion(bundled) : "";
                    r = "tag=" + b.Tag + " name=" + b.Name + " size=" + b.Size + " sha256=" + b.Sha256 + " url=" + b.Url + " bundled=" + have + " newer=" + CoreUpdate.IsNewer(b, have);
                }
                catch (Exception e) { r = "error " + e.GetType().Name + ": " + e.Message; }
                File.WriteAllText(args[1], r, new UTF8Encoding(false));
                return r.StartsWith("tag=", StringComparison.Ordinal) ? 0 : 1;
            }

            // ExitLock.exe --parse-blocked <blocked.log> <out.txt>: how 记录 reads the watchdog's blocked.log
            // (one line per entry: program, count, UTC from, UTC to, address). For the tests.
            if (args.Length >= 3 && args[0] == "--parse-blocked")
            {
                using (var r = new StreamReader(args[1], Encoding.UTF8))
                    File.WriteAllLines(args[2], Records.ParseBlocked(r).Select(b => b.App + " " + b.Count + " " + b.From.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss") + " " +
                                                                                b.To.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss") + " " + b.Sample).ToArray(), new UTF8Encoding(false));
                return 0;
            }

            // ExitLock.exe --verify-release <ExitLock-vX.Y.Z.zip> <its .sig> [<public key .xml>]: what the
            // updater would decide about this zip (the built-in key unless one is given). Exit 0 valid, 1 not.
            if (args.Length >= 3 && args[0] == "--verify-release")
            {
                try
                {
                    var key = args.Length >= 4 ? ReleaseSignature.ParseXml(File.ReadAllText(args[3])) : ReleaseSignature.PublicKey;
                    return ReleaseSignature.Verify(Path.GetFileName(args[1]), ReleaseSignature.Sha256File(args[1]), File.ReadAllText(args[2]), key) ? 0 : 1;
                }
                catch { return 1; }
            }

            // ExitLock.exe --folder-acl <dir> <out.txt>: who else can change <dir>, and whether
            // harden_appdir.ps1 would fix it ("writers=a|b" and "refuse=..." lines).
            if (args.Length >= 3 && args[0] == "--folder-acl")
            {
                FolderAcl.Result r = FolderAcl.Check(args[1]);
                File.WriteAllText(args[2], "writers=" + string.Join("|", r.Writers) + "\r\nrefuse=" + (r.Refuse ?? "") +
                    (r.Error != null ? "\r\nerror=" + r.Error : ""), new System.Text.UTF8Encoding(false));
                return r.Error == null ? 0 : 1;
            }

            // ExitLock.exe --make-profile <input.txt> <out.yaml>: build a profile without installing it.
            // input.txt lines: mode=chain|direct|jump, jump=<share link> (0-2), residential=<host:port:user:pass> (not with mode=jump)
            if (args.Length >= 3 && args[0] == "--make-profile") return MakeProfile(args[1], args[2]);

            // ExitLock.exe --edit-profile <ops.txt> <in.yaml> <out.yaml>: run the node manager's edits
            // without touching Clash Verge. ops.txt lines: add-jump=<link>, remove-jump=<name>,
            // exit=<host:port:user:pass> (replaces the first exit), add-exit=<residential>,
            // remove-exit=<name>, replace-exit=<name> | <residential>, add-route=<host>,
            // remove-route=<host>, jump-only=1|0 (the jump group in the exit group: 「只用跳板」, or not),
            // to-direct=1, to-chain=<link>[ | <link>...]. Writes <out>.summary.txt
            // (no credentials, addresses masked) or <out>.error.txt.
            if (args.Length >= 4 && args[0] == "--edit-profile") return EditProfile(args[1], args[2], args[3]);

            // ExitLock.exe --forget-selected <profiles.yaml> <group>: drops Clash Verge's recorded
            // selection of <group> from the current profile item of a copy of profiles.yaml (what
            // 「用这个」 does to the real one). Writes <profiles.yaml>.result.txt.
            if (args.Length >= 3 && args[0] == "--forget-selected") return ForgetSelected(args[1], args[2]);

            // ExitLock.exe --core-log <latest.log> <yyyy-MM-dd HH:mm:ss> <out.txt>: what a Clash Verge log
            // says about starting the core since that time (0 nothing, 1 started, 2 failed, 3 gave up)
            // and the old core's process id it names, as "state=N pid=M".
            if (args.Length >= 4 && args[0] == "--core-log")
            {
                int pid;
                DateTime since = DateTime.ParseExact(args[2], "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                int state = Verge.CoreLogState(Verge.ReadLog(args[1]), since, out pid);
                File.WriteAllText(args[3], "state=" + state + " pid=" + pid, new System.Text.UTF8Encoding(false));
                return 0;
            }

            // ExitLock.exe --exit-watch <in.txt> <out.txt>: feeds the exit-IP change logic one check per
            // line ("<ip> <country> <0|1 switching in 管理节点>") and writes one event per line.
            if (args.Length >= 3 && args[0] == "--exit-watch") return ExitWatchTest(args[1], args[2]);

            // ExitLock.exe --update-selftest <outdir>: the whole update path against the latest release,
            // whatever its version: check, download, verify, unpack, and copy it over this folder once
            // this process exits; the copied exe then renders --preview-glyphs into <outdir>\started.png.
            // For a scratch copy of the program only (it replaces the folder it runs from).
            if (args.Length >= 2 && args[0] == "--update-selftest") return UpdateSelfTest(args[1]);
            // ExitLock.exe --apply-script <out.ps1> <src> <dst> <dataDir> <from> <tag> <pid> [startArgs]: writes the
            // update's apply.ps1 (test.ps1 runs it on scratch folders). --update-result <update.log> <out>: what
            // the next start would report about the last update. (Program.UpdateChecks.cs)
            if (args.Length >= 8 && args[0] == "--apply-script") return ApplyScriptTest(args);
            if (args.Length >= 3 && args[0] == "--update-result") return UpdateResultTest(args[1], args[2]);

            // ExitLock.exe --preview-nodes <profile.yaml> [<out.png> [ops.txt]]: the node manager
            // without the tray; never writes. With a png path it renders one screenshot and exits.
            if (args.Length >= 2 && args[0] == "--preview-nodes") return PreviewNodes(args);

            // ExitLock.exe --connections <out.txt> [address]: what the 连接 page reads (the core's connections
            // per program, the Claude ones that miss the residential exit) and, with an address, where it goes
            // (one CONNECT through the proxy port). Changes nothing.
            if (args.Length >= 2 && args[0] == "--connections") return ConnectionsTest(args[1], args.Length >= 3 ? args[2] : null);

            // ExitLock.exe --diagnostics <dir>: write the diagnostics zip into <dir> and exit.
            if (args.Length >= 2 && args[0] == "--diagnostics")
            {
                try
                {
                    LocalState l = Probe.Local();
                    ExitState x = Probe.Exits();
                    Diagnostics.Export(l, x, Probe.Evaluate(l, x, 0), args[1]);
                    return 0;
                }
                catch (Exception e)
                {
                    try { File.WriteAllText(Path.Combine(args[1], "diagnostics-error.txt"), e.ToString()); } catch { }
                    return 1;
                }
            }

            // ExitLock.exe --preview-wizard <page 0-6> [<out.png>] [chain|direct|jump|resume]: show the
            // wizard without running anything; with a png path it renders one screenshot and exits.
            if (args.Length >= 2 && args[0] == "--preview-wizard")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                int page;
                int.TryParse(args[1], out page);
                if (args.Length >= 3) return Previews.Shot(WizardForm.Preview(page, args.Length >= 4 ? args[3] : null), args[2]);
                Application.Run(WizardForm.Preview(page));
                return 0;
            }

            // Screenshots with sample data (nothing runs): --preview-status <png> [state] [WxH] (states in Previews.Status),
            // --preview-run <png> [running|pass|fail|off], --preview-menu <png>, --preview-glyphs <png>.
            if (args.Length >= 2 && (args[0] == "--preview-status" || args[0] == "--preview-run" || args[0] == "--preview-menu" || args[0] == "--preview-glyphs" ||
                                     args[0] == "--preview-dialog"))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string state = args.Length >= 3 ? args[2] : "";
                if (args[0] == "--preview-dialog") return Previews.Dialog(args[1], state);
                if (args[0] == "--preview-status")
                    return Previews.Status(args[1], state, args.Length >= 4 ? args[3] : null, args.Length >= 5 ? args[4] : null, args.Length >= 6 ? args[5] : null);
                if (args[0] == "--preview-run") return Previews.Runner(args[1], state);
                if (args[0] == "--preview-menu") return Previews.Menu(args[1]);
                return Previews.Glyphs(args[1]);
            }

            // ExitLock.exe --run <off|on|restore|acceptance>: open just the runner window.
            if (args.Length >= 2 && args[0] == "--run")
            {
                ScriptAction a = args[1] == "off" ? ScriptAction.Off() : args[1] == "on" ? ScriptAction.On() :
                                 args[1] == "restore" ? ScriptAction.Restore() : args[1] == "acceptance" ? ScriptAction.Acceptance() : null;
                if (a == null) return 64;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new RunnerForm(a);
                Application.Run(form);
                return form.ExitCode ?? 1223;
            }

            // ExitLock.exe --wfp-remove: the last resort when off.ps1 cannot run (PowerShell or its
            // C# compiler blocked): stops the watchdog and removes the WFP kill switch filters with
            // the code compiled into this exe. Asks for admin rights (UAC) itself.
            if (args.Length >= 1 && args[0] == "--wfp-remove") return WfpRemove();

            // ExitLock.exe --relaunch <pid>: started by 设置 → 语言's restart. Waits for the old
            // instance to exit (it holds the tray mutex), then runs as the tray.
            if (args.Length >= 2 && args[0] == "--relaunch")
            {
                int pid;
                if (int.TryParse(args[1], out pid))
                {
                    try { using (var old = System.Diagnostics.Process.GetProcessById(pid)) old.WaitForExit(15000); }
                    catch { } // gone already
                }
                args = new string[0];
            }

            // An unknown or malformed switch must never fall through to tray mode
            // (first run would set autostart and create the desktop shortcut).
            if (args.Length > 0 && args[0].StartsWith("--")) return 64;

            bool created;
            using (var mutex = new Mutex(true, @"Local\ExitLockTray", out created))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ExitLockShow"))
            {
                if (!created)
                {
                    // Already running: ask that instance to open its panel.
                    show.Set();
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Crash(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash(e.ExceptionObject as Exception);

                // The old tray program (from when this was called ClashGuard) first: it holds the old
                // data folder, which Paths.DataDir then moves to the new one.
                Legacy.StopOldTray();
                string marker = Path.Combine(Paths.DataDir, "first-run.done");
                bool firstRun = !File.Exists(marker);
                // (uptime: a start within a few minutes of boot was the login autostart)
                App.Log("start " + App.Version + " scripts=" + (Paths.ScriptsDir ?? "none") + " firstRun=" + firstRun +
                        " uptime=" + (int)Diagnostics.Uptime.TotalMinutes + "m verge=" + (System.Diagnostics.Process.GetProcessesByName("clash-verge").Length > 0 ? "running" : "closed"));
                try { if (firstRun) File.WriteAllText(marker, DateTime.Now.ToString("o")); } catch { }
                if (Legacy.DataDirMoved != null) App.Log(Legacy.DataDirMoved);

                Application.Run(new TrayApp(show, firstRun));
                GC.KeepAlive(mutex);
                return 0;
            }
        }

        static int MakeProfile(string input, string output)
        {
            try
            {
                bool chain = true, jumpOnly = false;
                var jumps = new System.Collections.Generic.List<JumpNode>();
                Residential res = null;
                foreach (string raw in File.ReadAllLines(input))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (line.Length == 0 || line.StartsWith("#") || eq < 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                    if (k == "mode") { chain = v != "direct"; jumpOnly = v == "jump"; }
                    else if (k == "jump") jumps.Add(LinkParser.ParseJump(v));
                    else if (k == "residential") res = LinkParser.ParseResidential(v);
                }
                // mode=jump: 只用跳板, no residential
                if (jumpOnly && res != null) throw new FormatException("mode=jump takes no residential=");
                if (!jumpOnly && res == null) throw new FormatException("missing residential=");
                File.WriteAllText(output, ProfileBuilder.Build(chain, jumps, res), new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(output + ".error.txt", e.Message); } catch { }
                return 1;
            }
        }

        static int EditProfile(string opsFile, string input, string output)
        {
            try
            {
                var ed = ProfileEditor.Load(input);
                foreach (string raw in File.ReadAllLines(opsFile))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (line.Length == 0 || line.StartsWith("#") || eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (k == "add-jump") ed.AddJump(LinkParser.ParseJump(v));
                    else if (k == "remove-jump") ed.RemoveJump(v);
                    else if (k == "exit") ed.ReplaceExit(LinkParser.ParseResidential(v));
                    else if (k == "add-exit") ed.AddExit(LinkParser.ParseResidential(v));
                    else if (k == "remove-exit") ed.RemoveExit(v);
                    else if (k == "replace-exit")
                    {
                        int bar = v.IndexOf(" | ", StringComparison.Ordinal);
                        if (bar < 0) throw new FormatException("replace-exit=<name> | <residential>");
                        ed.ReplaceExit(v.Substring(0, bar).Trim(), LinkParser.ParseResidential(v.Substring(bar + 3)));
                    }
                    else if (k == "add-route") ed.AddRoute(v);
                    else if (k == "remove-route") ed.RemoveRoute(v);
                    else if (k == "jump-only") { if (v == "0") ed.RemoveJumpOnlyOption(); else ed.AddJumpOnlyOption(); }
                    else if (k == "to-direct") ed.SwitchToDirect();
                    else if (k == "to-chain") ed.SwitchToChain(v.Split(new[] { " | " }, StringSplitOptions.RemoveEmptyEntries).Select(LinkParser.ParseJump).ToList());
                    else if (k == "udp-guard") ed.AddUdpGuard();
                    else if (k == "sniffer") ed.AddSniffer();
                    else if (k == "saver") { if (v == "0") ed.RemoveSaver(); else ed.AddSaver(); }
                    else if (k == "ai-gate" || k == "claude-gate") ed.AddAiGates();
                    else if (k == "auto-jump") { if (v == "0") ed.RemoveAutoJump(); else ed.AddAutoJump(); }
                    // the subscription addresses (space-separated URLs; none: no subscription left), as 管理节点 saves them
                    else if (k == "subs") ed.SetSubscriptionRoutes(v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(u => new SubscriptionEntry { Url = u }.Host));
                    else if (k == "move-jump")
                    {
                        int c = v.LastIndexOf(':');
                        if (c <= 0) throw new FormatException("move-jump=<name>:<place>");
                        ed.MoveJump(v.Substring(0, c), int.Parse(v.Substring(c + 1), System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else if (k != "check") throw new FormatException("unknown op " + k);
                }
                if (ed.Problem != null) throw new InvalidOperationException(ed.Problem);
                File.WriteAllBytes(output, ed.ToBytes());
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("mode=" + (ed.NoResidential ? "jump" : ed.Chain ? "chain" : "direct"));
                sb.AppendLine("exitGroup=" + ed.ExitGroup + " exitName=" + ed.ExitName);
                sb.AppendLine("exit=" + Mask(ed.ExitHost) + ":" + ed.ExitPort + " user=" + (string.IsNullOrEmpty(ed.ExitUser) ? "none" : "set"));
                sb.AppendLine("exits=" + string.Join(",", ed.Exits.Select(x => x.Name + "(" + Mask(x.Host) + ":" + x.Port + ")")));
                sb.AppendLine("exitMembers=" + string.Join(",", ed.ExitMembers) + " jumpOnly=" + (ed.JumpOnlyOption ? "yes" : "no") +
                              (ed.LegacyJumpExits.Count > 0 ? " legacy=" + string.Join(",", ed.LegacyJumpExits) : ""));
                sb.AppendLine("jumpGroup=" + ed.JumpGroup + (ed.JumpProblem != null ? " problem=" + ed.JumpProblem : ""));
                sb.AppendLine("jumps=" + string.Join(",", ed.Jumps.Select(j => j.Name + "(" + (j.Dead ? "dead" : j.Type) + ")")));
                sb.AppendLine("routes=" + string.Join(",", ed.Routes.Select(r => Mask(r.Host) + (r.IsExit ? "(exit)" : ""))));
                sb.AppendLine("proxies=" + string.Join(",", ed.ProxyNames));
                sb.AppendLine("groups=" + string.Join(",", ed.GroupNames));
                sb.AppendLine("udpGuard=" + (ed.UdpGuardMissing ? "missing" : "ok"));
                sb.AppendLine("sniffer=" + (ed.SnifferMissing ? "missing" : "ok"));
                sb.AppendLine("saver=" + (ed.SaverOn ? "on" : "off"));
                sb.AppendLine("subRoutes=" + string.Join(",", ed.SubscriptionRoutes.Select(Mask)));
                sb.AppendLine("claudeGroup=" + (ed.ClaudeGroup ?? "") + (ed.AiGroups.Count > 0 && ed.AiGroups[0].Missing ? " missing" : ""));
                sb.AppendLine("aiGroups=" + string.Join(",", ed.AiGroups.Select(a => a.Service.Id + ":" + (a.Group ?? (a.Missing ? (a.NoRules ? "norules" : "missing") : "")))));
                sb.AppendLine("auto=" + (ed.AutoJumpGroup ?? "") + (ed.AutoJumpGroup != null ? "(" + ed.Jumps.First(j => j.Auto).Type + ":" + string.Join(",", ed.AutoJumpMembers) + ")" : ""));
                sb.AppendLine("changes=" + ed.Changes.Count);
                File.WriteAllText(output + ".summary.txt", sb.ToString(), new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(output + ".error.txt", e.Message, new System.Text.UTF8Encoding(false)); } catch { }
                return 1;
            }
        }

        static int ForgetSelected(string file, string group)
        {
            try
            {
                bool unknown;
                string before = Verge.RecordedSelection(group, out unknown, file);
                bool removed = Verge.ForgetRecordedSelection(group, file);
                string after = Verge.RecordedSelection(group, out unknown, file);
                File.WriteAllText(file + ".result.txt", "before=" + (before ?? "(none)") + " removed=" + removed +
                    " after=" + (after ?? "(none)") + " unknown=" + unknown, new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(file + ".result.txt", "error=" + e.Message, new System.Text.UTF8Encoding(false)); } catch { }
                return 1;
            }
        }

        static int ExitWatchTest(string input, string output)
        {
            try
            {
                var w = new ExitWatch();
                var sb = new System.Text.StringBuilder();
                // An optional fourth column is the check's time in minutes from the start; without it
                // the checks are further apart than ExitWatch.RotateWindow (no rotation is seen).
                DateTime start = new DateTime(2026, 1, 1, 0, 0, 0);
                int line = 0;
                foreach (string raw in File.ReadAllLines(input))
                {
                    string[] p = raw.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 3) continue;
                    double minutes;
                    if (p.Length < 4 || !double.TryParse(p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out minutes))
                        minutes = line * (ExitWatch.RotateWindow.TotalMinutes + 1);
                    line++;
                    ExitEvent ev = w.Observe(p[0], p[1], p[2] == "1", start.AddMinutes(minutes));
                    sb.AppendLine(ev + (ev == ExitEvent.Changed || ev == ExitEvent.ChangedExpected ? " " + w.PrevIp + "->" + w.LastIp : ""));
                }
                sb.AppendLine("last=" + w.LastIp + " " + w.LastCountry);
                File.WriteAllText(output, sb.ToString(), new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(output, "error=" + e.Message, new System.Text.UTF8Encoding(false)); } catch { }
                return 1;
            }
        }

        static string Mask(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";
            if (ProfileEditor.IsIPv4(host)) { string[] p = host.Split('.'); return p[0] + ".x.x." + p[3]; }
            int d = host.IndexOf('.');
            return d > 0 ? "*" + host.Substring(d) : "*";
        }

        static int PreviewNodes(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            NodesForm f = NodesForm.Preview(args[1]);
            if (args.Length < 3)
            {
                Application.Run(f);
                return 0;
            }
            return Previews.Shot(f, args[2], () => { if (args.Length >= 4) f.PreviewEdits(File.ReadAllLines(args[3])); });
        }

        static int WfpRemove()
        {
            var me = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent());
            if (!me.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, "--wfp-remove")
                    { UseShellExecute = true, Verb = "runas" });
                    return 0;
                }
                catch (Exception e)
                {
                    MessageBox.Show(L.T("需要管理员权限才能删除断网保护规则（", "Removing the protection filters needs administrator rights (") + e.Message + L.T("）。", ")."), "ExitLock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
            }
            string msg;
            int code = 0;
            try
            {
                // The watchdog would put the filters back within a minute: stand it down first.
                Directory.CreateDirectory(Paths.GuardDir);
                File.WriteAllText(Paths.OffFlag, "");
                foreach (string task in new[] { "ExitLock", "ExitLockRepair" })
                {
                    using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", "/Delete /TN " + task + " /F")
                    { UseShellExecute = false, CreateNoWindow = true }))
                        p.WaitForExit(15000);
                }
                int n = ExitLockWfp.Guard.Remove();
                ExitLockWfp.State s = ExitLockWfp.Guard.Read();
                bool gone = s.Known && !s.SubLayer && s.Filters == 0 && s.BootFilters == 0;
                if (!gone) code = 1;
                msg = gone ? L.T("断网保护已关闭：删除了 ", "Protection is off: removed ") + n + L.T(" 条 WFP 过滤规则，自愈任务也已停止。\n如需重新开启，请在 ExitLock 中打开「断网保护」开关。", " WFP filters and stopped the watchdog.\nTo turn it back on, switch Protection on in ExitLock.")
                           : L.T("删除了 ", "Removed ") + n + L.T(" 条，但仍有残留：", ", but some are left: ") + s;
            }
            catch (Exception e)
            {
                code = 1;
                msg = L.T("删除断网保护规则失败：", "Could not remove the protection filters: ") + e.Message;
            }
            MessageBox.Show(msg, "ExitLock", MessageBoxButtons.OK, code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            return code;
        }

        static int SelfTest(string outFile)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                LocalState l = Probe.Local();
                long localMs = sw.ElapsedMilliseconds;
                ExitState x = Probe.Exits(early: e => { });
                Verdict v = Probe.Evaluate(l, x, x.Overseas.Ok ? 0 : 2);
                sb.AppendLine("version=" + App.Version + " scripts=" + (Paths.ScriptsDir ?? "none"));
                sb.AppendLine("local_ms=" + localMs + " total_ms=" + sw.ElapsedMilliseconds);
                sb.AppendLine("exit_timing " + x.Timing);
                sb.AppendLine("deployed=" + l.Deployed + " restore=" + l.RestoreAvailable + " offflag=" + l.OffFlag);
                sb.AppendLine("killswitch_on=" + l.KillSwitchOn + " wfp=" + l.Wfp + " legacy_firewall=" + l.LegacyFirewall);
                sb.AppendLine("firewall_block=" + l.FirewallBlock + " detail=" + l.FirewallDetail + " guard_rules=" + l.GuardRules + " other_allow=" + l.OtherOutboundAllow +
                              " source=" + l.FirewallSource + (l.FirewallError != null ? " error=" + l.FirewallError : ""));
                sb.AppendLine("tun=" + l.TunUp + " svc_installed=" + l.ServiceInstalled + " svc_running=" + l.ServiceRunning + " client=" + l.ClientRunning);
                sb.AppendLine("watchdog_last=" + l.WatchdogLast + " failed=" + l.WatchdogFailed + " stale=" + Probe.WatchdogStale(l));
                sb.AppendLine("folder=" + FolderAcl.Describe(l.Folder) + " direct=" + l.DirectApps.Count + " direct_missing=" + l.MissingDirectApps.Count);
                sb.AppendLine("paused=" + l.Paused + " pause_until=" + (l.PauseUntil.HasValue ? l.PauseUntil.Value.ToString("yyyy-MM-dd HH:mm:ss") : "") +
                              " verge=" + l.VergeVersion + " lang=" + (L.English ? "en" : "zh") + " lang_choice=" + L.Choice);
                sb.AppendLine("verge_quit=" + l.VergeQuit + " verge_quit_since=" + (l.VergeQuitSince.HasValue ? l.VergeQuitSince.Value.ToString("yyyy-MM-dd HH:mm:ss") : "") + " strict_verge=" + l.StrictVerge);
                sb.AppendLine("other_clients=" + string.Join(",", l.OtherClients) + " foreign_proxy=" + (l.ForeignProxy ?? ""));
                sb.AppendLine("domestic ok=" + x.Domestic.Ok + " ip=" + x.Domestic.Ip + " where=" + x.Domestic.Where + " err=" + x.Domestic.Error);
                sb.AppendLine("overseas ok=" + x.Overseas.Ok + " ip=" + x.Overseas.Ip + " country=" + x.Overseas.Country + " err=" + x.Overseas.Error);
                sb.AppendLine("leak=" + Probe.IsLeak(x));
                if (x.Claude != null)
                    sb.AppendLine("claude ok=" + x.Claude.Ok + " ip=" + x.Claude.Ip + " country=" + x.Claude.Country + " err=" + x.Claude.Error + " leak=" + Probe.EdgeLeak(x, x.Claude));
                if (x.ChatGpt != null)
                    sb.AppendLine("chatgpt ok=" + x.ChatGpt.Ok + " ip=" + x.ChatGpt.Ip + " country=" + x.ChatGpt.Country + " err=" + x.ChatGpt.Error + " leak=" + Probe.EdgeLeak(x, x.ChatGpt));
                if (x.Gemini != null)
                    sb.AppendLine("gemini error=" + (x.Gemini.Error ?? "") + (x.Gemini.Conn != null ? " rule=" + Conns.RuleText(x.Gemini.Conn) + " chain=" + Conns.ChainText(x.Gemini.Conn) : "") + " leak=" + Probe.RouteLeak(x.Gemini));
                if (x.Type != null)
                    sb.AppendLine("type ok=" + x.Type.Ok + " ip=" + x.Type.Ip + " hosting=" + x.Type.Hosting + " proxy=" + x.Type.Proxy + " mobile=" + x.Type.Mobile +
                                  " as=" + x.Type.As + " err=" + x.Type.Error);
                if (x.Pure != null)
                    sb.AppendLine("ippure ok=" + x.Pure.Ok + " ip=" + x.Pure.Ip + " for=" + x.Pure.ForIp + " score=" + x.Pure.Score +
                                  " residential=" + x.Pure.Residential + " broadcast=" + x.Pure.Broadcast + " as=AS" + x.Pure.Asn + " " + x.Pure.AsOrg +
                                  " where=" + x.Pure.Place + " " + x.Pure.CountryCode + " err=" + x.Pure.Error);
                if (x.Trust != null)
                    sb.AppendLine("netcoffee ok=" + x.Trust.Ok + " for=" + x.Trust.ForIp + " trust=" + x.Trust.Score + " residential=" + x.Trust.Residential +
                                  " datacenter=" + x.Trust.Datacenter + " flags=" + string.Join(",", x.Trust.Flags) + " as=AS" + x.Trust.Asn + " " + x.Trust.AsOrg +
                                  " cc=" + x.Trust.CountryCode + " err=" + x.Trust.Error);
                string concern = Probe.QualityConcern(x);
                if (concern != null) sb.AppendLine("quality_concern=" + concern);
                if (x.Udp != null)
                    foreach (StunReply r in x.Udp.Domestic.Concat(x.Udp.Overseas))
                        sb.AppendLine("stun " + r.Server + " mapped=" + r.Mapped + " err=" + r.Error);
                StunReply udpLeak = Probe.UdpLeak(x);
                sb.AppendLine("udp_leak=" + (udpLeak != null) + (udpLeak != null ? " server=" + udpLeak.Server : ""));
                sb.AppendLine("verdict=" + v.State + " severity=" + v.Severity);
                sb.AppendLine("headline=" + v.Headline);
                sb.AppendLine("advice=" + v.Advice.Replace("\n", " / "));
                File.WriteAllText(outFile, sb.ToString(), new System.Text.UTF8Encoding(false));
                return v.Severity == Severity.Bad ? 2 : 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(outFile, sb + "\nERROR " + e, new System.Text.UTF8Encoding(false));
                return 1;
            }
        }

        static string CoreSelfTest(string profilePath, string testdata, string outDir)
        {
            var fails = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) fails.Add(what); };

            // core-host.txt, as corehost.ps1 writes it
            CoreHost b = CoreHost.Parse(new[] { "# made by core_install.ps1", "kind=builtin", "name=ExitLock", "task=ExitLockCore", "tun=ExitLock", "port=7897",
                                                "controller=http:127.0.0.1:47897", @"allow=C:\x\a.exe", @"allow=C:\x\b.exe", "coreproc=exitlock-mihomo", "bogus" });
            check(b != null && b.IsBuiltin && b.Tun == "ExitLock" && b.Allow.Count == 2 && b.MixedPort == 7897 && b.Task == "ExitLockCore" && b.CoreProcs.Count == 1, "builtin host");
            CoreHost c = CoreHost.Parse(new[] { "kind=client", "name=Mihomo Party", @"controller=pipe:MihomoParty\mihomo", "port=7890", "guiproc=Mihomo Party", "port=99999" });
            check(c != null && c.IsClient && c.Name == "Mihomo Party" && c.MixedPort == 7890 && c.GuiProcs.Count == 1, "client host");
            check(CoreHost.Parse(new[] { "kind=verge", "name=x" }) == null && CoreHost.Parse(new string[0]) == null, "no host");
            string ep, secret;
            check(c.Endpoint(out ep, out secret) && ep == @"pipe:MihomoParty\mihomo", "client endpoint " + ep);
            check(CoreHost.IsClientProcess("mihomo-party") && CoreHost.IsClientProcess("FlClashCore") && CoreHost.IsClientProcess("mihomo") &&
                  !CoreHost.IsClientProcess("verge-mihomo") && !CoreHost.IsClientProcess("clash-verge") && !CoreHost.IsClientProcess("v2rayN"), "client processes");
            check(CoreHost.SampleBuiltin().IsBuiltin && CoreHost.SampleClient().IsClient, "samples");

            // the built-in core's config
            string profile = File.ReadAllText(profilePath, Encoding.UTF8);
            string composed = CoreHost.ComposeBuiltin(profile, "0123456789abcdef0123456789abcdef", 7897);
            File.WriteAllText(Path.Combine(outDir, "builtin.yaml"), composed, new UTF8Encoding(false));
            check(CoreHost.YamlTop(composed, "external-controller") == "127.0.0.1:47897", "controller");
            check(CoreHost.YamlTop(composed, "secret") == "0123456789abcdef0123456789abcdef", "secret");
            check(CoreHost.YamlTop(composed, "mixed-port") == "7897" && Regex.Matches(composed, @"(?m)^mixed-port:").Count == 1, "one mixed-port");
            check(Regex.Matches(composed, @"(?m)^tun:").Count == 1 && Regex.Matches(composed, @"(?m)^  device: ExitLock$").Count == 1, "tun device");
            check(Regex.Matches(composed, @"(?m)^proxies:").Count == 1 && Regex.Matches(composed, @"(?m)^rules:").Count == 1, "profile kept");
            check(CoreHost.ComposeBuiltin(composed, "0123456789abcdef0123456789abcdef", 7897) == composed, "composed twice");
            check(CoreHost.YamlTop(composed, "geo-auto-update") == "true" && CoreHost.YamlTop(composed, "geo-update-interval") == "168" &&
                  Regex.Matches(composed, @"(?m)^geo-auto-update:").Count == 1, "geo databases updated weekly");
            // speed defaults, unless the profile sets them itself: tcp-concurrent on (top level), the TUN's mtu 1500
            Func<string, string> tunOf = y => { Match t = Regex.Match(y, @"(?m)^tun:[^\n]*\n(?:[ \t]+[^\n]*\n|[ \t]*\n)*"); return t.Success ? t.Value : ""; };
            const string key32 = "0123456789abcdef0123456789abcdef";
            check(CoreHost.YamlTop(composed, "tcp-concurrent") == "true" && Regex.Matches(composed, @"(?m)^tcp-concurrent:").Count == 1 &&
                  tunOf(composed).Contains("\n  mtu: ") && Regex.Matches(tunOf(composed), @"(?m)^\s+mtu\s*:").Count == 1 && tunOf(composed).Contains("\n  mtu: 1500\n"),
                  "tcp-concurrent and the TUN's mtu 1500");
            const string bare = "proxies: []\ntun:\n  enable: true\n  stack: mixed\nrules:\n  - MATCH,DIRECT\n";
            string bareComposed = CoreHost.ComposeBuiltin(bare, key32, 7897);
            string ownComposed = CoreHost.ComposeBuiltin(bare.Replace("  stack: mixed\n", "  stack: mixed\n  mtu: 9000\n").Replace("rules:", "tcp-concurrent: false\nrules:"), key32, 7897);
            string noTun = CoreHost.ComposeBuiltin("proxies: []\nrules:\n  - MATCH,DIRECT\n", key32, 7897);
            check(tunOf(bareComposed).Contains("\n  mtu: 1500\n") && CoreHost.YamlTop(bareComposed, "tcp-concurrent") == "true" &&
                  CoreHost.ComposeBuiltin(bareComposed, key32, 7897) == bareComposed && tunOf(noTun).Contains("\n  mtu: 1500\n"),
                  "mtu 1500 and tcp-concurrent added to a profile without them");
            check(tunOf(ownComposed).Contains("\n  mtu: 9000\n") && !ownComposed.Contains("mtu: 1500") &&
                  CoreHost.YamlTop(ownComposed, "tcp-concurrent") == "false" && Regex.Matches(ownComposed, @"(?m)^tcp-concurrent:").Count == 1 &&
                  CoreHost.ComposeBuiltin(ownComposed, key32, 7897) == ownComposed, "a profile's own mtu and tcp-concurrent kept");
            // at start (DropStoredFakeIp): a config composed before gets tcp-concurrent where composing puts it
            string noTcp = composed.Replace("tcp-concurrent: true\n", "");
            check(noTcp != composed && CoreHost.WithTcpConcurrent(noTcp) == composed &&
                  CoreHost.WithTcpConcurrent(noTcp.Replace("\n", "\r\n")) == composed.Replace("\n", "\r\n") &&
                  CoreHost.WithTcpConcurrent(composed) == composed && CoreHost.WithTcpConcurrent(ownComposed) == ownComposed &&
                  CoreHost.WithTcpConcurrent("unified-delay: true\n") == "unified-delay: true\n", "tcp-concurrent added to a config composed before");
            // fake-ips stay in memory: kept in cache.db, every DNS answer waits for the disk
            string oldComposed = composed.Replace("  store-selected: true\n", "  store-selected: true\n  store-fake-ip: true\n");
            check(!composed.Contains("store-fake-ip") && oldComposed != composed && CoreHost.WithoutStoredFakeIp(oldComposed) == composed &&
                  CoreHost.WithoutStoredFakeIp(oldComposed.Replace("\n", "\r\n")) == composed.Replace("\n", "\r\n") &&
                  CoreHost.WithoutStoredFakeIp(composed) == composed && CoreHost.WithoutStoredFakeIp("profile:\n  store-fake-ip: true\n") == "profile:\n  store-fake-ip: true\n",
                  "fake-ips not kept on disk");
            // 住宅握手: a residential HTTP was confirmed for is type http in the core's config, only that
            // line changing; without the confirmation it is socks5 again; a one-line node stays
            ProfileEditor resProf = ProfileEditor.Load(profilePath);
            YamlItem res0 = resProf.ExitItems.FirstOrDefault();
            string resKey = res0 == null ? "" : ResidentialHttp.Key(res0.Get("server"), res0.Port, res0.Get("username"), res0.Get("password"));
            string viaHttp = ResidentialHttp.Apply(composed, resProf, new HashSet<string> { resKey });
            File.WriteAllText(Path.Combine(outDir, "builtin-http.yaml"), viaHttp, new UTF8Encoding(false));
            string[] cl = composed.Split('\n'), hl = viaHttp.Split('\n');
            int[] diff = Enumerable.Range(0, Math.Min(cl.Length, hl.Length)).Where(i => cl[i] != hl[i]).ToArray();
            check(res0 != null && cl.Length == hl.Length && diff.Length == 1 && Regex.IsMatch(hl[diff[0]], @"^\s+type: http$") && Regex.IsMatch(cl[diff[0]], @"^\s+type: socks5$") &&
                  ResidentialHttp.Apply(viaHttp, resProf, new HashSet<string>()) == composed &&
                  ResidentialHttp.Apply(composed, resProf, new HashSet<string>()) == composed &&
                  ResidentialHttp.Apply(viaHttp, resProf, new HashSet<string> { resKey }) == viaHttp &&
                  ResidentialHttp.Apply(composed.Replace("\n", "\r\n"), resProf, new HashSet<string> { resKey }) == viaHttp.Replace("\n", "\r\n") &&
                  ResidentialHttp.Key("A.example", 1080, "u", "p") == ResidentialHttp.Key("a.example ", 1080, "u", "p") && ResidentialHttp.Key("a.example", 1080, "u", "p") != ResidentialHttp.Key("a.example", 1080, "u", "q"),
                  "residential asked with HTTP once confirmed");
            check(new ProfileEditor(null, Encoding.UTF8.GetBytes("proxies:\n  - {name: R, type: socks5, server: 192.0.2.5, port: 1080}\nproxy-groups:\n  - name: G\n    type: select\n    proxies: [R]\nrules:\n  - MATCH,G\n"))
                      .WithProxyType("R", "http") == null, "one-line residential left as it is");

            // from before the rename (ClashGuard): the markers it wrote are still recognised
            check(CoreHost.ComposeBuiltin(Legacy.ComposedHeader + " written by ClashGuard from profile.yaml\n" + profile, "0123456789abcdef0123456789abcdef", 7897) == composed &&
                  !composed.Contains("ClashGuard"), "old composed header dropped");
            check(ProfileBuilder.IsGenerated("# Generated by ClashGuard 0.12.1 (chain) on 2026-01-01 10:00") && ProfileBuilder.IsGenerated("﻿" + ProfileBuilder.Header + " 0.13.0 (direct)") &&
                  ProfileBuilder.IsGenerated(profile.Substring(0, profile.IndexOf('\n'))) && !ProfileBuilder.IsGenerated("# Generated by Clash Verge") && !ProfileBuilder.IsGenerated(null), "generated header, old and new");
            ProfileEditor saver = ProfileEditor.Load(profilePath);
            saver.AddSaver();
            string oldSaver = saver.ToText().Replace(ProfileEditor.SaverMark, Legacy.SaverMark);
            saver = new ProfileEditor(profilePath, new UTF8Encoding(false).GetBytes(oldSaver));
            bool saverWasOn = saver.SaverOn && oldSaver.Contains(Legacy.SaverMark);
            saver.RemoveSaver();
            check(saverWasOn && saver.Problem == null && !saver.SaverOn && !saver.ToText().Contains("saver (") && saver.ToText().Replace("\r\n", "\n") == profile.Replace("\r\n", "\n"), "old saving rules turned off");

            // subscriptions: Clash YAML (one-line and block items, nested options), and Base64 share links
            int unknown;
            List<JumpNode> yaml = Subscription.Parse(File.ReadAllText(Path.Combine(testdata, "subscription.yaml"), Encoding.UTF8), out unknown);
            check(string.Join(",", yaml.Select(n => n.Name)) == "HK 01,JP-VMess-WS,US Reality,SG-HY2", "yaml nodes " + string.Join(",", yaml.Select(n => n.Name)));
            check(yaml.Count == 4 && yaml[1].RawBlock != null && yaml[1].RawBlock.Any(l => l == "      headers:") && yaml[0].RawFlow != null && yaml[0].Field("password") == "example-pass", "yaml raw");
            List<JumpNode> links = Subscription.Parse(File.ReadAllText(Path.Combine(testdata, "subscription-b64.txt"), Encoding.UTF8), out unknown);
            check(links.Count == 2 && unknown == 1 && links[0].Name == "TJ-Sub", "base64 links " + links.Count + "/" + unknown);
            check(Subscription.IsUrl("https://sub.example.com/api?token=x") && !Subscription.IsUrl("hysteria2://a@b:1") && !Subscription.IsUrl("https://a b"), "subscription url");
            ProfileEditor ed = ProfileEditor.Load(profilePath);
            int before = ed.Jumps.Count(j => j.IsProxy && !j.Dead);
            foreach (JumpNode n in yaml.Concat(links)) ed.AddJump(n);
            int dup = 0;
            try { ed.AddJump(Subscription.Parse(File.ReadAllText(Path.Combine(testdata, "subscription.yaml"), Encoding.UTF8), out unknown)[0]); }
            catch (InvalidOperationException) { dup = 1; }
            File.WriteAllBytes(Path.Combine(outDir, "subscription-profile.yaml"), ed.ToBytes());
            check(ed.Jumps.Count(j => j.IsProxy && !j.Dead) == before + 6 && dup == 1, "jumps added " + (ed.Jumps.Count(j => j.IsProxy && !j.Dead) - before) + " dup " + dup);

            // 订阅更新: the jumps the subscription gave follow it (HK 01 gets a new password, SG-HY2 is dropped
            // there); the others stay as they are, and the second run changes nothing
            string subText = File.ReadAllText(Path.Combine(testdata, "subscription.yaml"), Encoding.UTF8);
            var sub = new SubscriptionEntry { Url = "https://sub.example.com/api?token=x" };
            foreach (JumpNode n in yaml) sub.Nodes.Add(new KeyValuePair<string, string>(n.Name, n.Name));
            string newer = Regex.Replace(subText.Replace("\"example-pass\"", "\"new-pass\""), @"(?m)^  - \{name: SG-HY2,.*\r?\n", "");
            List<JumpNode> fresh = Subscription.Parse(newer, out unknown);
            ProfileEditor synced = ProfileEditor.Load(Path.Combine(outDir, "subscription-profile.yaml"));
            int changesBefore = synced.Changes.Count;
            SyncResult sr = SubscriptionSync.Sync(synced, sub, fresh);
            string syncedText = synced.ToText();
            check(fresh.Count == 3 && sr.Updated == 1 && sr.Removed == 1 && sr.Unchanged == 2 && sub.Nodes.Count == 3, "sync " + fresh.Count + " u" + sr.Updated + " r" + sr.Removed + " s" + sr.Unchanged + " kept " + sub.Nodes.Count);
            check(syncedText.Contains("\"new-pass\"") && !syncedText.Contains("example-pass") && !synced.Jumps.Any(j => j.Name == "SG-HY2") &&
                  synced.Jumps.Any(j => j.Name == "HK 01") && synced.Jumps.Count(j => j.IsProxy && !j.Dead) == before + 5, "sync result");
            check(synced.Problem == null && synced.Changes.Count == changesBefore + 2, "sync changes " + (synced.Changes.Count - changesBefore));
            SyncResult again = SubscriptionSync.Sync(synced, sub, fresh);
            check(!again.Any && again.Unchanged == 3 && synced.ToText() == syncedText, "sync twice");
            File.WriteAllBytes(Path.Combine(outDir, "subscription-synced.yaml"), synced.ToBytes());
            // a provider renames a node (the traffic left in its name): found by protocol, server and port,
            // unchanged, and remembered under its new name
            List<JumpNode> renamed = Subscription.Parse(newer.Replace("'US Reality'", "'US Reality | 12.5 GB left'"), out unknown);
            SyncResult rn = SubscriptionSync.Sync(synced, sub, renamed);
            check(!rn.Any && rn.Unchanged == 3 && rn.Gone.Count == 0 && sub.Nodes.Any(n => n.Key == "US Reality" && n.Value == "US Reality | 12.5 GB left") &&
                  synced.ToText() == syncedText, "sync renamed " + rn.Unchanged + "/" + rn.Gone.Count);
            // an answer with none of them (a provider's error, another account's list): nothing is removed
            var lost = new SubscriptionEntry { Url = sub.Url, Nodes = new List<KeyValuePair<string, string>>(sub.Nodes) };
            List<JumpNode> other = Subscription.Parse("proxies:\n  - {name: Other, type: ss, server: 192.0.2.99, port: 1, cipher: aes-256-gcm, password: x}\n", out unknown);
            SyncResult none = SubscriptionSync.Sync(synced, lost, other);
            check(other.Count == 1 && !none.Any && none.Gone.Count == 3 && lost.Nodes.Count == 3 && synced.ToText() == syncedText, "sync none found " + none.Removed + "/" + none.Gone.Count);
            // the list: JSON round trip, and a jump deleted by hand is forgotten
            List<SubscriptionEntry> stored = SubscriptionSync.FromJson(SubscriptionSync.ToJson(new List<SubscriptionEntry> { sub }));
            check(stored.Count == 1 && stored[0].Url == sub.Url && stored[0].Nodes.Select(n => n.Key + "=" + n.Value).SequenceEqual(sub.Nodes.Select(n => n.Key + "=" + n.Value)), "subscriptions json");
            check(SubscriptionSync.FromJson("[{\"url\":\"not a url\",\"nodes\":[]}]").Count == 0 && SubscriptionSync.FromJson("garbage?").Count == 0, "subscriptions json bad");
            synced.RemoveJump("HK 01");
            SubscriptionSync.Prune(stored, synced);
            check(stored[0].Nodes.Count == 2 && !stored[0].Nodes.Any(n => n.Key == "HK 01"), "prune");
            // 订阅地址: the hosts of the subscriptions that still have a jump in the profile, each once, what is
            // pending over what is stored; the profile's rules for them go to the jump group, written once
            var noJump = new SubscriptionEntry { Url = "https://gone.example.org/x" };
            noJump.Nodes.Add(new KeyValuePair<string, string>("No Such Jump", "No Such Jump"));
            var sameHost = new SubscriptionEntry { Url = "https://SUB.example.com/other", Nodes = new List<KeyValuePair<string, string>>(stored[0].Nodes) };
            List<string> subHosts = SubscriptionSync.Hosts(new[] { stored[0], noJump, sameHost }, new SubscriptionEntry[0], synced);
            check(subHosts.Count == 1 && subHosts[0] == "sub.example.com", "subscription hosts " + string.Join(",", subHosts));
            check(SubscriptionSync.Hosts(new[] { stored[0] }, new[] { new SubscriptionEntry { Url = stored[0].Url } }, synced).Count == 0 &&
                  SubscriptionSync.Hosts(new SubscriptionEntry[0], new[] { stored[0] }, synced).Count == 1, "subscription hosts, pending over stored");
            bool subAdded = synced.SetSubscriptionRoutes(subHosts);
            string rulesText = synced.ToText();
            check(subAdded && !synced.SetSubscriptionRoutes(subHosts) && synced.ToText() == rulesText &&
                  Regex.Matches(rulesText, "(?m)^  - DOMAIN,sub\\.example\\.com,Jump " + Regex.Escape(ProfileEditor.SubscriptionMark) + "\\r?$").Count == 1 &&
                  synced.SubscriptionRoutes.SequenceEqual(subHosts) && !synced.Routes.Any(r => r.Host == "sub.example.com"), "subscription rules written once");
            // 切换内核: ExitLock's own profile carries over to the new core; another config never does
            BackupContent carried = WizardForm.Carried(new UTF8Encoding(false).GetString(ed.ToBytes()));
            check(carried != null && carried.Editor().Jumps.Count(j => j.IsProxy && !j.Dead) == before + 6, "carried over");
            check(WizardForm.Carried(composed) == null && WizardForm.Carried(File.ReadAllText(Path.Combine(testdata, "subscription.yaml"), Encoding.UTF8)) == null && WizardForm.Carried("") == null, "others not carried");

            return fails.Count == 0 ? "PASS core hosts, built-in config, subscriptions" : "FAIL " + string.Join("; ", fails);
        }

        static string LogicSelfTest()
        {
            var bad = new System.Collections.Generic.List<string>();
            int n = 0;
            Action<bool, string> check = (ok, what) => { n++; if (!ok) bad.Add(what); };
            check(Conns.IsAi("claude.ai") && Conns.IsAi("API.Anthropic.com") && Conns.IsAi("a.claudeusercontent.com.") &&
                  !Conns.IsAi("notclaude.ai") && !Conns.IsAi("anthropic.com.evil.net") && !Conns.IsAi(""), "claude domains");
            Func<string, string, Conn> conn = (host, chain) => new Conn { Host = host, Chains = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Reverse(chain.Split('>'))) };
            check(Conns.Way(conn("claude.ai", "Overseas>Res"), "Overseas") == ConnWay.Proxy, "way claude via exit");
            check(Conns.Way(conn("claude.ai", "DIRECT"), "Overseas") == ConnWay.AiOff, "way claude direct");
            check(Conns.Way(conn("claude.ai", "Other>Node"), "Overseas") == ConnWay.AiOff, "way claude other group");
            check(Conns.Way(conn("claude.ai", "Other>Node"), null) == ConnWay.Proxy, "way claude, exit group unknown");
            check(Conns.Way(conn("claude.ai", "REJECT"), "Overseas") == ConnWay.Reject, "way claude rejected");
            check(Conns.Way(conn("www.bilibili.com", "DIRECT"), "Overseas") == ConnWay.Direct, "way direct");
            check(Conns.ChainText(conn("x", "Overseas>Jump>Res")) == "Overseas → Jump → Res", "chain text");
            check(AiService.ForHost("chatgpt.com") == AiService.ChatGpt && AiService.ForHost("cdn.oaistatic.com") == AiService.ChatGpt &&
                  AiService.ForHost("api.openai.com.") == AiService.ChatGpt && AiService.ForHost("gemini.google.com") == AiService.Gemini &&
                  AiService.ForHost("aistudio.google.com") == AiService.Gemini && AiService.ForHost("www.google.com") == null &&
                  AiService.ForHost("accounts.google.com") == null && AiService.ForHost("notopenai.com") == null, "ai service hosts");
            check(AiService.ChatGpt.IsRule("DOMAIN-SUFFIX,chatgpt.com,ChatGPT") && AiService.Gemini.IsRule("domain, gemini.google.com ,X") &&
                  !AiService.Gemini.IsRule("DOMAIN-SUFFIX,google.com,X") && !AiService.Claude.IsRule("DOMAIN-SUFFIX,chatgpt.com,X") &&
                  !AiService.ChatGpt.IsRule("DOMAIN-KEYWORD,openai,X"), "ai service rules");
            check(Conns.Way(conn("gemini.google.com", "DIRECT"), "Overseas") == ConnWay.AiOff && Conns.Way(conn("chatgpt.com", "ChatGPT>Overseas>Res"), "Overseas") == ConnWay.Proxy, "way gemini / chatgpt");
            {
                var gx = new ExitState { Domestic = new ExitInfo { Ok = true, Ip = "198.51.100.23", Country = "CN" }, Overseas = new ExitInfo { Ok = true, Ip = "203.0.113.45", Country = "US" } };
                gx.Claude = new ExitInfo { Ok = true, Ip = "203.0.113.45", Country = "US" };
                gx.ChatGpt = new ExitInfo { Ok = true, Ip = "198.51.100.23", Country = "CN" };
                check(Probe.AiLeak(gx, AiService.All) == AiService.ChatGpt, "ai leak chatgpt edge");
                gx.ChatGpt = new ExitInfo { Ok = true, Ip = "203.0.113.45", Country = "US" };
                gx.Gemini = new TraceResult { Host = "gemini.google.com", ExitGroup = "Overseas", Conn = conn("gemini.google.com", "DIRECT") };
                check(Probe.AiLeak(gx, AiService.All) == AiService.Gemini, "ai leak gemini route");
                gx.Gemini.Conn = conn("gemini.google.com", "Gemini>Overseas>Res");
                check(Probe.AiLeak(gx, AiService.All) == null, "ai no leak");
            }
            check(Conns.Bytes(512) == "512 B" && Conns.Bytes(1536) == "1.5 KB" && Conns.Bytes(5L * 1048576) == "5.0 MB" && Conns.Bytes(50L * 1048576) == "50 MB", "bytes");

            // AI 闸门's decision
            var none = new System.Collections.Generic.List<string>();
            var known = new System.Collections.Generic.List<string> { "203.0.113.1" };
            check(AiGate.Decide(true, true, none, null, "203.0.113.1") == AiGate.Step.Baseline, "gate first ip is the baseline");
            check(AiGate.Decide(true, true, known, null, "203.0.113.1") == AiGate.Step.None, "gate confirmed ip");
            check(AiGate.Decide(true, true, known, null, "203.0.113.2") == AiGate.Step.Close, "gate new ip closes");
            check(AiGate.Decide(true, true, known, "203.0.113.2", "203.0.113.2") == AiGate.Step.None, "gate stays closed on the same ip");
            check(AiGate.Decide(true, true, known, "203.0.113.2", "203.0.113.3") == AiGate.Step.Close, "gate another new ip");
            check(AiGate.Decide(true, true, known, "203.0.113.2", "203.0.113.1") == AiGate.Step.Open, "gate back to a confirmed ip opens");
            check(AiGate.Decide(true, true, known, "203.0.113.2", null) == AiGate.Step.None, "gate no ip seen: unchanged");
            check(AiGate.Decide(false, true, known, "203.0.113.2", "203.0.113.2") == AiGate.Step.Open, "gate turned off opens");
            check(AiGate.Decide(true, false, known, "203.0.113.2", "203.0.113.2") == AiGate.Step.Open, "gate without its group opens");
            check(AiGate.Decide(false, true, known, null, "203.0.113.9") == AiGate.Step.None, "gate off: nothing");

            // 住宅流量: counting from the core's connections
            check(Traffic.Size(0) == "0 MB" && Traffic.Size(850L * 1024 * 1024) == "850 MB" && Traffic.Size(3355443200L) == "3.1 GB", "traffic size");
            Func<string, long, long, string[], object> c2 = (id, up, down, chains) => new System.Collections.Generic.Dictionary<string, object>
            {
                { "id", id }, { "upload", up }, { "download", down }, { "chains", chains.Cast<object>().ToArray() },
            };
            var keys = new System.Collections.Generic.Dictionary<string, string> { { "Res-A", "a:1" }, { "Res-B", "b:2" } };
            var added = new System.Collections.Generic.Dictionary<string, long>();
            Action<string, long, long> add = (k, u, d) => { long o; added.TryGetValue(k, out o); added[k] = o + u + d; };
            var last = TrafficMeter.Count(new object[] { c2("1", 100, 1000, new[] { "Res-A", "Overseas" }), c2("2", 5, 5, new[] { "DIRECT" }) }, null, keys, add);
            check(added.Count == 0, "traffic baseline adds nothing");
            last = TrafficMeter.Count(new object[] { c2("1", 150, 3000, new[] { "Res-A", "Overseas" }), c2("3", 10, 20, new[] { "Res-B", "Overseas" }), c2("2", 50, 50, new[] { "DIRECT" }) }, last, keys, add);
            long ga, gb2;
            check(added.TryGetValue("a:1", out ga) && ga == 2050 && added.TryGetValue("b:2", out gb2) && gb2 == 30 && added.Count == 2, "traffic counts the growth through residentials only");
            last = TrafficMeter.Count(new object[] { c2("3", 10, 20, new[] { "Res-B", "Overseas" }) }, last, keys, add);
            check(added["a:1"] == 2050 && added["b:2"] == 30, "traffic a closed connection adds nothing more");

            // 时区: Taipei is fine whatever the exit; Beijing time offers Taipei; else the exit's own offset is fine
            TimeSpan eight = TimeSpan.FromHours(8), minus5 = TimeSpan.FromHours(-5);
            check(TimeZoneCheck.Evaluate(TimeZoneCheck.Taipei, "Taipei", eight, -18000, "America/New_York").Kind == TimeZoneCheck.Kind.Taipei, "tz taipei with a US exit");
            check(TimeZoneCheck.Evaluate(TimeZoneCheck.Taipei, "Taipei", eight, null, null).Mark == Mark.Ok, "tz taipei with no exit");
            TimeZoneCheck.Result bj = TimeZoneCheck.Evaluate(TimeZoneCheck.Beijing, "Beijing", eight, 28800, "Asia/Shanghai");
            check(bj.Kind == TimeZoneCheck.Kind.Beijing && bj.OfferTaipei, "tz beijing offers taipei");
            check(TimeZoneCheck.Evaluate("Eastern Standard Time", "Eastern", minus5, -18000, "America/New_York").Kind == TimeZoneCheck.Kind.Matches, "tz matches the exit");
            TimeZoneCheck.Result diff = TimeZoneCheck.Evaluate("Tokyo Standard Time", "Tokyo", TimeSpan.FromHours(9), -18000, "America/New_York");
            check(diff.Kind == TimeZoneCheck.Kind.Differs && diff.OfferTaipei, "tz differs offers taipei");
            check(TimeZoneCheck.Evaluate("Tokyo Standard Time", "Tokyo", TimeSpan.FromHours(9), null, null).Kind == TimeZoneCheck.Kind.Unknown, "tz exit unknown");

            // 定位: all off is fine; Windows or any browser on offers to turn it off
            LocationCheck.Result lo = LocationCheck.Evaluate(false, false, false, 2, 2);
            check(lo.Mark == Mark.Ok && !lo.OfferFix, "location all off");
            check(LocationCheck.Evaluate(false, null, false, 0, 0).Mark == Mark.Ok, "location off, no chrome, no firefox");
            LocationCheck.Result lw = LocationCheck.Evaluate(true, false, false, 0, 0);
            check(lw.Mark == Mark.Warn && lw.OfferFix && lw.Text.Contains("Windows"), "location windows on");
            LocationCheck.Result lc = LocationCheck.Evaluate(false, true, false, 1, 1);
            check(lc.Mark == Mark.Warn && lc.Text.Contains("Chrome") && !lc.Text.Contains("Windows"), "location chrome on");
            check(LocationCheck.Evaluate(false, false, true, 0, 0).OfferFix, "location edge on");
            LocationCheck.Result lf = LocationCheck.Evaluate(false, false, false, 2, 1);
            check(lf.Mark == Mark.Warn && lf.Text.Contains("Firefox"), "location a firefox profile on");

            // 换机迁移: the file opens with its password only, and holds what was put in
            var content = new BackupContent
            {
                App = "0.9.0", Created = "2026-12-09 10:00", Profile = "proxies:\n  - name: \"中文\"\n",
                DirectApps = new System.Collections.Generic.List<string> { @"C:\Program Files\ToDesk\ToDesk.exe" },
                ConfirmedIps = new System.Collections.Generic.List<string> { "203.0.113.1", "203.0.113.2" },
            };
            byte[] sealedFile = Backup.Encrypt(Backup.Pack(content), "correct horse");
            BackupContent back2 = Backup.Unpack(Backup.Decrypt(sealedFile, "correct horse"));
            check(back2.Profile == content.Profile && back2.App == "0.9.0" &&
                  back2.DirectApps.SequenceEqual(content.DirectApps) && back2.ConfirmedIps.SequenceEqual(content.ConfirmedIps), "backup round trip");
            bool refused = false;
            try { Backup.Decrypt(sealedFile, "wrong horse"); } catch (InvalidDataException) { refused = true; }
            check(refused, "backup wrong password refused");
            refused = false;
            byte[] tampered = (byte[])sealedFile.Clone();
            tampered[tampered.Length / 2] ^= 1;
            try { Backup.Decrypt(tampered, "correct horse"); } catch (InvalidDataException) { refused = true; }
            check(refused, "backup tampering refused");
            refused = false;
            try { Backup.Decrypt(Encoding.UTF8.GetBytes("proxies: []"), "x"); } catch (InvalidDataException) { refused = true; }
            check(refused, "backup not a migration file");
            check(Encoding.UTF8.GetString(sealedFile).IndexOf("ToDesk", StringComparison.Ordinal) < 0, "backup is not readable without the password");

            // line breaking (Wrap): at every width, no line starts with closing punctuation or ends with
            // an opening bracket, Latin words stay whole, the text is all there, and no last line is one character
            string[] samples =
            {
                "无法上网且托盘程序无法打开时，双击它并在管理员确认中选择「是」。",
                "本机 DNS 由 Clash 接管（fake-ip），查询不会直接发给运营商。",
                "Newark, New Jersey · AS64500 Example Cable Communications",
                "界面语言，重新启动 ExitLock 后生效。「跟随系统」：Windows 为中文时显示中文，否则显示英文。",
                "海外出口 IP 已变为 203.0.113.88（US），确认之前 Claude 的连接被拒绝，其他网站不受影响。",
            };
            bool kinsoku = true, whole = true, words = true, widows = true;
            using (var f = new System.Drawing.Font("Microsoft YaHei UI", 9f))
                foreach (string t in samples)
                    for (int w = 60; w <= 700; w += 7)
                    {
                        System.Collections.Generic.List<string> lines = Wrap.Lines(t, f, w);
                        if (string.Concat(lines).Replace(" ", "") != t.Replace(" ", "")) whole = false;
                        Func<char, bool> latin = c => c < 128 && char.IsLetterOrDigit(c);
                        int pos = 0;
                        for (int i = 0; i < lines.Count; i++)
                        {
                            string l = lines[i];
                            if (l.Length == 0) continue;
                            if (w >= 100 && (i > 0 && "，。、；：！？）」』”’》".IndexOf(l[0]) >= 0) || w >= 100 && (i < lines.Count - 1 && "（「『“‘《".IndexOf(l[l.Length - 1]) >= 0))
                            {
                                if (kinsoku) bad.Add("wrap at " + w + ": " + string.Join(" | ", lines));
                                kinsoku = false;
                            }
                            // a line ending inside a Latin word or number (every word here fits a line of 140)
                            int at = t.IndexOf(l, pos, StringComparison.Ordinal);
                            if (at < 0) { whole = false; break; }
                            pos = at + l.Length;
                            if (i < lines.Count - 1 && pos < t.Length && w >= 140 && latin(t[pos - 1]) && latin(t[pos])) words = false;
                        }
                        if (lines.Count > 1 && w >= 120)
                        {
                            string tailLine = lines[lines.Count - 1].Trim();
                            int cjk = tailLine.Count(c => c >= 0x3400 && c <= 0x9FFF);
                            if (cjk == 1 && tailLine.All(c => (c >= 0x3400 && c <= 0x9FFF) || "，。、；：！？）」』”’》".IndexOf(c) >= 0)) widows = false;
                        }
                    }
            check(kinsoku, "wrap: no closing punctuation starts a line, no opening bracket ends one");
            check(whole, "wrap: every character kept");
            check(words, "wrap: Latin words not split");
            check(widows, "wrap: no last line of one character");

            ExitChecks(check); // Program.ExitChecks.cs
            UpdateChecks(check); // Program.UpdateChecks.cs
            return (bad.Count == 0 ? "PASS " : "FAIL ") + n + " checks" + (bad.Count > 0 ? ": " + string.Join("; ", bad) : "");
        }

        static int ConnectionsTest(string output, string address)
        {
            var sb = new StringBuilder();
            ConnSnapshot s = Conns.Snapshot();
            sb.AppendLine("exit-group=" + (s.ExitGroup ?? "(unknown)") + " error=" + (s.Error ?? "") + " count=" + s.List.Count);
            foreach (IGrouping<string, Conn> g in s.List.GroupBy(c => c.Process).OrderByDescending(g => g.Count()))
                sb.AppendLine("app " + (g.Key.Length > 0 ? g.Key : "?") + " n=" + g.Count() + " ways=" +
                              string.Join(",", g.Select(c => Conns.Way(c, s.ExitGroup).ToString()).Distinct().OrderBy(x => x)));
            foreach (Conn c in s.List.Where(c => Conns.Way(c, s.ExitGroup) == ConnWay.AiOff))
                sb.AppendLine("ai-off " + c.Process + " " + c.Target + ":" + c.Port + " rule=" + Conns.RuleText(c) + " chain=" + Conns.ChainText(c));
            sb.AppendLine("ai-ok=" + s.List.Count(c => Conns.IsAi(c.Host) && Conns.Way(c, s.ExitGroup) == ConnWay.Proxy));
            foreach (Conn c in s.List.Where(c => c.Process.Length == 0))
                sb.AppendLine("unknown inbound=" + c.Inbound + " src=" + c.SourceIp + " net=" + c.Network + " to=" + c.Target + ":" + c.Port);
            foreach (Conn c in s.List.Where(c => Conns.IsAi(c.Host)))
                sb.AppendLine("ai " + c.Host + ":" + c.Port + " inbound=" + c.Inbound + " src-port=" + c.SourcePort + " net=" + c.Network);
            int rc = s.Error == null ? 0 : 1;
            if (!string.IsNullOrEmpty(address))
            {
                TraceResult t = Conns.Trace(address);
                sb.AppendLine("trace " + t.Host + ":" + t.Port + " error=" + (t.Error ?? "") +
                              (t.Conn != null ? " rule=" + Conns.RuleText(t.Conn) + " chain=" + Conns.ChainText(t.Conn) + " way=" + Conns.Way(t.Conn, t.ExitGroup) + " inbound=" + t.Conn.Inbound : ""));
                if (t.Conn == null) rc = 1;
            }
            File.WriteAllText(output, sb.ToString(), new UTF8Encoding(false));
            return rc;
        }

        static int UpdateSelfTest(string outDir)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                Release r = Updater.Latest();
                sb.AppendLine("tag=" + r.Tag + " version=" + r.Version + " newer=" + Updater.IsNewer(r));
                sb.AppendLine("zip=" + r.ZipName + " size=" + r.ZipSize + " sha256=" + (r.Sha256 ?? "(none)"));
                sb.AppendLine("summary:\n" + Updater.Summary(r));
                string why = Updater.CannotReplace();
                sb.AppendLine("cannotReplace=" + (why ?? "null"));
                string folder = Updater.Download(r, (got, total) => { }, () => false);
                sb.AppendLine("unpacked=" + folder);
                if (why == null) Updater.Apply(folder, r, "--preview-glyphs \"" + Path.Combine(outDir, "started.png") + "\"");
                sb.AppendLine("applied=" + (why == null));
                File.WriteAllText(Path.Combine(outDir, "selftest.txt"), sb.ToString(), new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(outDir, "selftest.txt"), sb + "\nERROR " + e, new System.Text.UTF8Encoding(false));
                return 1;
            }
        }

        static void Crash(Exception e)
        {
            App.Log("crash: " + e);
            try
            {
                Dialog.Show((e == null ? L.T("未知错误", "Unknown error") : e.Message) + L.T("\n\n详情记录于 ", "\n\nDetails are in ") + App.LogPath +
                                L.T("\n断网保护本身不受影响（它由系统计划任务维持）。", "\nProtection itself is not affected (a system task keeps it in place)."),
                    L.T("ExitLock · 程序出错", "ExitLock · Something went wrong"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
