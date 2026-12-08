using SSDWatch.Models;
using System.Drawing.Drawing2D;

namespace SSDWatch.UI
{
    public sealed class WriteRateChartControl : Control
    {
        private IReadOnlyList<RateSamplePoint> _points = Array.Empty<RateSamplePoint>();
        private string _title = "Live SSD Write Rate";
        private double _warningThresholdMBps;
        private int _hoverIndex = -1;
        private readonly ToolTip _toolTip = new();
        private ThemePalette _palette = ThemePalette.Light;

        private float DpiScale => DeviceDpi / 96f;

        public WriteRateChartControl()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);

            BackColor = Color.FromArgb(248, 250, 252);
            Font = new Font("Segoe UI", 8.5f);
        }

        public void ApplyTheme(ThemePalette palette)
        {
            _palette = palette;
            BackColor = palette.WindowBg;
            Invalidate();
        }

        public void SetData(
            IReadOnlyList<RateSamplePoint> points,
            string title,
            double warningThresholdMBps = 0)
        {
            _points = points;
            _title = title;
            _warningThresholdMBps = warningThresholdMBps;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_points.Count == 0)
                return;

            var plot = GetPlotRect();
            if (!plot.Contains(e.Location))
            {
                if (_hoverIndex != -1)
                {
                    _hoverIndex = -1;
                    _toolTip.Hide(this);
                    Invalidate();
                }
                return;
            }

            float ratio = (e.X - plot.Left) / Math.Max(1f, plot.Width);
            int idx = Math.Clamp((int)Math.Round(ratio * (_points.Count - 1)), 0, _points.Count - 1);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                var pt = _points[idx];
                var localTime = DateTimeOffset.FromUnixTimeSeconds(pt.EpochSecond).ToLocalTime();
                double mbps = pt.BytesWritten / (1024.0 * 1024.0);
                _toolTip.Show(
                    $"{localTime:HH:mm:ss}  |  {mbps:F2} MB/s  ({pt.Operations} ops)",
                    this,
                    e.X + 12,
                    Math.Max(4, e.Y - 24),
                    2500);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverIndex = -1;
            _toolTip.Hide(this);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var bounds = ClientRectangle;
            if (bounds.Width < 40 * DpiScale || bounds.Height < 40 * DpiScale)
                return;

            // Card border
            using (var cardBrush = new SolidBrush(_palette.SurfaceBg))
            using (var borderPen = new Pen(_palette.Border))
            {
                g.FillRectangle(cardBrush, bounds);
                g.DrawRectangle(borderPen, 0, 0, bounds.Width - 1, bounds.Height - 1);
            }

            var plot = GetPlotRect();
            if (plot.Width <= 10 || plot.Height <= 10)
                return;

            // Downsample to pixel width if timeframe has many points (e.g. 1h = 3600)
            var display = Downsample(_points, Math.Max(30, (int)plot.Width / 2));

            double maxBps = 1024.0 * 1024.0; // min 1 MB/s scale
            double sumBps = 0;
            foreach (var p in display)
            {
                if (p.BytesPerSec > maxBps)
                    maxBps = p.BytesPerSec;
                sumBps += p.BytesPerSec;
            }
            double peakBps = display.Count > 0 ? display.Max(d => d.BytesPerSec) : 0;
            double avgBps = display.Count > 0 ? sumBps / display.Count : 0;
            maxBps *= 1.15;

            // Header text
            using (var titleFont = new Font(Font.FontFamily, 8.5f, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(_palette.TextPrimary))
            using (var metaBrush = new SolidBrush(_palette.TextSecondary))
            {
                g.DrawString(_title, titleFont, titleBrush, 10 * DpiScale, 6 * DpiScale);

                string meta = $"Peak: {FormatRate(peakBps)}  |  Avg: {FormatRate(avgBps)}";
                var metaSize = g.MeasureString(meta, Font);
                g.DrawString(meta, Font, metaBrush, Math.Max(160 * DpiScale, bounds.Width - metaSize.Width - 10 * DpiScale), 7 * DpiScale);
            }

            // Gridlines
            using (var gridPen = new Pen(_palette.GridLine))
            using (var axisBrush = new SolidBrush(_palette.TextSecondary))
            using (var axisFont = new Font(Font.FontFamily, 7.5f))
            {
                for (int i = 0; i <= 2; i++)
                {
                    float y = plot.Top + (plot.Height * i / 2f);
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    double valBps = maxBps * (1.0 - i / 2.0);
                    g.DrawString(FormatShortRate(valBps), axisFont, axisBrush, 6 * DpiScale, y - 7 * DpiScale);
                }
            }

            // Threshold dashed line if visible within 1.5x max scale
            if (_warningThresholdMBps > 0)
            {
                double threshBps = _warningThresholdMBps * 1024.0 * 1024.0;
                if (threshBps <= maxBps)
                {
                    float ty = plot.Bottom - (float)(threshBps / maxBps * plot.Height);
                    using var warnPen = new Pen(Color.FromArgb(180, 245, 158, 11), 1f) { DashStyle = DashStyle.Dash };
                    g.DrawLine(warnPen, plot.Left, ty, plot.Right, ty);
                }
            }

            if (display.Count < 2)
                return;

            var linePts = new PointF[display.Count];
            for (int i = 0; i < display.Count; i++)
            {
                float x = plot.Left + (plot.Width * i / (float)(display.Count - 1));
                float y = plot.Bottom - (float)(Math.Clamp(display[i].BytesPerSec / maxBps, 0, 1) * plot.Height);
                linePts[i] = new PointF(x, y);
            }

            // Area fill
            var areaPts = new PointF[linePts.Length + 2];
            areaPts[0] = new PointF(plot.Left, plot.Bottom);
            Array.Copy(linePts, 0, areaPts, 1, linePts.Length);
            areaPts[^1] = new PointF(plot.Right, plot.Bottom);

            Color lineColor = _palette.Accent;
            using (var areaBrush = new LinearGradientBrush(
                plot,
                Color.FromArgb(95, lineColor.R, lineColor.G, lineColor.B),
                Color.FromArgb(10, lineColor.R, lineColor.G, lineColor.B),
                LinearGradientMode.Vertical))
            {
                g.FillPolygon(areaBrush, areaPts);
            }

            // Line stroke
            using (var linePen = new Pen(lineColor, 1.8f))
            {
                g.DrawLines(linePen, linePts);
            }

            // Hover crosshair
            if (_hoverIndex >= 0 && _hoverIndex < _points.Count)
            {
                float hx = plot.Left + (plot.Width * _hoverIndex / (float)Math.Max(1, _points.Count - 1));
                using var hoverPen = new Pen(_palette.TextSecondary, 1f) { DashStyle = DashStyle.Dot };
                g.DrawLine(hoverPen, hx, plot.Top, hx, plot.Bottom);
            }
        }

        private RectangleF GetPlotRect()
        {
            float s = DpiScale;
            return new RectangleF(66 * s, 28 * s, Math.Max(10, Width - 76 * s), Math.Max(10, Height - 38 * s));
        }

        private static List<(double BytesPerSec, ulong Ops)> Downsample(
            IReadOnlyList<RateSamplePoint> points,
            int maxBuckets)
        {
            var result = new List<(double, ulong)>();
            if (points.Count == 0)
                return result;

            if (points.Count <= maxBuckets)
            {
                foreach (var p in points)
                    result.Add((p.BytesWritten, p.Operations));
                return result;
            }

            double step = points.Count / (double)maxBuckets;
            for (int i = 0; i < maxBuckets; i++)
            {
                int start = (int)(i * step);
                int end = Math.Min(points.Count, (int)((i + 1) * step));
                if (end <= start)
                    end = start + 1;

                double maxInSlice = 0;
                ulong ops = 0;
                for (int j = start; j < end && j < points.Count; j++)
                {
                    if (points[j].BytesWritten > maxInSlice)
                        maxInSlice = points[j].BytesWritten;
                    ops += points[j].Operations;
                }
                result.Add((maxInSlice, ops));
            }

            return result;
        }

        private static string FormatShortRate(double bps)
        {
            double mb = bps / (1024.0 * 1024.0);
            if (mb >= 100)
                return $"{mb:F0} MB/s";
            if (mb >= 1)
                return $"{mb:F1} MB/s";
            double kb = bps / 1024.0;
            return $"{kb:F0} KB/s";
        }

        private static string FormatRate(double bps)
        {
            if (bps <= 0)
                return "0 B/s";
            double mb = bps / (1024.0 * 1024.0);
            if (mb >= 1)
                return $"{mb:F2} MB/s";
            return $"{bps / 1024.0:F1} KB/s";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
