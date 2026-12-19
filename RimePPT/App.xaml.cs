using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RimePPT.Core;
using RimePPT.Core.Ink;
using RimePPT.Services;
using RimePPT.Windows;

namespace RimePPT
{
    /// <summary>
    /// 应用组合根：持有演示控制器与托盘，编排工具条/批注层/墨迹持久化
    /// 随放映事件的生命周期。控制器事件可能来自 COM 线程，统一 marshal 到 UI 线程。
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;
        private System.Threading.Mutex? _singleInstance;
        private DispatcherQueue? _dispatcher;
        private IPresentationController? _presenting;
        private System.Threading.CancellationTokenSource? _showCancellation;
        private bool _navigating;
        private int _toolSelectionVersion;
        private AnnotationWindow? _annotation;
        private PromptWindow? _promptWindow;
        private ToolsMenuWindow? _toolsMenu;
        private BlackoutWindow? _blackout;
        private TimerWindow? _timer;
        private Microsoft.UI.Windowing.DisplayArea? _showArea;
        private bool _annotating;
        private bool _erasing;
        private bool _inkDirty;      // 本次放映墨迹有变化（含擦除，加载恢复的不算）
        private bool _saveSettled;   // 保存询问已处理过，避免重复弹窗
        private InkBackendCoordinator? _backend;
        private PenPickerWindow? _picker;
        private bool _settingsPending, _settingsApplying;
        private string? _toolbarSettingsSnapshot, _nativeColorSnapshot;
        private SlideNavigatorWindow? _navigator;
        private SpotlightWindow? _spotlight;
        private int _toolTransitionVersion;
        private static App? _instance;
        private readonly ToolbarOnboardingSession _onboarding = new();
        private bool _inkLoadChecked;
        public static bool ResetToolbarOnboarding()
        {
            if (!OnboardingState.TryReset()) return false;
            if (_instance is { } app)
            {
                app._onboarding.Stop();
                if (ActiveToolbars.Count > 0) _ = app._onboarding.StartAsync(ActiveToolbars.ToArray());
            }
            return true;
        }
        public static InkBackend EffectiveInkBackend => _instance?._backend?.EffectiveBackend ?? AppSettings.Instance.InkBackend;
        public static string InkBackendStatus => _instance?._backend?.Status ?? (AppSettings.Instance.InkBackend == InkBackend.Native ? "PowerPoint 原生（需正在放映）" : "RimePPT 自研");
        public static async Task ClearInkAsync()
        {
            if (_instance?._backend is not { } backend) return;
            try { await backend.ClearCurrentSlideAsync(); }
            catch (Exception ex) { await _instance.ShowPromptAsync(_instance._showArea, "无法清屏", ex.Message, "确定", "关闭"); }
        }
        private NativeTrayIcon? _trayIcon;
        private TrayMenuWindow? _trayMenu;

        /// <summary>当前存活的工具条浮窗集合。</summary>
        public static List<ToolbarWindow> ActiveToolbars { get; } = new();

        /// <summary>本次放映会话的墨迹（页码 → 笔画）。</summary>
        public static Dictionary<int, List<StrokeData>> SessionInk { get; } = new();
        private bool _exporting;
        public static async Task ExportBoardAsync(Window owner)
        {
            var app = _instance;
            if (app is null || app._exporting) return;
            var controller = app._presenting;
            app._annotation?.FinishInput();
            if (controller is null || !SessionInk.Values.Any(s => s.Count > 0))
            {
                await app.ShowPromptAsync(app._showArea, "没有可导出的板书", "请先在放映中使用 RimePPT 自研笔迹书写。PowerPoint 原生笔迹由 Office 管理。", "知道了", "关闭"); return;
            }
            app._exporting = true;
            try
            {
                var snapshot = SessionInk.ToDictionary(p => p.Key, p => p.Value.Select(s => new StrokeData { Id = s.Id, SlideIndex = s.SlideIndex, Argb = (byte[])s.Argb.Clone(), ThicknessDips = s.ThicknessDips, LineStyle = s.LineStyle, Dots = s.Dots.Select(d => new StrokeData.Dot { X = d.X, Y = d.Y }).ToList() }).ToList());
                var viewport = app._annotation?.CurrentViewport ?? new InkViewport(1920, 1080);
                var picker = new global::Windows.Storage.Pickers.FolderPicker(); picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                var destination = await picker.PickSingleFolderAsync(); if (destination is null) return;
                string folder = await BoardExportService.ExportAsync(controller, snapshot, viewport, destination.Path);
                await global::Windows.System.Launcher.LaunchFolderAsync(await global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(folder));
            }
            catch (Exception ex) { CrashReporter.Report(ex, "board-export"); await app.ShowPromptAsync(app._showArea, "导出未完成", ex.Message, "知道了", "关闭"); }
            finally { app._exporting = false; }
        }
        public static async Task ShowToolbarGuideAsync(bool complete = true)
        {
            if (_instance is not { } app) return;
            if (ActiveToolbars.Count == 0)
            {
                await app.ShowPromptAsync(app._showArea, "放映时查看指南", "请先开始放映，或在调试页面启动模拟放映。指南会围绕实际工具栏按钮展开。", "知道了", "关闭");
                return;
            }
            await app._onboarding.StartAsync(ActiveToolbars.ToArray(), force: true, complete: complete);
        }

        /// <summary>真实 PowerPoint 控制器（应用启动即开始轮询）。</summary>
        public static PowerPointController PowerPoint { get; } = new();
        public static WpsPresentationController Wps { get; } = new();

        /// <summary>调试模拟控制器（无 Office 时验收用）。</summary>
        public static DebugPresentationController Debug { get; } = new();

        /// <summary>主窗口（托盘“显示主面板”用）。</summary>
        public static Window? Main { get; private set; }

        /// <summary>工具条主题选择：由设置窗口控制（兼容旧入口）。</summary>
        public static ElementTheme ToolbarTheme
        {
            get => AppSettings.Instance.Theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
            set
            {
                AppSettings.Instance.Theme = value switch
                {
                    ElementTheme.Light => "light",
                    ElementTheme.Dark => "dark",
                    _ => "auto",
                };
                AppSettings.Instance.Save();
            }
        }

        public App()
        {
            StartupDiagnostics.Mark("app.resources.begin");
            InitializeComponent(); _instance = this;
            StartupDiagnostics.Mark("app.resources.end");
            StartupDiagnostics.RecordIdentity();
        }

        internal static bool HasToolbarIconFont { get; private set; } = true;
        private bool _toolbarFontNoticeShown;

