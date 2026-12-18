using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RimePPT.Core;
using RimePPT.Controls;


namespace RimePPT.Windows;

public sealed partial class SettingsWindow
{
    private readonly Grid _toolbarPreview = new();
    private readonly Grid _zonePreview = new();
    private readonly Dictionary<(bool Zones, ToolbarLayout Layout), (Button Tile, string Signature)> _screens = new();
    private ToolbarLayout _editing = ToolbarLayout.LeftRail;
    private const int _previewZoom = 210;

    private static readonly string[] PositionNames = { "左侧", "右侧", "底部左侧", "底部中间", "底部右侧" };
    private static AppSettings Config => AppSettings.Instance;

    private void InitializeToolbarEditor(StackPanel host)
    {
        ZoneHost.Children.Add(PreviewPane(_zonePreview));
        host.Children.Add(new TextBlock { Text = "自定义工具栏", FontSize = 18 });
        host.Children.Add(PreviewPane(_toolbarPreview));
        InitializeInlineEditor(host);
        var auto = new ToggleSwitch { IsOn = Config.AutoHideUndoRedo, OnContent = "", OffContent = "", MinWidth = 0 };
        auto.Toggled += (_, _) => { Config.AutoHideUndoRedo = auto.IsOn; Config.Save(); };
        host.Children.Add(SwitchRow("自动隐藏撤销与重做", "\uE7A7", auto));
    }

