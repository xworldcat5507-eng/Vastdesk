using System.Drawing.Drawing2D;
using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

/// <summary>
/// «Отдалённая камера»: живые миниатюры окон на холсте с зумом колесом, перетаскиванием и кликом-телепортом.
/// Приближение до 100% возвращает на реальный холст.
/// </summary>
internal sealed class OverviewForm : Form
{
    static readonly Color Accent = Color.FromArgb(110, 190, 255);
    const double MinScale = 0.02;

    readonly Engine eng;
    readonly Action<ManagedWindow?, double, double> picked;
    readonly bool zoomStart;
    readonly List<ManagedWindow> order = new();                   // верхнее первым
    readonly Dictionary<ManagedWindow, IntPtr> thumbs = new();
    double scale = 0.5, viewCX, viewCY;                           // центр обзора в координатах холста
    ManagedWindow? hover;
    bool ready, panning, moved;
    Point downPt, lastPt;

    public OverviewForm(Engine eng, Action<ManagedWindow?, double, double> picked, bool zoomStart)
    {
        this.eng = eng; this.picked = picked; this.zoomStart = zoomStart;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen!.Bounds;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(16, 18, 26);
        DoubleBuffered = true;
    }

    float SX(double cx) => (float)((cx - viewCX) * scale + ClientSize.Width / 2.0);
    float SY(double cy) => (float)((cy - viewCY) * scale + ClientSize.Height / 2.0);
    RectangleF R(ManagedWindow w) => new(SX(w.CX), SY(w.CY), (float)(w.Width * scale), (float)(w.Height * scale));
    static int C(double v) => (int)Math.Clamp(v, -100000, 100000);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        foreach (var w in eng.Windows) if (!w.Suspended) order.Add(w);
        for (int i = order.Count - 1; i >= 0; i--) // снизу вверх — правильное наложение
            if (DwmRegisterThumbnail(Handle, order[i].Handle, out var th) >= 0) thumbs[order[i]] = th;

        var pb = Screen.PrimaryScreen!.Bounds;
        if (zoomStart) { scale = 0.5; viewCX = eng.CamX + pb.Width / 2.0; viewCY = eng.CamY + pb.Height / 2.0; }
        else Fit();

