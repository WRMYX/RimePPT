using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;
using RimePPT.Core;
using RimePPT.Windows;

namespace RimePPT;

public partial class App
{
    private readonly Dictionary<ToolbarLayout, ToolbarWindow> _preparedToolbars = new();
    private AnnotationWindow? _preparedAnnotation;
    private string? _preparedSignature;
    private int _preparationVersion;

    private ToolbarWindow CreatePresentationToolbar(ToolbarLayout layout)
    {
        var toolbar = new ToolbarWindow(layout, AppSettings.Instance.GetToolbarCommands(layout));
        toolbar.ToolbarClicked += OnToolbarClicked;
        toolbar.ToolSettingsRequested += OpenToolSettings;
        toolbar.ApplySettings();
        return toolbar;
    }

    private async System.Threading.Tasks.Task RecyclePresentationToolbarsAsync()
    {
        if (WhiteboardWindow.IsOpen || _presenting is DebugPresentationController)
        {
            CloseAllToolbars();
            return;
        }
        CancelToolbarEntrances();
        _onboarding.Stop();
        var previous = ActiveToolbars.ToArray();
        ActiveToolbars.Clear();
        var session = _showCancellation;
        int version = _preparationVersion;
        string signature = ToolbarSettingsSignature();
        var retired = await System.Threading.Tasks.Task.WhenAll(previous.Select(t => t.RetireAsync()));
        bool reuse = ReferenceEquals(session, _showCancellation) && version == _preparationVersion &&
            !WhiteboardWindow.IsOpen && ActiveToolbars.Count == 0 && signature == ToolbarSettingsSignature();
        for (int i = 0; i < previous.Length; i++)
        {
            if (!retired[i]) continue;
            var toolbar = previous[i];
            if (reuse && toolbar.OrderedCommands.SequenceEqual(AppSettings.Instance.GetToolbarCommands(toolbar.Layout)) &&
                toolbar.ExtraConfiguration == ToolbarWindow.ExtrasSignature(toolbar.Layout) &&
                _preparedToolbars.TryAdd(toolbar.Layout, toolbar))
            {
                _preparedSignature = signature;
                toolbar.ApplySettings();
            }
            else toolbar.Dismiss();
        }
        PresentationDiagnostics.Record("复用工具栏", _preparedToolbars.Count.ToString());
    }

    private void PreparePresentationToolbars()
    {
        if (_dispatcher is null || ActiveToolbars.Count > 0 || WhiteboardWindow.IsOpen) return;
        string signature = ToolbarSettingsSignature();
        if (_preparedSignature == signature && _preparedAnnotation is not null) return;
        if (_preparedSignature != signature) DiscardPreparedToolbars();
        _preparedSignature = signature;
        int version = _preparationVersion;
        var layouts = new Queue<ToolbarLayout>(AppSettings.Instance.GetEnabledToolbarLayouts()
            .Where(layout => !_preparedToolbars.ContainsKey(layout))
            .Where(layout => AppSettings.Instance.GetToolbarCommands(layout).Count > 0 ||
                AppSettings.Instance.QuickLaunchEntries.Any(entry => entry.IsPinned(layout))));
        void PrepareInk()
        {
            if (version != _preparationVersion || _presenting is not null || WhiteboardWindow.IsOpen || _preparedAnnotation is not null) return;
            try
            {
                _preparedAnnotation = new AnnotationWindow(SessionInk);
                _preparedAnnotation.Prewarm();
            }
            catch (Exception ex)
            {
                _preparedAnnotation?.Close();
                _preparedAnnotation = null;
                CrashReporter.Report(ex, "annotation-warmup");
            }
        }
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PrepareInk);
        async void PrepareNext()
        {
            if (version != _preparationVersion || ActiveToolbars.Count > 0 || WhiteboardWindow.IsOpen) return;
            if (!layouts.TryDequeue(out var layout))
            {
                try
                {
                    CrashReporter.Log("toolbar warmup: created, count=" + _preparedToolbars.Count + ", annotation=" + _preparedAnnotation?.IsReady);
                    var arrows = new Queue<ToolbarWindow>(_preparedToolbars.Values);
                    async void WarmNextArrow()
                    {
                        if (version != _preparationVersion || ActiveToolbars.Count > 0 || !arrows.TryDequeue(out var toolbar)) return;
                        try { await toolbar.PrewarmToolArrowAsync(); }
                        catch (Exception ex) { CrashReporter.Report(ex, "tool-arrow-warmup"); }
                        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, WarmNextArrow);
                    }
                    _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, WarmNextArrow);
                }
                catch (Exception ex) { CrashReporter.Report(ex, "toolbar-arrow-preparation"); }
                return;
            }
            try
            {
                var toolbar = CreatePresentationToolbar(layout);
                _preparedToolbars[layout] = toolbar;
                _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PrepareNext);
                try { await toolbar.PrewarmAsync(); }
                catch (Exception ex) { CrashReporter.Report(ex, "toolbar-native-warmup"); }
                if (version != _preparationVersion || ActiveToolbars.Count > 0) return;
                CrashReporter.Log($"toolbar warmup: composed layout={layout}");
            }
            catch (Exception ex) { DiscardPreparedToolbars(); CrashReporter.Report(ex, "toolbar-warmup"); }
        }
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, PrepareNext);
    }

    private ToolbarWindow TakePreparedToolbar(ToolbarLayout layout)
    {
        if (_preparedToolbars.Remove(layout, out var toolbar))
        {
            if (!toolbar.IsWarming) return toolbar;
            toolbar.Dismiss();
        }
        return CreatePresentationToolbar(layout);
    }

    private void DiscardPreparedToolbars()
    {
        _preparationVersion++;
        foreach (var toolbar in _preparedToolbars.Values) toolbar.Dismiss();
        _preparedToolbars.Clear();
        _preparedAnnotation?.Close();
        _preparedAnnotation = null;
        _preparedSignature = null;
    }
}
