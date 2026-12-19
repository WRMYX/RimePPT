using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using RimePPT.Controls;
using RimePPT.Core;
using Key = Windows.System.VirtualKey;

namespace RimePPT.Windows;

public sealed partial class SettingsWindow
{
    private readonly ToolbarLayoutEditor _items = new();
    private readonly TextBlock _editHint = new() { TextWrapping = TextWrapping.Wrap, Opacity = .82 };
    private readonly StackPanel _editActions = new() { Spacing = 6 };
    private readonly StackPanel _editHeader = new() { Spacing = 6 };
    private readonly List<string> _picked = new();
    private ToolbarEditHistory _history = null!;
    private ToolbarLayoutDraft Draft => _history.Current;
    private ToolbarLayout? _origin;
    private bool _writing, _multi, _moving, _prompt;
    private Button? _tail;
    private ToolbarLayoutEditor? _pickerPanel;
    private ScrollViewer? _pickerScroll;
    private int _pickerInitial;
    private static bool Down(Key key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
        & global::Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private void OnPreviewBack(object sender, RoutedEventArgs args) => CloseEnlarged();
    private void InitializeLayoutKeys() => WindowRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_,e) =>
    {
        if (_prompt) return;
        if (WhatsNewOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { CloseHighlights(recordSeen: true); e.Handled = true; }
            else if (e.Key is Key.PageUp or Key.PageDown) { e.Handled = true; }
            else if (e.Key is Key.Left or Key.Right && !WhatsNewAllowsHorizontalArrows) { e.Handled = true; }
            return;
        }
        if (PickerOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { ClosePicker(); e.Handled = true; }
            return;
        }
        if (_largePreview != null)
        {
            if (e.Key == Key.Escape) { CloseEnlarged(); e.Handled = true; }
            return;
        }
        if (!_items.IsLoaded || !ToolbarPage.IsLoaded || e.OriginalSource is TextBox or AutoSuggestBox || _items.Busy) return;
        if (e.Key == Key.Escape) { ResetPick(); UpdateSelection(); }
        else if (e.Key == Key.Delete) DeletePicked();
        else if (!Down(Key.Control)) return;
        else if (e.Key == Key.A)
        {
            ResetPick();
            _multi = true;
            _origin = _editing;
            _picked.AddRange(Draft[_editing]);
            UpdateSelection();
        }
        else if (e.Key is Key.Z or Key.Y) Travel(e.Key == Key.Y || Down(Key.Shift) ? 1 : -1);
        else return;
        e.Handled = true;
    }),true);

    private void InitializeInlineEditor(StackPanel host)
    {
        _history = new(Config);
        host.Children.Add(_editHeader);
        host.Children.Add(_editActions);
        _items.Allowed = (from,to) => DragTo(from,to,true);
        _items.MoveItem = (from,to) => DragTo(from,to,false);
        _items.DragFailed = () => _editHint.Text = "拖动不可用，点选按钮后再点目标即可移动。";
        _items.Tapped += (_,e) =>
        {
            if (ReferenceEquals(e.OriginalSource, _items)) { ResetPick(); UpdateSelection(); }
        };
        _items.Unloaded += (_,_) => { ClosePicker(); _items.Cancel(); };
        _items.Loaded += (_,_) =>
        {
            if (!_history.Current.SameAs(new ToolbarLayoutDraft(Config))) _history = new(Config);
            ResetPick();
            DrawItems();
        };
        host.Children.Add(_items);
        host.Children.Add(_editHint);
    }

    private bool DragTo(int from,int to,bool check)
    {
        var keys = Draft[_editing];
        if (from >= keys.Count || to >= keys.Count || _multi || _picked.Count > 0) return false;
        int slot = to > from ? to+1 : to;
        if (check) return Draft.Copy().Transfer(_editing,new[]{keys[from]},_editing,slot,false);
        Change(d => d.Transfer(_editing,new[]{keys[from]},_editing,slot,false));
        return true;
    }

    private void ResetPick()
    {
        _picked.Clear();
        _origin = null;
        _multi = _moving = false;
    }

    private void OpenEditor(ToolbarLayout layout)
    {
        if (!_moving || _origin == null) ResetPick();
        _editing = layout;
        DrawItems();
        RenderToolbarPreview();
    }

    private void Change(Action<ToolbarLayoutDraft> edit)
    {
        var old = Draft;
        _history.Change(edit);
        if (ReferenceEquals(old,Draft))
        {
            _editHint.Text = "位置没有变化，或该位置不允许重复按钮、连续分隔或空分组。";
            return;
        }
        ApplyLayout(old);
    }

    private void Travel(int direction)
    {
        var old = Draft;
        _history.Step(direction);
        if (!ReferenceEquals(old,Draft)) ApplyLayout(old);
    }

    private void ApplyLayout(ToolbarLayoutDraft old)
    {
        _writing = true;
        try
        {
            bool pins = ToolbarLayoutDraft.Positions.Any(p =>
                !old[p].Where(k=>k.StartsWith("launcher:")).SequenceEqual(Draft[p].Where(k=>k.StartsWith("launcher:"))));
            Draft.Apply(Config);
            Config.Save();
            if (pins) RefreshLauncherRows();
            ResetPick();
            DrawItems();
            _items.AnimateFrom(old[_editing].ToArray());
            RenderToolbarPreview();
        }
        finally { _writing = false; }
    }

    private void DeletePicked()
    {
        if (_origin is { } source && _picked.Count > 0) Change(d => d.Remove(source,_picked));
    }

    private void Pick(string key)
    {
        if (_items.Busy || _items.SuppressTap) return;
        if (_origin == _editing && _picked.Contains(key) && (!_multi || _moving))
        { ResetPick(); UpdateSelection(); return; }
        if (_picked.Count > 0 && (_moving || (!_multi && !Down(Key.Control) && !Down(Key.Shift))))
        {
            int slot = Draft[_editing].ToList().IndexOf(key);
            Change(d => d.Transfer(_origin,_picked,_editing,slot,false));
            return;
        }
        if (Down(Key.Control) || Down(Key.Shift)) _multi = true;
        _origin = _editing;
        if (_multi && Down(Key.Shift) && _picked.Count > 0)
        {
            var order = Draft[_editing].ToList();
            int a = order.IndexOf(_picked[0]), b = order.IndexOf(key);
            _picked.Clear();
            _picked.AddRange(order.GetRange(Math.Min(a,b), Math.Abs(a-b)+1));
        }
        else if (!_picked.Remove(key)) _picked.Add(key);
        UpdateSelection();
    }

    private static StackPanel Row(Panel host)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        host.Children.Add(row);
        return row;
    }
    private static Button ActionTile(Panel host,string label,Action click,bool enabled=true)
    {
        var button = new Button { Content = label, MinWidth = 44, MinHeight = 44, IsEnabled = enabled };
        button.Click += (_,_) => click();
        host.Children.Add(button);
        return button;
    }

    private void DrawItems()
    {
        _editHeader.Children.Clear();
        var head = Row(_editHeader);
        head.Children.Add(new TextBlock { Text = "正在编辑 · " + PositionNames[(int)_editing],
            FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        ActionTile(head,"恢复此栏",()=>Change(d=>d.Reset(_editing)));
        ActionTile(head,"恢复全部",async () =>
        {
            if (await ConfirmLayout("恢复全部工具栏？","重置五个位置的布局，保留快捷启动记录。","恢复"))
                Change(d=>d.Reset(null));
        });
        if (AppSettings.Peer(_editing) is { } peer)
        {
            var sync = new ToggleSwitch { MinWidth = 0, OnContent = "", OffContent = "", IsOn = Draft.Linked(_editing) };
            sync.Toggled += (_,_) => ToggleLink(sync);
            _editHeader.Children.Add(SwitchRow("与"+PositionNames[(int)peer]+"工具栏同步","\uE895",sync));
        }
        _items.Cancel();
        _items.Children.Clear();
        int index = 0;
        foreach (var key in Draft[_editing])
        {
            var tile = new Grid { Tag = key };
            var main = FeatureButton(key);
            main.Click += (_,_) => Pick(key);
            tile.Children.Add(main);
            var minus = new Button { Content = "−", Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 2, 0), Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(16) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(minus,"移除"+Describe(key,_editing).Label);
            minus.Click += (_,_) => Change(d=>d.Remove(_editing,new[]{key}));
            tile.Children.Add(minus);
            _items.Children.Add(tile);
            _items.Attach(main,index++,ToolbarPage);
        }
        _tail = ActionTile(_items,"＋",() =>
        {
            if (_picked.Count == 0) ShowPicker();
            else Change(d => d.Transfer(_origin,_picked,_editing,Draft[_editing].Count,false));
        });
        _tail.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tail.VerticalAlignment = VerticalAlignment.Stretch;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_tail == null) return;
        bool picked = _picked.Count > 0;
        _editActions.Children.Clear();
        var row = Row(_editActions);
        ActionTile(row,"撤销",()=>Travel(-1),_history.CanUndo);
        ActionTile(row,"重做",()=>Travel(1),_history.CanRedo);
        ActionTile(row,_multi || picked ? "取消" : "多选",() =>
        {
            if (_multi || picked) ResetPick(); else _multi = true;
            UpdateSelection();
        });
        if (picked && _origin != null)
        {
            ActionTile(row,"移除",DeletePicked);
            if (_multi && !_moving) ActionTile(row,"移动",()=>{ _moving = true; UpdateSelection(); });
            var cross = ActionTile(row,"跨栏",()=>{});
            var menu = new MenuFlyout();
            foreach (var target in ToolbarLayoutDraft.Positions.Where(p=>p!=_origin && !(Draft.Linked(p) && AppSettings.Peer(p)==_origin)))
            {
                var option = new MenuFlyoutItem { Text = PositionNames[(int)target], MinHeight = 44 };
                option.Click += (_,_) => { _moving = true; OpenEditor(target); };
                menu.Items.Add(option);
            }
            cross.Flyout = menu;
        }
        foreach (var tile in _items.Children.OfType<Grid>())
        {
            var button = (Button)tile.Children[0];
            button.Tag = !picked && !_multi;
            bool selected = _origin == _editing && _picked.Contains((string)tile.Tag);
            button.BorderThickness = new Thickness(2);
            if (selected) button.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
            else button.ClearValue(Control.BorderBrushProperty);
            tile.Children[1].Visibility = _multi && !_moving ? Visibility.Visible : Visibility.Collapsed;
        }
        _tail.Content = picked ? "移至末尾" : "＋";
        _tail.FontSize = picked ? 12 : 24;
        _tail.IsEnabled = !picked || (_origin != null && (!_multi || _moving));
        _editHint.Text = picked ? _origin == null ? "点选一个功能，在它前面插入分隔线或分组。"
            : _multi && !_moving ? $"已选 {_picked.Count} 项，点「移动」后选择目标，或移除所选项。"
            : $"已选 {_picked.Count} 项，点目标移到它前面，或点「移至末尾」。"
            : _multi ? "点选多个功能，或点右上角减号删除。" : "点选功能，再点目标移到它前面。也可以长按拖动排序。";
    }

    private Button FeatureButton(string key)
    {
        var (glyph,label) = Describe(key,_editing);
        var icon = new Border { Height = 22, Child = new FontIcon { Glyph = glyph, FontSize = 21 } };
        if (key.StartsWith("launcher:") && Config.QuickLaunchEntries.FirstOrDefault(x=>"launcher:"+x.Id == key) is { } entry)
            icon.Loaded += async (_,_) =>
            {
                if (!_studioIcons.TryGetValue(entry.Path,out var task)) _studioIcons[entry.Path] = task = ReadStudioIcon(entry.Path);
                if (await task is { } image && icon.IsLoaded && !_closed) icon.Child = new Image { Source = image, Width = 21, Height = 21 };
            };
        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = label, FontSize = 13, MaxWidth = 62,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Content = content, Padding = new Thickness(1), CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        ToolTipService.SetToolTip(button,label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,label);
        return button;
    }

    // Compact in-window picker: one adaptive icon grid, no category rows, never wider than the window.
    private void ShowPicker()
    {
        if (_tail == null) return;
        ClosePicker();
        var title = new TextBlock { Text = "添加功能", FontSize = 18, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var close = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 14 }, MinWidth = 40, MinHeight = 40, Padding = new Thickness(0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "关闭");
        close.Click += (_,_) => ClosePicker();
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(title);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        var panel = new ToolbarLayoutEditor { HorizontalAlignment = HorizontalAlignment.Left };
        var empty = new TextBlock { Text = "没有可添加的功能", Opacity = .72, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 8) };
        void AddKeys(IEnumerable<string> keys)
        {
            foreach (var key in keys.Where(k => ToolbarLayoutDraft.Available(_editing,k) && !Draft[_editing].Contains(k)))
            {
                var b = FeatureButton(key);
                b.Click += (_,_) =>
                {
                    if (!b.IsEnabled) return;
                    if (ToolbarLayoutItem.IsBoundary(key))
                    {
                        if (!Draft[_editing].Zip(Draft[_editing].Skip(1)).Any(x=>!ToolbarLayoutItem.IsBoundary(x.First) && !ToolbarLayoutItem.IsBoundary(x.Second)))
                        {
                            title.Text = "请先添加两个相邻功能";
                            return;
                        }
                        ClosePicker();
                        ResetPick();
                        _picked.Add(key);
                        UpdateSelection();
                        return;
                    }
                    b.IsEnabled = false;
                    var added = Draft;
                    Change(d=>d.Transfer(null,new[]{key},_editing,d[_editing].Count,false));
                    if (ReferenceEquals(added,Draft)) b.IsEnabled = true;
                    else
                    {
                        panel.Children.Remove(b);
                        title.Text = "已添加 · " + Describe(key,_editing).Label;
                        empty.Visibility = panel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                };
                panel.Children.Add(b);
            }
        }
        AddKeys(ToolbarConfiguration.Commands.Select(x => AppSettings.CommandKey(x.Command)));
        AddKeys(new[] { ToolbarLayoutItem.Create(false), ToolbarLayoutItem.Create(true) });
        AddKeys(Config.QuickLaunchEntries.Select(x => "launcher:" + x.Id));
        _pickerInitial = panel.Children.Count;
        empty.Visibility = _pickerInitial == 0 ? Visibility.Visible : Visibility.Collapsed;

        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollMode = ScrollMode.Auto, HorizontalContentAlignment = HorizontalAlignment.Left };
        var done = new Button { Content = "完成", MinWidth = 80, MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Right };
        done.Click += (_,_) => ClosePicker();
        var body = new Grid { RowSpacing = 12 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.Children.Add(header);
        Grid.SetRow(empty, 1); body.Children.Add(empty);
        Grid.SetRow(scroll, 2); body.Children.Add(scroll);
        Grid.SetRow(done, 3); body.Children.Add(done);
        _pickerPanel = panel;
        _pickerScroll = scroll;
        PickerCard.Child = body;
        PickerOverlay.Visibility = Visibility.Visible;
        UpdatePickerBounds();
        done.Focus(FocusState.Programmatic);
    }

    private void ClosePicker()
    {
        if (PickerOverlay.Visibility != Visibility.Visible && PickerCard.Child == null) return;
        PickerOverlay.Visibility = Visibility.Collapsed;
        PickerCard.Child = null;
        _pickerPanel = null;
        _pickerScroll = null;
    }

    private void OnPickerOverlayTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, PickerOverlay)) ClosePicker();
    }

    // Card width follows the window; columns follow the card. The scroll area only engages when height runs out.
    private void UpdatePickerBounds()
    {
        if (PickerOverlay.Visibility != Visibility.Visible || _pickerPanel == null || _pickerScroll == null) return;
        double width = double.IsFinite(WindowRoot.ActualWidth) && WindowRoot.ActualWidth > 0 ? WindowRoot.ActualWidth : 960;
        double height = double.IsFinite(WindowRoot.ActualHeight) && WindowRoot.ActualHeight > 0 ? WindowRoot.ActualHeight : 720;
        double room = Math.Max(ToolbarLayoutEditor.MinCell, width - 48 - 32);
        int columns = Math.Clamp((int)(room / ToolbarLayoutEditor.MinCell), 1, Math.Min(6, Math.Max(3, _pickerInitial)));
        _pickerPanel.Width = columns * ToolbarLayoutEditor.MinCell;
        PickerCard.MaxHeight = Math.Max(200, height - 48);
        // Header 40 + done 40 + three row gaps 36 + card padding 32.
        _pickerScroll.MaxHeight = Math.Max(ToolbarLayoutEditor.Pitch, PickerCard.MaxHeight - 148);
    }
    private readonly Dictionary<string, Task<BitmapImage?>> _studioIcons = new();
    private static async Task<BitmapImage?> ReadStudioIcon(string path)
    {
        try
        {
            var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var icon = await file.GetThumbnailAsync(global::Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 48);
            if (icon == null) return null;
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(icon);
            return bitmap;
        }
        catch (Exception) { return null; } // Keep the generic glyph for unavailable shortcuts.
    }

    private async void ToggleLink(ToggleSwitch sender)
    {
        var source = _editing;
        if (AppSettings.Peer(source) is not { } peer || _prompt) return;
        bool enable = sender.IsOn;
        if (enable == Draft.Linked(source)) return;
        if (enable && !Draft.SamePair(source))
        {
            _prompt = true;
            try
            {
                var choice = await new ContentDialog { XamlRoot = WindowRoot.XamlRoot, Title = "用哪一栏的布局同步？",
                    Content = "另一栏将采用所选布局并自动保存。可点击「撤销」恢复。", PrimaryButtonText = PositionNames[(int)source],
                    SecondaryButtonText = PositionNames[(int)peer], CloseButtonText = "取消" }.ShowAsync();
                if (choice == ContentDialogResult.None) { DrawItems(); return; }
                if (choice == ContentDialogResult.Secondary) source = peer;
            }
            finally { _prompt = false; }
        }
        Change(d => d.Link(source, enable));

    }

}
