namespace RimePPT.Core;
public sealed class QuickLaunchEntry
{
    public string Id { get; set; } = System.Guid.NewGuid().ToString("N");
    public ToolbarLayout? PinnedLayout { get; set; }
    public System.Collections.Generic.HashSet<ToolbarLayout>? AdditionalPins { get; set; }
    public bool IsPinned(ToolbarLayout layout) => PinnedLayout == layout || AdditionalPins?.Contains(layout) == true;
    internal void Pin(ToolbarLayout layout, bool enabled)
    {
        if (enabled && !IsPinned(layout))
        {
            if (PinnedLayout is null) PinnedLayout = layout;
            else (AdditionalPins ??= new()).Add(layout);
        }
        if (!enabled)
        {
            if (PinnedLayout == layout) PinnedLayout = null;
            AdditionalPins?.Remove(layout);
        }
    }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}
