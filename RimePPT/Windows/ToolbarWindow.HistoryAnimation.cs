using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using RimePPT.Controls;
using RimePPT.Core;

namespace RimePPT.Windows;

// Undo/redo reveal. The HWND is sized once for the fully expanded toolbar and never moved or resized while
// the buttons appear or disappear; the card simply stays anchored inside it (centre / left / right). Every
// transition is therefore pure Composition work: layout is switched once, at the transition boundaries, and
// the visuals are animated from/to the other state's positions inside a single compositor commit.
public sealed partial class ToolbarWindow
{
    private bool _historyGuide, _undoAvailable, _redoAvailable, _suppressPlacement;
    private bool? _historyShown;
    private CompositionScopedBatch? _historyTransition;
    private readonly List<(UIElement Element, Visual Visual)> _historyVisuals = new();
    // Items currently Collapsed because the history buttons are hidden (the envelope reserves their space).
    private List<FrameworkElement> _historyCollapsed = new();
    private double _historyGap;
    private HistoryPlan? _historyPlan;
    private CubicBezierEasingFunction? _historyEase;
    private ToolbarButton? _undoTool, _redoTool;

    private sealed record ItemPlan(FrameworkElement Item, bool Hidden, double Shift);
    private sealed record CardPlan(Border Card, double Offset, double Scale, bool Vanishes);
    private sealed record HistoryPlan(List<ItemPlan> Items, List<CardPlan> Cards);

