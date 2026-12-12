using System;
using System.IO;
using System.Linq;
using System.Text;

namespace ExitLock
{
    static partial class Program
    {
        /// <summary>
        /// Part of --logic-selftest: update.log's result lines (rolled back included) and the order of
        /// the steps in apply.ps1 (backup, copy, start check, restore).
        /// </summary>
        static void UpdateChecks(Action<bool, string> check)
        {
            const string t = "2026-12-12 10:00:0";
            Func<string[], bool, Updater.UpdateResult> parse = (l, fresh) => Updater.ParseResult(l, fresh);

            Updater.UpdateResult r = parse(new[]
            {
                t + "0 update 0.13.1 -> v0.13.2: waiting for ExitLock to exit",
                t + "1 update 0.13.1 -> v0.13.2: backed up v0.13.1 to C:\\Users\\x\\AppData\\Roaming\\ExitLock\\update-backup\\v0.13.1",
                t + "2 update 0.13.1 -> v0.13.2: OK (robocopy 1)",
                t + "3 update 0.13.1 -> v0.13.2: ROLLED BACK to v0.13.1 (exited with code -532462766 within 20 s)",
            }, false);
            check(r != null && r.RolledBack && r.RolledBackTo == "v0.13.1" && !r.Ok && !r.Done && r.From == "0.13.1" && r.To == "v0.13.2" &&
                  r.Detail == "exited with code -532462766 within 20 s", "update result: rolled back after the start check");
            check(r != null && r.Title.Contains("v0.13.1") && r.Text.Contains("v0.13.1") && r.Text.Contains("-532462766"), "update result: rolled back title and text name the old version");

            r = parse(new[] { t + "2 update 0.13.1 -> v0.13.2: ROLLED BACK to v0.13.1 (robocopy 8)" }, false);
            check(r != null && r.RolledBack && r.Detail == "robocopy 8" && r.Text.Contains("robocopy 8"), "update result: rolled back after a failed copy");

            // the new version started, reported OK ("result seen by"), then quit: the rollback after it counts
            r = parse(new[]
            {
                t + "2 update 0.13.1 -> v0.13.2: OK (robocopy 1)",
                t + "4 result seen by 0.13.2",
                t + "5 update 0.13.1 -> v0.13.2: ROLLED BACK to v0.13.1 (exited with code 1 within 20 s)",
            }, false);
            check(r != null && r.RolledBack, "update result: a rollback after the new version's seen mark");

            r = parse(new[] { t + "2 update 0.13.1 -> v0.13.2: OK (robocopy 1)" }, false);
            check(r != null && r.Ok && !r.RolledBack && r.RolledBackTo == "" && r.Detail == "robocopy 1", "update result: ok");

            r = parse(new[] { t + "3 update 0.13.1 -> v0.13.2: FAILED (exited with code 3 within 20 s; restoring v0.13.1 failed: robocopy 8)" }, false);
            check(r != null && !r.Ok && !r.RolledBack && r.Detail.Contains("; restoring "), "update result: rollback that could not copy back");

            r = parse(new[] { t + "1 update 0.13.1 -> v0.13.2: FAILED (backup robocopy 16; nothing was copied)" }, false);
            check(r != null && !r.Ok && !r.RolledBack && r.Detail.StartsWith("backup "), "update result: backup failed");

            check(parse(new[] { t + "3 update 0.13.1 -> v0.13.2: ROLLED BACK to v0.13.1 (robocopy 8)", t + "4 result seen by 0.13.1" }, false) == null,
                "update result: reported once");
            check(parse(new[] { t + "1 update 0.13.1 -> v0.13.2: backed up v0.13.1 to D:\\x" }, false) == null, "update result: the backup line is no result");
            check(parse(new[] { t + "1 updated 0.9.0 -> v0.9.1 (robocopy 1)" }, false) == null &&
                  (parse(new[] { t + "1 updated 0.9.0 -> v0.9.1 (robocopy 1)" }, true)?.Ok ?? false), "update result: an earlier version's line only when fresh");

            // apply.ps1: backup, then the copy, the start check and the restore, in that order
            string s = Updater.ApplyScript(@"C:\Temp\ExitLock-update\v0.13.2\ExitLock", @"D:\ExitLock", @"C:\Users\x\AppData\Roaming\ExitLock",
                "0.13.1", "v0.13.2", 1234, "--preview-glyphs \"C:\\o\\started.png\"");
            int clear = s.IndexOf("Remove-Item -LiteralPath $bakRoot -Recurse", StringComparison.Ordinal);
            int backup = s.IndexOf("& robocopy.exe $dst $bak /E /XD (Join-Path $dst 'data') $bakRoot", StringComparison.Ordinal);
            int copy = s.IndexOf("& robocopy.exe $src $dst /E", StringComparison.Ordinal);
            int wait = s.IndexOf(".WaitForExit(" + Updater.StartGraceSeconds * 1000 + ")", StringComparison.Ordinal);
            int restore = s.IndexOf("& robocopy.exe $bak $dst /E", StringComparison.Ordinal);
            int rolled = s.IndexOf("': ROLLED BACK to ' + $old", StringComparison.Ordinal);
            check(s.IndexOf("Wait-Process -Id 1234", StringComparison.Ordinal) < clear && clear < backup && backup < copy && copy < wait && wait < restore && restore < rolled &&
                  s.IndexOf("Wait-Process", StringComparison.Ordinal) > 0, "apply.ps1: wait, backup, copy, start check, restore in order");
            check(s.Contains("$bakRoot = 'C:\\Users\\x\\AppData\\Roaming\\ExitLock\\update-backup'") && s.Contains("$old = 'v0.13.1'") &&
                  s.Contains("$log = 'C:\\Users\\x\\AppData\\Roaming\\ExitLock\\update.log'"), "apply.ps1: backup folder, old version and log");
            check(s.Split(new[] { "-ArgumentList '--preview-glyphs \"C:\\o\\started.png\"'" }, StringSplitOptions.None).Length == 3, "apply.ps1: both starts pass the start arguments");
            check(s.All(c => c < 128), "apply.ps1 is ASCII");
            check(!Updater.ApplyScript("a", "b", "c", "1.0.0", "v1.0.1", 1, null).Contains("-ArgumentList"), "apply.ps1: no start arguments");
        }

        /// <summary>--apply-script &lt;out.ps1&gt; &lt;src&gt; &lt;dst&gt; &lt;dataDir&gt; &lt;from&gt; &lt;tag&gt; &lt;pid&gt; [startArgs]: writes the update's apply.ps1.</summary>
        static int ApplyScriptTest(string[] a)
        {
            int pid;
            if (!int.TryParse(a[7], out pid)) return 2;
            string text = Updater.ApplyScript(a[2], a[3], a[4], a[5], a[6], pid, a.Length >= 9 ? a[8] : null);
            File.WriteAllText(a[1], text, new UTF8Encoding(true));
            return 0;
        }

        /// <summary>--update-result &lt;update.log&gt; &lt;out&gt;: what the next start would report about the last update.</summary>
        static int UpdateResultTest(string log, string output)
        {
            Updater.UpdateResult r = Updater.ParseResult(File.ReadAllLines(log), false);
            string text = r == null ? "none" :
                "ok=" + r.Ok + " rolledBack=" + r.RolledBack + " to=" + r.RolledBackTo + " from=" + r.From + " target=" + r.To +
                " detail=" + r.Detail + " named=" + (r.Title.Contains(r.RolledBackTo) && r.Text.Contains(r.RolledBackTo));
            File.WriteAllText(output, text, new UTF8Encoding(false));
            return r == null ? 1 : 0;
        }
    }
}
