using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ClashGuard
{
    /// <summary>
    /// Each residential's plan as the user entered it in 管理节点: when the service runs out (a tray
    /// reminder from 3 days before), and how much traffic it includes (a reminder at 80% and 100% of
    /// the use counted since the quota was entered; see <see cref="Traffic"/>). Kept in the data folder
    /// by host:port:user (a replaced residential is another key: nothing carries over); the profile is
    /// not touched. No passwords.
    /// </summary>
    static class Expiry
    {
        public const int RemindDays = 3;
        public static readonly int[] QuotaLevels = { 80, 100 };

        public static string FilePath { get { return Path.Combine(Paths.DataDir, "residential-expiry.txt"); } }

        /// <summary>Previews: these dates instead of the file's (key -> date).</summary>
        public static Dictionary<string, DateTime> Preview;
        /// <summary>Previews: these quotas instead of the file's (key -> GB, counted since).</summary>
        public static Dictionary<string, Tuple<double, DateTime>> PreviewQuota;

        sealed class Item
        {
            public string Key = "", Name = "";
            public DateTime? Date;
            public DateTime Noticed;      // the day the tray last reminded of the date (MinValue: never)
            public double QuotaGb;        // 0: none
            public DateTime QuotaSince;   // the day the quota was entered: use is counted from then
            public int QuotaNoticed;      // the highest of QuotaLevels reminded of (0: none)
        }

        static readonly object Lock = new object();

        public static string Key(ExitEntry x)
        {
            return (x.Host + ":" + x.Port.ToString(CultureInfo.InvariantCulture) + ":" + x.User).ToLowerInvariant();
        }

        static DateTime? Day(string s)
        {
            DateTime d;
            return DateTime.TryParseExact(s ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ? d : (DateTime?)null;
        }

        static string Day(DateTime? d)
        {
            return d.HasValue && d.Value != DateTime.MinValue ? d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
        }

        // key \t name \t date \t noticed \t quota GB \t quota since \t quota level reminded
        static List<Item> Load()
        {
            try
            {
                if (File.Exists(FilePath)) return Parse(File.ReadAllLines(FilePath, Encoding.UTF8));
            }
            catch (Exception e) { App.Log("expiry read: " + e.Message); }
            return new List<Item>();
        }

        static List<Item> Parse(IEnumerable<string> lines)
        {
            var list = new List<Item>();
            {
                foreach (string raw in lines)
                {
                    string line = raw.TrimEnd('\r');
                    string[] f = line.Split('\t');
                    if (f.Length < 3 || f[0].Length == 0) continue;
                    var i = new Item { Key = f[0], Name = f[1], Date = Day(f[2]) };
                    i.Noticed = (f.Length > 3 ? Day(f[3]) : null) ?? DateTime.MinValue;
                    double q;
                    if (f.Length > 5 && double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out q) && q > 0 && Day(f[5]).HasValue)
                    {
                        i.QuotaGb = q;
                        i.QuotaSince = Day(f[5]).Value;
                        int n;
                        if (f.Length > 6 && int.TryParse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) i.QuotaNoticed = n;
                    }
                    if (!i.Date.HasValue && i.QuotaGb <= 0) continue;
                    list.Add(i);
                }
            }
            return list;
        }

        static void Save(List<Item> list)
        {
            File.WriteAllLines(FilePath, list.Where(i => i.Date.HasValue || i.QuotaGb > 0).Select(i =>
                i.Key + "\t" + i.Name.Replace("\t", " ") + "\t" + Day(i.Date) + "\t" + Day(i.Noticed) + "\t" +
                (i.QuotaGb > 0 ? i.QuotaGb.ToString("0.###", CultureInfo.InvariantCulture) + "\t" + Day(i.QuotaSince) + "\t" + i.QuotaNoticed.ToString(CultureInfo.InvariantCulture) : "\t\t")).ToArray(),
                new UTF8Encoding(false));
        }

        /// <summary>The whole file as text, for the migration backup ("" when there is none).</summary>
        public static string ExportText()
        {
            lock (Lock)
            {
                try { return File.Exists(FilePath) ? File.ReadAllText(FilePath, Encoding.UTF8) : ""; }
                catch (Exception e) { App.Log("expiry export: " + e.Message); return ""; }
            }
        }

        /// <summary>Takes in a backup's file: its entries replace this PC's for the same residentials.</summary>
        public static void ImportText(string text)
        {
            if (string.IsNullOrEmpty(text) || Preview != null) return;
            lock (Lock)
            {
                List<Item> theirs = Parse(text.Split('\n'));
                var keys = new HashSet<string>(theirs.Select(i => i.Key));
                Save(Load().Where(i => !keys.Contains(i.Key)).Concat(theirs).ToList());
            }
        }

        /// <summary>The date entered for <paramref name="x"/>, or null.</summary>
        public static DateTime? Get(ExitEntry x)
        {
            string key = Key(x);
            if (Preview != null) { DateTime p; return Preview.TryGetValue(key, out p) ? p : (DateTime?)null; }
            lock (Lock)
            {
                Item i = Load().FirstOrDefault(e => e.Key == key);
                return i == null ? null : i.Date;
            }
        }

        /// <summary>Records (or with null forgets) <paramref name="x"/>'s date. Throws when the file cannot be written.</summary>
        public static void Set(ExitEntry x, DateTime? date)
        {
            string key = Key(x);
            if (Preview != null) { if (date.HasValue) Preview[key] = date.Value; else Preview.Remove(key); return; }
            lock (Lock)
            {
                List<Item> list = Load();
                Item i = list.FirstOrDefault(e => e.Key == key);
                if (i == null) list.Add(i = new Item { Key = key });
                i.Name = x.Name;
                i.Date = date.HasValue ? date.Value.Date : (DateTime?)null;
                i.Noticed = DateTime.MinValue;
                Save(list);
            }
        }

        /// <summary>The quota entered for <paramref name="x"/> in GB, or null; <paramref name="since"/>: the day use is counted from.</summary>
        public static double? Quota(ExitEntry x, out DateTime since)
        {
            string key = Key(x);
            since = DateTime.MinValue;
            if (PreviewQuota != null)
            {
                Tuple<double, DateTime> p;
                if (!PreviewQuota.TryGetValue(key, out p)) return null;
                since = p.Item2;
                return p.Item1;
            }
            lock (Lock)
            {
                Item i = Load().FirstOrDefault(e => e.Key == key);
                if (i == null || i.QuotaGb <= 0) return null;
                since = i.QuotaSince;
                return i.QuotaGb;
            }
        }

        /// <summary>
        /// Records (or with null forgets) <paramref name="x"/>'s quota; use is counted from today
        /// (entering it again after a top-up starts the count again). Throws when the file cannot be written.
        /// </summary>
        public static void SetQuota(ExitEntry x, double? gb)
        {
            string key = Key(x);
            if (PreviewQuota != null) { if (gb.HasValue) PreviewQuota[key] = Tuple.Create(gb.Value, DateTime.Today); else PreviewQuota.Remove(key); return; }
            lock (Lock)
            {
                List<Item> list = Load();
                Item i = list.FirstOrDefault(e => e.Key == key);
                if (i == null) list.Add(i = new Item { Key = key });
                i.Name = x.Name;
                i.QuotaGb = gb.HasValue ? gb.Value : 0;
                i.QuotaSince = DateTime.Today;
                i.QuotaNoticed = 0;
                Save(list);
            }
        }

        /// <summary>"50", "50 GB", "50G", "1.5 TB", "800 MB"; "" for none. False when it is none of these.</summary>
        public static bool TryParseQuota(string text, out double? gb)
        {
            gb = null;
            string t = (text ?? "").Trim();
            if (t.Length == 0) return true;
            Match m = Regex.Match(t, @"^(\d+(?:\.\d+)?)\s*(gb|g|tb|t|mb|m)?$", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            string u = m.Groups[2].Value.ToLowerInvariant();
            if (u.StartsWith("t", StringComparison.Ordinal)) v *= 1024;
            else if (u.StartsWith("m", StringComparison.Ordinal)) v /= 1024;
            if (v <= 0 || v > 1024 * 1024) return false;
            gb = v;
            return true;
        }

        /// <summary>"50 GB", "1.5 GB", "0.5 GB".</summary>
        public static string QuotaText(double gb)
        {
            return gb.ToString(gb >= 10 ? "0" : "0.#", CultureInfo.InvariantCulture) + " GB";
        }

        /// <summary>
        /// "2027-01-15", "2027/1/15", "1-15" or "1/15" (the next such day), "30" or "30天" (days from today);
        /// "" for none. False when it is none of these.
        /// </summary>
        public static bool TryParse(string text, out DateTime? date)
        {
            date = null;
            string t = (text ?? "").Trim();
            if (t.Length == 0) return true;
            DateTime today = DateTime.Today, d;
            Match m = Regex.Match(t, @"^(\d{1,4})\s*(天|days?|d)?$", RegexOptions.IgnoreCase);
            if (m.Success && (m.Groups[2].Success || m.Groups[1].Value.Length <= 3))
            {
                int n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (n < 0 || n > 3650) return false;
                date = today.AddDays(n);
                return true;
            }
            m = Regex.Match(t, @"^(\d{4})[-/.年](\d{1,2})[-/.月](\d{1,2})日?$");
            if (m.Success)
            {
                if (!DateTime.TryParseExact(m.Groups[1].Value + "-" + m.Groups[2].Value.PadLeft(2, '0') + "-" + m.Groups[3].Value.PadLeft(2, '0'),
                    "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return false;
                date = d;
                return true;
            }
            m = Regex.Match(t, @"^(\d{1,2})[-/.月](\d{1,2})日?$");
            if (m.Success)
            {
                int mo = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), day = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                for (int y = today.Year; y <= today.Year + 1; y++)
                {
                    if (mo < 1 || mo > 12 || day < 1 || day > DateTime.DaysInMonth(y, mo)) continue;
                    d = new DateTime(y, mo, day);
                    if (d >= today) { date = d; return true; }
                }
                return false;
            }
            return false;
        }

        /// <summary>"2027-01-15 到期" / "3 天后到期" / "今天到期" / "已于 01-15 到期", for the residential's row.</summary>
        public static string Describe(DateTime date)
        {
            int left = (date.Date - DateTime.Today).Days;
            if (left < 0) return L.T("已于 " + date.ToString("yyyy-MM-dd") + " 到期", "Expired on " + date.ToString("yyyy-MM-dd"));
            if (left == 0) return L.T("今天到期", "Expires today");
            if (left <= RemindDays) return L.T(left + " 天后到期（" + date.ToString("MM-dd") + "）", "Expires in " + L.N("", left, "day", "days") + " (" + date.ToString("MM-dd") + ")");
            return L.T(date.ToString("yyyy-MM-dd") + " 到期", "Expires " + date.ToString("yyyy-MM-dd"));
        }

        /// <summary>A due reminder: one of <paramref name="exits"/> runs out within 3 days (or did in the last 3), not yet reminded today.</summary>
        public sealed class Due
        {
            public string Name = "";
            public DateTime Date;
            public int Left;
        }

        /// <summary>The reminders due today for the residentials in <paramref name="exits"/>, each marked as given.</summary>
        public static List<Due> TakeDue(IEnumerable<ExitEntry> exits)
        {
            var due = new List<Due>();
            if (Preview != null) return due;
            DateTime today = DateTime.Today;
            lock (Lock)
            {
                List<Item> list = Load();
                bool changed = false;
                foreach (ExitEntry x in exits)
                {
                    Item i = list.FirstOrDefault(e => e.Key == Key(x));
                    if (i == null || !i.Date.HasValue || i.Noticed == today) continue;
                    int left = (i.Date.Value - today).Days;
                    if (left > RemindDays || left < -RemindDays) continue;
                    due.Add(new Due { Name = x.Name, Date = i.Date.Value, Left = left });
                    i.Noticed = today;
                    changed = true;
                }
                if (changed)
                {
                    try { Save(list); }
                    catch (Exception e) { App.Log("expiry write: " + e.Message); }
                }
            }
            return due;
        }

        public static string DueText(Due d)
        {
            if (d.Left < 0) return L.T("住宅「" + d.Name + "」已于 " + d.Date.ToString("MM-dd") + " 到期。", "The residential \"" + d.Name + "\" expired on " + d.Date.ToString("MM-dd") + ".");
            if (d.Left == 0) return L.T("住宅「" + d.Name + "」今天到期。", "The residential \"" + d.Name + "\" expires today.");
            return L.T("住宅「" + d.Name + "」将于 " + d.Date.ToString("MM-dd") + " 到期，剩 " + d.Left + " 天。", "The residential \"" + d.Name + "\" expires on " + d.Date.ToString("MM-dd") + ", in " + L.N("", d.Left, "day", "days") + ".");
        }

        /// <summary>A quota reminder: a residential's use since its quota was entered passed 80% or 100% of it.</summary>
        public sealed class QuotaDue
        {
            public string Name = "";
            public long Used;
            public double QuotaGb;
            public int Level;
        }

        /// <summary>
        /// The quota reminders due for <paramref name="exits"/> (each level once), marked as given.
        /// <paramref name="usedSince"/>: bytes through a residential key since a day.
        /// </summary>
        public static List<QuotaDue> TakeQuotaDue(IEnumerable<ExitEntry> exits, Func<string, DateTime, long> usedSince)
        {
            var due = new List<QuotaDue>();
            if (PreviewQuota != null) return due;
            lock (Lock)
            {
                List<Item> list = Load();
                bool changed = false;
                foreach (ExitEntry x in exits)
                {
                    Item i = list.FirstOrDefault(e => e.Key == Key(x));
                    if (i == null || i.QuotaGb <= 0) continue;
                    long used = usedSince(i.Key, i.QuotaSince);
                    int level = QuotaLevel(used, i.QuotaGb);
                    if (level <= i.QuotaNoticed) continue;
                    due.Add(new QuotaDue { Name = x.Name, Used = used, QuotaGb = i.QuotaGb, Level = level });
                    i.QuotaNoticed = level;
                    changed = true;
                }
                if (changed)
                {
                    try { Save(list); }
                    catch (Exception e) { App.Log("expiry write: " + e.Message); }
                }
            }
            return due;
        }

        /// <summary>The highest of <see cref="QuotaLevels"/> that <paramref name="used"/> bytes reach, or 0.</summary>
        public static int QuotaLevel(long used, double quotaGb)
        {
            if (quotaGb <= 0) return 0;
            double pct = used * 100.0 / (quotaGb * 1024 * 1024 * 1024);
            int level = 0;
            foreach (int l in QuotaLevels) if (pct >= l) level = l;
            return level;
        }

        public static string QuotaDueText(QuotaDue d)
        {
            string use = Traffic.Size(d.Used) + " / " + QuotaText(d.QuotaGb);
            return d.Level >= 100
                ? L.T("住宅「" + d.Name + "」的流量已用完（" + use + "）。", "The residential \"" + d.Name + "\" has used up its traffic (" + use + ").")
                : L.T("住宅「" + d.Name + "」的流量已用 " + d.Level + "%（" + use + "）。", "The residential \"" + d.Name + "\" has used " + d.Level + "% of its traffic (" + use + ").");
        }
    }
}
