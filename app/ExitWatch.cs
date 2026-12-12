using System;
using System.Collections.Generic;
using System.Linq;

namespace ExitLock
{
    enum ExitEvent { None, Recorded, Unconfirmed, Reverted, Changed, ChangedExpected, Rotating }

    /// <summary>
    /// Follows the overseas exit IP between checks. The first IP is only recorded. A new
    /// one counts once the next check sees it too (one odd answer is not a change); while
    /// 管理节点 is switching (<c>expected</c>) it counts at once and is no surprise.
    /// A residential that hands out another IP every request or minute (a rotating, not a
    /// sticky, session) would otherwise be a change at every check: <see cref="RotateIps"/>
    /// distinct IPs within <see cref="RotateWindow"/> make it <see cref="Rotating"/> instead,
    /// told once (<see cref="ExitEvent.Rotating"/>), and nothing else is reported until the
    /// window holds one IP only; that IP then goes through the usual confirmation.
    /// </summary>
    sealed class ExitWatch
    {
        public const int RotateIps = 3;
        public static readonly TimeSpan RotateWindow = TimeSpan.FromMinutes(10);

        public string LastIp, LastCountry = "";
        public string Candidate;
        // The IP before the last change, for the message.
        public string PrevIp, PrevCountry = "";

        /// <summary>The exit IP keeps changing (see the class summary).</summary>
        public bool Rotating { get; private set; }

        // The IPs seen within the last RotateWindow, oldest first.
        readonly List<KeyValuePair<DateTime, string>> _seen = new List<KeyValuePair<DateTime, string>>();

        public ExitEvent Observe(string ip, string country, bool expected)
        {
            return Observe(ip, country, expected, DateTime.Now);
        }

        public ExitEvent Observe(string ip, string country, bool expected, DateTime now)
        {
            if (string.IsNullOrEmpty(ip)) return ExitEvent.None;
            // A switch in 管理节点 starts the count again: the IPs from before it say nothing about the new node.
            if (expected) _seen.Clear();
            _seen.RemoveAll(s => now - s.Key > RotateWindow || s.Key > now);
            _seen.Add(new KeyValuePair<DateTime, string>(now, ip));
            int distinct = _seen.Select(s => s.Value).Distinct().Count();
            if (Rotating)
            {
                if (distinct > 1) return ExitEvent.None;
                Rotating = false; // one IP for a whole window: an ordinary exit again
                Candidate = null;
            }
            else if (!expected && distinct >= RotateIps)
            {
                Rotating = true;
                Candidate = null;
                return ExitEvent.Rotating;
            }
            if (LastIp == null)
            {
                LastIp = ip;
                LastCountry = country ?? "";
                Candidate = null;
                return ExitEvent.Recorded;
            }
            if (ip == LastIp)
            {
                bool was = Candidate != null;
                Candidate = null;
                return was ? ExitEvent.Reverted : ExitEvent.None;
            }
            if (!expected && ip != Candidate)
            {
                Candidate = ip;
                return ExitEvent.Unconfirmed;
            }
            PrevIp = LastIp;
            PrevCountry = LastCountry;
            LastIp = ip;
            LastCountry = country ?? "";
            Candidate = null;
            return expected ? ExitEvent.ChangedExpected : ExitEvent.Changed;
        }
    }

    /// <summary>
    /// How often the overseas exit is checked. Each check is a new TLS connection through the
    /// residential, whose traffic is often metered: every <see cref="FastSec"/> seconds, and every
    /// <see cref="SteadySec"/> once the results have been good with the same IP for <see cref="SteadyAfter"/>.
    /// Back to the fast pace on a failure, another IP, or <see cref="Reset"/> (a network change, back
    /// from sleep, a node switch, protection on or off).
    /// </summary>
    sealed class ExitPace
    {
        public const int FastSec = 60, SteadySec = 3 * 60;
        public static readonly TimeSpan SteadyAfter = TimeSpan.FromMinutes(10);

        string _ip;                          // the IP of the good results in a row, or null
        DateTime _since = DateTime.MinValue; // the first of them

        public void Reset()
        {
            _ip = null;
            _since = DateTime.MinValue;
        }

        /// <summary>A finished exit check: <paramref name="ok"/> when it went out, with no leak, as <paramref name="ip"/>.</summary>
        public void Result(bool ok, string ip, DateTime now)
        {
            if (!ok || string.IsNullOrEmpty(ip)) { Reset(); return; }
            if (ip == _ip && _since <= now) return;
            _ip = ip;
            _since = now;
        }

        /// <summary>Seconds between exit checks now.</summary>
        public int IntervalSec(DateTime now)
        {
            return _ip != null && now - _since >= SteadyAfter ? SteadySec : FastSec;
        }
    }
}
