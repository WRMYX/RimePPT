using System;
using System.Collections.Generic;

namespace RimePPT.Core;

internal sealed class ToolbarEditHistory
{
    private readonly List<ToolbarLayoutDraft> _states = new();
    private readonly ToolbarLayoutDraft _initial;
    private int _index;
    internal ToolbarEditHistory(AppSettings settings)
    {
        _initial = new ToolbarLayoutDraft(settings);
        _states.Add(_initial);
    }
    internal ToolbarLayoutDraft Current => _states[_index];
    internal bool Dirty => !_initial.SameAs(Current);
    internal bool CanUndo => _index > 0;
    internal bool CanRedo => _index + 1 < _states.Count;
    internal void Step(int direction) => _index = Math.Clamp(_index + direction, 0, _states.Count - 1);
    internal void Change(Action<ToolbarLayoutDraft> change)
    {
        var next = Current.Copy();
        change(next);
        if (next.SameAs(Current)) return;
        _states.RemoveRange(_index + 1, _states.Count - _index - 1);
        _states.Add(next);
        if (_states.Count > 51) _states.RemoveAt(0);
        else _index++;
    }
}
