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
        using var titleFont = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        using var detailFont = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var bodyFont = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat { Trimming = StringTrimming.EllipsisCharacter };
        using var measureBmp = new Bitmap(1, 1);
        using var measure = Graphics.FromImage(measureBmp);
        int Measure(string text, Font font) => (int)Math.Ceiling(measure.MeasureString(text, font, textWidth, format).Height);
        string detail = string.IsNullOrWhiteSpace(panel.Detail) ? panel.Summary : panel.Detail.Replace(" | ", "\n");
        int titleH = Measure(panel.Title, titleFont);
        int detailH = Measure(detail, detailFont);
        int reasonH = Measure(panel.Reason, bodyFont);
        string expiry = ConfirmCountdown.Describe(ConfirmCountdown.RemainingSeconds(panel.ExpiresAtMs, nowMs));
        int expiryH = Measure(expiry, bodyFont);
        int fixedH = 2 * PanelPadding + titleH + reasonH + expiryH + 5 * Gap + ButtonHeight;
        int maxH = area.Height - BottomMargin - PanelPadding;
        bool detailFits = detailH <= maxH - fixedH;
        if (!detailFits)
        {
            // Never make an incomplete action description approvable.
            detail = "Rincian aksi tidak muat. Tolak dan bagi aksi menjadi beberapa permintaan.";
            detailH = Measure(detail, detailFont);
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
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        long tick = nowMs;
        bool approveReady = detailFits && tick >= panel.ApproveAtMs;

        float localApproveX = approve.X - rect.X;
        float localRejectX = rejectRect.X - rect.X;
        float by = approve.Y - rect.Y;

        using var bg = new SolidBrush(Bg);
        using var border = new Pen(Accent, 1.4f);
        using var divider = new Pen(Divider);
        using var fg = new SolidBrush(Fg);
        using var dim = new SolidBrush(Dim);
        IslandForm.FillRoundedRect(g, bg, 0, 0, w - 1, h - 1, 14);
        IslandForm.DrawRoundedRect(g, border, 0, 0, w - 1, h - 1, 14);
        int y = PanelPadding;
        void Line(string text, Font font, Brush brush, int height)
        {
            g.DrawString(text, font, brush, new RectangleF(PanelPadding, y, textWidth, height), format);
            y += height + Gap;
        }
        Line(panel.Title, titleFont, fg, titleH);
        Line(detail, detailFont, fg, detailH);
        Line(panel.Reason, bodyFont, dim, reasonH);
        g.DrawLine(divider, PanelPadding, y, w - PanelPadding, y);
        y += Gap;
        Line(expiry, bodyFont, dim, expiryH);

        Color approveCol = approveReady ? SafeGreen : Color.FromArgb(255, 0x47, 0x55, 0x69);
        using (var ab = new SolidBrush(approveCol))
        using (var rf = new SolidBrush(Color.FromArgb(255, 0x1E, 0x29, 0x3B)))
        using (var rb = new Pen(DangerRed, 1.3f))
        {
            IslandForm.FillRoundedRect(g, ab, localApproveX, by, ButtonWidth, ButtonHeight, 8);
            IslandForm.FillRoundedRect(g, rf, localRejectX, by, ButtonWidth, ButtonHeight, 8);
            IslandForm.DrawRoundedRect(g, rb, localRejectX, by, ButtonWidth, ButtonHeight, 8);
        }
        // Expiry countdown (visible, per-second): the panel is repainted
        // every tick while shown, so this counts down live. The approve
        // lockout countdown rides the button label until ready.
        using var btnFont = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        string approveLabel = !detailFits ? "Unavailable" : approveReady ? "Approve"
            : $"Approve ({ConfirmCountdown.ApproveWaitSeconds(panel.ApproveAtMs, tick)}s)";
        using var centered = new StringFormat(StringFormatFlags.NoWrap)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center
        };
        g.DrawString(approveLabel, btnFont, fg, new RectangleF(localApproveX, by, ButtonWidth, ButtonHeight), centered);
        g.DrawString("Reject", btnFont, fg, new RectangleF(localRejectX, by, ButtonWidth, ButtonHeight), centered);
        return bmp;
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
