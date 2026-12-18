using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using RimePPT.Core;
using RimePPT.Services;
namespace RimePPT.Windows;
public sealed partial class ToolbarWindow
{
    internal string ExtraConfiguration { get; private set; } = "";
    internal static string ExtrasSignature(ToolbarLayout layout) =>
        AppSettings.Instance.UseSelectionArrow + "|" +
        string.Join(",", AppSettings.Instance.GetToolbarItemOrder(layout)) + ":" +
        string.Join("|", AppSettings.Instance.QuickLaunchEntries.Where(x => x.IsPinned(layout)).Select(x => $"{x.Id}:{x.Name}:{x.Path}"));
    private void AddPinnedLaunchers(ItemsControl list)
    {
        ExtraConfiguration = ExtrasSignature(_layout);
        foreach (var entry in AppSettings.Instance.QuickLaunchEntries.Where(x => x.IsPinned(_layout)))
        {
            var image = new Image { Width = 24, Height = 24 };
            var panel = new StackPanel { Spacing = 4 };
            var fallback = new FontIcon { Glyph = "\uE8A7", FontSize = 24 };
            var visual = new Grid(); visual.Children.Add(fallback); visual.Children.Add(image);
            panel.Children.Add(visual);
            panel.Children.Add(new TextBlock { Text = entry.Name, FontSize = 11, MaxWidth = 88,
                TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Tag = "launcher:" + entry.Id, Content = panel, MinWidth = 44, MinHeight = 44, Padding = new Thickness(8) };
            if (IsBottom)
            {
                button.Width = button.Height = RimePPT.Controls.ToolbarButton.SquareSize;
                button.Padding = new Thickness(4);
            }
            RimePPT.Controls.ToolbarButton.ConfigureToolInput(button);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, entry.Name);
            ToolTipService.SetToolTip(button, entry.Name);
            button.Click += async (_, _) =>
            {
                try { await QuickLaunchService.LaunchAsync(entry); }
                catch (Exception ex)
                {
                    CrashReporter.Report(ex, "pinned-launch");
                    if (RootGrid.XamlRoot is not null) await new ContentDialog { XamlRoot = RootGrid.XamlRoot,
                        Title = "无法打开快捷启动", Content = ex.Message, CloseButtonText = "知道了" }.ShowAsync();
                }
            };
            button.Loaded += async (_, _) =>
            {
                try
                {
                    var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(entry.Path);
                    using var thumbnail = await file.GetThumbnailAsync(global::Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 48);
                    if (thumbnail is null || _closing) return;
                    var source = new BitmapImage(); await source.SetSourceAsync(thumbnail);
                    if (!_closing) { image.Source = source; fallback.Visibility = Visibility.Collapsed; }
                }
                catch { /* 文件图标不可用时保留启动图标。 */ }
            };
            list.Items.Add(button);
        }
        var original = list.Items.Cast<FrameworkElement>().ToList();
        var order = AppSettings.Instance.GetToolbarItemOrder(_layout);
        list.Items.Clear();
        foreach (var key in order)
        {
            if (ToolbarLayoutItem.IsBoundary(key))
            {
                bool group = ToolbarLayoutItem.IsGroup(key);
                double length = group ? 16 : 1;
                list.Items.Add(new Border
                {
                    Tag = key,
                    Width = IsBottom ? length : 30,
                    Height = IsBottom ? 30 : length,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(group ? 0 : 6),
                    IsHitTestVisible = false,
                    Background = group ? null : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
                });
                continue;
            }
            var item = original.FirstOrDefault(x => x is RimePPT.Controls.ToolbarButton tool
                ? AppSettings.CommandKey(tool.Command) == key : Equals(x.Tag, key));
            if (item is not null) list.Items.Add(item);
        }
    }
}
