namespace SSDWatch.UI
{
    public sealed class ThemePalette
    {
        public bool IsDark { get; init; }

        public Color WindowBg { get; init; }
        public Color SurfaceBg { get; init; }
        public Color SurfaceAltBg { get; init; }
        public Color HeaderBg { get; init; }
        public Color Border { get; init; }
        public Color GridLine { get; init; }

        public Color TextPrimary { get; init; }
        public Color TextSecondary { get; init; }
        public Color Accent { get; init; }
        public Color SelectionBg { get; init; }
        public Color SelectionFg { get; init; }

        public Color InputBg { get; init; }
        public Color ButtonBg { get; init; }

        public Color SuccessText { get; init; }
        public Color WarningBg { get; init; }
        public Color WarningText { get; init; }
        public Color CriticalBg { get; init; }
        public Color CriticalText { get; init; }

        public static ThemePalette Light { get; } = new()
        {
            IsDark = false,
            WindowBg = Color.FromArgb(241, 245, 249),
            SurfaceBg = Color.White,
            SurfaceAltBg = Color.FromArgb(248, 250, 252),
            HeaderBg = Color.FromArgb(248, 250, 252),
            Border = Color.FromArgb(226, 232, 240),
            GridLine = Color.FromArgb(241, 245, 249),
            TextPrimary = Color.FromArgb(15, 23, 42),
            TextSecondary = Color.FromArgb(100, 116, 139),
            Accent = Color.FromArgb(37, 99, 235),
            SelectionBg = Color.FromArgb(219, 234, 254),
            SelectionFg = Color.FromArgb(15, 23, 42),
            InputBg = Color.White,
            ButtonBg = Color.FromArgb(248, 250, 252),
            SuccessText = Color.FromArgb(22, 163, 74),
            WarningBg = Color.FromArgb(254, 243, 199),
            WarningText = Color.FromArgb(146, 64, 14),
            CriticalBg = Color.FromArgb(254, 226, 226),
            CriticalText = Color.FromArgb(153, 27, 27)
        };

        public static ThemePalette Dark { get; } = new()
        {
            IsDark = true,
            WindowBg = Color.FromArgb(15, 23, 42),
            SurfaceBg = Color.FromArgb(30, 41, 59),
            SurfaceAltBg = Color.FromArgb(24, 34, 52),
            HeaderBg = Color.FromArgb(38, 51, 72),
            Border = Color.FromArgb(51, 65, 85),
            GridLine = Color.FromArgb(42, 55, 76),
            TextPrimary = Color.FromArgb(241, 245, 249),
            TextSecondary = Color.FromArgb(148, 163, 184),
            Accent = Color.FromArgb(56, 189, 248),
            SelectionBg = Color.FromArgb(30, 64, 175),
            SelectionFg = Color.FromArgb(248, 250, 252),
            InputBg = Color.FromArgb(15, 23, 42),
            ButtonBg = Color.FromArgb(51, 65, 85),
            SuccessText = Color.FromArgb(74, 222, 128),
            WarningBg = Color.FromArgb(69, 26, 3),
            WarningText = Color.FromArgb(252, 211, 77),
            CriticalBg = Color.FromArgb(69, 10, 10),
            CriticalText = Color.FromArgb(252, 165, 165)
        };
    }

    public sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        private readonly ThemePalette _p;
        public DarkMenuColorTable(ThemePalette palette) => _p = palette;

        public override Color MenuItemSelected => _p.SelectionBg;
        public override Color MenuItemBorder => _p.Border;
        public override Color MenuBorder => _p.Border;
        public override Color MenuItemSelectedGradientBegin => _p.SelectionBg;
        public override Color MenuItemSelectedGradientEnd => _p.SelectionBg;
        public override Color MenuStripGradientBegin => _p.SurfaceBg;
        public override Color MenuStripGradientEnd => _p.SurfaceBg;
        public override Color ToolStripDropDownBackground => _p.SurfaceBg;
        public override Color ImageMarginGradientBegin => _p.SurfaceAltBg;
        public override Color ImageMarginGradientMiddle => _p.SurfaceAltBg;
        public override Color ImageMarginGradientEnd => _p.SurfaceAltBg;
        public override Color SeparatorDark => _p.Border;
        public override Color SeparatorLight => _p.Border;
    }

    public sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly ThemePalette _p;
        public ThemedMenuRenderer(ThemePalette palette) : base(new DarkMenuColorTable(palette))
        {
            _p = palette;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = _p.TextPrimary;
            base.OnRenderItemText(e);
        }
    }
}
