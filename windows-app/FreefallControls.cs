using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FreefallWindows
{
    public enum FreefallIconGlyph
    {
        None,
        Mic,
        Draw,
        History,
        Settings,
        ChevronDown,
        ChevronUp,
        Minimize,
        Close,
        Stop,
        Play,
        Pause,
        Check,
        Copy,
        Key,
        Shield,
        Lock,
        Info,
        Cpu,
        Keyboard,
        Refresh,
        Speaker,
        ArrowUp,
        Trash,
        Bolt,
        Monitor
    }

    public static class FreefallGfx
    {
        public static readonly bool IsWin11OrNewer = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMSBT_NONE = 1;

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        /// <summary>
        /// Configures DWM attributes safely for frameless forms that use a GDI Window Region
        /// (such as capsule HUDs / pills). Explicitly disables DWM Acrylic and DWM corner rounding,
        /// which otherwise conflict with SetWindowRgn on Windows 11 and produce solid white artifacts.
        /// </summary>
        public static void ApplyRegionFormDwm(IntPtr hwnd, bool isLightMode)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int pref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, Marshal.SizeOf(typeof(int)));
            }
            catch { }

            try
            {
                int useDark = isLightMode ? 0 : 1;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, Marshal.SizeOf(typeof(int)));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, Marshal.SizeOf(typeof(int)));
                }
            }
            catch { }

            try
            {
                int backdrop = DWMSBT_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, Marshal.SizeOf(typeof(int)));
            }
            catch { }

            try
            {
                Win32.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
            }
            catch { }
        }

        public static void ApplyScrollbarTheme(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                if (FreefallTheme.IsLight)
                {
                    SetWindowTheme(hwnd, "Explorer", null);
                }
                else
                {
                    Win32.ApplyDarkScrollbar(hwnd);
                }
            }
            catch { }
        }

        public static void ApplyFormBackdrop(Form form, bool acrylicEnabled, Color? borderColor = null, double win11AcrylicOpacity = 0.96)
        {
            if (form == null || form.IsDisposed) return;

            bool hasCustomRegion = false;
            try { hasCustomRegion = (form.Region != null); } catch { }
            if (hasCustomRegion)
            {
                try
                {
                    if (form.IsHandleCreated)
                    {
                        ApplyRegionFormDwm(form.Handle, FreefallTheme.IsLight);
                    }
                }
                catch { }
                try
                {
                    if (Math.Abs(form.Opacity - 1.0) > 0.005)
                    {
                        form.Opacity = 1.0;
                    }
                }
                catch { }
                return;
            }

            try
            {
                if (form.IsHandleCreated)
                {
                    Win32.ApplyBackdropAndTheme(
                        form.Handle,
                        FreefallTheme.IsLight,
                        acrylicEnabled,
                        borderColor.HasValue ? borderColor.Value : FreefallTheme.Hairline);
                }
            }
            catch { }

            try
            {
                double targetOpacity = (IsWin11OrNewer && acrylicEnabled) ? win11AcrylicOpacity : 1.0;
                if (Math.Abs(form.Opacity - targetOpacity) > 0.005)
                {
                    form.Opacity = targetOpacity;
                }
            }
            catch { }
        }

        public static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float w = Math.Max(1f, r.Width);
            float h = Math.Max(1f, r.Height);
            float rad = Math.Max(0f, Math.Min(radius, Math.Min(w, h) * 0.5f));
            if (rad <= 0.5f)
            {
                path.AddRectangle(r);
                path.CloseFigure();
                return path;
            }
            float d = rad * 2f;
            path.AddArc(r.X, r.Y, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static Color AdjustBrightness(Color c, int delta)
        {
            int r = Math.Max(0, Math.Min(255, c.R + delta));
            int g = Math.Max(0, Math.Min(255, c.G + delta));
            int b = Math.Max(0, Math.Min(255, c.B + delta));
            return Color.FromArgb(c.A, r, g, b);
        }

        public static Color Blend(Color a, Color b, float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t)
            );
        }

        /// <summary>
        /// Draws the exact Freefall Canopy Drop mark with 1px inset and PixelOffsetMode.HighQuality
        /// so the top-left tip never clips on any DPI.
        /// </summary>
        public static void PaintDropMark(Graphics g, RectangleF bounds, bool activeDot = false, Color? dotColor = null)
        {
            if (g == null || bounds.Width <= 2f || bounds.Height <= 2f) return;
            var prevSmooth = g.SmoothingMode;
            var prevOffset = g.PixelOffsetMode;
            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float inset = Math.Max(1f, Math.Min(bounds.Width, bounds.Height) * 0.05f);
                float avail = Math.Min(bounds.Width, bounds.Height) - inset * 2f;
                float ox = bounds.X + (bounds.Width - avail) * 0.5f;
                float oy = bounds.Y + (bounds.Height - avail) * 0.5f;
                float scale = avail / 28f;

                g.TranslateTransform(ox, oy);
                g.ScaleTransform(scale, scale);

                using (var path = new GraphicsPath())
                {
                    path.AddLine(3f, 3f, 18.43f, 7.34f);
                    float a0 = (float)(Math.Atan2(7.34 - 16.0, 18.43 - 16.0) * 180.0 / Math.PI);
                    float a1 = (float)(Math.Atan2(18.43 - 16.0, 7.34 - 16.0) * 180.0 / Math.PI);
                    float sweep = a1 - a0;
                    if (sweep < 0f) sweep += 360f;
                    path.AddArc(7f, 7f, 18f, 18f, a0, sweep);
                    path.CloseFigure();

                    using (var br = new LinearGradientBrush(new PointF(3f, 3f), new PointF(25f, 25f), FreefallTheme.CanopyHi, FreefallTheme.CanopyDeep))
                    {
                        g.FillPath(br, path);
                    }

                    // Soft specular highlight matching BuddyViews.swift
                    var hlState = g.Save();
                    g.TranslateTransform(12.5f, 12.5f);
                    g.RotateTransform(-45f);
                    using (var hl = new SolidBrush(Color.FromArgb(88, 255, 255, 255)))
                    {
                        g.FillEllipse(hl, -4.2f, -2.7f, 8.4f, 5.4f);
                    }
                    g.Restore(hlState);

                    using (var rim = new Pen(Color.FromArgb(232, 255, 255, 255), 1.45f))
                    {
                        rim.LineJoin = LineJoin.Round;
                        g.DrawPath(rim, path);
                    }
                }

                if (activeDot || dotColor.HasValue)
                {
                    Color dc = dotColor.HasValue ? dotColor.Value : FreefallTheme.Canopy;
                    using (var cut = new SolidBrush(FreefallTheme.Surface))
                    {
                        g.FillEllipse(cut, 17.5f, 17.5f, 10.0f, 10.0f);
                    }
                    using (var dbr = new SolidBrush(dc))
                    {
                        g.FillEllipse(dbr, 19.2f, 19.2f, 6.6f, 6.6f);
                    }
                }
            }
            finally
            {
                g.Restore(state);
                g.SmoothingMode = prevSmooth;
                g.PixelOffsetMode = prevOffset;
            }
        }

        public static void DrawCornerBrackets(Graphics g, RectangleF r, Color color, float armLen = 16f, float strokeWidth = 2f)
        {
            if (g == null || r.Width <= 4f || r.Height <= 4f) return;
            var prevSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                float l = Math.Min(armLen, Math.Min(r.Width, r.Height) * 0.45f);
                using (var pen = new Pen(color, strokeWidth))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;

                    // Top-left
                    g.DrawLines(pen, new[] { new PointF(r.Left + l, r.Top), new PointF(r.Left, r.Top), new PointF(r.Left, r.Top + l) });
                    // Top-right
                    g.DrawLines(pen, new[] { new PointF(r.Right - l, r.Top), new PointF(r.Right, r.Top), new PointF(r.Right, r.Top + l) });
                    // Bottom-left
                    g.DrawLines(pen, new[] { new PointF(r.Left + l, r.Bottom), new PointF(r.Left, r.Bottom), new PointF(r.Left, r.Bottom - l) });
                    // Bottom-right
                    g.DrawLines(pen, new[] { new PointF(r.Right - l, r.Bottom), new PointF(r.Right, r.Bottom), new PointF(r.Right, r.Bottom - l) });
                }
            }
            finally
            {
                g.SmoothingMode = prevSmooth;
            }
        }

        public static void DrawStepGlyph(Graphics g, RectangleF r, string status, double animSec)
        {
            var prevSmooth = g.SmoothingMode;
            var prevOffset = g.PixelOffsetMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            try
            {
                float cx = r.X + r.Width * 0.5f;
                float cy = r.Y + r.Height * 0.5f;
                float rad = Math.Min(r.Width, r.Height) * 0.46f;
                RectangleF circ = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
                Color canopySoft = FreefallTheme.IsLight
                    ? FreefallTheme.CanopySoft
                    : Color.FromArgb(41, FreefallTheme.CanopyDark);

                string st = (status ?? "todo").ToLowerInvariant();
                if (st == "done")
                {
                    // Components.swift:87-95: CanopySoft circle + Canopy checkmark
                    using (var br = new SolidBrush(canopySoft))
                    {
                        g.FillEllipse(br, circ);
                    }
                    using (var p = new Pen(FreefallTheme.CanopyDark, 1.65f))
                    {
                        p.StartCap = LineCap.Round;
                        p.EndCap = LineCap.Round;
                        p.LineJoin = LineJoin.Round;
                        g.DrawLines(p, new[]
                        {
                            new PointF(cx - rad * 0.42f, cy + rad * 0.04f),
                            new PointF(cx - rad * 0.08f, cy + rad * 0.36f),
                            new PointF(cx + rad * 0.46f, cy - rad * 0.32f)
                        });
                    }
                }
                else if (st == "active")
                {
                    // Components.swift:96-99: CanopySoft circle + pulsing Canopy dot
                    using (var br = new SolidBrush(canopySoft))
                    {
                        g.FillEllipse(br, circ);
                    }
                    double opacity = BuddyMotion.IsReducedMotionEnabled()
                        ? 1.0
                        : (0.5 + 0.5 * Math.Cos(animSec * 4.0));
                    int alpha = Math.Max(40, Math.Min(255, (int)Math.Round(opacity * 255.0)));
                    float ir = Math.Max(2.2f, rad * 0.40f);
                    using (var br = new SolidBrush(Color.FromArgb(alpha, FreefallTheme.CanopyDark)))
                    {
                        g.FillEllipse(br, cx - ir, cy - ir, ir * 2f, ir * 2f);
                    }
                }
                else if (st == "waiting")
                {
                    // Components.swift:100-101: Hold ring
                    float wr = Math.Max(2f, rad - 1.5f);
                    using (var pen = new Pen(FreefallTheme.Hold, 2.0f))
                    {
                        g.DrawEllipse(pen, cx - wr, cy - wr, wr * 2f, wr * 2f);
                    }
                }
                else if (st == "failed" || st == "stopped")
                {
                    // Components.swift:104-106: Cutaway 14% circle + Cutaway x
                    using (var br = new SolidBrush(Color.FromArgb(36, FreefallTheme.Cutaway)))
                    {
                        g.FillEllipse(br, circ);
                    }
                    using (var p = new Pen(FreefallTheme.Cutaway, 1.55f))
                    {
                        p.StartCap = LineCap.Round;
                        p.EndCap = LineCap.Round;
                        float d = rad * 0.36f;
                        g.DrawLine(p, cx - d, cy - d, cx + d, cy + d);
                        g.DrawLine(p, cx + d, cy - d, cx - d, cy + d);
                    }
                }
                else
                {
                    // Components.swift:102-103: todo subtle Ink3 ring
                    float tr = Math.Max(2f, rad - 1.2f);
                    using (var pen = new Pen(FreefallTheme.Ink3, 1.1f))
                    {
                        g.DrawEllipse(pen, cx - tr, cy - tr, tr * 2f, tr * 2f);
                    }
                }
            }
            finally
            {
                g.SmoothingMode = prevSmooth;
                g.PixelOffsetMode = prevOffset;
            }
        }

        public static void DrawGlyph(Graphics g, FreefallIconGlyph glyph, RectangleF r, Color color, float strokeWidth = 1.6f)
        {
            if (glyph == FreefallIconGlyph.None || g == null) return;
            var prevSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                float x = r.X;
                float y = r.Y;
                float w = r.Width;
                float h = r.Height;
                float cx = x + w * 0.5f;
                float cy = y + h * 0.5f;

                using (var pen = new Pen(color, strokeWidth))
                using (var brush = new SolidBrush(color))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;

                    switch (glyph)
                    {
                        case FreefallIconGlyph.Mic:
                            {
                                float cw = w * 0.36f;
                                float ch = h * 0.52f;
                                RectangleF cap = new RectangleF(cx - cw * 0.5f, y + h * 0.10f, cw, ch);
                                using (var p = RoundedRect(cap, cw * 0.5f))
                                {
                                    g.FillPath(brush, p);
                                }
                                float aw = w * 0.66f;
                                float ah = h * 0.46f;
                                g.DrawArc(pen, cx - aw * 0.5f, y + h * 0.28f, aw, ah, 10f, 160f);
                                g.DrawLine(pen, cx, y + h * 0.74f, cx, y + h * 0.90f);
                                g.DrawLine(pen, cx - w * 0.22f, y + h * 0.90f, cx + w * 0.22f, y + h * 0.90f);
                                break;
                            }
                        case FreefallIconGlyph.Draw:
                            {
                                // Angled highlighter/pencil
                                g.DrawLine(pen, x + w * 0.18f, y + h * 0.82f, x + w * 0.74f, y + h * 0.26f);
                                g.DrawLine(pen, x + w * 0.60f, y + h * 0.16f, x + w * 0.84f, y + h * 0.40f);
                                g.DrawLine(pen, x + w * 0.18f, y + h * 0.82f, x + w * 0.12f, y + h * 0.88f);
                                g.DrawLine(pen, x + w * 0.38f, y + h * 0.86f, x + w * 0.86f, y + h * 0.86f);
                                break;
                            }
                        case FreefallIconGlyph.History:
                            {
                                float rad = Math.Min(w, h) * 0.42f;
                                g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                                g.DrawLine(pen, cx, cy, cx, cy - rad * 0.55f);
                                g.DrawLine(pen, cx, cy, cx + rad * 0.45f, cy + rad * 0.25f);
                                break;
                            }
                        case FreefallIconGlyph.Settings:
                            {
                                float outer = Math.Min(w, h) * 0.36f;
                                float inner = outer * 0.46f;
                                g.DrawEllipse(pen, cx - outer, cy - outer, outer * 2f, outer * 2f);
                                g.DrawEllipse(pen, cx - inner, cy - inner, inner * 2f, inner * 2f);
                                for (int i = 0; i < 6; i++)
                                {
                                    double ang = i * Math.PI / 3.0;
                                    float x1 = cx + (float)(Math.Cos(ang) * outer);
                                    float y1 = cy + (float)(Math.Sin(ang) * outer);
                                    float x2 = cx + (float)(Math.Cos(ang) * (outer + Math.Min(w, h) * 0.12f));
                                    float y2 = cy + (float)(Math.Sin(ang) * (outer + Math.Min(w, h) * 0.12f));
                                    g.DrawLine(pen, x1, y1, x2, y2);
                                }
                                break;
                            }
                        case FreefallIconGlyph.ChevronDown:
                            {
                                g.DrawLines(pen, new[]
                                {
                                    new PointF(x + w * 0.22f, y + h * 0.36f),
                                    new PointF(cx, y + h * 0.66f),
                                    new PointF(x + w * 0.78f, y + h * 0.36f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.ChevronUp:
                            {
                                g.DrawLines(pen, new[]
                                {
                                    new PointF(x + w * 0.22f, y + h * 0.64f),
                                    new PointF(cx, y + h * 0.34f),
                                    new PointF(x + w * 0.78f, y + h * 0.64f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Minimize:
                            {
                                g.DrawLine(pen, x + w * 0.22f, cy, x + w * 0.78f, cy);
                                break;
                            }
                        case FreefallIconGlyph.Close:
                            {
                                float d = Math.Min(w, h) * 0.28f;
                                g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                                g.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
                                break;
                            }
                        case FreefallIconGlyph.Stop:
                            {
                                float s = Math.Min(w, h) * 0.56f;
                                using (var p = RoundedRect(new RectangleF(cx - s * 0.5f, cy - s * 0.5f, s, s), 1.8f))
                                {
                                    g.FillPath(brush, p);
                                }
                                break;
                            }
                        case FreefallIconGlyph.Play:
                            {
                                g.FillPolygon(brush, new[]
                                {
                                    new PointF(x + w * 0.28f, y + h * 0.20f),
                                    new PointF(x + w * 0.80f, cy),
                                    new PointF(x + w * 0.28f, y + h * 0.80f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Pause:
                            {
                                float barW = Math.Max(1.8f, w * 0.22f);
                                float barH = h * 0.62f;
                                float barY = y + h * 0.19f;
                                using (var p1 = RoundedRect(new RectangleF(x + w * 0.22f, barY, barW, barH), 1.0f))
                                using (var p2 = RoundedRect(new RectangleF(x + w * 0.56f, barY, barW, barH), 1.0f))
                                {
                                    g.FillPath(brush, p1);
                                    g.FillPath(brush, p2);
                                }
                                break;
                            }
                        case FreefallIconGlyph.Check:
                            {
                                g.DrawLines(pen, new[]
                                {
                                    new PointF(x + w * 0.20f, cy + h * 0.04f),
                                    new PointF(x + w * 0.42f, y + h * 0.74f),
                                    new PointF(x + w * 0.82f, y + h * 0.26f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Copy:
                            {
                                g.DrawRectangle(pen, x + w * 0.18f, y + h * 0.30f, w * 0.48f, h * 0.54f);
                                g.DrawLines(pen, new[]
                                {
                                    new PointF(x + w * 0.34f, y + h * 0.30f),
                                    new PointF(x + w * 0.34f, y + h * 0.16f),
                                    new PointF(x + w * 0.82f, y + h * 0.16f),
                                    new PointF(x + w * 0.82f, y + h * 0.70f),
                                    new PointF(x + w * 0.66f, y + h * 0.70f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Shield:
                            {
                                g.DrawPolygon(pen, new[]
                                {
                                    new PointF(cx, y + h * 0.12f),
                                    new PointF(x + w * 0.82f, y + h * 0.26f),
                                    new PointF(x + w * 0.76f, y + h * 0.64f),
                                    new PointF(cx, y + h * 0.88f),
                                    new PointF(x + w * 0.24f, y + h * 0.64f),
                                    new PointF(x + w * 0.18f, y + h * 0.26f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Lock:
                            {
                                g.DrawArc(pen, cx - w * 0.22f, y + h * 0.14f, w * 0.44f, h * 0.40f, 180f, 180f);
                                using (var p = RoundedRect(new RectangleF(x + w * 0.20f, y + h * 0.42f, w * 0.60f, h * 0.44f), 2f))
                                {
                                    g.DrawPath(pen, p);
                                }
                                break;
                            }
                        case FreefallIconGlyph.Info:
                            {
                                float rad = Math.Min(w, h) * 0.40f;
                                g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                                g.FillEllipse(brush, cx - 1.1f, cy - rad * 0.48f, 2.2f, 2.2f);
                                g.DrawLine(pen, cx, cy - rad * 0.08f, cx, cy + rad * 0.48f);
                                break;
                            }
                        case FreefallIconGlyph.Cpu:
                            {
                                using (var p = RoundedRect(new RectangleF(x + w * 0.24f, y + h * 0.24f, w * 0.52f, h * 0.52f), 2f))
                                {
                                    g.DrawPath(pen, p);
                                }
                                g.DrawLine(pen, cx - w * 0.12f, y + h * 0.10f, cx - w * 0.12f, y + h * 0.24f);
                                g.DrawLine(pen, cx + w * 0.12f, y + h * 0.10f, cx + w * 0.12f, y + h * 0.24f);
                                g.DrawLine(pen, cx - w * 0.12f, y + h * 0.76f, cx - w * 0.12f, y + h * 0.90f);
                                g.DrawLine(pen, cx + w * 0.12f, y + h * 0.76f, cx + w * 0.12f, y + h * 0.90f);
                                g.DrawLine(pen, x + w * 0.10f, cy - h * 0.12f, x + w * 0.24f, cy - h * 0.12f);
                                g.DrawLine(pen, x + w * 0.10f, cy + h * 0.12f, x + w * 0.24f, cy + h * 0.12f);
                                g.DrawLine(pen, x + w * 0.76f, cy - h * 0.12f, x + w * 0.90f, cy - h * 0.12f);
                                g.DrawLine(pen, x + w * 0.76f, cy + h * 0.12f, x + w * 0.90f, cy + h * 0.12f);
                                break;
                            }
                        case FreefallIconGlyph.Keyboard:
                            {
                                using (var p = RoundedRect(new RectangleF(x + w * 0.12f, y + h * 0.24f, w * 0.76f, h * 0.52f), 2.5f))
                                {
                                    g.DrawPath(pen, p);
                                }
                                g.DrawLine(pen, x + w * 0.30f, y + h * 0.60f, x + w * 0.70f, y + h * 0.60f);
                                g.FillEllipse(brush, x + w * 0.26f, y + h * 0.38f, 2f, 2f);
                                g.FillEllipse(brush, cx - 1f, y + h * 0.38f, 2f, 2f);
                                g.FillEllipse(brush, x + w * 0.68f, y + h * 0.38f, 2f, 2f);
                                break;
                            }
                        case FreefallIconGlyph.Refresh:
                            {
                                float rad = Math.Min(w, h) * 0.36f;
                                g.DrawArc(pen, cx - rad, cy - rad, rad * 2f, rad * 2f, -40f, 290f);
                                g.DrawLine(pen, cx + rad * 0.55f, cy - rad * 0.88f, cx + rad * 0.85f, cy - rad * 0.40f);
                                g.DrawLine(pen, cx + rad * 0.30f, cy - rad * 0.45f, cx + rad * 0.85f, cy - rad * 0.40f);
                                break;
                            }
                        case FreefallIconGlyph.Speaker:
                            {
                                g.FillPolygon(brush, new[]
                                {
                                    new PointF(x + w * 0.16f, cy - h * 0.16f),
                                    new PointF(x + w * 0.36f, cy - h * 0.16f),
                                    new PointF(x + w * 0.56f, y + h * 0.18f),
                                    new PointF(x + w * 0.56f, y + h * 0.82f),
                                    new PointF(x + w * 0.36f, cy + h * 0.16f),
                                    new PointF(x + w * 0.16f, cy + h * 0.16f)
                                });
                                g.DrawArc(pen, x + w * 0.52f, cy - h * 0.20f, w * 0.24f, h * 0.40f, -55f, 110f);
                                g.DrawArc(pen, x + w * 0.58f, cy - h * 0.32f, w * 0.32f, h * 0.64f, -55f, 110f);
                                break;
                            }
                        case FreefallIconGlyph.Key:
                            {
                                g.DrawEllipse(pen, x + w * 0.16f, cy - h * 0.22f, w * 0.34f, h * 0.44f);
                                g.DrawLine(pen, x + w * 0.50f, cy, x + w * 0.86f, cy);
                                g.DrawLine(pen, x + w * 0.72f, cy, x + w * 0.72f, cy + h * 0.18f);
                                g.DrawLine(pen, x + w * 0.84f, cy, x + w * 0.84f, cy + h * 0.14f);
                                break;
                            }
                        case FreefallIconGlyph.ArrowUp:
                            {
                                g.DrawLine(pen, cx, y + h * 0.80f, cx, y + h * 0.22f);
                                g.DrawLines(pen, new[]
                                {
                                    new PointF(x + w * 0.26f, y + h * 0.46f),
                                    new PointF(cx, y + h * 0.20f),
                                    new PointF(x + w * 0.74f, y + h * 0.46f)
                                });
                                break;
                            }
                        case FreefallIconGlyph.Trash:
                            {
                                g.DrawLine(pen, x + w * 0.18f, y + h * 0.28f, x + w * 0.82f, y + h * 0.28f);
                                g.DrawLine(pen, x + w * 0.38f, y + h * 0.16f, x + w * 0.62f, y + h * 0.16f);
                                g.DrawLine(pen, x + w * 0.26f, y + h * 0.28f, x + w * 0.30f, y + h * 0.84f);
                                g.DrawLine(pen, x + w * 0.74f, y + h * 0.28f, x + w * 0.70f, y + h * 0.84f);
                                g.DrawLine(pen, x + w * 0.30f, y + h * 0.84f, x + w * 0.70f, y + h * 0.84f);
                                break;
                            }
                        case FreefallIconGlyph.Bolt:
                            {
                                PointF[] boltPts = new[]
                                {
                                    new PointF(x + w * 0.56f, y + h * 0.08f),
                                    new PointF(x + w * 0.22f, y + h * 0.54f),
                                    new PointF(x + w * 0.49f, y + h * 0.54f),
                                    new PointF(x + w * 0.42f, y + h * 0.92f),
                                    new PointF(x + w * 0.78f, y + h * 0.44f),
                                    new PointF(x + w * 0.51f, y + h * 0.44f)
                                };
                                g.FillPolygon(brush, boltPts);
                                break;
                            }
                        case FreefallIconGlyph.Monitor:
                            {
                                using (var p = RoundedRect(new RectangleF(x + w * 0.10f, y + h * 0.16f, w * 0.80f, h * 0.54f), 1.6f))
                                {
                                    g.DrawPath(pen, p);
                                }
                                g.DrawLine(pen, cx, y + h * 0.70f, cx, y + h * 0.86f);
                                g.DrawLine(pen, x + w * 0.30f, y + h * 0.86f, x + w * 0.70f, y + h * 0.86f);
                                break;
                            }
                    }
                }
            }
            finally
            {
                g.SmoothingMode = prevSmooth;
            }
        }
    }

    /// <summary>
    /// Crisp anti-aliased 32x32 Canopy Drop icon factory with Win32.DestroyIcon cleanup.
    /// </summary>
    public static class DropIconFactory
    {
        public static Icon CreateIcon(bool active = false, Color? badgeColor = null)
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    FreefallGfx.PaintDropMark(g, new RectangleF(1f, 1f, 30f, 30f), active, badgeColor);
                }
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    Win32.DestroyIcon(hIcon);
                }
            }
        }

        /// <summary>
        /// Writes a valid 32x32 PNG-in-ICO file suitable for Windows desktop shortcuts.
        /// </summary>
        public static bool SaveIcoFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] pngBytes;
                using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        FreefallGfx.PaintDropMark(g, new RectangleF(1f, 1f, 30f, 30f), false, null);
                    }
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        pngBytes = ms.ToArray();
                    }
                }

                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
                using (var bw = new BinaryWriter(fs))
                {
                    // ICONDIR (6 bytes)
                    bw.Write((ushort)0);              // Reserved
                    bw.Write((ushort)1);              // Type = 1 (ICO)
                    bw.Write((ushort)1);              // Image count = 1

                    // ICONDIRENTRY (16 bytes)
                    bw.Write((byte)32);               // Width
                    bw.Write((byte)32);               // Height
                    bw.Write((byte)0);                // ColorCount
                    bw.Write((byte)0);                // Reserved
                    bw.Write((ushort)1);              // Planes
                    bw.Write((ushort)32);             // BitCount (32-bit ARGB)
                    bw.Write((uint)pngBytes.Length);  // BytesInRes
                    bw.Write((uint)22);               // ImageOffset (6 + 16)

                    bw.Write(pngBytes);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Owner-drawn rounded / circular button with smooth hover/press tinting,
    /// custom disabled rendering in FreefallTheme.Ink3, zero dotted focus rect,
    /// vector icon support, and IButtonControl support for AcceptButton/CancelButton.
    /// </summary>
    public sealed class FreefallButton : Control, IButtonControl
    {
        private bool _hovering;
        private bool _pressing;
        private bool _isDefault;
        private DialogResult _dialogResult = DialogResult.None;
        private Color _fillColor = FreefallTheme.SurfaceElevated;
        private Color _textColor = FreefallTheme.Ink;
        private Color _borderColor = Color.Transparent;
        private float _borderWidth = 1.2f;
        private int _cornerRadius = 8;
        private bool _isCircular;
        private bool _outlineOnly;
        private FreefallIconGlyph _icon = FreefallIconGlyph.None;
        private int _iconSize = 13;
        private Color _dotColor = Color.Transparent;
        private bool _dotSquare;
        private ContentAlignment _textAlignment = ContentAlignment.MiddleCenter;
        private Color? _badgeColor;
        private bool _isLinkStyle;
        private Color? _accentBarColor;

        public Color? BadgeColor
        {
            get { return _badgeColor; }
            set { _badgeColor = value; Invalidate(); }
        }

        public bool IsLinkStyle
        {
            get { return _isLinkStyle; }
            set
            {
                _isLinkStyle = value;
                if (value)
                {
                    _fillColor = Color.Transparent;
                    _borderColor = Color.Transparent;
                }
                Invalidate();
            }
        }

        public Color? AccentBarColor
        {
            get { return _accentBarColor; }
            set { _accentBarColor = value; Invalidate(); }
        }

        public Color FillColor
        {
            get { return _fillColor; }
            set { _fillColor = value; Invalidate(); }
        }

        public Color TextColor
        {
            get { return _textColor; }
            set { _textColor = value; Invalidate(); }
        }

        public Color BorderColor
        {
            get { return _borderColor; }
            set { _borderColor = value; Invalidate(); }
        }

        public float BorderWidth
        {
            get { return _borderWidth; }
            set { _borderWidth = value; Invalidate(); }
        }

        public int CornerRadius
        {
            get { return _cornerRadius; }
            set { _cornerRadius = value; Invalidate(); }
        }

        public bool IsCircular
        {
            get { return _isCircular; }
            set { _isCircular = value; Invalidate(); }
        }

        public bool OutlineOnly
        {
            get { return _outlineOnly; }
            set { _outlineOnly = value; Invalidate(); }
        }

        public FreefallIconGlyph Icon
        {
            get { return _icon; }
            set { _icon = value; Invalidate(); }
        }

        public int IconSize
        {
            get { return _iconSize; }
            set { _iconSize = value; Invalidate(); }
        }

        public Color DotColor
        {
            get { return _dotColor; }
            set { _dotColor = value; Invalidate(); }
        }

        public bool DotSquare
        {
            get { return _dotSquare; }
            set { _dotSquare = value; Invalidate(); }
        }

        public ContentAlignment TextAlignment
        {
            get { return _textAlignment; }
            set { _textAlignment = value; Invalidate(); }
        }

        public DialogResult DialogResult
        {
            get { return _dialogResult; }
            set { _dialogResult = value; }
        }

        protected override bool ShowFocusCues { get { return false; } }

        public FreefallButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable,
                true
            );
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI Semibold", 8.5f);
            Size = new Size(88, 28);
        }

        public void NotifyDefault(bool value)
        {
            if (_isDefault != value)
            {
                _isDefault = value;
                Invalidate();
            }
        }

        public void PerformClick()
        {
            if (CanSelect && Enabled)
            {
                OnClick(EventArgs.Empty);
            }
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovering = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovering = false;
            _pressing = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Enabled)
            {
                _pressing = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_pressing)
            {
                _pressing = false;
                Invalidate();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                e.Handled = true;
                PerformClick();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            RectangleF rect = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
            float rad = _isCircular ? Math.Min(rect.Width, rect.Height) * 0.5f : _cornerRadius;

            Color bg = _fillColor;
            Color fg = Enabled ? _textColor : FreefallTheme.Ink3;
            Color border = _borderColor;

            if (!Enabled)
            {
                bg = (_outlineOnly || _isLinkStyle || bg.A == 0) ? Color.Transparent : FreefallTheme.SurfaceElevated;
                if (border != Color.Transparent) border = FreefallTheme.Hairline;
            }
            else if (_isLinkStyle)
            {
                bg = Color.Transparent;
                border = Color.Transparent;
                if (_pressing)
                {
                    fg = Color.FromArgb(153, fg.R, fg.G, fg.B);
                }
                else if (_hovering)
                {
                    fg = (fg == FreefallTheme.Ink2 || fg == FreefallTheme.Ink3)
                        ? FreefallTheme.Ink
                        : FreefallGfx.AdjustBrightness(fg, FreefallTheme.IsLight ? -20 : 24);
                }
            }
            else if (_outlineOnly)
            {
                bg = _pressing ? Color.FromArgb(46, border != Color.Transparent ? border : FreefallTheme.Canopy)
                   : _hovering ? Color.FromArgb(24, border != Color.Transparent ? border : FreefallTheme.Canopy)
                   : Color.Transparent;
            }
            else if (bg.A == 0)
            {
                if (FreefallTheme.IsLight)
                {
                    bg = _pressing ? Color.FromArgb(28, 22, 24, 31)
                       : _hovering ? Color.FromArgb(15, 22, 24, 31)
                       : Color.Transparent;
                }
                else
                {
                    bg = _pressing ? Color.FromArgb(44, 255, 255, 255)
                       : _hovering ? Color.FromArgb(22, 255, 255, 255)
                       : Color.Transparent;
                }
                if (_hovering && (fg == FreefallTheme.Ink2 || fg == FreefallTheme.Ink3))
                {
                    fg = FreefallTheme.Ink;
                }
            }
            else
            {
                bool veryLightBg = FreefallTheme.IsLight && bg.R > 225 && bg.G > 225 && bg.B > 225;
                if (_pressing) bg = FreefallGfx.AdjustBrightness(bg, veryLightBg ? -20 : -12);
                else if (_hovering) bg = FreefallGfx.AdjustBrightness(bg, veryLightBg ? -10 : 14);
            }

            using (var path = _isCircular ? CreateCirclePath(rect) : FreefallGfx.RoundedRect(rect, rad))
            {
                if (bg.A > 0)
                {
                    using (var br = new SolidBrush(bg))
                    {
                        g.FillPath(br, path);
                    }
                }
                if (border.A > 0)
                {
                    using (var pen = new Pen(border, _borderWidth))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }

            if (_accentBarColor.HasValue && _accentBarColor.Value.A > 0 && !_isCircular)
            {
                float barW = Math.Min(22f, Math.Max(10f, Width * 0.28f));
                RectangleF barR = new RectangleF((Width - barW) * 0.5f, Height - 3.6f, barW, 2.0f);
                using (var barPath = FreefallGfx.RoundedRect(barR, 1.0f))
                using (var barBr = new SolidBrush(Enabled ? _accentBarColor.Value : FreefallTheme.Ink3))
                {
                    g.FillPath(barBr, barPath);
                }
            }

            bool hasIcon = _icon != FreefallIconGlyph.None;
            bool hasBadge = _badgeColor.HasValue && _badgeColor.Value.A > 0 && hasIcon;
            bool hasDot = _dotColor.A > 0;
            bool hasText = !string.IsNullOrEmpty(Text);

            if (hasIcon && !hasText)
            {
                if (hasBadge)
                {
                    DrawIconBadge(g, (Width - 20f) * 0.5f, (Height - 20f) * 0.5f);
                    return;
                }
                float sz = Math.Min(_iconSize, Math.Min(Width, Height) - 6);
                RectangleF ir = new RectangleF((Width - sz) * 0.5f, (Height - sz) * 0.5f, sz, sz);
                FreefallGfx.DrawGlyph(g, _icon, ir, fg, 1.65f);
                return;
            }

            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.HotkeyPrefix = HotkeyPrefix.None;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.LineAlignment = StringAlignment.Center;

                if (_textAlignment == ContentAlignment.MiddleLeft)
                {
                    sf.Alignment = StringAlignment.Near;
                    float left = _isLinkStyle ? 0f : 10f;
                    if (hasBadge)
                    {
                        DrawIconBadge(g, left, (Height - 20f) * 0.5f);
                        left += 27f;
                    }
                    else if (hasDot)
                    {
                        DrawIndicatorDot(g, left, Height * 0.5f);
                        left += 13f;
                    }
                    else if (hasIcon)
                    {
                        float sz = Math.Min(_iconSize, Height - 6);
                        FreefallGfx.DrawGlyph(g, _icon, new RectangleF(left, (Height - sz) * 0.5f, sz, sz), fg, 1.55f);
                        left += sz + 6f;
                    }
                    RectangleF tr = new RectangleF(left, 0f, Math.Max(4f, Width - left - (_isLinkStyle ? 0f : 6f)), Height);
                    using (var tbr = new SolidBrush(fg))
                    {
                        g.DrawString(Text, Font, tbr, tr, sf);
                    }
                }
                else
                {
                    SizeF textSize = hasText ? g.MeasureString(Text, Font, Width, sf) : SizeF.Empty;
                    float prefixW = hasBadge ? 26f : (hasDot ? 11f : (hasIcon ? _iconSize + 5f : 0f));
                    float totalW = prefixW + textSize.Width;
                    float startX = Math.Max(_isLinkStyle ? 0f : 5f, (Width - totalW) * 0.5f);

                    if (hasBadge)
                    {
                        DrawIconBadge(g, startX, (Height - 20f) * 0.5f);
                        startX += 26f;
                    }
                    else if (hasDot)
                    {
                        DrawIndicatorDot(g, startX, Height * 0.5f);
                        startX += 11f;
                    }
                    else if (hasIcon)
                    {
                        float sz = Math.Min(_iconSize, Height - 6);
                        FreefallGfx.DrawGlyph(g, _icon, new RectangleF(startX, (Height - sz) * 0.5f, sz, sz), fg, 1.55f);
                        startX += sz + 5f;
                    }

                    if (hasText)
                    {
                        sf.Alignment = StringAlignment.Near;
                        RectangleF tr = new RectangleF(startX, 0f, Math.Max(4f, Width - startX - (_isLinkStyle ? 0f : 3f)), Height);
                        using (var tbr = new SolidBrush(fg))
                        {
                            g.DrawString(Text, Font, tbr, tr, sf);
                        }
                    }
                }
            }
        }

        private void DrawIconBadge(Graphics g, float x, float y)
        {
            Color bc = Enabled && _badgeColor.HasValue
                ? Color.FromArgb(217, _badgeColor.Value.R, _badgeColor.Value.G, _badgeColor.Value.B)
                : FreefallTheme.SurfaceElevated;
            RectangleF br = new RectangleF(x, y, 20f, 20f);
            using (var p = FreefallGfx.RoundedRect(br, 5f))
            using (var brush = new SolidBrush(bc))
            {
                g.FillPath(brush, p);
            }
            float glyphSz = 11f;
            RectangleF gr = new RectangleF(x + (20f - glyphSz) * 0.5f, y + (20f - glyphSz) * 0.5f, glyphSz, glyphSz);
            FreefallGfx.DrawGlyph(g, _icon, gr, Enabled ? Color.White : FreefallTheme.Ink3, 1.55f);
        }

        private void DrawIndicatorDot(Graphics g, float x, float cy)
        {
            Color dc = Enabled ? _dotColor : FreefallTheme.Ink3;
            using (var br = new SolidBrush(dc))
            {
                if (_dotSquare)
                {
                    using (var p = FreefallGfx.RoundedRect(new RectangleF(x, cy - 3.5f, 7f, 7f), 1.5f))
                    {
                        g.FillPath(br, p);
                    }
                }
                else
                {
                    g.FillEllipse(br, x, cy - 3.2f, 6.4f, 6.4f);
                }
            }
        }

        private static GraphicsPath CreateCirclePath(RectangleF r)
        {
            var p = new GraphicsPath();
            p.AddEllipse(r);
            return p;
        }
    }

    /// <summary>
    /// Anti-aliased rounded container with hairline border and zero corner bleed.
    /// </summary>
    public class RoundedPanel : Panel
    {
        private int _cornerRadius = 10;
        private Color _fillColor = FreefallTheme.SurfaceSunken;
        private Color _borderColor = FreefallTheme.Hairline;
        private float _borderWidth = 1f;

        public int CornerRadius
        {
            get { return _cornerRadius; }
            set { _cornerRadius = value; Invalidate(); }
        }

        public Color FillColor
        {
            get { return _fillColor; }
            set { _fillColor = value; BackColor = value; Invalidate(); }
        }

        public Color BorderColor
        {
            get { return _borderColor; }
            set { _borderColor = value; Invalidate(); }
        }

        public float BorderWidth
        {
            get { return _borderWidth; }
            set { _borderWidth = value; Invalidate(); }
        }

        public RoundedPanel()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true
            );
            BackColor = _fillColor;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            Color outside = Parent != null ? Parent.BackColor : FreefallTheme.Surface;
            using (var outBr = new SolidBrush(outside))
            {
                g.FillRectangle(outBr, ClientRectangle);
            }

            RectangleF rect = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
            using (var path = FreefallGfx.RoundedRect(rect, _cornerRadius))
            {
                using (var br = new SolidBrush(_fillColor))
                {
                    g.FillPath(br, path);
                }
                if (_borderColor.A > 0 && _borderWidth > 0f)
                {
                    using (var pen = new Pen(_borderColor, _borderWidth))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Background + rounded fill + border already rendered in OnPaintBackground
            // so transparent child controls also sample the exact RoundedPanel surface.
        }
    }

    /// <summary>
    /// Clean macOS-style Canopy toggle switch.
    /// </summary>
    public sealed class FreefallToggleSwitch : Control
    {
        private bool _checked;
        private bool _hovering;

        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    Invalidate();
                    var ev = CheckedChanged;
                    if (ev != null) ev(this, EventArgs.Empty);
                }
            }
        }

        public void SetCheckedSilent(bool value)
        {
            if (_checked != value)
            {
                _checked = value;
                Invalidate();
            }
        }

        protected override bool ShowFocusCues { get { return false; } }

        public FreefallToggleSwitch()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable,
                true
            );
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Size = new Size(36, 20);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovering = false; Invalidate(); }
        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Enabled) Checked = !Checked;
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                e.Handled = true;
                Checked = !Checked;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            RectangleF track = new RectangleF(1f, 1f, Width - 2.2f, Height - 2.2f);
            Color offTrack = FreefallTheme.IsLight
                ? Color.FromArgb(255, 0xD0, 0xD6, 0xE2)
                : FreefallTheme.SurfaceElevated;
            Color offHover = FreefallTheme.IsLight
                ? Color.FromArgb(255, 0xC2, 0xC9, 0xD8)
                : FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceElevated, 10);
            Color fill = !Enabled ? (FreefallTheme.IsLight ? Color.FromArgb(255, 0xE1, 0xE5, 0xEE) : FreefallTheme.SurfaceElevated)
                : _checked ? (_hovering ? FreefallTheme.CanopyDeep : FreefallTheme.Canopy)
                : (_hovering ? offHover : offTrack);

            using (var p = FreefallGfx.RoundedRect(track, track.Height * 0.5f))
            {
                using (var br = new SolidBrush(fill))
                {
                    g.FillPath(br, p);
                }
                if (!_checked || !Enabled)
                {
                    using (var pen = new Pen(FreefallTheme.Hairline, 1f))
                    {
                        g.DrawPath(pen, p);
                    }
                }
            }

            float knobSize = track.Height - 4f;
            float kx = _checked ? (track.Right - knobSize - 2f) : (track.X + 2f);
            float ky = track.Y + 2f;
            if (Enabled && FreefallTheme.IsLight)
            {
                using (var sbr = new SolidBrush(Color.FromArgb(42, 0, 0, 0)))
                {
                    g.FillEllipse(sbr, kx, ky + 0.9f, knobSize, knobSize);
                }
            }
            using (var kbr = new SolidBrush(Enabled ? Color.White : FreefallTheme.Ink3))
            {
                g.FillEllipse(kbr, kx, ky, knobSize, knobSize);
            }
        }
    }

    /// <summary>
    /// Keycap visual badge matching macOS Keycap component.
    /// </summary>
    public sealed class KeycapBadge : Control
    {
        private bool _lit;

        public bool Lit
        {
            get { return _lit; }
            set { _lit = value; Invalidate(); }
        }

        public KeycapBadge(string text)
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.SupportsTransparentBackColor,
                true
            );
            BackColor = Color.Transparent;
            Font = new Font("Consolas", 7.8f, FontStyle.Bold);
            Text = text ?? "";
            Size = MeasurePreferred();
        }

        private Size MeasurePreferred()
        {
            Size sz = TextRenderer.MeasureText(Text, Font);
            return new Size(Math.Max(26, sz.Width + 10), 19);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Size = MeasurePreferred();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            RectangleF r = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
            using (var p = FreefallGfx.RoundedRect(r, 4.5f))
            {
                using (var br = new SolidBrush(FreefallTheme.SurfaceElevated))
                {
                    g.FillPath(br, p);
                }
                using (var pen = new Pen(_lit ? FreefallTheme.Canopy : FreefallTheme.Hairline, _lit ? 1.4f : 1f))
                {
                    g.DrawPath(pen, p);
                }
            }
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            using (var tbr = new SolidBrush(FreefallTheme.Ink))
            {
                g.DrawString(Text, Font, tbr, r, sf);
            }
        }
    }

    /// <summary>
    /// Dark owner-drawn combo/pill dropdown eliminating all white WinForms ComboBox chrome.
    /// </summary>
    public sealed class DarkComboBox : Control
    {
        private readonly List<string> _items = new List<string>();
        private int _selectedIndex = -1;
        private bool _hovering;
        private bool _menuOpen;
        private ContextMenuStrip _menu;

        public event EventHandler SelectedIndexChanged;

        public IList<string> Items { get { return _items; } }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int clamped = (_items.Count == 0) ? -1 : Math.Max(-1, Math.Min(_items.Count - 1, value));
                if (_selectedIndex != clamped)
                {
                    _selectedIndex = clamped;
                    Invalidate();
                    var ev = SelectedIndexChanged;
                    if (ev != null) ev(this, EventArgs.Empty);
                }
            }
        }

        public string SelectedItem
        {
            get { return (_selectedIndex >= 0 && _selectedIndex < _items.Count) ? _items[_selectedIndex] : null; }
            set
            {
                if (value == null) { SelectedIndex = -1; return; }
                int idx = _items.IndexOf(value);
                if (idx >= 0) SelectedIndex = idx;
            }
        }

        public string PlaceholderText { get; set; }

        protected override bool ShowFocusCues { get { return false; } }

        public DarkComboBox()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable,
                true
            );
            BackColor = Color.Transparent;
            Font = new Font("Segoe UI", 8.5f);
            Cursor = Cursors.Hand;
            Size = new Size(190, 26);
            PlaceholderText = "Select...";
        }

        public void SetSelectedIndexSilent(int idx)
        {
            _selectedIndex = (_items.Count == 0) ? -1 : Math.Max(-1, Math.Min(_items.Count - 1, idx));
            Invalidate();
        }

        public void ClearItems()
        {
            _items.Clear();
            _selectedIndex = -1;
            Invalidate();
        }

        public void AddItem(string item)
        {
            _items.Add(item ?? "");
            Invalidate();
        }

        public void AddRange(IEnumerable<string> items)
        {
            if (items != null)
            {
                foreach (string s in items) _items.Add(s ?? "");
            }
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovering = false; Invalidate(); }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Enabled && e.Button == MouseButtons.Left)
            {
                Focus();
                OpenDropDown();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled) return;
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                OpenDropDown();
            }
            else if (e.KeyCode == Keys.Down && _selectedIndex < _items.Count - 1)
            {
                e.Handled = true;
                SelectedIndex = _selectedIndex + 1;
            }
            else if (e.KeyCode == Keys.Up && _selectedIndex > 0)
            {
                e.Handled = true;
                SelectedIndex = _selectedIndex - 1;
            }
        }

        private void OpenDropDown()
        {
            if (_items.Count == 0) return;
            if (_menu != null)
            {
                _menu.Dispose();
                _menu = null;
            }

            _menu = new ContextMenuStrip();
            _menu.ShowImageMargin = false;
            _menu.ShowCheckMargin = true;
            _menu.BackColor = FreefallTheme.SurfaceElevated;
            _menu.ForeColor = FreefallTheme.Ink;
            _menu.Font = Font;
            _menu.MaximumSize = new Size(Math.Max(Width + 60, 260), 280);
            _menu.Renderer = new DarkMenuRenderer();
            _menu.Closed += delegate
            {
                _menuOpen = false;
                Invalidate();
            };

            for (int i = 0; i < _items.Count; i++)
            {
                int idx = i;
                string txt = _items[i];
                var item = new ToolStripMenuItem(txt.Replace("&", "&&"))
                {
                    Checked = (idx == _selectedIndex),
                    ForeColor = FreefallTheme.Ink,
                    BackColor = FreefallTheme.SurfaceElevated
                };
                item.Click += delegate
                {
                    SelectedIndex = idx;
                };
                _menu.Items.Add(item);
            }

            _menuOpen = true;
            Invalidate();
            _menu.Show(this, new Point(0, Height + 2));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            RectangleF r = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
            Color baseFill = FreefallTheme.IsLight ? FreefallTheme.SurfaceElevated : FreefallTheme.SurfaceSunken;
            Color hoverFill = FreefallTheme.IsLight
                ? FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceElevated, -7)
                : FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceSunken, 8);
            Color fill = !Enabled ? FreefallTheme.Surface
                : _menuOpen ? FreefallTheme.SurfaceElevated
                : _hovering ? hoverFill
                : baseFill;
            Color border = _menuOpen ? FreefallTheme.Canopy
                : (_hovering && Enabled) ? FreefallGfx.AdjustBrightness(FreefallTheme.Hairline, FreefallTheme.IsLight ? -24 : 18)
                : FreefallTheme.Hairline;

            using (var p = FreefallGfx.RoundedRect(r, 7f))
            {
                using (var br = new SolidBrush(fill))
                {
                    g.FillPath(br, p);
                }
                using (var pen = new Pen(border, 1f))
                {
                    g.DrawPath(pen, p);
                }
            }

            string text = SelectedItem ?? PlaceholderText ?? "";
            Color fg = !Enabled ? FreefallTheme.Ink3 : (SelectedItem != null ? FreefallTheme.Ink : FreefallTheme.Ink3);

            RectangleF tr = new RectangleF(9f, 0f, Math.Max(10f, Width - 28f), Height);
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.HotkeyPrefix = HotkeyPrefix.None;
                sf.Alignment = StringAlignment.Near;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                using (var tbr = new SolidBrush(fg))
                {
                    g.DrawString(text, Font, tbr, tr, sf);
                }
            }

            RectangleF chev = new RectangleF(Width - 19f, (Height - 10f) * 0.5f, 10f, 10f);
            FreefallGfx.DrawGlyph(g, _menuOpen ? FreefallIconGlyph.ChevronUp : FreefallIconGlyph.ChevronDown, chev, Enabled ? FreefallTheme.Ink2 : FreefallTheme.Ink3, 1.5f);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _menu != null)
            {
                _menu.Dispose();
                _menu = null;
            }
            base.Dispose(disposing);
        }
    }

    public sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var br = new SolidBrush(FreefallTheme.SurfaceElevated))
            {
                e.Graphics.FillRectangle(br, e.AffectedBounds);
            }
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(FreefallTheme.Hairline, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Rectangle r = new Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = FreefallGfx.RoundedRect(r, 5f))
                using (var br = new SolidBrush(FreefallTheme.Canopy))
                {
                    e.Graphics.FillPath(br, p);
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled
                ? FreefallTheme.Ink3
                : (e.Item.Selected ? Color.White : FreefallTheme.Ink);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            RectangleF r = new RectangleF(e.ImageRectangle.X + 2, e.ImageRectangle.Y + 2, 12, 12);
            Color c = e.Item.Selected ? Color.White : FreefallTheme.Canopy;
            FreefallGfx.DrawGlyph(e.Graphics, FreefallIconGlyph.Check, r, c, 1.8f);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = (e.Item != null && e.Item.Selected) ? Color.White : FreefallTheme.Ink2;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(FreefallTheme.Hairline, 1f))
            {
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
            }
        }

        private sealed class DarkColorTable : ProfessionalColorTable
        {
            public override Color MenuBorder { get { return FreefallTheme.Hairline; } }
            public override Color MenuItemBorder { get { return Color.Transparent; } }
            public override Color MenuItemSelected { get { return FreefallTheme.Canopy; } }
            public override Color ToolStripDropDownBackground { get { return FreefallTheme.SurfaceElevated; } }
            public override Color ImageMarginGradientBegin { get { return FreefallTheme.SurfaceElevated; } }
            public override Color ImageMarginGradientMiddle { get { return FreefallTheme.SurfaceElevated; } }
            public override Color ImageMarginGradientEnd { get { return FreefallTheme.SurfaceElevated; } }
        }
    }

    /// <summary>
    /// Owner-drawn macOS-style Canopy slider with thin rounded track and crisp white thumb,
    /// replacing the white/blue WinForms TrackBar.
    /// </summary>
    public sealed class FreefallSlider : Control
    {
        private int _minimum = -10;
        private int _maximum = 10;
        private int _value = 0;
        private int _step = 1;
        private bool _hovering;
        private bool _dragging;

        public event EventHandler ValueChanged;

        public int Minimum
        {
            get { return _minimum; }
            set
            {
                _minimum = value;
                if (_maximum < _minimum) _maximum = _minimum;
                SetValueInternal(_value, true);
                Invalidate();
            }
        }

        public int Maximum
        {
            get { return _maximum; }
            set
            {
                _maximum = value;
                if (_minimum > _maximum) _minimum = _maximum;
                SetValueInternal(_value, true);
                Invalidate();
            }
        }

        public int Step
        {
            get { return _step; }
            set { _step = Math.Max(1, value); }
        }

        public int Value
        {
            get { return _value; }
            set { SetValueInternal(value, true); }
        }

        public void SetValueSilent(int value)
        {
            SetValueInternal(value, false);
        }

        protected override bool ShowFocusCues { get { return false; } }

        public FreefallSlider()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable,
                true
            );
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Size = new Size(160, 24);
        }

        private void SetValueInternal(int raw, bool raiseEvent)
        {
            int clamped = Math.Max(_minimum, Math.Min(_maximum, raw));
            if (_step > 1)
            {
                int offset = clamped - _minimum;
                int snapped = _minimum + ((int)Math.Round((double)offset / _step) * _step);
                clamped = Math.Max(_minimum, Math.Min(_maximum, snapped));
            }
            if (_value != clamped)
            {
                _value = clamped;
                Invalidate();
                if (raiseEvent)
                {
                    var ev = ValueChanged;
                    if (ev != null) ev(this, EventArgs.Empty);
                }
            }
        }

        private void UpdateValueFromX(int mouseX)
        {
            float pad = 8f;
            float span = Math.Max(1f, Width - pad * 2f);
            float t = Math.Max(0f, Math.Min(1f, (mouseX - pad) / span));
            int raw = _minimum + (int)Math.Round(t * (_maximum - _minimum));
            SetValueInternal(raw, true);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovering = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            Focus();
            _dragging = true;
            Capture = true;
            UpdateValueFromX(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging && Enabled)
            {
                UpdateValueFromX(e.X);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!Enabled) return;
            int delta = e.Delta > 0 ? _step : -_step;
            SetValueInternal(_value + delta, true);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled) return;
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) { SetValueInternal(_value - _step, true); e.Handled = true; }
            else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) { SetValueInternal(_value + _step, true); e.Handled = true; }
            else if (e.KeyCode == Keys.Home) { SetValueInternal(_minimum, true); e.Handled = true; }
            else if (e.KeyCode == Keys.End) { SetValueInternal(_maximum, true); e.Handled = true; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float pad = 8f;
            float trackH = 4f;
            float cy = Height * 0.5f;
            float trackW = Math.Max(8f, Width - pad * 2f);
            RectangleF trackRect = new RectangleF(pad, cy - trackH * 0.5f, trackW, trackH);

            float frac = (_maximum > _minimum) ? (float)(_value - _minimum) / (_maximum - _minimum) : 0f;
            frac = Math.Max(0f, Math.Min(1f, frac));
            float thumbX = pad + frac * trackW;

            Color trackBg = FreefallTheme.IsLight
                ? (Enabled ? Color.FromArgb(255, 0xD0, 0xD6, 0xE2) : Color.FromArgb(255, 0xE1, 0xE5, 0xEE))
                : (Enabled ? FreefallTheme.SurfaceElevated : Color.FromArgb(140, FreefallTheme.SurfaceElevated));
            using (var trackPath = FreefallGfx.RoundedRect(trackRect, trackH * 0.5f))
            using (var bgBr = new SolidBrush(trackBg))
            {
                g.FillPath(bgBr, trackPath);
                using (var hp = new Pen(FreefallTheme.Hairline, 0.8f))
                {
                    g.DrawPath(hp, trackPath);
                }
            }

            float fillW = thumbX - pad;
            if (fillW > 1f)
            {
                RectangleF fillRect = new RectangleF(pad, cy - trackH * 0.5f, fillW, trackH);
                Color fillCol = !Enabled
                    ? FreefallTheme.Ink3
                    : (_dragging || _hovering ? FreefallTheme.CanopyDark : FreefallTheme.Canopy);
                using (var fillPath = FreefallGfx.RoundedRect(fillRect, trackH * 0.5f))
                using (var fillBr = new SolidBrush(fillCol))
                {
                    g.FillPath(fillBr, fillPath);
                }
            }

            float thumbDia = (_dragging || _hovering) && Enabled ? 15f : 14f;
            RectangleF thumbRect = new RectangleF(thumbX - thumbDia * 0.5f, cy - thumbDia * 0.5f, thumbDia, thumbDia);

            if (Enabled)
            {
                using (var shadowBr = new SolidBrush(Color.FromArgb(65, 0, 0, 0)))
                {
                    g.FillEllipse(shadowBr, thumbRect.X, thumbRect.Y + 1.2f, thumbRect.Width, thumbRect.Height);
                }
            }

            using (var thumbBr = new SolidBrush(Enabled ? Color.White : FreefallTheme.Ink3))
            {
                g.FillEllipse(thumbBr, thumbRect);
            }
            using (var rim = new Pen(Enabled ? Color.FromArgb(55, 0, 0, 0) : FreefallTheme.Hairline, 0.9f))
            {
                g.DrawEllipse(rim, thumbRect);
            }
        }
    }

    /// <summary>
    /// Rounded dark input field housing a padded borderless TextBox with a Canopy focus ring,
    /// replacing harsh square FixedSingle WinForms TextBox borders.
    /// </summary>
    public sealed class DarkTextField : RoundedPanel
    {
        private readonly TextBox _inner;
        private string _placeholder = "";
        private bool _focused;

        public event KeyEventHandler InnerKeyDown;

        public TextBox InnerTextBox { get { return _inner; } }

        public override string Text
        {
            get { return _inner != null ? _inner.Text : ""; }
            set { if (_inner != null) _inner.Text = value ?? ""; }
        }

        public string PlaceholderText
        {
            get { return _placeholder; }
            set
            {
                _placeholder = value ?? "";
                if (_inner != null && _inner.IsHandleCreated)
                {
                    Win32.SetCueBanner(_inner.Handle, _placeholder);
                }
            }
        }

        public bool UseSystemPasswordChar
        {
            get { return _inner != null && _inner.UseSystemPasswordChar; }
            set { if (_inner != null) _inner.UseSystemPasswordChar = value; }
        }

        public bool ReadOnly
        {
            get { return _inner != null && _inner.ReadOnly; }
            set { if (_inner != null) _inner.ReadOnly = value; }
        }

        public bool Multiline
        {
            get { return _inner != null && _inner.Multiline; }
            set
            {
                if (_inner != null)
                {
                    _inner.Multiline = value;
                    LayoutInner();
                }
            }
        }

        public ScrollBars ScrollBars
        {
            get { return _inner != null ? _inner.ScrollBars : ScrollBars.None; }
            set { if (_inner != null) _inner.ScrollBars = value; }
        }

        public DarkTextField()
        {
            CornerRadius = 7;
            FillColor = FreefallTheme.SurfaceElevated;
            BorderColor = FreefallTheme.Hairline;
            BorderWidth = 1.0f;
            Size = new Size(220, 26);
            Cursor = Cursors.IBeam;

            _inner = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = FillColor,
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI", 8.8f)
            };
            _inner.HandleCreated += delegate
            {
                if (!string.IsNullOrEmpty(_placeholder))
                {
                    Win32.SetCueBanner(_inner.Handle, _placeholder);
                }
                if (_inner.Multiline)
                {
                    FreefallGfx.ApplyScrollbarTheme(_inner.Handle);
                }
            };
            _inner.GotFocus += delegate
            {
                _focused = true;
                UpdateFocusChrome();
            };
            _inner.LostFocus += delegate
            {
                _focused = false;
                UpdateFocusChrome();
            };
            _inner.TextChanged += delegate { OnTextChanged(EventArgs.Empty); };
            _inner.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                var ev = InnerKeyDown;
                if (ev != null) ev(this, ke);
            };
            Controls.Add(_inner);
            LayoutInner();
        }

        public void SetFieldFillColor(Color c)
        {
            FillColor = c;
            if (_inner != null) _inner.BackColor = c;
        }

        public void RefreshTheme(Color? customFill = null)
        {
            Color fill = customFill.HasValue ? customFill.Value : FreefallTheme.SurfaceElevated;
            FillColor = fill;
            if (_inner != null)
            {
                _inner.BackColor = fill;
                _inner.ForeColor = Enabled ? FreefallTheme.Ink : FreefallTheme.Ink3;
                if (_inner.Multiline && _inner.IsHandleCreated)
                {
                    FreefallGfx.ApplyScrollbarTheme(_inner.Handle);
                }
            }
            UpdateFocusChrome();
            Invalidate(true);
        }

        public void Clear()
        {
            if (_inner != null) _inner.Clear();
        }

        public void SelectAll()
        {
            if (_inner != null) _inner.SelectAll();
        }

        public void FocusInput()
        {
            if (_inner != null) _inner.Focus();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_inner != null)
            {
                _inner.Font = Font;
                LayoutInner();
            }
        }

        protected override void OnForeColorChanged(EventArgs e)
        {
            base.OnForeColorChanged(e);
            if (_inner != null) _inner.ForeColor = ForeColor;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (_inner != null)
            {
                _inner.Enabled = Enabled;
                _inner.ForeColor = Enabled ? FreefallTheme.Ink : FreefallTheme.Ink3;
            }
            UpdateFocusChrome();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutInner();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_inner != null && Enabled) _inner.Focus();
        }

        private void UpdateFocusChrome()
        {
            if (_focused && Enabled && !ReadOnly)
            {
                BorderColor = Color.FromArgb(175, FreefallTheme.Canopy);
                BorderWidth = 1.4f;
            }
            else
            {
                BorderColor = FreefallTheme.Hairline;
                BorderWidth = 1.0f;
            }
        }

        private void LayoutInner()
        {
            if (_inner == null) return;
            _inner.BackColor = FillColor;
            int padX = 9;
            if (_inner.Multiline)
            {
                int padY = 6;
                _inner.Location = new Point(padX, padY);
                _inner.Size = new Size(Math.Max(16, Width - padX * 2), Math.Max(14, Height - padY * 2));
            }
            else
            {
                int prefH = _inner.PreferredHeight;
                int y = Math.Max(3, (Height - prefH) / 2);
                _inner.Location = new Point(padX, y);
                _inner.Width = Math.Max(16, Width - padX * 2);
            }
        }
    }

    /// <summary>
    /// Real-time 12-bar animated rounded-pill audio waveform meter interpolated from 8-band FFT/RMS levels.
    /// Zero CPU when quiet/idle: internal decay timer stops automatically once bars settle to hairline.
    /// </summary>
    public sealed class WaveformMeter : Control
    {
        public const int DefaultBarCount = 12;

        private readonly int _barCount;
        private readonly double[] _targets;
        private readonly double[] _levels;
        private readonly Timer _decayTimer;
        private bool _active;
        private bool _hasSignal;

        public int BarCount { get { return _barCount; } }

        public bool Active
        {
            get { return _active; }
            set
            {
                if (_active != value)
                {
                    _active = value;
                    if (_active)
                    {
                        EnsureTimerRunning();
                    }
                    Invalidate();
                }
            }
        }

        public WaveformMeter()
            : this(DefaultBarCount)
        {
        }

        public WaveformMeter(int barCount)
        {
            _barCount = Math.Max(4, Math.Min(24, barCount));
            _targets = new double[_barCount];
            _levels = new double[_barCount];

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true
            );
            BackColor = Color.Transparent;
            TabStop = false;
            Size = new Size(352, 22);

            _decayTimer = new Timer { Interval = 33 };
            _decayTimer.Tick += delegate { StepAnimation(); };
        }

        public void SetBands(double[] bands)
        {
            if (IsDisposed) return;
            if (bands == null || bands.Length == 0)
            {
                for (int i = 0; i < _barCount; i++) _targets[i] = 0.0;
                return;
            }

            int srcLen = bands.Length;
            double peak = 0.0;
            for (int i = 0; i < _barCount; i++)
            {
                double val;
                if (srcLen == 1)
                {
                    val = bands[0];
                }
                else
                {
                    double pos = ((double)i / (_barCount - 1)) * (srcLen - 1);
                    int lo = (int)Math.Floor(pos);
                    int hi = Math.Min(srcLen - 1, lo + 1);
                    double frac = pos - lo;
                    val = bands[lo] * (1.0 - frac) + bands[hi] * frac;
                }
                // Gentle center weighting so the waveform looks balanced & organic
                double centerNorm = 1.0 - Math.Abs(((double)i / (_barCount - 1)) * 2.0 - 1.0);
                double shaped = Math.Max(0.0, Math.Min(1.0, val * (0.82 + 0.24 * centerNorm)));
                _targets[i] = shaped;
                if (shaped > peak) peak = shaped;
            }

            if (peak > 0.008)
            {
                _hasSignal = true;
                EnsureTimerRunning();
            }
            Invalidate();
        }

        public void SetLevel(double level)
        {
            if (IsDisposed) return;
            double clamped = Math.Max(0.0, Math.Min(1.0, level));
            double peak = 0.0;
            for (int i = 0; i < _barCount; i++)
            {
                double t = ((double)i / (_barCount - 1)) * Math.PI;
                double env = 0.45 + 0.55 * Math.Sin(t);
                double ripple = 0.85 + 0.15 * Math.Sin((i * 1.7) + (clamped * 9.0));
                double v = Math.Max(0.0, Math.Min(1.0, clamped * env * ripple));
                _targets[i] = v;
                if (v > peak) peak = v;
            }
            if (peak > 0.008)
            {
                _hasSignal = true;
                EnsureTimerRunning();
            }
            Invalidate();
        }

        public void Reset()
        {
            _active = false;
            _hasSignal = false;
            for (int i = 0; i < _barCount; i++)
            {
                _targets[i] = 0.0;
                _levels[i] = 0.0;
            }
            if (_decayTimer.Enabled)
            {
                _decayTimer.Stop();
            }
            if (!IsDisposed)
            {
                Invalidate();
            }
        }

        private void EnsureTimerRunning()
        {
            if (!IsDisposed && !_decayTimer.Enabled)
            {
                _decayTimer.Start();
            }
        }

        private void StepAnimation()
        {
            if (IsDisposed)
            {
                _decayTimer.Stop();
                return;
            }

            double maxLevel = 0.0;
            bool changed = false;
            for (int i = 0; i < _barCount; i++)
            {
                double target = _targets[i];
                double cur = _levels[i];
                double alpha = target > cur ? 0.48 : 0.22;
                double next = cur + (target - cur) * alpha;
                if (next < 0.004) next = 0.0;
                if (Math.Abs(next - cur) > 0.001) changed = true;
                _levels[i] = next;

                // Gently decay target so silence settles cleanly to idle hairline
                _targets[i] = target * 0.84;
                if (_targets[i] < 0.004) _targets[i] = 0.0;

                if (next > maxLevel) maxLevel = next;
                if (_targets[i] > maxLevel) maxLevel = _targets[i];
            }

            if (maxLevel <= 0.004)
            {
                _hasSignal = false;
                if (!_active)
                {
                    _decayTimer.Stop();
                }
                else
                {
                    // Even while Active, stop ticking when completely silent until next band arrives
                    _decayTimer.Stop();
                }
            }

            if (changed || maxLevel <= 0.004)
            {
                Invalidate();
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible && _decayTimer.Enabled)
            {
                _decayTimer.Stop();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float w = Math.Max(8f, Width);
            float h = Math.Max(6f, Height);
            float cy = h * 0.5f;

            // Subtle idle center hairline
            Color hairlineCol = FreefallTheme.IsLight
                ? Color.FromArgb(95, FreefallTheme.Hairline)
                : Color.FromArgb(120, FreefallTheme.Hairline);
            using (var pen = new Pen(hairlineCol, 1f))
            {
                g.DrawLine(pen, 6f, cy, w - 6f, cy);
            }

            bool anyVisible = _active || _hasSignal;
            if (!anyVisible)
            {
                for (int i = 0; i < _barCount; i++)
                {
                    if (_levels[i] > 0.01) { anyVisible = true; break; }
                }
            }
            if (!anyVisible) return;

            // Draw centered group of 12 sleek rounded-pill bars
            float barW = Math.Max(3.2f, Math.Min(5.0f, (w - 36f) / (_barCount * 2.15f)));
            float gap = Math.Max(4.0f, Math.Min(9.0f, barW * 1.45f));
            float totalW = _barCount * barW + (_barCount - 1) * gap;
            float startX = (w - totalW) * 0.5f;
            float maxBarH = Math.Max(4f, h - 4f);
            float minBarH = 3.0f;

            for (int i = 0; i < _barCount; i++)
            {
                float frac = (float)Math.Max(0.0, Math.Min(1.0, _levels[i]));
                float barH = minBarH + frac * (maxBarH - minBarH);
                float bx = startX + i * (barW + gap);
                float by = cy - barH * 0.5f;

                float colorT = _barCount > 1 ? (float)i / (_barCount - 1) : 0f;
                Color baseCol = FreefallGfx.Blend(FreefallTheme.Canopy, FreefallTheme.Sky, colorT);
                int alpha = frac > 0.02f
                    ? (int)Math.Round(165 + 90 * Math.Min(1f, frac * 1.4f))
                    : (FreefallTheme.IsLight ? 90 : 75);
                Color barCol = Color.FromArgb(Math.Max(40, Math.Min(255, alpha)), baseCol);

                using (var path = FreefallGfx.RoundedRect(new RectangleF(bx, by, barW, barH), barW * 0.5f))
                using (var br = new SolidBrush(barCol))
                {
                    g.FillPath(br, path);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _decayTimer.Stop(); _decayTimer.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
