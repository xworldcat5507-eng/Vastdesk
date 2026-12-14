using System.Diagnostics;
using System.Text.Json;
using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

/// <summary>Папки данных. Если рядом с exe лежит portable.flag — всё хранится в папке data рядом с программой.</summary>
internal static class Paths
{
    public static readonly bool Portable = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"));

    public static string DataDir => Portable
        ? Path.Combine(AppContext.BaseDirectory, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vastdesk");

    public static string SessionFile => Path.Combine(DataDir, "session.json");
}

internal sealed class ManagedWindow
{
    public IntPtr Handle;
    public string Key = "", Title = "", Exe = "";
    public double CX, CY;              // позиция на бесконечном холсте (по GetWindowRect)
    public int Width, Height;
    public int InsL, InsT, InsR, InsB; // невидимые рамки окна Windows 10/11
    public int LastX, LastY;           // где окно реально стоит на экране
    public long LastMoveTick, Born;
    public bool Pinned;                // «прибито» к экрану
    public bool Suspended;             // свёрнуто / развёрнуто / скрыто / на весь монитор

    /// <summary>Видимый прямоугольник на холсте (без невидимых рамок).</summary>
    public RectangleF Vis => new((float)(CX + InsL), (float)(CY + InsT),
        Math.Max(1, Width - InsL - InsR), Math.Max(1, Height - InsT - InsB));
}

/// <summary>Одно окно или «склеенная» группа окон (Snap-раскладка), которая показывается как единое целое.</summary>
internal sealed class WindowGroup
{
    public List<ManagedWindow> Members = new();
    public RectangleF Box;
    public ManagedWindow Lead = null!;
    public bool IsGroup => Members.Count > 1;
    public string Title => string.Join("  +  ", Members.Select(m => m.Title));
    public string Programs => string.Join(", ", Members.Select(m => m.Exe).Distinct());
}

internal sealed class Session
{
    public double CamX { get; set; }
    public double CamY { get; set; }
    public double[]?[] Bookmarks { get; set; } = new double[]?[4];
    public Dictionary<string, double[]> Windows { get; set; } = new();
    public int? MinimapX { get; set; }
    public int? MinimapY { get; set; }
    public bool MinimapVisible { get; set; } = true;
    public bool AutoTeleport { get; set; } = true;
}

/// <summary>
/// Холст бесконечный, экран — «камера». Экранная позиция окна = позиция на холсте − позиция камеры.
/// Камера охватывает сразу все мониторы (виртуальный экран).
/// </summary>
internal sealed class Engine
{
    const int Limit = 30000;

    static readonly HashSet<string> SkipClasses = new()
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
        "ForegroundStaging", "MultitaskingViewFrame", "ApplicationManager_DesktopShellWindow",
        "Windows.UI.Input.InputSite.WindowClass"
    };

    public readonly List<ManagedWindow> Windows = new();   // порядок Z: верхнее первым
    readonly Dictionary<IntPtr, ManagedWindow> map = new();
    readonly HashSet<string> restoredKeys = new();
    readonly uint ownPid = (uint)Environment.ProcessId;
    readonly long startTick = Environment.TickCount64;
    Session session = new();
    Screen[] screens = Screen.AllScreens;

    public double CamX, CamY;
    public int Version;
    public int KX, KY;
    double vx, vy, pendDx, pendDy;
    bool mousePan;
    (double X, double Y)? target;

    public Session Settings => session;
    public double[]?[] Bookmarks => session.Bookmarks;
    public bool Moving => mousePan || KX != 0 || KY != 0 || target != null || vx != 0 || vy != 0;

