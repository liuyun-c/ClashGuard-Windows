using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ClashGuard
{
    /// <summary>
    /// AI 闸门: when the overseas exit shows an IP that was never confirmed, the connections of the AI
    /// services (Claude, ChatGPT, Gemini; each can be left out in 设置) are refused: their group in the
    /// profile selects REJECT through the core API, and their open connections are closed, until
    /// 「确认使用此 IP」 on the overview. Other sites carry on. The first IP seen after the gate is on counts
    /// as confirmed. Confirmed IPs are kept in the data folder (confirmed-ips.txt, the last 100); the
    /// gate is on unless claude-gate.off is there (the name from when it held Claude alone), and a service
    /// is left out while its id is a line of ai-gate-skip.txt.
    /// What runs where: <see cref="Decide"/> is the pure rule (tested); TrayApp calls it with each exit
    /// check and switches the groups on a worker thread.
    /// </summary>
    sealed class AiGate
    {
        public enum Step { None, Baseline, Close, Open }

        const int Keep = 100;
        static string OffPath { get { return Path.Combine(Paths.DataDir, "claude-gate.off"); } }
        static string SkipPath { get { return Path.Combine(Paths.DataDir, "ai-gate-skip.txt"); } }
        public static string ConfirmedPath { get { return Path.Combine(Paths.DataDir, "confirmed-ips.txt"); } }

        public static bool Enabled { get { return !File.Exists(OffPath); } }

        public static void SetEnabled(bool on)
        {
            if (on) File.Delete(OffPath);
            else File.WriteAllText(OffPath, "");
        }

        static HashSet<string> _skipped; // read once; only this process changes it (SetService)
        static readonly object SkipLock = new object();

        static HashSet<string> Skipped()
        {
            lock (SkipLock)
            {
                if (_skipped != null) return new HashSet<string>(_skipped);
                _skipped = new HashSet<string>();
                try
                {
                    if (File.Exists(SkipPath))
                        _skipped = new HashSet<string>(File.ReadAllLines(SkipPath, Encoding.UTF8).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0));
                }
                catch (Exception e) { App.Log("ai gate skip list: " + e.Message); }
                return new HashSet<string>(_skipped);
            }
        }

        /// <summary>The service is paused with the others (the gate itself on or not).</summary>
        public static bool ServiceOn(AiService s) { return !Skipped().Contains(s.Id); }

        public static void SetService(AiService s, bool on)
        {
            HashSet<string> skip = Skipped();
            if (on) skip.Remove(s.Id); else skip.Add(s.Id);
            if (skip.Count == 0) File.Delete(SkipPath);
            else File.WriteAllLines(SkipPath, skip.OrderBy(x => x).ToArray(), new UTF8Encoding(false));
            lock (SkipLock) _skipped = skip;
        }

        /// <summary>The services a closed gate holds: on in 设置, and with a group in the profile.</summary>
        public static List<AiService> Held(RouteInfo r)
        {
            if (r == null || !Enabled) return new List<AiService>();
            return r.Ai.Where(a => a.Group != null && ServiceOn(a.Service)).Select(a => a.Service).ToList();
        }

        List<string> _confirmed;

        /// <summary>The IP the services wait on (never confirmed), or null when they go through.</summary>
        public string Pending { get; private set; }
        public string PendingCountry { get; private set; }
        public DateTime PendingSince { get; private set; }

        public List<string> Confirmed
        {
            get
            {
                if (_confirmed != null) return _confirmed;
                _confirmed = new List<string>();
                try
                {
                    if (File.Exists(ConfirmedPath))
                        _confirmed = File.ReadAllLines(ConfirmedPath, Encoding.UTF8).Select(l => l.Split('\t')[0].Trim()).Where(l => l.Length > 0).Distinct().ToList();
                }
                catch (Exception e) { App.Log("confirmed ips: " + e.Message); }
                return _confirmed;
            }
        }

        void SaveConfirmed()
        {
            try
            {
                List<string> c = Confirmed;
                if (c.Count > Keep) c.RemoveRange(0, c.Count - Keep);
                File.WriteAllLines(ConfirmedPath, c.ToArray(), new UTF8Encoding(false));
            }
            catch (Exception e) { App.Log("confirmed ips: " + e.Message); }
        }

        /// <summary>
        /// What to do about an exit check that saw <paramref name="ip"/> (null: it did not see one).
        /// Off, or no group to switch: let everything through. No IP confirmed yet: this one becomes
        /// the first. A confirmed one: through (and back through when it was waiting). A new one: close,
        /// once (it stays closed while the same IP is seen).
        /// </summary>
        public static Step Decide(bool enabled, bool hasGroup, ICollection<string> confirmed, string pending, string ip)
        {
            if (!enabled || !hasGroup) return pending != null ? Step.Open : Step.None;
            if (string.IsNullOrEmpty(ip)) return Step.None;
            if (confirmed.Count == 0) return Step.Baseline;
            if (confirmed.Contains(ip)) return pending != null ? Step.Open : Step.None;
            return pending == ip ? Step.None : Step.Close;
        }

        /// <summary>Applies <see cref="Decide"/> to an exit check's IP; returns the step taken.</summary>
        public Step Observe(bool hasGroup, string ip, string country)
        {
            Step s = Decide(Enabled, hasGroup, Confirmed, Pending, ip);
            switch (s)
            {
                case Step.Baseline:
                    Confirmed.Add(ip);
                    SaveConfirmed();
                    App.Log("ai gate: first exit ip recorded as confirmed");
                    break;
                case Step.Close:
                    Pending = ip;
                    PendingCountry = country ?? "";
                    PendingSince = DateTime.Now;
                    App.Log("ai gate: closed, new exit ip " + Redactor.MaskIps(ip) + " waits for confirmation");
                    History.Mark("gate");
                    break;
                case Step.Open:
                    App.Log("ai gate: open (" + (Enabled ? "the exit ip is a confirmed one" : "turned off") + ")");
                    if (Enabled) History.Mark("gate-back");
                    Pending = null;
                    break;
            }
            return s;
        }

        /// <summary>「确认使用此 IP」: the waiting IP becomes a confirmed one and the services go through.</summary>
        public string Confirm()
        {
            string ip = Pending;
            if (ip == null) return null;
            Confirmed.Remove(ip);
            Confirmed.Add(ip);
            SaveConfirmed();
            Pending = null;
            App.Log("ai gate: new exit ip confirmed");
            History.Mark("gate-ok");
            return ip;
        }

        /// <summary>Turning the gate off lets everything through at once.</summary>
        public void Clear() { Pending = null; }

        /// <summary>For the migration backup: the confirmed IPs.</summary>
        public static List<string> ReadConfirmed()
        {
            try { return File.Exists(ConfirmedPath) ? File.ReadAllLines(ConfirmedPath, Encoding.UTF8).Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : new List<string>(); }
            catch { return new List<string>(); }
        }

        /// <summary>For the migration backup: adds a backup's confirmed IPs to this PC's.</summary>
        public static void ImportConfirmed(IEnumerable<string> ips)
        {
            List<string> all = ReadConfirmed();
            foreach (string ip in ips ?? new string[0]) if (!string.IsNullOrWhiteSpace(ip) && !all.Contains(ip.Trim())) all.Add(ip.Trim());
            if (all.Count > Keep) all.RemoveRange(0, all.Count - Keep);
            File.WriteAllLines(ConfirmedPath, all.ToArray(), new UTF8Encoding(false));
        }
    }
}
