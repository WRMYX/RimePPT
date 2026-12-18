using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using RimePPT.Core;
using Windows.Graphics;

namespace RimePPT.Services;

public static class ToolbarEntranceAnimator
{
    private sealed record Motion(Window Window, PointInt32 Start, PointInt32 End, long Started, double Duration = 220, TaskCompletionSource? Completion = null, bool ReverseEntrance = false);
    private static readonly Dictionary<Window, Motion> Motions = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> Observed = new();
    private static void Observe(Window window)
    {
        if (Observed.TryGetValue(window, out _)) return;
        Observed.Add(window, new object());
        window.Closed += (_, _) => Cancel(window);
    }
    private static readonly Dictionary<Window, TaskCompletionSource> Entrances = new();
    internal static Task WaitForEntranceAsync(Window window) => Entrances.TryGetValue(window, out var completion)
        ? completion.Task : Task.CompletedTask;
    // A XAML timer can stall while every toolbar is still outside the monitor.
    // Only queue one move at a time, even if a cold start blocks the UI thread.
    private static bool _framePending;
    private static void RequestFrame(DispatcherQueue dispatcher)
    {
        if (_framePending || Motions.Count == 0) return;
        _framePending = true;
        _ = ScheduleAsync(dispatcher);
    }

    private static async Task ScheduleAsync(DispatcherQueue dispatcher)
    {
        await Task.Delay(16).ConfigureAwait(false);
        dispatcher.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            _framePending = false;
            Frame();
            RequestFrame(dispatcher);
        });
    }

    public static void Start(Window window, ToolbarLayout layout, RectInt32 bounds, PointInt32 end)
    {
        Cancel(window);
        if (!new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled) { window.AppWindow.Move(end); return; }
        Entrances[window] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var size = window.AppWindow.Size;
        var start = layout switch
        {
            ToolbarLayout.LeftRail => new PointInt32(bounds.X - size.Width, end.Y),
            ToolbarLayout.RightRail => new PointInt32(bounds.X + bounds.Width, end.Y),
            _ => new PointInt32(end.X, bounds.Y + bounds.Height)
        };
        if (window.AppWindow.Position.X != start.X || window.AppWindow.Position.Y != start.Y)
            window.AppWindow.Move(start);
        Motions[window] = new(window, start, end, Stopwatch.GetTimestamp(), 300);
        Core.PresentationDiagnostics.Record("入场请求", layout.ToString());
        Observe(window);
        RequestFrame(window.DispatcherQueue);
    }
    public static bool Retarget(Window window, PointInt32 end)
    {
        if (!Motions.TryGetValue(window, out var motion)) return false;
        if (motion.Completion is not null) return true;
        Motions[window] = motion with { End = end }; return true;
    }
    public static void Cancel(Window window)
    {
        FirstMoves.Remove(window);
        if (Entrances.Remove(window, out var entrance)) entrance.TrySetResult();
        if (Motions.Remove(window, out var motion)) motion.Completion?.TrySetResult();
    }
    public static Task ExitAsync(Window window, ToolbarLayout layout, RectInt32 bounds, bool reverseEntrance = false)
    {
        Cancel(window);
        if (!new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return Task.CompletedTask;
        var start = window.AppWindow.Position;
        var end = layout switch
        {
            ToolbarLayout.LeftRail => new PointInt32(bounds.X - window.AppWindow.Size.Width, start.Y),
            ToolbarLayout.RightRail => new PointInt32(bounds.X + bounds.Width, start.Y),
            _ => new PointInt32(start.X, bounds.Y + bounds.Height)
        };
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Motions[window] = new(window, start, end, Stopwatch.GetTimestamp(), reverseEntrance ? 300 : 180, completion, reverseEntrance);
        Observe(window);
        RequestFrame(window.DispatcherQueue);
        return completion.Task;
    }
    private static readonly HashSet<Window> FirstMoves = new();
    private static void Frame()
    {
        foreach (var motion in new List<Motion>(Motions.Values))
        {
            if (!Motions.TryGetValue(motion.Window, out var current) || current != motion) continue;
            try
            {
                double elapsed = Stopwatch.GetElapsedTime(motion.Started).TotalMilliseconds;
                double t = Math.Clamp(elapsed / motion.Duration, 0, 1);
                double eased = motion.ReverseEntrance ? Math.Pow(t, 3) : 1 - Math.Pow(1 - t, 3);
                var next = new PointInt32(
                    (int)Math.Round(motion.Start.X + (motion.End.X - motion.Start.X) * eased),
                    (int)Math.Round(motion.Start.Y + (motion.End.Y - motion.Start.Y) * eased));
                var position = motion.Window.AppWindow.Position;
                if (position.X != next.X || position.Y != next.Y)
                    motion.Window.AppWindow.Move(next);
                if (motion.Completion is null && motion.Window is RimePPT.Windows.ToolbarWindow toolbar)
                {
                    if (FirstMoves.Add(toolbar))
                        Core.PresentationDiagnostics.Record("入场首次调度", $"{toolbar.Layout} {elapsed:F1}ms");
                    if (t >= 1) Core.PresentationDiagnostics.Record("入场到位", $"{toolbar.Layout} {elapsed:F1}ms");
                }
                if (t >= 1) Cancel(motion.Window);
            }
            catch (Exception ex) { Cancel(motion.Window); CrashReporter.Report(ex, "toolbar-animation"); }
        }
    }
}
