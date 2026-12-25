using System.Runtime.InteropServices;

namespace CableBridge;

/// <summary>Dark themed dialog for the help and log views.</summary>
public sealed class InfoDialog : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public InfoDialog(string title, string text, bool monospace = false, int width = 560, int height = 540)
    {
        Text = title;
        ClientSize = new Size(width, height);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(15, 23, 42);
        ForeColor = Color.FromArgb(226, 232, 240);
        Font = new Font("Segoe UI", 9.5F);
        AutoScaleMode = AutoScaleMode.Dpi;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(15, 23, 42),
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font(monospace ? "Consolas" : "Segoe UI", monospace ? 9F : 10F),
            ScrollBars = monospace ? ScrollBars.Both : ScrollBars.Vertical,
            WordWrap = !monospace,
            Dock = DockStyle.Fill,
            TabStop = false,
            Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"),
        };

        var ok = new Button
        {
            Text = "Понятно",
            Width = 130,
            Height = 38,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(14, 165, 233),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Font = new Font("Segoe UI Semibold", 9.5F),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
        };
        ok.FlatAppearance.BorderSize = 0;
        ok.FlatAppearance.MouseOverBackColor = Color.FromArgb(56, 189, 248);
        ok.FlatAppearance.MouseDownBackColor = Color.FromArgb(2, 132, 199);
        ok.Click += (_, _) => Close();
        AcceptButton = ok;
        CancelButton = ok;

        var bottom = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = Color.FromArgb(15, 23, 42),
        };
        bottom.Controls.Add(ok);
        bottom.Resize += (_, _) => ok.Location = new Point(bottom.Width - ok.Width - 18, 8);

        var content = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22, 18, 14, 6),
            BackColor = Color.FromArgb(15, 23, 42),
        };
        content.Controls.Add(box);

        Controls.Add(content);
        Controls.Add(bottom);
        Shown += (_, _) => ok.Location = new Point(bottom.Width - ok.Width - 18, 8);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int one = 1;
            DwmSetWindowAttribute(Handle, 20, ref one, sizeof(int));
            DwmSetWindowAttribute(Handle, 19, ref one, sizeof(int));
        }
        catch { }
    }
}