    private StackPanel PreviewPane(Grid screen)
    {
        var panel = new StackPanel { Spacing = 8 };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 5 };
        var enlarge = new Button { Content = "放大查看" };
        enlarge.Click += (_, _) =>
        {
            _previewPaneWasOpen = Nav.IsPaneOpen;
            _largePreview = panel;
            RenderToolbarPreview();
            Nav.IsPaneOpen = false;
            Nav.IsPaneVisible = false;
            SectionHeader.Visibility = ContentFrame.Visibility = Visibility.Collapsed;
            var original = (Border)panel.Children[1];
            ((Viewbox)original.Child).Child = null;
            original.Visibility = Visibility.Collapsed;
            EnlargedHost.Child = Screen(screen, true);
            EnlargedPreview.Visibility = Visibility.Visible;
        };
        controls.Children.Add(enlarge);
        panel.Children.Add(controls);
        panel.Children.Add(Screen(screen));
        screen.Loaded += (_, _) => RenderToolbarPreview();
        screen.ActualThemeChanged += (_, _) => RenderToolbarPreview();
        return panel;
    }

    private async System.Threading.Tasks.Task<bool> ConfirmLayout(string title, string description, string action)
    {
        var dialog = new ContentDialog { XamlRoot = WindowRoot.XamlRoot, RequestedTheme = WindowRoot.ActualTheme,
            Title = title, Content = description, PrimaryButtonText = action, CloseButtonText = "取消" };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private StackPanel? _largePreview;
    private bool _previewPaneWasOpen;
    private void CloseEnlarged()
    {
        if (_largePreview == null) return;
        var original = (Border)_largePreview.Children[1];
        var box = (Viewbox)((Border)EnlargedHost.Child).Child;
        var child = box.Child;
        box.Child = null;
        EnlargedHost.Child = null;
        ((Viewbox)original.Child).Child = child;
        original.Visibility = Visibility.Visible;
        _largePreview = null;
        EnlargedPreview.Visibility = Visibility.Collapsed;
        Nav.IsPaneVisible = true;
        Nav.IsPaneOpen = _previewPaneWasOpen;
        SectionHeader.Visibility = ContentFrame.Visibility = Visibility.Visible;
    }

    private void SaveEditor()
    {
        Config.Save();
        RefreshToolbarEditor();
        RefreshLauncherRows();
    }

    private void RefreshToolbarEditor()
    {
        RenderToolbarPreview();
        if (_history != null && !_writing && !_history.Current.SameAs(new ToolbarLayoutDraft(Config)))
        {
            _history = new(Config);
            ResetPick();
            DrawItems();
        }
    }

    private static (string Glyph, string Label) Describe(string key, ToolbarLayout layout)
    {
        if (ToolbarLayoutItem.IsBoundary(key)) return ToolbarLayoutItem.IsGroup(key) ? ("\uE80A", "独立分组") : ("\uE738", "分隔线");
        if (key.StartsWith("launcher:")) return ("\uE8A7", Config.QuickLaunchEntries.FirstOrDefault(x => "launcher:" + x.Id == key)?.Name ?? "启动");
        return ToolbarWindow.DescribeButton(Enum.Parse<ToolbarCommand>(key[8..]), layout);
    }

    private static Border Screen(Grid view, bool large = false) => new()
    {
        CornerRadius = new CornerRadius(8),
        Child = new Viewbox { Child = view, Stretch = Stretch.Uniform, MaxHeight = large ? double.PositiveInfinity : 460 }
    };

    private void RenderToolbarPreview()
    {
        if (!_toolbarPreview.IsLoaded && !_zonePreview.IsLoaded) return;
        var bounds = Microsoft.UI.Windowing.DisplayArea.Primary.OuterBounds;
        double scale = WindowRoot.XamlRoot?.RasterizationScale ?? 1;
        double width = bounds.Width > 0 ? bounds.Width / scale : 1536;
        double height = bounds.Height > 0 ? bounds.Height / scale : 864;
        bool dark = WindowRoot.ActualTheme == ElementTheme.Dark;
        var enabled = Config.GetEnabledToolbarLayouts();
        foreach (var screen in new[] { _zonePreview, _toolbarPreview })
        {
            bool zones = screen == _zonePreview;
            if (screen.Tag is not bool old || old != dark)
            {
                screen.Tag = dark;
                screen.Background = ToolbarLayoutPreview.Backdrop(dark);
            }
            double barWidth = 0, cornerWidth = 0, sideHeight = 0;
            foreach (var layout in Enum.GetValues<ToolbarLayout>())
            {
                var id = (zones, layout);
                if (!_screens.TryGetValue(id, out var cached))
                {
                    var tile = ToolbarLayoutPreview.Position(layout);
                    tile.Tag = layout.ToString();
                    if (zones)
                    {
                        tile.Click += OnZoneToggled;
                        tile.PointerEntered += (_, _) => { if (!Config.GetEnabledToolbarLayouts().Contains(layout)) tile.Opacity = .65; };
                        tile.PointerExited += (_, _) => tile.Opacity = Config.GetEnabledToolbarLayouts().Contains(layout) ? 1 : .4;
                    }
                    else tile.Click += (_, _) => { CloseEnlarged(); OpenEditor(layout); };
                    ToolTipService.SetToolTip(tile, PositionNames[(int)layout]);
                    screen.Children.Add(tile);
                    cached = (tile, "");
                }
                bool visible = enabled.Contains(layout);
                bool active = zones ? visible : layout == _editing || (Config.Linked(_editing) && AppSettings.Peer(_editing) == layout);
                AutomationProperties.SetName(cached.Tile, (zones ? "显示区域" : "编辑") + PositionNames[(int)layout] + "工具栏");
                AutomationProperties.SetItemStatus(cached.Tile, zones ? (visible ? "已启用" : "已隐藏") : active ? "编辑中" : "");
                ToolbarLayoutPreview.SetSelected(cached.Tile, active);
                cached.Tile.Opacity = visible ? 1 : .48;
                string signature = $"{dark}|{Config.ShowToolbarText}|{Config.ToolbarBackgroundOpacity}|{ToolbarWindow.ExtrasSignature(layout)}";
                if (cached.Signature != signature)
                {
                    ToolbarLayoutPreview.SetContent(cached.Tile, ToolbarLayoutPreview.Create(layout, Config, Describe));
                    _screens[id] = (cached.Tile, signature);
                }
                cached.Tile.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                var size = cached.Tile.DesiredSize;
                if (layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail) sideHeight = Math.Max(sideHeight, size.Height);
                else if (layout == ToolbarLayout.BottomCenter) barWidth += size.Width;
                else cornerWidth = Math.Max(cornerWidth, size.Width);
            }
            // A single virtual screen keeps every button at the same scale, even in long layouts.
            double inset = Math.Max(0, Config.EdgeMargin - 10);
            double factor = Math.Max(100d / _previewZoom, Math.Max((barWidth + 2 * cornerWidth + 2 * inset + 32) / width,
                (sideHeight + 2 * (96 + inset)) / height));
            screen.Width = width * factor;
            screen.Height = height * factor;
            screen.Padding = new Thickness(inset);
        }
    }
}