        private static bool DetectToolbarIconFont()
        {
            try
            {
                using var installed = new System.Drawing.Text.InstalledFontCollection();
                var families = installed.Families;
                try { return families.Any(f => f.Name.Equals("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase)); }
                finally { foreach (var family in families) family.Dispose(); }
            }
            catch (Exception ex)
            {
                CrashReporter.Log($"toolbar font detection failed: {ex.Message}");
                return true;
            }
        }

        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // 全局异常兜底最先就位：任何线程的未处理异常都要落日志并可见，
            // 而不是无提示消失（"后台都没了"）
            StartupDiagnostics.Mark("app.launch.begin");
            CrashReporter.Init();

            // 单实例保护：主窗口是隐藏锚点，托盘图标是唯一可见入口，
            // 用户极易误以为未启动而再次拉起——第二个实例直接退出
            _singleInstance = new System.Threading.Mutex(true, @"Local\RimePPT.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                Environment.Exit(0);
                return;
            }

            _dispatcher = DispatcherQueue.GetForCurrentThread();
            // 首次使用先持久化待展示状态，之后即使设置文件生成仍保留引导资格。
            if (OnboardingState.ShouldShow()) OnboardingState.TryArmFreshUser();
            StartupDiagnostics.Mark("settings.load.begin");
            AppSettings.Load();
            HasToolbarIconFont = DetectToolbarIconFont();
            StartupDiagnostics.Mark("settings.load.end");
            if (AppSettings.IsFreshInstallation)
            {
                SettingsWindow.MarkInitialHighlights();
                AppSettings.Instance.Persist();
            }
            _toolbarSettingsSnapshot = ToolbarSettingsSignature();
            AppSettings.SettingsChanged += (_, _) => QueueSettingsRefresh();

            PowerPoint.ShowStarted += OnShowStarted;
            PowerPoint.ShowEnded += OnShowEnded;
            PowerPoint.SlideChanged += OnSlideChanged;
            Debug.ShowStarted += OnShowStarted;
            Debug.ShowEnded += OnShowEnded;
            Debug.SlideChanged += OnSlideChanged;
            StartupDiagnostics.Mark("powerpoint.start.begin");
            PowerPoint.Start();
            StartupDiagnostics.Mark("powerpoint.start.end");
            Wps.ShowStarted += OnShowStarted; Wps.ShowEnded += OnShowEnded; Wps.SlideChanged += OnSlideChanged;
            Wps.Start();
            StartupDiagnostics.Mark("controllers.started");

            // 诊断入口：RimePPT.exe --crash-test 模拟后台线程致命异常，
            // 验证报错弹窗与退出路径
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (string.Equals(a, "--crash-test", StringComparison.OrdinalIgnoreCase))
                {
                    var timer = new System.Threading.Timer(_ =>
                        throw new InvalidOperationException("crash-test: 模拟后台线程致命异常"),
                        null, 3000, System.Threading.Timeout.Infinite);
                    GC.KeepAlive(timer);
                    break;
                }
            }

            // MainWindow 仅为隐藏的应用锚点（托盘与设置窗承载全部交互）
            StartupDiagnostics.Mark("anchor.begin");
            _window = new MainWindow();
            StartupDiagnostics.Mark("anchor.end");
            InitializeTray();
            StartupDiagnostics.Mark("tray.ready");
            CrashReporter.Log("startup: tray initialized");
            // Registry migration/JSON persistence may complete synchronously even in an async
            // method. Let the tray and first settings frame become available before this work.
            _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                StartupDiagnostics.Mark("startup-registration.begin");
                try
                {
                    await Startup.InitializeAsync(AppSettings.Instance, AppSettings.IsFreshInstallation);
                    await SettingsWindow.RefreshStartupStatusIfOpenAsync();
                }
                catch (Exception ex) { CrashReporter.Report(ex, "startup-registration-deferred"); }
                finally { StartupDiagnostics.Mark("startup-registration.end"); }
            });

