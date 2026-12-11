using System.Diagnostics;
using System.Text.Json;
using static InfiniteDesktop.Native;

namespace InfiniteDesktop;

internal sealed class ManagedWindow
{
    public IntPtr Handle;
    public string Key = "", Title = "", Exe = "";
    public double CX, CY;              // позиция на бесконечном холсте
    public int Width, Height;
    public int LastX, LastY;           // где окно реально стоит на экране
    public long LastMoveTick;
    public bool Pinned;                // «прибито» к экрану
    public bool Suspended;             // свёрнуто / развёрнуто / скрыто
}

internal sealed class Session
{
    public double CamX { get; set; }
    public double CamY { get; set; }
    public double[]?[] Bookmarks { get; set; } = new double[]?[4];
    public Dictionary<string, double[]> Windows { get; set; } = new();
}

/// <summary>
/// Холст бесконечный, экран — «камера». Экранная позиция окна = позиция на холсте − позиция камеры.
/// </summary>
internal sealed class Engine
{
    const int Limit = 30000; // безопасный предел координат окна в Win32

    static readonly HashSet<string> SkipClasses = new()
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
        "ForegroundStaging", "MultitaskingViewFrame", "ApplicationManager_DesktopShellWindow",
        "Windows.UI.Input.InputSite.WindowClass"
    };

    static readonly string SessionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "InfiniteDesktop", "session.json");

    public readonly List<ManagedWindow> Windows = new();   // порядок Z: верхнее первым
    readonly Dictionary<IntPtr, ManagedWindow> map = new();
    readonly HashSet<string> restoredKeys = new();
    readonly uint ownPid = (uint)Environment.ProcessId;
    readonly long startTick = Environment.TickCount64;
    Session session = new();

    public double CamX, CamY;
    public int Version;                // растёт при любом изменении (для мини-карты)
    public int KX, KY;                 // направление клавиатурной панорамы
    double vx, vy, pendDx, pendDy;
    bool mousePan;
    (double X, double Y)? target;

    public double[]?[] Bookmarks => session.Bookmarks;

    public Engine()
    {
        try
        {
            if (File.Exists(SessionPath))
            {
                var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(SessionPath));
                if (s != null)
                {
                    if (s.Bookmarks == null || s.Bookmarks.Length != 4) s.Bookmarks = new double[]?[4];
                    session = s;
                    CamX = s.CamX; CamY = s.CamY;
                }
            }
        }
        catch { /* битая сессия — начинаем с нуля */ }
    }

    // ---------------------------------------------------------------- Сессия
    public void Save()
    {
        try
        {
            session.CamX = CamX; session.CamY = CamY;
            foreach (var w in Windows)
                session.Windows[w.Key] = new[] { w.CX, w.CY };
            if (session.Windows.Count > 300)
                session.Windows = session.Windows.TakeLast(300).ToDictionary(k => k.Key, v => v.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
            File.WriteAllText(SessionPath, JsonSerializer.Serialize(session));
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
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == ownPid) return false;
        return !SkipClasses.Contains(GetClass(h));
    }

    ManagedWindow Create(IntPtr h)
    {
        GetWindowRect(h, out var r);
        GetWindowThreadProcessId(h, out uint pid);
        string exe;
        try { exe = Process.GetProcessById((int)pid).ProcessName; } catch { exe = "?"; }
        var w = new ManagedWindow
        {
            Handle = h, Exe = exe, Title = GetText(h),
            Width = r.Width, Height = r.Height, LastX = r.Left, LastY = r.Top,
            CX = r.Left + CamX, CY = r.Top + CamY
        };
        w.Key = $"{exe}|{GetClass(h)}|{w.Title}";
        // восстановление позиций прошлой сессии — только в первые секунды после запуска
        if (Environment.TickCount64 - startTick < 8000 &&
            session.Windows.TryGetValue(w.Key, out var p) && p.Length == 2 && restoredKeys.Add(w.Key))
        {
            w.CX = p[0]; w.CY = p[1];
        }
        return w;
    }

    public void Scan()
    {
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

    /// <summary>Подхватывает ручные перемещения/ресайз окон пользователем.</summary>
    public void Sync()
    {
        long now = Environment.TickCount64;
        foreach (var w in Windows)
        {
            w.Suspended = IsIconic(w.Handle) || IsZoomed(w.Handle) || !IsWindowVisible(w.Handle);
            if (w.Suspended || !GetWindowRect(w.Handle, out var r)) continue;
            if (r.Width != w.Width || r.Height != w.Height) { w.Width = r.Width; w.Height = r.Height; Version++; }
            if (now - w.LastMoveTick < 250) continue; // дать асинхронному перемещению завершиться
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

    /// <summary>
    /// Двигает окна одним пакетом (DeferWindowPos). Окна, которые были и остаются вне экрана, не трогаем (culling).
    /// </summary>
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

    // ---------------------------------------------------------------- Камера и физика
    public void BeginPan() { mousePan = true; target = null; vx = vy = 0; pendDx = pendDy = 0; }
    public void AddPan(double dx, double dy) { pendDx += dx; pendDy += dy; }
    public void EndPan() { mousePan = false; }

    public void GoTo(double x, double y) { target = (x, y); vx = vy = 0; }
    public void JumpTo(double x, double y) { target = null; vx = vy = 0; CamX = x; CamY = y; Version++; Apply(); }

    public void CenterOn(ManagedWindow w) => CenterOnPoint(w.CX + w.Width / 2.0, w.CY + w.Height / 2.0);

    public void CenterOnPoint(double cx, double cy)
    {
        var pb = Screen.PrimaryScreen!.Bounds;
        GoTo(cx - (pb.X + pb.Width / 2.0), cy - (pb.Y + pb.Height / 2.0));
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
            double f = Math.Exp(-dt * 3.2); // инерция после «броска»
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

    /// <summary>Спасает «потерянные» окна: те, чей центр вне экрана, каскадом возвращаются в зону видимости.</summary>
    public void Gather()
    {
        var wa = Screen.PrimaryScreen!.WorkingArea;
        int n = 0;
        foreach (var w in Windows)
        {
            if (w.Suspended || w.Pinned) continue;
            double sx = w.CX - CamX, sy = w.CY - CamY;
            double cx = sx + w.Width / 2.0, cy = sy + w.Height / 2.0;
            if (cx >= wa.Left && cx <= wa.Right && cy >= wa.Top && cy <= wa.Bottom) continue;
            int off = (n++ % 10) * 34;
            w.CX = wa.Left + 40 + off + CamX;
            w.CY = wa.Top + 40 + off + CamY;
        }
        Version++;
        Apply();
    }

    /// <summary>Мгновенный прыжок камеры так, чтобы окно оказалось по центру экрана.</summary>
    public void TeleportTo(ManagedWindow w)
    {
        var pb = Screen.PrimaryScreen!.Bounds;
        JumpTo(w.CX + w.Width / 2.0 - (pb.X + pb.Width / 2.0), w.CY + w.Height / 2.0 - (pb.Y + pb.Height / 2.0));
    }

    /// <summary>Если активное окно (например, после Alt+Tab) почти целиком за экраном — плавно подъезжаем к нему.</summary>
    public void EnsureVisible(ManagedWindow w)
    {
        if (w.Pinned || w.Suspended || w.Width <= 0 || w.Height <= 0) return;
        var pb = Screen.PrimaryScreen!.Bounds;
        double l = Math.Max(w.CX - CamX, pb.Left), r = Math.Min(w.CX - CamX + w.Width, pb.Right);
        double t = Math.Max(w.CY - CamY, pb.Top), b = Math.Min(w.CY - CamY + w.Height, pb.Bottom);
        double visible = Math.Max(0, r - l) * Math.Max(0, b - t);
        if (visible < 0.25 * w.Width * w.Height) CenterOn(w);
    }

    public void SaveBookmark(int i) => Bookmarks[i] = new[] { CamX, CamY };

    public void GoBookmark(int i)
    {
        if (Bookmarks[i] is { Length: 2 } b) GoTo(b[0], b[1]);
    }
}
