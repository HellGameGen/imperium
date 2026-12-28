using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Confirmation panel — deliberately a SEPARATE small layered window at
/// bottom-center of the primary screen, not part of the island (spec §4:
/// "Approve pending panel terpisah, bukan dari island"). Same click-through
/// discipline: WS_EX_TRANSPARENT, never focusable, never an automatable
/// target; the physical Approve/Reject gestures are consumed by the
/// WH_MOUSE_LL hook (ConfirmHook) before they can reach the app underneath.
/// Shares OverlayEngine's palette helpers via IslandForm's static painters.
/// </summary>
internal sealed class ConfirmForm : Form
{
    private static readonly Color Bg = Color.FromArgb(255, 0x0B, 0x0C, 0x0E);
    private static readonly Color Divider = Color.FromArgb(255, 0x23, 0x26, 0x2B);
    private static readonly Color Accent = Color.FromArgb(255, 0xD9, 0xA4, 0x41);
    private static readonly Color SafeGreen = Color.FromArgb(255, 0x34, 0xA8, 0x76);
    private static readonly Color DangerRed = Color.FromArgb(255, 0xE0, 0x55, 0x55);
    private static readonly Color Fg = Color.FromArgb(255, 0xF1, 0xF5, 0xF9);
    private static readonly Color Dim = Color.FromArgb(255, 0x94, 0xA3, 0xB8);

    public const int PanelWidth = 640;
    private const int PanelPadding = 18;
    private const int Gap = 8;
    public const int BottomMargin = 54;
    public const int ButtonWidth = 118;
    public const int ButtonHeight = 34;

    private readonly OverlayEngine _owner;
    private int _x, _y;