        UpdateThumbs();
        Activate();
        ready = true;
        Invalidate();
    }

    void Fit()
    {
        var pb = Screen.PrimaryScreen!.Bounds;
        double l = eng.CamX, t = eng.CamY, r = l + pb.Width, b = t + pb.Height;
        foreach (var w in order)
        {
            l = Math.Min(l, w.CX); t = Math.Min(t, w.CY);
            r = Math.Max(r, w.CX + w.Width); b = Math.Max(b, w.CY + w.Height);
        }
        scale = Math.Clamp(Math.Min(ClientSize.Width * 0.88 / (r - l), ClientSize.Height * 0.82 / (b - t)), MinScale, 0.95);
        viewCX = (l + r) / 2; viewCY = (t + b) / 2;
    }

    void UpdateThumbs()
    {
        var client = new RectangleF(0, 0, ClientSize.Width, ClientSize.Height);
        foreach (var (w, th) in thumbs)
        {
            var r = R(w);
            int left = C(r.Left), top = C(r.Top);
            var p = new DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_VISIBLE | DWM_TNP_OPACITY,
                rcDestination = new RECT
                {
                    Left = left, Top = top,
                    Right = Math.Max(left + 2, C(r.Right)), Bottom = Math.Max(top + 2, C(r.Bottom))
                },
                opacity = 255,
                fVisible = r.IntersectsWith(client)
            };
            DwmUpdateThumbnailProperties(th, ref p);
        }
    }

    // ------------------------------------------------------------ Зум
    public void ZoomBy(double f) => ZoomAt(f, ClientSize.Width / 2.0, ClientSize.Height / 2.0);

    void ZoomAt(double f, double mx, double my)
    {
        double cx = (mx - ClientSize.Width / 2.0) / scale + viewCX;
        double cy = (my - ClientSize.Height / 2.0) / scale + viewCY;
        double ns = scale * f;
        if (ns >= 1.0) { Apply(cx, cy); return; } // приблизили до 100% — возвращаемся на реальный холст
        scale = Math.Max(MinScale, ns);
        viewCX = cx - (mx - ClientSize.Width / 2.0) / scale;
        viewCY = cy - (my - ClientSize.Height / 2.0) / scale;
        UpdateThumbs();
        Invalidate();
    }

    void Apply(double cx, double cy)
    {
        picked(null, cx, cy);
        Close();
    }

    // ------------------------------------------------------------ Рисование
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var pb = Screen.PrimaryScreen!.Bounds;
        int W = ClientSize.Width, H = ClientSize.Height;

        double step = 400;
        while (step * scale < 14) step *= 5;
        double cx0 = (0 - W / 2.0) / scale + viewCX, cx1 = (W - W / 2.0) / scale + viewCX;
        double cy0 = (0 - H / 2.0) / scale + viewCY, cy1 = (H - H / 2.0) / scale + viewCY;
        using (var dot = new SolidBrush(Color.FromArgb(55, 255, 255, 255)))
            for (double x = Math.Floor(cx0 / step) * step; x <= cx1; x += step)
                for (double y = Math.Floor(cy0 / step) * step; y <= cy1; y += step)
                    g.FillRectangle(dot, SX(x) - 1, SY(y) - 1, 2.2f, 2.2f);

        using (var axis = new Pen(Color.FromArgb(70, Accent), 1))
        {
            g.DrawLine(axis, SX(0), 0, SX(0), H);
            g.DrawLine(axis, 0, SY(0), W, SY(0));
        }

        var vp = new RectangleF(SX(eng.CamX), SY(eng.CamY), (float)(pb.Width * scale), (float)(pb.Height * scale));
        using (var fill = new SolidBrush(Color.FromArgb(28, Accent))) g.FillRectangle(fill, vp);
        using (var pen = new Pen(Accent, 2)) g.DrawRectangle(pen, vp.X, vp.Y, vp.Width, vp.Height);

        using var font = new Font("Segoe UI", 10, FontStyle.Bold);
        for (int i = 0; i < 4; i++)
        {
            if (eng.Bookmarks[i] is not { Length: 2 } bm) continue;
            float x = SX(bm[0] + pb.Width / 2.0), y = SY(bm[1] + pb.Height / 2.0);
            using var br = new SolidBrush(Color.Gold);
            g.FillPolygon(br, new[] { new PointF(x, y - 9), new PointF(x + 9, y), new PointF(x, y + 9), new PointF(x - 9, y) });
            g.DrawString((i + 1).ToString(), font, Brushes.Black, x - 6, y - 9);
        }

        if (hover != null)
        {
            var r = R(hover);
            r.Inflate(4, 4);
            using var pen = new Pen(Accent, 3);
            g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            using var tf = new Font("Segoe UI", 13);
            var sz = g.MeasureString(hover.Title, tf);
            g.DrawString(hover.Title, tf, Brushes.White, (W - sz.Width) / 2, 14);
        }

        using var small = new Font("Segoe UI", 10);
        g.DrawString($"{scale * 100:0}%", small, Brushes.LightGray, 16, 14);
        const string hint = "Колесо — зум  •  Перетаскивание — двигать  •  Клик по окну — телепорт  •  Enter — камера в центр  •  Home — всё  •  Esc — закрыть";
        var hs = g.MeasureString(hint, small);
        g.DrawString(hint, small, Brushes.Gray, (W - hs.Width) / 2, H - hs.Height - 14);
    }

    // ------------------------------------------------------------ Ввод
    ManagedWindow? HitTest(Point p)
    {
        foreach (var w in order) if (R(w).Contains(p)) return w;
        return null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Middle)
        {
            panning = true; moved = false; downPt = lastPt = e.Location;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panning)
        {
            if (Math.Abs(e.X - downPt.X) + Math.Abs(e.Y - downPt.Y) > 4) moved = true;
            if (moved)
            {
                viewCX -= (e.X - lastPt.X) / scale;
                viewCY -= (e.Y - lastPt.Y) / scale;
                UpdateThumbs();
                Invalidate();
            }
            lastPt = e.Location;
            return;
        }
        var h = HitTest(e.Location);
        if (h != hover) { hover = h; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) { Close(); return; }
        if (!panning) return;
        panning = false;
        if (moved || e.Button != MouseButtons.Left) return;

        var hit = HitTest(e.Location);
        if (hit != null) picked(hit, 0, 0);
        else picked(null, (e.X - ClientSize.Width / 2.0) / scale + viewCX, (e.Y - ClientSize.Height / 2.0) / scale + viewCY);
        Close();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(Math.Pow(1.18, e.Delta / 120.0), e.X, e.Y);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Enter: case Keys.Space: Apply(viewCX, viewCY); return true;
            case Keys.Home: case Keys.D0: Fit(); UpdateThumbs(); Invalidate(); return true;
            case Keys.Oemplus: case Keys.Add: ZoomBy(1.3); return true;
            case Keys.OemMinus: case Keys.Subtract: ZoomBy(1 / 1.3); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (ready) Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        foreach (var t in thumbs.Values) DwmUnregisterThumbnail(t);
        thumbs.Clear();
        base.OnFormClosed(e);
    }
}

/// <summary>Быстрый телепорт: поиск по всем окнам холста, Enter — прыжок к выбранному.</summary>
internal sealed class TeleportForm : Form
{
    readonly Action<ManagedWindow> chosen;
    readonly TextBox box = new();
    readonly ListBox list = new();
    readonly List<ManagedWindow> all;
    List<ManagedWindow> shown = new();
    bool ready;

    public TeleportForm(Engine eng, Action<ManagedWindow> chosen)
    {
        this.chosen = chosen;
        all = eng.Windows.ToList();

        var bg = Color.FromArgb(24, 27, 38);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = bg;
        Padding = new Padding(10);
        Size = new Size(620, 400);
        var wa = Screen.PrimaryScreen!.WorkingArea;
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
        list.ItemHeight = 38;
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
        shown = all.Where(w =>
        {
            var s = (w.Exe + " " + w.Title).ToLowerInvariant();
            return toks.All(t => s.Contains(t));
        }).ToList();

        list.BeginUpdate();
        list.Items.Clear();
        foreach (var w in shown) list.Items.Add(w.Title);
        list.EndUpdate();
        if (shown.Count > 0) list.SelectedIndex = 0;
    }

    void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= shown.Count) return;
        var w = shown[e.Index];
        bool sel = (e.State & DrawItemState.Selected) != 0;
        using (var br = new SolidBrush(sel ? Color.FromArgb(52, 90, 140) : list.BackColor))
            e.Graphics.FillRectangle(br, e.Bounds);

        var r = e.Bounds;
        const TextFormatFlags common = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(e.Graphics, w.Title, list.Font,
            new Rectangle(r.X + 10, r.Y, r.Width - 230, r.Height), Color.White, common);
        TextRenderer.DrawText(e.Graphics, $"{w.Exe}   {w.CX:0}, {w.CY:0}", list.Font,
            new Rectangle(r.Right - 220, r.Y, 210, r.Height), Color.Gray, common | TextFormatFlags.Right);
    }

    void Choose()
    {
        if (list.SelectedIndex < 0 || list.SelectedIndex >= shown.Count) return;
        var w = shown[list.SelectedIndex];
        Close();
        chosen(w);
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
