using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SSDWatch.UI
{
    public enum TrayBadgeState
    {
        Normal = 0,
        Warning = 1,
        Critical = 2,
        Paused = 3
    }

    public static class TrayIconRenderer
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon CreateIcon(TrayBadgeState state, int size = 32)
        {
            using var bmp = new Bitmap(size, size);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color accent = state switch
            {
                TrayBadgeState.Warning => Color.FromArgb(245, 158, 11),
                TrayBadgeState.Critical => Color.FromArgb(220, 38, 38),
                TrayBadgeState.Paused => Color.FromArgb(148, 163, 184),
                _ => Color.FromArgb(37, 99, 235)
            };

            float pad = size * 0.08f;
            float w = size - pad * 2;
            float h = size - pad * 2;

            // Rounded SSD chassis
            using (var bgBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
            using (var borderPen = new Pen(accent, Math.Max(1.5f, size * 0.08f)))
            using (var path = CreateRoundedRect(new RectangleF(pad, pad + size * 0.06f, w, h * 0.84f), size * 0.14f))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            // Activity pulse line inside the SSD
            using (var pulsePen = new Pen(state == TrayBadgeState.Paused ? Color.LightGray : Color.FromArgb(56, 189, 248), Math.Max(1.4f, size * 0.08f)))
            {
                pulsePen.LineJoin = LineJoin.Round;
                pulsePen.StartCap = LineCap.Round;
                pulsePen.EndCap = LineCap.Round;

                float cy = size * 0.50f;
                PointF[] pts =
                {
                    new(size * 0.22f, cy),
                    new(size * 0.36f, cy),
                    new(size * 0.45f, size * 0.28f),
                    new(size * 0.56f, size * 0.68f),
                    new(size * 0.65f, cy),
                    new(size * 0.78f, cy)
                };
                g.DrawLines(pulsePen, pts);
            }

            // Status indicator dot on bottom-right for Warning/Critical
            if (state is TrayBadgeState.Warning or TrayBadgeState.Critical)
            {
                float dotSize = size * 0.34f;
                float dx = size - dotSize - 1;
                float dy = size - dotSize - 1;
                using var dotBrush = new SolidBrush(accent);
                using var dotPen = new Pen(Color.White, Math.Max(1f, size * 0.05f));
                g.FillEllipse(dotBrush, dx, dy, dotSize, dotSize);
                g.DrawEllipse(dotPen, dx, dy, dotSize, dotSize);
            }

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var temp = Icon.FromHandle(hIcon);
                return (Icon)temp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
