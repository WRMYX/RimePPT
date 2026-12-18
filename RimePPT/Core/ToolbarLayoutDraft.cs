using System;
using System.Collections.Generic;
using System.Linq;

namespace RimePPT.Core;

// Only layout keys and link flags belong to an editing session. Launcher records stay live.
internal sealed class ToolbarLayoutDraft
{
    private readonly Dictionary<ToolbarLayout, List<string>> _items;
    private bool _rails, _corners;
    internal static readonly ToolbarLayout[] Positions = Enum.GetValues<ToolbarLayout>();
    internal ToolbarLayoutDraft(AppSettings settings)
    {
        _items = Positions.ToDictionary(x => x, x => settings.GetToolbarItemOrder(x).ToList());
        _rails = settings.SyncSideToolbars;
        _corners = settings.SyncBottomSideToolbars;
    }
    private ToolbarLayoutDraft(ToolbarLayoutDraft other)
    {
        _items = other._items.ToDictionary(x => x.Key, x => x.Value.ToList());
        _rails = other._rails;
        _corners = other._corners;
    }
    internal ToolbarLayoutDraft Copy() => new(this);
    internal IReadOnlyList<string> this[ToolbarLayout layout] => _items[layout];
    internal bool Linked(ToolbarLayout layout) => layout switch
    {
        ToolbarLayout.LeftRail or ToolbarLayout.RightRail => _rails,
        ToolbarLayout.BottomLeft or ToolbarLayout.BottomRight => _corners,
        _ => false
    };
    internal bool SameAs(ToolbarLayoutDraft other) => _rails == other._rails && _corners == other._corners &&
        Positions.All(x => this[x].SequenceEqual(other[x]));
    internal bool SamePair(ToolbarLayout layout)
    {
        static string Kind(string key) => ToolbarLayoutItem.IsBoundary(key) ? key.Split(':')[0] : key;
        return AppSettings.Peer(layout) is { } peer && this[layout].Select(Kind).SequenceEqual(this[peer].Select(Kind));
    }
    private void Put(ToolbarLayout layout, List<string> order)
    {
        _items[layout] = order;
        if (Linked(layout) && AppSettings.Peer(layout) is { } peer) _items[peer] = new(order);
    }
    internal void Link(ToolbarLayout source, bool enabled)
    {
        if (AppSettings.Peer(source) == null) return;
        if (source is ToolbarLayout.LeftRail or ToolbarLayout.RightRail) _rails = enabled;
        else _corners = enabled;
        if (enabled) Put(source, _items[source]);
    }
    internal void Reset(ToolbarLayout? layout)
    {
        foreach (var position in Positions)
        {
            if (layout.HasValue && layout != position) continue;
            if (!layout.HasValue && Linked(position) && (position is ToolbarLayout.RightRail or ToolbarLayout.BottomRight)) continue;
            Put(position, ToolbarConfiguration.Defaults(position).Select(AppSettings.CommandKey).ToList());
        }
    }
    private static List<string> Trim(List<string> remaining) =>
        ToolbarLayoutItem.Normalize(remaining, remaining.Where(x => !ToolbarLayoutItem.IsBoundary(x)).ToList());
    internal void Remove(ToolbarLayout source, IReadOnlyCollection<string> keys) =>
        Put(source, Trim(this[source].Where(key => !keys.Contains(key)).ToList()));

    internal static bool Available(ToolbarLayout target, string key)
    {
        if (ToolbarLayoutItem.IsBoundary(key) || key.StartsWith("launcher:", StringComparison.Ordinal)) return true;
        return ToolbarConfiguration.Commands.Any(x => AppSettings.CommandKey(x.Command) == key &&
            ToolbarConfiguration.IsAvailable(target, x.Command) &&
            !(x.Command == ToolbarCommand.Pages && target is ToolbarLayout.LeftRail or ToolbarLayout.RightRail));
    }

    // Slot is the gap in the original target, before removing any selected items.
    internal bool Transfer(ToolbarLayout? source, IReadOnlyList<string> selection, ToolbarLayout target, int slot, bool copy)
    {
        if (selection.Count == 0 || slot < 0 || slot > this[target].Count) return false;
        bool local = source == target || (source.HasValue && Linked(target) && source == AppSettings.Peer(target));
        var keys = source.HasValue ? this[source.Value].Where(selection.Contains).ToList() : selection.ToList();
        if (keys.Count != selection.Count || keys.Any(k => !Available(target, k) && !local)) return false;
        var result = this[target].ToList();
        if (local && !copy)
        {
            slot -= result.Take(slot).Count(keys.Contains);
            result.RemoveAll(keys.Contains);
        }
        if (copy || !source.HasValue)
            keys = keys.Select(k => ToolbarLayoutItem.IsBoundary(k) ? ToolbarLayoutItem.Create(ToolbarLayoutItem.IsGroup(k)) : k).ToList();
        if (keys.Any(result.Contains)) return false;
        result.InsertRange(slot, keys);
        if (!ToolbarLayoutItem.Valid(result)) return false;
        if (!local && !copy && source.HasValue) Remove(source.Value, selection);
        Put(target, result);
        return true;
    }

    internal void Apply(AppSettings settings)
    {
        settings.SyncSideToolbars = _rails;
        settings.SyncBottomSideToolbars = _corners;
        foreach (var layout in Positions)
        {
            if (Linked(layout) && (layout is ToolbarLayout.RightRail or ToolbarLayout.BottomRight)) continue;
            settings.SetToolbarItemOrder(layout, this[layout]);
        }
    }
}
