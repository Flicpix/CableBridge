using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace CableBridge;

/// <summary>Everything the main window needs to render one frame.</summary>
public sealed class UiModel
{
    public BridgeState State { get; set; } = BridgeState.Stopped;
    public string StatusTitle { get; set; } = "Мост остановлен";
    public string StatusDetail { get; set; } = "Нажмите «Подключить мост», чтобы начать";
    public string Device { get; set; } = "—";
    public string Connections { get; set; } = "0";
    public string Hint { get; set; } = "";
    public bool HintIsError { get; set; }
    public bool BridgeRunning { get; set; }
    public bool AutoStart { get; set; }
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool BluetoothEnabled { get; set; }
    public string DownValue { get; set; } = "0 Б";
    public string DownSpeed { get; set; } = "0 КБ/с";
    public string UpValue { get; set; } = "0 Б";
    public string UpSpeed { get; set; } = "0 КБ/с";
}

/// <summary>Owner-drawn main panel (logical design size 500 x 656, scaled by DPI).</summary>
public sealed class MainCanvas : Control
{
    private const float DesignWidth = 500f;
    private const float DesignHeight = 692f;

    private static readonly Color BgTop = Color.FromArgb(11, 18, 32);
    private static readonly Color BgBottom = Color.FromArgb(12, 21, 39);
    private static readonly Color TextMain = Color.FromArgb(241, 245, 249);
    private static readonly Color TextValue = Color.FromArgb(226, 232, 240);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
    private static readonly Color TextDim = Color.FromArgb(100, 116, 139);
    private static readonly Color Accent = Color.FromArgb(56, 189, 248);
    private static readonly Color AccentLight = Color.FromArgb(125, 211, 252);
    private static readonly Color Green = Color.FromArgb(52, 211, 153);
    private static readonly Color Red = Color.FromArgb(248, 113, 113);
    private static readonly Color CardBorder = Color.FromArgb(28, 43, 70);
    private static readonly Color Divider = Color.FromArgb(30, 44, 70);
    private static readonly Color RowText = Color.FromArgb(203, 213, 225);

    private static readonly string[] OptionKeys = { "opt:0", "opt:1", "opt:2", "opt:3" };
    private static readonly string[] OptionLabels =
    {
        "Запускать мост автоматически",
        "Запускать при входе в Windows",
        "Запускать свёрнутым в трей",
        "Bluetooth-режим (без кабеля)",
    };

    private UiModel _model = new();
    private string? _hover;
    private bool _buttonDown;

    public event Action? ButtonClicked;
    public event Action<int>? OptionToggled;
    public event Action<string>? LinkClicked;

