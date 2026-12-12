using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace ExitLock
{
    /// <summary>
    /// 定位: a site the user lets read the location gets the real position from Windows (Wi-Fi
    /// networks nearby), whatever exit the proxy shows; the proxy cannot hide it. Off only when every
    /// source is off: Windows' location, and each browser keeping it from sites (Chrome and Edge
    /// policies, Firefox geo.enabled in user.js). A browser can find the position by itself through
    /// its maker's location service, so Windows off alone does not count. Only reads local settings;
    /// scripts\location_off.ps1 turns it off.
    /// </summary>
    static class LocationCheck
    {
        const string ConsentStore = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location";

        /// <summary>What the check reads: Chrome null when it is not installed.</summary>
        public sealed class Sample
        {
            public bool WindowsOn;
            public bool? ChromeOn;
            public bool EdgeOn;
            public int FirefoxProfiles;
            public int FirefoxOff;
        }

        /// <summary>Previews: these settings instead of the PC's.</summary>
        public static Sample Preview;

        public sealed class Result
        {
            public Mark Mark;
            public string Text = "";
            public bool OfferFix;
        }

        /// <summary>The rule, on given values (tested): <paramref name="chromeOn"/> null when Chrome is not installed; no Firefox profiles, no Firefox.</summary>
        public static Result Evaluate(bool windowsOn, bool? chromeOn, bool edgeOn, int ffProfiles, int ffOff)
        {
            var r = new Result();
            var on = new List<string>();
            var checkedNames = new List<string> { "Windows" };
            if (windowsOn) on.Add("Windows");
            if (chromeOn.HasValue)
            {
                checkedNames.Add("Chrome");
                if (chromeOn.Value) on.Add("Chrome");
            }
            checkedNames.Add("Edge");
            if (edgeOn) on.Add("Edge");
            if (ffProfiles > 0)
            {
                checkedNames.Add("Firefox");
                int ffOn = ffProfiles - Math.Min(Math.Max(ffOff, 0), ffProfiles);
                if (ffOn > 0)
                    on.Add(ffProfiles == 1 ? "Firefox" : "Firefox" + L.T("（" + ffOn + "/" + ffProfiles + " 个配置文件）", " (" + ffOn + "/" + ffProfiles + " profiles)"));
            }
            if (on.Count == 0)
            {
                r.Mark = Mark.Ok;
                r.Text = L.T("已关闭：Windows 和浏览器都不提供位置", "Off: neither Windows nor the browsers give out the location") + "\n" +
                         L.T("已检查 ", "Checked ") + string.Join(L.T("、", ", "), checkedNames);
                return r;
            }
            r.Mark = Mark.Warn;
            r.OfferFix = true;
            r.Text = L.T("定位开着：", "Location is on: ") + string.Join(L.T("、", ", "), on) + "\n" +
                     L.T("网站获得定位权限后可读取真实位置（依据附近的 Wi-Fi），代理无法隐藏", "A site given permission can read the real position (from Wi-Fi nearby), which the proxy does not hide");
            return r;
        }

        /// <summary>This PC's settings (or the preview's).</summary>
        public static Result Now()
        {
            Sample s = Preview;
            if (s == null)
            {
                s = new Sample { WindowsOn = WindowsOn(), EdgeOn = !Blocked(@"SOFTWARE\Policies\Microsoft\Edge") };
                if (Browsers.Installed("chrome.exe")) s.ChromeOn = !Blocked(@"SOFTWARE\Policies\Google\Chrome");
                List<string> ff = Browsers.FirefoxProfiles();
                s.FirefoxProfiles = ff.Count;
                s.FirefoxOff = Browsers.FirefoxGeoOff(ff);
            }
            return Evaluate(s.WindowsOn, s.ChromeOn, s.EdgeOn, s.FirefoxProfiles, s.FirefoxOff);
        }

        /// <summary>Windows' location service: off for the PC (setting or policy) or for this user.</summary>
        static bool WindowsOn()
        {
            if (Deny(Registry.LocalMachine)) return false;
            if (Browsers.Policy(@"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation") == "1") return false;
            if (Deny(Registry.CurrentUser)) return false;
            return true;
        }

        static bool Deny(RegistryKey hive)
        {
            try
            {
                using (RegistryKey k = hive.OpenSubKey(ConsentStore))
                {
                    object v = k == null ? null : k.GetValue("Value");
                    return v != null && string.Equals(v.ToString(), "Deny", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        /// <summary>DefaultGeolocationSetting 2: no site may ask for the location.</summary>
        static bool Blocked(string policyKey)
        {
            return Browsers.Policy(policyKey, "DefaultGeolocationSetting") == "2";
        }
    }
}
