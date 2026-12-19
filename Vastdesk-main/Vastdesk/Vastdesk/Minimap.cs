using System.Drawing.Drawing2D;
using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

/// <summary>Мини-карта. Левая кнопка: перетащить — переместить карту, клик — переехать в это место холста. ПКМ — меню.</summary>
internal sealed class MinimapForm : Form
{
    readonly Engine eng;
    readonly System.Windows.Forms.Timer t = new() { Interval = 90 };
    int lastVersion = -1;

    // преобразование холст → карта (для клика)
    double mapL, mapT, mapSc = 1, mapOx, mapOy;

    // перетаскивание
    bool down, dragged;
    Point downCursor, startLoc;

    public MinimapForm(Engine eng)
    {
        this.eng = eng;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(20, 22, 32);
        Opacity = 0.92;
        Size = new Size(250, 160);
        Cursor = Cursors.SizeAll;

        var saved = eng.Settings;
        var wa = Screen.PrimaryScreen!.WorkingArea;
        var loc = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);
        if (saved.MinimapX is int sx && saved.MinimapY is int sy)
        {
            var rc = new Rectangle(sx, sy, Width, Height);
            if (Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(rc))) loc = new Point(sx, sy);
        }
        Location = loc;

        var menu = new ContextMenuStrip();
        menu.Items.Add("В правый нижний угол", null, (_, _) => { Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16); SavePos(); });
        menu.Items.Add("Закрыть мини-карту", null, (_, _) => Close());
        ContextMenuStrip = menu;
        new ToolTip().SetToolTip(this, "Перетащите, чтобы переместить · клик — перейти в это место");

        t.Tick += (_, _) => { if (eng.Version != lastVersion) { lastVersion = eng.Version; Invalidate(); } };
        t.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= EX_TOOLWINDOW | EX_NOACTIVATE | EX_LAYERED; // принимает мышь, но не отбирает фокус
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
    }

    void SavePos() { eng.Settings.MinimapX = Left; eng.Settings.MinimapY = Top; }

    // ------------------------------------------------------------ Мышь
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        down = true; dragged = false; downCursor = Cursor.Position; startLoc = Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!down) return;
        var p = Cursor.Position;
        int dx = p.X - downCursor.X, dy = p.Y - downCursor.Y;
        if (!dragged && Math.Abs(dx) + Math.Abs(dy) > 4) dragged = true;
        if (!dragged) return;
        var vs = SystemInformation.VirtualScreen;
        Location = new Point(
            Math.Clamp(startLoc.X + dx, vs.Left, vs.Right - Width),
            Math.Clamp(startLoc.Y + dy, vs.Top, vs.Bottom - Height));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!down || e.Button != MouseButtons.Left) return;
        down = false;
        if (dragged) { SavePos(); return; }
        // клик: центрируем камеру на выбранной точке холста
        eng.CenterOnPoint((e.X - mapOx) / mapSc + mapL, (e.Y - mapOy) / mapSc + mapT);
    }

    // ------------------------------------------------------------ Рисование
    static Color ColorFor(string s)
    {
        int h = 17; foreach (char c in s) h = h * 31 + c;
        double hue = (Math.Abs(h) % 360) / 60.0, v = 0.9, sat = 0.55;
        int i = (int)hue; double f = hue - i, p = v * (1 - sat), q = v * (1 - sat * f), u = v * (1 - sat * (1 - f));
        (double r, double g, double b) = i switch { 0 => (v, u, p), 1 => (q, v, p), 2 => (p, v, u), 3 => (p, q, v), 4 => (u, p, v), _ => (v, p, q) };
        return Color.FromArgb((int)(r * 255), (int)(g * 255), (int)(b * 255));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var vp = eng.Viewport;
        double l = vp.Left, tp = vp.Top, r = vp.Right, b = vp.Bottom;
        foreach (var w in eng.Windows)
        {
            if (w.Suspended) continue;
            l = Math.Min(l, w.CX); tp = Math.Min(tp, w.CY);
            r = Math.Max(r, w.CX + w.Width); b = Math.Max(b, w.CY + w.Height);
        }
        double pad = Math.Max(r - l, b - tp) * 0.06;
        l -= pad; tp -= pad; r += pad; b += pad;

        double aw = ClientSize.Width - 12, ah = ClientSize.Height - 28;
        double sc = Math.Min(aw / (r - l), ah / (b - tp));
        double ox = 6 + (aw - (r - l) * sc) / 2, oy = 6 + (ah - (b - tp) * sc) / 2;
        mapL = l; mapT = tp; mapSc = sc; mapOx = ox; mapOy = oy;
        float X(double v) => (float)((v - l) * sc + ox);
        float Y(double v) => (float)((v - tp) * sc + oy);

        for (int i = eng.Windows.Count - 1; i >= 0; i--)
        {
            var w = eng.Windows[i];
            if (w.Suspended) continue;
            var rc = new RectangleF(X(w.CX), Y(w.CY), Math.Max(3f, (float)(w.Width * sc)), Math.Max(3f, (float)(w.Height * sc)));
            var c = ColorFor(w.Exe);
            using var fill = new SolidBrush(Color.FromArgb(w.Pinned ? 190 : 120, c));
            using var pen = new Pen(c, 1);
            g.FillRectangle(fill, rc);
            g.DrawRectangle(pen, rc.X, rc.Y, rc.Width, rc.Height);
        }

        // каждый монитор — отдельная рамка камеры
        var vs = SystemInformation.VirtualScreen;
        using (var vpPen = new Pen(Color.FromArgb(110, 190, 255), 2))
            foreach (var s in Screen.AllScreens)
                g.DrawRectangle(vpPen, X(eng.CamX + s.Bounds.X), Y(eng.CamY + s.Bounds.Y),
                    (float)(s.Bounds.Width * sc), (float)(s.Bounds.Height * sc));

        using var font = new Font("Segoe UI", 7.5f);
        g.DrawString($"x {eng.CamX:0}   y {eng.CamY:0}   окон: {eng.Windows.Count(w => !w.Suspended)}",
            font, Brushes.Gray, 8, ClientSize.Height - 20);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        t.Stop();
        base.OnFormClosed(e);
    }
}
