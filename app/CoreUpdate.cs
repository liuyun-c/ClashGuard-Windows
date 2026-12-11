using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Web.Script.Serialization;

namespace ClashGuard
{
    /// <summary>
    /// 设置 → 代理内核 → 检查更新 (内置内核 only): the latest mihomo release on GitHub
    /// (MetaCubeX/mihomo, windows-amd64-compatible), checked against the SHA-256 GitHub lists for it
    /// and unpacked under ClashGuard's data folder. core_install.ps1 -Update then copies it into the
    /// admin-only folder, checks the hash again, tests the config with it, swaps it in and restarts
    /// the core, and puts the old one back if the new one does not come up.
    /// Only GitHub is contacted, with a "ClashGuard/版本" user agent.
    /// </summary>
    static class CoreUpdate
    {
        const string Api = "https://api.github.com/repos/MetaCubeX/mihomo/releases/latest";
        const string Downloads = "https://github.com/MetaCubeX/mihomo/releases/download/";

        public sealed class Build
        {
            public string Tag = "", Name = "", Url = "", Sha256 = "";
            public long Size;
        }

        /// <summary>The latest release's Windows build (network; throws on failure).</summary>
        public static Build Latest()
        {
            string json = Updater.Get(Api, 15000);
            var d = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.Deserialize<Dictionary<string, object>>(json);
            var b = new Build { Tag = Updater.Str(d, "tag_name") };
            if (Updater.ParseVersion(b.Tag) == null) throw new InvalidDataException(L.T("无法识别 GitHub 返回的版本号：", "GitHub returned a version number that cannot be read: ") + b.Tag);
            string want = (CoreCheck.Arm64 ? "mihomo-windows-arm64-" : "mihomo-windows-amd64-compatible-") + b.Tag + ".zip";
            object assets;
            if (d.TryGetValue("assets", out assets) && assets is IEnumerable && !(assets is string))
            {
                foreach (object o in (IEnumerable)assets)
                {
                    var a = o as Dictionary<string, object>;
                    if (a == null || !string.Equals(Updater.Str(a, "name"), want, StringComparison.Ordinal)) continue;
                    string url = Updater.Str(a, "browser_download_url");
                    if (!url.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase)) continue;
                    b.Name = want;
                    b.Url = url;
                    string digest = Updater.Str(a, "digest");
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) b.Sha256 = digest.Substring(7).Trim().ToLowerInvariant();
                    object size;
                    if (a.TryGetValue("size", out size) && size != null) { try { b.Size = Convert.ToInt64(size); } catch { } }
                    break;
                }
            }
            if (b.Url.Length == 0) throw new InvalidDataException(L.T("该版本未附带 ", "This release has no ") + want);
            if (b.Sha256.Length != 64) throw new InvalidDataException(L.T("发布页未登记该文件的校验值，已停止更新", "The release page lists no checksum for the file; the update was stopped"));
            return b;
        }

        /// <summary>Newer than the core's version now ("v1.19.34"; "" when unknown)?</summary>
        public static bool IsNewer(Build b, string current)
        {
            Version n = Updater.ParseVersion(b.Tag), c = Updater.ParseVersion(current);
            return n != null && (c == null || n > c);
        }

        /// <summary>
        /// Downloads and checks the build; returns the unpacked core. <paramref name="progress"/> gets
        /// (bytes so far, total or 0). Throws on failure.
        /// </summary>
        public static string Download(Build b, Action<long, long> progress)
        {
            string dir = Path.Combine(Paths.DataDir, "core-update");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            string zip = Path.Combine(dir, b.Name);
            var req = (HttpWebRequest)WebRequest.Create(b.Url);
            req.Proxy = null; // TUN carries everything
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.UserAgent = "ClashGuard/" + App.Version;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (FileStream f = File.Create(zip))
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : b.Size, got = 0;
                var buf = new byte[64 * 1024];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    f.Write(buf, 0, n);
                    got += n;
                    if (progress != null) progress(got, total);
                }
            }
            if (b.Size > 0 && new FileInfo(zip).Length != b.Size)
                throw new InvalidDataException(L.T("下载不完整，请重试", "The download is incomplete. Try again"));
            if (ReleaseSignature.Sha256File(zip) != b.Sha256)
            {
                File.Delete(zip);
                throw new InvalidDataException(L.T("下载的文件与发布页登记的校验值不一致，已丢弃", "The downloaded file does not match the checksum on the release page and was discarded"));
            }
            string unpack = Path.Combine(dir, "unpack");
            ZipFile.ExtractToDirectory(zip, unpack); // refuses entries that point outside the folder
            File.Delete(zip);
            string[] exes = Directory.GetFiles(unpack, "*.exe", SearchOption.AllDirectories);
            if (exes.Length != 1) throw new InvalidDataException(L.T("压缩包中应只有一个内核程序", "The zip should hold exactly one core program"));
            string exe = Path.Combine(dir, CoreHost.BuiltinExe);
            File.Move(exes[0], exe);
            Directory.Delete(unpack, true);
            string v = CoreHost.CoreVersion(exe);
            if (!string.Equals(v, b.Tag, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T("内核程序的版本（", "The core program's version (") + v + L.T("）与发布的版本（", ") does not match the release (") + b.Tag + L.T("）不一致", ")"));
            return exe;
        }
    }
}
