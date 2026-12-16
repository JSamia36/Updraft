using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FreefallWindows
{
    /// <summary>
    /// Private Win32 / DWM / UxTheme helpers scoped to OverlayForm.cs so Win32.cs stays untouched.
    /// Safe on Windows 10 and Windows 11.
    /// </summary>
    internal static class OverlayNative
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;

        internal const uint DIB_RGB_COLORS = 0;
        internal const uint BI_RGB = 0;

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct UPDATELAYEREDWINDOWINFO
        {
            public int cbSize;
            public IntPtr hdcDst;
            public IntPtr pptDst;
            public IntPtr psize;
            public IntPtr hdcSrc;
            public IntPtr pptSrc;
            public int crKey;
            public IntPtr pblend;
            public int dwFlags;
            public IntPtr prcDirty;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        [DllImport("gdi32.dll", SetLastError = true)]
        internal static extern IntPtr CreateDIBSection(
            IntPtr hdc,
            ref BITMAPINFO pbmi,
            uint iUsage,
            out IntPtr ppvBits,
            IntPtr hSection,
            uint dwOffset);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UPDATELAYEREDWINDOWINFO pULWInfo);

        [DllImport("user32.dll")]
        internal static extern IntPtr MonitorFromPoint(Win32.POINT pt, uint dwFlags);

        public static bool ApplyRoundedCorners(IntPtr hwnd, Color? borderColor, bool darkMode = true)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                if (darkMode)
                {
                    int dark = 1;
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                }
            }
            catch { }

            bool roundedOk = false;
            try
            {
                int round = DWMWCP_ROUND;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                roundedOk = (hr == 0);
            }
            catch { }

            if (borderColor.HasValue)
            {
                ApplyBorderColor(hwnd, borderColor.Value);
            }
            return roundedOk;
        }

        public static void ApplyBorderColor(IntPtr hwnd, Color color)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int colorRef = color.R | (color.G << 8) | (color.B << 16);
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
            }
            catch { }
        }

        public static void ApplyDarkScrollbar(IntPtr hwnd)
        {
            ApplyScrollbarTheme(hwnd);
        }

        public static void ApplyScrollbarTheme(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                SetWindowTheme(hwnd, FreefallTheme.IsLight ? "Explorer" : "DarkMode_Explorer", null);
            }
            catch { }
        }

        public static void SetCaptureVisibility(IntPtr hwnd, bool visibleToCapture)
        {
            Win32.SetCaptureVisibility(hwnd, visibleToCapture);
        }
    }

    internal enum OverlayIconKind
    {
        None,
        Cursor,
        Highlighter,
        Pen,
        Box,
        Circle,
        Arrow,
        Undo,
        Clear,
        Close,
        BackArrow,
        NextArrow,
        Check,
        Speaker,
        Copy,
        Clarify,
        Fix
    }

    /// <summary>
    /// Custom-painted rounded dark button with crisp GDI+ vector icons, smooth hover/press states,
    /// custom disabled ink (never WinForms etched black text), zero focus dotted rect, and UseMnemonic = false.
    /// </summary>
    internal sealed class OverlayPillButton : Button
    {
        private bool _hovered;
        private bool _pressed;

        public OverlayIconKind IconKind = OverlayIconKind.None;
        public bool IconOnRight = false;
        public int CornerRadius = 7;
        public Color NormalBack = FreefallTheme.SurfaceElevated;
        public Color HoverBack = Color.Empty;
        public Color PressBack = Color.Empty;
        public Color DisabledBack = FreefallTheme.SurfaceSunken;
        public Color NormalFore = FreefallTheme.Ink;
        public Color DisabledFore = FreefallTheme.Ink3;
        public Color BorderColor = Color.Empty;

        public OverlayPillButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            TabStop = false;
            UseMnemonic = false;
        }

        protected override bool ShowFocusCues { get { return false; } }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            _pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            if (_pressed)
            {
                _pressed = false;
                Invalidate();
            }
            base.OnMouseUp(mevent);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled)
            {
                _hovered = false;
                _pressed = false;
                Cursor = Cursors.Default;
            }
            else
            {
                Cursor = Cursors.Hand;
            }
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics g = pevent.Graphics;
            Color parentBg = Parent != null ? Parent.BackColor : FreefallTheme.Surface;
            g.Clear(parentBg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg;
            Color fg;
            bool veryLightBg = FreefallTheme.IsLight && NormalBack.R > 225 && NormalBack.G > 225 && NormalBack.B > 225;
            if (!Enabled)
            {
                bg = DisabledBack;
                fg = DisabledFore;
            }
            else if (_pressed)
            {
                bg = PressBack != Color.Empty ? PressBack : AdjustBrightness(NormalBack, veryLightBg ? -20 : -14);
                fg = NormalFore;
            }
            else if (_hovered)
            {
                bg = HoverBack != Color.Empty ? HoverBack : AdjustBrightness(NormalBack, veryLightBg ? -10 : 18);
                fg = NormalFore;
            }
            else
            {
                bg = NormalBack;
                fg = NormalFore;
            }

            RectangleF rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1.5f), Math.Max(1f, Height - 1.5f));
            using (var path = MonitorOverlayWindow.RoundedRectF(rect, CornerRadius))
            using (var brush = new SolidBrush(bg))
            {
                g.FillPath(brush, path);
                if (BorderColor != Color.Empty)
                {
                    using (var pen = new Pen(Enabled ? BorderColor : FreefallTheme.Hairline, 1f))
                    {
                        g.DrawPath(pen, path);
                    }
                }
                else if (Enabled && _hovered)
                {
                    Color hoverBorder = FreefallTheme.IsLight
                        ? FreefallTheme.Hairline
                        : Color.FromArgb(44, 255, 255, 255);
                    using (var pen = new Pen(hoverBorder, 1f))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }

            bool hasIcon = IconKind != OverlayIconKind.None;
            bool hasText = !string.IsNullOrEmpty(Text);
            float iconSize = hasText ? 12f : 13f;
            float gap = (hasIcon && hasText) ? 5f : 0f;

            SizeF textSize = SizeF.Empty;
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = StringAlignment.Near;
                sf.LineAlignment = StringAlignment.Center;
                sf.HotkeyPrefix = HotkeyPrefix.None;

                if (hasText)
                {
                    textSize = g.MeasureString(Text, Font, 400, sf);
                }

                float totalW = (hasIcon ? iconSize : 0f) + gap + (hasText ? textSize.Width : 0f);
                float startX = (Width - totalW) / 2f;
                float cy = Height / 2f;

                if (hasIcon && !IconOnRight)
                {
                    DrawVectorIcon(g, IconKind, new RectangleF(startX, cy - iconSize / 2f, iconSize, iconSize), fg);
                    startX += iconSize + gap;
                }

                if (hasText)
                {
                    using (var txtBrush = new SolidBrush(fg))
                    {
                        g.DrawString(Text, Font, txtBrush, new RectangleF(startX, 0f, textSize.Width + 4f, Height), sf);
                    }
                    startX += textSize.Width + gap;
                }

                if (hasIcon && IconOnRight)
                {
                    DrawVectorIcon(g, IconKind, new RectangleF(startX, cy - iconSize / 2f, iconSize, iconSize), fg);
                }
            }
        }

        internal static Color AdjustBrightness(Color c, int delta)
        {
            int r = Math.Max(0, Math.Min(255, c.R + delta));
            int g = Math.Max(0, Math.Min(255, c.G + delta));
            int b = Math.Max(0, Math.Min(255, c.B + delta));
            return Color.FromArgb(c.A, r, g, b);
        }

        internal static void DrawVectorIcon(Graphics g, OverlayIconKind kind, RectangleF r, Color color)
        {
            float x = r.X;
            float y = r.Y;
            float w = r.Width;
            float h = r.Height;

            using (var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var fill = new SolidBrush(color))
            {
                switch (kind)
                {
                    case OverlayIconKind.Cursor:
                    {
                        PointF[] pts = new[]
                        {
                            new PointF(x + w * 0.18f, y + h * 0.10f),
                            new PointF(x + w * 0.18f, y + h * 0.86f),
                            new PointF(x + w * 0.42f, y + h * 0.65f),
                            new PointF(x + w * 0.62f, y + h * 0.90f),
                            new PointF(x + w * 0.74f, y + h * 0.82f),
                            new PointF(x + w * 0.54f, y + h * 0.58f),
                            new PointF(x + w * 0.84f, y + h * 0.56f)
                        };
                        g.FillPolygon(fill, pts);
                        break;
                    }
                    case OverlayIconKind.Highlighter:
                    {
                        PointF[] body = new[]
                        {
                            new PointF(x + w * 0.62f, y + h * 0.10f),
                            new PointF(x + w * 0.90f, y + h * 0.38f),
                            new PointF(x + w * 0.46f, y + h * 0.82f),
                            new PointF(x + w * 0.18f, y + h * 0.54f)
                        };
                        g.DrawPolygon(pen, body);
                        g.DrawLine(pen, x + w * 0.12f, y + h * 0.88f, x + w * 0.86f, y + h * 0.88f);
                        break;
                    }
                    case OverlayIconKind.Pen:
                    {
                        g.DrawLine(pen, x + w * 0.20f, y + h * 0.80f, x + w * 0.82f, y + h * 0.18f);
                        PointF[] nib = new[]
                        {
                            new PointF(x + w * 0.12f, y + h * 0.88f),
                            new PointF(x + w * 0.34f, y + h * 0.82f),
                            new PointF(x + w * 0.18f, y + h * 0.66f)
                        };
                        g.FillPolygon(fill, nib);
                        break;
                    }
                    case OverlayIconKind.Box:
                    {
                        using (var p = MonitorOverlayWindow.RoundedRectF(new RectangleF(x + 1.5f, y + 2f, w - 3f, h - 4f), 2.2f))
                        {
                            g.DrawPath(pen, p);
                        }
                        break;
                    }
                    case OverlayIconKind.Circle:
                    {
                        g.DrawEllipse(pen, x + 1.5f, y + 1.5f, w - 3f, h - 3f);
                        break;
                    }
                    case OverlayIconKind.Arrow:
                    {
                        g.DrawLine(pen, x + w * 0.18f, y + h * 0.82f, x + w * 0.82f, y + h * 0.18f);
                        g.DrawLine(pen, x + w * 0.42f, y + h * 0.18f, x + w * 0.82f, y + h * 0.18f);
                        g.DrawLine(pen, x + w * 0.82f, y + h * 0.18f, x + w * 0.82f, y + h * 0.58f);
                        break;
                    }
                    case OverlayIconKind.Undo:
                    {
                        g.DrawArc(pen, x + w * 0.18f, y + h * 0.34f, w * 0.68f, h * 0.56f, 215f, 185f);
                        g.DrawLine(pen, x + w * 0.16f, y + h * 0.42f, x + w * 0.16f, y + h * 0.16f);
                        g.DrawLine(pen, x + w * 0.16f, y + h * 0.42f, x + w * 0.44f, y + h * 0.42f);
                        break;
                    }
                    case OverlayIconKind.Clear:
                    {
                        g.DrawLine(pen, x + w * 0.16f, y + h * 0.26f, x + w * 0.84f, y + h * 0.26f);
                        g.DrawLine(pen, x + w * 0.38f, y + h * 0.14f, x + w * 0.62f, y + h * 0.14f);
                        g.DrawRectangle(pen, x + w * 0.26f, y + h * 0.28f, w * 0.48f, h * 0.58f);
                        g.DrawLine(pen, x + w * 0.42f, y + h * 0.44f, x + w * 0.42f, y + h * 0.72f);
                        g.DrawLine(pen, x + w * 0.58f, y + h * 0.44f, x + w * 0.58f, y + h * 0.72f);
                        break;
                    }
                    case OverlayIconKind.Close:
                    {
                        float pad = w * 0.22f;
                        g.DrawLine(pen, x + pad, y + pad, x + w - pad, y + h - pad);
                        g.DrawLine(pen, x + w - pad, y + pad, x + pad, y + h - pad);
                        break;
                    }
                    case OverlayIconKind.BackArrow:
                    {
                        float midY = y + h * 0.5f;
                        g.DrawLine(pen, x + w * 0.84f, midY, x + w * 0.20f, midY);
                        g.DrawLine(pen, x + w * 0.48f, y + h * 0.22f, x + w * 0.20f, midY);
                        g.DrawLine(pen, x + w * 0.48f, y + h * 0.78f, x + w * 0.20f, midY);
                        break;
                    }
                    case OverlayIconKind.NextArrow:
                    {
                        float midY = y + h * 0.5f;
                        g.DrawLine(pen, x + w * 0.16f, midY, x + w * 0.80f, midY);
                        g.DrawLine(pen, x + w * 0.52f, y + h * 0.22f, x + w * 0.80f, midY);
                        g.DrawLine(pen, x + w * 0.52f, y + h * 0.78f, x + w * 0.80f, midY);
                        break;
                    }
                    case OverlayIconKind.Check:
                    {
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + w * 0.16f, y + h * 0.54f),
                            new PointF(x + w * 0.42f, y + h * 0.78f),
                            new PointF(x + w * 0.86f, y + h * 0.24f)
                        });
                        break;
                    }
                    case OverlayIconKind.Speaker:
                    {
                        PointF[] cone = new[]
                        {
                            new PointF(x + w * 0.10f, y + h * 0.38f),
                            new PointF(x + w * 0.30f, y + h * 0.38f),
                            new PointF(x + w * 0.54f, y + h * 0.18f),
                            new PointF(x + w * 0.54f, y + h * 0.82f),
                            new PointF(x + w * 0.30f, y + h * 0.62f),
                            new PointF(x + w * 0.10f, y + h * 0.62f)
                        };
                        g.FillPolygon(fill, cone);
                        g.DrawArc(pen, x + w * 0.52f, y + h * 0.30f, w * 0.24f, h * 0.40f, -55f, 110f);
                        g.DrawArc(pen, x + w * 0.58f, y + h * 0.16f, w * 0.34f, h * 0.68f, -55f, 110f);
                        break;
                    }
                    case OverlayIconKind.Copy:
                    {
                        using (var back = MonitorOverlayWindow.RoundedRectF(new RectangleF(x + w * 0.32f, y + h * 0.14f, w * 0.54f, h * 0.58f), 1.8f))
                        using (var front = MonitorOverlayWindow.RoundedRectF(new RectangleF(x + w * 0.14f, y + h * 0.32f, w * 0.54f, h * 0.58f), 1.8f))
                        {
                            g.DrawPath(pen, back);
                            g.DrawPath(pen, front);
                        }
                        break;
                    }
                    case OverlayIconKind.Clarify:
                    {
                        // Crisp rounded speech bubble with question mark dot
                        using (var bubble = MonitorOverlayWindow.RoundedRectF(new RectangleF(x + w * 0.10f, y + h * 0.14f, w * 0.80f, h * 0.58f), 2.4f))
                        {
                            g.DrawPath(pen, bubble);
                        }
                        g.DrawLine(pen, x + w * 0.30f, y + h * 0.72f, x + w * 0.22f, y + h * 0.90f);
                        g.DrawLine(pen, x + w * 0.22f, y + h * 0.90f, x + w * 0.48f, y + h * 0.72f);
                        g.FillEllipse(fill, x + w * 0.34f, y + h * 0.38f, 1.8f, 1.8f);
                        g.FillEllipse(fill, x + w * 0.50f, y + h * 0.38f, 1.8f, 1.8f);
                        g.FillEllipse(fill, x + w * 0.66f, y + h * 0.38f, 1.8f, 1.8f);
                        break;
                    }
                    case OverlayIconKind.Fix:
                    {
                        // Crisp lightning bolt glyph for 1-click "Fix it"
                        var bolt = new[]
                        {
                            new PointF(x + w * 0.58f, y + h * 0.08f),
                            new PointF(x + w * 0.22f, y + h * 0.54f),
                            new PointF(x + w * 0.48f, y + h * 0.54f),
                            new PointF(x + w * 0.40f, y + h * 0.92f),
                            new PointF(x + w * 0.78f, y + h * 0.44f),
                            new PointF(x + w * 0.52f, y + h * 0.44f)
                        };
                        g.FillPolygon(fill, bolt);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Crisp circular color swatch button for EpicPenDock with animated ring selection & hover cue.
    /// </summary>
    internal sealed class ColorSwatchButton : Button
    {
        private bool _hovered;
        public Color SwatchColor = FreefallTheme.Yellow;
        public bool Selected = false;

        public ColorSwatchButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            TabStop = false;
            UseMnemonic = false;
        }

        protected override bool ShowFocusCues { get { return false; } }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics g = pevent.Graphics;
            Color parentBg = Parent != null ? Parent.BackColor : FreefallTheme.Surface;
            g.Clear(parentBg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float cx = Width / 2f;
            float cy = Height / 2f;

            if (Selected)
            {
                Color selRing = FreefallTheme.IsLight ? FreefallTheme.Ink : Color.White;
                using (var ring = new Pen(selRing, 1.8f))
                {
                    g.DrawEllipse(ring, cx - 8.5f, cy - 8.5f, 17f, 17f);
                }
                using (var fill = new SolidBrush(SwatchColor))
                {
                    g.FillEllipse(fill, cx - 5.5f, cy - 5.5f, 11f, 11f);
                }
            }
            else
            {
                if (_hovered)
                {
                    Color hovRing = FreefallTheme.IsLight
                        ? Color.FromArgb(135, FreefallTheme.Ink.R, FreefallTheme.Ink.G, FreefallTheme.Ink.B)
                        : Color.FromArgb(145, 255, 255, 255);
                    using (var ring = new Pen(hovRing, 1.4f))
                    {
                        g.DrawEllipse(ring, cx - 8.2f, cy - 8.2f, 16.4f, 16.4f);
                    }
                }
                using (var fill = new SolidBrush(SwatchColor))
                {
                    g.FillEllipse(fill, cx - 6.5f, cy - 6.5f, 13f, 13f);
                }
            }
        }
    }

    /// <summary>
    /// True 32-bit per-pixel alpha layered window (UpdateLayeredWindow + AC_SRC_ALPHA)
    /// covering one physical monitor. Supports:
    /// - 60 FPS Freefall Drop buddy (flight, trail, shimmer, mic rings, ripple, curved speech bubble, interactive Stop pill)
    /// - AI Guide & Dry-run annotations (translucent highlighter fills, circles, arrows, inspect dashed rect, text, fading marks, window clipping)
    /// - Interactive Epic Pen mode (user can highlight/draw/circle/arrow directly on screen)
    /// </summary>
    public sealed class MonitorOverlayWindow : Form
    {
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int WM_MOUSEWHEEL = 0x020A;
        private static readonly IntPtr MA_NOACTIVATE = new IntPtr(3);

        private readonly DisplayInfo _display;
        private readonly Rectangle _winBounds;
        private readonly OverlayForm _owner;
        private Bitmap _surface;
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _hDib = IntPtr.Zero;
        private IntPtr _oldBitmap = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private IntPtr _ulwBuf = IntPtr.Zero;
        private int _surfaceWidth;
        private int _surfaceHeight;
        private bool _hasDibSection = false;
        private bool _hasCompletedInitialFullPush = false;
        private bool _needsFullPush = true;
        private bool _lastDrawModeActive = false;
        private bool _hadVisibleBubble = false;
        private bool _hadMarks = false;
        private Rectangle _prevBuddyRect = Rectangle.Empty;
        private Rectangle _prevStaticRect = Rectangle.Empty;
        private string _lastStaticSig = "";
        private Rectangle _cachedWorkGlobal = Rectangle.Empty;
        private int _workCacheTick = 0;

        private bool _clickThrough = true;
        private bool _visibleToCapture = true;
        private string _lastRenderSig = "";
        private bool _wasEmpty = true;

        internal Rectangle LastPillRect { get; private set; }
        internal Rectangle LastStopBtnRect { get; private set; }
        internal bool IsClickThrough { get { return _clickThrough; } }

        public DisplayInfo DisplayInfo { get { return _display; } }
        internal Rectangle WindowBounds { get { return _winBounds; } }

        public MonitorOverlayWindow(DisplayInfo display, OverlayForm owner, bool visibleToCapture = true)
        {
            _display = display;
            _owner = owner;
            _visibleToCapture = visibleToCapture;
            _winBounds = ComputeOverlayWindowBounds(display);

            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            _ulwBuf = Marshal.AllocHGlobal(128);
            Bounds = _winBounds;
            EnsureSurface(_winBounds.Width, _winBounds.Height);

            MouseDown += OnOverlayMouseDown;
            MouseMove += OnOverlayMouseMove;
            MouseUp += OnOverlayMouseUp;
        }

        private static Rectangle QueryMonitorWorkingArea(DisplayInfo display, IntPtr hwnd)
        {
            Rectangle monGlobal = new Rectangle(display.X, display.Y, Math.Max(1, display.Width), Math.Max(1, display.Height));
            Rectangle work = Rectangle.Empty;

            try
            {
                IntPtr hMon;
                if (hwnd != IntPtr.Zero)
                {
                    hMon = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
                }
                else
                {
                    var centerPt = new Win32.POINT
                    {
                        X = monGlobal.Left + monGlobal.Width / 2,
                        Y = monGlobal.Top + monGlobal.Height / 2
                    };
                    hMon = OverlayNative.MonitorFromPoint(centerPt, Win32.MONITOR_DEFAULTTONEAREST);
                }
                if (hMon != IntPtr.Zero)
                {
                    var mi = new Win32.MONITORINFOEX();
                    mi.cbSize = Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                    if (Win32.GetMonitorInfo(hMon, ref mi))
                    {
                        Rectangle rcMon = new Rectangle(
                            mi.rcMonitor.Left,
                            mi.rcMonitor.Top,
                            mi.rcMonitor.Right - mi.rcMonitor.Left,
                            mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                        if (rcMon == monGlobal)
                        {
                            work = new Rectangle(
                                mi.rcWork.Left,
                                mi.rcWork.Top,
                                Math.Max(1, mi.rcWork.Right - mi.rcWork.Left),
                                Math.Max(1, mi.rcWork.Bottom - mi.rcWork.Top));
                        }
                    }
                }
            }
            catch { }

            if (work.IsEmpty)
            {
                try
                {
                    Screen matched = null;
                    Screen[] all = Screen.AllScreens;
                    if (!string.IsNullOrEmpty(display.DeviceName))
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            if (string.Equals(all[i].DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                matched = all[i];
                                break;
                            }
                        }
                    }
                    if (matched == null)
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            if (all[i].Bounds == monGlobal)
                            {
                                matched = all[i];
                                break;
                            }
                        }
                    }
                    if (matched == null)
                    {
                        matched = Screen.FromPoint(new Point(monGlobal.Left + monGlobal.Width / 2, monGlobal.Top + monGlobal.Height / 2));
                    }
                    if (matched != null)
                    {
                        work = matched.WorkingArea;
                    }
                }
                catch { }
            }

            Rectangle clamped = work.IsEmpty ? monGlobal : Rectangle.Intersect(work, monGlobal);
            if (clamped.Width < 64 || clamped.Height < 64) clamped = monGlobal;
            return clamped;
        }

        internal static Rectangle ComputeOverlayWindowBounds(DisplayInfo display)
        {
            int monW = Math.Max(1, display.Width);
            int monH = Math.Max(1, display.Height);
            Rectangle monGlobal = new Rectangle(display.X, display.Y, monW, monH);

            Rectangle winBounds = QueryMonitorWorkingArea(display, IntPtr.Zero);
            winBounds = Rectangle.Intersect(winBounds, monGlobal);
            if (winBounds.Width < 1 || winBounds.Height < 1)
            {
                winBounds = monGlobal;
            }

            // Windows fullscreen-heuristic guard: Explorer demotes Shell_TrayWnd from TopMost
            // whenever any visible borderless TopMost window covers the entire monitor rect
            // (Width >= monW && Height >= monH). Shrink height by 1px when WorkingArea equals
            // the full monitor (e.g., auto-hide taskbar or secondary monitor without a taskbar).
            if (winBounds.Width >= monW && winBounds.Height >= monH)
            {
                winBounds = new Rectangle(winBounds.X, winBounds.Y, winBounds.Width, Math.Max(1, monH - 1));
            }
            return winBounds;
        }

        private void EnsureSurface(int width, int height)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            if (_surface != null && _surfaceWidth == w && _surfaceHeight == h) return;

            ReleaseSurface();
            _surfaceWidth = w;
            _surfaceHeight = h;
            _hasCompletedInitialFullPush = false;
            _needsFullPush = true;
            _prevBuddyRect = Rectangle.Empty;
            _prevStaticRect = Rectangle.Empty;
            _lastRenderSig = "";
            _lastStaticSig = "";

            IntPtr screenDc = IntPtr.Zero;
            try
            {
                screenDc = Win32.GetDC(IntPtr.Zero);
                _memDc = Win32.CreateCompatibleDC(screenDc);
                if (_memDc != IntPtr.Zero)
                {
                    var bmi = new OverlayNative.BITMAPINFO();
                    bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(OverlayNative.BITMAPINFOHEADER));
                    bmi.bmiHeader.biWidth = w;
                    bmi.bmiHeader.biHeight = -h; // Top-down 32bpp DIB so GDI+ Bitmap stride matches directly
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = OverlayNative.BI_RGB;

                    IntPtr bits;
                    _hDib = OverlayNative.CreateDIBSection(_memDc, ref bmi, OverlayNative.DIB_RGB_COLORS, out bits, IntPtr.Zero, 0);
                    if (_hDib != IntPtr.Zero && bits != IntPtr.Zero)
                    {
                        _dibBits = bits;
                        _oldBitmap = Win32.SelectObject(_memDc, _hDib);
                        _surface = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _dibBits);
                        _hasDibSection = true;
                        return;
                    }
                }
            }
            catch
            {
                // Fall back to managed Bitmap below
            }
            finally
            {
                if (screenDc != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, screenDc);
            }

            ReleaseSurface();
            _surfaceWidth = w;
            _surfaceHeight = h;
            _surface = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _hasDibSection = false;
        }

        private void ReleaseSurface()
        {
            if (_surface != null)
            {
                try { _surface.Dispose(); } catch { }
                _surface = null;
            }
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero)
                {
                    try { Win32.SelectObject(_memDc, _oldBitmap); } catch { }
                    _oldBitmap = IntPtr.Zero;
                }
                if (_hDib != IntPtr.Zero)
                {
                    try { Win32.DeleteObject(_hDib); } catch { }
                    _hDib = IntPtr.Zero;
                }
                try { Win32.DeleteDC(_memDc); } catch { }
                _memDc = IntPtr.Zero;
            }
            else if (_hDib != IntPtr.Zero)
            {
                try { Win32.DeleteObject(_hDib); } catch { }
                _hDib = IntPtr.Zero;
            }
            _dibBits = IntPtr.Zero;
            _hasDibSection = false;
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            _workCacheTick = 0;
            if (!IsDisposed && Width > 0 && Height > 0 && (Width != _surfaceWidth || Height != _surfaceHeight))
            {
                EnsureSurface(Width, Height);
                if (IsHandleCreated)
                {
                    PushTransparentClearFrame();
                }
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Layered window pixels are pushed exclusively via UpdateLayeredWindow / UpdateLayeredWindowIndirect.
            // Never let WinForms erase with default BackColor, which can flash an opaque rectangle.
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // No-op: layered surface is managed by RenderFrame + PushLayeredDirtyRect.
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND)
            {
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = MA_NOACTIVATE;
                return;
            }
            if (m.Msg == WM_MOUSEWHEEL && _owner != null && _owner.ActiveTool != PenTool.Cursor)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    _owner.AdjustStrokeWidth(delta > 0 ? 1 : -1);
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            OverlayNative.SetCaptureVisibility(Handle, _visibleToCapture);
            PushTransparentClearFrame();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!_hasCompletedInitialFullPush)
            {
                PushTransparentClearFrame();
            }
        }

        private void PushTransparentClearFrame()
        {
            if (!IsHandleCreated || IsDisposed) return;
            EnsureSurface(Math.Max(1, _winBounds.Width), Math.Max(1, _winBounds.Height));
            if (_surface == null) return;

            try
            {
                using (var g = Graphics.FromImage(_surface))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    using (var clearBrush = new SolidBrush(Color.FromArgb(0, 0, 0, 0)))
                    {
                        g.FillRectangle(clearBrush, 0, 0, _surfaceWidth, _surfaceHeight);
                    }
                }
                PushLayeredDirtyRect(new Rectangle(0, 0, _surfaceWidth, _surfaceHeight), true);
                _prevBuddyRect = Rectangle.Empty;
                _prevStaticRect = Rectangle.Empty;
                _wasEmpty = true;
                _hadVisibleBubble = false;
                _hadMarks = false;
                _lastRenderSig = "";
                _lastStaticSig = "";
                _needsFullPush = false;
            }
            catch { }
        }

        internal Rectangle GetGlobalWorkingArea()
        {
            int nowTick = Environment.TickCount;
            if (!_cachedWorkGlobal.IsEmpty && unchecked(nowTick - _workCacheTick) < 250)
            {
                return _cachedWorkGlobal;
            }

            IntPtr hwnd = (IsHandleCreated && !IsDisposed) ? Handle : IntPtr.Zero;
            Rectangle clamped = QueryMonitorWorkingArea(_display, hwnd);
            _cachedWorkGlobal = clamped;
            _workCacheTick = nowTick;
            return clamped;
        }

        private Rectangle GetLocalWorkingArea(int sw, int sh)
        {
            Rectangle monLocal = new Rectangle(0, 0, Math.Max(1, sw), Math.Max(1, sh));
            Rectangle workGlobal = GetGlobalWorkingArea();
            Rectangle local = Rectangle.Intersect(
                new Rectangle(workGlobal.X - _winBounds.X, workGlobal.Y - _winBounds.Y, workGlobal.Width, workGlobal.Height),
                monLocal);
            if (local.Width < 64 || local.Height < 64) return monLocal;
            return local;
        }

        public void SetVisibleToCapture(bool visible)
        {
            _visibleToCapture = visible;
            if (IsHandleCreated)
            {
                OverlayNative.SetCaptureVisibility(Handle, visible);
            }
        }

        public void SetClickThrough(bool clickThrough)
        {
            SetClickThrough(clickThrough, false, false);
        }

        internal void SetClickThrough(bool clickThrough, bool isPillHover, bool overStopBtn)
        {
            if (_clickThrough != clickThrough)
            {
                _clickThrough = clickThrough;
                if (IsHandleCreated)
                {
                    Win32.SetClickThrough(Handle, clickThrough);
                }
            }
            if (IsHandleCreated)
            {
                Cursor desired = clickThrough
                    ? Cursors.Default
                    : (isPillHover ? (overStopBtn ? Cursors.Hand : Cursors.Default) : Cursors.Cross);
                if (Cursor != desired) Cursor = desired;
            }
        }

        public bool VerifyClickThroughStyles()
        {
            int ex = Win32.GetWindowLong(Handle, Win32.GWL_EXSTYLE);
            int mask = Win32.WS_EX_TRANSPARENT | Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE;
            return (ex & mask) == mask;
        }

        private void OnOverlayMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Point globalPt = new Point(e.X + _winBounds.X, e.Y + _winBounds.Y);
                if (_owner.ActiveTool == PenTool.Cursor)
                {
                    _owner.HandlePillMouseDown(globalPt);
                    SetClickThrough(true, false, false);
                }
                else
                {
                    _owner.HandleDrawMouseDown(globalPt);
                }
            }
        }

        private void OnOverlayMouseMove(object sender, MouseEventArgs e)
        {
            Point globalPt = new Point(e.X + _winBounds.X, e.Y + _winBounds.Y);
            if (_owner.ActiveTool == PenTool.Cursor)
            {
                if (!_clickThrough)
                {
                    bool inWork = GetGlobalWorkingArea().Contains(globalPt);
                    bool overStop = inWork && !LastStopBtnRect.IsEmpty && Rectangle.Inflate(LastStopBtnRect, 3, 3).Contains(globalPt);
                    if (!overStop)
                    {
                        SetClickThrough(true, false, false);
                    }
                }
                return;
            }
            if ((e.Button & MouseButtons.Left) != 0)
            {
                _owner.HandleDrawMouseMove(globalPt);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_owner != null && _owner.ActiveTool == PenTool.Cursor && !_clickThrough)
            {
                SetClickThrough(true, false, false);
            }
        }

        private void OnOverlayMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _owner.ActiveTool != PenTool.Cursor)
            {
                _owner.HandleDrawMouseUp(new Point(e.X + _winBounds.X, e.Y + _winBounds.Y));
            }
        }

        public void RenderFrame(BuddyAnimator buddy, List<ScreenMark> marks, ScreenMark activeDraft, bool drawModeActive, long marksRev)
        {
            RenderFrame(buddy, marks, activeDraft, drawModeActive, marksRev, null, "", false, 0f, Point.Empty, 0.0, DateTime.UtcNow);
        }

        internal void RenderFrame(
            BuddyAnimator buddy,
            List<ScreenMark> marks,
            ScreenMark activeDraft,
            bool drawModeActive,
            long marksRev,
            List<Rectangle> globalClipRects,
            string privateBoundaryLabel,
            bool hoveringStopBtn,
            float strokeHudWidth,
            Point strokeHudGlobalPt,
            double strokeHudAlpha,
            DateTime nowUtc)
        {
            if (!IsHandleCreated || IsDisposed) return;
            EnsureSurface(Math.Max(1, _winBounds.Width), Math.Max(1, _winBounds.Height));
            if (_surface == null) return;

            int ox = _winBounds.X;
            int oy = _winBounds.Y;
            int sw = _surfaceWidth;
            int sh = _surfaceHeight;
            Rectangle monitorRect = new Rectangle(0, 0, sw, sh);
            Rectangle workLocal = GetLocalWorkingArea(sw, sh);
            float scale = (float)Math.Max(1.0, Math.Min(3.0, _display.Scale));
            bool buddyHere = false;
            string buddySig = "none";
            bool pillActiveHere = false;
            bool hasVisibleBubbleNow = false;

            var localHighlightRects = new List<Rectangle>();
            for (int i = 0; i < marks.Count; i++)
            {
                var mk = marks[i];
                if (mk == null || mk.ComputeAlpha(nowUtc) <= 0.005f) continue;
                if (mk.Kind == MarkKind.Highlight && mk.Rect.Width >= 2 && mk.Rect.Height >= 2)
                {
                    int hpad = (int)Math.Ceiling(6f * scale);
                    Rectangle lr = Rectangle.Inflate(new Rectangle(mk.Rect.X - ox, mk.Rect.Y - oy, mk.Rect.Width, mk.Rect.Height), hpad, hpad);
                    if (lr.IntersectsWith(monitorRect)) localHighlightRects.Add(lr);
                }
            }
            bool hasActiveHighlights = localHighlightRects.Count > 0;

            if (buddy != null && buddy.ShowBuddy)
            {
                float lx = buddy.Tip.X - ox;
                float ly = buddy.Tip.Y - oy;
                float marginX = 340f * scale;
                float marginY = 180f * scale;
                bool tipHere = lx >= -marginX && ly >= -marginY && lx <= sw + marginX && ly <= sh + marginY;
                bool activeAnim = buddy.Flight != null || buddy.RipplePoint.HasValue || buddy.BurstStart.HasValue;
                buddyHere = tipHere || activeAnim;
                if (buddyHere)
                {
                    pillActiveHere = tipHere && ShouldShowDropPill(buddy, hasActiveHighlights);
                    int bx = (int)Math.Round(lx);
                    int by = (int)Math.Round(ly);
                    int br = (buddy.State == BuddyState.Idle && !activeAnim)
                        ? (int)Math.Round(buddy.Breath * 10)
                        : (int)Math.Round(buddy.Breath * 20);
                    int ml = (int)Math.Round(buddy.MicLevel * 30);
                    int shim = (buddy.State == BuddyState.Thinking && !BuddyMotion.IsReducedMotionEnabled())
                        ? (int)((buddy.Now * 60) % 1000)
                        : 0;
                    int lpulse = buddy.State == BuddyState.Listening ? (int)((buddy.Now * 30) % 1000) : 0;
                    int sblend = (int)Math.Round(buddy.StateBlend * 30);
                    int sqx = (int)Math.Round(buddy.SquishScaleX * 100);
                    int sqy = (int)Math.Round(buddy.SquishScaleY * 100);
                    BuddyBubble curBubble = buddy.Bubble;
                    string btxt = curBubble != null ? curBubble.VisibleText(buddy.Now) : "";
                    double rawBop = curBubble != null ? curBubble.Opacity(buddy.Now) : 0.0;
                    int bop = curBubble != null ? (int)Math.Round(rawBop * 100) : 0;
                    hasVisibleBubbleNow = curBubble != null && rawBop > 0.02 && (!string.IsNullOrWhiteSpace(btxt) || curBubble.IsTranscript);
                    int caret = (curBubble != null && curBubble.IsTranscript && bop >= 99) ? ((buddy.Now % 1.0) < 0.5 ? 1 : 0) : 0;
                    buddySig = bx + "," + by + "," + (int)buddy.State + "," + (int)buddy.PreviousState + "," + sblend + "," +
                               sqx + "," + sqy + "," + buddy.LabelText + "," + br + "," + ml + "," + shim + "," + lpulse + "," +
                               (activeAnim ? ((int)(buddy.Now * 60)).ToString() : "0") + "," + btxt.Length + "," + bop + "," + caret + "," +
                               (hoveringStopBtn ? "H" : "N") + "," + (pillActiveHere ? "P1" : "P0") + "," + localHighlightRects.Count + "," +
                               workLocal.Left + "," + workLocal.Top + "," + workLocal.Width + "," + workLocal.Height;
                }
            }

            if (!pillActiveHere)
            {
                LastPillRect = Rectangle.Empty;
                LastStopBtnRect = Rectangle.Empty;
            }

            bool anyAnimatingMarks = false;
            for (int i = 0; i < marks.Count; i++)
            {
                if (marks[i].IsFading(nowUtc) || (!marks[i].FromUser && marks[i].IsEntering(nowUtc)))
                {
                    anyAnimatingMarks = true;
                    break;
                }
            }

            bool hasPrivateBoundary = globalClipRects != null && globalClipRects.Count > 0;
            bool hasStrokeHud = drawModeActive && strokeHudAlpha > 0.02;
            bool hasMarksNow = marks.Count > 0 || activeDraft != null;
            bool hasContent = buddyHere || hasMarksNow || drawModeActive || hasPrivateBoundary || hasStrokeHud;
            bool becameEmpty = !hasContent && !_wasEmpty;
            bool bubbleJustCleared = _hadVisibleBubble && !hasVisibleBubbleNow;
            bool marksJustCleared = _hadMarks && !hasMarksNow;
            if (!hasContent && _wasEmpty && !_needsFullPush && _hasCompletedInitialFullPush && !bubbleJustCleared && !marksJustCleared) return;

            string fadeSig = anyAnimatingMarks ? ((int)((buddy != null ? buddy.Now : Environment.TickCount / 1000.0) * 60)).ToString() : "0";
            string draftSig = activeDraft != null
                ? (activeDraft.GetHashCode().ToString() + ":" +
                   (activeDraft.Points != null
                       ? (activeDraft.Points.Count + ":" + (activeDraft.Points.Count > 0 ? (activeDraft.Points[activeDraft.Points.Count - 1].X + "," + activeDraft.Points[activeDraft.Points.Count - 1].Y) : ""))
                       : (activeDraft.Rect.X + "," + activeDraft.Rect.Y + "," + activeDraft.Rect.Width + "," + activeDraft.Rect.Height + "," + activeDraft.P2.X + "," + activeDraft.P2.Y + "," + activeDraft.Radius)) +
                   ":" + (int)Math.Round(activeDraft.StrokeWidth * 10))
                : "0";
            string clipSig = BuildClipSignature(globalClipRects, privateBoundaryLabel);
            string hudSig = hasStrokeHud
                ? ((int)Math.Round(strokeHudWidth) + ":" + strokeHudGlobalPt.X + "," + strokeHudGlobalPt.Y + ":" + (int)Math.Round(strokeHudAlpha * 25))
                : "0";

            string staticSig = marksRev + "|" + fadeSig + "|" + draftSig + "|" + clipSig + "|" + hudSig + "|" + (drawModeActive ? "D" : "P") + "|T" + FreefallTheme.ThemeRevision;
            string sig = staticSig + "|" + buddySig;
            if (sig == _lastRenderSig && !_needsFullPush && _hasCompletedInitialFullPush && !becameEmpty && !bubbleJustCleared && !marksJustCleared) return;

            bool staticChanged = (staticSig != _lastStaticSig) || (drawModeActive != _lastDrawModeActive);
            _lastRenderSig = sig;
            _lastStaticSig = staticSig;
            _wasEmpty = !hasContent;

            Rectangle currBuddyRect = buddyHere
                ? ClampToMonitor(EstimateBuddyDirtyRect(buddy, ox, oy, sw, sh, workLocal, scale, localHighlightRects), monitorRect)
                : Rectangle.Empty;

            Rectangle currStaticRect = Rectangle.Empty;
            if (hasPrivateBoundary)
            {
                currStaticRect = UnionRect(currStaticRect, EstimatePrivateBoundaryDirtyRect(globalClipRects, ox, oy, sw, sh, scale));
            }
            for (int i = 0; i < marks.Count; i++)
            {
                Rectangle mb = EstimateMarkBounds(marks[i], ox, oy, sw, sh, scale);
                if (!mb.IsEmpty) currStaticRect = UnionRect(currStaticRect, mb);
            }
            if (activeDraft != null)
            {
                Rectangle db = EstimateMarkBounds(activeDraft, ox, oy, sw, sh, scale);
                if (!db.IsEmpty) currStaticRect = UnionRect(currStaticRect, db);
            }
            if (hasStrokeHud)
            {
                Rectangle hb = EstimateStrokeHudDirtyRect(strokeHudWidth, strokeHudGlobalPt, ox, oy, scale);
                currStaticRect = UnionRect(currStaticRect, hb);
            }
            currStaticRect = ClampToMonitor(currStaticRect, monitorRect);

            bool fullPush = _needsFullPush ||
                            !_hasCompletedInitialFullPush ||
                            (drawModeActive != _lastDrawModeActive) ||
                            !_hasDibSection ||
                            becameEmpty ||
                            bubbleJustCleared ||
                            marksJustCleared;
            Rectangle updateRect;
            if (fullPush)
            {
                updateRect = monitorRect;
            }
            else if (staticChanged)
            {
                updateRect = UnionRect(UnionRect(_prevStaticRect, currStaticRect), UnionRect(_prevBuddyRect, currBuddyRect));
                updateRect = ClampToMonitor(updateRect, monitorRect);
            }
            else
            {
                updateRect = ClampToMonitor(UnionRect(_prevBuddyRect, currBuddyRect), monitorRect);
            }

            if (updateRect.IsEmpty)
            {
                _prevBuddyRect = currBuddyRect;
                _prevStaticRect = currStaticRect;
                _lastDrawModeActive = drawModeActive;
                _hadVisibleBubble = hasVisibleBubbleNow;
                _hadMarks = hasMarksNow;
                return;
            }

            Rectangle drawnPillLocal = Rectangle.Empty;
            Rectangle drawnBubbleLocal = Rectangle.Empty;
            Rectangle pillRect = Rectangle.Empty;
            Rectangle stopRect = Rectangle.Empty;

            PaintSurfaceRegion(
                updateRect,
                fullPush,
                drawModeActive,
                hasPrivateBoundary,
                globalClipRects,
                privateBoundaryLabel,
                marks,
                activeDraft,
                hasStrokeHud,
                strokeHudWidth,
                strokeHudGlobalPt,
                strokeHudAlpha,
                buddyHere,
                buddy,
                currBuddyRect,
                hoveringStopBtn,
                localHighlightRects,
                ox,
                oy,
                sw,
                sh,
                workLocal,
                scale,
                nowUtc,
                out pillRect,
                out stopRect,
                out drawnPillLocal,
                out drawnBubbleLocal);

            Rectangle actualBuddyExtras = Rectangle.Empty;
            if (!drawnPillLocal.IsEmpty)
            {
                int pad = (int)Math.Ceiling(16f * scale);
                actualBuddyExtras = UnionRect(actualBuddyExtras, Rectangle.Inflate(drawnPillLocal, pad, pad));
            }
            if (!drawnBubbleLocal.IsEmpty)
            {
                int pad = (int)Math.Ceiling(20f * scale);
                actualBuddyExtras = UnionRect(actualBuddyExtras, Rectangle.Inflate(drawnBubbleLocal, pad, pad));
            }
            actualBuddyExtras = ClampToMonitor(actualBuddyExtras, monitorRect);
            if (!actualBuddyExtras.IsEmpty)
            {
                currBuddyRect = ClampToMonitor(UnionRect(currBuddyRect, actualBuddyExtras), monitorRect);
                if (!fullPush && !RectContains(updateRect, actualBuddyExtras))
                {
                    // Actual drawn bubble/pill extended outside estimated dirty rect: expand cleanly and re-render so nothing clips or leaves ghost pixels.
                    updateRect = ClampToMonitor(UnionRect(updateRect, actualBuddyExtras), monitorRect);
                    PaintSurfaceRegion(
                        updateRect,
                        false,
                        drawModeActive,
                        hasPrivateBoundary,
                        globalClipRects,
                        privateBoundaryLabel,
                        marks,
                        activeDraft,
                        hasStrokeHud,
                        strokeHudWidth,
                        strokeHudGlobalPt,
                        strokeHudAlpha,
                        buddyHere,
                        buddy,
                        currBuddyRect,
                        hoveringStopBtn,
                        localHighlightRects,
                        ox,
                        oy,
                        sw,
                        sh,
                        workLocal,
                        scale,
                        nowUtc,
                        out pillRect,
                        out stopRect,
                        out drawnPillLocal,
                        out drawnBubbleLocal);
                }
            }

            LastPillRect = pillRect;
            LastStopBtnRect = stopRect;

            PushLayeredDirtyRect(updateRect, fullPush);

            _prevBuddyRect = currBuddyRect;
            _prevStaticRect = currStaticRect;
            _lastDrawModeActive = drawModeActive;
            _hadVisibleBubble = hasVisibleBubbleNow;
            _hadMarks = hasMarksNow;
            _needsFullPush = false;
        }

        private void PaintSurfaceRegion(
            Rectangle updateRect,
            bool fullPush,
            bool drawModeActive,
            bool hasPrivateBoundary,
            List<Rectangle> globalClipRects,
            string privateBoundaryLabel,
            List<ScreenMark> marks,
            ScreenMark activeDraft,
            bool hasStrokeHud,
            float strokeHudWidth,
            Point strokeHudGlobalPt,
            double strokeHudAlpha,
            bool buddyHere,
            BuddyAnimator buddy,
            Rectangle currBuddyRect,
            bool hoveringStopBtn,
            List<Rectangle> localHighlightRects,
            int ox,
            int oy,
            int sw,
            int sh,
            Rectangle workLocal,
            float scale,
            DateTime nowUtc,
            out Rectangle pillRect,
            out Rectangle stopRect,
            out Rectangle drawnPillLocal,
            out Rectangle drawnBubbleLocal)
        {
            pillRect = Rectangle.Empty;
            stopRect = Rectangle.Empty;
            drawnPillLocal = Rectangle.Empty;
            drawnBubbleLocal = Rectangle.Empty;

            using (var g = Graphics.FromImage(_surface))
            {
                // Clip-clear ONLY the active dirty region (or full monitor on first push / empty / clear / draw-mode toggle).
                g.SetClip(updateRect);
                g.CompositingMode = CompositingMode.SourceCopy;
                Color clearCol = drawModeActive ? Color.FromArgb(1, 0, 0, 0) : Color.FromArgb(0, 0, 0, 0);
                using (var clearBrush = new SolidBrush(clearCol))
                {
                    g.FillRectangle(clearBrush, updateRect);
                }

                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // 0. Private-mode visual boundary (subtle hairline + macOS CornerBrackets + "Private · <App>" chip)
                if (hasPrivateBoundary)
                {
                    DrawPrivateBoundary(g, globalClipRects, privateBoundaryLabel, ox, oy, sw, sh, workLocal, scale, updateRect);
                }

                // 1. Render persisted marks intersecting the dirty rect
                for (int i = 0; i < marks.Count; i++)
                {
                    float alpha = marks[i].ComputeAlpha(nowUtc);
                    if (alpha > 0.005f)
                    {
                        Rectangle mb = EstimateMarkBounds(marks[i], ox, oy, sw, sh, scale);
                        if (!fullPush && !mb.IsEmpty && !mb.IntersectsWith(updateRect)) continue;
                        float entrance = marks[i].FromUser ? 1f : marks[i].ComputeEntranceProgress(nowUtc);
                        DrawMark(g, marks[i], ox, oy, sw, sh, alpha, globalClipRects, scale, entrance, localHighlightRects, workLocal);
                    }
                }
                if (activeDraft != null)
                {
                    DrawMark(g, activeDraft, ox, oy, sw, sh, 1f, null, scale, 1f, localHighlightRects, workLocal);
                }

                // 1b. Transient Epic Pen mouse-wheel stroke-size preview ring & chip
                if (hasStrokeHud)
                {
                    DrawStrokeWidthHud(g, strokeHudWidth, strokeHudGlobalPt, strokeHudAlpha, _owner.ActivePenColor, _owner.ActiveTool == PenTool.Highlighter, ox, oy, sw, sh, workLocal, scale);
                }

                // 2. Render Freefall Drop buddy, comet trail, click ripple, speech bubble & interactive pill
                if (buddyHere && (fullPush || currBuddyRect.IntersectsWith(updateRect)))
                {
                    DrawBuddyLayer(
                        g,
                        buddy,
                        ox,
                        oy,
                        sw,
                        sh,
                        workLocal,
                        scale,
                        hoveringStopBtn,
                        localHighlightRects,
                        out pillRect,
                        out stopRect,
                        out drawnPillLocal,
                        out drawnBubbleLocal);
                }
            }
        }

        private static bool RectContains(Rectangle outer, Rectangle inner)
        {
            if (inner.IsEmpty) return true;
            if (outer.IsEmpty) return false;
            return inner.Left >= outer.Left &&
                   inner.Top >= outer.Top &&
                   inner.Right <= outer.Right &&
                   inner.Bottom <= outer.Bottom;
        }

        private static Rectangle UnionRect(Rectangle a, Rectangle b)
        {
            if (a.IsEmpty) return b;
            if (b.IsEmpty) return a;
            return Rectangle.Union(a, b);
        }

        private static Rectangle ClampToMonitor(Rectangle r, Rectangle monitorRect)
        {
            if (r.IsEmpty) return Rectangle.Empty;
            Rectangle inter = Rectangle.Intersect(r, monitorRect);
            return (inter.Width > 0 && inter.Height > 0) ? inter : Rectangle.Empty;
        }

        private static string BuildClipSignature(List<Rectangle> clips, string label)
        {
            if (clips == null || clips.Count == 0) return "none";
            int h = 17;
            for (int i = 0; i < clips.Count; i++)
            {
                Rectangle r = clips[i];
                h = h * 31 + r.X;
                h = h * 31 + r.Y;
                h = h * 31 + r.Width;
                h = h * 31 + r.Height;
            }
            return clips.Count + ":" + h + ":" + (label ?? "");
        }

        internal static bool ShouldShowDropPill(BuddyAnimator buddy, bool hasActiveHighlights)
        {
            if (buddy == null || string.IsNullOrEmpty(buddy.LabelText)) return false;
            if (buddy.State == BuddyState.Idle) return false;
            if (buddy.IsCalmPillExpired(buddy.Now)) return false;
            if (hasActiveHighlights && buddy.State == BuddyState.Done && buddy.Bubble == null) return false;
            return true;
        }

        private static Rectangle EstimateBuddyDirtyRect(BuddyAnimator buddy, int ox, int oy, int sw, int sh, Rectangle workLocal, float scale, List<Rectangle> localHighlightRects)
        {
            if (buddy == null || !buddy.ShowBuddy) return Rectangle.Empty;
            double now = buddy.Now;
            Rectangle dirty = Rectangle.Empty;

            float tipX = buddy.Tip.X - ox + buddy.Shake * scale;
            float tipY = buddy.Tip.Y - oy - 1.5f * scale * buddy.Breath;
            float centerX = tipX + 13f * scale;
            float centerY = tipY + 13f * scale;

            // Core Drop + offset shadow (+4..+6) + listening mic rings / done burst:
            // Strictly ~96x96 at 1x when idle so idle breathing updates <0.5% of a 1080p/4K monitor.
            float halfBox = (buddy.State == BuddyState.Listening || buddy.State == BuddyState.Working || buddy.State == BuddyState.Done || buddy.Flight != null)
                ? (60f * scale)
                : (48f * scale);
            Rectangle dropBox = new Rectangle(
                (int)Math.Floor(centerX - halfBox),
                (int)Math.Floor(centerY - halfBox + 2f * scale),
                (int)Math.Ceiling(halfBox * 2f),
                (int)Math.Ceiling(halfBox * 2f));
            dirty = UnionRect(dirty, dropBox);

            // Comet trail while flying
            if (buddy.Flight != null && !buddy.Flight.Finished(now) && !BuddyMotion.IsReducedMotionEnabled())
            {
                int tPad = (int)Math.Ceiling(16f * scale);
                for (int i = 1; i <= 12; i++)
                {
                    double tt = now - i * 0.022;
                    if (tt <= buddy.Flight.StartTime) break;
                    PointF tp = buddy.Flight.Eval(DropFlight.EaseInOutCubic(buddy.Flight.Progress(tt)));
                    int tx = (int)Math.Round(tp.X - ox);
                    int ty = (int)Math.Round(tp.Y - oy);
                    dirty = UnionRect(dirty, new Rectangle(tx - tPad, ty - tPad, tPad * 2, tPad * 2));
                }
            }

            // Click ripple on landing
            if (buddy.RipplePoint.HasValue)
            {
                int rPad = (int)Math.Ceiling(38f * scale);
                int rx = (int)Math.Round(buddy.RipplePoint.Value.X - ox);
                int ry = (int)Math.Round(buddy.RipplePoint.Value.Y - oy);
                dirty = UnionRect(dirty, new Rectangle(rx - rPad, ry - rPad, rPad * 2, rPad * 2));
            }

            // Label pill around Drop when active (accounts for highlight-avoidance & taskbar exclusion)
            bool hasHighlights = localHighlightRects != null && localHighlightRects.Count > 0;
            if (ShouldShowDropPill(buddy, hasHighlights))
            {
                int estW = Math.Min(workLocal.Width, (int)Math.Ceiling(Math.Max(150f, buddy.LabelText.Length * 12f + 86f) * scale));
                int estH = (int)Math.Ceiling(30f * scale);
                int pad = (int)Math.Ceiling(20f * scale);
                int gap = (int)Math.Ceiling(9f * scale);
                int margin = (int)Math.Ceiling(8f * scale);
                Rectangle anchor = new Rectangle(
                    (int)Math.Floor(centerX - 14f * scale),
                    (int)Math.Floor(centerY - 14f * scale),
                    (int)Math.Ceiling(28f * scale),
                    (int)Math.Ceiling(28f * scale));
                Rectangle pillWork = new Rectangle(
                    workLocal.Left,
                    workLocal.Top,
                    workLocal.Width,
                    Math.Max(40, workLocal.Height - (int)Math.Ceiling(6f * scale)));
                Point estPt = ComputeNonOverlappingPillLocation(anchor, new Size(estW, estH), gap, margin, pillWork, localHighlightRects, true);
                dirty = UnionRect(dirty, Rectangle.Inflate(new Rectangle(estPt.X, estPt.Y, estW, estH), pad, pad));
            }

            // Speech bubble beside Drop (conservatively covers both sides & upward taskbar clamping)
            BuddyBubble curBubble = buddy.Bubble;
            if (curBubble != null && !curBubble.Expired(now))
            {
                int bw = (int)Math.Ceiling(380f * scale);
                int bh = (int)Math.Ceiling(204f * scale);
                int bx = (int)Math.Floor(centerX - bw);
                int minY = workLocal.Top;
                int maxY = Math.Max(minY, workLocal.Bottom - bh);
                int by = Math.Max(minY, Math.Min(maxY, (int)Math.Floor(centerY - bh / 2f) - (int)Math.Ceiling(16f * scale)));
                dirty = UnionRect(dirty, new Rectangle(bx, by, bw * 2, bh + (int)Math.Ceiling(28f * scale)));
            }

            return dirty;
        }

        private static Rectangle EstimatePrivateBoundaryDirtyRect(List<Rectangle> clips, int ox, int oy, int sw, int sh, float scale)
        {
            if (clips == null || clips.Count == 0) return Rectangle.Empty;
            Rectangle mon = new Rectangle(0, 0, sw, sh);
            Rectangle dirty = Rectangle.Empty;
            int pad = (int)Math.Ceiling(32f * scale);
            int chipW = (int)Math.Ceiling(300f * scale);
            int chipH = (int)Math.Ceiling(64f * scale);
            for (int i = 0; i < clips.Count; i++)
            {
                Rectangle local = new Rectangle(clips[i].X - ox, clips[i].Y - oy, clips[i].Width, clips[i].Height);
                Rectangle vis = Rectangle.Intersect(local, mon);
                if (vis.Width <= 0 || vis.Height <= 0) continue;
                dirty = UnionRect(dirty, Rectangle.Inflate(vis, pad, pad));
                dirty = UnionRect(dirty, new Rectangle(vis.Left - pad, vis.Top - pad, chipW, chipH));
            }
            return dirty;
        }

        private static Rectangle EstimateStrokeHudDirtyRect(float width, Point globalPt, int ox, int oy, float scale)
        {
            int lx = globalPt.X - ox;
            int ly = globalPt.Y - oy;
            int rad = (int)Math.Ceiling(Math.Max(28f, width * 0.6f + 16f) * scale);
            return new Rectangle(lx - rad - (int)Math.Ceiling(24f * scale), ly - rad - (int)Math.Ceiling(10f * scale), rad * 2 + (int)Math.Ceiling(104f * scale), rad * 2 + (int)Math.Ceiling(42f * scale));
        }

        private static Rectangle EstimateMarkBounds(ScreenMark m, int ox, int oy, int sw, int sh, float scale)
        {
            if (m == null) return Rectangle.Empty;
            Rectangle r = Rectangle.Empty;
            switch (m.Kind)
            {
                case MarkKind.Highlight:
                {
                    int pad = (int)Math.Ceiling(26f * scale);
                    r = Rectangle.Inflate(new Rectangle(m.Rect.X - ox, m.Rect.Y - oy, m.Rect.Width, m.Rect.Height), pad, pad);
                    if (!string.IsNullOrWhiteSpace(m.StepBadge))
                    {
                        r = UnionRect(r, new Rectangle(r.Left - (int)Math.Ceiling(10f * scale), r.Top - (int)Math.Ceiling(26f * scale), (int)Math.Ceiling(140f * scale), (int)Math.Ceiling(42f * scale)));
                    }
                    break;
                }
                case MarkKind.Inspect:
                {
                    int pad = (int)Math.Ceiling(14f * scale);
                    r = Rectangle.Inflate(new Rectangle(m.Rect.X - ox, m.Rect.Y - oy, m.Rect.Width, m.Rect.Height), pad, pad);
                    break;
                }
                case MarkKind.Text:
                {
                    int cx = m.Rect.Width > 0 ? (m.Rect.X - ox + m.Rect.Width / 2) : (m.P1.X - ox);
                    int cy = m.Rect.Height > 0 ? (m.Rect.Y - oy + m.Rect.Height / 2) : (m.P1.Y - oy);
                    int hw = (int)Math.Ceiling(220f * scale);
                    int hh = (int)Math.Ceiling(40f * scale);
                    r = new Rectangle(cx - hw, cy - hh, hw * 2, hh * 2);
                    break;
                }
                case MarkKind.Circle:
                {
                    int rad = Math.Max((int)Math.Round(12f * scale), m.Radius) + (int)Math.Ceiling(24f * scale);
                    r = new Rectangle((m.P1.X - ox) - rad, (m.P1.Y - oy) - rad, rad * 2, rad * 2);
                    break;
                }
                case MarkKind.Arrow:
                {
                    int pad = (int)Math.Ceiling(32f * scale);
                    int x0 = Math.Min(m.P1.X, m.P2.X) - ox - pad;
                    int y0 = Math.Min(m.P1.Y, m.P2.Y) - oy - pad;
                    int x1 = Math.Max(m.P1.X, m.P2.X) - ox + pad;
                    int y1 = Math.Max(m.P1.Y, m.P2.Y) - oy + pad;
                    r = new Rectangle(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
                    break;
                }
                case MarkKind.Point:
                case MarkKind.DryRun:
                {
                    int rad = (int)Math.Ceiling(42f * scale);
                    r = new Rectangle((m.P1.X - ox) - rad, (m.P1.Y - oy) - rad, rad * 2, rad * 2);
                    break;
                }
                case MarkKind.ClickRipple:
                {
                    int rad = (int)Math.Ceiling(48f * scale);
                    r = new Rectangle((m.P1.X - ox) - rad, (m.P1.Y - oy) - rad, rad * 2, rad * 2);
                    break;
                }
                case MarkKind.TargetRing:
                {
                    int rad = (int)Math.Ceiling(44f * scale);
                    r = new Rectangle((m.P1.X - ox) - rad, (m.P1.Y - oy) - rad, rad * 2, rad * 2);
                    break;
                }
                case MarkKind.DragTrail:
                {
                    int pad = (int)Math.Ceiling(32f * scale);
                    int x0 = Math.Min(m.P1.X, m.P2.X) - ox - pad;
                    int y0 = Math.Min(m.P1.Y, m.P2.Y) - oy - pad;
                    int x1 = Math.Max(m.P1.X, m.P2.X) - ox + pad;
                    int y1 = Math.Max(m.P1.Y, m.P2.Y) - oy + pad;
                    r = new Rectangle(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
                    break;
                }
                case MarkKind.FreehandPen:
                case MarkKind.FreehandHighlighter:
                {
                    if (m.Points == null || m.Points.Count < 2) return Rectangle.Empty;
                    int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
                    for (int i = 0; i < m.Points.Count; i++)
                    {
                        int px = m.Points[i].X - ox;
                        int py = m.Points[i].Y - oy;
                        if (px < minX) minX = px;
                        if (py < minY) minY = py;
                        if (px > maxX) maxX = px;
                        if (py > maxY) maxY = py;
                    }
                    int pad = (int)Math.Ceiling((Math.Max(22f, m.StrokeWidth) * 0.75f + 10f) * scale);
                    r = new Rectangle(minX - pad, minY - pad, Math.Max(1, maxX - minX + pad * 2), Math.Max(1, maxY - minY + pad * 2));
                    break;
                }
            }

            if (!r.IsEmpty && !string.IsNullOrWhiteSpace(m.Label))
            {
                // Include generous tag pill clearance around mark (above, below, left, right for highlight-avoidance flipping)
                int tagW = (int)Math.Ceiling(380f * scale);
                int tagH = (int)Math.Ceiling(56f * scale);
                int tx = Math.Max(0, r.Left - tagW);
                int ty = Math.Max(0, r.Top - tagH);
                int tw = Math.Min(sw - tx, r.Width + tagW * 2);
                int th = Math.Min(sh - ty, r.Height + tagH * 2);
                if (tw > 0 && th > 0)
                {
                    r = UnionRect(r, new Rectangle(tx, ty, tw, th));
                }
            }
            return r;
        }

        private void PushLayeredDirtyRect(Rectangle dirtyRect, bool fullPush)
        {
            if (_surface == null || !IsHandleCreated || IsDisposed) return;
            if (!_hasCompletedInitialFullPush) fullPush = true;

            if (_hasDibSection && _memDc != IntPtr.Zero && _ulwBuf != IntPtr.Zero)
            {
                IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
                try
                {
                    var dst = new Win32.POINT { X = _winBounds.X, Y = _winBounds.Y };
                    var size = new Win32.SIZE { cx = _surfaceWidth, cy = _surfaceHeight };
                    var src = new Win32.POINT { X = 0, Y = 0 };
                    var blend = new Win32.BLENDFUNCTION
                    {
                        BlendOp = Win32.AC_SRC_OVER,
                        BlendFlags = 0,
                        SourceConstantAlpha = 255,
                        AlphaFormat = Win32.AC_SRC_ALPHA
                    };

                    IntPtr ptrDst = _ulwBuf;
                    IntPtr ptrSize = IntPtr.Add(_ulwBuf, 16);
                    IntPtr ptrSrc = IntPtr.Add(_ulwBuf, 32);
                    IntPtr ptrBlend = IntPtr.Add(_ulwBuf, 48);
                    IntPtr ptrDirty = IntPtr.Add(_ulwBuf, 64);

                    Marshal.StructureToPtr(dst, ptrDst, false);
                    Marshal.StructureToPtr(size, ptrSize, false);
                    Marshal.StructureToPtr(src, ptrSrc, false);
                    Marshal.StructureToPtr(blend, ptrBlend, false);

                    IntPtr prcDirty = IntPtr.Zero;
                    if (!fullPush && !dirtyRect.IsEmpty)
                    {
                        var rc = new Win32.RECT
                        {
                            Left = Math.Max(0, dirtyRect.Left),
                            Top = Math.Max(0, dirtyRect.Top),
                            Right = Math.Min(_surfaceWidth, dirtyRect.Right),
                            Bottom = Math.Min(_surfaceHeight, dirtyRect.Bottom)
                        };
                        if (rc.Right > rc.Left && rc.Bottom > rc.Top)
                        {
                            Marshal.StructureToPtr(rc, ptrDirty, false);
                            prcDirty = ptrDirty;
                        }
                    }

                    var info = new OverlayNative.UPDATELAYEREDWINDOWINFO
                    {
                        cbSize = Marshal.SizeOf(typeof(OverlayNative.UPDATELAYEREDWINDOWINFO)),
                        hdcDst = screenDc,
                        pptDst = ptrDst,
                        psize = ptrSize,
                        hdcSrc = _memDc,
                        pptSrc = ptrSrc,
                        crKey = 0,
                        pblend = ptrBlend,
                        dwFlags = Win32.ULW_ALPHA,
                        prcDirty = prcDirty
                    };

                    bool ok = OverlayNative.UpdateLayeredWindowIndirect(Handle, ref info);
                    if (!ok)
                    {
                        ok = Win32.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, _memDc, ref src, 0, ref blend, Win32.ULW_ALPHA);
                        if (ok) _hasCompletedInitialFullPush = true;
                    }
                    else if (fullPush)
                    {
                        _hasCompletedInitialFullPush = true;
                    }
                }
                finally
                {
                    Win32.ReleaseDC(IntPtr.Zero, screenDc);
                }
                return;
            }

            // Fallback path if DIBSection allocation ever failed
            PushLayeredBitmapFallback(_surface);
            _hasCompletedInitialFullPush = true;
        }

        private void PushLayeredBitmapFallback(Bitmap bmp)
        {
            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            IntPtr memDc = Win32.CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = Win32.SelectObject(memDc, hBitmap);
                var size = new Win32.SIZE { cx = bmp.Width, cy = bmp.Height };
                var src = new Win32.POINT { X = 0, Y = 0 };
                var dst = new Win32.POINT { X = _winBounds.X, Y = _winBounds.Y };
                var blend = new Win32.BLENDFUNCTION
                {
                    BlendOp = Win32.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Win32.AC_SRC_ALPHA
                };
                Win32.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Win32.ULW_ALPHA);
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    Win32.SelectObject(memDc, oldBitmap);
                    Win32.DeleteObject(hBitmap);
                }
                Win32.DeleteDC(memDc);
                Win32.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// Draws the Private-Mode visual boundary: translucent Landed hairline + crisp macOS-style
        /// CornerBrackets (OnboardingView.swift:400-413) + tiny "Private · &lt;App&gt;" chip on the primary shared window.
        /// </summary>
        private static void DrawPrivateBoundary(
            Graphics g,
            List<Rectangle> globalClipRects,
            string appLabel,
            int ox,
            int oy,
            int sw,
            int sh,
            Rectangle workLocal,
            float scale,
            Rectangle dirtyRect)
        {
            if (globalClipRects == null || globalClipRects.Count == 0) return;
            Rectangle mon = new Rectangle(0, 0, sw, sh);
            Rectangle primaryLocal = Rectangle.Empty;
            long bestArea = 0;

            Color accent = FreefallTheme.Landed;
            for (int i = 0; i < globalClipRects.Count; i++)
            {
                Rectangle raw = globalClipRects[i];
                Rectangle local = new Rectangle(raw.X - ox, raw.Y - oy, raw.Width, raw.Height);
                Rectangle vis = Rectangle.Intersect(local, mon);
                if (vis.Width < 16 || vis.Height < 16) continue;

                long area = (long)vis.Width * vis.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    primaryLocal = vis;
                }

                Rectangle padded = Rectangle.Inflate(vis, (int)Math.Ceiling(24f * scale), (int)Math.Ceiling(24f * scale));
                if (!padded.IntersectsWith(dirtyRect)) continue;

                float inset = 1.5f * scale;
                RectangleF frame = new RectangleF(
                    vis.X + inset,
                    vis.Y + inset,
                    Math.Max(4f, vis.Width - inset * 2f),
                    Math.Max(4f, vis.Height - inset * 2f));

                // Subtle translucent Landed hairline around the shared window
                using (var path = RoundedRectF(frame, 6f * scale))
                using (var hair = new Pen(Color.FromArgb(88, accent.R, accent.G, accent.B), 1.2f * scale))
                {
                    g.DrawPath(hair, path);
                }

                // Crisp macOS-style CornerBrackets (OnboardingView.swift:400-413)
                float arm = Math.Min(16f * scale, Math.Min(frame.Width * 0.25f, frame.Height * 0.25f));
                if (arm >= 5f)
                {
                    using (var shadowPen = new Pen(Color.FromArgb(115, 10, 14, 22), 4.2f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    using (var bracketPen = new Pen(Color.FromArgb(232, accent.R, accent.G, accent.B), 2.3f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        DrawCornerBracketSet(g, shadowPen, frame, arm);
                        DrawCornerBracketSet(g, bracketPen, frame, arm);
                    }
                }
            }

            if (primaryLocal.IsEmpty) return;

            // Tiny "Private · <App>" chip on the top-left of the primary shared window
            string cleanApp = (appLabel ?? "").Trim();
            string chipText = string.IsNullOrEmpty(cleanApp) ? "Private" : ("Private \u00B7 " + cleanApp);
            if (chipText.Length > 34) chipText = chipText.Substring(0, 33) + "\u2026";

            using (var font = new Font("Segoe UI Semibold", 8.0f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF sz = g.MeasureString(chipText, font, 280, sf);
                float padLeft = 8f * scale;
                float dotSize = 5.5f * scale;
                float gap = 6f * scale;
                float padRight = 9f * scale;
                int w = (int)Math.Ceiling(padLeft + dotSize + gap + sz.Width + padRight);
                int h = (int)Math.Ceiling(20f * scale);
                int margin = (int)Math.Ceiling(6f * scale);

                int cx = primaryLocal.Left + (int)Math.Round(10f * scale);
                int cy = primaryLocal.Top - h - (int)Math.Round(4f * scale);
                if (cy < workLocal.Top + margin)
                {
                    cy = primaryLocal.Top + (int)Math.Round(7f * scale);
                }
                cx = Math.Max(workLocal.Left + margin, Math.Min(Math.Max(workLocal.Left + margin, workLocal.Right - w - margin), cx));
                cy = Math.Max(workLocal.Top + margin, Math.Min(Math.Max(workLocal.Top + margin, workLocal.Bottom - h - margin), cy));

                Rectangle chipBounds = new Rectangle(cx - 4, cy - 4, w + 8, h + 10);
                if (!chipBounds.IntersectsWith(dirtyRect)) return;

                using (var shPath = RoundedRectF(new RectangleF(cx, cy + 2f * scale, w, h), h / 2f))
                using (var shBrush = new SolidBrush(Color.FromArgb(62, 0, 0, 0)))
                {
                    g.FillPath(shBrush, shPath);
                }

                Color chipFill = FreefallTheme.IsLight
                    ? Color.FromArgb(242, FreefallTheme.SurfaceElevated.R, FreefallTheme.SurfaceElevated.G, FreefallTheme.SurfaceElevated.B)
                    : Color.FromArgb(228, 20, 23, 31);
                using (var path = RoundedRectF(new RectangleF(cx, cy, w, h), h / 2f))
                using (var bg = new SolidBrush(chipFill))
                using (var rim = new Pen(Color.FromArgb(148, accent.R, accent.G, accent.B), 1.0f * scale))
                using (var dot = new SolidBrush(accent))
                using (var txt = new SolidBrush(FreefallTheme.Ink))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(rim, path);
                    g.FillEllipse(dot, cx + padLeft, cy + (h - dotSize) / 2f, dotSize, dotSize);
                    g.DrawString(chipText, font, txt, new RectangleF(cx + padLeft + dotSize + gap, cy, sz.Width + 4f * scale, h), sf);
                }
            }
        }

        private static void DrawCornerBracketSet(Graphics g, Pen pen, RectangleF r, float arm)
        {
            g.DrawLines(pen, new[] { new PointF(r.Left + arm, r.Top), new PointF(r.Left, r.Top), new PointF(r.Left, r.Top + arm) });
            g.DrawLines(pen, new[] { new PointF(r.Right - arm, r.Top), new PointF(r.Right, r.Top), new PointF(r.Right, r.Top + arm) });
            g.DrawLines(pen, new[] { new PointF(r.Left + arm, r.Bottom), new PointF(r.Left, r.Bottom), new PointF(r.Left, r.Bottom - arm) });
            g.DrawLines(pen, new[] { new PointF(r.Right - arm, r.Bottom), new PointF(r.Right, r.Bottom), new PointF(r.Right, r.Bottom - arm) });
        }

        private static void DrawStrokeWidthHud(
            Graphics g,
            float strokeWidth,
            Point globalPt,
            double alpha,
            Color color,
            bool isHighlighter,
            int ox,
            int oy,
            int sw,
            int sh,
            Rectangle workLocal,
            float scale)
        {
            float lx = globalPt.X - ox;
            float ly = globalPt.Y - oy;
            if (lx < -40 || ly < -40 || lx > sw + 40 || ly > sh + 40) return;

            float op = (float)Math.Max(0.0, Math.Min(1.0, alpha));
            float diam = Math.Max(4f, strokeWidth) * scale;
            float rad = diam / 2f;

            using (var fill = new SolidBrush(Color.FromArgb(ScaleAlpha(isHighlighter ? 70 : 120, op), color.R, color.G, color.B)))
            using (var ring = new Pen(Color.FromArgb(ScaleAlpha(230, op), 255, 255, 255), 1.4f * scale))
            {
                g.FillEllipse(fill, lx - rad, ly - rad, diam, diam);
                g.DrawEllipse(ring, lx - rad, ly - rad, diam, diam);
            }

            string txt = ((int)Math.Round(strokeWidth)).ToString() + " px";
            using (var font = new Font("Segoe UI Semibold", 8.0f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF sz = g.MeasureString(txt, font, 100, sf);
                int w = (int)Math.Ceiling(sz.Width + 14f * scale);
                int h = (int)Math.Ceiling(19f * scale);
                int bx = Math.Max(workLocal.Left + 4, Math.Min(Math.Max(workLocal.Left + 4, workLocal.Right - w - 4), (int)Math.Round(lx + rad + 8f * scale)));
                int by = Math.Max(workLocal.Top + 4, Math.Min(Math.Max(workLocal.Top + 4, workLocal.Bottom - h - 4), (int)Math.Round(ly - h / 2f)));
                Color hudBgCol = FreefallTheme.IsLight
                    ? Color.FromArgb(ScaleAlpha(242, op), FreefallTheme.SurfaceElevated.R, FreefallTheme.SurfaceElevated.G, FreefallTheme.SurfaceElevated.B)
                    : Color.FromArgb(ScaleAlpha(224, op), 20, 23, 31);
                Color hudRimCol = FreefallTheme.IsLight
                    ? Color.FromArgb(ScaleAlpha(190, op), FreefallTheme.Hairline.R, FreefallTheme.Hairline.G, FreefallTheme.Hairline.B)
                    : Color.FromArgb(ScaleAlpha(90, op), 255, 255, 255);
                using (var path = RoundedRectF(new RectangleF(bx, by, w, h), h / 2f))
                using (var bg = new SolidBrush(hudBgCol))
                using (var rim = new Pen(hudRimCol, 1f * scale))
                using (var br = new SolidBrush(Color.FromArgb(ScaleAlpha(255, op), FreefallTheme.Ink.R, FreefallTheme.Ink.G, FreefallTheme.Ink.B)))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(rim, path);
                    g.DrawString(txt, font, br, new RectangleF(bx, by, w, h), sf);
                }
            }
        }

        private static int ScaleAlpha(int baseAlpha, float opacity)
        {
            return Math.Max(0, Math.Min(255, (int)Math.Round(baseAlpha * opacity)));
        }

        /// <summary>
        /// Backwards-compatible 4-arg DrawMark used by ScreenCapture.cs for compositing user ink.
        /// </summary>
        public static void DrawMark(Graphics g, ScreenMark m, int ox, int oy)
        {
            DrawMark(g, m, ox, oy, 100000, 100000, 1f, null, 1f, 1f);
        }

        public static void DrawMark(
            Graphics g,
            ScreenMark m,
            int ox,
            int oy,
            int sw,
            int sh,
            float opacity,
            List<Rectangle> globalClipRects,
            float scale)
        {
            DrawMark(g, m, ox, oy, sw, sh, opacity, globalClipRects, scale, 1f);
        }

        public static void DrawMark(
            Graphics g,
            ScreenMark m,
            int ox,
            int oy,
            int sw,
            int sh,
            float opacity,
            List<Rectangle> globalClipRects,
            float scale,
            float entranceProgress)
        {
            DrawMark(g, m, ox, oy, sw, sh, opacity, globalClipRects, scale, entranceProgress, null);
        }

        internal static void DrawMark(
            Graphics g,
            ScreenMark m,
            int ox,
            int oy,
            int sw,
            int sh,
            float opacity,
            List<Rectangle> globalClipRects,
            float scale,
            float entranceProgress,
            List<Rectangle> localHighlightRects)
        {
            DrawMark(g, m, ox, oy, sw, sh, opacity, globalClipRects, scale, entranceProgress, localHighlightRects, new Rectangle(0, 0, sw, sh));
        }

        internal static void DrawMark(
            Graphics g,
            ScreenMark m,
            int ox,
            int oy,
            int sw,
            int sh,
            float opacity,
            List<Rectangle> globalClipRects,
            float scale,
            float entranceProgress,
            List<Rectangle> localHighlightRects,
            Rectangle workLocal)
        {
            if (m == null || opacity <= 0.005f) return;

            float ep = m.FromUser ? 1f : Math.Max(0f, Math.Min(1f, entranceProgress));
            float bloom = 1f - ep;
            float effOpacity = m.FromUser ? opacity : (opacity * (0.25f + 0.75f * ep));
            Color bloomGold = Color.FromArgb(
                255,
                (m.Color.R + FreefallTheme.Hold.R) / 2,
                (m.Color.G + FreefallTheme.Hold.G) / 2,
                (m.Color.B + FreefallTheme.Hold.B) / 2);

            List<Rectangle> clipList = (m.ClipRects != null && m.ClipRects.Count > 0)
                ? m.ClipRects
                : (!m.FromUser ? globalClipRects : null);

            GraphicsState clipState = null;
            if (clipList != null && clipList.Count > 0)
            {
                clipState = g.Save();
                using (var region = new Region())
                {
                    region.MakeEmpty();
                    for (int i = 0; i < clipList.Count; i++)
                    {
                        Rectangle cr = clipList[i];
                        region.Union(new Rectangle(cr.X - ox, cr.Y - oy, cr.Width, cr.Height));
                    }
                    g.SetClip(region, CombineMode.Intersect);
                }
            }

            Rectangle tagAnchor = Rectangle.Empty;
            string tagText = null;
            Color tagColor = m.Color;
            Rectangle stepBadgeAnchor = Rectangle.Empty;
            string stepBadgeText = null;

            try
            {
                switch (m.Kind)
                {
                    case MarkKind.Highlight:
                    {
                        Rectangle r = new Rectangle(m.Rect.X - ox, m.Rect.Y - oy, m.Rect.Width, m.Rect.Height);
                        if (r.Width < 2 || r.Height < 2) break;
                        int pad = (int)Math.Round(3f * scale);
                        Rectangle expanded = Rectangle.Inflate(r, pad, pad);
                        float settleOffset = (!m.FromUser && bloom > 0.005f) ? (2.5f * bloom * scale) : 0f;
                        RectangleF drawRect = new RectangleF(
                            expanded.X - settleOffset,
                            expanded.Y - settleOffset,
                            expanded.Width + settleOffset * 2f,
                            expanded.Height + settleOffset * 2f);
                        float corner = 7f * scale;

                        if (!m.FromUser && bloom > 0.01f)
                        {
                            float bloomInflate = 6f * bloom * scale;
                            RectangleF bloomRect = new RectangleF(
                                expanded.X - bloomInflate,
                                expanded.Y - bloomInflate,
                                expanded.Width + bloomInflate * 2f,
                                expanded.Height + bloomInflate * 2f);
                            int bloomAlpha = ScaleAlpha((int)Math.Round(135.0 * bloom), opacity);
                            using (var bloomPath = RoundedRectF(bloomRect, corner + bloomInflate * 0.45f))
                            using (var bloomPen = new Pen(Color.FromArgb(bloomAlpha, bloomGold.R, bloomGold.G, bloomGold.B), (3.0f + 4.5f * bloom) * scale))
                            {
                                g.DrawPath(bloomPen, bloomPath);
                            }
                        }

                        int fillAlpha = m.FromUser ? 52 : 24;
                        int haloAlpha = m.FromUser ? 60 : 48;
                        float userBorderW = (m.FromUser && m.StrokeWidth > 0f) ? Math.Max(1.8f, m.StrokeWidth * 0.65f) : 2.6f;
                        float haloW = (m.FromUser ? (userBorderW + 4.4f) : 5.5f) * scale;
                        float borderW = (m.FromUser ? userBorderW : 2.0f) * scale;
                        using (var path = RoundedRectF(drawRect, corner))
                        using (var fill = new SolidBrush(Color.FromArgb(ScaleAlpha(fillAlpha, effOpacity), m.Color.R, m.Color.G, m.Color.B)))
                        using (var halo = new Pen(Color.FromArgb(ScaleAlpha(haloAlpha, effOpacity), m.Color.R, m.Color.G, m.Color.B), haloW))
                        using (var border = new Pen(Color.FromArgb(ScaleAlpha(242, effOpacity), m.Color.R, m.Color.G, m.Color.B), borderW))
                        {
                            g.FillPath(fill, path);
                            g.DrawPath(halo, path);
                            g.DrawPath(border, path);
                        }
                        if (!string.IsNullOrWhiteSpace(m.StepBadge))
                        {
                            stepBadgeAnchor = expanded;
                            stepBadgeText = m.StepBadge.Trim();
                        }
                        if (!string.IsNullOrWhiteSpace(m.Label))
                        {
                            tagAnchor = expanded;
                            tagText = m.Label;
                            tagColor = m.Color;
                        }
                        break;
                    }
                    case MarkKind.Inspect:
                    {
                        Rectangle r = new Rectangle(m.Rect.X - ox, m.Rect.Y - oy, m.Rect.Width, m.Rect.Height);
                        if (r.Width < 2 || r.Height < 2) break;
                        using (var path = RoundedRect(r, (int)Math.Round(6f * scale)))
                        using (var fill = new SolidBrush(Color.FromArgb(ScaleAlpha(18, opacity), m.Color.R, m.Color.G, m.Color.B)))
                        using (var halo = new Pen(Color.FromArgb(ScaleAlpha(55, opacity), 14, 18, 28), 4.2f * scale))
                        using (var dash = new Pen(Color.FromArgb(ScaleAlpha(235, opacity), m.Color.R, m.Color.G, m.Color.B), 2.1f * scale))
                        {
                            dash.DashStyle = DashStyle.Custom;
                            dash.DashPattern = new float[] { 6f, 4f };
                            g.FillPath(fill, path);
                            g.DrawPath(halo, path);
                            g.DrawPath(dash, path);
                        }
                        if (!string.IsNullOrWhiteSpace(m.Label))
                        {
                            tagAnchor = r;
                            tagText = m.Label;
                            tagColor = m.Color;
                        }
                        break;
                    }
                    case MarkKind.Text:
                    {
                        string text = m.Label ?? "";
                        if (string.IsNullOrWhiteSpace(text)) break;
                        float cx = m.Rect.Width > 0 ? (m.Rect.X - ox + m.Rect.Width / 2f) : (m.P1.X - ox);
                        float cy = m.Rect.Height > 0 ? (m.Rect.Y - oy + m.Rect.Height / 2f) : (m.P1.Y - oy);
                        using (var font = new Font("Segoe UI Semibold", 11f * scale, FontStyle.Regular))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                        using (var shadow = new SolidBrush(Color.FromArgb(ScaleAlpha(165, opacity), 10, 12, 18)))
                        using (var brush = new SolidBrush(Color.FromArgb(ScaleAlpha(250, opacity), m.Color.R, m.Color.G, m.Color.B)))
                        {
                            g.DrawString(text, font, shadow, cx + 1f * scale, cy + 1.5f * scale, sf);
                            g.DrawString(text, font, brush, cx, cy, sf);
                        }
                        break;
                    }
                    case MarkKind.Circle:
                    {
                        int cx = m.P1.X - ox;
                        int cy = m.P1.Y - oy;
                        int rad = Math.Max((int)Math.Round(12f * scale), m.Radius);
                        Rectangle r = new Rectangle(cx - rad, cy - rad, rad * 2, rad * 2);
                        float drawRad = rad + ((!m.FromUser && bloom > 0.005f) ? (3f * bloom * scale) : 0f);
                        RectangleF drawEll = new RectangleF(cx - drawRad, cy - drawRad, drawRad * 2f, drawRad * 2f);

                        if (!m.FromUser && bloom > 0.01f)
                        {
                            float bloomRad = rad + 8f * bloom * scale;
                            int bloomAlpha = ScaleAlpha((int)Math.Round(135.0 * bloom), opacity);
                            using (var bloomPen = new Pen(Color.FromArgb(bloomAlpha, bloomGold.R, bloomGold.G, bloomGold.B), (3.0f + 4.0f * bloom) * scale))
                            {
                                g.DrawEllipse(bloomPen, cx - bloomRad, cy - bloomRad, bloomRad * 2f, bloomRad * 2f);
                            }
                        }

                        int fillAlpha = m.FromUser ? 28 : 18;
                        int haloAlpha = m.FromUser ? 75 : 58;
                        float userPenW = (m.FromUser && m.StrokeWidth > 0f) ? Math.Max(2.0f, m.StrokeWidth * 0.85f) : 3.4f;
                        float haloW = (m.FromUser ? (userPenW + 4.6f) : 6.0f) * scale;
                        float penW = (m.FromUser ? userPenW : 2.2f) * scale;
                        using (var fill = new SolidBrush(Color.FromArgb(ScaleAlpha(fillAlpha, effOpacity), m.Color.R, m.Color.G, m.Color.B)))
                        using (var halo = new Pen(Color.FromArgb(ScaleAlpha(haloAlpha, effOpacity), m.Color.R, m.Color.G, m.Color.B), haloW))
                        using (var pen = new Pen(Color.FromArgb(ScaleAlpha(245, effOpacity), m.Color.R, m.Color.G, m.Color.B), penW))
                        {
                            g.FillEllipse(fill, drawEll);
                            g.DrawEllipse(halo, drawEll);
                            g.DrawEllipse(pen, drawEll);
                        }
                        if (!string.IsNullOrWhiteSpace(m.Label))
                        {
                            tagAnchor = r;
                            tagText = m.Label;
                            tagColor = m.Color;
                        }
                        break;
                    }
                    case MarkKind.Arrow:
                    {
                        PointF a = new PointF(m.P1.X - ox, m.P1.Y - oy);
                        PointF bFull = new PointF(m.P2.X - ox, m.P2.Y - oy);
                        double ang = Math.Atan2(bFull.Y - a.Y, bFull.X - a.X);
                        float reach = m.FromUser ? 1f : (0.55f + 0.45f * ep);
                        PointF b = new PointF(a.X + (bFull.X - a.X) * reach, a.Y + (bFull.Y - a.Y) * reach);
                        float head = 16f * scale;
                        PointF shaftEnd = new PointF(
                            (float)(b.X - Math.Cos(ang) * head * 0.65),
                            (float)(b.Y - Math.Sin(ang) * head * 0.65)
                        );
                        PointF[] tri = new[]
                        {
                            b,
                            new PointF((float)(b.X - Math.Cos(ang - Math.PI / 7) * head), (float)(b.Y - Math.Sin(ang - Math.PI / 7) * head)),
                            new PointF((float)(b.X - Math.Cos(ang + Math.PI / 7) * head), (float)(b.Y - Math.Sin(ang + Math.PI / 7) * head))
                        };

                        if (!m.FromUser && bloom > 0.01f)
                        {
                            int bloomAlpha = ScaleAlpha((int)Math.Round(120.0 * bloom), opacity);
                            using (var bloomPen = new Pen(Color.FromArgb(bloomAlpha, bloomGold.R, bloomGold.G, bloomGold.B), (8.5f + 5.0f * bloom) * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            using (var bloomHead = new Pen(Color.FromArgb(bloomAlpha, bloomGold.R, bloomGold.G, bloomGold.B), (4.5f + 3.0f * bloom) * scale) { LineJoin = LineJoin.Round })
                            {
                                g.DrawLine(bloomPen, a, shaftEnd);
                                g.DrawPolygon(bloomHead, tri);
                            }
                        }

                        float userArrowW = (m.FromUser && m.StrokeWidth > 0f) ? Math.Max(2.2f, m.StrokeWidth * 0.95f) : 3.8f;
                        using (var halo = new Pen(Color.FromArgb(ScaleAlpha(92, effOpacity), 14, 18, 28), (userArrowW + 4.2f) * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        using (var headHalo = new Pen(Color.FromArgb(ScaleAlpha(110, effOpacity), 14, 18, 28), userArrowW * scale) { LineJoin = LineJoin.Round })
                        using (var pen = new Pen(Color.FromArgb(ScaleAlpha(245, effOpacity), m.Color.R, m.Color.G, m.Color.B), userArrowW * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        using (var brush = new SolidBrush(Color.FromArgb(ScaleAlpha(248, effOpacity), m.Color.R, m.Color.G, m.Color.B)))
                        {
                            g.DrawLine(halo, a, shaftEnd);
                            g.DrawPolygon(headHalo, tri);
                            g.DrawLine(pen, a, shaftEnd);
                            g.FillPolygon(brush, tri);
                        }
                        break;
                    }
                    case MarkKind.Point:
                    {
                        int px = m.P1.X - ox;
                        int py = m.P1.Y - oy;
                        int rGlow = (int)Math.Round(18f * scale);
                        int rRing = (int)Math.Round(11f * scale);
                        int rDot = (int)Math.Round(5f * scale);

                        if (!m.FromUser && bloom > 0.01f)
                        {
                            float bloomRad = rRing + (16f * (1f - bloom) + 4f) * scale;
                            int bloomAlpha = ScaleAlpha((int)Math.Round(155.0 * bloom), opacity);
                            using (var bloomRing = new Pen(Color.FromArgb(bloomAlpha, bloomGold.R, bloomGold.G, bloomGold.B), (2.4f + 2.4f * bloom) * scale))
                            {
                                g.DrawEllipse(bloomRing, px - bloomRad, py - bloomRad, bloomRad * 2f, bloomRad * 2f);
                            }
                        }

                        using (var glow = new SolidBrush(Color.FromArgb(ScaleAlpha(58, effOpacity), m.Color.R, m.Color.G, m.Color.B)))
                        using (var ring = new Pen(Color.FromArgb(ScaleAlpha(245, effOpacity), m.Color.R, m.Color.G, m.Color.B), 2.4f * scale))
                        using (var dot = new SolidBrush(Color.FromArgb(ScaleAlpha(255, effOpacity), m.Color.R, m.Color.G, m.Color.B)))
                        {
                            g.FillEllipse(glow, px - rGlow, py - rGlow, rGlow * 2, rGlow * 2);
                            g.DrawEllipse(ring, px - rRing, py - rRing, rRing * 2, rRing * 2);
                            g.FillEllipse(dot, px - rDot, py - rDot, rDot * 2, rDot * 2);
                        }
                        if (!string.IsNullOrWhiteSpace(m.Label))
                        {
                            tagAnchor = new Rectangle(px - rGlow, py - rGlow, rGlow * 2, rGlow * 2);
                            tagText = m.Label;
                            tagColor = m.Color;
                        }
                        break;
                    }
                    case MarkKind.DryRun:
                    {
                        int px = m.P1.X - ox;
                        int py = m.P1.Y - oy;
                        int rOuter = (int)Math.Round(18f * scale);
                        int armFar = (int)Math.Round(24f * scale);
                        int armNear = (int)Math.Round(7f * scale);
                        using (var pen = new Pen(Color.FromArgb(ScaleAlpha(230, opacity), FreefallTheme.Sky.R, FreefallTheme.Sky.G, FreefallTheme.Sky.B), 2.5f * scale))
                        {
                            pen.DashStyle = DashStyle.Dash;
                            g.DrawEllipse(pen, px - rOuter, py - rOuter, rOuter * 2, rOuter * 2);
                            g.DrawLine(pen, px - armFar, py, px - armNear, py);
                            g.DrawLine(pen, px + armNear, py, px + armFar, py);
                            g.DrawLine(pen, px, py - armFar, px, py - armNear);
                            g.DrawLine(pen, px, py + armNear, px, py + armFar);
                        }
                        if (!string.IsNullOrWhiteSpace(m.Label))
                        {
                            tagAnchor = new Rectangle(px - armFar, py - armFar, armFar * 2, armFar * 2);
                            tagText = "[Dry-run] " + m.Label;
                            tagColor = FreefallTheme.Sky;
                        }
                        break;
                    }
                    case MarkKind.FreehandPen:
                    case MarkKind.FreehandHighlighter:
                    {
                        if (m.Points == null || m.Points.Count < 2) break;
                        PointF[] pts = new PointF[m.Points.Count];
                        for (int i = 0; i < m.Points.Count; i++)
                        {
                            pts[i] = new PointF(m.Points[i].X - ox, m.Points[i].Y - oy);
                        }
                        int alpha = ScaleAlpha(m.Kind == MarkKind.FreehandHighlighter ? 105 : 242, opacity);
                        float width = (m.Kind == MarkKind.FreehandHighlighter ? Math.Max(10f, m.StrokeWidth) : Math.Max(2f, m.StrokeWidth)) * scale;
                        using (var path = new GraphicsPath())
                        using (var pen = new Pen(Color.FromArgb(alpha, m.Color.R, m.Color.G, m.Color.B), width))
                        {
                            pen.StartCap = LineCap.Round;
                            pen.EndCap = LineCap.Round;
                            pen.LineJoin = LineJoin.Round;
                            if (pts.Length == 2)
                            {
                                path.AddLine(pts[0], pts[1]);
                            }
                            else
                            {
                                path.AddCurve(pts, 0.35f);
                            }
                            g.DrawPath(pen, path);
                        }
                        break;
                    }
                    case MarkKind.ClickRipple:
                    {
                        float px = m.P1.X - ox;
                        float py = m.P1.Y - oy;
                        float prog = Math.Max(0f, Math.Min(1f, 1f - opacity));
                        float eased = 1f - (1f - prog) * (1f - prog);
                        float outerRad = (7f + 28f * eased) * scale;
                        float innerRad = (4f + 14f * eased) * scale;
                        float ringWidth = (2.6f - 1.2f * prog) * scale;
                        Color c = m.Color;

                        int fillA = ScaleAlpha(46, opacity * opacity);
                        int haloA = ScaleAlpha(72, opacity);
                        int ringA = ScaleAlpha(235, opacity);
                        int innerA = ScaleAlpha(145, opacity * (1f - prog * 0.45f));

                        if (fillA > 1)
                        {
                            using (var fill = new SolidBrush(Color.FromArgb(fillA, c.R, c.G, c.B)))
                            {
                                g.FillEllipse(fill, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);
                            }
                        }
                        if (haloA > 1)
                        {
                            using (var halo = new Pen(Color.FromArgb(haloA, c.R, c.G, c.B), ringWidth + 3.0f * scale))
                            {
                                g.DrawEllipse(halo, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);
                            }
                        }
                        if (ringA > 1)
                        {
                            using (var ring = new Pen(Color.FromArgb(ringA, c.R, c.G, c.B), ringWidth))
                            {
                                g.DrawEllipse(ring, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);
                            }
                        }
                        if (innerA > 1)
                        {
                            using (var inner = new Pen(Color.FromArgb(innerA, 255, 255, 255), 1.3f * scale))
                            {
                                g.DrawEllipse(inner, px - innerRad, py - innerRad, innerRad * 2f, innerRad * 2f);
                            }
                        }
                        break;
                    }
                    case MarkKind.TargetRing:
                    {
                        float px = m.P1.X - ox;
                        float py = m.P1.Y - oy;
                        float prog = Math.Max(0f, Math.Min(1f, 1f - opacity));
                        float inv = 1f - prog;
                        float easeOut = 1f - inv * inv * inv;
                        float env = prog < 0.15f
                            ? (prog / 0.15f)
                            : (prog > 0.65f ? Math.Max(0f, (1f - prog) / 0.35f) : 1f);
                        bool reduceMotion = BuddyMotion.IsReducedMotionEnabled();
                        float outerRad = (reduceMotion ? 14f : (24f - 12f * easeOut)) * scale;
                        float tickInner = outerRad - 2.5f * scale;
                        float tickOuter = outerRad + 4.8f * scale;
                        float dotRad = 2.6f * scale;
                        Color c = m.Color;

                        int fillA = ScaleAlpha(34, env);
                        int haloA = ScaleAlpha(64, env);
                        int ringA = ScaleAlpha(238, env);
                        int darkHaloA = ScaleAlpha(90, env);
                        int dotA = ScaleAlpha(248, env);

                        if (fillA > 1)
                        {
                            using (var fill = new SolidBrush(Color.FromArgb(fillA, c.R, c.G, c.B)))
                            {
                                g.FillEllipse(fill, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);
                            }
                        }
                        if (haloA > 1)
                        {
                            using (var halo = new Pen(Color.FromArgb(haloA, c.R, c.G, c.B), 4.4f * scale))
                            {
                                g.DrawEllipse(halo, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);
                            }
                        }
                        if (ringA > 1)
                        {
                            using (var darkHalo = new Pen(Color.FromArgb(darkHaloA, 14, 18, 28), 3.4f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            using (var ring = new Pen(Color.FromArgb(ringA, c.R, c.G, c.B), 2.0f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            {
                                g.DrawEllipse(ring, px - outerRad, py - outerRad, outerRad * 2f, outerRad * 2f);

                                // 4 crisp cardinal reticle ticks (N/S/E/W)
                                g.DrawLine(darkHalo, px, py - tickOuter, px, py - tickInner);
                                g.DrawLine(darkHalo, px, py + tickInner, px, py + tickOuter);
                                g.DrawLine(darkHalo, px - tickOuter, py, px - tickInner, py);
                                g.DrawLine(darkHalo, px + tickInner, py, px + tickOuter, py);

                                g.DrawLine(ring, px, py - tickOuter, px, py - tickInner);
                                g.DrawLine(ring, px, py + tickInner, px, py + tickOuter);
                                g.DrawLine(ring, px - tickOuter, py, px - tickInner, py);
                                g.DrawLine(ring, px + tickInner, py, px + tickOuter, py);
                            }
                        }
                        if (dotA > 1)
                        {
                            using (var dotFill = new SolidBrush(Color.FromArgb(dotA, 255, 255, 255)))
                            using (var dotRim = new Pen(Color.FromArgb(dotA, c.R, c.G, c.B), 1.4f * scale))
                            {
                                g.FillEllipse(dotFill, px - dotRad, py - dotRad, dotRad * 2f, dotRad * 2f);
                                g.DrawEllipse(dotRim, px - dotRad, py - dotRad, dotRad * 2f, dotRad * 2f);
                            }
                        }
                        break;
                    }
                    case MarkKind.DragTrail:
                    {
                        PointF a = new PointF(m.P1.X - ox, m.P1.Y - oy);
                        PointF b = new PointF(m.P2.X - ox, m.P2.Y - oy);
                        float dx = b.X - a.X;
                        float dy = b.Y - a.Y;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        Color c = m.Color;

                        float dotRad = 4.2f * scale;
                        using (var dotHalo = new SolidBrush(Color.FromArgb(ScaleAlpha(90, opacity), 14, 18, 28)))
                        using (var dotFill = new SolidBrush(Color.FromArgb(ScaleAlpha(242, opacity), c.R, c.G, c.B)))
                        using (var dotRim = new Pen(Color.FromArgb(ScaleAlpha(220, opacity), 255, 255, 255), 1.2f * scale))
                        {
                            g.FillEllipse(dotHalo, a.X - dotRad - 1.5f * scale, a.Y - dotRad - 1.5f * scale, (dotRad + 1.5f * scale) * 2f, (dotRad + 1.5f * scale) * 2f);
                            g.FillEllipse(dotFill, a.X - dotRad, a.Y - dotRad, dotRad * 2f, dotRad * 2f);
                            g.DrawEllipse(dotRim, a.X - dotRad, a.Y - dotRad, dotRad * 2f, dotRad * 2f);
                        }

                        if (dist >= 4.0)
                        {
                            double ang = Math.Atan2(dy, dx);
                            float head = 13.5f * scale;
                            PointF shaftEnd = new PointF(
                                (float)(b.X - Math.Cos(ang) * head * 0.65),
                                (float)(b.Y - Math.Sin(ang) * head * 0.65)
                            );
                            PointF[] tri = new[]
                            {
                                b,
                                new PointF((float)(b.X - Math.Cos(ang - Math.PI / 6.5) * head), (float)(b.Y - Math.Sin(ang - Math.PI / 6.5) * head)),
                                new PointF((float)(b.X - Math.Cos(ang + Math.PI / 6.5) * head), (float)(b.Y - Math.Sin(ang + Math.PI / 6.5) * head))
                            };

                            using (var halo = new Pen(Color.FromArgb(ScaleAlpha(82, opacity), 14, 18, 28), 4.6f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            using (var dash = new Pen(Color.FromArgb(ScaleAlpha(238, opacity), c.R, c.G, c.B), 2.3f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            using (var headHalo = new Pen(Color.FromArgb(ScaleAlpha(96, opacity), 14, 18, 28), 2.6f * scale) { LineJoin = LineJoin.Round })
                            using (var headBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(248, opacity), c.R, c.G, c.B)))
                            {
                                dash.DashStyle = DashStyle.Custom;
                                dash.DashPattern = new float[] { 5f, 3.5f };
                                g.DrawLine(halo, a, shaftEnd);
                                g.DrawLine(dash, a, shaftEnd);
                                g.DrawPolygon(headHalo, tri);
                                g.FillPolygon(headBrush, tri);
                            }
                        }
                        break;
                    }
                }
            }
            finally
            {
                if (clipState != null)
                {
                    g.Restore(clipState);
                }
            }

            // Draw step badge pill unclipped at top-left corner of Highlight rect, clamped inside monitor working area (above taskbar)
            if (!string.IsNullOrWhiteSpace(stepBadgeText) && !stepBadgeAnchor.IsEmpty)
            {
                DrawStepBadge(g, stepBadgeAnchor, stepBadgeText, sw, sh, workLocal, effOpacity, scale);
            }

            // Draw label pills unclipped so labels near a clipped window edge remain readable (Overlay.swift:115)
            // and flip away from active Highlight rects and the Windows taskbar.
            if (!string.IsNullOrWhiteSpace(tagText) && !tagAnchor.IsEmpty)
            {
                DrawTagPill(g, tagAnchor, tagText, tagColor, sw, sh, workLocal, effOpacity, scale, localHighlightRects);
            }
        }

        private static void GetDropStateVisuals(
            BuddyState s,
            out Color cTop,
            out Color cMid,
            out Color cBot,
            out Color glowCol,
            out float glowAlpha,
            out float glowRadius,
            out float glowY,
            out Color dotCol)
        {
            if (s == BuddyState.Waiting || s == BuddyState.Paused)
            {
                cTop = Color.FromArgb(217, FreefallTheme.Hold.R, FreefallTheme.Hold.G, FreefallTheme.Hold.B);
                cMid = FreefallTheme.Hold;
                cBot = FreefallTheme.HoldDeep;
                glowCol = FreefallTheme.Hold;
                glowAlpha = 0.45f;
                glowRadius = 7f;
                glowY = 4f;
                dotCol = FreefallTheme.Hold;
                return;
            }
            if (s == BuddyState.Error)
            {
                cTop = Color.FromArgb(217, FreefallTheme.Cutaway.R, FreefallTheme.Cutaway.G, FreefallTheme.Cutaway.B);
                cMid = FreefallTheme.Cutaway;
                cBot = FreefallTheme.Cutaway;
                glowCol = FreefallTheme.Cutaway;
                glowAlpha = 0.40f;
                glowRadius = 6f;
                glowY = 4f;
                dotCol = FreefallTheme.Cutaway;
                return;
            }

            // Dark-mode Canopy 3-stop gradient (Theme.swift:16-18,37-46): #FF9C73 -> #FF7246 -> #F0582B
            cTop = FreefallTheme.CanopyHi;
            cMid = FreefallTheme.CanopyDark;
            cBot = FreefallTheme.CanopyDeepDark;
            glowCol = FreefallTheme.CanopyDark;
            if (s == BuddyState.Working)
            {
                glowAlpha = 0.55f;
                glowRadius = 10f;
                glowY = 6f;
            }
            else
            {
                glowAlpha = 0.40f;
                glowRadius = 6f;
                glowY = 4f;
            }
            dotCol = s == BuddyState.Done ? FreefallTheme.Landed : FreefallTheme.CanopyDark;
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            float u = Math.Max(0f, Math.Min(1f, t));
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * u),
                (int)Math.Round(a.R + (b.R - a.R) * u),
                (int)Math.Round(a.G + (b.G - a.G) * u),
                (int)Math.Round(a.B + (b.B - a.B) * u));
        }

        private static void DrawBuddyLayer(
            Graphics g,
            BuddyAnimator buddy,
            int ox,
            int oy,
            int sw,
            int sh,
            Rectangle workLocal,
            float scale,
            bool hoveringStopBtn,
            List<Rectangle> localHighlightRects,
            out Rectangle globalPillRect,
            out Rectangle globalStopBtnRect,
            out Rectangle localPillOut,
            out Rectangle localBubbleOut)
        {
            globalPillRect = Rectangle.Empty;
            globalStopBtnRect = Rectangle.Empty;
            localPillOut = Rectangle.Empty;
            localBubbleOut = Rectangle.Empty;
            double now = buddy.Now;
            bool reduceMotion = BuddyMotion.IsReducedMotionEnabled();

            // Comet trail while flying (suppressed when OS Reduced Motion is enabled)
            if (!reduceMotion && buddy.Flight != null && !buddy.Flight.Finished(now))
            {
                for (int i = 1; i <= 12; i++)
                {
                    double tt = now - i * 0.022;
                    if (tt <= buddy.Flight.StartTime) break;
                    PointF tp = buddy.Flight.Eval(DropFlight.EaseInOutCubic(buddy.Flight.Progress(tt)));
                    float lx = tp.X - ox;
                    float ly = tp.Y - oy;
                    if (lx < -30 * scale || ly < -30 * scale || lx > sw + 30 * scale || ly > sh + 30 * scale) continue;
                    double k = (i - 1) / 11.0;
                    float diam = (float)((7.0 - 6.0 * k) * scale);
                    int alpha = (int)Math.Max(0, Math.Min(255, 115 * (1.0 - k)));
                    using (var b = new SolidBrush(Color.FromArgb(alpha, FreefallTheme.CanopyDark.R, FreefallTheme.CanopyDark.G, FreefallTheme.CanopyDark.B)))
                    {
                        g.FillEllipse(b, lx - diam / 2f, ly - diam / 2f, diam, diam);
                    }
                }
            }

            // Click ripple on landing
            if (buddy.RipplePoint.HasValue)
            {
                double k = Math.Max(0.0, (now - buddy.RippleStart) / 0.6);
                if (k < 1.0)
                {
                    float rx = buddy.RipplePoint.Value.X - ox;
                    float ry = buddy.RipplePoint.Value.Y - oy;
                    float rad = (float)(13.0 * scale * (0.4 + 1.2 * k));
                    int alpha = (int)(178 * (1.0 - k));
                    using (var p = new Pen(Color.FromArgb(alpha, FreefallTheme.CanopyDark.R, FreefallTheme.CanopyDark.G, FreefallTheme.CanopyDark.B), 2.0f * scale))
                    {
                        g.DrawEllipse(p, rx - rad, ry - rad, rad * 2, rad * 2);
                    }
                }
            }

            float tipX = buddy.Tip.X - ox + buddy.Shake * scale;
            float tipY = buddy.Tip.Y - oy - 1.5f * scale * buddy.Breath;
            if (tipX < -90 * scale || tipY < -90 * scale || tipX > sw + 90 * scale || tipY > sh + 90 * scale) return;

            float centerX = tipX + 13f * scale;
            float centerY = tipY + 13f * scale;

            // Listening mic-reactive rings (BuddyViews.swift:75-89)
            if (buddy.State == BuddyState.Listening)
            {
                float lv = (float)buddy.MicLevel;
                float r1 = 11f * scale * (reduceMotion ? 1.3f : (1f + lv * 0.9f));
                int a1 = reduceMotion ? ScaleAlpha(255, 0.2f + lv * 0.5f) : 140;
                using (var p1 = new Pen(Color.FromArgb(a1, FreefallTheme.CanopyDark.R, FreefallTheme.CanopyDark.G, FreefallTheme.CanopyDark.B), 1.6f * scale))
                {
                    g.DrawEllipse(p1, centerX - r1, centerY - r1, r1 * 2, r1 * 2);
                }
                if (!reduceMotion)
                {
                    float r2 = 11f * scale * (1.3f + lv * 1.3f);
                    using (var p2 = new Pen(Color.FromArgb(56, FreefallTheme.CanopyDark.R, FreefallTheme.CanopyDark.G, FreefallTheme.CanopyDark.B), 1.2f * scale))
                    {
                        g.DrawEllipse(p2, centerX - r2, centerY - r2, r2 * 2, r2 * 2);
                    }
                }
            }

            // Done emerald burst (BuddyViews.swift:90-96)
            if (buddy.BurstStart.HasValue)
            {
                double b = now - buddy.BurstStart.Value;
                if (b < 0.6)
                {
                    float rad = (float)(11.0 * scale * (0.6 + 1.6 * (b / 0.6)));
                    int alpha = (int)(128 * (1.0 - b / 0.6));
                    using (var p = new Pen(Color.FromArgb(alpha, FreefallTheme.Landed.R, FreefallTheme.Landed.G, FreefallTheme.Landed.B), 2.0f * scale))
                    {
                        g.DrawEllipse(p, centerX - rad, centerY - rad, rad * 2, rad * 2);
                    }
                }
            }

            // Smooth 180ms state-color crossfade (BuddyViews.swift:98-99,116)
            Color prevTop, prevMid, prevBot, prevGlow, prevDot;
            float prevGlowA, prevGlowR, prevGlowY;
            GetDropStateVisuals(buddy.PreviousState, out prevTop, out prevMid, out prevBot, out prevGlow, out prevGlowA, out prevGlowR, out prevGlowY, out prevDot);

            Color curTop, curMid, curBot, curGlow, curDot;
            float curGlowA, curGlowR, curGlowY;
            GetDropStateVisuals(buddy.State, out curTop, out curMid, out curBot, out curGlow, out curGlowA, out curGlowR, out curGlowY, out curDot);

            float blendT = buddy.StateBlend;
            Color cTop = LerpColor(prevTop, curTop, blendT);
            Color cMid = LerpColor(prevMid, curMid, blendT);
            Color cBot = LerpColor(prevBot, curBot, blendT);
            Color glowCol = LerpColor(prevGlow, curGlow, blendT);
            float glowAlpha = prevGlowA + (curGlowA - prevGlowA) * blendT;
            float glowRadius = prevGlowR + (curGlowR - prevGlowR) * blendT;
            float glowY = prevGlowY + (curGlowY - prevGlowY) * blendT;
            Color dotCol = LerpColor(prevDot, curDot, blendT);

            // Draw the iconic Freefall Drop (28x28 box with 1px inset + HighQuality pixel offset)
            var saved = g.Save();
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(centerX, centerY);
            if (Math.Abs(buddy.Tilt) > 0.1f) g.RotateTransform(buddy.Tilt);
            float sc = scale * buddy.Scale * (1f + 0.035f * buddy.Breath);
            g.ScaleTransform(sc * buddy.SquishScaleX, sc * buddy.SquishScaleY);
            g.TranslateTransform(-16f, -16f);

            using (var drop = BuildDropPath())
            {
                // Multi-layer offset drop shadow (y:+4 idle / +6 working, BuddyViews.swift:63-70,113)
                var shadowState = g.Save();
                g.TranslateTransform(0f, glowY);
                float[] spreadFracs = new float[] { 1.35f, 1.00f, 0.68f, 0.38f };
                float[] alphaWeights = new float[] { 0.07f, 0.12f, 0.17f, 0.22f };
                for (int i = 0; i < spreadFracs.Length; i++)
                {
                    int sa = Math.Max(1, Math.Min(255, (int)Math.Round(255.0 * glowAlpha * alphaWeights[i])));
                    using (var sp = new Pen(Color.FromArgb(sa, glowCol.R, glowCol.G, glowCol.B), glowRadius * spreadFracs[i]) { LineJoin = LineJoin.Round })
                    {
                        g.DrawPath(sp, drop);
                    }
                }
                int coreShadowA = Math.Max(1, Math.Min(255, (int)Math.Round(255.0 * glowAlpha * 0.34f)));
                using (var sb = new SolidBrush(Color.FromArgb(coreShadowA, glowCol.R, glowCol.G, glowCol.B)))
                {
                    g.FillPath(sb, drop);
                }
                g.Restore(shadowState);

                // True 3-stop ColorBlend dark-mode gradient (Theme.swift:37-46)
                using (var grad = new LinearGradientBrush(new PointF(3f, 3f), new PointF(25f, 25f), cTop, cBot))
                {
                    var cb = new ColorBlend(3);
                    cb.Positions = new float[] { 0f, 0.5f, 1f };
                    cb.Colors = new Color[] { cTop, cMid, cBot };
                    grad.InterpolationColors = cb;
                    g.FillPath(grad, drop);
                }

                // Thinking ShimmerBand: rotated 25 deg with 4-stop [clear, white 0.8, Sky 0.5, clear] (BuddyViews.swift:126-138)
                if (buddy.State == BuddyState.Thinking && !reduceMotion)
                {
                    double phase = (now % 1.1) / 1.1;
                    float sx = (float)(-24.0 + 48.0 * phase);
                    var clipState = g.Save();
                    g.SetClip(drop);
                    g.TranslateTransform(14f + sx, 14f);
                    g.RotateTransform(25f);
                    using (var shim = new LinearGradientBrush(new RectangleF(-7f, -24f, 14f, 48f), Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal))
                    {
                        var scb = new ColorBlend(4);
                        scb.Positions = new float[] { 0f, 0.333f, 0.667f, 1f };
                        scb.Colors = new Color[]
                        {
                            Color.FromArgb(0, 255, 255, 255),
                            Color.FromArgb(204, 255, 255, 255),
                            Color.FromArgb(128, FreefallTheme.SkyDark.R, FreefallTheme.SkyDark.G, FreefallTheme.SkyDark.B),
                            Color.FromArgb(0, FreefallTheme.SkyDark.R, FreefallTheme.SkyDark.G, FreefallTheme.SkyDark.B)
                        };
                        shim.InterpolationColors = scb;
                        g.FillRectangle(shim, -7f, -24f, 14f, 48f);
                    }
                    g.Restore(clipState);
                }

                // Specular highlight (BuddyViews.swift:103-104)
                using (var sheen = new SolidBrush(Color.FromArgb(90, 255, 255, 255)))
                {
                    var s2 = g.Save();
                    g.TranslateTransform(12.5f, 12.5f);
                    g.RotateTransform(-45f);
                    g.FillEllipse(sheen, -4.5f, -3.0f, 9.0f, 6.0f);
                    g.Restore(s2);
                }

                // Crisp white border (BuddyViews.swift:108)
                using (var rim = new Pen(Color.FromArgb(242, 255, 255, 255), 1.6f) { LineJoin = LineJoin.Round })
                {
                    g.DrawPath(rim, drop);
                }

                // Inner glyph for paused / waiting / error / done (BuddyViews.swift:23-44)
                using (var white = new SolidBrush(Color.White))
                {
                    if (buddy.State == BuddyState.Paused || buddy.State == BuddyState.Waiting)
                    {
                        // Two 2.2x7 rounded bars spaced by 2.2, centered at (16, 16)
                        using (var barL = RoundedRectF(new RectangleF(12.7f, 12.5f, 2.2f, 7f), 0.8f))
                        using (var barR = RoundedRectF(new RectangleF(17.1f, 12.5f, 2.2f, 7f), 0.8f))
                        {
                            g.FillPath(white, barL);
                            g.FillPath(white, barR);
                        }
                    }
                    else if (buddy.State == BuddyState.Error)
                    {
                        using (var f = new Font("Segoe UI", 9.6f, FontStyle.Bold))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                        {
                            g.DrawString("!", f, white, 16f, 16.2f, sf);
                        }
                    }
                    else if (buddy.State == BuddyState.Done)
                    {
                        using (var p = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            g.DrawLines(p, new[] { new PointF(12.5f, 16f), new PointF(15f, 18.8f), new PointF(19.8f, 13.2f) });
                        }
                    }
                }
            }
            g.Restore(saved);

            // Floating interactive Label Pill around the Drop when active (hidden when calmly parked beside a Guide highlight)
            bool hasHighlights = localHighlightRects != null && localHighlightRects.Count > 0;
            if (ShouldShowDropPill(buddy, hasHighlights))
            {
                Rectangle localPill;
                Rectangle localStop;
                DrawDropPill(
                    g,
                    centerX,
                    centerY,
                    buddy.LabelText,
                    buddy.State,
                    dotCol,
                    now,
                    workLocal,
                    scale,
                    hoveringStopBtn,
                    reduceMotion,
                    localHighlightRects,
                    out localPill,
                    out localStop);

                localPillOut = localPill;
                globalPillRect = new Rectangle(localPill.X + ox, localPill.Y + oy, localPill.Width, localPill.Height);
                globalStopBtnRect = new Rectangle(localStop.X + ox, localStop.Y + oy, localStop.Width, localStop.Height);
            }

            // Attached Speech Bubble beside the Drop (curved quad tail + blinking transcript caret + upward fade drift)
            BuddyBubble curBubble = buddy.Bubble;
            if (curBubble != null)
            {
                double op = curBubble.Opacity(now);
                string shown = curBubble.VisibleText(now);
                if (op > 0.02 && (!string.IsNullOrWhiteSpace(shown) || curBubble.IsTranscript))
                {
                    DrawSpeechBubble(g, centerX, centerY, shown, curBubble.IsTranscript, op, now, workLocal, scale, localHighlightRects, out localBubbleOut);
                }
            }
        }

        private static GraphicsPath BuildDropPath()
        {
            // 1px inset inside the 28x28 coordinate space so the white stroke never clips at (3,3)
            const float inset = 1f;
            const float k = (28f - 2f * inset) / 28f;
            float tipX = inset + 3f * k;
            float tipY = inset + 3f * k;
            float cx = inset + 16f * k;
            float cy = inset + 16f * k;
            float rad = 9f * k;
            float tx = inset + 18.43f * k;
            float ty = inset + 7.34f * k;

            var path = new GraphicsPath();
            path.AddLine(tipX, tipY, tx, ty);
            float a0 = (float)(Math.Atan2(7.34 - 16.0, 18.43 - 16.0) * 180.0 / Math.PI);
            float a1 = (float)(Math.Atan2(18.43 - 16.0, 7.34 - 16.0) * 180.0 / Math.PI);
            float sweep = a1 - a0;
            if (sweep < 0) sweep += 360f;
            path.AddArc(cx - rad, cy - rad, rad * 2f, rad * 2f, a0, sweep);
            path.CloseFigure();
            return path;
        }

        private static void DrawDropPill(
            Graphics g,
            float cx,
            float cy,
            string text,
            BuddyState state,
            Color dotColor,
            double now,
            Rectangle workLocal,
            float scale,
            bool hoveringStopBtn,
            bool reduceMotion,
            List<Rectangle> avoidRects,
            out Rectangle localPillRect,
            out Rectangle localStopBtnRect)
        {
            using (var font = new Font("Segoe UI Semibold", 8.8f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF sz = g.MeasureString(text, font, 400, sf);
                float padLeft = 10f * scale;
                float dotSize = 6f * scale;
                float gap1 = 7f * scale;
                float gap2 = 7f * scale;
                float stopSize = 18f * scale;
                float padRight = 4f * scale;

                int w = (int)Math.Ceiling(padLeft + dotSize + gap1 + sz.Width + gap2 + stopSize + padRight);
                int h = (int)Math.Ceiling(26f * scale);
                int margin = (int)Math.Ceiling(8f * scale);
                int gap = (int)Math.Ceiling(9f * scale);
                Rectangle dropAnchor = new Rectangle(
                    (int)Math.Floor(cx - 14f * scale),
                    (int)Math.Floor(cy - 14f * scale),
                    (int)Math.Ceiling(28f * scale),
                    (int)Math.Ceiling(28f * scale));
                // Keep pill and its drop shadow (+5px) strictly inside the monitor's WorkingArea (never overlapping the Windows taskbar).
                Rectangle pillWork = new Rectangle(
                    workLocal.Left,
                    workLocal.Top,
                    workLocal.Width,
                    Math.Max(40, workLocal.Height - (int)Math.Ceiling(6f * scale)));
                Point pos = ComputeNonOverlappingPillLocation(dropAnchor, new Size(w, h), gap, margin, pillWork, avoidRects, true);
                int x = pos.X;
                int y = pos.Y;

                Rectangle box = new Rectangle(x, y, w, h);
                localPillRect = box;

                float stopX = x + w - padRight - stopSize;
                float stopY = y + (h - stopSize) / 2f;
                localStopBtnRect = new Rectangle(
                    (int)Math.Floor(stopX),
                    (int)Math.Floor(stopY),
                    (int)Math.Ceiling(stopSize),
                    (int)Math.Ceiling(stopSize));

                // Soft multi-layer elevation shadow (Theme.swift:174-175)
                using (var shOuter = RoundedRectF(new RectangleF(x - 1f * scale, y + 4f * scale, w + 2f * scale, h + 1f * scale), h / 2f))
                using (var shOuterBrush = new SolidBrush(Color.FromArgb(44, 0, 0, 0)))
                using (var shInner = RoundedRectF(new RectangleF(x, y + 1.5f * scale, w, h), h / 2f))
                using (var shInnerBrush = new SolidBrush(Color.FromArgb(30, 0, 0, 0)))
                {
                    g.FillPath(shOuterBrush, shOuter);
                    g.FillPath(shInnerBrush, shInner);
                }

                // Frosted capsule + subtle hairline border (adapts dynamically to Light/Dark theme)
                Color pillFill = FreefallTheme.IsLight
                    ? Color.FromArgb(244, FreefallTheme.SurfaceElevated.R, FreefallTheme.SurfaceElevated.G, FreefallTheme.SurfaceElevated.B)
                    : Color.FromArgb(234, 24, 27, 35);
                Color pillBorder = FreefallTheme.IsLight
                    ? Color.FromArgb(205, FreefallTheme.Hairline.R, FreefallTheme.Hairline.G, FreefallTheme.Hairline.B)
                    : Color.FromArgb(52, 255, 255, 255);
                using (var path = RoundedRectF(new RectangleF(x, y, w, h), h / 2f))
                using (var bg = new SolidBrush(pillFill))
                using (var border = new Pen(pillBorder, 1f * scale))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                // Status dot with 1.2s cosine pulse while Listening (BuddyViews.swift:157)
                double dotOpacity = state == BuddyState.Listening
                    ? (0.55 + 0.45 * Math.Cos(2.0 * Math.PI * now / 1.2))
                    : 1.0;
                int dotAlpha = Math.Max(0, Math.Min(255, (int)Math.Round(255.0 * dotOpacity)));
                using (var dotBrush = new SolidBrush(Color.FromArgb(dotAlpha, dotColor.R, dotColor.G, dotColor.B)))
                {
                    g.FillEllipse(dotBrush, x + padLeft, y + (h - dotSize) / 2f, dotSize, dotSize);
                }

                // Label text (with sweeping Sky-blue gradient shimmer when Thinking, BuddyViews.swift:180-188)
                float textX = x + padLeft + dotSize + gap1;
                RectangleF textRect = new RectangleF(textX, y, sz.Width + 4f * scale, h);
                if (state == BuddyState.Thinking && !reduceMotion && sz.Width >= 2f)
                {
                    DrawShimmerText(g, text, font, textRect, sf, now);
                }
                else
                {
                    using (var txtBrush = new SolidBrush(FreefallTheme.Ink))
                    {
                        g.DrawString(text, font, txtBrush, textRect, sf);
                    }
                }

                // Clickable Stop square-in-circle button (BuddyViews.swift:159-167)
                Color circleBg = hoveringStopBtn
                    ? Color.FromArgb(88, FreefallTheme.Cutaway.R, FreefallTheme.Cutaway.G, FreefallTheme.Cutaway.B)
                    : Color.FromArgb(30, FreefallTheme.Ink.R, FreefallTheme.Ink.G, FreefallTheme.Ink.B);
                Color sqCol = hoveringStopBtn ? Color.White : FreefallTheme.Ink;

                using (var cBrush = new SolidBrush(circleBg))
                {
                    g.FillEllipse(cBrush, stopX, stopY, stopSize, stopSize);
                }
                if (hoveringStopBtn)
                {
                    using (var cRing = new Pen(Color.FromArgb(165, FreefallTheme.Cutaway.R, FreefallTheme.Cutaway.G, FreefallTheme.Cutaway.B), 1f * scale))
                    {
                        g.DrawEllipse(cRing, stopX, stopY, stopSize, stopSize);
                    }
                }

                float sqSize = 7f * scale;
                float sqX = stopX + (stopSize - sqSize) / 2f;
                float sqY = stopY + (stopSize - sqSize) / 2f;
                using (var sqPath = RoundedRectF(new RectangleF(sqX, sqY, sqSize, sqSize), 1.5f * scale))
                using (var sqBrush = new SolidBrush(sqCol))
                {
                    g.FillPath(sqBrush, sqPath);
                }
            }
        }

        private static void DrawShimmerText(Graphics g, string text, Font font, RectangleF rect, StringFormat sf, double now)
        {
            float w = Math.Max(4f, rect.Width);
            float center = -0.22f + 1.44f * (float)((now % 1.1) / 1.1);
            const float halfBand = 0.28f;
            const int stopCount = 9;
            float[] positions = new float[stopCount];
            Color[] colors = new Color[stopCount];

            Color baseCol = FreefallTheme.Ink;
            Color skyCol = FreefallTheme.Sky;

            for (int i = 0; i < stopCount; i++)
            {
                float pos = (float)i / (stopCount - 1);
                positions[i] = pos;
                float dist = Math.Abs(pos - center) / halfBand;
                float blend = dist < 1f ? (float)(0.5 * (1.0 + Math.Cos(Math.PI * dist))) : 0f;
                int r = (int)Math.Round(baseCol.R + (skyCol.R - baseCol.R) * blend);
                int gr = (int)Math.Round(baseCol.G + (skyCol.G - baseCol.G) * blend);
                int b = (int)Math.Round(baseCol.B + (skyCol.B - baseCol.B) * blend);
                colors[i] = Color.FromArgb(255, r, gr, b);
            }

            using (var grad = new LinearGradientBrush(new RectangleF(rect.X - 1f, rect.Y, w + 2f, Math.Max(4f, rect.Height)), baseCol, skyCol, LinearGradientMode.Horizontal))
            {
                var cb = new ColorBlend(stopCount);
                cb.Positions = positions;
                cb.Colors = colors;
                grad.InterpolationColors = cb;
                g.DrawString(text, font, grad, rect, sf);
            }
        }

        private static void DrawSpeechBubble(
            Graphics g,
            float cx,
            float cy,
            string text,
            bool isTranscript,
            double opacity,
            double now,
            Rectangle workLocal,
            float scale,
            List<Rectangle> avoidRects,
            out Rectangle localBubbleRect)
        {
            localBubbleRect = Rectangle.Empty;
            string display = text ?? "";
            float tailLen = 8f * scale;
            float padX = 12f * scale;
            float padY = 9f * scale;
            float maxTextW = 240f * scale;
            float maxBubbleH = 136f * scale;
            float radius = 14f * scale;

            // Non-italic medium typography matching BuddyViews.swift:291-293 & Theme.swift:58
            using (var font = new Font("Segoe UI Semibold", 9.6f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.LineLimit)
            {
                Trimming = StringTrimming.EllipsisWord,
                HotkeyPrefix = HotkeyPrefix.None
            })
            {
                SizeF measured = string.IsNullOrEmpty(display)
                    ? g.MeasureString(" ", font, (int)maxTextW, sf)
                    : g.MeasureString(display, font, (int)maxTextW, sf);

                float caretExtra = isTranscript ? 6f * scale : 0f;
                float bodyW = Math.Min(maxTextW + padX * 2f, Math.Max(46f * scale, (float)Math.Ceiling(measured.Width) + padX * 2f + caretExtra));
                float bodyH = Math.Min(maxBubbleH, Math.Max(34f * scale, (float)Math.Ceiling(measured.Height) + padY * 2f));

                float edgeMargin = 10f * scale;
                float bottomMargin = 16f * scale; // Includes drop shadow (+5px) clearance strictly above the Windows taskbar

                bool flip = (cx + 16f * scale + tailLen + bodyW) > (workLocal.Right - 12f * scale);
                bool tailOnLeft = !flip;

                // Upward -4px drift while fading (BuddyViews.swift:307), strictly clamped inside monitor WorkingArea
                float driftY = (float)(-4.0 * scale * (1.0 - opacity));
                float minY = workLocal.Top + edgeMargin;
                float maxY = Math.Max(minY, workLocal.Bottom - bodyH - bottomMargin);
                float bodyY = Math.Max(minY, Math.Min(maxY, cy - bodyH / 2f)) + driftY;
                bodyY = Math.Max(workLocal.Top + 4f * scale, Math.Min(maxY, bodyY));

                float minX = workLocal.Left + edgeMargin + (tailOnLeft ? tailLen : 0f);
                float maxX = Math.Max(minX, workLocal.Right - edgeMargin - bodyW - (tailOnLeft ? 0f : tailLen));
                float bodyX = tailOnLeft ? (cx + 16f * scale + tailLen) : (cx - 16f * scale - tailLen - bodyW);
                bodyX = Math.Max(minX, Math.Min(maxX, bodyX));

                // Flip speech bubble to the opposite side if the preferred side overlaps active Highlight rects
                if (avoidRects != null && avoidRects.Count > 0)
                {
                    Rectangle curBox = new Rectangle((int)Math.Floor(bodyX), (int)Math.Floor(bodyY), (int)Math.Ceiling(bodyW), (int)Math.Ceiling(bodyH));
                    long curOverlap = SumOverlapArea(curBox, avoidRects);
                    if (curOverlap > 0)
                    {
                        bool altTailOnLeft = !tailOnLeft;
                        float altMinX = workLocal.Left + edgeMargin + (altTailOnLeft ? tailLen : 0f);
                        float altMaxX = Math.Max(altMinX, workLocal.Right - edgeMargin - bodyW - (altTailOnLeft ? 0f : tailLen));
                        float altX = altTailOnLeft ? (cx + 16f * scale + tailLen) : (cx - 16f * scale - tailLen - bodyW);
                        altX = Math.Max(altMinX, Math.Min(altMaxX, altX));
                        Rectangle altBox = new Rectangle((int)Math.Floor(altX), (int)Math.Floor(bodyY), (int)Math.Ceiling(bodyW), (int)Math.Ceiling(bodyH));
                        if (SumOverlapArea(altBox, avoidRects) < curOverlap)
                        {
                            tailOnLeft = altTailOnLeft;
                            bodyX = altX;
                        }
                    }
                }

                float tailY = Math.Max(bodyY + radius + 5f * scale, Math.Min(bodyY + bodyH - radius - 5f * scale, cy + driftY));
                if (bodyH < (radius + 6f * scale) * 2f) tailY = bodyY + bodyH / 2f;

                RectangleF bodyRect = new RectangleF(bodyX, bodyY, bodyW, bodyH);
                localBubbleRect = new Rectangle(
                    (int)Math.Floor(bodyX - (tailOnLeft ? tailLen : 0f)),
                    (int)Math.Floor(bodyY),
                    (int)Math.Ceiling(bodyW + tailLen),
                    (int)Math.Ceiling(bodyH + 6f * scale));

                // Soft multi-layer drop shadow
                using (var shOuter = BuildBubblePath(new RectangleF(bodyX, bodyY + 5f * scale, bodyW, bodyH), radius, tailLen, tailY + 5f * scale, tailOnLeft, scale))
                using (var shOuterBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(46, (float)opacity), 0, 0, 0)))
                using (var shInner = BuildBubblePath(new RectangleF(bodyX, bodyY + 1.5f * scale, bodyW, bodyH), radius, tailLen, tailY + 1.5f * scale, tailOnLeft, scale))
                using (var shInnerBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(32, (float)opacity), 0, 0, 0)))
                {
                    g.FillPath(shOuterBrush, shOuter);
                    g.FillPath(shInnerBrush, shInner);
                }

                // Bubble surface + hairline border (adapts dynamically to Light/Dark theme)
                Color bubbleFill = FreefallTheme.IsLight
                    ? Color.FromArgb(ScaleAlpha(246, (float)opacity), FreefallTheme.SurfaceElevated.R, FreefallTheme.SurfaceElevated.G, FreefallTheme.SurfaceElevated.B)
                    : Color.FromArgb(ScaleAlpha(238, (float)opacity), 25, 28, 37);
                Color bubbleBorder = FreefallTheme.IsLight
                    ? Color.FromArgb(ScaleAlpha(205, (float)opacity), FreefallTheme.Hairline.R, FreefallTheme.Hairline.G, FreefallTheme.Hairline.B)
                    : Color.FromArgb(ScaleAlpha(58, (float)opacity), 255, 255, 255);
                using (var path = BuildBubblePath(bodyRect, radius, tailLen, tailY, tailOnLeft, scale))
                using (var bg = new SolidBrush(bubbleFill))
                using (var border = new Pen(bubbleBorder, 1f * scale) { LineJoin = LineJoin.Round })
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                RectangleF textRect = new RectangleF(bodyX + padX, bodyY + padY, Math.Max(8f, bodyW - padX * 2f), Math.Max(8f, bodyH - padY * 2f));
                Color textCol = isTranscript ? FreefallTheme.Ink2 : FreefallTheme.Ink;
                using (var txtBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(252, (float)opacity), textCol.R, textCol.G, textCol.B)))
                {
                    if (!string.IsNullOrEmpty(display))
                    {
                        g.DrawString(display, font, txtBrush, textRect, sf);
                    }
                }

                // Blinking Canopy caret `|` on transcript bubbles while holding (hidden during fade-out)
                if (isTranscript && opacity >= 0.99 && (now % 1.0) < 0.5)
                {
                    float caretX = textRect.Left;
                    float caretY = textRect.Top + 1f * scale;
                    float caretH = Math.Min(textRect.Height, font.GetHeight(g) * 0.88f);

                    if (!string.IsNullOrEmpty(display))
                    {
                        try
                        {
                            using (var mSf = (StringFormat)sf.Clone())
                            {
                                mSf.SetMeasurableCharacterRanges(new[] { new CharacterRange(display.Length - 1, 1) });
                                Region[] regs = g.MeasureCharacterRanges(display, font, textRect, mSf);
                                if (regs != null && regs.Length > 0)
                                {
                                    RectangleF lastBounds = regs[0].GetBounds(g);
                                    for (int i = 0; i < regs.Length; i++) regs[i].Dispose();
                                    if (!lastBounds.IsEmpty && lastBounds.Width > 0f)
                                    {
                                        caretX = Math.Min(bodyRect.Right - padX + 2f * scale, lastBounds.Right + 1.5f * scale);
                                        caretY = lastBounds.Top + 1f * scale;
                                        caretH = Math.Max(10f * scale, lastBounds.Height - 2f * scale);
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    using (var caretBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(255, (float)opacity), FreefallTheme.Canopy.R, FreefallTheme.Canopy.G, FreefallTheme.Canopy.B)))
                    {
                        g.FillRectangle(caretBrush, caretX, caretY, Math.Max(1.6f, 1.6f * scale), caretH);
                    }
                }
            }
        }

        /// <summary>
        /// Single continuous rounded-bubble contour with curved quadratic-Bezier tail toward the Drop
        /// (ported from BubbleShape in BuddyViews.swift:263-281).
        /// </summary>
        private static GraphicsPath BuildBubblePath(RectangleF rect, float radius, float tailLen, float tailY, bool tailOnLeft, float scale)
        {
            var path = new GraphicsPath();
            float r = Math.Min(radius, Math.Min(rect.Width / 2f, rect.Height / 2f));
            float d = Math.Max(1f, r * 2f);
            float halfBase = Math.Min(5.5f * scale, Math.Max(2f, (rect.Height - d) / 2f));
            float x0 = rect.Left;
            float y0 = rect.Top;
            float x1 = rect.Right;
            float y1 = rect.Bottom;

            // Top-left arc -> Top-right arc
            path.AddArc(x0, y0, d, d, 180f, 90f);
            path.AddArc(x1 - d, y0, d, d, 270f, 90f);

            // Right edge (with optional curved tail)
            if (!tailOnLeft && halfBase >= 2.2f)
            {
                PointF pTop = new PointF(x1, tailY - halfBase);
                PointF pTip = new PointF(x1 + tailLen, tailY);
                PointF pBot = new PointF(x1, tailY + halfBase);
                PointF qTop = new PointF(x1 + 2f * scale, tailY - 1f * scale);
                PointF qBot = new PointF(x1 + 2f * scale, tailY + 1f * scale);

                path.AddLine(x1, y0 + r, pTop.X, pTop.Y);
                AddQuadBezier(path, pTop, qTop, pTip);
                AddQuadBezier(path, pTip, qBot, pBot);
                path.AddLine(pBot.X, pBot.Y, x1, y1 - r);
            }

            // Bottom-right arc -> Bottom-left arc
            path.AddArc(x1 - d, y1 - d, d, d, 0f, 90f);
            path.AddArc(x0, y1 - d, d, d, 90f, 90f);

            // Left edge (with optional curved tail)
            if (tailOnLeft && halfBase >= 2.2f)
            {
                PointF pBot = new PointF(x0, tailY + halfBase);
                PointF pTip = new PointF(x0 - tailLen, tailY);
                PointF pTop = new PointF(x0, tailY - halfBase);
                PointF qBot = new PointF(x0 - 2f * scale, tailY + 1f * scale);
                PointF qTop = new PointF(x0 - 2f * scale, tailY - 1f * scale);

                path.AddLine(x0, y1 - r, pBot.X, pBot.Y);
                AddQuadBezier(path, pBot, qBot, pTip);
                AddQuadBezier(path, pTip, qTop, pTop);
                path.AddLine(pTop.X, pTop.Y, x0, y0 + r);
            }

            path.CloseFigure();
            return path;
        }

        private static void AddQuadBezier(GraphicsPath path, PointF p0, PointF q, PointF p2)
        {
            // Exact degree elevation from quadratic Bezier (p0, q, p2) to cubic Bezier
            PointF c1 = new PointF(p0.X + (2f / 3f) * (q.X - p0.X), p0.Y + (2f / 3f) * (q.Y - p0.Y));
            PointF c2 = new PointF(p2.X + (2f / 3f) * (q.X - p2.X), p2.Y + (2f / 3f) * (q.Y - p2.Y));
            path.AddBezier(p0, c1, c2, p2);
        }

        /// <summary>
        /// Sleek Canopy step-number pill badge tucked on the top-left corner of a Highlight rect,
        /// clamped inside monitor bounds so it never clips off-screen.
        /// </summary>
        private static void DrawStepBadge(Graphics g, Rectangle targetRect, string text, int sw, int sh, Rectangle workLocal, float opacity, float scale)
        {
            using (var font = new Font("Segoe UI Semibold", 8.0f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                HotkeyPrefix = HotkeyPrefix.None
            })
            {
                SizeF sz = g.MeasureString(text, font, 160, sf);
                int padX = (int)Math.Ceiling(6.5f * scale);
                int h = Math.Max((int)Math.Ceiling(18f * scale), (int)Math.Ceiling(sz.Height) + (int)Math.Ceiling(3f * scale));
                int w = Math.Max(h + (int)Math.Ceiling(6f * scale), (int)Math.Ceiling(sz.Width) + padX * 2);
                int margin = (int)Math.Ceiling(6f * scale);

                int x = targetRect.Left - (int)Math.Round(2f * scale);
                int y = targetRect.Top - h + (int)Math.Round(4f * scale);
                if (sh < 90000 && y < workLocal.Top + margin)
                {
                    y = targetRect.Top + (int)Math.Round(3f * scale);
                }
                if (sw < 90000) x = Math.Max(workLocal.Left + margin, Math.Min(Math.Max(workLocal.Left + margin, workLocal.Right - w - margin), x));
                if (sh < 90000) y = Math.Max(workLocal.Top + margin, Math.Min(Math.Max(workLocal.Top + margin, workLocal.Bottom - h - margin), y));

                RectangleF box = new RectangleF(x, y, w, h);

                using (var shPath = RoundedRectF(new RectangleF(x, y + 1.5f * scale, w, h), h / 2f))
                using (var shBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(76, opacity), 0, 0, 0)))
                {
                    g.FillPath(shBrush, shPath);
                }

                using (var path = RoundedRectF(box, h / 2f))
                using (var bg = new SolidBrush(Color.FromArgb(ScaleAlpha(248, opacity), FreefallTheme.Canopy.R, FreefallTheme.Canopy.G, FreefallTheme.Canopy.B)))
                using (var rim = new Pen(Color.FromArgb(ScaleAlpha(90, opacity), 255, 255, 255), 1f * scale))
                using (var txt = new SolidBrush(Color.FromArgb(ScaleAlpha(255, opacity), 255, 255, 255)))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(rim, path);
                    g.DrawString(text, font, txt, box, sf);
                }
            }
        }

        private static long SumOverlapArea(Rectangle rect, List<Rectangle> avoidRects)
        {
            if (avoidRects == null || avoidRects.Count == 0) return 0;
            long total = 0;
            for (int i = 0; i < avoidRects.Count; i++)
            {
                Rectangle inter = Rectangle.Intersect(rect, avoidRects[i]);
                if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                {
                    total += (long)inter.Width * inter.Height;
                }
            }
            return total;
        }

        private static Point ClampPillPoint(int x, int y, int w, int h, int margin, Rectangle bounds)
        {
            int cx = x;
            int cy = y;
            if (bounds.Width < 90000)
            {
                int minX = bounds.Left + margin;
                int maxX = Math.Max(minX, bounds.Right - w - margin);
                cx = Math.Max(minX, Math.Min(maxX, cx));
            }
            if (bounds.Height < 90000)
            {
                int minY = bounds.Top + margin;
                int maxY = Math.Max(minY, bounds.Bottom - h - margin);
                cy = Math.Max(minY, Math.Min(maxY, cy));
            }
            return new Point(cx, cy);
        }

        /// <summary>
        /// Places a floating status/tag pill around `anchorRect` while actively avoiding all `avoidRects`
        /// (active Highlight rects on this monitor) by flipping above, below, or to the opposite side.
        /// </summary>
        internal static Point ComputeNonOverlappingPillLocation(
            Rectangle anchorRect,
            Size pillSize,
            int gap,
            int margin,
            int sw,
            int sh,
            List<Rectangle> avoidRects,
            bool preferBelow)
        {
            return ComputeNonOverlappingPillLocation(anchorRect, pillSize, gap, margin, new Rectangle(0, 0, sw, sh), avoidRects, preferBelow);
        }

        internal static Point ComputeNonOverlappingPillLocation(
            Rectangle anchorRect,
            Size pillSize,
            int gap,
            int margin,
            Rectangle bounds,
            List<Rectangle> avoidRects,
            bool preferBelow)
        {
            int w = Math.Max(1, pillSize.Width);
            int h = Math.Max(1, pillSize.Height);
            int cx = anchorRect.Left + anchorRect.Width / 2;
            int cy = anchorRect.Top + anchorRect.Height / 2;

            bool roomBelow = (bounds.Height >= 90000) || (anchorRect.Bottom + gap + h <= bounds.Bottom - margin);
            bool tryBelowFirst = preferBelow && roomBelow;

            Point below = ClampPillPoint(cx - w / 2, anchorRect.Bottom + gap, w, h, margin, bounds);
            Point above = ClampPillPoint(cx - w / 2, anchorRect.Top - gap - h, w, h, margin, bounds);
            Point left = ClampPillPoint(anchorRect.Left - gap - w, cy - h / 2, w, h, margin, bounds);
            Point right = ClampPillPoint(anchorRect.Right + gap, cy - h / 2, w, h, margin, bounds);

            var candidates = new List<Point>(16);
            if (tryBelowFirst)
            {
                candidates.Add(below);
                candidates.Add(above);
            }
            else
            {
                candidates.Add(above);
                candidates.Add(below);
            }
            candidates.Add(left);
            candidates.Add(right);

            if (avoidRects != null && avoidRects.Count > 0)
            {
                for (int i = 0; i < avoidRects.Count; i++)
                {
                    Rectangle ar = avoidRects[i];
                    candidates.Add(ClampPillPoint(ar.Left - gap - w, anchorRect.Bottom + gap, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(ar.Left - gap - w, anchorRect.Top - gap - h, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(ar.Left - gap - w, cy - h / 2, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(ar.Right + gap, cy - h / 2, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(cx - w / 2, ar.Top - gap - h, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(cx - w / 2, ar.Bottom + gap, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(ar.Left, ar.Top - gap - h, w, h, margin, bounds));
                    candidates.Add(ClampPillPoint(ar.Left, ar.Bottom + gap, w, h, margin, bounds));
                }
            }

            Point best = candidates[0];
            long bestAvoid = long.MaxValue;
            long bestAnchor = long.MaxValue;

            for (int i = 0; i < candidates.Count; i++)
            {
                Point c = candidates[i];
                Rectangle box = new Rectangle(c.X, c.Y, w, h);
                long avoidOv = SumOverlapArea(box, avoidRects);
                Rectangle aInter = Rectangle.Intersect(box, anchorRect);
                long anchorOv = (!aInter.IsEmpty && aInter.Width > 0 && aInter.Height > 0)
                    ? (long)aInter.Width * aInter.Height
                    : 0;

                if (avoidOv == 0 && anchorOv == 0)
                {
                    return c;
                }
                if (avoidOv < bestAvoid || (avoidOv == bestAvoid && anchorOv < bestAnchor))
                {
                    best = c;
                    bestAvoid = avoidOv;
                    bestAnchor = anchorOv;
                }
            }

            return best;
        }

        /// <summary>
        /// Screen-clamped callout tag pill: prefers below the target rect, flips above/opposite side
        /// to stay inside monitor working area (above taskbar) and avoid overlapping active Highlight rects (Overlay.swift:172-183).
        /// </summary>
        private static void DrawTagPill(Graphics g, Rectangle targetRect, string text, Color accent, int sw, int sh, Rectangle workLocal, float opacity, float scale, List<Rectangle> avoidRects)
        {
            using (var font = new Font("Segoe UI Semibold", 9.6f * scale, FontStyle.Regular))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF sz = g.MeasureString(text, font, 340, sf);
                int padX = (int)Math.Ceiling(11f * scale);
                int padY = (int)Math.Ceiling(5f * scale);
                int w = (int)Math.Ceiling(sz.Width) + padX * 2;
                int h = (int)Math.Ceiling(sz.Height) + padY * 2;
                int gap = (int)Math.Ceiling(9f * scale);
                int margin = (int)Math.Ceiling(8f * scale);

                Rectangle tagBounds = (sw < 90000 && sh < 90000)
                    ? new Rectangle(workLocal.Left, workLocal.Top, workLocal.Width, Math.Max(40, workLocal.Height - (int)Math.Ceiling(4f * scale)))
                    : new Rectangle(0, 0, sw, sh);
                Point pos = ComputeNonOverlappingPillLocation(targetRect, new Size(w, h), gap, margin, tagBounds, avoidRects, true);
                int x = pos.X;
                int y = pos.Y;

                Rectangle box = new Rectangle(x, y, w, h);

                // Soft shadow pass
                using (var shPath = RoundedRectF(new RectangleF(x, y + 3f * scale, w, h), h / 2f))
                using (var shBrush = new SolidBrush(Color.FromArgb(ScaleAlpha(58, opacity), 0, 0, 0)))
                {
                    g.FillPath(shBrush, shPath);
                }

                Color tagBgCol = FreefallTheme.IsLight
                    ? Color.FromArgb(ScaleAlpha(244, opacity), FreefallTheme.SurfaceElevated.R, FreefallTheme.SurfaceElevated.G, FreefallTheme.SurfaceElevated.B)
                    : Color.FromArgb(ScaleAlpha(238, opacity), 20, 23, 31);
                Color tagTxtCol = FreefallTheme.IsLight ? FreefallTheme.Ink : Color.White;
                using (var path = RoundedRectF(new RectangleF(box.X, box.Y, box.Width, box.Height), h / 2f))
                using (var bg = new SolidBrush(tagBgCol))
                using (var border = new Pen(Color.FromArgb(ScaleAlpha(235, opacity), accent.R, accent.G, accent.B), 1.8f * scale))
                using (var txt = new SolidBrush(Color.FromArgb(ScaleAlpha(255, opacity), tagTxtCol.R, tagTxtCol.G, tagTxtCol.B)))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                    g.DrawString(text, font, txt, new RectangleF(x + padX, y, w - padX * 2 + 4f, h), sf);
                }
            }
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            return RoundedRectF(new RectangleF(r.X, r.Y, r.Width, r.Height), radius);
        }

        public static GraphicsPath RoundedRectF(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(Math.Max(1f, r.Width), Math.Max(1f, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseSurface();
            if (_ulwBuf != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_ulwBuf); } catch { }
                _ulwBuf = IntPtr.Zero;
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Coordinates per-monitor per-pixel alpha overlays, the 60 FPS Freefall Drop buddy,
    /// interactive click-through Stop pill, and Epic Pen user drawing on screen.
    /// </summary>
    public sealed class OverlayForm : IDisposable
    {
        private const int ActiveFrameIntervalMs = 16;
        private const int IdleFrameIntervalMs = 125;
        private const int DormantFrameIntervalMs = 500;

        private readonly List<MonitorOverlayWindow> _windows = new List<MonitorOverlayWindow>();
        private readonly List<ScreenMark> _marks = new List<ScreenMark>();
        private readonly object _marksLock = new object();
        private readonly Timer _animTimer;
        private readonly Control _uiMarshaler;

        public readonly BuddyAnimator Buddy = new BuddyAnimator();
        public PenTool ActiveTool = PenTool.Cursor;
        public Color ActivePenColor = FreefallTheme.Yellow;
        public float ActivePenWidth = 4f;
        public float ActiveHighlighterWidth = 24f;
        public bool ShareUserInkWithAi = true;

        private ScreenMark _draftMark;
        private Point _dragStart;
        private long _marksRev = 1;
        private bool _visibleToCapture = true;
        private List<Rectangle> _clipRects;
        private string _privateBoundaryLabel = "";
        private double _strokeHudUntil = -1.0;
        private float _strokeHudWidth = 4f;
        private Point _strokeHudPt = Point.Empty;
        private Rectangle _pillRect = Rectangle.Empty;
        private Rectangle _stopBtnRect = Rectangle.Empty;
        private bool _hoveringStopBtn = false;
        private bool _disposed = false;

        public event Action<PenTool> ToolChanged;
        public event Action StopRequested;
        public event Action<float> StrokeWidthChanged;

        public bool VisibleToCapture { get { return _visibleToCapture; } }
        public Rectangle PillRect { get { return _pillRect; } }
        public Rectangle StopBtnRect { get { return _stopBtnRect; } }
        public int CurrentFrameIntervalMs { get { return _animTimer != null ? _animTimer.Interval : 0; } }

        public OverlayForm(Control uiMarshaler = null)
        {
            _uiMarshaler = uiMarshaler;
            RebuildWindows();

            Buddy.ActivityStarted += WakeHighRefreshRate;

            _animTimer = new Timer { Interval = ActiveFrameIntervalMs }; // Adaptive 60 Hz active / 8 Hz calm idle
            _animTimer.Tick += delegate { StepFrame(); };
            _animTimer.Start();
        }

        private void SetFrameInterval(int intervalMs)
        {
            if (_disposed || _animTimer == null) return;
            if (_animTimer.Interval != intervalMs)
            {
                _animTimer.Interval = intervalMs;
            }
        }

        private void WakeHighRefreshRate()
        {
            if (_disposed) return;
            RunUi(() => SetFrameInterval(ActiveFrameIntervalMs));
        }

        public void RebuildWindows()
        {
            foreach (var w in _windows) { try { w.Close(); w.Dispose(); } catch { } }
            _windows.Clear();
            foreach (var d in Win32.ListDisplays())
            {
                var w = new MonitorOverlayWindow(d, this, _visibleToCapture);
                w.Show();
                w.SetClickThrough(ActiveTool == PenTool.Cursor);
                _windows.Add(w);
            }
        }

        public void RebuildDisplays()
        {
            RunUi(() =>
            {
                RebuildWindows();
                StepFrame();
            });
        }

        public void RefreshTheme()
        {
            RunUi(() =>
            {
                WakeHighRefreshRate();
                StepFrame();
            });
        }

        public void SetVisibleToCapture(bool visible)
        {
            RunUi(() =>
            {
                _visibleToCapture = visible;
                for (int i = 0; i < _windows.Count; i++)
                {
                    _windows[i].SetVisibleToCapture(visible);
                }
            });
        }

        public void SetClipRects(List<Rectangle> rects)
        {
            lock (_marksLock)
            {
                if (rects == null || rects.Count == 0) _clipRects = null;
                else _clipRects = new List<Rectangle>(rects);
                _marksRev++;
            }
            WakeHighRefreshRate();
        }

        public void SetPrivateBoundaryLabel(string appName)
        {
            string clean = (appName ?? "").Trim();
            bool changed = false;
            lock (_marksLock)
            {
                if (!string.Equals(_privateBoundaryLabel, clean, StringComparison.Ordinal))
                {
                    _privateBoundaryLabel = clean;
                    _marksRev++;
                    changed = true;
                }
            }
            if (changed) WakeHighRefreshRate();
        }

        public void SetPrivateBoundary(List<Rectangle> rects, string appName)
        {
            string clean = (appName ?? "").Trim();
            lock (_marksLock)
            {
                if (rects == null || rects.Count == 0) _clipRects = null;
                else _clipRects = new List<Rectangle>(rects);
                _privateBoundaryLabel = clean;
                _marksRev++;
            }
            WakeHighRefreshRate();
        }

        public void AddInspectMark(Rectangle rect, int ttlMs = 1200)
        {
            int clampedMs = Math.Max(200, ttlMs);
            AddMark(new ScreenMark
            {
                Kind = MarkKind.Inspect,
                Rect = rect,
                Color = FreefallTheme.Sky,
                FromUser = false,
                FadeSeconds = Math.Min(0.8, clampedMs / 1000.0),
                ExpiresAt = DateTime.UtcNow.AddMilliseconds(clampedMs)
            });
        }

        public void AddTargetPreview(Point pt)
        {
            Buddy.DismissTranscriptBubble();
            DateTime nowUtc = DateTime.UtcNow;
            AddMark(new ScreenMark
            {
                Kind = MarkKind.TargetRing,
                P1 = pt,
                Color = FreefallTheme.Canopy,
                FromUser = false,
                CreatedAtUtc = nowUtc,
                FadeSeconds = 0.28,
                ExpiresAt = nowUtc.AddSeconds(0.28)
            });
        }

        public void AddActionEffect(string label, Point? p1, Point? p2)
        {
            Buddy.DismissTranscriptBubble();
            DateTime nowUtc = DateTime.UtcNow;
            if (p1.HasValue && p2.HasValue && p1.Value != p2.Value)
            {
                AddMark(new ScreenMark
                {
                    Kind = MarkKind.DragTrail,
                    P1 = p1.Value,
                    P2 = p2.Value,
                    Color = FreefallTheme.Canopy,
                    FromUser = false,
                    CreatedAtUtc = nowUtc,
                    FadeSeconds = 0.65,
                    ExpiresAt = nowUtc.AddSeconds(0.65)
                });
            }
            else if (p1.HasValue)
            {
                AddMark(new ScreenMark
                {
                    Kind = MarkKind.ClickRipple,
                    P1 = p1.Value,
                    Color = FreefallTheme.Canopy,
                    FromUser = false,
                    CreatedAtUtc = nowUtc,
                    FadeSeconds = 0.45,
                    ExpiresAt = nowUtc.AddSeconds(0.45)
                });
            }

            if (!string.IsNullOrWhiteSpace(label))
            {
                string caption = label.Trim();
                RunUi(() =>
                {
                    Buddy.ShowActionCaption(caption, BuddyAnimator.DefaultActionCaptionSeconds);
                });
            }
            WakeHighRefreshRate();
        }

        public void DismissGuideInk()
        {
            ClearAiMarks();
            Buddy.ClearBubble();
            Buddy.CancelPendingLandings();
            Buddy.ReleaseHold();
            RunUi(() => StepFrame());
        }

        public bool VerifyClickThroughStyles()
        {
            if (_windows.Count == 0) return false;
            foreach (var w in _windows)
            {
                var _ = w.Handle;
                if (!w.VerifyClickThroughStyles()) return false;
            }
            return true;
        }

        public bool VerifyNonFullscreenBounds(out string detail)
        {
            detail = "";
            if (_windows.Count == 0)
            {
                detail = "no overlay windows created";
                return false;
            }
            for (int i = 0; i < _windows.Count; i++)
            {
                var w = _windows[i];
                var d = w.DisplayInfo;
                if (d == null)
                {
                    detail = "window[" + i + "] missing DisplayInfo";
                    return false;
                }
                Rectangle wb = w.Bounds;
                Rectangle mon = new Rectangle(d.X, d.Y, Math.Max(1, d.Width), Math.Max(1, d.Height));
                if (wb.Width <= 0 || wb.Height <= 0)
                {
                    detail = "window[" + i + "] invalid size " + wb;
                    return false;
                }
                if (wb.Width >= mon.Width && wb.Height >= mon.Height)
                {
                    detail = "window[" + i + "] covers full monitor " + mon + " with bounds " + wb;
                    return false;
                }
                if (wb.Left < mon.Left || wb.Top < mon.Top || wb.Right > mon.Right || wb.Bottom > mon.Bottom)
                {
                    detail = "window[" + i + "] extends outside monitor " + mon + " with bounds " + wb;
                    return false;
                }
                Win32.RECT wr;
                if (w.IsHandleCreated && Win32.GetWindowRect(w.Handle, out wr))
                {
                    int rw = wr.Right - wr.Left;
                    int rh = wr.Bottom - wr.Top;
                    if (rw >= mon.Width && rh >= mon.Height)
                    {
                        detail = "window[" + i + "] Win32 WindowRect " + rw + "x" + rh + " covers full monitor " + mon.Width + "x" + mon.Height;
                        return false;
                    }
                }
            }
            // Verify auto-hide / no-taskbar fullscreen guard deterministically
            var synthetic = new DisplayInfo
            {
                Id = 99,
                X = 50000,
                Y = 50000,
                Width = 1920,
                Height = 1080,
                Scale = 1.0,
                IsMain = false,
                DeviceName = "\\\\.\\DISPLAY_SYNTHETIC_GUARD_TEST"
            };
            Rectangle guarded = MonitorOverlayWindow.ComputeOverlayWindowBounds(synthetic);
            if (guarded != new Rectangle(50000, 50000, 1920, 1079))
            {
                detail = "synthetic auto-hide guard expected (50000,50000,1920x1079), got " + guarded;
                return false;
            }
            detail = _windows.Count + " overlay window(s) strictly non-fullscreen";
            return true;
        }

        public void SetPenTool(PenTool tool)
        {
            RunUi(() =>
            {
                SetFrameInterval(ActiveFrameIntervalMs);
                ActiveTool = tool;
                bool passThrough = tool == PenTool.Cursor;
                foreach (var w in _windows) w.SetClickThrough(passThrough);
                var ev = ToolChanged;
                if (ev != null) ev(tool);
                StepFrame();
            });
        }

        public void AddMark(ScreenMark mark)
        {
            if (mark == null) return;
            if (mark.CreatedAtUtc == default(DateTime)) mark.CreatedAtUtc = DateTime.UtcNow;
            lock (_marksLock)
            {
                _marks.Add(mark);
                if (_marks.Count > 60) _marks.RemoveAt(0);
                _marksRev++;
            }
            WakeHighRefreshRate();
        }

        public void UndoLastUserMark()
        {
            bool changed = false;
            lock (_marksLock)
            {
                for (int i = _marks.Count - 1; i >= 0; i--)
                {
                    if (_marks[i].FromUser)
                    {
                        _marks.RemoveAt(i);
                        _marksRev++;
                        changed = true;
                        break;
                    }
                }
            }
            if (changed) WakeHighRefreshRate();
        }

        public void ClearMarks(bool userOnly = false)
        {
            lock (_marksLock)
            {
                if (userOnly) _marks.RemoveAll(m => m.FromUser);
                else _marks.Clear();
                _draftMark = null;
                _marksRev++;
            }
            WakeHighRefreshRate();
        }

        public void ClearAiMarks()
        {
            bool changed = false;
            lock (_marksLock)
            {
                int removed = _marks.RemoveAll(m => !m.FromUser);
                if (removed > 0)
                {
                    _marksRev++;
                    changed = true;
                }
            }
            if (changed) WakeHighRefreshRate();
        }

        public void ReplaceAiMarks(IEnumerable<ScreenMark> marks)
        {
            ReplaceAiMarks(marks, null);
        }

        public void ReplaceAiMarks(IEnumerable<ScreenMark> marks, string stepBadge)
        {
            DateTime nowUtc = DateTime.UtcNow;
            bool applyBadge = stepBadge != null;
            bool taggedFirst = false;
            lock (_marksLock)
            {
                _marks.RemoveAll(m => !m.FromUser);
                if (marks != null)
                {
                    foreach (var m in marks)
                    {
                        if (m == null) continue;
                        m.FromUser = false;
                        m.CreatedAtUtc = nowUtc;
                        if (applyBadge)
                        {
                            if (!taggedFirst && !string.IsNullOrEmpty(stepBadge))
                            {
                                m.StepBadge = stepBadge;
                                taggedFirst = true;
                            }
                            else
                            {
                                m.StepBadge = "";
                            }
                        }
                        _marks.Add(m);
                    }
                }
                _marksRev++;
            }
            WakeHighRefreshRate();
        }

        public int MarkCount { get { lock (_marksLock) return _marks.Count; } }

        public List<ScreenMark> SnapshotUserMarks()
        {
            lock (_marksLock)
            {
                var outList = new List<ScreenMark>();
                if (!ShareUserInkWithAi) return outList;
                for (int i = 0; i < _marks.Count; i++)
                {
                    if (_marks[i].FromUser) outList.Add(_marks[i]);
                }
                return outList;
            }
        }

        internal void HandlePillMouseDown(Point globalPt)
        {
            if (!_stopBtnRect.IsEmpty && Rectangle.Inflate(_stopBtnRect, 3, 3).Contains(globalPt))
            {
                var ev = StopRequested;
                if (ev != null) ev();
            }
        }

        internal void AdjustStrokeWidth(int stepDelta)
        {
            if (ActiveTool == PenTool.Cursor || stepDelta == 0) return;
            float newWidth;
            if (ActiveTool == PenTool.Highlighter)
            {
                ActiveHighlighterWidth = Math.Max(10f, Math.Min(64f, ActiveHighlighterWidth + stepDelta * 3f));
                newWidth = ActiveHighlighterWidth;
                if (_draftMark != null && _draftMark.Kind == MarkKind.FreehandHighlighter)
                {
                    _draftMark.StrokeWidth = ActiveHighlighterWidth;
                }
            }
            else
            {
                ActivePenWidth = Math.Max(2f, Math.Min(24f, ActivePenWidth + stepDelta * 1f));
                newWidth = ActivePenWidth;
                if (_draftMark != null && _draftMark.Kind != MarkKind.FreehandHighlighter)
                {
                    _draftMark.StrokeWidth = ActivePenWidth;
                }
            }

            _strokeHudWidth = newWidth;
            _strokeHudPt = Win32.CursorPosition();
            _strokeHudUntil = Buddy.Now + 0.85;
            WakeHighRefreshRate();

            var ev = StrokeWidthChanged;
            if (ev != null) ev(newWidth);
        }

        private static Point SnapPoint45(Point anchor, Point current)
        {
            double dx = current.X - anchor.X;
            double dy = current.Y - anchor.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1.0) return current;
            double step = Math.PI / 4.0;
            double snapped = Math.Round(Math.Atan2(dy, dx) / step) * step;
            return new Point(
                (int)Math.Round(anchor.X + Math.Cos(snapped) * len),
                (int)Math.Round(anchor.Y + Math.Sin(snapped) * len));
        }

        internal void HandleDrawMouseDown(Point globalPt)
        {
            if (ActiveTool == PenTool.Cursor) return;
            SetFrameInterval(ActiveFrameIntervalMs);
            _dragStart = globalPt;
            if (ActiveTool == PenTool.Highlighter || ActiveTool == PenTool.Pen)
            {
                _draftMark = new ScreenMark
                {
                    Kind = ActiveTool == PenTool.Highlighter ? MarkKind.FreehandHighlighter : MarkKind.FreehandPen,
                    Color = ActivePenColor,
                    StrokeWidth = ActiveTool == PenTool.Highlighter ? ActiveHighlighterWidth : ActivePenWidth,
                    Points = new List<Point> { globalPt },
                    FromUser = true
                };
            }
            else if (ActiveTool == PenTool.Box)
            {
                _draftMark = new ScreenMark
                {
                    Kind = MarkKind.Highlight,
                    Rect = new Rectangle(globalPt.X, globalPt.Y, 2, 2),
                    StrokeWidth = ActivePenWidth,
                    Color = ActivePenColor,
                    FromUser = true
                };
            }
            else if (ActiveTool == PenTool.Circle)
            {
                _draftMark = new ScreenMark
                {
                    Kind = MarkKind.Circle,
                    P1 = globalPt,
                    Radius = 10,
                    StrokeWidth = ActivePenWidth,
                    Color = ActivePenColor,
                    FromUser = true
                };
            }
            else if (ActiveTool == PenTool.Arrow)
            {
                _draftMark = new ScreenMark
                {
                    Kind = MarkKind.Arrow,
                    P1 = globalPt,
                    P2 = globalPt,
                    StrokeWidth = ActivePenWidth,
                    Color = ActivePenColor,
                    FromUser = true
                };
            }
        }

        internal void HandleDrawMouseMove(Point globalPt)
        {
            if (_draftMark == null) return;
            bool shiftHeld = Win32.IsKeyDown(Win32.VK_SHIFT);

            if (_draftMark.Kind == MarkKind.FreehandHighlighter || _draftMark.Kind == MarkKind.FreehandPen)
            {
                var pts = _draftMark.Points;
                if (shiftHeld)
                {
                    Point snapped = SnapPoint45(_dragStart, globalPt);
                    pts.Clear();
                    pts.Add(_dragStart);
                    pts.Add(snapped);
                }
                else
                {
                    Point last = pts[pts.Count - 1];
                    if (Math.Abs(globalPt.X - last.X) + Math.Abs(globalPt.Y - last.Y) >= 4)
                    {
                        pts.Add(globalPt);
                    }
                }
            }
            else if (_draftMark.Kind == MarkKind.Highlight)
            {
                if (shiftHeld)
                {
                    int dx = globalPt.X - _dragStart.X;
                    int dy = globalPt.Y - _dragStart.Y;
                    int side = Math.Max(4, Math.Max(Math.Abs(dx), Math.Abs(dy)));
                    int x = dx >= 0 ? _dragStart.X : (_dragStart.X - side);
                    int y = dy >= 0 ? _dragStart.Y : (_dragStart.Y - side);
                    _draftMark.Rect = new Rectangle(x, y, side, side);
                }
                else
                {
                    int x = Math.Min(_dragStart.X, globalPt.X);
                    int y = Math.Min(_dragStart.Y, globalPt.Y);
                    int w = Math.Max(4, Math.Abs(globalPt.X - _dragStart.X));
                    int h = Math.Max(4, Math.Abs(globalPt.Y - _dragStart.Y));
                    _draftMark.Rect = new Rectangle(x, y, w, h);
                }
            }
            else if (_draftMark.Kind == MarkKind.Circle)
            {
                double dx = globalPt.X - _dragStart.X;
                double dy = globalPt.Y - _dragStart.Y;
                _draftMark.Radius = Math.Max(12, (int)Math.Sqrt(dx * dx + dy * dy));
            }
            else if (_draftMark.Kind == MarkKind.Arrow)
            {
                _draftMark.P2 = shiftHeld ? SnapPoint45(_dragStart, globalPt) : globalPt;
            }
        }

        internal void HandleDrawMouseUp(Point globalPt)
        {
            if (_draftMark == null) return;
            HandleDrawMouseMove(globalPt);
            lock (_marksLock)
            {
                _marks.Add(_draftMark);
                _draftMark = null;
                _marksRev++;
            }
        }

        public void StepFrame()
        {
            Point cursor = Win32.CursorPosition();
            Buddy.Advance(cursor);

            List<ScreenMark> snapshot;
            List<Rectangle> clipSnapshot;
            string boundaryLabel;
            ScreenMark draft;
            long rev;
            DateTime nowUtc = DateTime.UtcNow;
            lock (_marksLock)
            {
                int removed = _marks.RemoveAll(m => m.ExpiresAt.HasValue && m.ExpiresAt.Value <= nowUtc);
                if (removed > 0) _marksRev++;
                snapshot = new List<ScreenMark>(_marks);
                clipSnapshot = _clipRects != null ? new List<Rectangle>(_clipRects) : null;
                boundaryLabel = _privateBoundaryLabel;
                draft = _draftMark;
                rev = _marksRev;
            }

            bool drawMode = ActiveTool != PenTool.Cursor;
            bool cursorInAnyWorkArea = false;
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].GetGlobalWorkingArea().Contains(cursor))
                {
                    cursorInAnyWorkArea = true;
                    break;
                }
            }
            bool hoverStopNow = !drawMode && cursorInAnyWorkArea && !_stopBtnRect.IsEmpty && Rectangle.Inflate(_stopBtnRect, 3, 3).Contains(cursor);
            _hoveringStopBtn = hoverStopNow;

            double strokeHudAlpha = 0.0;
            if (drawMode && _strokeHudUntil > 0.0)
            {
                double rem = _strokeHudUntil - Buddy.Now;
                if (rem <= 0.0)
                {
                    _strokeHudUntil = -1.0;
                }
                else
                {
                    strokeHudAlpha = rem < 0.25 ? (rem / 0.25) : 1.0;
                }
            }

            Rectangle aggPill = Rectangle.Empty;
            Rectangle aggStop = Rectangle.Empty;

            for (int i = 0; i < _windows.Count; i++)
            {
                var w = _windows[i];
                w.RenderFrame(
                    Buddy,
                    snapshot,
                    draft,
                    drawMode,
                    rev,
                    clipSnapshot,
                    boundaryLabel,
                    _hoveringStopBtn,
                    _strokeHudWidth,
                    _strokeHudPt,
                    strokeHudAlpha,
                    nowUtc);
                if (!w.LastPillRect.IsEmpty)
                {
                    aggPill = w.LastPillRect;
                    aggStop = w.LastStopBtnRect;
                }
            }

            _pillRect = aggPill;
            _stopBtnRect = aggStop;

            // Dynamically toggle WS_EX_TRANSPARENT ONLY while cursor genuinely hovers the interactive Stop button
            // AND strictly inside the monitor's WorkingArea (NEVER while cursor is inside the Windows taskbar region).
            bool anyInteractiveInCursorMode = false;
            for (int i = 0; i < _windows.Count; i++)
            {
                var w = _windows[i];
                if (drawMode)
                {
                    w.SetClickThrough(false, false, false);
                }
                else
                {
                    bool inWorkArea = w.GetGlobalWorkingArea().Contains(cursor);
                    bool overStop = inWorkArea && !w.LastStopBtnRect.IsEmpty && Rectangle.Inflate(w.LastStopBtnRect, 3, 3).Contains(cursor);
                    bool overPill = inWorkArea && !w.LastPillRect.IsEmpty && Rectangle.Inflate(w.LastPillRect, 2, 2).Contains(cursor);
                    w.SetClickThrough(!overStop, overPill, overStop);
                    if (!w.IsClickThrough) anyInteractiveInCursorMode = true;
                }
            }

            // Adaptive frame pacing:
            // - 60 Hz (16ms) during any animation/interaction
            // - 2 Hz (500ms) when Buddy is hidden, zero marks, and Cursor tool is active
            // - 8 Hz (125ms) during calm idle breathing
            bool anyMarkAnimating = false;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var m = snapshot[i];
                if (m.IsFading(nowUtc) || (!m.FromUser && m.IsEntering(nowUtc)))
                {
                    anyMarkAnimating = true;
                    break;
                }
            }

            bool buddyVisible = Buddy.ShowBuddy;
            bool cursorNearPill = buddyVisible && !_pillRect.IsEmpty && Rectangle.Inflate(_pillRect, 40, 40).Contains(cursor);
            bool buddyStateActive = buddyVisible && (
                Buddy.State == BuddyState.Listening ||
                Buddy.State == BuddyState.Thinking ||
                Buddy.State == BuddyState.Working ||
                Buddy.State == BuddyState.Waiting ||
                Buddy.IsStateTransitioning ||
                Buddy.IsLandingSquishing ||
                Buddy.BurstStart.HasValue ||
                Math.Abs(Buddy.Shake) > 0.01f);

            bool needsHighRefresh =
                Buddy.Flight != null ||
                anyInteractiveInCursorMode ||
                (buddyVisible && (
                    buddyStateActive ||
                    Buddy.IsBubbleAnimating() ||
                    Buddy.RippleProgress > 0.0 ||
                    cursorNearPill ||
                    Buddy.IsChasingCursor(cursor))) ||
                drawMode ||
                draft != null ||
                strokeHudAlpha > 0.02 ||
                anyMarkAnimating;

            if (needsHighRefresh)
            {
                SetFrameInterval(ActiveFrameIntervalMs);
            }
            else if (!buddyVisible && snapshot.Count == 0 && ActiveTool == PenTool.Cursor && draft == null)
            {
                SetFrameInterval(DormantFrameIntervalMs);
            }
            else
            {
                SetFrameInterval(IdleFrameIntervalMs);
            }
        }

        private void RunUi(Action a)
        {
            if (_uiMarshaler != null && _uiMarshaler.InvokeRequired)
            {
                try { _uiMarshaler.BeginInvoke(a); } catch { }
            }
            else a();
        }

        public void Close() { Dispose(); }

        public void Dispose()
        {
            _disposed = true;
            Buddy.ActivityStarted -= WakeHighRefreshRate;
            _animTimer.Stop();
            _animTimer.Dispose();
            foreach (var w in _windows) { try { w.Close(); w.Dispose(); } catch { } }
            _windows.Clear();
        }
    }

    /// <summary>
    /// Compact floating Epic Pen drawing dock (toggleable via Draw button or Ctrl+Shift+D).
    /// Respects FreefallTheme.VisibleToCapture (and stays visible during remote desktop / screen sharing).
    /// Dynamically sized so every tool, circular swatch, Undo, Clear, and Close button fits cleanly.
    /// </summary>
    public sealed class EpicPenDock : Form
    {
        private readonly OverlayForm _overlay;
        private readonly Dictionary<PenTool, OverlayPillButton> _toolBtns = new Dictionary<PenTool, OverlayPillButton>();
        private readonly Dictionary<Color, ColorSwatchButton> _colorBtns = new Dictionary<Color, ColorSwatchButton>();
        private readonly List<Panel> _dividers = new List<Panel>();
        private readonly OverlayPillButton _undoBtn;
        private readonly OverlayPillButton _clearBtn;
        private readonly OverlayPillButton _closeBtn;
        private readonly ToolTip _toolTip = new ToolTip();
        private bool _dwmRounded = false;

        public EpicPenDock(OverlayForm overlay)
        {
            _overlay = overlay;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = FreefallTheme.Surface;
            DoubleBuffered = true;

            MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    Win32.ReleaseCapture();
                    Win32.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
                }
            };

            int x = 16; // Space on left for subtle 2x3 drag grip
            AddToolBtn(PenTool.Cursor, OverlayIconKind.Cursor, "Cursor", "Click-through mode (Esc)", ref x, 58);
            AddToolBtn(PenTool.Highlighter, OverlayIconKind.Highlighter, "Highlight", "Translucent highlighter (Shift: straight · Scroll: size)", ref x, 72);
            AddToolBtn(PenTool.Pen, OverlayIconKind.Pen, "Pen", "Freehand pen (Shift: straight 45° · Scroll: size)", ref x, 48);
            AddToolBtn(PenTool.Box, OverlayIconKind.Box, "Box", "Highlight rectangle (Shift: square · Scroll: thickness)", ref x, 46);
            AddToolBtn(PenTool.Circle, OverlayIconKind.Circle, "Circle", "Circle callout (Scroll: thickness)", ref x, 54);
            AddToolBtn(PenTool.Arrow, OverlayIconKind.Arrow, "Arrow", "Directional arrow (Shift: snap 45° · Scroll: thickness)", ref x, 56);

            AddDivider(ref x);

            Color[] colors = new[]
            {
                FreefallTheme.Yellow,
                FreefallTheme.Canopy,
                Color.FromArgb(255, 56, 210, 255),
                FreefallTheme.Landed,
                FreefallTheme.Cutaway
            };
            string[] colorNames = new[] { "Yellow", "Canopy Orange", "Sky Blue", "Emerald", "Coral Red" };
            for (int i = 0; i < colors.Length; i++)
            {
                Color captured = colors[i];
                var sw = new ColorSwatchButton
                {
                    SwatchColor = captured,
                    Location = new Point(x, 13),
                    Size = new Size(20, 20)
                };
                _toolTip.SetToolTip(sw, colorNames[i]);
                sw.Click += delegate
                {
                    _overlay.ActivePenColor = captured;
                    if (_overlay.ActiveTool == PenTool.Cursor) _overlay.SetPenTool(PenTool.Highlighter);
                    RefreshSelection();
                };
                _colorBtns[captured] = sw;
                Controls.Add(sw);
                x += 22;
            }

            AddDivider(ref x);

            _undoBtn = MakeMiniBtn(OverlayIconKind.Undo, "Undo", x, 54);
            _toolTip.SetToolTip(_undoBtn, "Undo last stroke (Ctrl+Z)");
            _undoBtn.Click += delegate { _overlay.UndoLastUserMark(); };
            Controls.Add(_undoBtn);
            x += 57;

            _clearBtn = MakeMiniBtn(OverlayIconKind.Clear, "Clear", x, 54);
            _toolTip.SetToolTip(_clearBtn, "Clear all drawings");
            _clearBtn.Click += delegate { _overlay.ClearMarks(); };
            Controls.Add(_clearBtn);
            x += 57;

            _closeBtn = MakeMiniBtn(OverlayIconKind.Close, "", x, 28);
            StyleCloseButton();
            _toolTip.SetToolTip(_closeBtn, "Close drawing dock (Esc)");
            _closeBtn.Click += delegate
            {
                _overlay.SetPenTool(PenTool.Cursor);
                Hide();
            };
            Controls.Add(_closeBtn);
            x += 28;

            Size = new Size(x + 10, 46);

            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(work.Left + (work.Width - Width) / 2, work.Top + 18);

            _overlay.ToolChanged += delegate { RefreshSelection(); };
            RefreshSelection();
        }

        private const int WM_EXITSIZEMOVE = 0x0232;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                ClampToWorkingArea();
            }
        }

        private void ClampToWorkingArea()
        {
            if (IsDisposed) return;
            try
            {
                Screen scr = Screen.FromRectangle(Bounds);
                Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                int margin = 10;
                int maxX = Math.Max(work.Left + margin, work.Right - Width - margin);
                int maxY = Math.Max(work.Top + margin, work.Bottom - Height - margin);
                int cx = Math.Max(work.Left + margin, Math.Min(maxX, Left));
                int cy = Math.Max(work.Top + margin, Math.Min(maxY, Top));
                if (cx != Left || cy != Top)
                {
                    Location = new Point(cx, cy);
                }
            }
            catch { }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) ClampToWorkingArea();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            OverlayNative.SetCaptureVisibility(Handle, FreefallTheme.VisibleToCapture);
            _dwmRounded = FreefallGfx.IsWin11OrNewer;
            if (!_dwmRounded)
            {
                using (var path = MonitorOverlayWindow.RoundedRectF(new RectangleF(0f, 0f, Width, Height), 8f))
                {
                    var old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.CanopyDark, 0.95);
            ClampToWorkingArea();
        }

        public void SetVisibleToCapture(bool visible)
        {
            if (IsHandleCreated && !IsDisposed)
            {
                OverlayNative.SetCaptureVisibility(Handle, visible);
            }
        }

        private void StyleCloseButton()
        {
            if (_closeBtn == null) return;
            _closeBtn.NormalBack = FreefallTheme.CutawaySoft;
            _closeBtn.HoverBack = FreefallTheme.IsLight
                ? FreefallGfx.AdjustBrightness(FreefallTheme.CutawaySoft, -12)
                : Color.FromArgb(88, 38, 50);
            _closeBtn.PressBack = FreefallTheme.IsLight
                ? FreefallGfx.AdjustBrightness(FreefallTheme.CutawaySoft, -22)
                : Color.FromArgb(46, 24, 30);
            _closeBtn.NormalFore = FreefallTheme.Cutaway;
        }

        public void ApplyTheme(bool acrylicEnabled)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(ApplyTheme), acrylicEnabled); } catch { }
                return;
            }
            BackColor = FreefallTheme.Surface;
            for (int i = 0; i < _dividers.Count; i++)
            {
                _dividers[i].BackColor = FreefallTheme.Hairline;
            }
            if (_undoBtn != null)
            {
                _undoBtn.NormalBack = FreefallTheme.SurfaceElevated;
                _undoBtn.NormalFore = FreefallTheme.Ink;
                _undoBtn.DisabledBack = FreefallTheme.SurfaceSunken;
                _undoBtn.DisabledFore = FreefallTheme.Ink3;
                _undoBtn.BorderColor = FreefallTheme.IsLight ? FreefallTheme.Hairline : Color.Empty;
            }
            if (_clearBtn != null)
            {
                _clearBtn.NormalBack = FreefallTheme.SurfaceElevated;
                _clearBtn.NormalFore = FreefallTheme.Ink;
                _clearBtn.DisabledBack = FreefallTheme.SurfaceSunken;
                _clearBtn.DisabledFore = FreefallTheme.Ink3;
                _clearBtn.BorderColor = FreefallTheme.IsLight ? FreefallTheme.Hairline : Color.Empty;
            }
            StyleCloseButton();
            RefreshSelection();
            FreefallGfx.ApplyFormBackdrop(this, acrylicEnabled, FreefallTheme.CanopyDark, 0.95);
            Invalidate(true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Subtle 2x3 drag grip on left edge
            using (var dot = new SolidBrush(FreefallTheme.Ink3))
            {
                for (int row = 0; row < 3; row++)
                {
                    e.Graphics.FillEllipse(dot, 6f, 16f + row * 5.5f, 2.4f, 2.4f);
                    e.Graphics.FillEllipse(dot, 10.5f, 16f + row * 5.5f, 2.4f, 2.4f);
                }
            }

            // On Win11, DWMWA_BORDER_COLOR renders the crisp rounded outer border without clipping;
            // draw an anti-aliased rounded border only when falling back on Win10.
            if (!_dwmRounded)
            {
                using (var path = MonitorOverlayWindow.RoundedRectF(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 8f))
                using (var pen = new Pen(Color.FromArgb(165, FreefallTheme.CanopyDark.R, FreefallTheme.CanopyDark.G, FreefallTheme.CanopyDark.B), 1.2f))
                {
                    e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private void AddDivider(ref int x)
        {
            x += 4;
            var sep = new Panel
            {
                Location = new Point(x, 12),
                Size = new Size(1, 22),
                BackColor = FreefallTheme.Hairline
            };
            _dividers.Add(sep);
            Controls.Add(sep);
            x += 6;
        }

        private void AddToolBtn(PenTool tool, OverlayIconKind icon, string label, string tip, ref int x, int w)
        {
            var b = new OverlayPillButton
            {
                IconKind = icon,
                Text = label,
                Location = new Point(x, 9),
                Size = new Size(w, 28),
                Font = new Font("Segoe UI Semibold", 8.0f),
                CornerRadius = 7
            };
            _toolTip.SetToolTip(b, tip);
            b.Click += delegate { _overlay.SetPenTool(tool); };
            _toolBtns[tool] = b;
            Controls.Add(b);
            x += w + 3;
        }

        private static OverlayPillButton MakeMiniBtn(OverlayIconKind icon, string text, int x, int w)
        {
            return new OverlayPillButton
            {
                IconKind = icon,
                Text = text,
                Location = new Point(x, 9),
                Size = new Size(w, 28),
                NormalBack = FreefallTheme.SurfaceElevated,
                NormalFore = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 7.9f),
                CornerRadius = 7
            };
        }

        private void RefreshSelection()
        {
            if (InvokeRequired) { BeginInvoke(new Action(RefreshSelection)); return; }
            foreach (var kv in _toolBtns)
            {
                bool on = kv.Key == _overlay.ActiveTool;
                kv.Value.NormalBack = on ? FreefallTheme.Canopy : FreefallTheme.SurfaceElevated;
                kv.Value.HoverBack = on ? FreefallTheme.CanopyDeep : Color.Empty;
                kv.Value.PressBack = on ? FreefallTheme.CanopyDeep : Color.Empty;
                kv.Value.NormalFore = on ? Color.White : FreefallTheme.Ink2;
                kv.Value.BorderColor = (!on && FreefallTheme.IsLight) ? FreefallTheme.Hairline : Color.Empty;
                kv.Value.Invalidate();
            }
            foreach (var kv in _colorBtns)
            {
                kv.Value.Selected = (kv.Key.ToArgb() == _overlay.ActivePenColor.ToArgb());
                kv.Value.Invalidate();
            }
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

    /// <summary>
    /// Sleek floating step-by-step walkthrough card for Guide mode / `say "..."` responses.
    /// Excluded from capture so follow-up screenshots stay clean.
    /// Features Windows 11 DWM rounded corners, conditional dark scrollbar, crisp vector icons,
    /// custom-painted disabled Back button, and smooth hover/press states without focus rings.
    /// </summary>
    public sealed class ExplanationCard : Form
    {
        private const int CollapsedHeight = 250;
        private const int ExpandedHeight = 324;

        private readonly Panel _header;
        private readonly Panel _topSep;
        private readonly Panel _footerSep;
        private readonly Label _titleLabel;
        private readonly Panel _dotsPanel;
        private readonly TextBox _bodyBox;
        private readonly OverlayPillButton _copyBtn;
        private readonly OverlayPillButton _closeBtn;
        private readonly OverlayPillButton _backBtn;
        private readonly OverlayPillButton _replayBtn;
        private readonly OverlayPillButton _clarifyBtn;
        private readonly OverlayPillButton _fixBtn;
        private readonly OverlayPillButton _primaryBtn;
        private readonly Label _hintLabel;
        private readonly Panel _clarifyPanel;
        private readonly Panel _clarifyInputWrap;
        private readonly TextBox _clarifyInput;
        private readonly Label _clarifyPlaceholder;
        private readonly OverlayPillButton _clarifyAskBtn;
        private readonly OverlayPillButton _chipWhyBtn;
        private readonly OverlayPillButton _chipSimplerBtn;
        private readonly Label _clarifyBusyLabel;
        private readonly Timer _copiedTimer;
        private readonly object _contextLock = new object();
        private BoardStepContext _cachedContext;
        private string _copyAllText = "";
        private bool _hasNextStep = false;
        private bool _userDragged = false;
        private bool _dwmRounded = false;
        private bool _clarifyExpanded = false;
        private bool _clarifyBusy = false;
        private int _stepIndex = 0;
        private int _stepTotal = 1;

        public event Action NextRequested;
        public event Action BackRequested;
        public event Action ReplayRequested;
        public event Action DismissRequested;
        public event Action ClearRequested;
        public event Action<string> ClarifyRequested;
        public event Action FixRequested;

        public bool IsClarifyExpanded { get { return _clarifyExpanded; } }
        public bool IsClarifyBusy { get { return _clarifyBusy; } }
        public bool IsFixButtonVisible { get { return _fixBtn != null && _fixBtn.Visible; } }

        public ExplanationCard()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = FreefallTheme.Surface;
            DoubleBuffered = true;
            Size = new Size(466, CollapsedHeight);

            _copiedTimer = new Timer { Interval = 1300 };
            _copiedTimer.Tick += delegate
            {
                _copiedTimer.Stop();
                _copyBtn.Text = "Copy";
                _copyBtn.IconKind = OverlayIconKind.Copy;
                _copyBtn.NormalFore = FreefallTheme.Ink;
                _copyBtn.Invalidate();
            };

            // Draggable header strip
            _header = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(Width, 42),
                BackColor = FreefallTheme.Surface
            };
            _header.MouseDown += DragCardMouseDown;

            _titleLabel = new Label
            {
                Text = "UPDRAFT GUIDE",
                ForeColor = FreefallTheme.CanopyDark,
                Font = new Font("Segoe UI Semibold", 8.8f, FontStyle.Regular),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(16, 13)
            };
            _titleLabel.MouseDown += DragCardMouseDown;

            _dotsPanel = new Panel
            {
                Location = new Point(136, 11),
                Size = new Size(160, 20),
                BackColor = FreefallTheme.Surface
            };
            _dotsPanel.MouseDown += DragCardMouseDown;
            _dotsPanel.Paint += PaintProgressDots;

            _copyBtn = MakeMiniButton(OverlayIconKind.Copy, "Copy", new Point(Width - 16 - 28 - 6 - 62, 8), 62);
            _copyBtn.Click += delegate
            {
                try
                {
                    string txt = !string.IsNullOrWhiteSpace(_copyAllText) ? _copyAllText : _bodyBox.Text;
                    if (!string.IsNullOrEmpty(txt))
                    {
                        Clipboard.SetText(txt);
                        _copyBtn.Text = "Copied";
                        _copyBtn.IconKind = OverlayIconKind.Check;
                        _copyBtn.NormalFore = FreefallTheme.Landed;
                        _copyBtn.Invalidate();
                        _copiedTimer.Stop();
                        _copiedTimer.Start();
                    }
                }
                catch { }
            };

            _closeBtn = MakeMiniButton(OverlayIconKind.Close, "", new Point(Width - 16 - 28, 8), 28);
            StyleCardCloseButton();
            _closeBtn.Click += delegate { RaiseDismiss(); };

            _header.Controls.Add(_titleLabel);
            _header.Controls.Add(_dotsPanel);
            _header.Controls.Add(_copyBtn);
            _header.Controls.Add(_closeBtn);

            _topSep = new Panel { Location = new Point(16, 42), Size = new Size(Width - 32, 1), BackColor = FreefallTheme.Hairline };

            _bodyBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = FreefallTheme.Surface,
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI", 10.3f),
                Location = new Point(16, 52),
                Size = new Size(Width - 32, 122),
                ScrollBars = ScrollBars.None,
                TabStop = false
            };
            _bodyBox.HandleCreated += delegate { OverlayNative.ApplyScrollbarTheme(_bodyBox.Handle); };

            _footerSep = new Panel { Location = new Point(0, 182), Size = new Size(Width, 1), BackColor = FreefallTheme.Hairline };

            _backBtn = MakeMiniButton(OverlayIconKind.BackArrow, "Back", new Point(16, 192), 70);
            _backBtn.Height = 30;
            _backBtn.DisabledBack = FreefallTheme.SurfaceSunken;
            _backBtn.DisabledFore = FreefallTheme.Ink3;
            _backBtn.Click += delegate
            {
                var ev = BackRequested;
                if (ev != null) ev();
            };

            _replayBtn = MakeMiniButton(OverlayIconKind.Speaker, "Replay", new Point(92, 192), 80);
            _replayBtn.Height = 30;
            _replayBtn.Click += delegate
            {
                var ev = ReplayRequested;
                if (ev != null) ev();
            };

            _clarifyBtn = MakeMiniButton(OverlayIconKind.Clarify, "Clarify", new Point(178, 192), 78);
            _clarifyBtn.Height = 30;
            _clarifyBtn.Click += delegate { ToggleClarifyBar(); };

            _fixBtn = MakeMiniButton(OverlayIconKind.Fix, "Fix it", new Point(186, 192), 76);
            _fixBtn.Height = 30;
            _fixBtn.Visible = false;
            _fixBtn.Click += delegate
            {
                var ev = FixRequested;
                if (ev != null)
                {
                    try { ev(); } catch { }
                }
            };

            _primaryBtn = new OverlayPillButton
            {
                IconKind = OverlayIconKind.Check,
                IconOnRight = true,
                Text = "Got it",
                Location = new Point(Width - 16 - 126, 192),
                Size = new Size(126, 30),
                NormalBack = FreefallTheme.Landed,
                HoverBack = Color.FromArgb(255, 0x45, 0xD6, 0x99),
                PressBack = Color.FromArgb(255, 0x2C, 0xB3, 0x7A),
                NormalFore = Color.White,
                Font = new Font("Segoe UI Semibold", 9.0f, FontStyle.Regular),
                CornerRadius = 8
            };
            _primaryBtn.Click += delegate
            {
                if (_hasNextStep)
                {
                    var ev = NextRequested;
                    if (ev != null) ev();
                }
                else
                {
                    RaiseDismiss();
                }
            };

            _hintLabel = new Label
            {
                Text = "Say 'got it'  \u2022  Esc dismisses",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = false,
                UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(16, 227),
                Size = new Size(Width - 32, 16)
            };
            _hintLabel.MouseDown += DragCardMouseDown;

            // Inline Follow-Up / Clarify Bar (collapsed by default)
            _clarifyPanel = new Panel
            {
                Location = new Point(0, 248),
                Size = new Size(Width, ExpandedHeight - 248),
                BackColor = FreefallTheme.Surface,
                Visible = false
            };
            _clarifyPanel.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Color.FromArgb(95, FreefallTheme.Sky), 1f))
                {
                    pe.Graphics.DrawLine(pen, 16, 0, _clarifyPanel.Width - 16, 0);
                }
            };

            _clarifyInputWrap = new Panel
            {
                Location = new Point(16, 8),
                Size = new Size(Width - 32 - 60, 28),
                BackColor = FreefallTheme.SurfaceElevated
            };
            _clarifyInputWrap.Paint += delegate(object s, PaintEventArgs pe)
            {
                Graphics g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(FreefallTheme.Surface);
                bool focused = (_clarifyInput != null && _clarifyInput.Focused);
                Color bcol = focused ? FreefallTheme.Sky : FreefallTheme.Hairline;
                RectangleF r = new RectangleF(0.5f, 0.5f, _clarifyInputWrap.Width - 1.5f, _clarifyInputWrap.Height - 1.5f);
                using (var path = MonitorOverlayWindow.RoundedRectF(r, 7f))
                using (var br = new SolidBrush(_clarifyInputWrap.BackColor))
                using (var pen = new Pen(bcol, focused ? 1.3f : 1.0f))
                {
                    g.FillPath(br, path);
                    g.DrawPath(pen, path);
                }
            };
            _clarifyInputWrap.Click += delegate { FocusClarifyInput(); };

            _clarifyInput = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI", 8.8f),
                Location = new Point(9, 6),
                Size = new Size(_clarifyInputWrap.Width - 18, 17),
                Visible = false
            };
            _clarifyInput.HandleCreated += delegate
            {
                Win32.SetCueBanner(_clarifyInput.Handle, "Ask a follow-up about this step...");
            };
            _clarifyInput.TextChanged += delegate { UpdateClarifyPlaceholderVisibility(); };
            _clarifyInput.GotFocus += delegate
            {
                UpdateClarifyPlaceholderVisibility();
                _clarifyInputWrap.Invalidate();
            };
            _clarifyInput.LostFocus += delegate
            {
                UpdateClarifyPlaceholderVisibility();
                _clarifyInputWrap.Invalidate();
            };
            _clarifyInput.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Enter)
                {
                    ke.Handled = true;
                    ke.SuppressKeyPress = true;
                    SubmitClarifyInput();
                }
                else if (ke.KeyCode == Keys.Escape)
                {
                    ke.Handled = true;
                    ke.SuppressKeyPress = true;
                    SetClarifyExpanded(false);
                }
            };

            _clarifyPlaceholder = new Label
            {
                Text = "Ask a follow-up about this step...",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceElevated,
                Font = new Font("Segoe UI", 8.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Cursor = Cursors.IBeam,
                Location = new Point(9, 6),
                Size = new Size(_clarifyInputWrap.Width - 18, 17)
            };
            _clarifyPlaceholder.Click += delegate { FocusClarifyInput(); };

            _clarifyInputWrap.Controls.Add(_clarifyInput);
            _clarifyInputWrap.Controls.Add(_clarifyPlaceholder);
            _clarifyPlaceholder.BringToFront();

            _clarifyAskBtn = new OverlayPillButton
            {
                Text = "Ask",
                Location = new Point(Width - 16 - 54, 8),
                Size = new Size(54, 28),
                NormalBack = Color.FromArgb(255, 0x02, 0x84, 0xC7),
                HoverBack = Color.FromArgb(255, 0x03, 0x9B, 0xE5),
                PressBack = Color.FromArgb(255, 0x03, 0x69, 0xA1),
                NormalFore = Color.White,
                Font = new Font("Segoe UI Semibold", 8.4f),
                CornerRadius = 7
            };
            _clarifyAskBtn.Click += delegate { SubmitClarifyInput(); };

            _chipWhyBtn = MakeMiniButton(OverlayIconKind.None, "Why?", new Point(16, 42), 56);
            _chipWhyBtn.Height = 22;
            _chipWhyBtn.Font = new Font("Segoe UI Semibold", 7.9f);
            _chipWhyBtn.Click += delegate { SubmitClarifyQuestion("Explain why we do this step in more detail."); };

            _chipSimplerBtn = MakeMiniButton(OverlayIconKind.None, "Simpler", new Point(78, 42), 68);
            _chipSimplerBtn.Height = 22;
            _chipSimplerBtn.Font = new Font("Segoe UI Semibold", 7.9f);
            _chipSimplerBtn.Click += delegate { SubmitClarifyQuestion("Break down this step slower and simpler."); };

            _clarifyBusyLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Sky,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 7.8f, FontStyle.Italic),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Visible = false,
                Location = new Point(156, 42),
                Size = new Size(Width - 172, 22)
            };

            _clarifyPanel.Controls.Add(_clarifyInputWrap);
            _clarifyPanel.Controls.Add(_clarifyAskBtn);
            _clarifyPanel.Controls.Add(_chipWhyBtn);
            _clarifyPanel.Controls.Add(_chipSimplerBtn);
            _clarifyPanel.Controls.Add(_clarifyBusyLabel);

            Controls.Add(_header);
            Controls.Add(_topSep);
            Controls.Add(_bodyBox);
            Controls.Add(_footerSep);
            Controls.Add(_backBtn);
            Controls.Add(_replayBtn);
            Controls.Add(_clarifyBtn);
            Controls.Add(_fixBtn);
            Controls.Add(_primaryBtn);
            Controls.Add(_hintLabel);
            Controls.Add(_clarifyPanel);

            StyleClarifyControls();

            KeyDown += (s, e) =>
            {
                bool typingInClarify = (_clarifyInput != null && _clarifyInput.Focused);
                if (typingInClarify)
                {
                    if (e.KeyCode == Keys.Escape)
                    {
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                        SetClarifyExpanded(false);
                    }
                    else if (e.KeyCode == Keys.Enter)
                    {
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                        SubmitClarifyInput();
                    }
                    return;
                }

                if (e.KeyCode == Keys.Escape)
                {
                    e.Handled = true;
                    if (_clarifyExpanded)
                    {
                        SetClarifyExpanded(false);
                    }
                    else
                    {
                        RaiseDismiss();
                    }
                }
                else if ((e.KeyCode == Keys.OemQuestion || e.KeyCode == Keys.Divide || e.KeyCode == Keys.C) && !e.Control && !e.Alt && !e.Shift)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    ToggleClarifyBar();
                }
                else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                {
                    e.Handled = true;
                    if (_hasNextStep)
                    {
                        var ev = NextRequested;
                        if (ev != null) ev();
                    }
                    else
                    {
                        RaiseDismiss();
                    }
                }
                else if (e.KeyCode == Keys.Left && _backBtn.Enabled)
                {
                    e.Handled = true;
                    var ev = BackRequested;
                    if (ev != null) ev();
                }
            };
        }

        private void PaintProgressDots(object sender, PaintEventArgs e)
        {
            if (_stepTotal <= 1) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            int shown = Math.Min(_stepTotal, 8);
            float x = 4f;
            float cy = _dotsPanel.Height / 2f;

            for (int i = 0; i < shown; i++)
            {
                if (i == _stepIndex)
                {
                    using (var p = MonitorOverlayWindow.RoundedRectF(new RectangleF(x, cy - 3f, 14f, 6f), 3f))
                    using (var b = new SolidBrush(FreefallTheme.Canopy))
                    {
                        g.FillPath(b, p);
                    }
                    x += 19f;
                }
                else if (i < _stepIndex)
                {
                    using (var b = new SolidBrush(Color.FromArgb(180, FreefallTheme.Landed.R, FreefallTheme.Landed.G, FreefallTheme.Landed.B)))
                    {
                        g.FillEllipse(b, x, cy - 3f, 6f, 6f);
                    }
                    x += 11f;
                }
                else
                {
                    using (var b = new SolidBrush(FreefallTheme.Hairline))
                    {
                        g.FillEllipse(b, x, cy - 3f, 6f, 6f);
                    }
                    x += 11f;
                }
            }
        }

        private void UpdateBodyScrollbars()
        {
            string txt = _bodyBox.Text ?? "";
            int availW = Math.Max(40, _bodyBox.ClientSize.Width - 6);
            Size measured = TextRenderer.MeasureText(
                txt,
                _bodyBox.Font,
                new Size(availW, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            ScrollBars needed = measured.Height > (_bodyBox.ClientSize.Height - 2)
                ? ScrollBars.Vertical
                : ScrollBars.None;

            if (_bodyBox.ScrollBars != needed)
            {
                _bodyBox.ScrollBars = needed;
                // Changing ScrollBars recreates the native edit handle; re-apply dark theme immediately.
                if (_bodyBox.IsHandleCreated)
                {
                    OverlayNative.ApplyDarkScrollbar(_bodyBox.Handle);
                }
            }
        }

        private void RaiseDismiss()
        {
            var ev = DismissRequested;
            if (ev != null) ev();
            else
            {
                var clr = ClearRequested;
                if (clr != null) clr();
                Hide();
            }
        }

        private void DragCardMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _userDragged = true;
                Win32.ReleaseCapture();
                Win32.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
            }
        }

        private const int WM_EXITSIZEMOVE = 0x0232;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                ClampToWorkingArea();
            }
        }

        private void ClampToWorkingArea()
        {
            if (IsDisposed) return;
            try
            {
                Screen scr = Screen.FromRectangle(Bounds);
                Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                int margin = 10;
                int maxX = Math.Max(work.Left + margin, work.Right - Width - margin);
                int maxY = Math.Max(work.Top + margin, work.Bottom - Height - margin);
                int cx = Math.Max(work.Left + margin, Math.Min(maxX, Left));
                int cy = Math.Max(work.Top + margin, Math.Min(maxY, Top));
                if (cx != Left || cy != Top)
                {
                    Location = new Point(cx, cy);
                }
            }
            catch { }
        }

        public void ToggleClarifyBar()
        {
            SetClarifyExpanded(!_clarifyExpanded);
        }

        public void SetClarifyExpanded(bool expanded)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetClarifyExpanded), expanded); } catch { }
                return;
            }
            if (_clarifyExpanded == expanded)
            {
                if (expanded && _clarifyInput != null && !_clarifyInput.IsDisposed)
                {
                    FocusClarifyInput();
                }
                return;
            }
            _clarifyExpanded = expanded;
            _clarifyPanel.Visible = expanded;
            Height = expanded ? ExpandedHeight : CollapsedHeight;
            if (!_dwmRounded && IsHandleCreated)
            {
                using (var path = MonitorOverlayWindow.RoundedRectF(new RectangleF(0f, 0f, Width, Height), 8f))
                {
                    var old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            StyleClarifyControls();
            ClampToWorkingArea();
            UpdateClarifyPlaceholderVisibility();
            Invalidate(true);
            if (expanded && Visible && _clarifyInput != null && !_clarifyInput.IsDisposed)
            {
                FocusClarifyInput();
            }
        }

        private void FocusClarifyInput()
        {
            if (_clarifyInput == null || _clarifyInput.IsDisposed) return;
            _clarifyInput.Visible = true;
            if (_clarifyPlaceholder != null) _clarifyPlaceholder.Visible = false;
            try { _clarifyInput.Focus(); } catch { }
            _clarifyInputWrap.Invalidate();
        }

        public void SetClarifyBusy(bool busy)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetClarifyBusy), busy); } catch { }
                return;
            }
            _clarifyBusy = busy;
            if (_clarifyBusyLabel != null && !_clarifyBusyLabel.IsDisposed)
            {
                _clarifyBusyLabel.Text = busy ? ("Explaining Step " + (_stepIndex + 1) + "...") : "";
                _clarifyBusyLabel.Visible = busy;
            }
            if (_clarifyAskBtn != null && !_clarifyAskBtn.IsDisposed)
            {
                _clarifyAskBtn.Enabled = !busy;
                _clarifyAskBtn.Text = busy ? "..." : "Ask";
            }
            if (_chipWhyBtn != null && !_chipWhyBtn.IsDisposed) _chipWhyBtn.Enabled = !busy;
            if (_chipSimplerBtn != null && !_chipSimplerBtn.IsDisposed) _chipSimplerBtn.Enabled = !busy;
            if (_clarifyInput != null && !_clarifyInput.IsDisposed) _clarifyInput.Enabled = !busy;
            Invalidate(true);
        }

        public BoardStepContext GetActiveStepContext(bool clarifying)
        {
            lock (_contextLock)
            {
                if (_cachedContext == null)
                {
                    return new BoardStepContext
                    {
                        Active = false,
                        Kind = "guide",
                        Title = "Updraft Guide",
                        StepIndex = 1,
                        StepTotal = 1,
                        StepNarration = "",
                        StepDrawings = new List<string>(),
                        Clarifying = clarifying
                    };
                }
                return new BoardStepContext
                {
                    Active = _cachedContext.Active,
                    Kind = "guide",
                    Title = _cachedContext.Title,
                    StepIndex = _cachedContext.StepIndex,
                    StepTotal = _cachedContext.StepTotal,
                    StepNarration = _cachedContext.StepNarration,
                    StepDrawings = new List<string>(),
                    Clarifying = clarifying
                };
            }
        }

        private void RefreshCachedStepContext()
        {
            var snap = new BoardStepContext
            {
                Active = Visible && !string.IsNullOrWhiteSpace(_bodyBox != null ? _bodyBox.Text : ""),
                Kind = "guide",
                Title = (_titleLabel != null && !string.IsNullOrWhiteSpace(_titleLabel.Text)) ? _titleLabel.Text : "Updraft Guide",
                StepIndex = Math.Max(1, _stepIndex + 1),
                StepTotal = Math.Max(1, _stepTotal),
                StepNarration = _bodyBox != null ? (_bodyBox.Text ?? "").Trim() : "",
                StepDrawings = new List<string>(),
                Clarifying = _clarifyBusy
            };
            lock (_contextLock)
            {
                _cachedContext = snap;
            }
        }

        private void UpdateClarifyPlaceholderVisibility()
        {
            if (_clarifyPlaceholder == null || _clarifyInput == null) return;
            bool showPlaceholder = string.IsNullOrEmpty(_clarifyInput.Text) && !_clarifyInput.Focused;
            _clarifyPlaceholder.Visible = showPlaceholder;
            _clarifyInput.Visible = !showPlaceholder;
        }

        private void SubmitClarifyInput()
        {
            if (_clarifyInput == null || _clarifyBusy) return;
            string q = (_clarifyInput.Text ?? "").Trim();
            if (string.IsNullOrEmpty(q)) return;
            _clarifyInput.Clear();
            UpdateClarifyPlaceholderVisibility();
            SubmitClarifyQuestion(q);
        }

        private void SubmitClarifyQuestion(string question)
        {
            if (_clarifyBusy || string.IsNullOrWhiteSpace(question)) return;
            string trimmed = question.Trim();
            SetClarifyBusy(true);
            var ev = ClarifyRequested;
            if (ev != null)
            {
                try { ev(trimmed); } catch { }
            }
        }

        private void StyleClarifyControls()
        {
            Color sky = FreefallTheme.Sky;
            Color skyFill = FreefallTheme.IsLight
                ? Color.FromArgb(255, 0xE6, 0xF4, 0xFE)
                : Color.FromArgb(255, 0x16, 0x29, 0x3A);
            Color skyFillActive = FreefallTheme.IsLight
                ? Color.FromArgb(255, 0xD2, 0xEC, 0xFD)
                : Color.FromArgb(255, 0x1A, 0x38, 0x4F);
            Color skyFore = FreefallTheme.IsLight
                ? Color.FromArgb(255, 0x03, 0x69, 0xA1)
                : sky;
            Color skyBorder = Color.FromArgb(_clarifyExpanded ? 210 : 135, sky);

            if (_clarifyBtn != null)
            {
                _clarifyBtn.NormalBack = _clarifyExpanded ? skyFillActive : skyFill;
                _clarifyBtn.NormalFore = skyFore;
                _clarifyBtn.BorderColor = skyBorder;
                _clarifyBtn.Invalidate();
            }
            if (_clarifyPanel != null) _clarifyPanel.BackColor = FreefallTheme.Surface;
            if (_clarifyInputWrap != null) _clarifyInputWrap.BackColor = FreefallTheme.SurfaceElevated;
            if (_clarifyInput != null)
            {
                _clarifyInput.BackColor = FreefallTheme.SurfaceElevated;
                _clarifyInput.ForeColor = FreefallTheme.Ink;
            }
            if (_clarifyPlaceholder != null)
            {
                _clarifyPlaceholder.BackColor = FreefallTheme.SurfaceElevated;
                _clarifyPlaceholder.ForeColor = FreefallTheme.Ink3;
            }
            if (_chipWhyBtn != null)
            {
                _chipWhyBtn.NormalBack = skyFill;
                _chipWhyBtn.NormalFore = skyFore;
                _chipWhyBtn.BorderColor = Color.FromArgb(120, sky);
                _chipWhyBtn.Invalidate();
            }
            if (_chipSimplerBtn != null)
            {
                _chipSimplerBtn.NormalBack = skyFill;
                _chipSimplerBtn.NormalFore = skyFore;
                _chipSimplerBtn.BorderColor = Color.FromArgb(120, sky);
                _chipSimplerBtn.Invalidate();
            }
            if (_clarifyBusyLabel != null)
            {
                _clarifyBusyLabel.BackColor = FreefallTheme.Surface;
                _clarifyBusyLabel.ForeColor = skyFore;
            }
            if (_fixBtn != null)
            {
                Color canopy = FreefallTheme.Canopy;
                Color canopyFill = FreefallTheme.IsLight
                    ? FreefallTheme.CanopySoft
                    : Color.FromArgb(255, 0x3A, 0x22, 0x1A);
                Color canopyHover = FreefallTheme.IsLight
                    ? FreefallGfx.AdjustBrightness(FreefallTheme.CanopySoft, -10)
                    : Color.FromArgb(255, 0x4E, 0x2B, 0x1F);
                Color canopyFore = FreefallTheme.IsLight
                    ? FreefallTheme.CanopyDark
                    : canopy;
                _fixBtn.NormalBack = canopyFill;
                _fixBtn.HoverBack = canopyHover;
                _fixBtn.PressBack = FreefallGfx.AdjustBrightness(canopyFill, -12);
                _fixBtn.NormalFore = canopyFore;
                _fixBtn.BorderColor = Color.FromArgb(160, canopy);
                _fixBtn.Invalidate();
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) ClampToWorkingArea();
            RefreshCachedStepContext();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            OverlayNative.SetCaptureVisibility(Handle, FreefallTheme.VisibleToCapture);
            Color border = _hasNextStep ? FreefallTheme.CanopyDark : FreefallTheme.Landed;
            _dwmRounded = FreefallGfx.IsWin11OrNewer;
            if (!_dwmRounded)
            {
                using (var path = MonitorOverlayWindow.RoundedRectF(new RectangleF(0f, 0f, Width, Height), 8f))
                {
                    var old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, border, 0.96);
            if (_bodyBox != null && _bodyBox.IsHandleCreated)
            {
                OverlayNative.ApplyScrollbarTheme(_bodyBox.Handle);
            }
            ClampToWorkingArea();
        }

        public void SetVisibleToCapture(bool visible)
        {
            if (IsHandleCreated && !IsDisposed)
            {
                OverlayNative.SetCaptureVisibility(Handle, visible);
            }
        }

        private void StyleCardCloseButton()
        {
            if (_closeBtn == null) return;
            _closeBtn.NormalBack = FreefallTheme.CutawaySoft;
            _closeBtn.HoverBack = FreefallTheme.IsLight
                ? FreefallGfx.AdjustBrightness(FreefallTheme.CutawaySoft, -12)
                : Color.FromArgb(88, 38, 50);
            _closeBtn.PressBack = FreefallTheme.IsLight
                ? FreefallGfx.AdjustBrightness(FreefallTheme.CutawaySoft, -22)
                : Color.FromArgb(46, 24, 30);
            _closeBtn.NormalFore = FreefallTheme.Cutaway;
        }

        public void ApplyTheme(bool acrylicEnabled)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(ApplyTheme), acrylicEnabled); } catch { }
                return;
            }
            BackColor = FreefallTheme.Surface;
            _header.BackColor = FreefallTheme.Surface;
            _titleLabel.ForeColor = FreefallTheme.CanopyDark;
            _titleLabel.BackColor = FreefallTheme.Surface;
            _dotsPanel.BackColor = FreefallTheme.Surface;
            _topSep.BackColor = FreefallTheme.Hairline;
            _footerSep.BackColor = FreefallTheme.Hairline;
            _bodyBox.BackColor = FreefallTheme.Surface;
            _bodyBox.ForeColor = FreefallTheme.Ink;
            if (_bodyBox.IsHandleCreated) OverlayNative.ApplyScrollbarTheme(_bodyBox.Handle);
            _hintLabel.ForeColor = FreefallTheme.Ink3;
            _hintLabel.BackColor = FreefallTheme.Surface;

            Color lightBorder = FreefallTheme.IsLight ? FreefallTheme.Hairline : Color.Empty;
            _copyBtn.NormalBack = FreefallTheme.SurfaceElevated;
            _copyBtn.NormalFore = FreefallTheme.Ink;
            _copyBtn.BorderColor = lightBorder;
            _backBtn.NormalBack = FreefallTheme.SurfaceElevated;
            _backBtn.NormalFore = FreefallTheme.Ink;
            _backBtn.DisabledBack = FreefallTheme.SurfaceSunken;
            _backBtn.DisabledFore = FreefallTheme.Ink3;
            _backBtn.BorderColor = lightBorder;
            _replayBtn.NormalBack = FreefallTheme.SurfaceElevated;
            _replayBtn.NormalFore = FreefallTheme.Ink;
            _replayBtn.BorderColor = lightBorder;
            StyleClarifyControls();
            StyleCardCloseButton();

            if (_hasNextStep)
            {
                _primaryBtn.NormalBack = FreefallTheme.Canopy;
                _primaryBtn.HoverBack = FreefallTheme.CanopyDeep;
                _primaryBtn.PressBack = FreefallTheme.CanopyDeep;
            }
            else
            {
                _primaryBtn.NormalBack = FreefallTheme.Landed;
                _primaryBtn.HoverBack = FreefallGfx.AdjustBrightness(FreefallTheme.Landed, FreefallTheme.IsLight ? -12 : 14);
                _primaryBtn.PressBack = FreefallGfx.AdjustBrightness(FreefallTheme.Landed, -22);
            }

            Color border = _hasNextStep ? FreefallTheme.CanopyDark : FreefallTheme.Landed;
            FreefallGfx.ApplyFormBackdrop(this, acrylicEnabled, border, 0.96);
            Invalidate(true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!_dwmRounded)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Color border = _hasNextStep ? FreefallTheme.CanopyDark : FreefallTheme.Landed;
                using (var path = MonitorOverlayWindow.RoundedRectF(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 8f))
                using (var pen = new Pen(Color.FromArgb(165, border.R, border.G, border.B), 1.2f))
                {
                    e.Graphics.DrawPath(pen, path);
                }
            }
        }

        public void ResetForNewTurn()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ResetForNewTurn));
                return;
            }
            _userDragged = false;
            _copyAllText = "";
            if (_clarifyBusy) SetClarifyBusy(false);
            if (_clarifyExpanded) SetClarifyExpanded(false);
        }

        public void ShowStep(GuideViewSnapshot snap, Point? anchorTopLeft = null)
        {
            if (snap == null || snap.Step == null) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<GuideViewSnapshot, Point?>(ShowStep), snap, anchorTopLeft);
                return;
            }
            string text = (snap.Step.SayText ?? "").Trim();
            if (string.IsNullOrEmpty(text)) return;

            _copyAllText = snap.AllStepsText ?? text;
            _stepIndex = snap.Index;
            _stepTotal = Math.Max(1, snap.Total);
            _hasNextStep = (snap.Index + 1 < snap.Total);

            if (snap.Total > 1)
            {
                _titleLabel.Text = "STEP " + (snap.Index + 1) + " OF " + snap.Total;
                _titleLabel.ForeColor = FreefallTheme.CanopyDark;
                _dotsPanel.Visible = true;
                _dotsPanel.Left = _titleLabel.Right + 10;
                _dotsPanel.Invalidate();
            }
            else
            {
                _titleLabel.Text = "UPDRAFT GUIDE";
                _titleLabel.ForeColor = FreefallTheme.CanopyDark;
                _dotsPanel.Visible = false;
            }

            if (_bodyBox.Text != text)
            {
                _bodyBox.Text = text;
                _bodyBox.SelectionStart = 0;
                _bodyBox.ScrollToCaret();
            }
            UpdateBodyScrollbars();

            bool showBack = (snap.Total > 1);
            _backBtn.Visible = showBack;
            _backBtn.Enabled = (snap.Index > 0);
            _replayBtn.Left = showBack ? (_backBtn.Right + 6) : 16;
            _clarifyBtn.Left = _replayBtn.Right + 6;
            _fixBtn.Visible = false;
            _backBtn.Invalidate();
            _replayBtn.Invalidate();
            _clarifyBtn.Invalidate();
            if (_clarifyBusy) SetClarifyBusy(false);

            if (_hasNextStep)
            {
                _primaryBtn.Text = "Next Step";
                _primaryBtn.IconKind = OverlayIconKind.NextArrow;
                _primaryBtn.NormalBack = FreefallTheme.Canopy;
                _primaryBtn.HoverBack = FreefallTheme.CanopyDeep;
                _primaryBtn.PressBack = FreefallTheme.CanopyDeep;
                _hintLabel.Text = "Say 'next' or 'got it'  \u2022  Esc dismisses";
            }
            else
            {
                _primaryBtn.Text = "Got it";
                _primaryBtn.IconKind = OverlayIconKind.Check;
                _primaryBtn.NormalBack = FreefallTheme.Landed;
                _primaryBtn.HoverBack = FreefallGfx.AdjustBrightness(FreefallTheme.Landed, FreefallTheme.IsLight ? -12 : 14);
                _primaryBtn.PressBack = FreefallGfx.AdjustBrightness(FreefallTheme.Landed, -22);
                _hintLabel.Text = (snap.Total > 1)
                    ? "Say 'back' or 'got it'  \u2022  Esc dismisses"
                    : "Say 'got it'  \u2022  Esc dismisses";
            }
            _primaryBtn.Invalidate();

            if (IsHandleCreated)
            {
                OverlayNative.ApplyBorderColor(Handle, _hasNextStep ? FreefallTheme.CanopyDark : FreefallTheme.Landed);
            }

            List<Rectangle> avoidRects = snap.Step.GetHighlightBounds();
            PositionNearAnchor(anchorTopLeft, avoidRects);
            RefreshCachedStepContext();
            Invalidate();
            if (!Visible) Show();
            BringToFront();
        }

        public void ShowMessage(string text, Point? anchorTopLeft = null, bool append = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var snap = new GuideViewSnapshot
            {
                Index = 0,
                Total = 1,
                Step = new GuideStep { SayText = text.Trim() },
                AllStepsText = text.Trim()
            };
            ShowStep(snap, anchorTopLeft);
        }

        public void ShowAnswer(string text, Point? anchorTopLeft = null, bool showFixAction = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, Point?, bool>(ShowAnswer), text, anchorTopLeft, showFixAction);
                return;
            }
            ShowMessage(text.Trim(), anchorTopLeft);
            _titleLabel.Text = "UPDRAFT ANSWER";
            _titleLabel.ForeColor = FreefallTheme.Landed;
            _dotsPanel.Visible = false;
            _fixBtn.Visible = showFixAction;
            if (showFixAction)
            {
                _fixBtn.Left = _clarifyBtn.Right + 6;
                StyleClarifyControls();
                _fixBtn.Invalidate();
            }
            _hintLabel.Text = showFixAction
                ? "Click Fix it to apply, Copy, or Got it  \u2022  Esc dismisses"
                : "Click Copy or Got it  \u2022  Esc dismisses";
            ClampToWorkingArea();
            Invalidate(true);
        }

        private void PositionNearAnchor(Point? anchorTopLeft, List<Rectangle> avoidRects)
        {
            if (Visible && _userDragged)
            {
                ClampToWorkingArea();
                return;
            }
            Screen scr;
            Point? effectiveAnchor = anchorTopLeft;
            if (avoidRects != null && avoidRects.Count > 0)
            {
                scr = Screen.FromRectangle(avoidRects[0]);
                if (anchorTopLeft.HasValue)
                {
                    Screen anchorScr = Screen.FromPoint(anchorTopLeft.Value);
                    if (anchorScr == null || !string.Equals(anchorScr.DeviceName, scr.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        effectiveAnchor = null;
                    }
                }
            }
            else if (anchorTopLeft.HasValue)
            {
                scr = Screen.FromPoint(anchorTopLeft.Value);
            }
            else
            {
                scr = Screen.PrimaryScreen;
            }
            Location = GuideWalkthrough.ComputeSmartCardLocation(scr.WorkingArea, Size, effectiveAnchor, avoidRects);
        }

        private static OverlayPillButton MakeMiniButton(OverlayIconKind icon, string text, Point loc, int width)
        {
            return new OverlayPillButton
            {
                IconKind = icon,
                Text = text,
                Location = loc,
                Size = new Size(width, 26),
                NormalBack = FreefallTheme.SurfaceElevated,
                NormalFore = FreefallTheme.Ink,
                BorderColor = FreefallTheme.IsLight ? FreefallTheme.Hairline : Color.Empty,
                Font = new Font("Segoe UI Semibold", 8.4f),
                CornerRadius = 7
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _copiedTimer.Stop();
                _copiedTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Optional ambient 184x36 floating Mini-HUD capsule shown when MainForm is minimized/hidden to tray.
    /// Frameless DWM-rounded, WDA_EXCLUDEFROMCAPTURE, TopMost, ShowWithoutActivation, draggable, Dark &amp; Light theme-aware.
    /// Displays Drop mark, live mode/status label, mini 6-bar waveform when listening, and click-to-talk mic button.
    /// </summary>
    public sealed class MiniHudForm : Form
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private static readonly IntPtr MA_NOACTIVATE = new IntPtr(3);

        private const int HudWidth = 184;
        private const int HudHeight = 36;
        private const int MiniBarCount = 6;

        private readonly double[] _barTargets = new double[MiniBarCount];
        private readonly double[] _barLevels = new double[MiniBarCount];
        private readonly Timer _animTimer;
        private readonly ToolTip _toolTip = new ToolTip { InitialDelay = 250, ReshowDelay = 120 };

        private string _statusText = "Auto \u00B7 Ready";
        private Color _dotColor = FreefallTheme.Landed;
        private bool _isListening;
        private bool _isBusy;
        private bool _visibleToCapture;
        private bool _userDragged;
        private bool _bodyHovered;
        private bool _micHovered;
        private bool _micPressed;
        private bool _dragging;
        private bool _dragMoved;
        private Point _dragStartScreen;
        private Point _dragStartForm;
        private double _pulsePhase;

        public event Action OpenPopoverRequested;
        public event Action MicDownRequested;
        public event Action MicUpRequested;

        public string StatusText { get { return _statusText; } }
        public bool IsListening { get { return _isListening; } }

        public MiniHudForm(bool visibleToCapture = true)
        {
            _visibleToCapture = visibleToCapture;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.Opaque,
                true);

            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            Text = "Updraft Mini-HUD";
            AccessibleName = "Updraft Mini-HUD";
            Size = new Size(HudWidth, HudHeight);
            MinimumSize = new Size(HudWidth, HudHeight);
            MaximumSize = new Size(HudWidth, HudHeight);
            BackColor = FreefallTheme.SurfaceElevated;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI Semibold", 8.2f);
            Cursor = Cursors.Hand;
            _toolTip.SetToolTip(this, "Updraft Mini-HUD");

            _animTimer = new Timer { Interval = 36 };
            _animTimer.Tick += delegate { StepMiniAnimation(); };

            ApplyCapsuleRegion();
            PositionDefault();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST | Win32.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Fully painted inside OnPaint; skip default erase to prevent white background flashes.
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            OverlayNative.SetCaptureVisibility(Handle, _visibleToCapture);
            // Never apply DWM Acrylic or DWM corner rounding on a GDI Region capsule form:
            // on Windows 11, DWM Acrylic + SetWindowRgn produces an opaque white artifact near the taskbar.
            FreefallGfx.ApplyRegionFormDwm(Handle, FreefallTheme.IsLight);
            try { if (Math.Abs(Opacity - 1.0) > 0.005) Opacity = 1.0; } catch { }
            ApplyCapsuleRegion();
            ClampToWorkingArea();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            ApplyCapsuleRegion();
        }

        private void ApplyCapsuleRegion()
        {
            if (Width <= 2 || Height <= 2) return;
            using (var path = FreefallGfx.RoundedRect(new RectangleF(0f, 0f, Width, Height), Height * 0.5f))
            {
                var old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        private Rectangle GetMicButtonRect()
        {
            return new Rectangle(Width - 30, 6, 24, 24);
        }

        private void ClampToWorkingArea()
        {
            if (IsDisposed) return;
            try
            {
                Screen scr = Screen.FromRectangle(Bounds);
                Rectangle work = scr != null
                    ? scr.WorkingArea
                    : (Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1280, 720));
                int edgeMargin = 8;
                int bottomMargin = 12; // Strictly clear of the Windows taskbar
                int maxX = Math.Max(work.Left + edgeMargin, work.Right - Width - edgeMargin);
                int maxY = Math.Max(work.Top + edgeMargin, work.Bottom - Height - bottomMargin);
                int cx = Math.Max(work.Left + edgeMargin, Math.Min(maxX, Left));
                int cy = Math.Max(work.Top + edgeMargin, Math.Min(maxY, Top));
                if (cx != Left || cy != Top)
                {
                    Location = new Point(cx, cy);
                }
            }
            catch { }
        }

        public void PositionDefault()
        {
            if (_userDragged)
            {
                ClampToWorkingArea();
                return;
            }
            Rectangle work = Screen.PrimaryScreen != null
                ? Screen.PrimaryScreen.WorkingArea
                : new Rectangle(0, 0, 1280, 720);
            Location = new Point(work.Right - Width - 18, work.Bottom - Height - 18);
            ClampToWorkingArea();
        }

        public void SetVisibleToCapture(bool visibleToCapture)
        {
            _visibleToCapture = visibleToCapture;
            if (IsHandleCreated && !IsDisposed)
            {
                OverlayNative.SetCaptureVisibility(Handle, _visibleToCapture);
            }
        }

        public void SetStatus(string statusText, Color dotColor, bool listening, bool busy = false)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string, Color, bool, bool>(SetStatus), statusText, dotColor, listening, busy); } catch { }
                return;
            }

            string nextText = string.IsNullOrWhiteSpace(statusText) ? "Updraft" : statusText.Trim();
            bool changed = (_statusText != nextText) || (_dotColor.ToArgb() != dotColor.ToArgb()) || (_isListening != listening) || (_isBusy != busy);
            _statusText = nextText;
            _dotColor = dotColor;
            _isListening = listening;
            _isBusy = busy;

            if (!listening)
            {
                for (int i = 0; i < MiniBarCount; i++) _barTargets[i] = 0.0;
            }
            if ((_isListening || _isBusy) && Visible && !BuddyMotion.IsReducedMotionEnabled())
            {
                if (!_animTimer.Enabled) _animTimer.Start();
            }
            if (changed) Invalidate();
        }

        public void SetBands(double[] bands)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<double[]>(SetBands), new object[] { bands }); } catch { }
                return;
            }
            if (bands == null || bands.Length == 0)
            {
                for (int i = 0; i < MiniBarCount; i++) _barTargets[i] = 0.0;
                return;
            }

            int srcLen = bands.Length;
            double peak = 0.0;
            for (int i = 0; i < MiniBarCount; i++)
            {
                double val;
                if (srcLen == 1) val = bands[0];
                else
                {
                    double pos = ((double)i / (MiniBarCount - 1)) * (srcLen - 1);
                    int lo = (int)Math.Floor(pos);
                    int hi = Math.Min(srcLen - 1, lo + 1);
                    double frac = pos - lo;
                    val = bands[lo] * (1.0 - frac) + bands[hi] * frac;
                }
                double clamped = Math.Max(0.0, Math.Min(1.0, val));
                _barTargets[i] = clamped;
                if (clamped > peak) peak = clamped;
            }

            if (peak > 0.01 && Visible && !_animTimer.Enabled)
            {
                _animTimer.Start();
            }
            if (Visible) Invalidate();
        }

        public void ApplyTheme(bool acrylicEnabled)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(ApplyTheme), acrylicEnabled); } catch { }
                return;
            }
            BackColor = FreefallTheme.SurfaceElevated;
            ForeColor = FreefallTheme.Ink;
            if (IsHandleCreated)
            {
                FreefallGfx.ApplyRegionFormDwm(Handle, FreefallTheme.IsLight);
            }
            try { if (Math.Abs(Opacity - 1.0) > 0.005) Opacity = 1.0; } catch { }
            ApplyCapsuleRegion();
            ClampToWorkingArea();
            Invalidate();
        }

        private void StepMiniAnimation()
        {
            if (IsDisposed || !Visible)
            {
                _animTimer.Stop();
                return;
            }

            double maxVal = 0.0;
            for (int i = 0; i < MiniBarCount; i++)
            {
                double target = _barTargets[i];
                double cur = _barLevels[i];
                double alpha = target > cur ? 0.50 : 0.24;
                double next = cur + (target - cur) * alpha;
                if (next < 0.005) next = 0.0;
                _barLevels[i] = next;
                _barTargets[i] = target * 0.84;
                if (_barTargets[i] < 0.005) _barTargets[i] = 0.0;
                if (next > maxVal) maxVal = next;
                if (_barTargets[i] > maxVal) maxVal = _barTargets[i];
            }

            bool keepPulsing = (_isListening || _isBusy) && !BuddyMotion.IsReducedMotionEnabled();
            if (keepPulsing)
            {
                _pulsePhase += 0.16;
                if (_pulsePhase > Math.PI * 2.0) _pulsePhase -= Math.PI * 2.0;
            }

            if (maxVal <= 0.005 && !keepPulsing)
            {
                _animTimer.Stop();
            }
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                ClampToWorkingArea();
            }
            if (!Visible && _animTimer.Enabled)
            {
                _animTimer.Stop();
            }
            else if (Visible && (_isListening || _isBusy) && !BuddyMotion.IsReducedMotionEnabled() && !_animTimer.Enabled)
            {
                _animTimer.Start();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _bodyHovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _bodyHovered = false;
            _micHovered = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            Rectangle micRect = GetMicButtonRect();
            if (micRect.Contains(e.Location))
            {
                _micPressed = true;
                Capture = true;
                Invalidate();
                var ev = MicDownRequested;
                if (ev != null) ev();
                return;
            }

            _dragging = true;
            _dragMoved = false;
            _dragStartScreen = Cursor.Position;
            _dragStartForm = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                Point now = Cursor.Position;
                int dx = now.X - _dragStartScreen.X;
                int dy = now.Y - _dragStartScreen.Y;
                if (!_dragMoved && (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4))
                {
                    _dragMoved = true;
                    _userDragged = true;
                }
                if (_dragMoved)
                {
                    Point target = new Point(_dragStartForm.X + dx, _dragStartForm.Y + dy);
                    Screen scr = Screen.FromPoint(now);
                    Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                    int cx = Math.Max(work.Left + 8, Math.Min(work.Right - Width - 8, target.X));
                    int cy = Math.Max(work.Top + 8, Math.Min(work.Bottom - Height - 12, target.Y));
                    Location = new Point(cx, cy);
                }
                return;
            }

            bool overMic = GetMicButtonRect().Contains(e.Location);
            if (overMic != _micHovered)
            {
                _micHovered = overMic;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;

            if (_micPressed)
            {
                _micPressed = false;
                Capture = false;
                Invalidate();
                var ev = MicUpRequested;
                if (ev != null) ev();
                return;
            }

            if (_dragging)
            {
                bool wasClick = !_dragMoved;
                _dragging = false;
                _dragMoved = false;
                Capture = false;
                if (wasClick)
                {
                    var ev = OpenPopoverRequested;
                    if (ev != null) ev();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            RectangleF pill = new RectangleF(0.6f, 0.6f, Width - 1.3f, Height - 1.3f);
            float rad = pill.Height * 0.5f;

            Color bg = _bodyHovered && !_micHovered
                ? FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceElevated, FreefallTheme.IsLight ? -6 : 6)
                : FreefallTheme.SurfaceElevated;
            Color borderCol = _isListening
                ? Color.FromArgb(200, FreefallTheme.Canopy)
                : (_bodyHovered ? Color.FromArgb(165, FreefallTheme.Canopy) : FreefallTheme.Hairline);

            g.Clear(bg);

            using (var path = FreefallGfx.RoundedRect(pill, rad))
            {
                using (var br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                }
                using (var pen = new Pen(borderCol, _isListening ? 1.4f : 1.1f))
                {
                    g.DrawPath(pen, path);
                }
            }

            // Left: Canopy Drop mark with live status dot
            Color effectiveDot = _dotColor;
            if ((_isListening || _isBusy) && !BuddyMotion.IsReducedMotionEnabled())
            {
                int a = (int)Math.Round(155 + 100 * (0.5 + 0.5 * Math.Sin(_pulsePhase)));
                effectiveDot = Color.FromArgb(Math.Max(80, Math.Min(255, a)), _dotColor);
            }
            FreefallGfx.PaintDropMark(g, new RectangleF(8f, 8f, 20f, 20f), true, effectiveDot);

            // Middle: mini 6-bar live waveform when listening + crisp status/mode label
            Rectangle micRect = GetMicButtonRect();
            float textLeft = 33f;
            float rightLimit = micRect.Left - 5f;

            if (_isListening)
            {
                float barW = 2.4f;
                float gap = 2.4f;
                float wfX = textLeft + 1f;
                float cy = Height * 0.5f;
                for (int i = 0; i < MiniBarCount; i++)
                {
                    double lv = _barLevels[i];
                    if (lv < 0.08 && !BuddyMotion.IsReducedMotionEnabled())
                    {
                        lv = 0.14 + 0.10 * (0.5 + 0.5 * Math.Sin(_pulsePhase + i * 0.9));
                    }
                    float bh = 3.5f + (float)(Math.Max(0.0, Math.Min(1.0, lv)) * 13.5);
                    float bx = wfX + i * (barW + gap);
                    float t = (float)i / (MiniBarCount - 1);
                    Color bc = FreefallGfx.Blend(FreefallTheme.Canopy, FreefallTheme.Sky, t);
                    using (var bp = FreefallGfx.RoundedRect(new RectangleF(bx, cy - bh * 0.5f, barW, bh), barW * 0.5f))
                    using (var bbr = new SolidBrush(bc))
                    {
                        g.FillPath(bbr, bp);
                    }
                }
                textLeft = wfX + MiniBarCount * (barW + gap) + 3f;
            }

            float availTextW = Math.Max(20f, rightLimit - textLeft);
            Color statusInk = _isListening
                ? (FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyDark)
                : FreefallTheme.Ink;
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            using (var tbr = new SolidBrush(statusInk))
            {
                sf.Alignment = StringAlignment.Near;
                sf.LineAlignment = StringAlignment.Center;
                sf.HotkeyPrefix = HotkeyPrefix.None;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(_statusText, Font, tbr, new RectangleF(textLeft, 0f, availTextW, Height), sf);
            }

            // Right: compact circular mic button
            Color micBg;
            Color micFg;
            Color micBorder;
            if (_isListening || _micPressed)
            {
                micBg = FreefallTheme.Canopy;
                micFg = Color.White;
                micBorder = FreefallTheme.CanopyDeep;
            }
            else if (_micHovered)
            {
                micBg = FreefallTheme.CanopySoft;
                micFg = FreefallTheme.CanopyDark;
                micBorder = Color.FromArgb(170, FreefallTheme.Canopy);
            }
            else
            {
                micBg = FreefallTheme.SurfaceSunken;
                micFg = FreefallTheme.Ink2;
                micBorder = FreefallTheme.Hairline;
            }

            RectangleF mf = new RectangleF(micRect.X, micRect.Y, micRect.Width, micRect.Height);
            using (var mbr = new SolidBrush(micBg))
            {
                g.FillEllipse(mbr, mf);
            }
            using (var mpen = new Pen(micBorder, 1.0f))
            {
                g.DrawEllipse(mpen, mf);
            }
            FreefallGfx.DrawGlyph(g, FreefallIconGlyph.Mic, new RectangleF(mf.X + 6f, mf.Y + 5.5f, 12f, 13f), micFg, 1.45f);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
                try { _toolTip.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
