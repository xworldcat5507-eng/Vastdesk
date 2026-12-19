using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

/// <summary>Быстрый телепорт: поиск по всем окнам холста. Snap-группы показываются как одно целое.</summary>
internal sealed class TeleportForm : Form
{
    readonly Action<ManagedWindow> chosen;
    readonly TextBox box = new();
    readonly ListBox list = new();
    readonly List<WindowGroup> all;
    readonly Font small = new("Segoe UI", 9);
    List<WindowGroup> shown = new();
    bool ready;

    public TeleportForm(Engine eng, Action<ManagedWindow> chosen)
    {
        this.chosen = chosen;
        all = eng.BuildGroups();

        var bg = Color.FromArgb(24, 27, 38);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = bg;
        Padding = new Padding(10);
        Size = new Size(660, 460);
        var wa = Engine.TargetArea();
        Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 3);

        box.Dock = DockStyle.Top;
        box.Font = new Font("Segoe UI", 15);
        box.BackColor = Color.FromArgb(36, 40, 56);
        box.ForeColor = Color.White;
        box.BorderStyle = BorderStyle.FixedSingle;
        box.TextChanged += (_, _) => Filter();

        list.Dock = DockStyle.Fill;
        list.BorderStyle = BorderStyle.None;
        list.BackColor = bg;
        list.ForeColor = Color.White;
        list.Font = new Font("Segoe UI", 11);
        list.DrawMode = DrawMode.OwnerDrawFixed;
        list.ItemHeight = 54;
        list.IntegralHeight = false;
        list.DrawItem += DrawItem;
        list.DoubleClick += (_, _) => Choose();

        Controls.Add(list);
        Controls.Add(box);
        Filter();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
    }

    void Filter()
    {
        var toks = box.Text.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        shown = all.Where(g =>
        {
            var s = string.Join(" ", g.Members.Select(m => m.Exe + " " + m.Title)).ToLowerInvariant();
            return toks.All(t => s.Contains(t));
        }).ToList();

        list.BeginUpdate();
        list.Items.Clear();
        foreach (var g in shown) list.Items.Add(g.Title);
        list.EndUpdate();
        if (shown.Count > 0) list.SelectedIndex = 0;
    }

    void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= shown.Count) return;
        var g = shown[e.Index];
        bool sel = (e.State & DrawItemState.Selected) != 0;
        using (var br = new SolidBrush(sel ? Color.FromArgb(52, 90, 140) : list.BackColor))
            e.Graphics.FillRectangle(br, e.Bounds);

        var r = e.Bounds;
        const TextFormatFlags fl = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        string title = g.IsGroup ? "▦  " + g.Title : g.Lead.Title;
        string sub = g.IsGroup
            ? $"Группа из {g.Members.Count} окон  ·  внутри: {g.Programs}"
            : $"{g.Lead.Exe}  ·  {g.Lead.CX:0}, {g.Lead.CY:0}" + (g.Lead.Suspended ? "  ·  свёрнуто" : "");
        TextRenderer.DrawText(e.Graphics, title, list.Font,
            new Rectangle(r.X + 10, r.Y + 3, r.Width - 20, 26), Color.White, fl);
        TextRenderer.DrawText(e.Graphics, sub, small,
            new Rectangle(r.X + 10, r.Y + 28, r.Width - 20, 20), Color.FromArgb(150, 158, 178), fl);
    }

    void Choose()
    {
        if (list.SelectedIndex < 0 || list.SelectedIndex >= shown.Count) return;
        var g = shown[list.SelectedIndex];
        Close();
        chosen(g.Lead);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Enter: Choose(); return true;
            case Keys.Down:
                if (list.Items.Count > 0) list.SelectedIndex = Math.Min(list.SelectedIndex + 1, list.Items.Count - 1);
                return true;
            case Keys.Up:
                if (list.Items.Count > 0) list.SelectedIndex = Math.Max(list.SelectedIndex - 1, 0);
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ForceForeground(Handle);
        box.Focus();
        ready = true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (ready) Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(70, 110, 190, 255), 1);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}
