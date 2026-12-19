using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "Vastdesk.SingleInstance", out bool first);
        if (!first) return;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayApp());
    }
}

/// <summary>Скрытое окно, принимающее WM_HOTKEY.</summary>
internal sealed class HotkeyWindow : NativeWindow
{
    public event Action<int>? Hotkey;
    public void Create() => CreateHandle(new CreateParams());
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) Hotkey?.Invoke((int)m.WParam);
        base.WndProc(ref m);
    }
}

internal sealed class TrayApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    const int HK_HOME = 1, HK_CENTER = 2, HK_NEXT = 3, HK_PREV = 4, HK_OVERVIEW = 5, HK_MAP = 6,
              HK_PIN = 7, HK_GATHER = 8, HK_QUIT = 9, HK_GO = 10, HK_ZOOMOUT = 14, HK_ZOOMIN = 15,
              HK_TELEPORT = 16, HK_SAVE = 20, HK_SWALLOW = 30, HK_NUDGE = 40;

    readonly Engine engine = new();
    readonly NotifyIcon tray;
    readonly HotkeyWindow hk = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 8 };
    readonly Stopwatch sw = Stopwatch.StartNew();
    readonly HookProc mouseProc;
    readonly List<int> registered = new();
    IntPtr mouseHook;
    MinimapForm? minimap;
    OverviewForm? overview;
    TeleportForm? teleport;
    ManagedWindow? lastForeground, pendingFg;
    double lastTick, lastSync, lastScan, lastFg, fgSince;

    bool panning;
    POINT panLast;
    IntPtr dragWin;
    POINT dragStart;
    int dragX, dragY;

    public TrayApp()
    {
        timeBeginPeriod(1);

        engine.Scan();
        engine.Apply();

        tray = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Vastdesk",
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };
        tray.DoubleClick += (_, _) => ToggleOverview();

        hk.Create();
        hk.Hotkey += OnHotkey;
        int failed = RegisterAll();

        mouseProc = MouseProc;
        mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseProc, GetModuleHandleW(null), 0);

        timer.Tick += OnTick;
        timer.Start();

        if (engine.Settings.MinimapVisible) ToggleMinimap();

        tray.ShowBalloonTip(4000, "Vastdesk",
            "Alt + СКМ — двигать холст, Ctrl+Alt+− — отдалить, Ctrl+Alt+T — телепорт к окну." +
            (failed > 0 ? $"\nНе удалось занять сочетаний: {failed}." : ""), ToolTipIcon.Info);
    }

    // ------------------------------------------------------------ Горячие клавиши
    int RegisterAll()
    {
        int failed = 0;
        void Reg(int id, uint extra, char key, bool noRepeat = true)
        {
            uint mods = MOD_CONTROL | MOD_ALT | extra | (noRepeat ? MOD_NOREPEAT : 0);
            if (RegisterHotKey(hk.Handle, id, mods, key)) registered.Add(id); else failed++;
        }

        Reg(HK_HOME, 0, (char)0x24);
        Reg(HK_CENTER, 0, 'C');
        Reg(HK_NEXT, 0, 'N');
        Reg(HK_PREV, MOD_SHIFT, 'N');
        Reg(HK_OVERVIEW, 0, 'O');
        Reg(HK_MAP, 0, 'M');
        Reg(HK_PIN, 0, 'P');
        Reg(HK_GATHER, 0, 'G');
        Reg(HK_QUIT, 0, 'Q');
        Reg(HK_ZOOMOUT, 0, (char)0xBD, noRepeat: false);
        Reg(HK_ZOOMIN, 0, (char)0xBB, noRepeat: false);
        Reg(HK_TELEPORT, 0, 'T');
        for (int i = 0; i < 4; i++)
        {
            Reg(HK_GO + i, 0, (char)('1' + i));
            Reg(HK_SAVE + i, MOD_SHIFT, (char)('1' + i));
        }
        for (int i = 0; i < 4; i++)
        {
            Reg(HK_SWALLOW + i, 0, (char)(0x25 + i), noRepeat: false);
            Reg(HK_NUDGE + i, MOD_SHIFT, (char)(0x25 + i), noRepeat: false);
        }
        return failed;
    }

    void OnHotkey(int id)
    {
        if (id == HK_OVERVIEW) { ToggleOverview(); return; }
        if (id == HK_QUIT) { ExitApp(); return; }
        if (id == HK_ZOOMOUT) { if (overview == null) ToggleOverview(true); else overview.ZoomBy(1 / 1.35); return; }
        if (id == HK_ZOOMIN) { overview?.ZoomBy(1.35); return; }
        if (overview != null) return;
        if (id == HK_TELEPORT) { OpenTeleport(); return; }

        switch (id)
        {
            case HK_HOME: engine.GoTo(0, 0); break;
            case HK_CENTER: if (engine.Foreground() is { } f) engine.CenterOn(f); break;
            case HK_NEXT: engine.Cycle(1); break;
            case HK_PREV: engine.Cycle(-1); break;
            case HK_MAP: ToggleMinimap(); break;
            case HK_PIN: engine.TogglePin(); break;
            case HK_GATHER: engine.Gather(); break;
            case >= HK_GO and < HK_GO + 4: engine.GoBookmark(id - HK_GO); break;
            case >= HK_SAVE and < HK_SAVE + 4:
                engine.SaveBookmark(id - HK_SAVE);
                tray.ShowBalloonTip(1200, "Закладка", $"Позиция сохранена в слот {id - HK_SAVE + 1}", ToolTipIcon.None);
                break;
            case >= HK_NUDGE and < HK_NUDGE + 4:
            {
                int d = id - HK_NUDGE;
                engine.Nudge(d == 0 ? -20 : d == 2 ? 20 : 0, d == 1 ? -20 : d == 3 ? 20 : 0);
                break;
            }
        }
    }

    // ------------------------------------------------------------ Главный цикл
    void OnTick(object? s, EventArgs e)
    {
        double now = sw.Elapsed.TotalSeconds;
        double dt = Math.Min(now - lastTick, 0.05);
        lastTick = now;
        if (dt <= 0) return;

        if (now - lastScan > 0.5) { engine.Scan(); lastScan = now; }
        if (now - lastSync > 0.12) { engine.Sync(); lastSync = now; }

        // Авто-переход при Alt+Tab. Защита от «прыжков»: фокус должен задержаться на окне,
        // окно не должно быть только что созданным, и камера должна стоять на месте.
        if (now - lastFg > 0.1)
        {
            lastFg = now;
            var fg = engine.Foreground();
            if (fg != lastForeground) { lastForeground = fg; pendingFg = fg; fgSince = now; }
            if (pendingFg != null && now - fgSince > 0.4)
            {
                var f = pendingFg;
                pendingFg = null;
                if (engine.Settings.AutoTeleport && overview == null && teleport == null && !engine.Moving &&
                    f == engine.Foreground() && Environment.TickCount64 - f.Born > 1500)
                    engine.EnsureVisible(f);
            }
        }

        if (overview == null && KeyDown(0x11) && KeyDown(0x12) && !KeyDown(0x10))
        {
            engine.KX = (KeyDown(0x27) ? 1 : 0) - (KeyDown(0x25) ? 1 : 0);
            engine.KY = (KeyDown(0x28) ? 1 : 0) - (KeyDown(0x26) ? 1 : 0);
        }
        else engine.KX = engine.KY = 0;

        engine.Tick(dt);
    }

    // ------------------------------------------------------------ Мышь: Alt+СКМ — холст, Alt+ЛКМ — окно
    IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && overview == null)
        {
            var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool injected = (ms.flags & 1) != 0;
            if (!injected)
            {
                int msg = (int)wParam;
                bool alt = KeyDown(0x12);
                switch (msg)
                {
                    case WM_MBUTTONDOWN when alt:
                        panning = true; panLast = ms.pt; engine.BeginPan();
                        return (IntPtr)1;
                    case WM_MBUTTONUP when panning:
                        panning = false; engine.EndPan();
                        return (IntPtr)1;
                    case WM_LBUTTONDOWN when alt:
                    {
                        var h = GetAncestor(WindowFromPoint(ms.pt), GA_ROOT);
                        if (engine.TryGet(h, out var w) && !w.Suspended && GetWindowRect(h, out var r))
                        {
                            dragWin = h; dragStart = ms.pt; dragX = r.Left; dragY = r.Top;
                            engine.Focus(w);
                            return (IntPtr)1;
                        }
                        break;
                    }
                    case WM_LBUTTONUP when dragWin != IntPtr.Zero:
                        dragWin = IntPtr.Zero;
                        return (IntPtr)1;
                    case WM_MOUSEMOVE:
                        if (panning)
                        {
                            engine.AddPan(panLast.X - ms.pt.X, panLast.Y - ms.pt.Y);
                            panLast = ms.pt;
                        }
                        else if (dragWin != IntPtr.Zero)
                            engine.MoveWindowTo(dragWin, dragX + ms.pt.X - dragStart.X, dragY + ms.pt.Y - dragStart.Y);
                        break;
                }
            }
        }
        return CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    // ------------------------------------------------------------ Окна интерфейса
    void OpenTeleport()
    {
        if (teleport != null) { teleport.Close(); return; }
        teleport = new TeleportForm(engine, w => { engine.TeleportTo(w); engine.Focus(w); });
        teleport.FormClosed += (_, _) => teleport = null;
        teleport.Show();
    }

    void ToggleOverview(bool zoomStart = false)
    {
        if (overview != null) { overview.Close(); return; }
        overview = new OverviewForm(engine, (w, x, y) =>
        {
            if (w != null) { engine.TeleportTo(w); engine.Focus(w); }
            else engine.CenterOnPoint(x, y);
        }, zoomStart);
        overview.FormClosed += (_, _) => overview = null;
        overview.Show();
    }

    void ToggleMinimap()
    {
        if (minimap != null) { minimap.Close(); return; }
        minimap = new MinimapForm(engine);
        minimap.FormClosed += (_, _) => { minimap = null; engine.Settings.MinimapVisible = false; };
        engine.Settings.MinimapVisible = true;
        minimap.Show();
    }

    ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add(new ToolStripMenuItem("Телепорт к окну…", null, (_, _) => OpenTeleport()) { ShortcutKeyDisplayString = "Ctrl+Alt+T" });
        m.Items.Add(new ToolStripMenuItem("Отдалить камеру", null, (_, _) => ToggleOverview(true)) { ShortcutKeyDisplayString = "Ctrl+Alt+−" });
        m.Items.Add(new ToolStripMenuItem("Обзор всего холста", null, (_, _) => ToggleOverview()) { ShortcutKeyDisplayString = "Ctrl+Alt+O" });
        m.Items.Add(new ToolStripMenuItem("Мини-карта", null, (_, _) => ToggleMinimap()) { ShortcutKeyDisplayString = "Ctrl+Alt+M" });
        m.Items.Add(new ToolStripMenuItem("К началу координат", null, (_, _) => engine.GoTo(0, 0)) { ShortcutKeyDisplayString = "Ctrl+Alt+Home" });
        m.Items.Add(new ToolStripMenuItem("Собрать потерянные окна", null, (_, _) => engine.Gather()) { ShortcutKeyDisplayString = "Ctrl+Alt+G" });
        m.Items.Add(new ToolStripSeparator());

        var autoTp = new ToolStripMenuItem("Подъезжать к окну при Alt+Tab") { CheckOnClick = true, Checked = engine.Settings.AutoTeleport };
        autoTp.Click += (_, _) => engine.Settings.AutoTeleport = autoTp.Checked;
        m.Items.Add(autoTp);

        var auto = new ToolStripMenuItem("Запускать с Windows") { CheckOnClick = true };
        auto.Click += (_, _) => SetAutoStart(auto.Checked);
        m.Opening += (_, _) => auto.Checked = GetAutoStart();
        if (!Paths.Portable) m.Items.Add(auto); // в портативной версии ничего не пишем в реестр

        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("Выход (окна вернутся на экран)", null, (_, _) => ExitApp()) { ShortcutKeyDisplayString = "Ctrl+Alt+Q" });
        return m;
    }

    static bool GetAutoStart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("Vastdesk") != null;
    }

    static void SetAutoStart(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (k == null) return;
        if (on) k.SetValue("Vastdesk", $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue("Vastdesk", false);
    }

    /// <summary>Иконка трея — это иконка самого exe (логотип Vastdesk); запасной вариант рисуется кодом.</summary>
    static Icon LoadIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } path && Icon.ExtractAssociatedIcon(path) is { } icon) return icon;
        }
        catch { }
        return MakeIcon();
    }

    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Color.FromArgb(30, 34, 48));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Pen(Color.FromArgb(120, 200, 255), 2);
            g.DrawEllipse(pen, 2, 2, 27, 27);
            g.DrawLine(pen, 16, 5, 16, 27);
            g.DrawLine(pen, 5, 16, 27, 16);
            g.FillEllipse(Brushes.White, 13, 13, 6, 6);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    void ExitApp()
    {
        timer.Stop();
        if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
        foreach (var id in registered) UnregisterHotKey(hk.Handle, id);
        overview?.Close();
        teleport?.Close();
        bool mapVisible = minimap != null;
        minimap?.Close();
        engine.Settings.MinimapVisible = mapVisible;

        engine.Scan();
        engine.Save();
        engine.Gather();
        engine.Apply(sync: true);

        tray.Visible = false;
        tray.Dispose();
        timeEndPeriod(1);
        ExitThread();
    }
}
