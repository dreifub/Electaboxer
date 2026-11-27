using WoWBoxer.Layouts.Core;

namespace WoWBoxer.Layouts.Win32;

/// <summary>"Arrange now": places windows that are already open, one per slot.</summary>
public static class Arranger
{
    /// <param name="windows">Windows in slot order: windows[0] goes to slot 1. Extra windows are left alone.</param>
    /// <returns>True if every window ended up in place.</returns>
    public static Task<bool> ArrangeAsync(SquadPlan plan, IReadOnlyList<WindowInfo> windows, IStatusSink sink, CancellationToken cancel = default) =>
        ArrangeAsync(plan, windows.Take(plan.Slots.Count).Select((w, i) => (w, i)).ToList(), sink, cancel, Math.Max(0, windows.Count - plan.Slots.Count));

    /// <param name="placements">Each window with its slot index (slots may be left out: no window there yet).</param>
    /// <param name="extra">How many open windows have no slot (only reported).</param>
    public static async Task<bool> ArrangeAsync(SquadPlan plan, IReadOnlyList<(WindowInfo Window, int Slot)> placements, IStatusSink sink, CancellationToken cancel = default, int extra = 0)
    {
        placements = placements.Where(p => p.Slot >= 0 && p.Slot < plan.Slots.Count).ToList();
        if (placements.Count == 0)
        {
            sink.Warn("No World of Warcraft windows found. Start the games first (or run Diagnose).");
            return false;
        }
        var n = placements.Count;
        var handles = placements.Select(p => p.Window.Handle).ToList();
        var slots = placements.Select(p => p.Slot).ToList();
        var before = handles.Select(WindowFinder.VisibleRectOf).ToList();
        // Windows already in their slot are not touched at all (no second move, no nudge): Re-arrange with the clients
        // open used to move every window twice and nudge it, and the game answered each move - the windows bounced.
        var moved = new List<int>();
        for (var i = 0; i < n; i++)
        {
            var result = plan.Place(handles[i], slots[i]);
            if (result == PlaceResult.AlreadyThere) continue;
            if (result == PlaceResult.Requested && plan.IsPlaced(handles[i], slots[i]) && before[i] == plan.Slots[slots[i]].Rect) continue;   // only "on top" changed
            moved.Add(i);
            sink.Ok($"Placing {plan.Slots[slots[i]].Slot.Label}  ({placements[i].Window.ProcessName}.exe, was {before[i]})");
        }
        if (moved.Count > 0)
        {
            await Task.Delay(1500, cancel);
            // second pass only where the game resized itself after the first move; a window the game puts back to the
            // same size again is left alone (it keeps its own size: Display Mode, not WoWBoxer, decides then)
            var after = moved.ToDictionary(i => i, i => WindowFinder.VisibleRectOf(handles[i]));
            var again = moved.Where(i => !plan.IsPlaced(handles[i], slots[i])).ToList();
            foreach (var i in again) plan.Place(handles[i], slots[i]);
            if (again.Count > 0) await Task.Delay(1000, cancel);
            foreach (var i in again)
                if (!plan.IsPlaced(handles[i], slots[i]) && WindowFinder.VisibleRectOf(handles[i]) == after[i])
                    sink.Warn($"{plan.Slots[slots[i]].Slot.Label}: the game keeps its own size, so WoWBoxer leaves it there (in WoW set Display Mode = Windowed).");
            if (plan.Profile.Options.ResizeNudge)
            {
                await Task.WhenAll(moved.Where(i => plan.IsPlaced(handles[i], slots[i])).Select(i => plan.NudgeAsync(handles[i], slots[i])));
                await Task.Delay(500, cancel);
            }
        }
        else sink.Ok("Every window is already in its slot.");

        var titled = new HashSet<(nint, int)>();
        var ok = true;
        for (var i = 0; i < n; i++)
        {
            if (plan.IsPlaced(handles[i], slots[i]))
            {
                plan.Retitle(handles[i], slots[i], titled);
                continue;
            }
            if (ok) plan.ExplainNotPlaced(sink, handles[i], slots[i], before[i]);   // explain the first one only
            ok = false;
        }
        if (extra > 0) sink.Warn($"{extra} extra WoW window(s) left as they are.");
        if (ok) sink.Ok("Done.");
        return ok;
    }
}
