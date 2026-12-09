using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace ClashGuard
{
    /// <summary>
    /// Rows of 30 daily columns under one another on 记录, lined up with the protection strip above
    /// them (one column per day, the same places). One measure per row, each from zero; the highest
    /// column of each row carries its value; the rest are in the tooltip of each day. Clicking a day
    /// picks it like the strip does. 出口质量 and 住宅流量 are two of these.
    /// </summary>
    abstract class DayBars : Painted
    {
        protected const int Days = HistoryView.Days;
        // one series per row: categorical slot 1 (blue), stepped for the dark surface (validated: contrast >= 3:1 on Theme.Surface)
        static readonly Color Series = Color.FromArgb(0x33, 0x8C, 0xED);

        int _sel = Days - 1, _hot = -1;
        readonly ToolTip _tip = new ToolTip { InitialDelay = 200, ReshowDelay = 100 };

        public event Action<DateTime> DayPicked;

        protected DayBars(int width)
        {
            Theme.Tips(_tip);
            Margin = Padding.Empty;
            Width = width;
        }

        // ------------------------------------------------------------ what a view shows

        protected abstract int Rows { get; }
        /// <summary>The days shown, oldest first (Days of them once loaded).</summary>
        protected abstract DateTime[] Dates { get; }
        protected abstract bool HasData(int day);
        protected abstract string RowTitle(int row);
        /// <summary>The row's figure at the right of its title ("" for none).</summary>
        protected abstract string RowSummary(int row);
        protected abstract double Value(int row, int day);
        protected abstract string ValueLabel(int row, double v);
        protected abstract string Tip(int day);
        protected abstract string EmptyText { get; }
        /// <summary>Reads the days again (see <see cref="RefreshDays"/>).</summary>
        protected abstract void Load();

        // ------------------------------------------------------------ geometry

        static int SmallH { get { return TextRenderer.MeasureText("0", Theme.Small).Height; } }
        int Gap { get { return Width >= Ui.Px(700) ? Ui.Px(4) : Ui.Px(2); } }
        int PlotH { get { return Ui.Px(48); } }
        int LabelH { get { return SmallH + Ui.Px(4); } }      // a row's title line
        int ValueH { get { return SmallH + Ui.Px(2); } }      // room for the highest column's value
        int RowH { get { return LabelH + ValueH + PlotH; } }
        int RowGap { get { return Ui.Px(16); } }
        int DatesTop { get { return RowH * Rows + RowGap * (Rows - 1) + Ui.Px(6); } }
        int TotalH { get { return DatesTop + SmallH + Ui.Px(2); } }

        public void RefreshDays()
        {
            Load();
            if (Height != TotalH) Height = TotalH;
            Invalidate();
        }

        public void Pick(DateTime day)
        {
            DateTime[] d = Dates;
            for (int i = 0; i < d.Length; i++)
                if (d[i] == day.Date) { _sel = i; Invalidate(); return; }
        }

        /// <summary>Day <paramref name="i"/>'s slot: the same as the strip's cell above.</summary>
        RectangleF Slot(int i)
        {
            float edge = Ui.Px(2) + Ui.Px(1), w = (Width - edge * 2 - Gap * (Days - 1)) / (float)Days;
            return new RectangleF(edge + i * (w + Gap), 0, w, Height);
        }

        int DayAt(Point p)
        {
            if (p.Y < 0 || p.Y >= DatesTop) return -1;
            int n = Dates.Length;
            for (int i = 0; i < n; i++)
            {
                RectangleF r = Slot(i);
                if (p.X >= r.X - Gap / 2f && p.X < r.Right + Gap / 2f) return i;
            }
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            ClearBack(g);
            const TextFormatFlags one = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            var huge = new Size(int.MaxValue, int.MaxValue);
            DateTime[] dates = Dates;
            int n = dates.Length;
            bool none = !Enumerable.Range(0, n).Any(HasData);

            // the picked day, behind every row
            if (_sel >= 0 && _sel < n)
            {
                RectangleF s = Slot(_sel);
                using (GraphicsPath p = Theme.Round(new RectangleF(s.X - Gap / 2f, LabelH, s.Width + Gap, DatesTop - LabelH - Ui.Px(4)), Ui.Px(Theme.RadiusSm)))
                using (var b = new SolidBrush(Theme.Hover))
                    g.FillPath(b, p);
            }

            for (int row = 0; row < Rows; row++)
            {
                int top = row * (RowH + RowGap), plotTop = top + LabelH + ValueH, baseY = plotTop + PlotH;
                TextRenderer.DrawText(g, RowTitle(row), Theme.Small, new Point(0, top), Theme.Muted, one);
                string sum = RowSummary(row);
                if (sum.Length > 0)
                {
                    Size ss = TextRenderer.MeasureText(sum, Theme.Small, huge, one);
                    TextRenderer.DrawText(g, sum, Theme.Small, new Point(Width - ss.Width, top), Theme.Text, one);
                }
                // the baseline: a hairline one step off the surface
                using (var pen = new Pen(Theme.Border))
                    g.DrawLine(pen, 0, baseY, Width, baseY);

                double max = 0;
                int maxAt = -1;
                for (int i = 0; i < n; i++)
                {
                    double v = Value(row, i);
                    if (v > 0 && v >= max) { max = v; maxAt = i; }
                }
                if (maxAt < 0) continue;
                SmoothingMode old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                for (int i = 0; i < n; i++)
                {
                    double v = Value(row, i);
                    if (v <= 0) continue;
                    RectangleF s = Slot(i);
                    float cw = Math.Min(s.Width, Ui.Px(24)), h = Math.Max(Ui.Px(2), (float)(PlotH * v / max));
                    var r = new RectangleF(s.X + (s.Width - cw) / 2, baseY - h, cw, h);
                    Color c = i == _hot && i != _sel ? Theme.Mix(Series, Theme.Text, 0.2f) : Series;
                    using (GraphicsPath p = TopRounded(r, Math.Min(Ui.Px(4), Math.Min(r.Width / 2, r.Height))))
                    using (var b = new SolidBrush(c))
                        g.FillPath(b, p);
                }
                g.SmoothingMode = old;
                // the highest column's value, above it
                string label = ValueLabel(row, max);
                Size ls = TextRenderer.MeasureText(label, Theme.Small, huge, one);
                RectangleF ms = Slot(maxAt);
                int lx = (int)Math.Max(0, Math.Min(Width - ls.Width, ms.X + ms.Width / 2 - ls.Width / 2f));
                TextRenderer.DrawText(g, label, Theme.Small, new Point(lx, plotTop - ls.Height - Ui.Px(1)), Theme.Text, one);
            }

            if (none)
                TextRenderer.DrawText(g, EmptyText, Theme.Small, new Rectangle(0, LabelH, Width, DatesTop - LabelH), Theme.Faint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);

            // dates: as under the strip, every seventh day back from today, and 今天
            if (n == Days)
            {
                string todayT = L.T("今天", "Today");
                Size todayS = TextRenderer.MeasureText(todayT, Theme.Small, huge, one);
                RectangleF last = Slot(Days - 1);
                int todayX = (int)Math.Min(Width - todayS.Width, last.X + last.Width / 2 - todayS.Width / 2f);
                TextRenderer.DrawText(g, todayT, Theme.Small, new Point(todayX, DatesTop), _sel == Days - 1 ? Theme.Text : Theme.Muted, one);
                for (int i = Days - 1 - 7; i >= 0; i -= 7)
                {
                    RectangleF r = Slot(i);
                    string label = dates[i].ToString("MM-dd");
                    Size ls = TextRenderer.MeasureText(label, Theme.Small, huge, one);
                    int lx = (int)Math.Max(0, r.X + r.Width / 2 - ls.Width / 2f);
                    if (lx + ls.Width > todayX - Ui.Px(8)) continue;
                    TextRenderer.DrawText(g, label, Theme.Small, new Point(lx, DatesTop), i == _sel ? Theme.Text : Theme.Faint, one);
                }
            }
        }

        /// <summary>A column: rounded at the data end (the top), square at the baseline.</summary>
        static GraphicsPath TopRounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            if (rad <= 0.5f) { p.AddRectangle(r); return p; }
            float d = rad * 2;
            p.AddLine(r.Left, r.Bottom, r.Left, r.Top + rad);
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddLine(r.Right, r.Top + rad, r.Right, r.Bottom);
            p.CloseFigure();
            return p;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int day = DayAt(e.Location);
            Cursor = day >= 0 ? Cursors.Hand : Cursors.Default;
            if (day == _hot) return;
            _hot = day;
            Invalidate();
            if (day < 0) { _tip.Hide(this); return; }
            string text = HistoryView.DayName(Dates[day]) + (day == Days - 1 ? L.T("（今天）", " (today)") : "") + "\n" + Tip(day);
            RectangleF r = Slot(day);
            _tip.Show(text, this, (int)r.X, DatesTop + SmallH + Ui.Px(6));
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int day = DayAt(e.Location);
            if (day < 0 || day == _sel) return;
            _sel = day;
            Invalidate();
            if (DayPicked != null) DayPicked(Dates[day]);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hot = -1;
            _tip.Hide(this);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _tip.Dispose();
            base.Dispose(disposing);
        }

        protected static string Percent(double p)
        {
            return (p >= 99.95 && p < 100 ? "99.9" : p.ToString(p >= 99 ? "0.0" : "0", CultureInfo.InvariantCulture)) + "%";
        }
    }
}
