using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace ClashGuard
{
    /// <summary>One day of the exit checks: how many, how many failed, how long the good ones took.</summary>
    sealed class QualityDay
    {
        public DateTime Day;
        public int Checks, Fails;
        public int Median, P90; // ms of the checks that worked; 0 when none did

        public bool Any { get { return Checks > 0; } }
        public double Availability { get { return Checks == 0 ? 0 : (Checks - Fails) * 100.0 / Checks; } }
    }

    /// <summary>
    /// 出口质量: every exit check made while protection is on (once a minute: an https request to an
    /// overseas site through the jump and the residential) goes into exit-quality.log in the data
    /// folder, whether it worked and how long it took. 记录 shows 30 days of it. No IPs.
    /// </summary>
    static class Quality
    {
        public static string LogPath { get { return Path.Combine(Paths.DataDir, "exit-quality.log"); } }

        /// <summary>Previews: these days instead of this machine's log (oldest first, 30 of them).</summary>
        public static QualityDay[] Preview;

        static readonly object Lock = new object();
        static string _key;
        static Dictionary<DateTime, QualityDay> _days;

        public static void Record(DateTime t, bool ok, int ms)
        {
            if (Preview != null) return;
            try
            {
                lock (Lock)
                {
                    string line = t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\t" + (ok ? "1" : "0") + "\t" + (ok ? Math.Max(1, ms) : 0) + "\r\n";
                    File.AppendAllText(LogPath, line, new UTF8Encoding(false));
                    // about two months of checks once a minute; keep the last 31 days
                    var fi = new FileInfo(LogPath);
                    if (fi.Length > 3 * 1024 * 1024)
                    {
                        string cut = DateTime.Today.AddDays(-31).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        string[] keep = File.ReadAllLines(LogPath, Encoding.UTF8).Where(x => string.CompareOrdinal(x, cut) >= 0).ToArray();
                        File.WriteAllLines(LogPath, keep, new UTF8Encoding(false));
                    }
                }
            }
            catch (Exception e) { App.Log("quality log: " + e.Message); }
        }

        /// <summary>The <paramref name="n"/> days up to today, oldest first (a day without checks has Checks 0).</summary>
        public static QualityDay[] Days(int n)
        {
            DateTime today = DateTime.Today;
            if (Preview != null) return Preview;
            Dictionary<DateTime, QualityDay> all = Read();
            var list = new QualityDay[n];
            for (int i = 0; i < n; i++)
            {
                DateTime d = today.AddDays(i - (n - 1));
                QualityDay q;
                list[i] = all != null && all.TryGetValue(d, out q) ? q : new QualityDay { Day = d };
            }
            return list;
        }

        static Dictionary<DateTime, QualityDay> Read()
        {
            try
            {
                var fi = new FileInfo(LogPath);
                if (!fi.Exists) return null;
                string key = fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
                lock (Lock) if (key == _key && _days != null) return _days;
                var ms = new Dictionary<DateTime, List<int>>();
                var days = new Dictionary<DateTime, QualityDay>();
                using (var r = new StreamReader(new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        string[] f = line.Split('\t');
                        DateTime t;
                        int v;
                        if (f.Length < 3 || !DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ||
                            !int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) continue;
                        QualityDay q;
                        if (!days.TryGetValue(t.Date, out q)) { days[t.Date] = q = new QualityDay { Day = t.Date }; ms[t.Date] = new List<int>(); }
                        q.Checks++;
                        if (f[1] == "1") ms[t.Date].Add(v);
                        else q.Fails++;
                    }
                }
                foreach (KeyValuePair<DateTime, List<int>> p in ms)
                {
                    List<int> l = p.Value;
                    if (l.Count == 0) continue;
                    l.Sort();
                    days[p.Key].Median = l[(l.Count - 1) / 2];
                    days[p.Key].P90 = l[Math.Min(l.Count - 1, (int)Math.Ceiling(l.Count * 0.9) - 1)];
                }
                lock (Lock)
                {
                    _key = key;
                    _days = days;
                }
                return days;
            }
            catch (Exception e)
            {
                App.Log("quality read: " + e.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// 出口质量 on 记录: the median time of each day's exit checks, and how many failed.
    /// </summary>
    sealed class QualityView : DayBars
    {
        QualityDay[] _days = new QualityDay[0];
        DateTime[] _dates = new DateTime[0];

        public QualityView(int width) : base(width) { RefreshDays(); }

        protected override void Load()
        {
            _days = Quality.Days(Days);
            _dates = _days.Select(d => d.Day).ToArray();
        }

        protected override int Rows { get { return 2; } }
        protected override DateTime[] Dates { get { return _dates; } }
        protected override bool HasData(int day) { return _days[day].Any; }
        protected override string RowTitle(int row) { return row == 0 ? L.T("每日中位延迟", "Median latency per day") : L.T("每日检查失败次数", "Failed checks per day"); }
        protected override double Value(int row, int day) { return row == 0 ? _days[day].Median : _days[day].Fails; }
        protected override string ValueLabel(int row, double v) { return row == 0 ? (int)v + " ms" : ((int)v).ToString(CultureInfo.InvariantCulture); }
        protected override string EmptyText { get { return L.T("暂无数据：断网保护开启时，每分钟记录一次。", "No data yet: one check a minute is recorded while protection is on."); } }

        protected override string RowSummary(int row)
        {
            QualityDay[] any = _days.Where(d => d.Any).ToArray();
            if (any.Length == 0) return "";
            if (row == 0)
            {
                int[] med = any.Where(d => d.Median > 0).Select(d => d.Median).OrderBy(x => x).ToArray();
                return med.Length == 0 ? "" : L.T("30 天中位数 ", "30-day median ") + med[(med.Length - 1) / 2] + " ms";
            }
            int checks = any.Sum(d => d.Checks), fails = any.Sum(d => d.Fails);
            return L.T("30 天可用率 ", "30-day availability ") + Percent((checks - fails) * 100.0 / checks);
        }

        protected override string Tip(int day)
        {
            QualityDay d = _days[day];
            if (!d.Any) return L.T("无记录：断网保护未开启，或 ClashGuard 未运行", "No record: protection was off, or ClashGuard was not running");
            return (d.Median > 0 ? L.T("中位延迟 " + d.Median + " ms，90% 的检查在 " + d.P90 + " ms 内", "Median " + d.Median + " ms, 90% of checks within " + d.P90 + " ms") + "\n"
                                 : L.T("没有成功的检查", "No check worked") + "\n") +
                   L.T("检查 " + d.Checks + " 次，失败 " + d.Fails + " 次，可用率 " + Percent(d.Availability),
                       d.Checks + " checks, " + d.Fails + " failed, " + Percent(d.Availability) + " available");
        }
    }
}
