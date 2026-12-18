using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using RimePPT.Core;
using RimePPT.Services;
using Windows.Graphics;

namespace RimePPT.Windows;

/// <summary>
/// 外侧细长箭头，使用原生 Button 和系统实心三角图标。
/// 工具设置箭头（_expandArea == null）采用与工具栏主轴等长的透明轨道窗口，稳态通过 SetWindowRgn
/// 精确裁出圆角箭头卡片，在撤销/重做展开与收缩时直接运行与按钮同源的 Composition 平移动画。
/// </summary>
internal sealed class ToolArrowWindow : Window
{
    private readonly TransparentBackdrop _backdrop = new();
    private readonly ToolbarWindow _owner;
    private readonly DisplayArea? _expandArea;
    private readonly bool _side;
    private ToolbarCommand _command;
    private readonly double _widthDip;
    private readonly double _heightDip;
    private bool _closed;
    private int _revealVersion;
    private bool _placing;
    private FrameworkElement? _target;
    private readonly Grid _root;
    private readonly Border _card;
    private readonly Canvas? _track;
    private bool _visibleRequested, _warming, _prewarmed;
    private bool _animatingHistory, _regionMasked, _regionSuspended, _translationEnabled;
    private double _cardOffsetDip;
    private RectInt32 _lastRegion;
    public FrameworkElement SettingsTarget { get; }

