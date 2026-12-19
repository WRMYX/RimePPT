using System;
using System.Threading.Tasks;
using System.Threading;
using WinRT;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace RimePPT.Windows;

/// <summary>Transparent composition with bounded UI-thread retries, never a blocking sleep.</summary>
public sealed class TransparentBackdrop : SystemBackdrop
{
    // Windows.UI.Composition needs the system queue, distinct from WinUI's queue.
    [ThreadStatic] private static global::Windows.UI.Composition.Compositor? _compositor;
    [ThreadStatic] private static global::Windows.System.DispatcherQueueController? _controller;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }

    [System.Runtime.InteropServices.DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out IntPtr controller);

    private static void EnsureSystemQueue()
    {
        if (global::Windows.System.DispatcherQueue.GetForCurrentThread() is not null) return;
        var options = new QueueOptions
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<QueueOptions>(),
            ThreadType = 2, // DQTYPE_THREAD_CURRENT
            ApartmentType = 0 // DQTAT_COM_NONE: XAML owns the apartment
        };
        int hr = CreateDispatcherQueueController(options, out var pointer);
        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(hr);
        try { _controller = MarshalInterface<global::Windows.System.DispatcherQueueController>.FromAbi(pointer); }
        finally { if (pointer != IntPtr.Zero) System.Runtime.InteropServices.Marshal.Release(pointer); }
        Core.PresentationDiagnostics.Record("系统调度队列", $"已创建 thread={Environment.CurrentManagedThreadId}");
    }
    private TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _version;
    private Window? _window;
    private FrameworkElement? _root;
    private global::Windows.UI.Composition.CompositionBrush? _brush;
    private bool _closed;

    internal void Attach(Window window)
    {
        _window = window;
        _root = window.Content as FrameworkElement;
        Services.WindowPlumbing.UseTransparentNativeBackground(window);
        window.SystemBackdrop = this;
        if (_root is not null)
        {
            _root.Loaded += OnRootLoaded;
            _root.ActualThemeChanged += OnThemeChanged;
        }
        window.Closed += (_, _) =>
        {
            _closed = true;
            if (_root is not null) { _root.Loaded -= OnRootLoaded; _root.ActualThemeChanged -= OnThemeChanged; }
            _root = null; _window = null; _ready.TrySetResult(false);
        };
    }

    private void OnRootLoaded(object sender, RoutedEventArgs args) => ReapplyWindowBackground();
    private void OnThemeChanged(FrameworkElement sender, object args) => ReapplyWindowBackground();
    private void ReapplyWindowBackground()
    {
        if (_closed || !IsReady || _brush is null || _window is null || !ReferenceEquals(_window.SystemBackdrop, this)) return;
        try
        {
            // Apply through the Window target as well as the island target. This explicitly
            // removes the theme-coloured HWND background after loading or a theme change.
            _window.As<ICompositionSupportsSystemBackdrop>().SystemBackdrop = _brush;
        }
        catch (Exception ex)
        {
            IsReady = false;
            Core.CrashReporter.Report(ex, "transparent-window-background");
            Disconnected?.Invoke();
        }
    }

    internal static async Task WaitForFrameAsync(FrameworkElement root, CancellationToken cancellationToken = default)
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        EventHandler<object> frame = (_, _) =>
        {
            if (root.IsLoaded && root.ActualWidth > 0 && ++frames >= 2) complete.TrySetResult();
        };
        CompositionTarget.Rendering += frame;
        try { await complete.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken); }
        finally { CompositionTarget.Rendering -= frame; }
    }

    public bool IsReady { get; private set; }
    internal event Action? Disconnected;
    internal event Action? Connected;
    public Task<bool> Ready => _ready.Task;

    protected override async void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        int version = ++_version;
        IsReady = false;
        if (_ready.Task.IsCompleted) _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        // Keep compositor creation and target updates on the owning XAML thread.
        foreach (int delay in new[] { 0, 50, 150, 300 })
        {
            if (delay > 0) await Task.Delay(delay);
            if (_closed || version != _version) return;
            try
            {
                if (_window?.DispatcherQueue.HasThreadAccess != true)
                    throw new InvalidOperationException("透明背景未在窗口线程连接。");
                EnsureSystemQueue();
                _compositor ??= new global::Windows.UI.Composition.Compositor();
                _brush = _compositor.CreateColorBrush(default(global::Windows.UI.Color));
                connectedTarget.SystemBackdrop = _brush;
                IsReady = true;
                ReapplyWindowBackground();
                if (!IsReady) throw new InvalidOperationException("透明窗口背景未连接。");
                Core.PresentationDiagnostics.Record("透明背景", "已连接");
                _ready.TrySetResult(true);
                Connected?.Invoke();
                return;
            }
            catch (Exception ex)
            {
                failure = ex;
                if (ex.HResult == unchecked((int)0x80000013)) _compositor = null; // RO_E_CLOSED
                Core.CrashReporter.Log($"transparent backdrop retry: 0x{ex.HResult:X8} {ex.Message}");
            }
        }
        Core.PresentationDiagnostics.Record("透明背景", "连接失败，保持隐藏");
        _ready.TrySetResult(false);
        if (failure is not null) Core.CrashReporter.Report(failure, "transparent-backdrop");
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop connectedTarget)
    {
        ++_version;
        IsReady = false;
        _ready.TrySetResult(false);
        // Avoid the SDK's historical base-disconnect access violation.
        connectedTarget.SystemBackdrop = null;
        _brush = null;
        _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Disconnected?.Invoke();
    }
}
