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
    private static readonly Color Border = Color.FromArgb(255, 0x23, 0x26, 0x2B);
    private static readonly Color Accent = Color.FromArgb(255, 0xD9, 0xA4, 0x41);
    private static readonly Color SafeGreen = Color.FromArgb(255, 0x34, 0xA8, 0x76);
    private static readonly Color DangerRed = Color.FromArgb(255, 0xE0, 0x55, 0x55);
    private static readonly Color Fg = Color.FromArgb(255, 0xF1, 0xF5, 0xF9);
    private static readonly Color Dim = Color.FromArgb(255, 0x94, 0xA3, 0xB8);

    public const int PanelWidth = 520;
    public const int PanelHeight = 150;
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
        Height = PanelHeight;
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

    /// <summary>Panel rect in screen coords (bottom-center of primary).</summary>
    public RectInfo PanelRect()
    {
        var s = Screen.PrimaryScreen?.Bounds;
        int sx = s?.X ?? 0, sy = s?.Y ?? 0, sw = s?.Width ?? 1920, sh = s?.Height ?? 1080;
        int pw = Math.Min(PanelWidth, Math.Max(240, sw - 40));
        int px = sx + (sw - pw) / 2;
        int py = sy + sh - PanelHeight - BottomMargin;
        return new RectInfo { X = px, Y = py, Width = pw, Height = PanelHeight };
    }

    /// <summary>Approve/Reject rects in screen coords for the hook.</summary>
    public (RectInfo Approve, RectInfo Reject) Buttons(RectInfo panel)
    {
        float by = panel.Y + panel.Height - 16 - ButtonHeight;
        int approveX = panel.X + panel.Width - 16 - ButtonWidth;
        int rejectX = approveX - 10 - ButtonWidth;
        var approve = new RectInfo { X = approveX, Y = (int)by, Width = ButtonWidth, Height = ButtonHeight };
        var reject = new RectInfo { X = rejectX, Y = (int)by, Width = ButtonWidth, Height = ButtonHeight };
        return (approve, reject);
    }

    public Bitmap? Render(OverlayEngine.ConfirmPanel panel, long nowMs, out RectInfo approveRect, out RectInfo rejectRect)
    {
        var rect = PanelRect();
        _x = rect.X; _y = rect.Y;
        if (IsHandleCreated)
            Bounds = new Rectangle(rect.X, rect.Y, rect.Width, rect.Height);

        (approveRect, rejectRect) = Buttons(rect);
        int w = rect.Width, h = rect.Height;
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        long tick = nowMs;
        bool approveReady = tick >= panel.ApproveAtMs;
        int remainSec = ConfirmCountdown.RemainingSeconds(panel.ExpiresAtMs, tick);

        float localApproveX = approveRect.X - rect.X;
        float localRejectX = rejectRect.X - rect.X;
        float by = approveRect.Y - rect.Y;

        using var bg = new SolidBrush(Bg);
        using var border = new Pen(Accent, 1.4f);
        using var titleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        using var bodyFont = new Font("Segoe UI", 9.5f);
        using var fg = new SolidBrush(Fg);
        using var dim = new SolidBrush(Dim);
        IslandForm.FillRoundedRect(g, bg, 0, 0, w - 1, h - 1, 14);
        IslandForm.DrawRoundedRect(g, border, 0, 0, w - 1, h - 1, 14);
        g.DrawString(panel.Title, titleFont, fg, 16, 10);
        g.DrawString($"{panel.Summary} — {panel.Detail}", bodyFont, fg, 16, 36);
        g.DrawString(panel.Reason, bodyFont, dim, 16, 56);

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
        using var btnFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        string approveLabel = approveReady ? "Approve" : $"Approve ({ConfirmCountdown.ApproveWaitSeconds(panel.ApproveAtMs, tick)}s)";
        g.DrawString(approveLabel, btnFont, fg, localApproveX + 12, by + 8);
        g.DrawString("Reject", btnFont, fg, localRejectX + 12, by + 8);
        g.DrawString(ConfirmCountdown.Describe(remainSec), bodyFont, dim, 16, by + 6);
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
