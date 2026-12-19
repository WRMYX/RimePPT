using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using RimePPT.Core;
using Windows.Graphics;

namespace RimePPT.Windows;

public sealed partial class ToolbarWindow
{
    // The HWND region is the only thing that separates the visible cards from the (transparent) window
    // envelope and from the gaps between independent groups.
    private bool _masked, _maskedEmpty;
    private bool _hasGroups, _needsRegion, _regionHooked, _regionSuspended;
    private readonly List<RectInt32> _lastGroups = new();

    private void RefreshGroupMask(bool layoutReady = false)
    {
        if (_regionHooked) { RootGrid.LayoutUpdated -= OnGroupLayout; _regionHooked = false; }
        var list = IsBottom ? BottomList : SideList;
        _hasGroups = list.Items.OfType<Border>().Any(b => b.Visibility == Visibility.Visible && b.Tag is string key && ToolbarLayoutItem.IsGroup(key));
        _needsRegion = _hasGroups || _historyCollapsed.Count > 0 || _usingSystemMaterial;
        if (_needsRegion)
        {
            RootGrid.LayoutUpdated += OnGroupLayout;
            _regionHooked = true;
            if (layoutReady) SyncRegion();
            else RootGrid.InvalidateArrange();
        }
        else if (_masked || _maskedEmpty) ApplyGroups(Array.Empty<RectInt32>(), 0);
    }

    // Animations draw outside the steady-state rectangles, so the region is lifted while they run.
    private void SuspendRegion()
    {
        _regionSuspended = true;
        if (_regionHooked) { RootGrid.LayoutUpdated -= OnGroupLayout; _regionHooked = false; }
        if (_masked || _maskedEmpty)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            SetWindowRgn(hwnd, IntPtr.Zero, false);
            _masked = false;
            _maskedEmpty = false;
        }
        _lastGroups.Clear();
    }

    private void OnGroupLayout(object? sender, object e) => SyncRegion();

    // Use pure XAML layout coordinates (card alignment + LayoutInformation.GetLayoutSlot), never
    // TransformToVisual, because TransformToVisual can still include stale Composition Translation
    // right after an animation stops in the same UI frame.
    private void SyncRegion()
    {
        if (_regionSuspended || _closing || !_needsRegion || !RootGrid.IsLoaded || RootGrid.XamlRoot is null) return;
        var card = HostCard();
        var list = IsBottom ? BottomList : SideList;
        double scale = RootGrid.XamlRoot.RasterizationScale;
        double rootW = RootGrid.ActualWidth, rootH = RootGrid.ActualHeight;
        double cardW = card.ActualWidth, cardH = card.ActualHeight;
        if (rootW <= 0 || rootH <= 0) return;

        bool anyVisible = list.Items.OfType<FrameworkElement>().Any(item =>
            item.Visibility == Visibility.Visible && !(item is Border { Tag: string k } && ToolbarLayoutItem.IsGroup(k)));
        if (!anyVisible || cardW <= 0 || cardH <= 0)
        {
            if (_regionHooked) { RootGrid.LayoutUpdated -= OnGroupLayout; _regionHooked = false; }
            if (!anyVisible && !_maskedEmpty) ApplyEmptyRegion();
            return;
        }

        double cardX = card.HorizontalAlignment switch
        {
            HorizontalAlignment.Right => rootW - cardW,
            HorizontalAlignment.Center => (rootW - cardW) / 2,
            _ => 0
        };
        double cardY = card.VerticalAlignment switch
        {
            VerticalAlignment.Bottom => rootH - cardH,
            VerticalAlignment.Center => (rootH - cardH) / 2,
            _ => 0
        };

        var groups = new List<RectInt32>();
        if (!_hasGroups)
        {
            int left = (int)Math.Floor(cardX * scale);
            int top = (int)Math.Floor(cardY * scale);
            int right = (int)Math.Ceiling((cardX + cardW) * scale);
            int bottom = (int)Math.Ceiling((cardY + cardH) * scale);
            groups.Add(new RectInt32(left, top, right - left, bottom - top));
        }
        else
        {
            bool split = true;
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (list.Items[i] is FrameworkElement { Visibility: Visibility.Collapsed }) continue;
                if (list.Items[i] is Border { Tag: string key } && ToolbarLayoutItem.IsGroup(key))
                {
                    split = true;
                    continue;
                }
                if (list.Items[i] is not FrameworkElement item || item.ActualWidth <= 0 || item.ActualHeight <= 0) return;
                var slot = LayoutInformation.GetLayoutSlot(item);
                double x = cardX + slot.X;
                double y = cardY + slot.Y;
                int left = (int)Math.Floor(x * scale);
                int top = (int)Math.Floor(y * scale);
                int right = (int)Math.Ceiling((x + item.ActualWidth) * scale);
                int bottom = (int)Math.Ceiling((y + item.ActualHeight) * scale);
                if (!split)
                {
                    var last = groups[^1];
                    // A wrap starts a new visible segment on the next row or column.
                    if (IsBottom ? top < last.Y + last.Height - 1 : left < last.X + last.Width - 1)
                    {
                        left = Math.Min(left, last.X);
                        top = Math.Min(top, last.Y);
                        right = Math.Max(right, last.X + last.Width);
                        bottom = Math.Max(bottom, last.Y + last.Height);
                        groups.RemoveAt(groups.Count - 1);
                    }
                }
                groups.Add(new RectInt32(left, top, right - left, bottom - top));
                split = false;
            }
        }

        if (_regionHooked) { RootGrid.LayoutUpdated -= OnGroupLayout; _regionHooked = false; }
        if (groups.Count > 0)
        {
            if (_maskedEmpty || !_lastGroups.SequenceEqual(groups)) ApplyGroups(groups, (int)Math.Round(16 * scale));
        }
        else if (!_maskedEmpty) ApplyEmptyRegion();
    }

    // Nothing visible: an empty region also lets every click fall through to the slide.
    private void ApplyEmptyRegion()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(hwnd, region, true) == 0) { DeleteObject(region); return; }
        _masked = false;
        _maskedEmpty = true;
        _lastGroups.Clear();
    }

    // The HWND region clips rendering and hit testing, including clicks into other processes.
    private void ApplyGroups(IReadOnlyList<RectInt32> groups, int diameter)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        IntPtr region = IntPtr.Zero;
        try
        {
            foreach (var rect in groups)
            {
                var part = CreateRoundRectRgn(rect.X, rect.Y, rect.X + rect.Width + 1, rect.Y + rect.Height + 1, diameter, diameter);
                if (part == IntPtr.Zero) throw new InvalidOperationException("无法创建工具栏分组区域");
                if (region == IntPtr.Zero) region = part;
                else
                {
                    try { if (CombineRgn(region, region, part, 2) == 0) throw new InvalidOperationException("无法合并工具栏分组"); }
                    finally { DeleteObject(part); }
                }
            }
            if (SetWindowRgn(hwnd, region, true) == 0) throw new InvalidOperationException("无法设置工具栏分组");
            region = IntPtr.Zero; // Ownership transferred to Windows.
            _masked = groups.Count > 0;
            _maskedEmpty = false;
            _lastGroups.Clear();
            _lastGroups.AddRange(groups);
        }
        catch (Exception ex)
        {
            SetWindowRgn(hwnd, IntPtr.Zero, true);
            _masked = false;
            _maskedEmpty = false;
            _lastGroups.Clear();
            CrashReporter.Report(ex, "toolbar-region");
        }
        finally { if (region != IntPtr.Zero) DeleteObject(region); }
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int x, int y, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr first, IntPtr second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
