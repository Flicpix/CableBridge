using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace CableBridge;

/// <summary>Vector drawing helpers shared by the main window and tray icons.</summary>
internal static class Glyphs
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0.01f || r.Width <= 0 || r.Height <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, RectangleF r, float radius, Color color)
    {
        using var path = RoundedRect(r, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    public static void FillRounded(Graphics g, RectangleF r, float radius, Brush brush)
    {
        using var path = RoundedRect(r, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRounded(Graphics g, RectangleF r, float radius, Color color, float width = 1f)
    {
        using var path = RoundedRect(r, radius);
        using var pen = new Pen(color, width);
        g.DrawPath(pen, path);
    }

    public static Color StateColor(BridgeState state) => state switch
    {
        BridgeState.Connected => Color.FromArgb(52, 211, 153),
        BridgeState.Unauthorized => Color.FromArgb(251, 191, 36),
        BridgeState.WaitingForDevice or BridgeState.Starting or BridgeState.Connecting => Color.FromArgb(56, 189, 248),
        BridgeState.Error => Color.FromArgb(248, 113, 113),
        _ => Color.FromArgb(100, 116, 139),
    };

    /// <summary>Draws the two opposing arrows inside the normalized 1024-design area.</summary>
    public static void DrawArrows(Graphics g, RectangleF r, Color top, Color bottom)
    {
        PointF P(float u, float v) => new(r.X + u * r.Width, r.Y + v * r.Height);

        using (var topBrush = new SolidBrush(top))
        using (var topPen = new Pen(top, r.Width * 0.0625f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(topPen, P(0.315f, 0.404f), P(0.60f, 0.404f));
            g.FillPolygon(topBrush, new[] { P(0.582f, 0.285f), P(0.732f, 0.404f), P(0.582f, 0.523f) });
        }
        using (var bottomBrush = new SolidBrush(bottom))
        using (var bottomPen = new Pen(bottom, r.Width * 0.0625f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(bottomPen, P(0.40f, 0.596f), P(0.685f, 0.596f));
            g.FillPolygon(bottomBrush, new[] { P(0.418f, 0.477f), P(0.268f, 0.596f), P(0.418f, 0.715f) });
        }
    }

    /// <summary>Draws the rounded gradient logo badge (header logo, tray icon).</summary>
    public static void DrawLogoBadge(Graphics g, RectangleF r)
    {
        float radius = r.Width * 0.23f;
        using (var path = RoundedRect(r, radius))
        using (var brush = new LinearGradientBrush(
                   new PointF(r.Left, r.Top), new PointF(r.Right, r.Bottom),
                   Color.FromArgb(14, 116, 144), Color.FromArgb(49, 46, 129)))
        {
            g.FillPath(brush, path);
        }

        // subtle ring
        var ring = new RectangleF(r.X + r.Width * 0.17f, r.Y + r.Height * 0.17f, r.Width * 0.66f, r.Height * 0.66f);
        using (var ringPen = new Pen(Color.FromArgb(55, 165, 243, 252), Math.Max(1f, r.Width * 0.045f)))
        {
            g.DrawEllipse(ringPen, ring);
        }

        DrawArrows(g, r, Color.FromArgb(56, 189, 248), Color.FromArgb(52, 211, 153));
    }

    public static Icon CreateTrayIcon(BridgeState state, int size = 32)
    {
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            float m = size * 0.04f;
            DrawLogoBadge(g, new RectangleF(m, m, size - 2 * m, size - 2 * m));

            if (state != BridgeState.Stopped)
            {
                Color dot = StateColor(state);
                float d = size * 0.34f;
                float x = size - d - size * 0.02f;
                float y = size - d - size * 0.02f;
                using var ringBrush = new SolidBrush(Color.FromArgb(11, 18, 32));
                g.FillEllipse(ringBrush, x - size * 0.055f, y - size * 0.055f, d + size * 0.11f, d + size * 0.11f);
                using var dotBrush = new SolidBrush(dot);
                g.FillEllipse(dotBrush, x, y, d, d);
            }
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}
