using System;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;
using Windows.Foundation;
using Op = Windows.ApplicationModel.DataTransfer.DataPackageOperation;

namespace RimePPT.Controls;

internal sealed partial class ToolbarLayoutEditor : Panel
{
    // Every position below (layout, hit test, drag shift, centre point) derives from these four numbers.
    internal const double Pitch = 74, MinCell = 74, MaxCell = 86, Gap = 6;
    private int Columns(double width) => Math.Max(1, (int)(width / MinCell));
    private double Cell(double width) => Math.Min(MaxCell, width / Columns(width));
    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsFinite(available.Width) ? available.Width : 6 * MinCell;
        int columns = Columns(width);
        foreach (var child in Children) child.Measure(new Size(Math.Max(0, Cell(width)-Gap), Pitch-Gap));
        return new Size(width, Math.Max(1, (Children.Count + columns - 1)/columns)*Pitch);
    }
    protected override Size ArrangeOverride(Size size)
    {
        int columns = Columns(size.Width);
        double cell = Cell(size.Width);
        for (int i=0; i<Children.Count; i++)
            Children[i].Arrange(new Rect(i%columns*cell+Gap/2, i/columns*Pitch+Gap/2, Math.Max(0,cell-Gap), Pitch-Gap));
        return size;
    }

    internal Func<int,int,bool>? Allowed;
    internal Action<int,int>? MoveItem;
    internal Action? DragFailed;
    internal bool SuppressTap { get; private set; }
    internal bool Busy => _source >= 0;
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private int _source = -1, _pending = -1, _target = -1;
    private PointerPoint? _point;
    private ScrollViewer? _owner;
    private Point _cursor;
    private bool _animate;

    internal ToolbarLayoutEditor()
    {
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        AllowDrop = true;
        _hold.Tick += (_,_) => BeginDrag();
        _scroll.Tick += (_,_) => ScrollEdge();
        Unloaded += (_,_) => Cancel();
        DragOver += (_,e) =>
        {
            if (!Busy) return;
            _cursor = e.GetPosition(_owner ?? (UIElement)this);
            Preview(e.GetPosition(this));
            e.AcceptedOperation = _target < 0 ? Op.None : Op.Move;
            e.Handled = true;
            _scroll.Start();
        };
        DragLeave += (_,_) => { _scroll.Stop(); Shift(-1); };
        Drop += (_,e) =>
        {
            if (!Busy) return;
            Preview(e.GetPosition(this));
            int from = _source, to = _target;
            e.Handled = true;
            e.AcceptedOperation = to < 0 ? Op.None : Op.Move;
            Cancel();
            if (to >= 0 && from != to) MoveItem?.Invoke(from,to);
        };
    }

    internal void Attach(Button button, int index, ScrollViewer owner)
    {
        _owner = owner;
        button.DragStarting += (_,e) => { e.Data.SetText("RimePPT"); e.Data.RequestedOperation = Op.Move; };
        button.AddHandler(PointerPressedEvent, new PointerEventHandler((_,e) =>
        {
            var point = e.GetCurrentPoint(this);
            if (Busy || !point.Properties.IsLeftButtonPressed || button.Tag is not true) return;
            StopPress();
            _point = point;
            _pending = index;
            if (point.PointerDeviceType != PointerDeviceType.Mouse) _hold.Start();
        }), true);
        button.AddHandler(PointerMovedEvent, new PointerEventHandler((_,e) =>
        {
            if (_point == null || e.Pointer.PointerId != _point.PointerId) return;
            var next = e.GetCurrentPoint(this);
            if (!next.IsInContact) { StopPress(); return; }
            if (Math.Abs(next.Position.X-_point.Position.X)+Math.Abs(next.Position.Y-_point.Position.Y) < 10) return;
            if (_point.PointerDeviceType == PointerDeviceType.Mouse) { _point = next; BeginDrag(); }
            else StopPress();
        }), true);
        PointerEventHandler stop = (_,e) => { if (_point?.PointerId == e.Pointer.PointerId) StopPress(); };
        foreach (var ev in new[] { PointerReleasedEvent, PointerCanceledEvent, PointerCaptureLostEvent })
            button.AddHandler(ev, stop, true);
    }

    private async void BeginDrag()
    {
        var point = _point;
        int index = _pending;
        StopPress();
        if (point == null || index < 0 || index >= Children.Count-1 || !IsLoaded) return;
        SuppressTap = true;
        _source = index;
        var child = Children[index];
        _animate = new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        child.Opacity = .55;
        var visual = ElementCompositionPreview.GetElementVisual(child);
        visual.CenterPoint = new Vector3((float)((Cell(ActualWidth)-Gap)/2),(float)((Pitch-Gap)/2),0);
        visual.Scale = new Vector3(1.04f,1.04f,1);
        try { await ((Grid)child).Children[0].StartDragAsync(point); }
        catch (Exception) { DragFailed?.Invoke(); }
        finally
        {
            visual.Scale = Vector3.One;
            child.Opacity = 1;
            DispatcherQueue.TryEnqueue(() => SuppressTap = false);
            Cancel();
        }
    }
    private void StopPress() { _hold.Stop(); _pending = -1; _point = null; }
    internal void Cancel()
    {
        StopPress();
        _scroll.Stop();
        _animate = false;
        Shift(-1);
        _source = -1;
    }
    private void ScrollEdge()
    {
        if (_owner == null || !Busy) return;
        int dy = _cursor.Y < 54 ? -12 : _cursor.Y > _owner.ActualHeight-54 ? 12 : 0;
        if (dy == 0) return;
        _owner.ChangeView(null, Math.Clamp(_owner.VerticalOffset+dy,0,_owner.ScrollableHeight), null, true);
        Preview(_owner.TransformToVisual(this).TransformPoint(_cursor));
    }
    private void Preview(Point point)
    {
        if (!Busy || Children.Count < 2 || ActualWidth <= 0) return;
        int columns = Columns(ActualWidth);
        int i = Math.Clamp((int)(point.Y/Pitch)*columns + Math.Clamp((int)(point.X/Cell(ActualWidth)),0,columns-1),0,Children.Count-2);
        if (_target != i) Shift(Allowed?.Invoke(_source,i) == true ? i : -1);
    }
    private void Shift(int target)
    {
        if (_target == target) return;
        _target = target;
        int columns = Columns(ActualWidth);
        for (int i=0; i<Children.Count-1; i++)
        {
            int dest = i;
            if (target >= 0 && i != _source)
            {
                if (_source < i && i <= target) dest--;
                if (target <= i && i < _source) dest++;
            }
            Translate(Children[i], new Vector3((float)((dest%columns-i%columns)*Cell(ActualWidth)),
                (float)((dest/columns-i/columns)*Pitch),0), _animate);
        }
    }
    private static void Translate(UIElement element, Vector3 offset, bool animate)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element,true);
        var v = ElementCompositionPreview.GetElementVisual(element);
        if (!animate)
        {
            v.StopAnimation("Translation");
            v.Properties.InsertVector3("Translation",offset);
            return;
        }
        var animation = v.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1,offset);
        animation.Duration = TimeSpan.FromMilliseconds(175);
        v.StartAnimation("Translation",animation);
    }

    internal void AnimateFrom(string[] previous)
    {
        if (previous.Length == 0 || ActualWidth <= 0 || !new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        int columns = Columns(ActualWidth);
        for (int i=0; i<Children.Count-1; i++)
        {
            var tile = (Grid)Children[i];
            int old = Array.IndexOf(previous, tile.Tag as string);
            if (old < 0 || old == i) continue;
            Translate(tile,new Vector3((float)((old%columns-i%columns)*Cell(ActualWidth)),(float)((old/columns-i/columns)*Pitch),0),false);
            Translate(tile,Vector3.Zero,true);
        }
    }
}