    public Engine()
    {
        try
        {
            if (File.Exists(Paths.SessionFile))
            {
                var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(Paths.SessionFile));
                if (s != null)
                {
                    if (s.Bookmarks == null || s.Bookmarks.Length != 4) s.Bookmarks = new double[]?[4];
                    session = s;
                    CamX = s.CamX; CamY = s.CamY;
                }
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- Мониторы
    /// <summary>Рабочая область монитора, на котором сейчас курсор — сюда «телепортируем» окна.</summary>
    public static Rectangle TargetArea() => Screen.FromPoint(Cursor.Position).WorkingArea;

    /// <summary>Область видимости камеры в координатах холста (все мониторы вместе).</summary>
    public RectangleF Viewport
    {
        get
        {
            var vs = SystemInformation.VirtualScreen;
            return new RectangleF((float)(CamX + vs.Left), (float)(CamY + vs.Top), vs.Width, vs.Height);
        }
    }

    bool FullLike(RECT r)
    {
        var rc = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        foreach (var s in screens)
        {
            var b = s.Bounds;
            var i = Rectangle.Intersect(rc, b);
            if (i.Width > 0 && i.Height > 0 && (double)i.Width * i.Height >= 0.97 * b.Width * b.Height) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- Сессия
    public void Save()
    {
        try
        {
            session.CamX = CamX; session.CamY = CamY;
            foreach (var w in Windows) session.Windows[w.Key] = new[] { w.CX, w.CY };
            if (session.Windows.Count > 300)
                session.Windows = session.Windows.TakeLast(300).ToDictionary(k => k.Key, v => v.Value);
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(Paths.SessionFile, JsonSerializer.Serialize(session));
        }
        catch { }
    }

    // ---------------------------------------------------------------- Обнаружение окон
    bool IsCandidate(IntPtr h)
    {
        if (!IsWindowVisible(h) || IsIconic(h) || IsZoomed(h)) return false;
        if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;
        int ex = (int)GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & EX_TOOLWINDOW) != 0 && (ex & EX_APPWINDOW) == 0) return false;
        if ((ex & EX_NOACTIVATE) != 0) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return false;
        if (GetWindowTextLengthW(h) == 0) return false;
        if (!GetWindowRect(h, out var r) || r.Width < 80 || r.Height < 40) return false;
        if (FullLike(r)) return false; // окна «на весь монитор»: просмотрщик фото Telegram, игры, видео — не трогаем
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == ownPid) return false;
        return !SkipClasses.Contains(GetClass(h));
    }

    void UpdateInsets(ManagedWindow w, RECT r)
    {
        if (DwmGetWindowAttribute(w.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT f, 16) == 0)
        {
            w.InsL = Math.Max(0, f.Left - r.Left); w.InsT = Math.Max(0, f.Top - r.Top);
            w.InsR = Math.Max(0, r.Right - f.Right); w.InsB = Math.Max(0, r.Bottom - f.Bottom);
        }
    }

    ManagedWindow Create(IntPtr h)
    {
        GetWindowRect(h, out var r);
        GetWindowThreadProcessId(h, out uint pid);
        string exe;
        try { exe = Process.GetProcessById((int)pid).ProcessName; } catch { exe = "?"; }
        var w = new ManagedWindow
        {
            Handle = h, Exe = exe, Title = GetText(h), Born = Environment.TickCount64,
            Width = r.Width, Height = r.Height, LastX = r.Left, LastY = r.Top,
            CX = r.Left + CamX, CY = r.Top + CamY
        };
        UpdateInsets(w, r);
        w.Key = $"{exe}|{GetClass(h)}|{w.Title}";
        if (Environment.TickCount64 - startTick < 8000 &&
            session.Windows.TryGetValue(w.Key, out var p) && p.Length == 2 && restoredKeys.Add(w.Key))
        {
            w.CX = p[0]; w.CY = p[1];
        }
        return w;
    }

    public void Scan()
    {
        screens = Screen.AllScreens;
        var found = new List<IntPtr>();
        EnumWindows((h, _) => { if (IsCandidate(h)) found.Add(h); return true; }, IntPtr.Zero);

        var ordered = new List<ManagedWindow>(Windows.Count + 4);
        var seen = new HashSet<IntPtr>();
        bool changed = false;
        foreach (var h in found)
        {
            if (!map.TryGetValue(h, out var w)) { w = Create(h); changed = true; }
            ordered.Add(w); seen.Add(h);
        }
        foreach (var w in Windows)
            if (!seen.Contains(w.Handle))
            {
                if (IsWindow(w.Handle)) ordered.Add(w); else changed = true;
            }

        Windows.Clear(); Windows.AddRange(ordered);
        map.Clear();
        foreach (var w in Windows) map[w.Handle] = w;
        if (changed) { Version++; Apply(); }
    }

    public bool TryGet(IntPtr h, out ManagedWindow w) => map.TryGetValue(h, out w!);

    public void Sync()
    {
        long now = Environment.TickCount64;
        foreach (var w in Windows)
        {
            if (!GetWindowRect(w.Handle, out var r)) continue;
            w.Suspended = IsIconic(w.Handle) || IsZoomed(w.Handle) || !IsWindowVisible(w.Handle) || FullLike(r);
            if (w.Suspended) continue;
            if (r.Width != w.Width || r.Height != w.Height)
            {
                w.Width = r.Width; w.Height = r.Height; UpdateInsets(w, r); Version++;
            }
            if (now - w.LastMoveTick < 250) continue;
            if (Math.Abs(r.Left - w.LastX) > 2 || Math.Abs(r.Top - w.LastY) > 2)
            {
                w.LastX = r.Left; w.LastY = r.Top;
                if (!w.Pinned) { w.CX = r.Left + CamX; w.CY = r.Top + CamY; }
                Version++;
            }
        }
    }

    // ---------------------------------------------------------------- Применение камеры
    static bool Hit(int x, int y, int w, int h, Rectangle vs) =>
        x < vs.Right && x + w > vs.Left && y < vs.Bottom && y + h > vs.Top;

    static int Clamp(double v) => (int)Math.Clamp(Math.Round(v), -Limit, Limit);

    public void Apply(bool sync = false)
    {
        var vs = SystemInformation.VirtualScreen;
        long now = Environment.TickCount64;
        var todo = new List<(ManagedWindow W, int X, int Y)>();

        foreach (var w in Windows)
        {
            if (w.Suspended) continue;
            if (w.Pinned) { w.CX = w.LastX + CamX; w.CY = w.LastY + CamY; continue; }
            int tx = Clamp(w.CX - CamX), ty = Clamp(w.CY - CamY);
            if (tx == w.LastX && ty == w.LastY) continue;
            if (!Hit(tx, ty, w.Width, w.Height, vs) && !Hit(w.LastX, w.LastY, w.Width, w.Height, vs)) continue;
            todo.Add((w, tx, ty));
        }
        if (todo.Count == 0) return;

        uint flags = sync ? (MoveFlags & ~SWP_ASYNCWINDOWPOS) : MoveFlags;
        IntPtr hdwp = BeginDeferWindowPos(todo.Count);
        foreach (var (w, x, y) in todo)
        {
            if (hdwp != IntPtr.Zero)
            {
                var next = DeferWindowPos(hdwp, w.Handle, IntPtr.Zero, x, y, 0, 0, flags);
                if (next == IntPtr.Zero) { hdwp = IntPtr.Zero; SetWindowPos(w.Handle, IntPtr.Zero, x, y, 0, 0, flags); }
                else hdwp = next;
            }
            else SetWindowPos(w.Handle, IntPtr.Zero, x, y, 0, 0, flags);
            w.LastX = x; w.LastY = y; w.LastMoveTick = now;
        }
        if (hdwp != IntPtr.Zero) EndDeferWindowPos(hdwp);
        Version++;
    }

    // ---------------------------------------------------------------- Группы окон (Snap)
    static bool Adjacent(RectangleF a, RectangleF b)
    {
        float ox = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        float oy = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return (Math.Abs(ox) <= 12 && oy > 40) || (Math.Abs(oy) <= 12 && ox > 40);
    }

    bool Qualifies(RectangleF box)
    {
        foreach (var s in screens)
        {
            var a = s.WorkingArea;
            if (box.Width <= a.Width + 40 && box.Height <= a.Height + 40 &&
                (box.Width >= a.Width - 24 || box.Height >= a.Height - 24)) return true;
        }
        return false;
    }

    /// <summary>
    /// Окна, плотно прилегающие друг к другу и вместе занимающие экран (Snap-пары, тройки, четвёрки),
    /// считаются одной группой. Остальные окна — группы из одного окна.
    /// </summary>
    public List<WindowGroup> BuildGroups()
    {
        var act = Windows.Where(w => !w.Suspended && !w.Pinned).ToList();
        int n = act.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (Adjacent(act[i].Vis, act[j].Vis)) parent[Find(i)] = Find(j);

        var result = new List<WindowGroup>();
        foreach (var cl in Enumerable.Range(0, n).GroupBy(Find))
        {
            var members = cl.Select(i => act[i]).ToList();
            var box = members[0].Vis;
            foreach (var m in members.Skip(1)) box = RectangleF.Union(box, m.Vis);
            if (members.Count > 1 && Qualifies(box))
            {
                var ord = members.OrderBy(m => Math.Round(m.Vis.Top / 50)).ThenBy(m => m.Vis.Left).ToList();
                result.Add(new WindowGroup
                {
                    Members = ord, Box = box,
                    Lead = members.OrderBy(m => Windows.IndexOf(m)).First()
                });
            }
            else
                foreach (var m in members)
                    result.Add(new WindowGroup { Members = { m }, Box = m.Vis, Lead = m });
        }
        foreach (var w in Windows.Where(w => w.Suspended || w.Pinned))
            result.Add(new WindowGroup { Members = { w }, Box = w.Vis, Lead = w });

        return result.OrderBy(g => Windows.IndexOf(g.Lead)).ToList();
    }

    static double Axis(double boxStart, double boxLen, double areaStart, double areaLen)
    {
        // группа занимает всю область по этой оси — прижимаем к краям, иначе центрируем
        if (boxLen >= areaLen - 24 && boxLen <= areaLen + 40) return boxStart - areaStart;
        return boxStart + boxLen / 2 - (areaStart + areaLen / 2);
    }

    /// <summary>Позиция камеры, при которой окно (или вся его группа) встаёт на монитор с курсором.</summary>
    public (double X, double Y) CameraFor(ManagedWindow w)
    {
        var g = BuildGroups().FirstOrDefault(x => x.Members.Contains(w));
        var box = g?.Box ?? w.Vis;
        var a = TargetArea();
        return (Axis(box.Left, box.Width, a.Left, a.Width), Axis(box.Top, box.Height, a.Top, a.Height));
    }

    // ---------------------------------------------------------------- Камера и физика
    public void BeginPan() { mousePan = true; target = null; vx = vy = 0; pendDx = pendDy = 0; }
    public void AddPan(double dx, double dy) { pendDx += dx; pendDy += dy; }
    public void EndPan() { mousePan = false; }

    public void GoTo(double x, double y) { target = (x, y); vx = vy = 0; }
    public void JumpTo(double x, double y) { target = null; vx = vy = 0; CamX = x; CamY = y; Version++; Apply(); }

    public void CenterOn(ManagedWindow w) { var c = CameraFor(w); GoTo(c.X, c.Y); }
    public void TeleportTo(ManagedWindow w) { var c = CameraFor(w); JumpTo(c.X, c.Y); }

    public void CenterOnPoint(double cx, double cy)
    {
        var a = TargetArea();
        GoTo(cx - (a.Left + a.Width / 2.0), cy - (a.Top + a.Height / 2.0));
    }

    public void Tick(double dt)
    {
        double ox = CamX, oy = CamY;

        if (mousePan)
        {
            if (pendDx != 0 || pendDy != 0)
            {
                CamX += pendDx; CamY += pendDy;
                vx = vx * 0.55 + pendDx / dt * 0.45;
                vy = vy * 0.55 + pendDy / dt * 0.45;
                pendDx = pendDy = 0;
            }
            else { vx *= 0.6; vy *= 0.6; }
        }
        else if (KX != 0 || KY != 0)
        {
            target = null;
            const double accel = 7500, max = 2600;
            vx = Math.Clamp(vx + KX * accel * dt, -max, max);
            vy = Math.Clamp(vy + KY * accel * dt, -max, max);
            double f = Math.Exp(-dt * 4.0);
            vx *= f; vy *= f;
            CamX += vx * dt; CamY += vy * dt;
        }
        else if (target is { } t)
        {
            double k = 1 - Math.Exp(-dt * 9);
            CamX += (t.X - CamX) * k; CamY += (t.Y - CamY) * k;
            if (Math.Abs(t.X - CamX) < 0.4 && Math.Abs(t.Y - CamY) < 0.4) { CamX = t.X; CamY = t.Y; target = null; }
            vx = vy = 0;
        }
        else if (vx != 0 || vy != 0)
        {
            double f = Math.Exp(-dt * 3.2);
            vx *= f; vy *= f;
            if (Math.Abs(vx) < 6 && Math.Abs(vy) < 6) vx = vy = 0;
            CamX += vx * dt; CamY += vy * dt;
        }

        if (CamX != ox || CamY != oy) { Version++; Apply(); }
    }

    // ---------------------------------------------------------------- Действия над окнами
    public void Focus(ManagedWindow w) => ForceForeground(w.Handle);

    public ManagedWindow? Foreground() => map.TryGetValue(GetAncestor(GetForegroundWindow(), GA_ROOT), out var w) ? w : null;

    public void MoveWindowTo(IntPtr h, int x, int y)
    {
        if (!map.TryGetValue(h, out var w)) return;
        SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, MoveFlags);
        w.LastX = x; w.LastY = y; w.LastMoveTick = Environment.TickCount64;
        if (!w.Pinned) { w.CX = x + CamX; w.CY = y + CamY; }
        Version++;
    }

