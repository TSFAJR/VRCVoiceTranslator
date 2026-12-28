using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using VrcTranslator;

namespace VrcTranslator.Desktop;

internal sealed class DesktopSubtitleWindow : Form
{
    private const string DragPlaceholder = "桌面字幕 · 拖动调整位置（右键可锁定穿透）";
    private const int WsExLayered = 0x00080000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopMost = 0x00000008;
    private const int WsExTransparent = 0x00000020;
    private const int GwlExStyle = -20;
    private const int WmLButtonDown = 0x0201;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmExitSizeMove = 0x0232;
    private const int HtCaption = 2;
    private const int UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopMost = new(-1);

    private readonly Action<int, int> onMoved;
    private readonly Action onLockRequested;
    private readonly Action onResetPositionRequested;
    private readonly Action onDisableRequested;
    private readonly ContextMenuStrip menu = new();

    private DesktopSubtitleSettings currentSettings = new();
    private SubtitleDisplay currentDisplay = SubtitleDisplay.Empty;
    private DesktopSubtitleSettings? renderedSettings;
    private SubtitleDisplay? renderedDisplay;
    private bool renderedPlaceholder;
    private int renderedDpi;
    private bool dragActive;

    public DesktopSubtitleWindow(Action<int, int> onMoved, Action onLockRequested,
        Action onResetPositionRequested, Action onDisableRequested)
    {
        this.onMoved = onMoved;
        this.onLockRequested = onLockRequested;
        this.onResetPositionRequested = onResetPositionRequested;
        this.onDisableRequested = onDisableRequested;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Text = "VRChat 桌面字幕";
        AutoScaleMode = AutoScaleMode.None;

        menu.Items.Add("锁定并开启鼠标穿透", null, (_, _) => this.onLockRequested());
        menu.Items.Add("恢复默认位置", null, (_, _) => this.onResetPositionRequested());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭桌面字幕", null, (_, _) => this.onDisableRequested());
        ContextMenuStrip = menu;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExToolWindow | WsExNoActivate | WsExTopMost;
            if (currentSettings.ClickThrough) cp.ExStyle |= WsExTransparent;
            return cp;
        }
    }

    public void Apply(DesktopSubtitleSettings settings, SubtitleDisplay display)
    {
        bool clickThroughChanged = currentSettings.ClickThrough != settings.ClickThrough;
        currentSettings = settings;
        currentDisplay = display;

        if (!settings.Enabled)
        {
            if (Visible) Hide();
            renderedSettings = null;
            renderedDisplay = null;
            return;
        }

        bool showPlaceholder = display.IsEmpty && !settings.ClickThrough;
        if (display.IsEmpty && !showPlaceholder)
        {
            if (Visible) Hide();
            renderedSettings = settings;
            renderedDisplay = display;
            renderedPlaceholder = false;
            return;
        }

        _ = Handle;
        if (clickThroughChanged) ApplyClickThroughStyle(settings.ClickThrough);

        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        bool needRender = renderedSettings is null ||
            renderedSettings.FontSize != settings.FontSize ||
            renderedSettings.OpacityPercent != settings.OpacityPercent ||
            renderedSettings.Width != settings.Width ||
            renderedPlaceholder != showPlaceholder ||
            renderedDpi != dpi ||
            !(renderedDisplay?.ContentEquals(display) ?? false);

        bool needMove = renderedSettings is null ||
            renderedSettings.X != settings.X ||
            renderedSettings.Y != settings.Y;

        if (needRender)
        {
            var lines = showPlaceholder
                ? new SubtitleDisplay([new(DragPlaceholder, IsMuted: true)])
                : display;
            using var bitmap = Render(lines, settings, dpi);
            var location = ResolveLocation(settings, bitmap.Width, bitmap.Height, preferCurrent: !needMove && Visible);
            PresentLayered(bitmap, location);
            renderedSettings = settings;
            renderedDisplay = display;
            renderedPlaceholder = showPlaceholder;
            renderedDpi = dpi;
        }
        else if (needMove && !dragActive)
        {
            var location = ResolveLocation(settings, Width, Height, preferCurrent: false);
            Location = location;
            renderedSettings = settings;
        }

        if (!Visible)
        {
            Show();
            SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    private Point ResolveLocation(DesktopSubtitleSettings settings, int width, int height, bool preferCurrent)
    {
        if (preferCurrent) return Location;
        if (settings.X is int x && settings.Y is int y)
        {
            var candidate = new Rectangle(x, y, Math.Max(1, width), Math.Max(1, height));
            foreach (var screen in Screen.AllScreens)
            {
                if (screen.WorkingArea.IntersectsWith(candidate))
                    return new Point(x, y);
            }
        }
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        int defaultX = area.Left + (area.Width - width) / 2;
        int defaultY = Math.Max(area.Top + 16, area.Bottom - height - 72);
        return new Point(defaultX, defaultY);
    }

    private void ApplyClickThroughStyle(bool clickThrough)
    {
        if (!IsHandleCreated) return;
        nint exStyle = GetWindowLongPtr(Handle, GwlExStyle);
        nint updated = clickThrough ? (exStyle | WsExTransparent) : (exStyle & ~WsExTransparent);
        if (updated != exStyle) SetWindowLongPtr(Handle, GwlExStyle, updated);
    }

    private static Bitmap Render(SubtitleDisplay display, DesktopSubtitleSettings settings, int dpi)
    {
        float scale = dpi / 96f;
        int width = Math.Clamp((int)Math.Round(settings.Width * scale), 200, 3840);
        int padX = Math.Max(12, (int)Math.Round(20 * scale));
        int padY = Math.Max(8, (int)Math.Round(12 * scale));
        int lineGap = Math.Max(3, (int)Math.Round(5 * scale));
        int textWidth = Math.Max(40, width - padX * 2);

        using var scratch = new Bitmap(1, 1);
        using var measure = Graphics.FromImage(scratch);
        measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            Trimming = StringTrimming.None
        };

        using var baseFont = SystemFonts.MessageBoxFont!;
        using var family = baseFont.FontFamily;
        float primaryPx = settings.FontSize * scale;
        float mutedPx = Math.Max(10f * scale, primaryPx * 0.86f);
        using var primaryFont = new Font(family, primaryPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using var mutedFont = new Font(family, mutedPx, FontStyle.Regular, GraphicsUnit.Pixel);

        var heights = new int[display.Lines.Count];
        int totalTextHeight = 0;
        for (int i = 0; i < display.Lines.Count; i++)
        {
            var line = display.Lines[i];
            var font = line.IsMuted ? mutedFont : primaryFont;
            var size = measure.MeasureString(line.Text, font, textWidth, format);
            heights[i] = Math.Max(1, (int)Math.Ceiling(size.Height));
            totalTextHeight += heights[i];
            if (i > 0) totalTextHeight += lineGap;
        }

        int height = Math.Max(padY * 2 + 12, totalTextHeight + padY * 2);
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var drawing = Graphics.FromImage(bitmap);
        drawing.Clear(Color.Transparent);
        drawing.SmoothingMode = SmoothingMode.AntiAlias;
        drawing.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        int bgAlpha = Math.Clamp((int)Math.Round(218 * settings.OpacityPercent / 100.0), 30, 240);
        int borderAlpha = Math.Clamp((int)Math.Round(48 * settings.OpacityPercent / 100.0), 12, 80);
        float radius = Math.Min(16f * scale, height / 2f);
        using var shape = CreateRoundedRect(new RectangleF(0.5f, 0.5f, width - 1f, height - 1f), radius);
        using var bgBrush = new SolidBrush(Color.FromArgb(bgAlpha, 16, 20, 24));
        using var borderPen = new Pen(Color.FromArgb(borderAlpha, 255, 255, 255), 1f);
        drawing.FillPath(bgBrush, shape);
        drawing.DrawPath(borderPen, shape);

        using var primaryBrush = new SolidBrush(Color.White);
        using var mutedBrush = new SolidBrush(Color.FromArgb(215, 210, 220, 228));
        using var shadowBrush = new SolidBrush(Color.FromArgb(Math.Clamp(bgAlpha + 30, 80, 200), 0, 0, 0));

        float y = padY;
        for (int i = 0; i < display.Lines.Count; i++)
        {
            var line = display.Lines[i];
            var font = line.IsMuted ? mutedFont : primaryFont;
            var brush = line.IsMuted ? mutedBrush : primaryBrush;
            var rect = new RectangleF(padX, y, textWidth, heights[i] + 2);
            var shadowRect = new RectangleF(padX, y + 1f, textWidth, heights[i] + 2);
            drawing.DrawString(line.Text, font, shadowBrush, shadowRect, format);
            drawing.DrawString(line.Text, font, brush, rect, format);
            y += heights[i] + lineGap;
        }
        return bitmap;
    }

    private void PresentLayered(Bitmap bitmap, Point location)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new NativeSize(bitmap.Width, bitmap.Height);
            var sourcePoint = new NativePoint(0, 0);
            var destPoint = new NativePoint(location.X, location.Y);
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(Handle, screenDc, ref destPoint, ref size, memDc, ref sourcePoint, 0, ref blend, UlwAlpha);
            SetBoundsCore(location.X, location.Y, bitmap.Width, bitmap.Height, BoundsSpecified.All);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float diameter = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmLButtonDown && !currentSettings.ClickThrough)
        {
            dragActive = true;
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, HtCaption, 0);
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WmExitSizeMove)
        {
            dragActive = false;
            if (!currentSettings.ClickThrough)
            {
                currentSettings = currentSettings with { X = Left, Y = Top };
                if (renderedSettings is not null)
                    renderedSettings = renderedSettings with { X = Left, Y = Top };
                onMoved(Left, Top);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) menu.Dispose();
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize(int cx, int cy)
    {
        public int Cx = cx;
        public int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref NativePoint pptDst, ref NativeSize psize,
        IntPtr hdcSrc, ref NativePoint pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);
}
