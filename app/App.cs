using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace ClashGuard
{
    static class App
    {
        public static readonly string Version = GetVersion();

        static string GetVersion()
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            return v.Major + "." + v.Minor + "." + v.Build;
        }

        static readonly object LogLock = new object();

        public static string LogPath { get { return Path.Combine(Paths.DataDir, "app.log"); } }

        /// <summary>Previews (--preview-*) run against sample data: what they do is not the tray's, kept out of its log.</summary>
        public static bool NoLog;

        /// <summary>Small local log for the tray itself (scripts keep their own logs).</summary>
        public static void Log(string message)
        {
            if (NoLog) return;
            try
            {
                lock (LogLock)
                {
                    string p = LogPath;
                    var fi = new FileInfo(p);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        File.Copy(p, p + ".old", true);
                        File.WriteAllText(p, "", new UTF8Encoding(false));
                    }
                    File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    /// <summary>Fonts and DPI scaling for the code-built forms.</summary>
    static class Ui
    {
        static float _scale = -1, _real = -1;

        /// <summary>The display scaling, 1 = 100%.</summary>
        public static float Scale
        {
            get
            {
                if (_scale < 0)
                {
                    using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) _real = g.DpiX / 96f;
                    // CLASHGUARD_SCALE (previews): lay out as at another display scaling, 1 = 100%. Pixel sizes follow
                    // it, and so do the fonts made with NewFont (see FontScale).
                    float f;
                    string s = Environment.GetEnvironmentVariable("CLASHGUARD_SCALE");
                    _scale = s != null && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f) && f > 0 ? f : _real;
                }
                return _scale;
            }
        }

        /// <summary>
        /// Factor on font point sizes: 1, except in previews under CLASHGUARD_SCALE. Points are drawn at the real
        /// DPI, so the text there is scaled by hand to the size it has on a screen at that scaling.
        /// </summary>
        public static float FontScale { get { return Scale / _real; } }

        /// <summary>A font of <paramref name="points"/> points (see <see cref="FontScale"/>).</summary>
        public static Font NewFont(string family, float points, FontStyle style = FontStyle.Regular)
        {
            return new Font(family, points * FontScale, style);
        }

        public static int Px(int v) { return (int)Math.Round(v * Scale); }
        public static Size Size(int w, int h) { return new Size(Px(w), Px(h)); }
        public static Padding Pad(int l, int t, int r, int b) { return new Padding(Px(l), Px(t), Px(r), Px(b)); }

        public static readonly Font Font = NewFont("Microsoft YaHei UI", 9f);
        public static readonly Font Bold = NewFont("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        public static readonly Font Big = NewFont("Microsoft YaHei UI", 13f, FontStyle.Bold);

        /// <summary>A label that wraps at <paramref name="width"/>.</summary>
        public static Label Text(string text, int width, Color color, Padding margin, Font font = null)
        {
            return new WrapLabel
            {
                Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = color, Margin = margin,
                Font = font ?? Font, UseMnemonic = false,
            };
        }
    }
}
