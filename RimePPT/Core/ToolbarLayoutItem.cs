using System;
using System.Collections.Generic;
using System.Linq;

namespace RimePPT.Core;

// Keep command and launcher keys compatible with existing saved layouts.
internal static class ToolbarLayoutItem
{
    internal static string Create(bool group) => (group ? "group:" : "divider:") + Guid.NewGuid().ToString("N");
    internal static bool IsGroup(string key) => key.StartsWith("group:", StringComparison.Ordinal);
    internal static bool IsBoundary(string? key) => key is not null &&
        (IsGroup(key) || key.StartsWith("divider:", StringComparison.Ordinal)) &&
        Guid.TryParseExact(key[(key.IndexOf(':') + 1)..], "N", out _);

    internal static List<string> Normalize(IEnumerable<string> order, List<string> available)
    {
        var remaining = available.ToHashSet();
        var result = new List<string>();
        var seen = new HashSet<string>();
        string? pending = null;
        foreach (string key in order.Concat(available))
        {
            if (!seen.Add(key)) continue;
            if (IsBoundary(key))
            {
                if (result.Count > 0 && (pending is null || IsGroup(key))) pending = key;
                continue;
            }
            if (!remaining.Remove(key)) continue;
            if (pending is not null) result.Add(pending);
            pending = null;
            result.Add(key);
        }
        return result;
    }

    internal static double LeadingSpace(ToolbarLayout layout, double gap) => layout switch
    {
        ToolbarLayout.BottomLeft => 0,
        ToolbarLayout.BottomRight => gap,
        _ => gap / 2
    };

    internal static bool ShowHistory(bool autoHide, bool undo, bool redo, bool canUndo, bool canRedo)
        => !autoHide || (undo && canUndo) || (redo && canRedo);

    internal static bool Valid(IReadOnlyList<string> keys)
    {
        bool previous = true;
        foreach (var key in keys)
        {
            bool boundary = IsBoundary(key);
            if (boundary && previous) return false;
            previous = boundary;
        }
        return keys.Count == 0 || !previous;
    }
}