    // Round 3 memory trim: the confirmation panel is redrawn once per
    // countdown second while visible (and at transitions); each redraw
    // previously allocated a fresh Bitmap + Graphics + Font/StringFormat set.
    // Reuse a cached canvas (resized when layout changes) and cached GDI+
    // fonts/formats so countdown redraws no longer churn native GDI+ handles.
    private Bitmap? _canvas;
    private Graphics? _canvasG;
    private int _canvasW, _canvasH;
    private readonly Font _titleFont = new("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _detailFont = new("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly Font _bodyFont = new("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
    private readonly Font _btnFont = new("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
    private readonly StringFormat _trimFormat = new() { Trimming = StringTrimming.EllipsisCharacter };
    private readonly StringFormat _centeredFormat = new(StringFormatFlags.NoWrap)
    {
        Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center
    };
    private readonly SolidBrush _bgBrush = new(Bg);
    private readonly SolidBrush _fgBrush = new(Fg);
    private readonly SolidBrush _dimBrush = new(Dim);
    private readonly Pen _accentPen = new(Accent, 1.4f);
    private readonly Pen _dividerPen = new(Divider);
    private readonly Pen _dangerPen = new(DangerRed, 1.3f);
    private readonly SolidBrush _approveReadyBrush = new(SafeGreen);
    private readonly SolidBrush _approveWaitBrush = new(Color.FromArgb(255, 0x47, 0x55, 0x69));
    private readonly SolidBrush _rejectFillBrush = new(Color.FromArgb(255, 0x1E, 0x29, 0x3B));
    private Bitmap? _measureBmp;
    private Graphics? _measureG;

    public ConfirmForm(OverlayEngine owner)
    {
        _owner = owner;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Text = "ImperiumConfirm";
        Width = PanelWidth;
        Height = 190;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_LAYERED
                        | NativeMethods.WS_EX_TRANSPARENT
                        | NativeMethods.WS_EX_TOPMOST
                        | NativeMethods.WS_EX_TOOLWINDOW
                        | NativeMethods.WS_EX_NOACTIVATE;
            cp.Style = NativeMethods.WS_POPUP;
            return cp;
        }
    }

    private static Rectangle WorkArea => Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);

    public RectInfo PanelRect() => new() { X = _x, Y = _y, Width = Width, Height = Height };

    /// <summary>Approve/Reject rects in screen coords for the hook.</summary>
    public (RectInfo Approve, RectInfo Reject) Buttons(RectInfo panel)
    {
        int by = panel.Y + panel.Height - PanelPadding - ButtonHeight;
        int approveX = panel.X + panel.Width - PanelPadding - ButtonWidth;
        int rejectX = approveX - Gap - ButtonWidth;
        var approve = new RectInfo { X = approveX, Y = by, Width = ButtonWidth, Height = ButtonHeight };
        var reject = new RectInfo { X = rejectX, Y = by, Width = ButtonWidth, Height = ButtonHeight };
        return (approve, reject);
    }

    public Bitmap Render(OverlayEngine.ConfirmPanel panel, long nowMs, out RectInfo? approveRect, out RectInfo rejectRect)
    {
        var area = WorkArea;
        int w = Math.Min(PanelWidth, area.Width - 2 * PanelPadding);
        int textWidth = w - 2 * PanelPadding;
        // Layout uses screen pixels, so use pixel fonts for both measuring
        // and painting (point fonts can scale again on high-DPI desktops).
        // Fonts/formats are cached per form (Round 3 memory trim).
        if (_measureBmp == null)
        {
            _measureBmp = new Bitmap(1, 1);
            _measureG = Graphics.FromImage(_measureBmp);
        }
        var measure = _measureG!;
        int Measure(string text, Font font) => (int)Math.Ceiling(measure.MeasureString(text, font, textWidth, _trimFormat).Height);
        string detail = string.IsNullOrWhiteSpace(panel.Detail) ? panel.Summary : panel.Detail.Replace(" | ", "\n");
        int titleH = Measure(panel.Title, _titleFont);
        int detailH = Measure(detail, _detailFont);
        int reasonH = Measure(panel.Reason, _bodyFont);
        string expiry = ConfirmCountdown.Describe(ConfirmCountdown.RemainingSeconds(panel.ExpiresAtMs, nowMs));
        int expiryH = Measure(expiry, _bodyFont);
        int fixedH = 2 * PanelPadding + titleH + reasonH + expiryH + 5 * Gap + ButtonHeight;
        int maxH = area.Height - BottomMargin - PanelPadding;
        bool detailFits = detailH <= maxH - fixedH;
        if (!detailFits)
        {
            // Never make an incomplete action description approvable.
            detail = "Rincian aksi tidak muat. Tolak dan bagi aksi menjadi beberapa permintaan.";
            detailH = Measure(detail, _detailFont);
        }
        int h = fixedH + detailH;
        var rect = new RectInfo { X = area.X + (area.Width - w) / 2,
            Y = area.Bottom - BottomMargin - h, Width = w, Height = h };
        _x = rect.X;
        _y = rect.Y;
        var bounds = new Rectangle(rect.X, rect.Y, w, h);
        if (Bounds != bounds) Bounds = bounds;
        var (approve, reject) = Buttons(rect);
        approveRect = detailFits ? approve : null;
        rejectRect = reject;
        if (_canvas == null || _canvasW != w || _canvasH != h)
        {
            _canvasG?.Dispose();
            _canvas?.Dispose();
            _canvas = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            _canvasG = Graphics.FromImage(_canvas);
            _canvasW = w; _canvasH = h;
        }
        var bmp = _canvas;
        var g = _canvasG!;
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        long tick = nowMs;
        bool approveReady = detailFits && tick >= panel.ApproveAtMs;

        float localApproveX = approve.X - rect.X;
        float localRejectX = rejectRect.X - rect.X;
        float by = approve.Y - rect.Y;

        IslandForm.FillRoundedRect(g, _bgBrush, 0, 0, w - 1, h - 1, 14);
        IslandForm.DrawRoundedRect(g, _accentPen, 0, 0, w - 1, h - 1, 14);
        int y = PanelPadding;
        void Line(string text, Font font, Brush brush, int height)
        {
            g.DrawString(text, font, brush, new RectangleF(PanelPadding, y, textWidth, height), _trimFormat);
            y += height + Gap;
        }
        Line(panel.Title, _titleFont, _fgBrush, titleH);
        Line(detail, _detailFont, _fgBrush, detailH);
        Line(panel.Reason, _bodyFont, _dimBrush, reasonH);
        g.DrawLine(_dividerPen, PanelPadding, y, w - PanelPadding, y);
        y += Gap;
        Line(expiry, _bodyFont, _dimBrush, expiryH);

        var ab = approveReady ? _approveReadyBrush : _approveWaitBrush;
        IslandForm.FillRoundedRect(g, ab, localApproveX, by, ButtonWidth, ButtonHeight, 8);
        IslandForm.FillRoundedRect(g, _rejectFillBrush, localRejectX, by, ButtonWidth, ButtonHeight, 8);
        IslandForm.DrawRoundedRect(g, _dangerPen, localRejectX, by, ButtonWidth, ButtonHeight, 8);
        // Expiry countdown (visible, per-second): the panel is repainted
        // whenever the countdown second or the Approve lockout flips while
        // shown, so this counts down live. The approve lockout countdown
        // rides the button label until ready.
        string approveLabel = !detailFits ? "Unavailable" : approveReady ? "Approve"
            : $"Approve ({ConfirmCountdown.ApproveWaitSeconds(panel.ApproveAtMs, tick)}s)";
        g.DrawString(approveLabel, _btnFont, _fgBrush, new RectangleF(localApproveX, by, ButtonWidth, ButtonHeight), _centeredFormat);
        g.DrawString("Reject", _btnFont, _fgBrush, new RectangleF(localRejectX, by, ButtonWidth, ButtonHeight), _centeredFormat);
        return bmp;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _canvasG?.Dispose();
            _canvas?.Dispose();
            _measureG?.Dispose();
            _measureBmp?.Dispose();
            _titleFont.Dispose();
            _detailFont.Dispose();
            _bodyFont.Dispose();
            _btnFont.Dispose();
            _trimFormat.Dispose();
            _centeredFormat.Dispose();
            _bgBrush.Dispose();
            _fgBrush.Dispose();
            _dimBrush.Dispose();
            _accentPen.Dispose();
            _dividerPen.Dispose();
            _dangerPen.Dispose();
            _approveReadyBrush.Dispose();
            _approveWaitBrush.Dispose();
            _rejectFillBrush.Dispose();
        }
        base.Dispose(disposing);
    }

    public void PresentLayeredBitmap(Bitmap bitmap)
    {
        if (IsDisposed || !IsHandleCreated) return;
        nint screenDc = NativeMethods.GetDC(nint.Zero);
        nint memDc = NativeMethods.CreateCompatibleDC(screenDc);
        nint hBitmap = nint.Zero;
        nint oldBitmap = nint.Zero;
        try
        {
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);
            var size = new NativeMethods.SIZE { cx = Width, cy = Height };
            var srcPt = new NativeMethods.POINT { X = 0, Y = 0 };
            var dstPt = new NativeMethods.POINT { X = _x, Y = _y };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };
            NativeMethods.UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, NativeMethods.ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != nint.Zero) NativeMethods.SelectObject(memDc, oldBitmap);
            if (hBitmap != nint.Zero) NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(nint.Zero, screenDc);
        }
    }
}
