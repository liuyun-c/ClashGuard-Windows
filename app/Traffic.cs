using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExitLock
{
    /// <summary>One day of traffic through the residentials.</summary>
    sealed class TrafficDay
    {
        public DateTime Day;
        public long Up, Down;

        public long Total { get { return Up + Down; } }
        public bool Any { get { return Total > 0; } }
    }

    /// <summary>
    /// 住宅流量: the bytes that went through each residential, per day, as <see cref="TrafficMeter"/>
    /// counts them from the core's connections. An estimate: a connection that opens and closes between
    /// two reads, and the last moments of one that closes, are not seen. Kept in the data folder
    /// (residential-traffic.txt: day, residential key as in <see cref="Key"/>, up, down) for 400 days.
    /// </summary>
    static class Traffic
    {
        public static string FilePath { get { return Path.Combine(Paths.DataDir, "residential-traffic.txt"); } }
        const int KeepDays = 400;

        /// <summary>Previews: these days instead of the file's (oldest first, 30 of them).</summary>
        public static TrafficDay[] Preview;

        static readonly object Lock = new object();

        /// <summary>A residential's key: host:port:user (a replaced residential is another one).</summary>
        public static string Key(ExitEntry x)
        {
            return (x.Host + ":" + x.Port.ToString(CultureInfo.InvariantCulture) + ":" + x.User).ToLowerInvariant();
        }
        static Dictionary<string, long[]> _rows; // "yyyy-MM-dd\tkey" -> up, down
        static bool _dirty;

        static void EnsureLoaded()
        {
            if (_rows != null) return;
            _rows = new Dictionary<string, long[]>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string[] f = line.Split('\t');
                    long up, down;
                    DateTime d;
                    if (f.Length < 4 || !DateTime.TryParseExact(f[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ||
                        !long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out up) ||
                        !long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out down)) continue;
                    long[] v;
                    string k = f[0] + "\t" + f[1];
                    if (_rows.TryGetValue(k, out v)) { v[0] += up; v[1] += down; }
                    else _rows[k] = new[] { up, down };
                }
            }
            catch (Exception e) { App.Log("traffic read: " + e.Message); }
        }

        public static void Add(DateTime day, string key, long up, long down)
        {
            if (Preview != null || (up <= 0 && down <= 0)) return;
            lock (Lock)
            {
                EnsureLoaded();
                string k = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\t" + key;
                long[] v;
                if (!_rows.TryGetValue(k, out v)) _rows[k] = v = new long[2];
                v[0] += Math.Max(0, up);
                v[1] += Math.Max(0, down);
                _dirty = true;
            }
        }

        /// <summary>Writes what was counted since the last flush (and drops days older than 400).</summary>
        public static void Flush()
        {
            if (Preview != null) return;
            lock (Lock)
            {
                if (!_dirty || _rows == null) return;
                string cut = DateTime.Today.AddDays(-KeepDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                foreach (string k in _rows.Keys.Where(k => string.CompareOrdinal(k, cut) < 0).ToList()) _rows.Remove(k);
                try
                {
                    string tmp = FilePath + ".tmp";
                    File.WriteAllLines(tmp, _rows.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
                        p.Key + "\t" + p.Value[0].ToString(CultureInfo.InvariantCulture) + "\t" + p.Value[1].ToString(CultureInfo.InvariantCulture)).ToArray(), new UTF8Encoding(false));
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                    else File.Move(tmp, FilePath);
                    _dirty = false;
                }
                catch (Exception e) { App.Log("traffic write: " + e.Message); }
            }
        }

        /// <summary>The <paramref name="n"/> days up to today, oldest first, all residentials together.</summary>
        public static TrafficDay[] Days(int n)
        {
            if (Preview != null) return Preview;
            DateTime today = DateTime.Today;
            var list = new TrafficDay[n];
            for (int i = 0; i < n; i++) list[i] = new TrafficDay { Day = today.AddDays(i - (n - 1)) };
            lock (Lock)
            {
                EnsureLoaded();
                foreach (KeyValuePair<string, long[]> p in _rows)
                {
                    DateTime d;
                    if (!DateTime.TryParseExact(p.Key.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) continue;
                    int i = (d - list[0].Day).Days;
                    if (i < 0 || i >= n) continue;
                    list[i].Up += p.Value[0];
                    list[i].Down += p.Value[1];
                }
            }
            return list;
        }

        /// <summary>"0 MB", "850 MB", "3.2 GB", "1.05 TB".</summary>
        public static string Size(long bytes)
        {
            const double mb = 1024.0 * 1024, gb = mb * 1024, tb = gb * 1024;
            if (bytes >= tb) return (bytes / tb).ToString("0.00", CultureInfo.InvariantCulture) + " TB";
            if (bytes >= gb) return (bytes / gb).ToString(bytes >= 100 * gb ? "0" : "0.0", CultureInfo.InvariantCulture) + " GB";
            return Math.Round(bytes / mb).ToString(CultureInfo.InvariantCulture) + " MB";
        }
    }

    /// <summary>
    /// Reads the core's connections every 2 seconds (every 5 while the main window is hidden; not at
    /// all without a residential, see <see cref="IntervalFor"/>) and adds what each one moved since the last read
    /// to the residential it goes out through (the first proxy of its chain, when that is a residential
    /// of the profile in use). The first read after start (or after the core was unreachable) only sets
    /// the baseline, so bytes from before are not counted again. Runs in the tray app.
    /// </summary>
    sealed class TrafficMeter : IDisposable
    {
        const int TickMs = 1000;           // the timer; a read when IntervalFor says it is due
        public const int FastMs = 2000, SlowMs = 5000;
        readonly Timer _timer;
        readonly Func<bool> _windowShown;  // the main window is on screen (null: taken as shown)
        DateTime _readAt = DateTime.MinValue;
        int _busy;
        Dictionary<string, long[]> _last;     // connection id -> up, down at the last read; null: next read is the baseline
        Dictionary<string, string> _keys = new Dictionary<string, string>(StringComparer.Ordinal); // residential proxy name -> key
        DateTime _keysAt = DateTime.MinValue, _flushAt = DateTime.Now;
        bool _logged;

        public TrafficMeter(Func<bool> windowShown = null)
        {
            _windowShown = windowShown;
            _timer = new Timer(_ => Tick(), null, 5000, TickMs);
        }

        /// <summary>
        /// Milliseconds between reads of the core's connections (the whole list each time): 0 without a
        /// residential (nothing to count), 2 s while the main window shows the numbers, 5 s otherwise
        /// (a connection that opens and closes between two reads is missed either way).
        /// </summary>
        public static int IntervalFor(bool residential, bool windowShown)
        {
            return !residential ? 0 : windowShown ? FastMs : SlowMs;
        }

        void RefreshKeys()
        {
            if ((DateTime.Now - _keysAt).TotalSeconds < 30) return;
            _keysAt = DateTime.Now;
            try
            {
                string err;
                string path = ProfileEditor.CurrentProfilePath(out err);
                if (path == null || !File.Exists(path)) { _keys = new Dictionary<string, string>(StringComparer.Ordinal); return; }
                ProfileEditor ed = ProfileEditor.Load(path);
                var keys = new Dictionary<string, string>(StringComparer.Ordinal);
                if (ed.Problem == null) foreach (ExitEntry x in ed.Exits) keys[x.Name] = Traffic.Key(x);
                _keys = keys;
            }
            catch (Exception e) { App.Log("traffic profile: " + e.Message); }
        }

        /// <summary>The counting step on one read of the connections (also used by the self-test).</summary>
        public static Dictionary<string, long[]> Count(object[] conns, Dictionary<string, long[]> last, Dictionary<string, string> keys, Action<string, long, long> add)
        {
            var now = new Dictionary<string, long[]>(StringComparer.Ordinal);
            foreach (object o in conns ?? new object[0])
            {
                var c = o as Dictionary<string, object>;
                object id, chains, up, down;
                if (c == null || !c.TryGetValue("id", out id) || !c.TryGetValue("chains", out chains)) continue;
                var ch = chains as object[];
                string node = ch != null && ch.Length > 0 ? Convert.ToString(ch[0]) : null;
                string key;
                if (node == null || !keys.TryGetValue(node, out key)) continue;
                long u = c.TryGetValue("upload", out up) ? ToLong(up) : 0, d = c.TryGetValue("download", out down) ? ToLong(down) : 0;
                string sid = Convert.ToString(id);
                now[sid] = new[] { u, d };
                if (last == null) continue; // the baseline
                long[] prev;
                long du = u, dd = d;
                if (last.TryGetValue(sid, out prev)) { du = u - prev[0]; dd = d - prev[1]; }
                if (du > 0 || dd > 0) add(key, Math.Max(0, du), Math.Max(0, dd));
            }
            return now;
        }

        static long ToLong(object o)
        {
            try { return Convert.ToInt64(o, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        void Tick()
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            try
            {
                RefreshKeys();
                bool shown;
                try { shown = _windowShown == null || _windowShown(); } catch { shown = true; }
                int every = IntervalFor(_keys.Count > 0, shown);
                DateTime now = DateTime.Now;
                // (half a tick early is on time: the timer does not fire to the millisecond)
                if (every > 0 && _readAt <= now && (now - _readAt).TotalMilliseconds < every - TickMs / 2) return;
                _readAt = now;
                object[] conns = every == 0 ? null : Verge.Connections();
                if (conns == null) { _last = null; return; }
                DateTime day = DateTime.Today;
                _last = Count(conns, _last, _keys, (key, up, down) => Traffic.Add(day, key, up, down));
                if ((DateTime.Now - _flushAt).TotalSeconds >= 60)
                {
                    _flushAt = DateTime.Now;
                    Traffic.Flush();
                }
            }
            catch (Exception e)
            {
                if (!_logged) App.Log("traffic meter: " + e.Message);
                _logged = true;
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        public void Dispose()
        {
            _timer.Dispose();
            Traffic.Flush();
        }
    }

    /// <summary>住宅流量 on 记录: the bytes through the residentials per day.</summary>
    sealed class TrafficView : DayBars
    {
        TrafficDay[] _days = new TrafficDay[0];
        DateTime[] _dates = new DateTime[0];

        public TrafficView(int width) : base(width) { RefreshDays(); }

        protected override void Load()
        {
            _days = Traffic.Days(Days);
            _dates = _days.Select(d => d.Day).ToArray();
        }

        protected override int Rows { get { return 1; } }
        protected override DateTime[] Dates { get { return _dates; } }
        protected override bool HasData(int day) { return _days[day].Any; }
        protected override string RowTitle(int row) { return L.T("每日经过住宅的流量（估算）", "Traffic through the residential per day (estimate)"); }
        protected override double Value(int row, int day) { return _days[day].Total; }
        protected override string ValueLabel(int row, double v) { return Traffic.Size((long)v); }
        protected override string EmptyText { get { return L.T("暂无数据：ExitLock 运行时统计经过住宅的流量。", "No data yet: traffic through the residential is counted while ExitLock runs."); } }

        protected override string RowSummary(int row)
        {
            long sum = _days.Sum(d => d.Total);
            return sum <= 0 ? "" : L.T("30 天合计 ", "30-day total ") + Traffic.Size(sum);
        }

        protected override string Tip(int day)
        {
            TrafficDay d = _days[day];
            if (!d.Any) return L.T("无记录：未经过住宅，或 ExitLock 未运行", "No record: nothing went through the residential, or ExitLock was not running");
            return Traffic.Size(d.Total) + L.T("（上传 ", " (up ") + Traffic.Size(d.Up) + L.T("，下载 ", ", down ") + Traffic.Size(d.Down) + L.T("）", ")");
        }
    }
}