    private void StopHistory()
    {
        _historyTransition = null;
        foreach (var (element, visual) in _historyVisuals)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            visual.StopAnimation("Opacity");
            visual.Opacity = 1;
            ElementCompositionPreview.SetIsTranslationEnabled(element, false);
        }
        _historyVisuals.Clear();
        _historyCards.Children.Clear();
        _backgroundLayer.Visibility = Visibility.Visible;
        _historyPlan = null;
        _regionSuspended = false;
    }

    private void ResetHistoryAnimation()
    {
        StopHistory();
        _toolArrow?.EndHistoryMotion();
        _historyShown = null;
        _undoTool = _redoTool = null;
        _undoAvailable = _redoAvailable = false;
        _historyCollapsed = new();
        _historyGap = 0;
        if (_materialSuspendedForHistory)
        {
            _materialSuspendedForHistory = false;
            ApplyMaterial();
        }
        RootGrid.Opacity = 1;
    }

    // Natural length of the collapsed history items. Used to reserve the envelope.
    private void RefreshHistoryGap()
    {
        if (_historyCollapsed.Count == 0 || _historyTransition != null) return;
        double gap = 0;
        foreach (var item in _historyCollapsed)
        {
            item.Visibility = Visibility.Visible;
            item.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            gap += IsBottom ? item.DesiredSize.Width : item.DesiredSize.Height;
            item.Visibility = Visibility.Collapsed;
        }
        _historyGap = gap;
    }

    // Rare: every item is hidden so the cross axis measures as 0; measure the expanded card instead.
    private global::Windows.Foundation.Size MeasureExpanded(Border card)
    {
        var collapsed = _historyCollapsed.Where(x => x.Visibility == Visibility.Collapsed).ToArray();
        foreach (var item in collapsed) item.Visibility = Visibility.Visible;
        card.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = card.DesiredSize;
        foreach (var item in collapsed) item.Visibility = Visibility.Collapsed;
        card.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return size;
    }

    private static readonly bool TraceHistory = Environment.GetEnvironmentVariable("RIMEPPT_HISTORY_TRACE") == "1";

    private void UpdateHistory(bool undo, bool redo)
    {
        if (_closing) return;
        if (!_historyShown.HasValue)
        {
            _undoTool = _buttons.FirstOrDefault(x => x.Command == ToolbarCommand.Undo);
            _redoTool = _buttons.FirstOrDefault(x => x.Command == ToolbarCommand.Redo);
        }
        _undoAvailable = undo;
        _redoAvailable = redo;
        bool show = ToolbarLayoutItem.ShowHistory(AppSettings.Instance.AutoHideUndoRedo && !_historyGuide,
            _undoTool != null, _redoTool != null, undo, redo);
        if (_historyShown == show) return;
        var preparation = TraceHistory ? System.Diagnostics.Stopwatch.StartNew() : null;
        bool animate = _historyShown.HasValue && !_collapsed && !_changingVisibility && !_firstPlacement &&
            RootGrid.IsLoaded && AppWindow.IsVisible && !_warming && !_historyGuide &&
            new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        _historyShown = show;
        if (_undoTool == null && _redoTool == null) return;
        var list = IsBottom ? BottomList : SideList;
        var items = list.Items.Cast<FrameworkElement>().ToArray();
        var hidden = new HashSet<FrameworkElement>();
        Border? pending = null;
        bool first = true;
        foreach (var item in items)
        {
            if (item == _undoTool || item == _redoTool) { hidden.Add(item); continue; }
            if (item is Border boundary)
            {
                hidden.Add(item);
                if (!first && (pending == null || boundary.Tag is string key && ToolbarLayoutItem.IsGroup(key))) pending = boundary;
                continue;
            }
            if (pending != null) hidden.Remove(pending);
            first = false;
            pending = null;
        }

        double Length(FrameworkElement item) => IsBottom ? item.DesiredSize.Width : item.DesiredSize.Height;
        double MeasureGap()
        {
            foreach (var item in hidden)
            {
                item.Visibility = Visibility.Visible;
                item.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            return hidden.Sum(Length);
        }
        void Arrange(bool expanded)
        {
            bool empty = !expanded && hidden.Count == items.Length;
            foreach (var item in items)
                item.Visibility = !expanded && hidden.Contains(item) ? Visibility.Collapsed : Visibility.Visible;
            _historyCollapsed = expanded ? new() : hidden.ToList();
            RootGrid.Opacity = empty ? 0 : 1;
            RootGrid.IsHitTestVisible = !empty && !_changingVisibility;
            list.InvalidateMeasure();
            HostCard().InvalidateMeasure();
            UpdatePlacement();
        }

        bool reversing = _historyTransition != null && _historyPlan != null;
        double delta = reversing ? _historyGap : MeasureGap();
        _historyGap = delta;
        if (!animate || delta <= 0)
        {
            StopHistory();
            if (_materialSuspendedForHistory)
            {
                _materialSuspendedForHistory = false;
                ApplyMaterial();
            }
            Arrange(show);
            _toolArrow?.EndHistoryMotion();
            return;
        }

        if (!reversing)
        {
            // Switch to the expanded layout once without touching the native window bounds or triggering
            // HostCard.SizeChanged -> UpdatePlacement. The compositor starts from the compact state in the
            // exact same frame commit.
            _suppressPlacement = true;
            try
            {
                _historyCollapsed = new();
                foreach (var item in hidden) item.Visibility = Visibility.Visible;
                RootGrid.Opacity = 1;
                RootGrid.IsHitTestVisible = !_changingVisibility;
                if (_usingSystemMaterial)
                {
                    _materialSuspendedForHistory = true;
                    ApplyMaterial(suspendForHistory: true);
                }
                SuspendRegion();
                // Collapsed -> Visible invalidates measure. On hide the expanded slots are already valid.
                if (show) RootGrid.UpdateLayout();
                _historyPlan = BuildHistoryPlan(items, hidden, delta);
            }
            finally { _suppressPlacement = false; }
            if (_historyPlan == null)
            {
                StopHistory();
                if (_materialSuspendedForHistory)
                {
                    _materialSuspendedForHistory = false;
                    ApplyMaterial();
                }
                Arrange(show);
                _toolArrow?.EndHistoryMotion();
                return;
            }
            _backgroundLayer.Visibility = Visibility.Collapsed;
        }
        var plan = _historyPlan!;

        var compositor = ElementCompositionPreview.GetElementVisual(RootGrid).Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _historyTransition = batch;
        var prepMs = preparation?.Elapsed.TotalMilliseconds ?? 0;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var ease = _historyEase ??= compositor.CreateCubicBezierEasingFunction(new Vector2(.20f, .80f), new Vector2(.20f, 1f));
        int duration = show ? 200 : 180;
        Vector3 Axis(float value) => IsBottom ? new Vector3(value, 0, 0) : new Vector3(0, value, 0);
        Vector3 Squash(float value) => IsBottom ? new Vector3(value, 1, 1) : new Vector3(1, value, 1);
        Visual Prepare(UIElement element)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (!_historyVisuals.Any(x => ReferenceEquals(x.Element, element))) _historyVisuals.Add((element, visual));
            return visual;
        }
        void Vector(Visual visual, string property, Vector3 from, Vector3 to, float wait = 0)
        {
            var motion = compositor.CreateVector3KeyFrameAnimation();
            motion.Duration = TimeSpan.FromMilliseconds(duration);
            if (reversing) motion.InsertExpressionKeyFrame(0, "this.StartingValue");
            else
            {
                motion.InsertKeyFrame(0, from);
                if (wait > 0) motion.InsertKeyFrame(wait, from);
            }
            motion.InsertKeyFrame(1, to, ease);
            visual.StartAnimation(property, motion);
        }
        var small = new Vector3(.88f, .88f, 1);
        void Appear(Visual visual, float width, float height)
        {
            visual.CenterPoint = new Vector3(width / 2, height / 2, 0);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromMilliseconds(duration);
            if (reversing) fade.InsertExpressionKeyFrame(0, "this.StartingValue");
            else fade.InsertKeyFrame(0, show ? 0 : 1);
            if (show && !reversing) fade.InsertKeyFrame(.18f, 0);
            fade.InsertKeyFrame(show ? .85f : .38f, show ? 1 : 0, ease);
            fade.InsertKeyFrame(1, show ? 1 : 0);
            visual.StartAnimation("Opacity", fade);
            Vector(visual, "Scale", show ? small : Vector3.One, show ? Vector3.One : small, show ? .18f : 0);
        }
        float slideWait = show ? 0f : .10f;
        foreach (var item in plan.Items)
        {
            if (item.Hidden) Appear(Prepare(item.Item), (float)item.Item.DesiredSize.Width, (float)item.Item.DesiredSize.Height);
            else if (Math.Abs(item.Shift) > .1)
                Vector(Prepare(item.Item), "Translation", Axis(show ? (float)item.Shift : 0), Axis(show ? 0 : (float)item.Shift), slideWait);
        }
        if (_toolArrow is not null && _arrowCommand is { } arrowCommand)
        {
            var arrowItem = plan.Items.FirstOrDefault(x => x.Item is ToolbarButton b && b.Command == arrowCommand);
            if (arrowItem is not null && !arrowItem.Hidden)
                _toolArrow.BeginHistoryMotion(show, reversing, arrowItem.Shift, duration, slideWait);
        }
        foreach (var card in plan.Cards)
        {
            if (card.Vanishes) { Appear(Prepare(card.Card), (float)card.Card.Width, (float)card.Card.Height); continue; }
            if (Math.Abs(card.Offset) <= .1 && Math.Abs(card.Scale - 1) <= .001) continue;
            var visual = Prepare(card.Card);
            visual.CenterPoint = Vector3.Zero;
            Vector(visual, "Translation", Axis(show ? (float)card.Offset : 0), Axis(show ? 0 : (float)card.Offset), slideWait);
            Vector(visual, "Scale", show ? Squash((float)card.Scale) : Vector3.One, show ? Vector3.One : Squash((float)card.Scale), slideWait);
        }
        void FinishTransition(double notified)
        {
            double dispatched = timer.Elapsed.TotalMilliseconds;
            if (_historyTransition != batch || _closing) return;
            // End of the transition: drop every temporary visual and switch layout in the same UI tick
            // without calling UpdatePlacement / MoveAndResize, then tighten the HWND region cleanly.
            _suppressPlacement = true;
            try
            {
                StopHistory();
                if (!show)
                {
                    _historyCollapsed = hidden.ToList();
                    foreach (var item in hidden) item.Visibility = Visibility.Collapsed;
                    if (hidden.Count == items.Length) { RootGrid.Opacity = 0; RootGrid.IsHitTestVisible = false; }
                    RootGrid.UpdateLayout();
                }
                RefreshGroupMask(layoutReady: true);
                if (_materialSuspendedForHistory)
                {
                    _materialSuspendedForHistory = false;
                    ApplyMaterial();
                    RefreshGroupMask(layoutReady: true);
                }
            }
            finally { _suppressPlacement = false; }
            double arrowStart = timer.Elapsed.TotalMilliseconds;
            _toolArrow?.EndHistoryMotion();
            if (!TraceHistory) return;
            var message = $"history stages {_layout} prep={prepMs:F1} notify={notified:F1} queue={dispatched-notified:F1} cleanup={timer.Elapsed.TotalMilliseconds-dispatched:F1} arrow={timer.Elapsed.TotalMilliseconds-arrowStart:F1} gc={GC.CollectionCount(2)} expanded={show} elapsed={timer.ElapsedMilliseconds}ms";
            _ = System.Threading.Tasks.Task.Run(() => CrashReporter.Log(message));
        }
        batch.Completed += (_, _) =>
        {
            double notified = timer.Elapsed.TotalMilliseconds;
            if (DispatcherQueue.HasThreadAccess) FinishTransition(notified);
            else DispatcherQueue.TryEnqueue(() => FinishTransition(notified));
        };
        batch.End();
    }

    // Slots are consecutive along the axis (the transition is only planned for single-line toolbars).
    // One temporary card per independent group is animated from the compact rectangle to the expanded one.
    private HistoryPlan? BuildHistoryPlan(FrameworkElement[] items, HashSet<FrameworkElement> hidden, double delta)
    {
        bool bottom = IsBottom;
        double Len(FrameworkElement e) => bottom ? e.DesiredSize.Width : e.DesiredSize.Height;
        double primary = bottom ? _cardHost.ActualWidth : _cardHost.ActualHeight;
        double cross = bottom ? _cardHost.ActualHeight : _cardHost.ActualWidth;
        if (cross <= 0 || Math.Abs(primary - items.Sum(Len)) > 1.5) return null;
        double shift = ToolbarLayoutItem.LeadingSpace(_layout, delta), pos = 0;
        var plan = new HistoryPlan(new(), new());
        var segment = new List<(double Start, double End, bool Hidden, double Shift)>();
        void Flush()
        {
            if (segment.Count == 0) return;
            double start = segment[0].Start, end = segment[^1].End;
            var shown = segment.Where(x => !x.Hidden).ToArray();
            double offset = 0, scale = 1;
            if (shown.Length > 0)
            {
                double a = shown.Min(x => x.Start + x.Shift), b = shown.Max(x => x.End + x.Shift);
                offset = a - start;
                scale = Math.Max(.01, (b - a) / (end - start));
            }
            var card = new Border { Background = _backgroundLayer.Background, Opacity = _materialSuspendedForHistory ? 0.85 : AppSettings.Instance.ToolbarBackgroundOpacity / 100d,
                CornerRadius = _backgroundLayer.CornerRadius, IsHitTestVisible = false,
                Width = bottom ? end - start : cross, Height = bottom ? cross : end - start };
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(card, bottom ? start : 0);
            Microsoft.UI.Xaml.Controls.Canvas.SetTop(card, bottom ? 0 : start);
            _historyCards.Children.Add(card);
            plan.Cards.Add(new CardPlan(card, offset, scale, shown.Length == 0));
            segment.Clear();
        }
        foreach (var item in items)
        {
            double length = Len(item);
            bool isHidden = hidden.Contains(item);
            plan.Items.Add(new ItemPlan(item, isHidden, shift));
            if (item is Border { Tag: string key } && ToolbarLayoutItem.IsGroup(key)) Flush();
            else segment.Add((pos, pos + length, isHidden, shift));
            if (isHidden) shift -= length;
            pos += length;
        }
        Flush();
        return plan;
    }
}
