using System.Diagnostics;
using System.Text;
using static WoWBoxer.Layouts.Win32.NativeMethods;

namespace WoWBoxer.Layouts.Win32;

/// <summary>
/// ElectaBoxer diagnostics: a trace of every WoW window change, to tell whether WoWBoxer or the game moved a window.
/// Two kinds of lines in <c>window-trace.log</c> (next to app.log):
/// <list type="bullet">
/// <item><c>APP</c>: a call WoWBoxer makes on a WoW window (move, resize, un-maximise, style, on top), with the code
/// path that made it.</item>
/// <item><c>SEEN</c>: the window's state after Windows reports a change (position, size, maximised, on top, title bar,
/// foreground). Tagged <c>after-app</c> when WoWBoxer touched that window in the last 700 ms, else <c>GAME/OTHER</c>:
/// the game (or another program) changed it by itself.</item>
/// </list>
/// Read only: the hooks only listen (out of context, nothing injected) and never change a window. Size-capped (2 MB,
/// then the file moves to window-trace.old.log).
/// </summary>
public static unsafe class WindowTrace
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<nint, DateTime> LastApp = [];
    private static readonly Dictionary<nint, string> LastSeen = [];
    private static readonly Dictionary<uint, bool> WowPid = [];
    private static readonly List<nint> Hooks = [];
    private static string? _file;

    public static string? FilePath => _file;

    /// <summary>Starts the trace (call once, on the UI thread: the hooks need its message loop).</summary>
    public static void Start(string folder)
    {
        if (_file is not null || Sandbox.Active) return;
        try
        {
            Directory.CreateDirectory(folder);
            _file = Path.Combine(folder, "window-trace.log");
            Write($"==== trace started {DateTime.Now:yyyy-MM-dd HH:mm:ss}  (APP = WoWBoxer did it, SEEN = state after a change)");
            const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            Hooks.Add(SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, &OnEvent, 0, 0, flags));
            Hooks.Add(SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, &OnEvent, 0, 0, flags));
            Hooks.Add(SetWinEventHook(EVENT_SYSTEM_MINIMIZEEND, EVENT_SYSTEM_MINIMIZEEND, 0, &OnEvent, 0, 0, flags));
            Hooks.RemoveAll(h => h == 0);
        }
        catch
        {
            _file = null;
        }
    }

    /// <summary>Records a call WoWBoxer makes on a window. <paramref name="what"/>: e.g. "move to 0,0 1920x1080".</summary>
    public static void App(nint h, string what)
    {
        if (_file is null) return;
        try
        {
            lock (Gate) LastApp[h] = DateTime.UtcNow;
            Write($"APP   {Id(h)}  {what}  [{Caller()}]");
        }
        catch
        {
            // tracing never breaks placing
        }
    }

    /// <summary>Records what the app is doing (Start, Stop, Re-arrange...), so the window lines have context.</summary>
    public static void Note(string what)
    {
        if (_file is not null) Write($"----- {what}");
    }

    /// <summary>A short "who called" from the stack: the first three methods outside this class and WindowPlacer.</summary>
    private static string Caller()
    {
        var names = new List<string>();
        foreach (var f in new StackTrace(2, false).GetFrames())
        {
            var m = f.GetMethod();
            var type = m?.DeclaringType;
            if (m is null || type is null) continue;
            // compiler-made types (async state machines "<StepAsync>d__5", lambdas "<>c") belong to their outer type
            var owner = type;
            while (owner.Name.StartsWith('<') && owner.DeclaringType is not null) owner = owner.DeclaringType;
            if (owner == typeof(WindowTrace) || owner.Namespace?.StartsWith("System") == true) continue;
            var name = Inner(type.Name) ?? Inner(m.Name) ?? m.Name;
            if (name == "MoveNext") continue;
            var entry = $"{owner.Name}.{name}";
            if (names.Count == 0 || names[^1] != entry) names.Add(entry);
            if (names.Count == 4) break;
        }
        return string.Join(" < ", names);

        static string? Inner(string s)
        {
            int a = s.IndexOf('<'), b = s.IndexOf('>');
            return a >= 0 && b > a + 1 ? s[(a + 1)..b] : null;
        }
    }

    private static string Id(nint h)
    {
        GetWindowThreadProcessId(h, out var pid);
        return $"hwnd {h:X} pid {pid}";
    }

    private static string StateOf(nint h)
    {
        var style = GetWindowLong(h, GWL_STYLE);
        var chrome = (style & WS_POPUP) != 0 ? "popup" : (style & WS_CAPTION) == WS_CAPTION ? "titlebar" : "noframe";
        var flags = new StringBuilder();
        if (IsZoomed(h)) flags.Append(" MAXIMIZED");
        if (IsIconic(h)) flags.Append(" MINIMIZED");
        if (WindowPlacer.IsTopmost(h)) flags.Append(" ON-TOP");
        return $"{WindowFinder.VisibleRectOf(h)} {chrome}{flags}";
    }

    private static bool IsWow(nint h)
    {
        GetWindowThreadProcessId(h, out var pid);
        if (pid == 0) return false;
        lock (Gate)
        {
            if (WowPid.TryGetValue(pid, out var known)) return known;
            var name = ProcessInfo.Name(pid);
            var wow = name.StartsWith("Wow", StringComparison.OrdinalIgnoreCase);
            WowPid[pid] = wow;
            return wow;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static void OnEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (_file is null || hwnd == 0 || idObject != OBJID_WINDOW || !IsWow(hwnd)) return;
            var state = StateOf(hwnd);
            var what = ev == EVENT_SYSTEM_FOREGROUND ? "became the active window" : ev == EVENT_SYSTEM_MINIMIZEEND ? "restored from minimized" : "";
            lock (Gate)
            {
                if (what.Length == 0 && LastSeen.TryGetValue(hwnd, out var last) && last == state) return;   // same as before
                LastSeen[hwnd] = state;
            }
            DateTime at;
            bool byApp;
            lock (Gate) byApp = LastApp.TryGetValue(hwnd, out at) && DateTime.UtcNow - at < TimeSpan.FromMilliseconds(700);
            Write($"SEEN  {Id(hwnd)}  {state}{(what.Length > 0 ? "  " + what : "")}  {(byApp ? "after-app" : "<< GAME/OTHER")}");
        }
        catch
        {
            // never let an exception cross into Windows' callback
        }
    }

    private static void Write(string line)
    {
        var file = _file;
        if (file is null) return;
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length > MaxBytes)
                {
                    var old = Path.Combine(info.DirectoryName!, "window-trace.old.log");
                    File.Delete(old);
                    File.Move(file, old);
                }
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch
            {
                // a locked or full disk never stops the app
            }
        }
    }
}
