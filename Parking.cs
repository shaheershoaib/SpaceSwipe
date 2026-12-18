using System.Text.Json;
using static SpaceSwipe.Native;

namespace SpaceSwipe;

/// <summary>
/// Hides full-screen apps for the Desktop space by moving them just below the screen instead of minimizing.
/// Minimized windows are shrunk by Windows and need ~0.3–0.4 s to redraw when restored; parked windows keep
/// their size and content, so they come back instantly and look exactly right.
/// </summary>
internal sealed class Parking : IDisposable
{
    sealed record Spot(int Left, int Top, string Monitor);

    readonly Dictionary<IntPtr, Spot> parked = new();
    readonly WindowTracker tracker;
    readonly WinEventProc hookProc; // keep the delegate alive
    readonly IntPtr fgHook, minHook;
    IntPtr foreground, foregroundMonitor, minimizing;
    bool foregroundIsShell;
    uint minimizeTime;

    static string StatePath => Path.Combine(Log.Dir, "parked.json");

    public Parking(WindowTracker tracker)
    {
        this.tracker = tracker;
        RecoverFromCrash();
        TrackForeground(RootWindow(GetForegroundWindow()));
        hookProc = OnWinEvent;
        fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        minHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    public bool IsParked(IntPtr h) => parked.ContainsKey(h);

    public string? MonitorOf(IntPtr h) => parked.TryGetValue(h, out var s) ? s.Monitor : null;

    static int ParkY => GetSystemMetrics(SM_YVIRTUALSCREEN) + GetSystemMetrics(SM_CYVIRTUALSCREEN) + 200;

    /// <summary>Move a window just below all monitors, keeping its size, z-order and maximized state.</summary>
    public void Park(IntPtr h, string monitor)
    {
        if (parked.ContainsKey(h) || !GetWindowRect(h, out var r)) return;
        parked[h] = new Spot(r.Left, r.Top, monitor);
        SetWindowPos(h, IntPtr.Zero, ParkX(r, monitor), ParkY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        Save();
    }

    /// <summary>
    /// Where to park horizontally so the window stays nearest its own monitor. With a taskbar on every monitor, Windows
    /// shows a window's button on the monitor nearest to it, and that holds while it's parked. Straight below its spot,
    /// a maximized window hangs 8 px past the monitor's side edges, so it's as near the neighbour as its own monitor;
    /// Windows breaks that tie toward the main monitor and the button left the side monitor's taskbar.
    /// </summary>
    static int ParkX(RECT r, string monitor)
    {
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == monitor);
        if (screen == null) return r.Left;
        var b = screen.Bounds;
        int w = r.Width, y = ParkY;
        const int Gap = 16; // stay clearly away from a neighbour's edge (touching still counts as a tie)
        var candidates = new List<int> { r.Left };
        if (w <= b.Width - 2 * Gap) candidates.Add(Math.Clamp(r.Left, b.Left + Gap, b.Right - Gap - w));
        candidates.Add(b.Right - Gap - w);       // overflow to the left (a monitor at the left edge of the layout)
        candidates.Add(b.Left + Gap);            // overflow to the right (a monitor at the right edge)
        candidates.Add(b.Left + (b.Width - w) / 2);

        foreach (var x in candidates)
        {
            var rc = new RECT { Left = x, Top = y, Right = x + w, Bottom = y + r.Height };
            if (WindowTracker.GetMonitor(MonitorFromRect(ref rc, MONITOR_DEFAULTTONEAREST)).Device == monitor) return x;
        }
        return r.Left; // e.g. a maximized window on a middle monitor: no spot is nearer to it than to both neighbours
    }

    /// <summary>Put a parked window back where it was. Returns false if it wasn't parked.</summary>
    public bool Unpark(IntPtr h)
    {
        if (!parked.Remove(h, out var s)) return false;
        if (IsWindow(h)) SetWindowPos(h, IntPtr.Zero, s.Left, s.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        Save();
        return true;
    }

    public void UnparkAll()
    {
        foreach (var h in parked.Keys.ToList()) Unpark(h);
    }

    /// <summary>Forget windows that no longer exist.</summary>
    public void Prune()
    {
        bool changed = false;
        foreach (var h in parked.Keys.Where(h => !IsWindow(h)).ToList()) { parked.Remove(h); changed = true; }
        if (changed) Save();
    }

    void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;
        var root = RootWindow(hwnd);
        var h = parked.ContainsKey(hwnd) ? hwnd : root;
        if (evt == EVENT_SYSTEM_MINIMIZESTART)
        {
            minimizing = root;
            minimizeTime = time;
            if (Unpark(h)) Log.Write("parked window minimized: unparked");
            return;
        }

        if (root == foreground) return;
        var previous = foreground;
        var previousMonitor = foregroundMonitor;
        bool wasShell = foregroundIsShell;
        bool wasMinimizing = previous == minimizing && unchecked(time - minimizeTime) <= 1500;
        minimizing = IntPtr.Zero;
        TrackForeground(root);
        if (!parked.TryGetValue(h, out var spot) || RootWindow(GetForegroundWindow()) != root) return;

        // Closing or minimizing a desktop window can make Windows choose the parked app next in z-order.
        // Keep that app parked and give focus back to the desktop on the original monitor.
        if (previous != IntPtr.Zero && !wasShell &&
            (wasMinimizing || !IsWindow(previous) || !IsWindowVisible(previous) || IsIconic(previous)))
        {
            string device = previousMonitor == IntPtr.Zero ? spot.Monitor : WindowTracker.GetMonitor(previousMonitor).Device;
            var next = tracker.TopWindowOn(device, candidate => !RunsElevated(candidate));
            SpaceSwitcher.Focus(next != IntPtr.Zero ? next : GetShellWindow());
            Log.Write($"parked window kept off-screen after close/minimize on {device}");
            return;
        }

        Log.Write("parked window activated: unparking");
        Unpark(h);
    }

    static IntPtr RootWindow(IntPtr h)
    {
        var root = h == IntPtr.Zero ? IntPtr.Zero : GetAncestor(h, GA_ROOT);
        return root != IntPtr.Zero ? root : h;
    }

    void TrackForeground(IntPtr root)
    {
        foreground = root;
        foregroundMonitor = root == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(root, MONITOR_DEFAULTTONEAREST);
        foregroundIsShell = root != IntPtr.Zero && WindowTracker.IsShellWindow(root);
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            var list = parked.Select(kv => new long[] { kv.Key.ToInt64(), kv.Value.Left, kv.Value.Top }).ToList();
            File.WriteAllText(StatePath, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { Log.Write("parking state save failed: " + ex.Message); }
    }

    /// <summary>If SpaceSwipe was killed while windows were parked, put them back.</summary>
    static void RecoverFromCrash()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var list = JsonSerializer.Deserialize<List<long[]>>(File.ReadAllText(StatePath)) ?? new();
            int y = ParkY - 100;
            foreach (var e in list)
            {
                var h = new IntPtr(e[0]);
                if (IsWindow(h) && GetWindowRect(h, out var r) && r.Top >= y)
                {
                    SetWindowPos(h, IntPtr.Zero, (int)e[1], (int)e[2], 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    Log.Write($"recovered parked window {h}");
                }
            }
            File.Delete(StatePath);
        }
        catch (Exception ex) { Log.Write("parking recovery failed: " + ex.Message); }
    }

    public void Dispose()
    {
        if (fgHook != IntPtr.Zero) UnhookWinEvent(fgHook);
        if (minHook != IntPtr.Zero) UnhookWinEvent(minHook);
        UnparkAll();
        try { File.Delete(StatePath); } catch { }
    }
}
