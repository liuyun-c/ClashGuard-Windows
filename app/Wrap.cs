using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace ClashGuard
{
    /// <summary>
    /// Line breaking for wrapped text, with the Chinese rules GDI's word break does not keep: no
    /// line starts with closing punctuation (，。、」）…) and none ends with an opening bracket
    /// (「（“《…), so 「是」。 or （fake-ip） never come apart. Between Chinese characters a line
    /// may break anywhere; Latin words, numbers and IPs stay whole (cut only when one is longer
    /// than the line). Drawn line by line in the same font and flags it was measured with.
    /// </summary>
    static class Wrap
    {
        // may not start a line
        const string NoStart = "，。、；：！？）」』”’》〉】〕…—·%‰,.;:!?)]}>";
        // may not end one
        const string NoEnd = "（「『“‘《〈【〔([{<";
        const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        sealed class Laid
        {
            public string Text;
            public Font Font;
            public int Width;
            public List<string> Lines;
            public int Widest;
        }

        // layouts already made: every repaint of the overview asks for the same texts and widths again
        [ThreadStatic] static Dictionary<string, Laid> _laid;
        [ThreadStatic] static Dictionary<Font, int> _lineHeights;

        static bool Wide(char c)
        {
            return (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE4F) ||
                   (c >= 0xFF00 && c <= 0xFFEF) || c == '“' || c == '”' || c == '‘' || c == '’' || c == '…' || c == '—';
        }

        /// <summary>Whether a line may end before <paramref name="s"/>[<paramref name="i"/>].</summary>
        static bool CanBreak(string s, int i)
        {
            char a = s[i - 1], b = s[i];
            if (NoStart.IndexOf(b) >= 0 || NoEnd.IndexOf(a) >= 0) return false;
            if (a == ' ' || b == ' ') return true;
            if (Wide(a) || Wide(b)) return true;
            return a == '-' || a == '/' || a == '\\'; // inside a Latin word: only after these (paths, links)
        }

        /// <summary>A last line of one Chinese character, with at most its closing punctuation (文。).</summary>
        static bool Widow(string s)
        {
            int chars = 0;
            foreach (char c in s.Trim())
            {
                if (c >= 0x3400 && c <= 0x9FFF) chars++;
                else if (NoStart.IndexOf(c) < 0) return false;
            }
            return chars == 1;
        }

        public static int LineHeight(Font font)
        {
            if (_lineHeights == null) _lineHeights = new Dictionary<Font, int>();
            int h;
            if (!_lineHeights.TryGetValue(font, out h))
                _lineHeights[font] = h = TextRenderer.MeasureText("国", font, new Size(int.MaxValue, int.MaxValue), Flags).Height;
            return h;
        }

        static int W(string s, Font font)
        {
            return s.Length == 0 ? 0 : TextRenderer.MeasureText(s, font, new Size(int.MaxValue, int.MaxValue), Flags).Width;
        }

        static Laid Lay(string text, Font font, int width)
        {
            text = text ?? "";
            if (width <= 0) width = 1;
            if (_laid == null) _laid = new Dictionary<string, Laid>();
            string key = width + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(font) + "|" + text;
            Laid known;
            if (_laid.TryGetValue(key, out known) && ReferenceEquals(known.Font, font)) return known;

            var lines = new List<string>();
            int widest = 0;
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string p = raw.TrimEnd();
                if (p.Length == 0) { lines.Add(""); continue; }
                int pos = 0, prevStart = -1;
                while (pos < p.Length)
                {
                    string rest = p.Substring(pos);
                    int rw = W(rest, font);
                    if (rw <= width)
                    {
                        // one character left alone on the last line (英 / 文。): take another one down with it
                        if (prevStart >= 0 && Widow(rest))
                            for (int b = pos - 1; b > prevStart + 1; b--)
                            {
                                if (!CanBreak(p, b)) continue;
                                string tail = p.Substring(b).TrimStart();
                                if (W(tail, font) > width) break;
                                lines[lines.Count - 1] = p.Substring(prevStart, b - prevStart).TrimEnd();
                                rest = tail;
                                rw = W(tail, font);
                                break;
                            }
                        lines.Add(rest);
                        widest = Math.Max(widest, rw);
                        break;
                    }
                    // the longest piece from pos that fits (at least one character)
                    int fit = pos + 1, lo = pos + 1, hi = p.Length - 1;
                    while (lo <= hi)
                    {
                        int mid = (lo + hi) / 2;
                        if (W(p.Substring(pos, mid - pos), font) <= width) { fit = mid; lo = mid + 1; }
                        else hi = mid - 1;
                    }
                    // back to the last place the rules allow; none on the line: cut where it is full
                    int brk = fit;
                    for (int b = fit; b > pos; b--)
                        if (CanBreak(p, b)) { brk = b; break; }
                    string line = p.Substring(pos, brk - pos).TrimEnd();
                    lines.Add(line);
                    widest = Math.Max(widest, W(line, font));
                    prevStart = pos;
                    pos = brk;
                    while (pos < p.Length && p[pos] == ' ') pos++;
                }
            }
            var laid = new Laid { Text = text, Font = font, Width = width, Lines = lines, Widest = widest };
            if (_laid.Count >= 1024) _laid.Clear(); // (texts with the time in them keep coming: start over now and then)
            _laid[key] = laid;
            return laid;
        }

        /// <summary>The lines <paramref name="text"/> breaks into at <paramref name="width"/> (for the self-test).</summary>
        public static List<string> Lines(string text, Font font, int width)
        {
            return new List<string>(Lay(text, font, width).Lines);
        }

        /// <summary>The size of <paramref name="text"/> wrapped at <paramref name="width"/>: its widest line, and the lines' height.</summary>
        public static Size Measure(string text, Font font, int width)
        {
            if (string.IsNullOrEmpty(text)) return Size.Empty;
            Laid l = Lay(text, font, width);
            return new Size(l.Widest, l.Lines.Count * LineHeight(font));
        }

        public static int Height(string text, Font font, int width)
        {
            return string.IsNullOrEmpty(text) || width <= 0 ? 0 : Measure(text, font, width).Height;
        }

        /// <summary>Draws <paramref name="text"/> wrapped to <paramref name="r"/>'s width, from its top left.</summary>
        public static void Draw(Graphics g, string text, Font font, Color color, Rectangle r)
        {
            if (string.IsNullOrEmpty(text) || r.Width <= 0) return;
            Laid l = Lay(text, font, r.Width);
            int lh = LineHeight(font), y = r.Y;
            foreach (string line in l.Lines)
            {
                if (y >= r.Bottom) break;
                if (line.Length > 0) TextRenderer.DrawText(g, line, font, new Point(r.X, y), color, Flags);
                y += lh;
            }
        }
    }

    /// <summary>
    /// A label that wraps at its MaximumSize width with <see cref="Wrap"/>'s rules. Anything but
    /// top-left text, or an ellipsis, is left to the plain label.
    /// </summary>
    sealed class WrapLabel : Label
    {
        public WrapLabel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }

        bool Own { get { return TextAlign == ContentAlignment.TopLeft && !AutoEllipsis && RightToLeft != RightToLeft.Yes; } }

        int WrapWidth { get { return MaximumSize.Width > 0 ? MaximumSize.Width - Padding.Horizontal : int.MaxValue / 4; } }

        public override Size GetPreferredSize(Size proposed)
        {
            if (!Own) return base.GetPreferredSize(proposed);
            Size s = string.IsNullOrEmpty(Text) ? new Size(0, Wrap.LineHeight(Font)) : Wrap.Measure(Text, Font, WrapWidth);
            s = new Size(s.Width + Padding.Horizontal, s.Height + Padding.Vertical);
            if (MinimumSize.Width > 0) s.Width = Math.Max(s.Width, MinimumSize.Width);
            if (MinimumSize.Height > 0) s.Height = Math.Max(s.Height, MinimumSize.Height);
            if (MaximumSize.Width > 0) s.Width = Math.Min(s.Width, MaximumSize.Width);
            if (MaximumSize.Height > 0) s.Height = Math.Min(s.Height, MaximumSize.Height);
            return s;
        }

        public override int PreferredHeight { get { return Own ? GetPreferredSize(Size.Empty).Height : base.PreferredHeight; } }
        public override int PreferredWidth { get { return Own ? GetPreferredSize(Size.Empty).Width : base.PreferredWidth; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!Own) { base.OnPaint(e); return; }
            Rectangle r = new Rectangle(Padding.Left, Padding.Top, ClientSize.Width - Padding.Horizontal, ClientSize.Height - Padding.Vertical);
            // the width it was laid out for (a label not yet at its size draws as it will be)
            int w = Math.Min(r.Width, WrapWidth);
            if (AutoSize && MaximumSize.Width > 0) w = WrapWidth;
            Wrap.Draw(e.Graphics, Text, Font, Enabled ? ForeColor : Theme.Faint, new Rectangle(r.X, r.Y, Math.Max(1, w), r.Height));
        }
    }
}
