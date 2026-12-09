using System;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace ClashGuard
{
    /// <summary>
    /// 时区: web pages read the Windows time zone (Intl in the browser), and Beijing time names
    /// Asia/Shanghai, a mainland China place that does not fit an overseas exit. Taipei time is the
    /// same clock (UTC+8) under another name, so it counts as fine whatever the exit; so does a zone
    /// with the exit's own UTC offset (ip-api.com's). The fix offered is Taipei: nothing on screen changes.
    /// </summary>
    static class TimeZoneCheck
    {
        public const string Taipei = "Taipei Standard Time";
        public const string Beijing = "China Standard Time";

        /// <summary>Previews: this zone instead of the PC's.</summary>
        public static string PreviewId;
        /// <summary>Previews: whether Windows sets the zone by itself.</summary>
        public static bool? PreviewAuto;

        public enum Kind { Unknown, Taipei, Matches, Beijing, Differs }

        public sealed class Result
        {
            public Kind Kind;
            public Mark Mark;
            public string Text = "";
            public bool OfferTaipei;
        }

        static string Utc(TimeSpan off)
        {
            return "UTC" + (off < TimeSpan.Zero ? "-" : "+") + off.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>The rule, on given values (tested): <paramref name="exitOffsetSec"/> null when the exit's place is not known.</summary>
        public static Result Evaluate(string zoneId, string zoneName, TimeSpan localOffset, int? exitOffsetSec, string exitZone)
        {
            var r = new Result();
            if (zoneId == Taipei)
            {
                r.Kind = Kind.Taipei; r.Mark = Mark.Ok;
                r.Text = L.T("台北时区（UTC+08:00）\n与北京时间相同，网页读到的时区为 Asia/Taipei", "Taipei time (UTC+08:00)\nThe same clock as Beijing; pages read the zone as Asia/Taipei");
                return r;
            }
            if (zoneId == Beijing)
            {
                r.Kind = Kind.Beijing; r.Mark = Mark.Warn; r.OfferTaipei = true;
                r.Text = L.T("北京时间：网页读到的时区为 Asia/Shanghai（中国大陆）\n建议改为台北时区，时间显示不变", "Beijing time: pages read the zone as Asia/Shanghai (mainland China)\nTaipei time is suggested; the clock stays the same");
                return r;
            }
            if (exitOffsetSec.HasValue)
            {
                TimeSpan exit = TimeSpan.FromSeconds(exitOffsetSec.Value);
                string where = string.IsNullOrEmpty(exitZone) ? Utc(exit) : exitZone + L.T("，", ", ") + Utc(exit);
                if (exit == localOffset)
                {
                    r.Kind = Kind.Matches; r.Mark = Mark.Ok;
                    r.Text = L.T("与出口所在地一致（", "Matches the exit's place (") + Utc(localOffset) + L.T("）\n", ")\n") + zoneName;
                    return r;
                }
                r.Kind = Kind.Differs; r.Mark = Mark.Warn; r.OfferTaipei = true;
                r.Text = L.T("系统时区（", "The system zone (") + Utc(localOffset) + L.T("）与出口所在地（", ") differs from the exit's place (") + where + L.T("）不一致\n建议改为台北时区（与北京时间相同）", ")\nTaipei time (the same clock as Beijing) is suggested");
                return r;
            }
            r.Kind = Kind.Unknown; r.Mark = Mark.Info;
            r.Text = Utc(localOffset) + L.T("（出口所在地暂未查询到）\n", " (the exit's place is not known yet)\n") + zoneName;
            return r;
        }

        /// <summary>This PC's zone against the exit (<paramref name="exit"/> may be null).</summary>
        public static Result Now(IpType exit)
        {
            string id = PreviewId;
            string name;
            TimeSpan off;
            if (id != null)
            {
                TimeZoneInfo z = null;
                try { z = TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
                name = z != null ? z.DisplayName : id;
                off = z != null ? z.GetUtcOffset(DateTime.UtcNow) : TimeSpan.FromHours(8);
            }
            else
            {
                TimeZoneInfo z = TimeZoneInfo.Local;
                id = z.Id;
                name = z.DisplayName;
                off = z.GetUtcOffset(DateTime.Now);
            }
            bool known = exit != null && exit.Ok && exit.Offset.HasValue;
            return Evaluate(id, name, off, known ? exit.Offset : null, known ? exit.TimeZone : null);
        }

        /// <summary>Windows sets the zone by itself from the location (自动设置时区): it may put Beijing back.</summary>
        public static bool AutoZone()
        {
            if (PreviewAuto.HasValue) return PreviewAuto.Value;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\tzautoupdate"))
                {
                    object v = k == null ? null : k.GetValue("Start");
                    return v is int && (int)v == 3;
                }
            }
            catch { return false; }
        }

        /// <summary>Sets Windows to Taipei time (tzutil; a standard account may). Returns an error, or null.</summary>
        public static string SetTaipei()
        {
            try
            {
                var psi = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\tzutil.exe"), "/s \"" + Taipei + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using (Process p = Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(15000)) return L.T("tzutil 无响应", "tzutil did not answer");
                    if (p.ExitCode != 0) return "tzutil " + p.ExitCode + (err.Trim().Length > 0 ? L.T("：", ": ") + err.Trim() : "");
                }
                TimeZoneInfo.ClearCachedData();
                App.Log("time zone set to " + Taipei);
                return TimeZoneInfo.Local.Id == Taipei ? null : L.T("设置后时区仍为 ", "The zone is still ") + TimeZoneInfo.Local.Id;
            }
            catch (Exception e) { return e.Message; }
        }
    }
}
