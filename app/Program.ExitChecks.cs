using System;
using System.Linq;

namespace ExitLock
{
    static partial class Program
    {
        /// <summary>
        /// Part of --logic-selftest: the exit IP watch (rotation), the exit check's pace, the traffic
        /// meter's interval, the IPPure residential answer, and the residential and transport links.
        /// </summary>
        static void ExitChecks(Action<bool, string> check)
        {
            DateTime t0 = new DateTime(2026, 1, 1, 12, 0, 0);
            Func<double, DateTime> at = m => t0.AddMinutes(m);

            // ExitWatch: three IPs within ten minutes is a rotating residential, told once
            var w = new ExitWatch();
            check(w.Observe("203.0.113.1", "US", false, at(0)) == ExitEvent.Recorded, "watch first ip recorded");
            check(w.Observe("203.0.113.2", "US", false, at(1)) == ExitEvent.Unconfirmed, "watch second ip unconfirmed");
            check(w.Observe("203.0.113.3", "US", false, at(2)) == ExitEvent.Rotating && w.Rotating, "watch third ip within the window: rotating");
            check(w.Observe("203.0.113.4", "US", false, at(3)) == ExitEvent.None && w.Rotating, "watch rotating: nothing more for a new ip");
            check(w.Observe("203.0.113.5", "US", false, at(4)) == ExitEvent.None, "watch rotating: no confirming re-check");
            ExitEvent last = ExitEvent.None;
            for (int m = 5; m <= 14; m++) last = w.Observe("203.0.113.6", "US", false, at(m));
            check(last == ExitEvent.None && w.Rotating, "watch still rotating while the window holds other ips");
            check(w.Observe("203.0.113.6", "US", false, at(15)) == ExitEvent.Unconfirmed && !w.Rotating, "watch one ip for a whole window: confirmed as usual");
            check(w.Observe("203.0.113.6", "US", false, at(16)) == ExitEvent.Changed && w.LastIp == "203.0.113.6" && w.PrevIp == "203.0.113.1", "watch steady ip after a rotation is a change");

            var w2 = new ExitWatch();
            w2.Observe("203.0.113.1", "US", false, at(0));
            bool flapping = true;
            for (int m = 1; m <= 8; m++)
                if (w2.Observe(m % 2 == 1 ? "203.0.113.2" : "203.0.113.1", "US", false, at(m)) == ExitEvent.Rotating) flapping = false;
            check(flapping && !w2.Rotating, "watch two ips back and forth is not a rotation");

            var w3 = new ExitWatch();
            w3.Observe("203.0.113.1", "US", false, at(0));
            check(w3.Observe("203.0.113.2", "US", false, at(1)) == ExitEvent.Unconfirmed, "watch switch: before");
            check(w3.Observe("203.0.113.3", "JP", true, at(2)) == ExitEvent.ChangedExpected && !w3.Rotating, "watch a switch in the node manager is not a rotation");
            check(w3.Observe("203.0.113.4", "JP", false, at(3)) == ExitEvent.Unconfirmed, "watch the count starts again after a switch");

            var w4 = new ExitWatch();
            w4.Observe("203.0.113.1", "US", false, at(0));
            w4.Observe("203.0.113.2", "US", false, at(1));
            w4.Observe("203.0.113.2", "US", false, at(2));
            check(w4.Observe("203.0.113.3", "US", false, at(20)) == ExitEvent.Unconfirmed && !w4.Rotating, "watch changes far apart are no rotation");

            // ExitPace: 60 s, 3 minutes after 10 minutes of good results with one IP, 60 s again on a change
            var pace = new ExitPace();
            check(pace.IntervalSec(at(0)) == ExitPace.FastSec, "pace starts fast");
            for (int m = 0; m <= 9; m++) pace.Result(true, "203.0.113.1", at(m));
            check(pace.IntervalSec(at(9.5)) == ExitPace.FastSec, "pace fast before ten steady minutes");
            pace.Result(true, "203.0.113.1", at(10));
            check(pace.IntervalSec(at(10)) == ExitPace.SteadySec, "pace slower after ten steady minutes");
            pace.Result(true, "203.0.113.2", at(13));
            check(pace.IntervalSec(at(13)) == ExitPace.FastSec, "pace fast again on another ip");
            for (int m = 14; m <= 24; m++) pace.Result(true, "203.0.113.2", at(m));
            check(pace.IntervalSec(at(24)) == ExitPace.SteadySec, "pace steady with the new ip");
            pace.Result(false, null, at(27));
            check(pace.IntervalSec(at(27)) == ExitPace.FastSec, "pace fast again on a failure");
            for (int m = 28; m <= 40; m++) pace.Result(true, "203.0.113.2", at(m));
            pace.Reset();
            check(pace.IntervalSec(at(40)) == ExitPace.FastSec, "pace fast again after a reset (network change, sleep, switch)");

            // the traffic meter reads every 2 s with the window shown, 5 s hidden, never without a residential
            check(TrafficMeter.IntervalFor(true, true) == TrafficMeter.FastMs && TrafficMeter.IntervalFor(true, false) == TrafficMeter.SlowMs &&
                  TrafficMeter.IntervalFor(false, true) == 0 && TrafficMeter.IntervalFor(false, false) == 0, "traffic meter interval");

            // IPPure without isResidential says nothing about it (not "datacenter")
            var qx = new ExitState { Overseas = new ExitInfo { Ok = true, Ip = "203.0.113.45", Country = "US" } };
            qx.Pure = new IpPure { Ok = true, Ip = "203.0.113.45", ForIp = "203.0.113.45", Score = 10, Residential = null };
            check(Probe.QualityConcern(qx) == null, "ippure residential missing: no concern");
            qx.Pure.Residential = false;
            check(Probe.QualityConcern(qx) != null, "ippure datacenter: a concern");
            qx.Pure.Residential = true;
            check(Probe.QualityConcern(qx) == null, "ippure residential: no concern");

            // residential links: SOCKS5 as before, HTTP and HTTPS proxies
            Residential rs = LinkParser.ParseResidential("socks5://a:b@192.0.2.5:1080");
            check(rs.Type == "socks5" && !rs.Tls && rs.Username == "a" && rs.Port == 1080 && rs.Summary.StartsWith("SOCKS5", StringComparison.Ordinal), "residential socks5");
            Residential rh = LinkParser.ParseResidential("http://user1:p%40ss@192.0.2.5:8080");
            check(rh.Type == "http" && !rh.Tls && rh.Username == "user1" && rh.Password == "p@ss" && rh.Host == "192.0.2.5" && rh.Port == 8080 &&
                  rh.Summary.StartsWith("HTTP ", StringComparison.Ordinal), "residential http");
            Residential rt = LinkParser.ParseResidential("https://u%40x:pw/x@res.example.com:8443/");
            check(rt.Type == "http" && rt.Tls && rt.Username == "u@x" && rt.Password == "pw/x" && rt.Host == "res.example.com" && rt.Kind == "HTTPS", "residential https");
            Residential rp = LinkParser.ParseResidential("192.0.2.7:3128:u:p");
            check(rp.Type == "socks5" && rp.Username == "u", "residential without a scheme is socks5");
            Func<string, bool> refused = t => { try { LinkParser.ParseResidential(t); return false; } catch (FormatException) { return true; } };
            check(refused("https://sub.example.com/api/v1/client?token=x") && refused("ftp://u:p@192.0.2.5:21") && refused("http://u:p@192.0.2.5"), "residential refused: web address, ftp, no port");
            check(Residential.IsResidentialType("socks5") && Residential.IsResidentialType("HTTP") && !Residential.IsResidentialType("ss") &&
                  Residential.IsResidentialScheme("https") && !Residential.IsResidentialScheme("vless"), "residential types and schemes");

            // transports: raw is tcp, httpupgrade is ws with v2ray-http-upgrade, xhttp for VLESS only
            const string uuid = "11111111-2222-3333-4444-555555555555";
            Func<JumpNode, string, string> opt = (n, k) => n.Fields.Where(f => f.Key == k).Select(f => f.Value).FirstOrDefault() ?? "";
            JumpNode raw = LinkParser.ParseJump("vless://" + uuid + "@raw.example.com:443?security=tls&sni=raw.example.com&type=raw#R");
            check(raw.Field("network") == "tcp", "vless raw is tcp");
            JumpNode hu = LinkParser.ParseJump("vless://" + uuid + "@hu.example.com:443?security=tls&type=httpupgrade&path=%2Fup&host=cdn.example.com#H");
            check(hu.Field("network") == "ws" && opt(hu, "ws-opts").Contains("v2ray-http-upgrade: true") && opt(hu, "ws-opts").Contains("\"/up\"") &&
                  opt(hu, "ws-opts").Contains("Host: \"cdn.example.com\""), "vless httpupgrade");
            JumpNode xh = LinkParser.ParseJump("vless://" + uuid + "@xh.example.com:443?security=tls&type=xhttp&path=%2Fxh&host=xh.example.com&mode=stream-one#X");
            check(xh.Field("network") == "xhttp" && opt(xh, "xhttp-opts").Contains("path: \"/xh\"") && opt(xh, "xhttp-opts").Contains("host: \"xh.example.com\"") &&
                  opt(xh, "xhttp-opts").Contains("mode: \"stream-one\""), "vless xhttp");
            JumpNode xa = LinkParser.ParseJump("vless://" + uuid + "@xh.example.com:443?security=tls&type=xhttp&mode=auto#X");
            check(xa.Field("network") == "xhttp" && !opt(xa, "xhttp-opts").Contains("mode"), "vless xhttp auto mode is the default");
            JumpNode tu = LinkParser.ParseJump("trojan://pw@tj.example.com:443?sni=tj.example.com&type=httpupgrade&path=%2Fu#T");
            check(tu.Field("network") == "ws" && opt(tu, "ws-opts").Contains("v2ray-http-upgrade: true"), "trojan httpupgrade");
            JumpNode tr = LinkParser.ParseJump("trojan://pw@tj.example.com:443?sni=tj.example.com&type=raw#T");
            check(tr.Field("network") == null, "trojan raw is its default tcp");
            Func<string, bool> jumpRefused = t => { try { LinkParser.ParseJump(t); return false; } catch (FormatException) { return true; } };
            check(jumpRefused("trojan://pw@tj.example.com:443?type=xhttp#T") && jumpRefused("vless://" + uuid + "@x.example.com:443?type=xhttp&mode=weird#X") &&
                  jumpRefused("vless://" + uuid + "@x.example.com:443?type=kcp#X"), "xhttp refused outside vless, unknown mode, unknown transport");
        }
    }
}
