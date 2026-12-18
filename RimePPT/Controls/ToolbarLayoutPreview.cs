using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RimePPT.Core;
using Windows.UI;

namespace RimePPT.Controls;

internal static class ToolbarLayoutPreview
{
    public static Brush Backdrop(bool dark)
    {
        var brush = new LinearGradientBrush { EndPoint = new global::Windows.Foundation.Point(1, .65) };
        brush.GradientStops.Add(new GradientStop { Color = dark ? Color.FromArgb(255,52,59,73) : Color.FromArgb(255,225,235,249) });
        brush.GradientStops.Add(new GradientStop { Color = dark ? Color.FromArgb(255,32,38,49) : Color.FromArgb(255,148,172,204), Offset = 1 });
        return brush;
    }

    // The Button is only the (invisible) touch target. The blue selection frame is a child Border that
    // hugs the toolbar outline, so enlarging the hit area never adds visible blank space.
    public static Button Position(ToolbarLayout layout)
    {
        bool vertical = layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
        var horizontal = layout switch
        {
            ToolbarLayout.LeftRail or ToolbarLayout.BottomLeft => HorizontalAlignment.Left,
            ToolbarLayout.RightRail or ToolbarLayout.BottomRight => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };
        var verticalAlign = vertical ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var frame = new Border { BorderThickness = new Thickness(3), Padding = new Thickness(3), CornerRadius = new CornerRadius(11),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsHitTestVisible = false,
            HorizontalAlignment = horizontal, VerticalAlignment = verticalAlign };
        var tile = new Button { Content = frame, CornerRadius = new CornerRadius(11), Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = clear, MinWidth = vertical ? 88 : 76, MinHeight = vertical ? 76 : 88,
            HorizontalAlignment = horizontal, VerticalAlignment = verticalAlign,
            HorizontalContentAlignment = horizontal, VerticalContentAlignment = verticalAlign };
        foreach (var key in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled",
            "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
            tile.Resources[key] = clear;
        tile.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(110) };
        return tile;
    }

    public static void SetContent(Button tile, UIElement content) => ((Border)tile.Content).Child = content;
    public static void SetSelected(Button tile, bool selected) => ((Border)tile.Content).BorderBrush =
        new SolidColorBrush(selected ? Microsoft.UI.Colors.DodgerBlue : Microsoft.UI.Colors.Transparent);

    public static UIElement Create(ToolbarLayout layout, AppSettings config, Func<string, ToolbarLayout, (string Glyph, string Label)> describe)
    {
        var keys = config.GetToolbarItemOrder(layout).ToList();
        if (keys.Count == 0) return new FontIcon { Glyph = "\uE710" };
        bool vertical = layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
        var bar = new StackPanel { Spacing = 16, Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal };
        StackPanel? group = null;
        if (config.UseSelectionArrow && config.GetToolbarCommands(layout).Any(c => c is ToolbarCommand.Annotate or ToolbarCommand.Eraser))
            keys.Insert(0, AppSettings.CommandKey(ToolbarCommand.SelectPointer));
        foreach (var key in keys)
        {
            if (ToolbarLayoutItem.IsGroup(key)) { group = null; continue; }
            if (group == null)
            {
                group = new StackPanel { Orientation = bar.Orientation };
                var card = new Grid { CornerRadius = new(8) };
                var surface = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                    "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SolidBackgroundFillColorBaseBrush}'/>");
                surface.Opacity = config.ToolbarBackgroundOpacity / 100d;
                card.Children.Add(surface);
                card.Children.Add(group);
                bar.Children.Add(card);
            }
            if (ToolbarLayoutItem.IsBoundary(key))
            {
                group.Children.Add(new Border { Width = vertical ? 30 : 1, Height = vertical ? 1 : 30, Margin = new Thickness(6),
                    Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] });
                continue;
            }
            var info = describe(key, layout);
            var command = key.StartsWith("launcher:") ? ToolbarCommand.QuickLaunch : Enum.Parse<ToolbarCommand>(key[8..]);
            var tool = new ToolbarButton { Icon = info.Glyph, Label = info.Label, Command = command, MaxWidth = 104 };
            tool.SetShowText(config.ShowToolbarText);
            if (!vertical) tool.SetSquareSize();
            if (command == ToolbarCommand.Pages) tool.SetPageNumber(1,5);
            tool.SetChecked(command == ToolbarCommand.SelectPointer);
            if (command is ToolbarCommand.Undo or ToolbarCommand.Redo) tool.SetEnabled(false);
            group.Children.Add(tool);
        }
        bar.IsHitTestVisible = false;
        return bar;
    }
}
