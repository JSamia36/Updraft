using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace FreefallWindows
{
    /// <summary>
    /// Frameless, TopMost, full virtual-desktop region selector for Snip-to-Ask and Watch &amp; Notify.
    /// Captures a crisp frozen screenshot backdrop before showing, dims it with a translucent scrim,
    /// and restores 100% bright live pixels inside the dragged selection rectangle with a Canopy Orange
    /// border, corner handles, live pixel-dimension badge, and instruction pill.
    /// </summary>
    public sealed class SnipOverlayForm : Form
    {
        public const int MinSelectionPx = 24;

        private static readonly Color ScrimColor = Color.FromArgb(135, 10, 12, 18);
        private static readonly Color CanopyOrange = Color.FromArgb(255, 0xFF, 0x62, 0x33);
        private static readonly Color CanopyGlow = Color.FromArgb(92, 0xFF, 0x62, 0x33);
        private static readonly Color PillBg = Color.FromArgb(232, 14, 17, 24);
        private static readonly Color PillBorder = Color.FromArgb(150, 0xFF, 0x62, 0x33);
        private static readonly Color BadgeBg = Color.FromArgb(236, 14, 17, 24);
        private static readonly Color CrosshairColor = Color.FromArgb(90, 255, 255, 255);

        private readonly Rectangle _virtualBounds;
        private readonly Bitmap _backdrop;
        private readonly string _bannerText;
        private string _hintOverride;

        private bool _isDragging;
        private Point _dragStartLocal;
        private Point _dragCurrentLocal;
        private Point _cursorLocal;
        private bool _hasCursor;

        public Rectangle? SelectedGlobalRegion { get; private set; }

        public SnipOverlayForm(string promptTitle = null)
        {
            _virtualBounds = ResolveVirtualDesktopBounds();
            _backdrop = CaptureVirtualBackdrop(_virtualBounds);
            _bannerText = BuildBannerText(promptTitle);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            BackColor = Color.Black;
            Bounds = _virtualBounds;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer,
                true);

            Point cur = Win32.CursorPosition();
            _cursorLocal = new Point(cur.X - _virtualBounds.X, cur.Y - _virtualBounds.Y);
            _hasCursor = true;
        }

        /// <summary>
        /// Opens the full virtual-desktop crosshair selector modally and returns the chosen
        /// global screen Rectangle (at least 24x24 px), or null if cancelled (Esc or right-click).
        /// </summary>
        public static Rectangle? CaptureRegionDialog(string promptTitle = null)
        {
            using (var dlg = new SnipOverlayForm(promptTitle))
            {
                DialogResult res = dlg.ShowDialog();
                if (res == DialogResult.OK && dlg.SelectedGlobalRegion.HasValue)
                {
                    Rectangle r = dlg.SelectedGlobalRegion.Value;
                    if (r.Width >= MinSelectionPx && r.Height >= MinSelectionPx)
                    {
                        return r;
                    }
                }
                return null;
            }
        }

        public static Rectangle NormalizeSelection(Point a, Point b)
        {
            int x = Math.Min(a.X, b.X);
            int y = Math.Min(a.Y, b.Y);
            int w = Math.Abs(b.X - a.X);
            int h = Math.Abs(b.Y - a.Y);
            return new Rectangle(x, y, w, h);
        }

        private static Rectangle ResolveVirtualDesktopBounds()
        {
            Rectangle v = SystemInformation.VirtualScreen;
            if (v.Width <= 0 || v.Height <= 0)
            {
                v = Win32.VirtualScreenBounds();
            }
            if (v.Width <= 0 || v.Height <= 0)
            {
                v = new Rectangle(0, 0, 1920, 1080);
            }
            return v;
        }

        private static Bitmap CaptureVirtualBackdrop(Rectangle virtualBounds)
        {
            var bmp = new Bitmap(
                Math.Max(1, virtualBounds.Width),
                Math.Max(1, virtualBounds.Height),
                PixelFormat.Format24bppRgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(
                        virtualBounds.X,
                        virtualBounds.Y,
                        0,
                        0,
                        virtualBounds.Size,
                        CopyPixelOperation.SourceCopy);
                }
            }
            catch
            {
                try
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(20, 22, 28));
                    }
                }
                catch { }
            }
            return bmp;
        }

        private static string BuildBannerText(string promptTitle)
        {
            string clean = (promptTitle ?? "").Trim();
            if (string.IsNullOrEmpty(clean))
            {
                return "Drag to select region \u00B7 Esc to cancel";
            }
            if (clean.IndexOf("esc", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return clean;
            }
            return clean + " \u00B7 Esc to cancel";
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Win32.SetWindowDisplayAffinity(Handle, Win32.WDA_NONE); } catch { }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            EnsureVirtualDesktopPlacement();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            EnsureVirtualDesktopPlacement();
            try { Win32.SetWindowDisplayAffinity(Handle, Win32.WDA_NONE); } catch { }
            try
            {
                Activate();
                Focus();
                BringToFront();
            }
            catch { }
        }

        private void EnsureVirtualDesktopPlacement()
        {
            Bounds = _virtualBounds;
            try
            {
                Win32.SetWindowPos(
                    Handle,
                    new IntPtr(-1), // HWND_TOPMOST
                    _virtualBounds.X,
                    _virtualBounds.Y,
                    _virtualBounds.Width,
                    _virtualBounds.Height,
                    0);
            }
            catch { }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData & Keys.KeyCode) == Keys.Escape)
            {
                CancelSelection();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                CancelSelection();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                CancelSelection();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                _hintOverride = null;
                _isDragging = true;
                _dragStartLocal = ClampLocalPoint(e.Location);
                _dragCurrentLocal = _dragStartLocal;
                _cursorLocal = _dragStartLocal;
                _hasCursor = true;
                Capture = true;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point local = ClampLocalPoint(e.Location);
            _cursorLocal = local;
            _hasCursor = true;
            if (_isDragging)
            {
                _dragCurrentLocal = local;
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right)
            {
                CancelSelection();
                return;
            }
            if (e.Button == MouseButtons.Left && _isDragging)
            {
                _isDragging = false;
                Capture = false;
                _dragCurrentLocal = ClampLocalPoint(e.Location);
                Rectangle selLocal = NormalizeSelection(_dragStartLocal, _dragCurrentLocal);
                if (selLocal.Width >= MinSelectionPx && selLocal.Height >= MinSelectionPx)
                {
                    SelectedGlobalRegion = new Rectangle(
                        _virtualBounds.X + selLocal.X,
                        _virtualBounds.Y + selLocal.Y,
                        selLocal.Width,
                        selLocal.Height);
                    DialogResult = DialogResult.OK;
                    Close();
                }
                else
                {
                    _hintOverride = "Drag a larger region (min 24 \u00D7 24 px) \u00B7 Esc to cancel";
                    Invalidate();
                }
            }
        }

        private void CancelSelection()
        {
            _isDragging = false;
            Capture = false;
            SelectedGlobalRegion = null;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private Point ClampLocalPoint(Point pt)
        {
            int x = Math.Max(0, Math.Min(Math.Max(0, _virtualBounds.Width - 1), pt.X));
            int y = Math.Max(0, Math.Min(Math.Max(0, _virtualBounds.Height - 1), pt.Y));
            return new Point(x, y);
        }

        private Rectangle GetActiveMonitorLocalRect()
        {
            try
            {
                Point globalPt = _hasCursor
                    ? new Point(_virtualBounds.X + _cursorLocal.X, _virtualBounds.Y + _cursorLocal.Y)
                    : Win32.CursorPosition();
                Screen scr = Screen.FromPoint(globalPt);
                if (scr != null)
                {
                    Rectangle b = scr.Bounds;
                    return new Rectangle(b.X - _virtualBounds.X, b.Y - _virtualBounds.Y, b.Width, b.Height);
                }
            }
            catch { }
            return new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;

            if (_backdrop != null)
            {
                g.DrawImageUnscaled(_backdrop, 0, 0);
            }
            else
            {
                g.Clear(Color.FromArgb(20, 22, 28));
            }

            using (var scrimBrush = new SolidBrush(ScrimColor))
            {
                g.FillRectangle(scrimBrush, 0, 0, Width, Height);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Rectangle selLocal = _isDragging
                ? NormalizeSelection(_dragStartLocal, _dragCurrentLocal)
                : Rectangle.Empty;

            if (_isDragging && selLocal.Width >= 2 && selLocal.Height >= 2)
            {
                DrawSelectionOverlay(g, selLocal);
            }
            else if (_hasCursor)
            {
                DrawIdleCrosshair(g, _cursorLocal);
            }

            DrawInstructionPill(g);
        }

        private void DrawIdleCrosshair(Graphics g, Point pt)
        {
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            using (var pen = new Pen(CrosshairColor, 1f))
            {
                pen.DashStyle = DashStyle.Dot;
                g.DrawLine(pen, pt.X, 0, pt.X, Height);
                g.DrawLine(pen, 0, pt.Y, Width, pt.Y);
            }
            g.SmoothingMode = prev;
        }

        private void DrawSelectionOverlay(Graphics g, Rectangle selLocal)
        {
            // Restore crisp 100% bright live pixels inside the selection rectangle.
            if (_backdrop != null)
            {
                g.DrawImage(_backdrop, selLocal, selLocal, GraphicsUnit.Pixel);
            }

            // Outer Canopy Orange glow + crisp 2px border.
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            Rectangle glowRect = new Rectangle(
                Math.Max(0, selLocal.X - 1),
                Math.Max(0, selLocal.Y - 1),
                selLocal.Width + 2,
                selLocal.Height + 2);
            using (var glowPen = new Pen(CanopyGlow, 4f))
            {
                g.DrawRectangle(glowPen, glowRect);
            }
            using (var borderPen = new Pen(CanopyOrange, 2f))
            {
                g.DrawRectangle(borderPen, selLocal);
            }
            g.SmoothingMode = prev;

            // Corner handles.
            const int handleSize = 8;
            int half = handleSize / 2;
            Point[] corners = new[]
            {
                new Point(selLocal.Left, selLocal.Top),
                new Point(selLocal.Right, selLocal.Top),
                new Point(selLocal.Left, selLocal.Bottom),
                new Point(selLocal.Right, selLocal.Bottom)
            };
            using (var fill = new SolidBrush(Color.White))
            using (var pen = new Pen(CanopyOrange, 1.8f))
            {
                for (int i = 0; i < corners.Length; i++)
                {
                    var hr = new Rectangle(corners[i].X - half, corners[i].Y - half, handleSize, handleSize);
                    g.FillRectangle(fill, hr);
                    g.DrawRectangle(pen, hr);
                }
            }

            // Live dimension badge.
            string badgeText = string.Format(
                "{0} \u00D7 {1} px \u00B7 1:1 crisp capture",
                selLocal.Width,
                selLocal.Height);

            using (var font = new Font("Segoe UI Semibold", 9.2f, FontStyle.Regular))
            {
                SizeF textSize = g.MeasureString(badgeText, font);
                int padX = 10;
                int padY = 5;
                int bw = (int)Math.Ceiling(textSize.Width) + padX * 2;
                int bh = (int)Math.Ceiling(textSize.Height) + padY * 2;

                Rectangle monLocal = GetActiveMonitorLocalRect();
                int bx = selLocal.Right - bw;
                int by = selLocal.Bottom + 10;
                if (by + bh > monLocal.Bottom - 12)
                {
                    by = selLocal.Top - bh - 10;
                }
                if (by < monLocal.Top + 12)
                {
                    by = selLocal.Top + 10;
                }
                if (bx < monLocal.Left + 12)
                {
                    bx = selLocal.Left + 12;
                }
                if (bx + bw > monLocal.Right - 12)
                {
                    bx = monLocal.Right - bw - 12;
                }

                var badgeRect = new RectangleF(bx, by, bw, bh);
                using (GraphicsPath path = CreateRoundedRect(badgeRect, 8f))
                using (var bg = new SolidBrush(BadgeBg))
                using (var border = new Pen(PillBorder, 1.1f))
                using (var textBrush = new SolidBrush(Color.White))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                    g.DrawString(badgeText, font, textBrush, bx + padX, by + padY);
                }
            }
        }

        private void DrawInstructionPill(Graphics g)
        {
            string text = !string.IsNullOrEmpty(_hintOverride) ? _hintOverride : _bannerText;
            Rectangle monLocal = GetActiveMonitorLocalRect();

            using (var font = new Font("Segoe UI Semibold", 10f, FontStyle.Regular))
            {
                SizeF ts = g.MeasureString(text, font);
                int dotSize = 8;
                int gap = 8;
                int padX = 16;
                int padY = 9;
                int pw = (int)Math.Ceiling(ts.Width) + dotSize + gap + padX * 2;
                int ph = (int)Math.Ceiling(ts.Height) + padY * 2;
                int px = monLocal.Left + (monLocal.Width - pw) / 2;
                int py = monLocal.Top + 26;

                var pillRect = new RectangleF(px, py, pw, ph);
                using (GraphicsPath path = CreateRoundedRect(pillRect, ph * 0.5f))
                using (var bg = new SolidBrush(PillBg))
                using (var border = new Pen(PillBorder, 1.25f))
                using (var dotBrush = new SolidBrush(CanopyOrange))
                using (var textBrush = new SolidBrush(Color.White))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                    float dotY = py + (ph - dotSize) * 0.5f;
                    g.FillEllipse(dotBrush, px + padX, dotY, dotSize, dotSize);
                    g.DrawString(text, font, textBrush, px + padX + dotSize + gap, py + padY - 0.5f);
                }
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float rad = Math.Max(1f, Math.Min(radius, Math.Min(r.Width, r.Height) * 0.5f));
            float d = rad * 2f;
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _backdrop != null)
            {
                try { _backdrop.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