    public void Nudge(int dx, int dy)
    {
        var w = Foreground();
        if (w == null || w.Pinned || w.Suspended) return;
        w.CX += dx; w.CY += dy; Apply();
    }

    public void TogglePin()
    {
        var w = Foreground();
        if (w == null) return;
        w.Pinned = !w.Pinned;
        if (!w.Pinned) { w.CX = w.LastX + CamX; w.CY = w.LastY + CamY; }
        Version++;
    }

    public void Cycle(int dir)
    {
        var list = Windows.Where(w => !w.Suspended).OrderBy(w => Math.Round(w.CY / 400)).ThenBy(w => w.CX).ToList();
        if (list.Count == 0) return;
        var cur = Foreground();
        int i = cur == null ? -1 : list.IndexOf(cur);
        i = ((i + dir) % list.Count + list.Count) % list.Count;
        CenterOn(list[i]); Focus(list[i]);
    }

    /// <summary>Если активное окно (после Alt+Tab) почти целиком вне ВСЕХ мониторов — плавно подъезжаем к нему.</summary>
    public void EnsureVisible(ManagedWindow w)
    {
        if (w.Pinned || w.Suspended || w.Width <= 0 || w.Height <= 0) return;
        var v = w.Vis;
        var rc = new RectangleF((float)(v.X - CamX), (float)(v.Y - CamY), v.Width, v.Height);
        double vis = 0;
        foreach (var s in screens)
        {
            var i = RectangleF.Intersect(rc, s.Bounds);
            if (!i.IsEmpty) vis += i.Width * i.Height;
        }
        if (vis < 0.25 * rc.Width * rc.Height) CenterOn(w);
    }

    /// <summary>Спасает «потерянные» окна: те, чей центр не попадает ни на один монитор, каскадом возвращаются.</summary>
    public void Gather()
    {
        screens = Screen.AllScreens;
        var ta = TargetArea();
        int n = 0;
        foreach (var w in Windows)
        {
            if (w.Suspended || w.Pinned) continue;
            var v = w.Vis;
            int cx = (int)(v.X + v.Width / 2 - CamX), cy = (int)(v.Y + v.Height / 2 - CamY);
            if (screens.Any(s => s.Bounds.Contains(cx, cy))) continue;
            int off = (n++ % 10) * 34;
            w.CX = ta.Left + 40 + off + CamX - w.InsL;
            w.CY = ta.Top + 40 + off + CamY - w.InsT;
        }
        Version++;
        Apply();
    }

    public void SaveBookmark(int i) => Bookmarks[i] = new[] { CamX, CamY };

    public void GoBookmark(int i)
    {
        if (Bookmarks[i] is { Length: 2 } b) GoTo(b[0], b[1]);
    }
}