    public ToolArrowWindow(ToolbarWindow owner, Action<ToolbarCommand> invoke, DisplayArea? expandArea = null)
    {
        _owner = owner;
        _expandArea = expandArea;
        _side = owner.Layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
        _widthDip = _side ? 28 : 56; _heightDip = _side ? 56 : 28;
        double angle = owner.Layout == ToolbarLayout.LeftRail ? 0 : owner.Layout == ToolbarLayout.RightRail ? 180 : 270;
        string direction = angle == 0 ? "向右" : angle == 180 ? "向左" : "向上";
        Title = "RimePPT 工具设置箭头";
        var icon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uF5B0", FontSize = 12,
            RenderTransformOrigin = new global::Windows.Foundation.Point(.5, .5),
            RenderTransform = new RotateTransform { Angle = angle },
        };
        var arrow = new Button
        {
            Width = _widthDip, Height = _heightDip,
            MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new Viewbox { Width = 12, Height = 12, Child = icon },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(arrow, direction);
        SettingsTarget = arrow;
        RimePPT.Controls.ToolbarButton.ConfigureToolInput(arrow);
        arrow.Click += (_, _) => invoke(_command);
        _card = new Border
        {
            Width = arrow.Width, Height = arrow.Height, CornerRadius = new CornerRadius(6),
            HorizontalAlignment = _side ? (owner.Layout == ToolbarLayout.LeftRail ? HorizontalAlignment.Left : HorizontalAlignment.Right) : HorizontalAlignment.Center,
            VerticalAlignment = _side ? VerticalAlignment.Center : VerticalAlignment.Bottom,
            Child = arrow,
        };
        var root = _root = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        if (_expandArea is null)
        {
            _track = new Canvas();
            _track.Children.Add(_card);
            root.Children.Add(_track);
        }
        else
        {
            root.Children.Add(_card);
        }
        Content = root;
        _backdrop.Attach(this);
        ThemeResources.Attach(this, root, _card);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false); p.IsAlwaysOnTop = true;
            p.IsResizable = false; p.IsMinimizable = false; p.IsMaximizable = false;
        }
        AppWindow.IsShownInSwitchers = false;
        WindowPlumbing.ApplyPointerNoActivate(this);
        WindowPlumbing.EnableTransparency(this, enableBlur: false);
        WindowPlumbing.RemoveWindowBorder(this);
        WindowPlumbing.RemoveResizableFrame(this);
        if (_expandArea is null) WindowPlumbing.SuppressToolbarFrame(this);
        _owner.AppWindow.Changed += OnOwnerChanged;
        ((FrameworkElement)_owner.Content).LayoutUpdated += OnOwnerLayout;
        Closed += (_, _) =>
        {
            _closed = true; ++_revealVersion;
            StopHistoryVisual();
            _owner.AppWindow.Changed -= OnOwnerChanged;
            ((FrameworkElement)_owner.Content).LayoutUpdated -= OnOwnerLayout;
        };
    }

    public void ShowFor(ToolbarCommand command)
    {
        if (_closed) return;
        _command = command; _target = _owner.GetCommandTarget(command);
        _visibleRequested = true;
        _root.RequestedTheme = (_owner.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
        string action = _expandArea is not null ? "展开工具栏" : command == ToolbarCommand.Eraser ? "打开橡皮设置" : "打开笔设置";
        Title = _expandArea is not null ? "RimePPT 展开工具栏"
            : command == ToolbarCommand.Eraser ? "RimePPT 橡皮设置箭头" : "RimePPT 笔设置箭头";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsTarget, action);
        ToolTipService.SetToolTip(SettingsTarget, action);
        if (_warming)
        {
            _warming = false;
            WindowPlumbing.SetClickThrough(this, false, preserveLayered: true);
        }
        if (_animatingHistory) StopHistoryVisual();
        Place();
    }

    public void Hide()
    {
        _visibleRequested = false; ++_revealVersion;
        StopHistoryVisual();
        if (!_closed) AppWindow.Hide();
    }

    public async Task PrewarmAsync()
    {
        if (_closed || _visibleRequested || _prewarmed) return;
        _warming = true;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<object>? frame = null;
        frame = (_, _) => { if (_root.IsLoaded && _root.ActualWidth > 0) complete.TrySetResult(); };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += frame;
        try
        {
            WindowPlumbing.SetClickThrough(this, true);
            WindowPlumbing.SetOpacity(this, 0);
            AppWindow.MoveAndResize(new RectInt32(-32000, -32000, (int)_widthDip, (int)_heightDip));
            AppWindow.Show(false);
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(2));
            _prewarmed = true;
        }
        finally
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= frame;
            _warming = false;
            if (!_closed)
            {
                AppWindow.Hide();
                WindowPlumbing.SetOpacity(this, 0);
                WindowPlumbing.SetClickThrough(this, false, preserveLayered: true);
                if (_visibleRequested) Place();
            }
        }
    }

    private void OnOwnerChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange) Place();
    }

    private void OnOwnerLayout(object? sender, object args) => Place();

    private void Place()
    {
        if (_closed || _placing || _warming || !_visibleRequested) return;
        if (_expandArea is null && (_animatingHistory || _owner.IsHistoryAnimating)) return;
        if (_owner.IsClosing || (_expandArea is null && !_owner.AppWindow.IsVisible)) { AppWindow.Hide(); return; }
        if (_expandArea is null && (_target is null || _target.ActualWidth <= 0 || _target.ActualHeight <= 0)) return;
        _placing = true;
        try
        {
            double scale = (_owner.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1;
            int cardW = (int)Math.Ceiling(_widthDip * scale), cardH = (int)Math.Ceiling(_heightDip * scale);
            int x, y, width, height;
            if (_expandArea is { } area)
            {
                width = cardW; height = cardH;
                var bounds = area.OuterBounds;
                int gap = (int)Math.Ceiling(8 * scale);
                (x, y) = _owner.Layout switch
                {
                    ToolbarLayout.LeftRail => (bounds.X + gap, bounds.Y + (bounds.Height - height) / 2),
                    ToolbarLayout.RightRail => (bounds.X + bounds.Width - width - gap, bounds.Y + (bounds.Height - height) / 2),
                    _ => (bounds.X + (bounds.Width - width) / 2, bounds.Y + bounds.Height - height - gap),
                };
            }
            else
            {
                if (!_owner.TryGetButtonLayoutCenter(_command, out double centerDip)) return;
                int gap = (int)Math.Ceiling(4 * scale);
                var ownerPos = _owner.AppWindow.Position;
                var ownerSize = _owner.AppWindow.Size;
                double prevOffset = _cardOffsetDip;
                if (_side)
                {
                    width = cardW;
                    height = Math.Max(cardH, ownerSize.Height);
                    x = _owner.Layout == ToolbarLayout.LeftRail ? ownerPos.X + ownerSize.Width + gap : ownerPos.X - width - gap;
                    y = ownerPos.Y;
                    double maxOffset = Math.Max(0, height / scale - _heightDip);
                    _cardOffsetDip = Math.Clamp(centerDip - _heightDip / 2, 0, maxOffset);
                    Canvas.SetLeft(_card, 0);
                    Canvas.SetTop(_card, _cardOffsetDip);
                }
                else
                {
                    width = Math.Max(cardW, ownerSize.Width);
                    height = cardH;
                    x = ownerPos.X;
                    y = ownerPos.Y - height - gap;
                    double maxOffset = Math.Max(0, width / scale - _widthDip);
                    _cardOffsetDip = Math.Clamp(centerDip - _widthDip / 2, 0, maxOffset);
                    Canvas.SetLeft(_card, _cardOffsetDip);
                    Canvas.SetTop(_card, 0);
                }
                if (Math.Abs(_cardOffsetDip - prevOffset) > .1) _root.UpdateLayout();
            }

            if (AppWindow.Position.X != x || AppWindow.Position.Y != y || AppWindow.Size.Width != width || AppWindow.Size.Height != height)
                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            if (_expandArea is null) ApplyCardRegion(scale);
            if (!AppWindow.IsVisible)
            {
                WindowPlumbing.SetOpacity(this, 0);
                AppWindow.Show(false);
                _ = RevealAsync(++_revealVersion);
            }
        }
        finally { _placing = false; }
    }

    internal void BeginHistoryMotion(bool show, bool reversing, double shiftDip, int durationMs, float slideWait)
    {
        if (_closed || _expandArea is not null || !_visibleRequested || !AppWindow.IsVisible || Math.Abs(shiftDip) <= .1) return;
        bool continueMotion = reversing && _animatingHistory;
        if (!continueMotion)
        {
            double scale = (_owner.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1;
            if (!_owner.TryGetButtonLayoutCenter(_command, out double centerDip)) return;
            double previousOffset = _cardOffsetDip;
            SuspendRegion();
            int cardW = (int)Math.Ceiling(_widthDip * scale), cardH = (int)Math.Ceiling(_heightDip * scale);
            var ownerPos = _owner.AppWindow.Position;
            var ownerSize = _owner.AppWindow.Size;
            int gap = (int)Math.Ceiling(4 * scale);
            int x, y, width, height;
            if (_side)
            {
                width = cardW;
                height = Math.Max(cardH, ownerSize.Height);
                x = _owner.Layout == ToolbarLayout.LeftRail ? ownerPos.X + ownerSize.Width + gap : ownerPos.X - width - gap;
                y = ownerPos.Y;
                double maxOffset = Math.Max(0, height / scale - _heightDip);
                _cardOffsetDip = Math.Clamp(centerDip - _heightDip / 2, 0, maxOffset);
                Canvas.SetLeft(_card, 0);
                Canvas.SetTop(_card, _cardOffsetDip);
            }
            else
            {
                width = Math.Max(cardW, ownerSize.Width);
                height = cardH;
                x = ownerPos.X;
                y = ownerPos.Y - height - gap;
                double maxOffset = Math.Max(0, width / scale - _widthDip);
                _cardOffsetDip = Math.Clamp(centerDip - _widthDip / 2, 0, maxOffset);
                Canvas.SetLeft(_card, _cardOffsetDip);
                Canvas.SetTop(_card, 0);
            }
            if (AppWindow.Position.X != x || AppWindow.Position.Y != y || AppWindow.Size.Width != width || AppWindow.Size.Height != height)
                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            if (Math.Abs(previousOffset - _cardOffsetDip) > .1) _root.UpdateLayout();
        }

        _animatingHistory = true;
        if (!_translationEnabled)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(_card, true);
            _translationEnabled = true;
        }
        var visual = ElementCompositionPreview.GetElementVisual(_card);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(.20f, .80f), new Vector2(.20f, 1f));
        Vector3 Axis(float value) => _side ? new Vector3(0, value, 0) : new Vector3(value, 0, 0);
        var motion = compositor.CreateVector3KeyFrameAnimation();
        motion.Duration = TimeSpan.FromMilliseconds(durationMs);
        var from = Axis(show ? (float)shiftDip : 0);
        var to = Axis(show ? 0 : (float)shiftDip);
        if (continueMotion) motion.InsertExpressionKeyFrame(0, "this.StartingValue");
        else
        {
            motion.InsertKeyFrame(0, from);
            if (slideWait > 0) motion.InsertKeyFrame(slideWait, from);
        }
        motion.InsertKeyFrame(1, to, ease);
        visual.StartAnimation("Translation", motion);
    }

    internal void EndHistoryMotion()
    {
        if (_closed || _expandArea is not null) return;
        StopHistoryVisual();
        if (_visibleRequested) Place();
    }

    private void StopHistoryVisual()
    {
        _animatingHistory = false;
        _regionSuspended = false;
        if (_expandArea is not null || !_translationEnabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(_card);
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        ElementCompositionPreview.SetIsTranslationEnabled(_card, false);
        _translationEnabled = false;
    }

    private void SuspendRegion()
    {
        _regionSuspended = true;
        if (_regionMasked)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            SetWindowRgn(hwnd, IntPtr.Zero, false);
            _regionMasked = false;
        }
        _lastRegion = default;
    }

    private void ApplyCardRegion(double scale)
    {
        if (_regionSuspended || _expandArea is not null) return;
        int left = _side ? 0 : (int)Math.Floor(_cardOffsetDip * scale);
        int top = _side ? (int)Math.Floor(_cardOffsetDip * scale) : 0;
        int right = _side ? (int)Math.Ceiling(_widthDip * scale) : (int)Math.Ceiling((_cardOffsetDip + _widthDip) * scale);
        int bottom = _side ? (int)Math.Ceiling((_cardOffsetDip + _heightDip) * scale) : (int)Math.Ceiling(_heightDip * scale);
        var rect = new RectInt32(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
        if (_regionMasked && _lastRegion == rect) return;
        int diameter = (int)Math.Round(12 * scale);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        IntPtr region = IntPtr.Zero;
        try
        {
            region = CreateRoundRectRgn(rect.X, rect.Y, rect.X + rect.Width + 1, rect.Y + rect.Height + 1, diameter, diameter);
            if (region == IntPtr.Zero) throw new InvalidOperationException("无法创建箭头窗口裁剪区域");
            // Restoring a mask only removes transparent pixels from the composition track.
            // Avoid synchronous non-client redraws across all three arrow windows.
            if (SetWindowRgn(hwnd, region, false) == 0) throw new InvalidOperationException("无法设置箭头窗口裁剪区域");
            region = IntPtr.Zero; // Ownership transferred to Windows.
            _regionMasked = true;
            _lastRegion = rect;
        }
        catch (Exception ex)
        {
            SetWindowRgn(hwnd, IntPtr.Zero, true);
            _regionMasked = false;
            _lastRegion = default;
            CrashReporter.Report(ex, "tool-arrow-region");
        }
        finally { if (region != IntPtr.Zero) DeleteObject(region); }
    }

    private async Task RevealAsync(int version)
    {
        try
        {
            bool ready = await _backdrop.Ready.WaitAsync(TimeSpan.FromSeconds(5));
            if (ready) await TransparentBackdrop.WaitForFrameAsync(_root);
            if (_closed || version != _revealVersion || !_visibleRequested) return;
            if ((!ready || !_backdrop.IsReady) && _expandArea is null) { AppWindow.Hide(); return; }
            WindowPlumbing.SetOpacity(this, 255);
        }
        catch (Exception ex)
        {
            if (!_closed && version == _revealVersion && _visibleRequested)
            {
                if (_expandArea is not null) WindowPlumbing.SetOpacity(this, 255);
                else AppWindow.Hide();
            }
            CrashReporter.Report(ex, "tool-arrow-first-frame");
        }
    }

    public void Dismiss() { if (!_closed) Close(); }
    public void Raise() { if (!_closed && _visibleRequested && AppWindow.IsVisible) WindowPlumbing.RaiseToTopmost(this); }
    public (global::Windows.Foundation.Point Anchor, bool Right) SettingsAnchor()
    {
        bool right = _owner.Layout == ToolbarLayout.LeftRail;
        double scale = (_owner.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1;
        if (_expandArea is not null)
        {
            return (new global::Windows.Foundation.Point(right ? AppWindow.Position.X + AppWindow.Size.Width : AppWindow.Position.X,
                AppWindow.Position.Y + AppWindow.Size.Height / 2), right);
        }
        double cardX = AppWindow.Position.X + (_side ? 0 : _cardOffsetDip * scale);
        double cardY = AppWindow.Position.Y + (_side ? _cardOffsetDip * scale : 0);
        return (new global::Windows.Foundation.Point(right ? cardX + _widthDip * scale : cardX,
            cardY + _heightDip * scale / 2), right);
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int x, int y, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