    public MainCanvas()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
        TabStop = false;
    }

    public UiModel Model
    {
        get => _model;
        set { _model = value; Invalidate(); }
    }

    private float DpiScale => DeviceDpi / 96f;
    private float S(float v) => v * DpiScale;
    private PointF P(float x, float y) => new(x * DpiScale, y * DpiScale);
    private RectangleF R(float x, float y, float w, float h) => new(x * DpiScale, y * DpiScale, w * DpiScale, h * DpiScale);
    private static RectangleF Offset(RectangleF r, float dx, float dy) => new(r.X + dx, r.Y + dy, r.Width, r.Height);
    private static RectangleF Inset(RectangleF r, float d) => new(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d);

    private Font F(float pt, bool semibold = false)
    {
        return new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", pt * DpiScale, FontStyle.Regular, GraphicsUnit.Point);
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // Fully painted in OnPaint.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int cw = ClientSize.Width;
        int ch = ClientSize.Height;
        if (cw <= 0 || ch <= 0) return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        // ---- background ----
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, cw, ch), BgTop, BgBottom, 90f))
        {
            g.FillRectangle(bg, 0, 0, cw, ch);
        }
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(R(-90, -150, 480, 350));
            using var glow = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(24, 56, 189, 248),
                SurroundColors = new[] { Color.FromArgb(0, 56, 189, 248) },
                CenterPoint = P(130, 20),
            };
            g.FillPath(glow, glowPath);
        }

        DrawHeader(g);
        DrawStatusCard(g);
        DrawStatsCard(g);
        DrawButton(g);
        DrawHint(g);
        DrawOptions(g);
        DrawFooter(g);
    }

    // ------------------------------------------------------------------ header

    private void DrawHeader(Graphics g)
    {
        Glyphs.DrawLogoBadge(g, R(24, 22, 44, 44));

        using var fTitle = F(19.5f, semibold: true);
        DrawText(g, "CableBridge", fTitle, TextMain, R(82, 16, 320, 30));

        using var fSub = F(9f);
        DrawText(g, "Интернет с ПК на телефон: USB и Bluetooth", fSub, TextMuted, R(83, 45, 390, 20));
    }

    // ------------------------------------------------------------ status card

    private void DrawStatusCard(Graphics g)
    {
        Color sc = Glyphs.StateColor(_model.State);
        var card = R(24, 84, 452, 156);
        Glyphs.FillRounded(g, Offset(card, 0, S(4)), S(16), Color.FromArgb(65, 0, 0, 0));
        using (var brush = new LinearGradientBrush(card, Color.FromArgb(20, 33, 56), Color.FromArgb(14, 25, 44), 90f))
        {
            Glyphs.FillRounded(g, card, S(16), brush);
        }
        Color border = _model.State == BridgeState.Stopped ? CardBorder : Color.FromArgb(95, sc);
        Glyphs.DrawRounded(g, card, S(16), border, Math.Max(1f, S(1)));

        // status dot (+ pulse for transitional states)
        var c = P(48, 120);
        bool pulseState = _model.State is BridgeState.WaitingForDevice or BridgeState.Connecting or BridgeState.Starting;
        using (var halo = new SolidBrush(Color.FromArgb(38, sc)))
        {
            g.FillEllipse(halo, c.X - S(12), c.Y - S(12), S(24), S(24));
        }
        if (pulseState)
        {
            float phase = (Environment.TickCount64 % 1300) / 1300f;
            float pr = S(6.5f + phase * 8f);
            using var pen = new Pen(Color.FromArgb((int)(120 * (1f - phase)), sc), Math.Max(1f, S(1.3f)));
            g.DrawEllipse(pen, c.X - pr, c.Y - pr, pr * 2, pr * 2);
        }
        using (var dot = new SolidBrush(sc))
        {
            g.FillEllipse(dot, c.X - S(5.5f), c.Y - S(5.5f), S(11), S(11));
        }

        using var fTitle = F(14.5f, semibold: true);
        DrawText(g, _model.StatusTitle, fTitle, TextMain, R(64, 105, 392, 28));

        using var fDesc = F(9f);
        DrawText(g, _model.StatusDetail, fDesc, TextMuted, R(46, 134, 408, 38),
            flags: 0, trimming: StringTrimming.EllipsisCharacter);

        using (var pen = new Pen(Divider, Math.Max(1f, S(1))))
        {
            g.DrawLine(pen, P(44, 176), P(456, 176));
        }

        using var fLabel = F(8f);
        using var fValue = F(10.5f, semibold: true);
        DrawText(g, "Устройство", fLabel, TextDim, R(46, 186, 200, 16));
        DrawText(g, _model.Device, fValue, TextValue, R(46, 202, 290, 22));
        DrawText(g, "Соединений", fLabel, TextDim, R(300, 186, 156, 16), StringAlignment.Far);
        DrawText(g, _model.Connections, fValue, TextValue, R(300, 202, 156, 22), StringAlignment.Far);
    }

    // ------------------------------------------------------------- stats card

    private void DrawStatsCard(Graphics g)
    {
        var card = R(24, 252, 452, 96);
        Glyphs.FillRounded(g, Offset(card, 0, S(4)), S(16), Color.FromArgb(65, 0, 0, 0));
        using (var brush = new LinearGradientBrush(card, Color.FromArgb(18, 30, 52), Color.FromArgb(14, 25, 44), 90f))
        {
            Glyphs.FillRounded(g, card, S(16), brush);
        }
        Glyphs.DrawRounded(g, card, S(16), CardBorder, Math.Max(1f, S(1)));

        using (var pen = new Pen(Divider, Math.Max(1f, S(1))))
        {
            g.DrawLine(pen, P(250, 270), P(250, 330));
        }

        using var fLabel = F(8.5f, semibold: true);
        using var fValue = F(16.5f, semibold: true);
        using var fSpeed = F(8.5f);

        DrawText(g, "↓  Принято", fLabel, Green, R(44, 267, 196, 18));
        DrawText(g, _model.DownValue, fValue, TextMain, R(44, 286, 196, 30));
        DrawText(g, _model.DownSpeed, fSpeed, TextDim, R(44, 317, 196, 18));

        DrawText(g, "↑  Отправлено", fLabel, Accent, R(270, 267, 186, 18));
        DrawText(g, _model.UpValue, fValue, TextMain, R(270, 286, 186, 30));
        DrawText(g, _model.UpSpeed, fSpeed, TextDim, R(270, 317, 186, 18));
    }

    // ----------------------------------------------------------------- button

    private void DrawButton(Graphics g)
    {
        var btn = R(24, 364, 452, 56);
        bool running = _model.BridgeRunning;
        bool hover = _hover == "button" && !_buttonDown;

        Color c1, c2;
        if (running)
        {
            c1 = _buttonDown ? Color.FromArgb(220, 38, 38) : hover ? Color.FromArgb(248, 113, 113) : Color.FromArgb(239, 68, 68);
            c2 = _buttonDown ? Color.FromArgb(185, 28, 28) : hover ? Color.FromArgb(239, 68, 68) : Color.FromArgb(220, 38, 38);
        }
        else
        {
            c1 = _buttonDown ? Color.FromArgb(2, 132, 199) : hover ? Color.FromArgb(56, 189, 248) : Color.FromArgb(14, 165, 233);
            c2 = _buttonDown ? Color.FromArgb(29, 78, 216) : hover ? Color.FromArgb(59, 130, 246) : Color.FromArgb(37, 99, 235);
        }

        Glyphs.FillRounded(g, Offset(btn, 0, S(4)), S(14), Color.FromArgb(70, 0, 0, 0));
        using (var brush = new LinearGradientBrush(btn, c1, c2, 0f))
        {
            Glyphs.FillRounded(g, btn, S(14), brush);
        }
        Glyphs.DrawRounded(g, btn, S(14), Color.FromArgb(52, 255, 255, 255), Math.Max(1f, S(1)));

        string label = running ? "Остановить мост" : "Подключить мост";
        using var font = F(11.5f, semibold: true);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        SizeF textSize = g.MeasureString(label, font, 1000, sf);
        float icon = S(11f);
        float gap = S(9f);
        float total = icon + gap + textSize.Width;
        float left = btn.X + (btn.Width - total) / 2f;
        float cy = btn.Y + btn.Height / 2f;

        using (var white = new SolidBrush(Color.White))
        {
            if (running)
            {
                Glyphs.FillRounded(g, new RectangleF(left, cy - icon / 2f, icon, icon), S(2.5f), Color.White);
            }
            else
            {
                float h = S(12.5f);
                using var tri = new GraphicsPath();
                tri.AddPolygon(new[]
                {
                    new PointF(left, cy - h / 2f),
                    new PointF(left + h * 0.88f, cy),
                    new PointF(left, cy + h / 2f),
                });
                g.FillPath(white, tri);
            }
            g.DrawString(label, font, white, new RectangleF(left + icon + gap - S(2), btn.Y, textSize.Width + S(10), btn.Height), sf);
        }
    }

    private void DrawHint(Graphics g)
    {
        if (string.IsNullOrEmpty(_model.Hint)) return;
        using var font = F(8.5f);
        DrawText(g, _model.Hint, font, _model.HintIsError ? Red : TextDim, R(16, 430, 468, 20), StringAlignment.Center);
    }

    // ---------------------------------------------------------------- options

    private void DrawOptions(Graphics g)
    {
        var card = R(24, 464, 452, 149);
        Glyphs.FillRounded(g, Offset(card, 0, S(4)), S(16), Color.FromArgb(65, 0, 0, 0));
        using (var brush = new LinearGradientBrush(card, Color.FromArgb(18, 30, 52), Color.FromArgb(14, 25, 44), 90f))
        {
            Glyphs.FillRounded(g, card, S(16), brush);
        }
        Glyphs.DrawRounded(g, card, S(16), CardBorder, Math.Max(1f, S(1)));

        bool[] checks = { _model.AutoStart, _model.StartWithWindows, _model.StartMinimized, _model.BluetoothEnabled };
        using var fOpt = F(9.5f);

        for (int i = 0; i < OptionLabels.Length; i++)
        {
            bool hover = _hover == OptionKeys[i];
            var cb = R(46, 479 + i * 33, 18, 18);

            if (checks[i])
            {
                Glyphs.FillRounded(g, cb, S(5), hover ? Accent : Color.FromArgb(14, 165, 233));
                using var checkPen = new Pen(Color.White, Math.Max(1.6f, S(2.1f)))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round,
                };
                g.DrawLines(checkPen, new[]
                {
                    new PointF(cb.X + cb.Width * 0.23f, cb.Y + cb.Height * 0.52f),
                    new PointF(cb.X + cb.Width * 0.42f, cb.Y + cb.Height * 0.71f),
                    new PointF(cb.X + cb.Width * 0.78f, cb.Y + cb.Height * 0.29f),
                });
            }
            else
            {
                if (hover)
                {
                    Glyphs.FillRounded(g, cb, S(5), Color.FromArgb(30, 41, 59));
                }
                Glyphs.DrawRounded(g, Inset(cb, S(0.5f)), S(5), hover ? AccentLight : Color.FromArgb(71, 85, 105), Math.Max(1.3f, S(1.4f)));
            }

            DrawText(g, OptionLabels[i], fOpt, hover ? TextMain : RowText, R(74, 476 + i * 33, 384, 24));
        }
    }

    // ----------------------------------------------------------------- footer

    private void DrawFooter(Graphics g)
    {
        using var fLink = F(9f, semibold: true);
        using var fPlain = F(9f);
        DrawText(g, "Как подключить?", fLink, _hover == "help" ? AccentLight : Accent, R(24, 625, 170, 24));
        DrawText(g, "Журнал", fPlain, _hover == "log" ? TextMain : TextMuted, R(300, 625, 70, 24), StringAlignment.Far);
        DrawText(g, "Свернуть в трей", fPlain, _hover == "hide" ? TextMain : TextMuted, R(380, 625, 96, 24), StringAlignment.Far);
        using var fVer = F(7.5f);
        DrawText(g, "CableBridge 1.1.0", fVer, Color.FromArgb(71, 85, 105), R(0, 657, 500, 16), StringAlignment.Center);
    }

    // ------------------------------------------------------------- text/draw

    private void DrawText(Graphics g, string text, Font font, Color color, RectangleF rect,
        StringAlignment align = StringAlignment.Near, StringAlignment lineAlign = StringAlignment.Center,
        StringFormatFlags flags = StringFormatFlags.NoWrap, StringTrimming trimming = StringTrimming.EllipsisCharacter)
    {
        using var brush = new SolidBrush(color);
        using var sf = new StringFormat(flags)
        {
            Alignment = align,
            LineAlignment = lineAlign,
            Trimming = trimming,
        };
        g.DrawString(text, font, brush, rect, sf);
    }

    // ----------------------------------------------------------- hit testing

    private string? HitTest(PointF logical)
    {
        if (logical.X < 0 || logical.Y < 0 || logical.X > DesignWidth || logical.Y > DesignHeight) return null;
        if (new RectangleF(24, 364, 452, 56).Contains(logical)) return "button";
        for (int i = 0; i < OptionKeys.Length; i++)
        {
            if (new RectangleF(30, 474 + i * 33, 440, 28).Contains(logical)) return OptionKeys[i];
        }
        if (new RectangleF(16, 619, 180, 32).Contains(logical)) return "help";
        if (new RectangleF(296, 619, 80, 32).Contains(logical)) return "log";
        if (new RectangleF(378, 619, 108, 32).Contains(logical)) return "hide";
        return null;
    }

    private PointF ToLogical(Point p) => new(p.X / DpiScale, p.Y / DpiScale);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string? hit = HitTest(ToLogical(e.Location));
        if (hit != _hover)
        {
            _hover = hit;
            Cursor = hit == null ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null || _buttonDown)
        {
            _hover = null;
            _buttonDown = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && HitTest(ToLogical(e.Location)) == "button")
        {
            _buttonDown = true;
            Capture = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;

        bool wasDown = _buttonDown;
        _buttonDown = false;
        Capture = false;
        string? hit = HitTest(ToLogical(e.Location));
        Invalidate();

        if (hit == null) return;
        if (hit == "button")
        {
            if (wasDown) ButtonClicked?.Invoke();
        }
        else if (hit.StartsWith("opt:", StringComparison.Ordinal))
        {
            if (int.TryParse(hit.AsSpan(4), out int idx)) OptionToggled?.Invoke(idx);
        }
        else
        {
            LinkClicked?.Invoke(hit);
        }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Invalidate();
    }
}