            // 自动化/排障入口：RimePPT.exe --settings 直接打开设置窗口
            string[] cliArgs = Environment.GetCommandLineArgs();
            foreach (string a in cliArgs)
            {
                if (string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase))
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        StartupDiagnostics.Mark("settings.open.begin");
                        try { SettingsWindow.Open(); }
                        catch (Exception ex) { CrashReporter.Report(ex, "startup-settings"); }
                        finally { StartupDiagnostics.Mark("settings.open.end"); }
                    });
                    break;
                }
            }

            PreparePresentationToolbars();
            StartupDiagnostics.Mark("launch.queued");
            _ = CheckGitHubUpdatesAtStartupAsync();
            // 独立预览诊断入口，不读写课件或墨迹，用于验证原生询问框。
            var promptPreview = cliArgs.FirstOrDefault(a => a.StartsWith("--prompt-preview=", StringComparison.OrdinalIgnoreCase));
            if (promptPreview is not null)
                _dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        bool load = promptPreview.EndsWith("=load", StringComparison.OrdinalIgnoreCase);
                        var choice = await ShowPromptAsync(DisplayArea.Primary, load ? "打开已保存的墨迹" : "保存墨迹",
                            load ? "发现这个课件之前保存的批注墨迹。是否打开并恢复到对应页面？" : "本次放映的批注墨迹是否保存到本地，以便下次打开课件时恢复？",
                            load ? "打开" : "保存", load ? "不打开" : "不保存", "删除墨迹");
                        CrashReporter.Log($"prompt preview result: {choice}");
                    }
                    catch (Exception ex) { CrashReporter.Report(ex, "prompt-preview"); }
                });
        }

        // ———— 放映事件 ————

        private void OnShowStarted(object? sender, EventArgs e)
        {
            // TryEnqueue 回调是 async void 语义：体内异常会直接杀死进程，
            // 必须整体兜住（"莫名退出"的最大嫌疑入口）
            long? controllerSession = (sender as PowerPointController)?.SessionVersion;
            long detected = System.Diagnostics.Stopwatch.GetTimestamp();
            CrashReporter.Log("show-started: event received");
            _dispatcher?.TryEnqueue(async () =>
            {
                try
                {
                    if (sender is not IPresentationController controller || !controller.IsPresenting) return;
                    if (sender is PowerPointController ppt && ppt.SessionVersion != controllerSession) return;
                    PresentationDiagnostics.Record("UI 调度", "开始处理放映");
                    await OnShowStartedCore(sender!, detected, controllerSession);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    CrashReporter.Report(ex, "show-started");
                }
            });
        }

        private long? _powerPointShowVersion;
        private async Task OnShowStartedCore(object sender, long detected, long? controllerSession)
        {
            // A new show may replace an old one while the UI thread is constructing XAML.
            if (_presenting is { IsPresenting: true } &&
                (!ReferenceEquals(sender, _presenting) || ActiveToolbars.Count > 0 && _powerPointShowVersion == controllerSession)) return;
            _powerPointShowVersion = controllerSession;
            _showCancellation?.Cancel();
            _showCancellation?.Dispose();
            var sessionCancellation = _showCancellation = new System.Threading.CancellationTokenSource();
            var sessionToken = sessionCancellation.Token;
            bool CurrentSession() => !sessionToken.IsCancellationRequested && ReferenceEquals(_presenting, sender)
                && (sender is not PowerPointController source || source.IsPresenting && source.SessionVersion == controllerSession);
            CloseAllToolbars();
            ClosePrompt();
            CloseAnnotation();
            CloseToolsMenu();
            CloseBlackout();
            CloseTimer();
            SessionInk.Clear();
            _annotating = false;
            _erasing = false;
            _inkDirty = false;
            _saveSettled = false;
            _presenting = (IPresentationController)sender;
            _inkLoadChecked = false;

                ToolbarLayout[] layouts = sender is DebugPresentationController debug
                    ? debug.DebugLayouts
                    : AppSettings.Instance.GetEnabledToolbarLayouts();

                DisplayArea area = sender is PowerPointController ppt
                    ? WindowPlumbing.GetDisplayAreaFromHwnd(ppt.ShowWindowHandle) ?? DisplayArea.Primary
                    : DisplayArea.Primary;
                _showArea = area;

                var visibleLayouts = layouts.Where(x => AppSettings.Instance.GetToolbarCommands(x).Count > 0 || AppSettings.Instance.QuickLaunchEntries.Any(e => e.IsPinned(x))).ToArray();
                if (!CurrentSession()) return;

                if (_preparedSignature != ToolbarSettingsSignature()) DiscardPreparedToolbars();
                var entering = new List<ToolbarWindow>();
                foreach (var layout in visibleLayouts)
                {
                    if (!CurrentSession()) return;
                    var toolbar = TakePreparedToolbar(layout);
                    toolbar.FirstFrameVisible += (_, _) => PresentationDiagnostics.Record("工具栏首帧", $"{layout} elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(detected).TotalMilliseconds:F1}ms");
                    ActiveToolbars.Add(toolbar);
                    entering.Add(toolbar);
                }
                if (!CurrentSession()) return;
                PresentationDiagnostics.Record("工具栏构建完成", $"{entering.Count} elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(detected).TotalMilliseconds:F1}ms");
                var desiredBackend = AppSettings.Instance.InkBackend;
                bool native = sender is PowerPointController && desiredBackend == InkBackend.Native;
                Task<bool>? entranceTask = null;
                if (native)
                    foreach (var toolbar in entering)
                        toolbar.UpdatePresentation(_presenting.CurrentSlide, _presenting.SlideCount, false, false);
                bool unavailable = false;
                var annotation = _preparedAnnotation ?? new AnnotationWindow(SessionInk);
                _preparedAnnotation = null;
                DiscardPreparedToolbars();
                for (int attempt = 0; ; attempt++)
                {
                    _annotation = annotation;
                    if (native)
                    {
                        _backend = new InkBackendCoordinator(_presenting, annotation, sessionToken);
                        try { await _backend.SwitchBackendAsync(desiredBackend); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            CrashReporter.Report(ex, "native-pointer-start");
                            native = false;
                        }
                        if (!CurrentSession()) return;
                        if (native) entranceTask ??= ShowToolbarsInOrderAsync(entering, area);
                    }
                    // Release pointer capture and submit the stroke before laying out companion windows.
                    bool refreshQueued = false;
                    annotation.InkChanged += (source, _) =>
                    {
                        if (!CurrentSession() || !ReferenceEquals(source, _annotation)) return;
                        _inkDirty = true;
                        if (refreshQueued) return;
                        refreshQueued = annotation.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            refreshQueued = false;
                            if (CurrentSession() && ReferenceEquals(source, _annotation) && !WhiteboardWindow.IsOpen)
                                SyncPresentationControls();
                        });
                    };
                    annotation.CompanionsRaise = RaiseCompanions;
                    annotation.InputFinished = () => RestorePresentationFocus("批注输入结束");
                    WindowPlumbing.KeepBelowAnchor(annotation, () => WindowPlumbing.GetLowestVisibleTopmost(ActiveToolbars));
                    bool ready;
                    try { ready = await annotation.ShowOnAsync(area, sessionToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        CrashReporter.Report(ex, "annotation-start");
                        ready = false;
                    }
                    if (!CurrentSession()) return;
                    if (ready) break;

                    if (attempt == 1)
                    {
                        unavailable = true;
                        annotation.AppWindow.Hide();
                        break;
                    }

                    CrashReporter.Log("annotation startup: retrying after initialization failure");
                    CloseAnnotation();
                    await InkFrameSignal.WaitForRetryAsync(sessionToken);
                    if (!CurrentSession()) return;
                    annotation = new AnnotationWindow(SessionInk);
                }

                annotation.RenderingFailed += async (_, message) =>
                {
                    if (!CurrentSession() || !ReferenceEquals(_annotation, annotation)) return;
                    _annotating = false; _erasing = false; SyncAnnotationChecks();
                    try { await ShowPromptAsync(area, "批注暂不可用", message, "确定", "关闭"); }
                    catch (Exception ex) { CrashReporter.Report(ex, "annotation-failure-prompt"); }
                };
                annotation.SetActiveSlide(_presenting.CurrentSlide);
                foreach (var toolbar in entering)
                    toolbar.UpdatePresentation(_presenting.CurrentSlide, _presenting.SlideCount, false, false);
                // A fresh Rime coordinator needs no Office pointer round trip.
                if (!native) _backend = new InkBackendCoordinator(_presenting, _annotation, sessionToken);
                SyncAnnotationChecks();
                if (!CurrentSession()) return;
                if (!native && (unavailable || !annotation.IsReady))
                {
                    foreach (var toolbar in entering) toolbar.SetInkAvailable(false);
                    entranceTask = ShowToolbarsInOrderAsync(entering, area);
                    await ShowPromptAsync(area, "批注暂不可用",
                        "透明绘制层自动重试后仍未能初始化。工具栏仍可用于翻页和退出。", "确定", "关闭");
                    if (!CurrentSession()) return;
                }
                else
                {
                    PresentationDiagnostics.Record("笔迹后端就绪", $"{_backend!.EffectiveBackend} elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(detected).TotalMilliseconds:F1}ms");
                    entranceTask ??= ShowToolbarsInOrderAsync(entering, area);
                }

                // 墨迹持久化：放映开始时询问是否加载之前保存的墨迹
                await LoadSessionInkWhenAvailableAsync();
                if (!CurrentSession()) return;
                if (!await entranceTask || !CurrentSession()) return;
                CrashReporter.Log("show-started: toolbar entrance completed");
                if (!HasToolbarIconFont && !_toolbarFontNoticeShown && entering.Count > 0 && !WhiteboardWindow.IsOpen)
                {
                    _toolbarFontNoticeShown = true;
                    var result = await ShowPromptAsync(area, "缺少工具栏图标字体",
                        "系统未安装 Segoe Fluent Icons，工具栏将显示文字。安装微软提供的字体后，重启 RimePPT 生效。",
                        "前往微软下载", "稍后");
                    if (!CurrentSession()) return;
                    if (result == PromptResult.Primary)
                        await global::Windows.System.Launcher.LaunchUriAsync(new Uri("https://learn.microsoft.com/en-us/windows/apps/design/downloads/#fonts"));
                    if (!CurrentSession()) return;
                }
                if (WhiteboardWindow.IsOpen) SetWhiteboardMode(true);
                else _ = _onboarding.StartAsync(ActiveToolbars.ToArray());
        }

        private void OnSlideChanged(object? sender, int slide)
        {
            Log($"slide changed -> {slide}");
            _dispatcher?.TryEnqueue(async () =>
            {
                try
                {
                    if (sender != _presenting) return;
                    _spotlight?.Close(); _spotlight = null;
                    _annotation?.SetActiveSlide(slide);
                    if (!WhiteboardWindow.IsOpen) SyncPresentationControls();
                    RaiseCompanions();
                    _navigator?.RefreshPresentation();
                    await LoadSessionInkWhenAvailableAsync();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    CrashReporter.Report(ex, "slide-changed");
                }
            });
        }

        private async Task LoadSessionInkWhenAvailableAsync()
        {
            if (_inkLoadChecked || _annotation is null || _backend is null || _showCancellation is null || _showArea is null) return;
            var path = _presenting?.ShowFilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            _inkLoadChecked = true;
            // Late COM metadata must not replace ink already written during fast startup.
            if (_inkDirty) return;
            await HandleInkLoadAsync(path, _showArea, _showCancellation.Token);
        }

        private void OnShowEnded(object? sender, SlideEndedReason reason)
        {
            long? endedVersion = (sender as PowerPointController)?.SessionVersion;
            _dispatcher?.TryEnqueue(async () =>
            {
                if (!ReferenceEquals(sender, _presenting)) return;
                if (sender is PowerPointController ppt && (ppt.IsPresenting || ppt.SessionVersion != endedVersion)) return;
                try
                {
                    await OnShowEndedCore();
                }
                catch (Exception ex)
                {
                    CrashReporter.Report(ex, "show-ended");
                }
            });
        }

        private async Task OnShowEndedCore()
        {
            _showCancellation?.Cancel();
            var endedSession = _showCancellation;
            var path = _presenting?.ShowFilePath;
            _toolTransitionVersion++;
            _backend = null;
            _navigator?.Close(); _navigator = null; _spotlight?.Close(); _spotlight = null;

            var retirement = RecyclePresentationToolbarsAsync();
            CloseAnnotation();
            ClosePenChevron();
            CloseToolsMenu();
            CloseBlackout();
            CloseTimer();
            ClosePrompt(); // 退出放映时关闭仍在等待的加载询问窗
            AppSettings.Instance.ResetPenDefaults();
            AppSettings.Instance.Save();

            // 兜底：不是通过工具条“退出”结束的放映（如按 Esc），
            // 若有新书写的墨迹，结束后仍询问一次
            if (!_saveSettled && _inkDirty && !string.IsNullOrEmpty(path))
            {
                _saveSettled = true;
                var snapshot = new Dictionary<int, List<StrokeData>>(SessionInk);
                var result = await ShowSavePromptAsync(snapshot);
                if (result == PromptResult.Primary)
                {
                    await SaveInkAsync(path, snapshot);
                }
                else if (result == PromptResult.Delete)
                {
                    await InkStore.DeleteAsync(await InkStore.HashFileAsync(path));
                }
            }

            await retirement;
            if (!ReferenceEquals(endedSession, _showCancellation)) return;
            SessionInk.Clear();
            _annotating = false;
            _erasing = false;
            _inkDirty = false;
            _presenting = null;
            if (WhiteboardWindow.IsOpen) SetWhiteboardMode(true);
            else PreparePresentationToolbars();
        }

        // ———— 工具条命令 ————

        private async void OnToolbarClicked(object? sender, ToolbarCommand command)
        {
            if (AppSettings.Instance.UseSelectionArrow && sender is ToolbarWindow toolbar
                && command is ToolbarCommand.Annotate or ToolbarCommand.Eraser)
            {
                bool alreadySelected = WhiteboardWindow.IsOpen
                    ? WhiteboardWindow.IsToolSelected(command)
                    : _annotating && _erasing == (command == ToolbarCommand.Eraser);
                if (alreadySelected)
                {
                    RefreshToolbarToolSelection();
                    OpenToolSettings(toolbar, command);
                    return;
                }
            }
            if (WhiteboardWindow.IsOpen && sender is ToolbarWindow boardToolbar)
            {
                try { await WhiteboardWindow.HandleCommandAsync(command, boardToolbar); }
                catch (Exception ex) { CrashReporter.Report(ex, "whiteboard-command"); }
                return;
            }
            if (_onboarding.TryPreviewCommand(command)) return;
            var controller = _presenting;
            if (controller is null)
            {
                return;
            }

            try
            {
                Log($"toolbar click: {command}");
                switch (command)
                {
                    case ToolbarCommand.Spotlight: await OpenSpotlightAsync(); break;
                    case ToolbarCommand.Blackout: await ToggleBlackoutAsync(); break;
                    case ToolbarCommand.Timer: ToggleTimer((ToolbarWindow)sender!); break;
                    case ToolbarCommand.Export: await ExportBoardAsync((ToolbarWindow)sender!); break;
                    case ToolbarCommand.Whiteboard: WhiteboardWindow.Open(); break;
                    case ToolbarCommand.QuickLaunch: OpenQuickLaunch((ToolbarWindow)sender!); break;
                    case ToolbarCommand.Prev:
                        await controller.PreviousAsync();
                        RestorePresentationFocus("翻页");
                        RaiseCompanions();
                        break;
                    case ToolbarCommand.Next:
                        if (_navigating) break;
                        _navigating = true;
                        try
                        {
                            int originalSlide = controller.CurrentSlide;
                            var token = _showCancellation?.Token ?? System.Threading.CancellationToken.None;
                            token.ThrowIfCancellationRequested();
                            if (ReferenceEquals(controller, _presenting) && controller.CurrentSlide == originalSlide) await controller.NextAsync();
                        }
                        finally { _navigating = false; }
                        RestorePresentationFocus("翻页");
                        RaiseCompanions();
                        break;
                    case ToolbarCommand.ExitShow:
                    {
                        _annotation?.FinishInput();
                        // 先询问保存（有新书写的墨迹时），选择后再真正退出放映。
                        // 弹窗前先拍快照：等待期间会话可能被清空，保存只写快照
                        if (_inkDirty && !_saveSettled &&
                            controller is PowerPointController ppt &&
                            !string.IsNullOrEmpty(ppt.ShowFilePath))
                        {
                            _saveSettled = true;
                            var snapshot = new Dictionary<int, List<StrokeData>>(SessionInk);
                            var result = await ShowSavePromptAsync(snapshot);
                            if (result == PromptResult.Primary)
                            {
                                await SaveInkAsync(ppt.ShowFilePath, snapshot);
                            }
                            else if (result == PromptResult.Delete)
                            {
                                // 删除已有档案（本次墨迹不保存）
                                await InkStore.DeleteAsync(await InkStore.HashFileAsync(ppt.ShowFilePath));
                            }
                            SessionInk.Clear();
                        }

                        await controller.ExitShowAsync();
                        break;
                    }
                    case ToolbarCommand.SelectPointer:
                        if (_annotating) await ToggleToolAsync(_erasing ? AnnotationTool.Eraser : AnnotationTool.Pen);
                        else SyncAnnotationChecks();
                        break;
                    case ToolbarCommand.Annotate:
                        await ToggleToolAsync(AnnotationTool.Pen);
                        break;
                    case ToolbarCommand.Eraser:
                        await ToggleToolAsync(AnnotationTool.Eraser);
                        break;
                    case ToolbarCommand.Tools:
                        ToggleToolsMenu((ToolbarWindow)sender!);
                        break;
                    case ToolbarCommand.Pages:
                        await OpenNavigatorAsync((ToolbarWindow)sender!);
                        break;
                    case ToolbarCommand.Undo:
                        if (EffectiveInkBackend == InkBackend.Rime) _annotation?.Undo();
                        SyncPresentationControls();
                        RestorePresentationFocus("撤销");
                        RaiseCompanions();
                        break;
                    case ToolbarCommand.Redo:
                        if (EffectiveInkBackend == InkBackend.Rime) _annotation?.Redo();
                        SyncPresentationControls();
                        RestorePresentationFocus("重做");
                        RaiseCompanions();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log($"toolbar command {command} failed: {ex.Message}");
            }
        }

        // ———— 批注开关 ————

        private static string ToolbarSettingsSignature()
        {
            var s = AppSettings.Instance;
            return $"{s.Theme}|{s.EffectiveToolbarMaterial}|{s.ToolbarBackgroundOpacity}|{s.ToolbarMaterialIntensity}|{s.ShowToolbarText}|{s.EdgeMargin}|{string.Join(',', s.GetEnabledToolbarLayouts())}|{string.Join(';', Enum.GetValues<ToolbarLayout>().Select(x => $"{x}:{string.Join(',', s.GetToolbarCommands(x))}:{ToolbarWindow.ExtrasSignature(x)}"))}";
        }
        private void QueueSettingsRefresh()
        {
            _settingsPending = true;
            if (_settingsApplying || _dispatcher is null) return;
            _settingsApplying = true;
            if (!_dispatcher.TryEnqueue(ProcessSettingsRefresh)) _settingsApplying = false;
        }
        private async void ProcessSettingsRefresh()
        {
            try
            {
                while (_settingsPending)
                {
                    _settingsPending = false;
                    foreach (var toolbar in ActiveToolbars)
                        if (toolbar.GetCommandTarget(ToolbarCommand.Annotate) is RimePPT.Controls.ToolbarButton penButton)
                            penButton.UpdatePenColor();
                    var signature = ToolbarSettingsSignature();
                    if (_toolbarSettingsSnapshot != signature)
                    {
                        _toolbarSettingsSnapshot = signature;
                        if (WhiteboardWindow.SyncInteractionMode())
                        {
                            ClosePenChevron();
                            foreach (var toolbar in ActiveToolbars) toolbar.UpdateInteractionControls();
                            WhiteboardWindow.RefreshToolbarState();
                        }
                        bool materialTransition = AppSettings.Instance.ToolbarMaterialTransitionEnabled &&
                            ActiveToolbars.Any(t => t.ActiveMaterial != AppSettings.Instance.EffectiveToolbarMaterial);
                        RebuildToolbars(materialTransition);
                        foreach (var toolbar in ActiveToolbars) toolbar.ApplySettings();
                        if (_presenting is null) PreparePresentationToolbars();
                    }
                    if (_backend is not null && _presenting is not null && !WhiteboardWindow.IsOpen)
                    {
                        var desired = _presenting is DebugPresentationController or WpsPresentationController ? InkBackend.Rime : AppSettings.Instance.InkBackend;
                        bool switched = _backend.EffectiveBackend != desired;
                        if (switched) await _backend.SwitchBackendAsync(desired);
                        string color = Convert.ToHexString(AppSettings.Instance.GetPenArgb());
                        if (switched || (_backend.EffectiveBackend == InkBackend.Native && _annotating && !_erasing && _nativeColorSnapshot != color))
                        {
                            await _backend.SetToolAsync(_annotating ? (_erasing ? AnnotationTool.Eraser : AnnotationTool.Pen) : null);
                            _nativeColorSnapshot = color;
                            SyncAnnotationChecks();
                        }
                    }
                    _picker?.RefreshBackendState();
                }
            }
            catch (Exception ex) { CrashReporter.Report(ex, "settings-changed"); }
            finally { _settingsApplying = false; if (_settingsPending) QueueSettingsRefresh(); }
        }

        private void RestorePresentationFocus(string stage)
        {
            if (_presenting is not { IsPresenting: true } controller || _showCancellation?.IsCancellationRequested == true ||
                WhiteboardWindow.IsOpen || _picker is { IsShowing: true } || _blackout is not null || _spotlight is not null || _onboarding.IsRunning) return;
            PresentationDiagnostics.RecordFocus(stage, controller.ShowWindowHandle);
            bool restored = WindowPlumbing.TryRestorePresentationFocus(controller.ShowWindowHandle);
            PresentationDiagnostics.RecordFocus(stage + (restored ? "：已保持/恢复" : "：未恢复"), controller.ShowWindowHandle);
        }

        private async Task ToggleToolAsync(AnnotationTool tool)
        {
            long clicked = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_backend is null) { SyncAnnotationChecks(); return; }
            var backend = _backend;
            var cancellation = _showCancellation;
            int version = ++_toolSelectionVersion;
            bool CurrentSession() => version == _toolSelectionVersion && ReferenceEquals(backend, _backend)
                && cancellation?.IsCancellationRequested != true && !WhiteboardWindow.IsOpen;
            bool selected = _annotating && _erasing == (tool == AnnotationTool.Eraser);
            AnnotationTool? requested = selected ? null : tool;
            if (backend.EffectiveBackend == InkBackend.Native && _presenting is { } activeShow) PresentationDiagnostics.RecordFocus("切换工具前", activeShow.ShowWindowHandle);
            _picker?.Dismiss(); _picker = null;
            _annotating = !selected; _erasing = !selected && tool == AnnotationTool.Eraser;
            try
            {
                if (backend.EffectiveBackend == InkBackend.Native)
                {
                    SyncAnnotationChecks();
                    RaiseCompanions();
                    await Task.Yield();
                }
                if (!CurrentSession()) return;
                await backend.SetToolAsync(requested, CurrentSession);
                if (!CurrentSession()) return;
                if (requested.HasValue) PresentationDiagnostics.Record("批注工具就绪", $"{requested} elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(clicked).TotalMilliseconds:F1}ms");
                RestorePresentationFocus("切换工具完成");
            }
            catch (Exception ex)
            {
                if (!CurrentSession()) return;
                _annotating = false; _erasing = false;
                SyncAnnotationChecks(); RaiseCompanions();
                await ShowPromptAsync(_showArea, "工具切换失败", ex.Message, "确定", "关闭");
            }
            SyncAnnotationChecks(); RaiseCompanions();
        }
        private void OpenToolSettings(object? sender, ToolbarCommand command)
        {
            if (_onboarding.IsRunning) return;
            if (sender is not ToolbarWindow toolbar) return;
            if (toolbar.GetToolSettingsTarget(command) is not { } anchor) return;
            if (_picker is { IsShowing: true } && _picker.Owns(anchor)) { ClosePenChevron(); return; }
            _picker?.Dismiss();
            var picker = WhiteboardWindow.IsOpen ? PenPickerWindow.ForWhiteboard(command == ToolbarCommand.Eraser) :
                command == ToolbarCommand.Eraser ? new EraserPickerWindow() : new PenPickerWindow();
            _picker = picker;
            picker.Closed += (_, _) => { if (ReferenceEquals(_picker, picker)) _picker = null; };
            var focusSession = _presenting;
            picker.InteractionClosed += (_, _) =>
            {
                // Run after WinUI has completed popup focus restoration, not during Closed dispatch.
                toolbar.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (ReferenceEquals(focusSession, _presenting)) RestorePresentationFocus("工具设置关闭");
                    RaiseCompanions();
                });
            };
            picker.ShowAt(anchor, toolbar.Layout);
        }
        private void ShowPenChevron() { }
        private void ClosePenChevron() { _picker?.Dismiss(); _picker = null; }
        private void RaiseCompanions()
        {
            if (_blackout is not null) { WindowPlumbing.RaiseToTopmost(_blackout); return; }
            if (_spotlight is not null) { WindowPlumbing.RaiseToTopmost(_spotlight); return; }
            foreach (var toolbar in ActiveToolbars) { WindowPlumbing.RaiseToTopmost(toolbar); toolbar.RaiseArrow(); }
            if (_timer is not null) WindowPlumbing.RaiseToTopmost(_timer);
            if (_annotation is not null)
            {
                var lowest = WindowPlumbing.GetLowestVisibleTopmost(ActiveToolbars);
                if (lowest != IntPtr.Zero) WindowPlumbing.PlaceBelow(_annotation, lowest);
            }
        }

        private void SyncPresentationControls()
        {
            if (_presenting is null) return;
            bool custom = EffectiveInkBackend == InkBackend.Rime;
            foreach (var toolbar in ActiveToolbars)
                toolbar.UpdatePresentation(_presenting.CurrentSlide, _presenting.SlideCount,
                    custom && (_annotation?.CanUndo ?? false), custom && (_annotation?.CanRedo ?? false));
        }
        internal static void CloseToolbarMenus()
        {
            if (_instance is not { } app) return;
            app.ClosePenChevron();
            app.CloseToolsMenu();
            app._navigator?.Close();
        }

        internal static void RefreshToolbarToolSelection()
        {
            if (WhiteboardWindow.IsOpen) WhiteboardWindow.RefreshToolbarState();
            else _instance?.SyncAnnotationChecks();
        }

        private void SyncAnnotationChecks()
        {
            SyncPresentationControls();
            foreach (var toolbar in ActiveToolbars)
            {
                toolbar.SetCommandChecked(ToolbarCommand.Annotate, _annotating && !_erasing);
                toolbar.SetCommandChecked(ToolbarCommand.Eraser, _annotating && _erasing);
                toolbar.SetCommandChecked(ToolbarCommand.SelectPointer, !_annotating);
            }
        }

        private void CloseAnnotation()
        {
            _annotation?.Close();
            _annotation = null;
        }

        // ———— 工具（黑屏 / 计时器 / 设置入口） ————

        private void ToggleToolsMenu(ToolbarWindow anchor)
        {
            if (_toolsMenu is not null)
            {
                CloseToolsMenu();
                return;
            }

            if (anchor.GetCommandTarget(ToolbarCommand.Tools) is not { } target) return;
            ClosePenChevron(); _navigator?.Close(); _navigator = null;
            var settings = AppSettings.Instance;
            var actions = new List<(string Key, string Glyph, string Name, Action Action)>
            {
                ("spotlight","\uE7B3", "聚光与放大", () => RunFeatureAsync(OpenSpotlightAsync)),
                ("blackout","\uE708", "黑屏模式", () => RunFeatureAsync(ToggleBlackoutAsync)),
                ("timer","\uE916", "计时器", () => ToggleTimer(anchor)),
                ("export","\uE896", "导出课堂板书", () => RunFeatureAsync(() => ExportBoardAsync(anchor))),
                ("whiteboard","\uE70F", "独立画板", WhiteboardWindow.Open),
                ("launcher","\uE8A7", "快捷启动", () => OpenQuickLaunch(anchor)),
                ("guide","\uE897", "使用指南", () => RunFeatureAsync(() => ShowToolbarGuideAsync())),
            };
            var items = actions.Where(x => settings.IsToolVisible(x.Key)).Select(x => (x.Glyph, x.Name, x.Action)).ToList();
            items.Add(("\uE713", "设置", SettingsWindow.Open));
            var menu = new ToolsMenuWindow(items);
            _toolsMenu = menu;
            menu.Closed += (_, _) => { if (ReferenceEquals(_toolsMenu, menu)) _toolsMenu = null; };
            menu.ShowAt(target, anchor.Layout);
        }

        private async void RunFeatureAsync(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { await ShowPromptAsync(_showArea, "无法打开工具", ex.Message, "确定", "关闭"); }
        }
        private void OpenQuickLaunch(ToolbarWindow anchor)
        {
            CloseToolsMenu();
            var target = anchor.GetCommandTarget(ToolbarCommand.QuickLaunch) ?? anchor.GetCommandTarget(ToolbarCommand.Tools);
            if (target is null) return;
            var items = AppSettings.Instance.QuickLaunchEntries.Select(entry => ("\uE8A7", entry.Name, (Action)(() => RunFeatureAsync(() => QuickLaunchService.LaunchAsync(entry))))).ToList();
            if (items.Count == 0) items.Add(("\uE713", "在设置中添加应用或文件", SettingsWindow.Open));
            var menu = new ToolsMenuWindow(items); _toolsMenu = menu;
            menu.Closed += (_, _) => { if (ReferenceEquals(_toolsMenu, menu)) _toolsMenu = null; };
            menu.ShowAt(target, anchor.Layout);
        }
        private Task OpenNavigatorAsync(ToolbarWindow toolbar)
        {
            if (_presenting is null || toolbar.GetCommandTarget(ToolbarCommand.Pages) is not { } anchor) return Task.CompletedTask;
            if (_navigator is { IsShowing: true } && ReferenceEquals(_navigator.Anchor, anchor))
            { _navigator.Close(); _navigator = null; return Task.CompletedTask; }
            CloseToolsMenu(); ClosePenChevron(); _navigator?.Close(); _annotation?.FinishInput();
            var navigator = new SlideNavigatorWindow(_presenting);
            _navigator = navigator;
            navigator.Closed += (_, _) => { if (ReferenceEquals(_navigator, navigator)) _navigator = null; };
            navigator.ShowAt(anchor, _showArea, toolbar.AppWindow.Size.Width);
            return Task.CompletedTask;
        }
        private async Task OpenSpotlightAsync()
        {
            if (_showArea is null || _backend is null) return;
            int version = ++_toolTransitionVersion;
            var backend = _backend;
            var area = _showArea;
            var oldBlackout = _blackout; _blackout = null; oldBlackout?.Close();
            var old = _spotlight; _spotlight = null; old?.Close();
            _annotation?.FinishInput(); await backend.SetToolAsync(null);
            if (version != _toolTransitionVersion || !ReferenceEquals(_backend, backend)) return;
            var spotlight = new SpotlightWindow(area);
            _spotlight = spotlight;
            spotlight.Closed += async (_, _) =>
            {
                if (!ReferenceEquals(_spotlight, spotlight)) return;
                _spotlight = null;
                try { if (version == _toolTransitionVersion && ReferenceEquals(_backend, backend) && _blackout is null) await backend.SetToolAsync(_annotating ? (_erasing ? AnnotationTool.Eraser : AnnotationTool.Pen) : null); RaiseCompanions(); }
                catch (Exception ex) { Log(ex.Message); }
            };
            try { await spotlight.ShowAsync(); } catch { spotlight.Close(); throw; }
        }

        private void CloseToolsMenu()
        {
            _toolsMenu?.Dismiss();
            _toolsMenu = null;
        }

        private async Task ToggleBlackoutAsync()
        {
            if (_blackout is not null)
            {
                CloseBlackout();
                return;
            }

            var oldSpotlight = _spotlight; _spotlight = null; oldSpotlight?.Close();
            int version = ++_toolTransitionVersion;
            var backend = _backend;
            _annotation?.FinishInput();
            if (backend is not null) await backend.SetToolAsync(null);
            if (version != _toolTransitionVersion || !ReferenceEquals(_backend, backend) || _presenting is null) return;
            var blackout = new BlackoutWindow();
            _blackout = blackout;
            blackout.ExitRequested += (_, _) => CloseBlackout();
            blackout.Closed += async (_, _) =>
            {
                if (!ReferenceEquals(_blackout, blackout)) return;
                _blackout = null;
                try { if (version == _toolTransitionVersion && backend is not null && ReferenceEquals(_backend, backend) && _spotlight is null) await backend.SetToolAsync(_annotating ? (_erasing ? AnnotationTool.Eraser : AnnotationTool.Pen) : null); RaiseCompanions(); }
                catch (Exception ex) { Log(ex.Message); }
            };
            try { blackout.ShowOn(_showArea ?? DisplayArea.Primary); } catch { blackout.Close(); throw; }
        }

        private void CloseBlackout()
        {
            _blackout?.Close();
            _blackout = null;
        }

        private void ToggleTimer(ToolbarWindow anchor)
        {
            if (_timer is not null)
            {
                CloseTimer();
                return;
            }

            var timer = new TimerWindow();
            _timer = timer;
            timer.Closed += (_, _) => { if (ReferenceEquals(_timer, timer)) _timer = null; };
            timer.ShowCentered(_showArea ?? DisplayArea.Primary);
        }

        private void CloseTimer()
        {
            _timer?.Close();
            _timer = null;
        }

        // ———— 墨迹持久化 ————

        private async Task HandleInkLoadAsync(string pptxPath, DisplayArea area, System.Threading.CancellationToken cancellationToken)
        {
            var doc = await InkStore.TryLoadAsync(pptxPath);
            cancellationToken.ThrowIfCancellationRequested();
            if (_inkDirty || _annotation?.HasStartedInput == true || doc is null || !doc.Slides.Values.Any(strokes => strokes.Count > 0))
            {
                return;
            }

            Log($"ink archive found: {doc.Slides.Count} slide(s)");

            var result = await ShowPromptAsync(
                area,
                "发现之前保存的墨迹",
                $"是否加载该课件上次保存的批注墨迹？\n（{doc.Slides.Count} 页有墨迹，保存于 {doc.SavedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}）",
                "加载", "不加载", "删除墨迹");

            cancellationToken.ThrowIfCancellationRequested();
            switch (result)
            {
                case PromptResult.Primary:
                    if (_inkDirty || _annotation?.HasStartedInput == true) return;
                    foreach (var pair in doc.Slides)
                    {
                        SessionInk[pair.Key] = pair.Value;
                    }
                    // The prompt can remain open while the presentation advances.
                    int currentSlide = _presenting?.CurrentSlide ?? 0;
                    if (currentSlide > 0) _annotation?.RefreshActiveSlide(currentSlide);
                    Log($"ink loaded: {SessionInk.Count} slide(s); refreshed slide={currentSlide}");
                    break;

                case PromptResult.Delete:
                    // 删除档案：下次放映不再询问
                    await InkStore.DeleteAsync(doc.ContentHash);
                    Log("ink archive deleted");
                    break;

                // Secondary：不加载，什么都不做
            }
        }

        private async Task<PromptResult> ShowSavePromptAsync(Dictionary<int, List<StrokeData>> snapshot)
        {
            int pageCount = snapshot.Values.Count(strokes => strokes.Count > 0);
            int strokeCount = snapshot.Values.Sum(strokes => strokes.Count);
            return await ShowPromptAsync(
                null,
                "保存批注墨迹",
                strokeCount == 0
                    ? "本次已擦除全部批注。是否保存空白结果，覆盖该课件之前的墨迹？"
                    : $"本次放映有 {pageCount} 页共 {strokeCount} 笔批注墨迹。\n是否保存到本地，下次放映该课件时恢复？",
                "保存", "不保存", "删除墨迹");
        }

        private async Task<PromptResult> ShowPromptAsync(DisplayArea? area, string title, string message, string primaryText, string secondaryText, string? deleteText = null)
        {
            ClosePrompt();
            _promptWindow = new PromptWindow(title, message, primaryText, secondaryText, deleteText);
            return await _promptWindow.ShowCenteredAsync(area ?? Microsoft.UI.Windowing.DisplayArea.Primary);
        }

        private void ClosePrompt()
        {
            _promptWindow?.Close();
            _promptWindow = null;
        }

        private async Task SaveInkAsync(string pptxPath, Dictionary<int, List<StrokeData>> snapshot)
        {
            await InkStore.SaveAsync(new InkDocument
            {
                ContentHash = await InkStore.HashFileAsync(pptxPath),
                PathHint = pptxPath,
                SavedAtUtc = DateTime.UtcNow,
                Slides = snapshot,
            });
        }

        // ———— 托盘 ————

        private void InitializeTray()
        {
            StartupDiagnostics.Mark("tray.commands.begin");
            try
            {
                _trayIcon = new NativeTrayIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
                _trayIcon.OpenRequested += () => _dispatcher?.TryEnqueue(() =>
                {
                    try { SettingsWindow.Open(); }
                    catch (Exception ex) { CrashReporter.Report(ex, "tray-settings"); }
                });
                _trayIcon.MenuRequested += location => _dispatcher?.TryEnqueue(() =>
                {
                    try
                    {
                        _trayMenu ??= new TrayMenuWindow(() => SettingsWindow.Open(), ExitApplication);
                        _trayMenu.ShowAt(location, ToolbarTheme);
                    }
                    catch (Exception ex) { CrashReporter.Report(ex, "tray-menu-create"); }
                });
                StartupDiagnostics.Mark("tray.icon.ready");
            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "tray-initialize");
                // A missing taskbar must not leave the app running with no visible entry.
                _dispatcher?.TryEnqueue(() => SettingsWindow.Open());
            }
            StartupDiagnostics.Mark("tray.force-create.end");
        }

        private void ExitApplication()
        {
            PowerPoint.Stop(); Wps.Stop();
            DiscardPreparedToolbars();
            _trayIcon?.Dispose(); _trayIcon = null;
            _trayMenu?.Close(); _trayMenu = null;
            Environment.Exit(0);
        }

        public static void ExitForGitHubUpdate() => _instance?.ExitApplication();

        private async Task CheckGitHubUpdatesAtStartupAsync()
        {
            if (!AppSettings.Instance.CheckGitHubUpdatesOnStartup || GitHubUpdateService.Channel == GitHubUpdateChannel.Store) return;
            try
            {
                await Task.Delay(5000);
                using var cancellation = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                var release = await new GitHubUpdateService().CheckAsync(cancellation.Token);
                if (release.Version <= GitHubUpdateService.InstalledVersion || release.Asset is null) return;
                _dispatcher?.TryEnqueue(async () =>
                {
                    try
                    {
                        if (PowerPoint.IsPresenting || Wps.IsPresenting || Debug.IsPresenting || WhiteboardWindow.IsOpen) return;
                        var answer = await ShowPromptAsync(DisplayArea.Primary, "发现 GitHub 更新 " + release.Tag,
                            "可以在设置中查看并下载更新。不会自动下载或安装。", "查看更新", "稍后");
                        if (answer == PromptResult.Primary) SettingsWindow.OpenGitHubUpdates();
                    }
                    catch (Exception ex) { CrashReporter.Report(ex, "github-update-notification"); }
                });
            }
            catch (Exception ex) { CrashReporter.Log("GitHub startup check: " + ex.Message); }
        }

        public static void CloseAllToolbars()
        {
            _instance?.CancelToolbarEntrances();
            _instance?._onboarding.Stop();
            foreach (var toolbar in ActiveToolbars)
            {
                toolbar.Dismiss();
            }
            ActiveToolbars.Clear();
        }

        /// <summary>
        /// 按当前设置重建工具条（放映进行中改选显示区域时调用）。
        /// 布局集合未变化时直接返回，避免主题/笔色等无关设置变更引起浮窗闪烁。
        /// 只重建工具条，不动批注层；批注态在新按钮上恢复选中与置顶。
        /// </summary>
        private void RebuildToolbars(bool rebuildOnMaterialChange = false)
        {
            if (WhiteboardWindow.IsOpen) return;
            if (_presenting is null || _showArea is null)
            {
                return;
            }

            var settings = AppSettings.Instance;
            var target = settings.GetEnabledToolbarLayouts().Where(x => settings.GetToolbarCommands(x).Count > 0 || settings.QuickLaunchEntries.Any(e => e.IsPinned(x))).ToArray();
            var replaced = ActiveToolbars.Where(t => !target.Contains(t.Layout) ||
                !t.OrderedCommands.SequenceEqual(settings.GetToolbarCommands(t.Layout)) ||
                t.ExtraConfiguration != ToolbarWindow.ExtrasSignature(t.Layout) ||
                (rebuildOnMaterialChange && t.ActiveMaterial != settings.EffectiveToolbarMaterial)).ToArray();
            var added = target.Where(x => !ActiveToolbars.Any(t => t.Layout == x && !replaced.Contains(t))).ToArray();
            if (replaced.Length == 0 && added.Length == 0) return;
            foreach (var toolbar in ActiveToolbars.Except(replaced)) toolbar.RestoreOnLayoutChange();

            CloseToolsMenu(); ClosePenChevron(); _navigator?.Close(); _navigator = null;
            bool resumeGuide = _onboarding.IsRunning;
            _onboarding.Stop();
            foreach (var toolbar in replaced)
            {
                ActiveToolbars.Remove(toolbar);
                toolbar.Dismiss(restoreCompanions: true);
            }
            var entering = new List<ToolbarWindow>();
            foreach (var layout in added)
            {
                var toolbar = new ToolbarWindow(layout, settings.GetToolbarCommands(layout));
                toolbar.ToolbarClicked += OnToolbarClicked;
                toolbar.ToolSettingsRequested += OpenToolSettings;
                toolbar.ApplySettings();
                ActiveToolbars.Add(toolbar);
                entering.Add(toolbar);
            }
            if (_annotating)
            {
                ShowPenChevron();
            }
            SyncPresentationControls();
            SyncAnnotationChecks();
            RaiseCompanions();
            _ = GuideAfterEntranceAsync(ShowToolbarsInOrderAsync(entering, _showArea), resumeGuide);
        }

        private static readonly object LogLock = new();

        private static void Log(string message)
        {
            try
            {
                AppLog.Write("Application",
                    $"{DateTime.Now:HH:mm:ss.fff} [pid{Environment.ProcessId}] {message}\r\n");
            }
            catch
            {
                // 日志失败不影响功能
            }
        }
    }
}
