using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using RimePPT.Core;
using RimePPT.Core.Ink;
using RimePPT.Services;
using Windows.Graphics;
using Windows.UI;
using Windows.Services.Store;
using System.Threading;
using System.Linq;

namespace RimePPT.Windows
{
    /// <summary>
    /// 设置窗口：WinUI Gallery 式 NavigationView（Header + 汉堡折叠 + 页脚菜单项），
    /// 窗格顶部显示应用 Logo 与名称，关于页含开发者 Logo（按主题换色）。
    /// 设置项以 Win11 设置风格的卡片分组（全部系统 ThemeResource 刷子）。
    /// </summary>
    public sealed partial class SettingsWindow : Window
    {
        private sealed record SearchEntry(string Name, string Tag, string[] Keywords);
        private static readonly SearchEntry[] SearchItems =
        {
            new("书写模式", "appearance", new[]{"外观","主题","浅色","深色"}),
            new("工具条主题", "toolbar", new[]{"工具栏","颜色","按钮"}),
            new("按钮文字", "toolbar", new[]{"标签","显示文字"}),
            new("屏幕边距", "toolbar", new[]{"边距","距离"}),
            new("随放映显示工具条", "toolbar", new[]{"放映","自动显示"}),
            new("工具栏布局", "toolbar", new[]{"区域自定义","位置"}),
            new("工具栏按钮顺序", "toolbar", new[]{"顺序","排列"}),
            new("智能图形整理", "ink", new[]{"图形","智能"}),
            new("课堂板书回顾", "ink", new[]{"板书","回顾"}),
            new("开机自启", "appearance", new[]{"启动","开机"}),
            new("意见反馈", "feedback", new[]{"反馈","建议","问题","日志","诊断"}),
            new("自动检查更新", "updates", new[]{"更新","检查"}),
            new("GitHub 更新", "updates", new[]{"GitHub","版本"}),
            new("调试模式", "debug", new[]{"调试","实验"}),
            new("关于", "about", new[]{"软件","开发者"})
        };
        private static SettingsWindow? _instance;

        private bool _suppress = true;
        private bool _settingsRefreshQueued;
        private bool _savingInkAnimation;
        private bool? _animationOptionsForNext;
        private bool _closed;
        private bool _deferredInitialized;
        private StoreUpdateService? _storeUpdates;
        private IReadOnlyList<StorePackageUpdate> _availableUpdates = Array.Empty<StorePackageUpdate>();
        private CancellationTokenSource? _storeCancellation;
        private bool _storeBusy;
        private bool _supportsStoreUpdates;

        // 标记实时预览由本窗口启动（窗口关闭时据此自动结束）
        private bool _previewing;

        public static bool IsOpen => _instance is not null;

        public static void Open()
        {
            if (_instance is not null)
            {
                _instance.Activate();
                return;
            }
            _instance = new SettingsWindow();
            _instance.Activate();
        }

        public SettingsWindow()
        {
            StartupDiagnostics.Mark("settings.xaml.begin");
            InitializeComponent();
            StartupDiagnostics.Mark("settings.xaml.end");
            InitializeFeatureSettings();
            InitializeDeveloperSettings();
            StartupDiagnostics.Mark("settings.editors.ready");
            // XAML 中的命名设置控件保留实例与事件，只更换原生导航容器。
            StartupDiagnostics.Mark("settings.section-host.begin");
            foreach (var page in new[] { AppearancePage, InkPage, ToolbarPage, FeedbackPage, OfficePage, StoreUpdatePage, DebugPage, AboutPage })
            {
                PageHost.Children.Remove(page);
                page.Visibility = Visibility.Visible;
            }
            StartupDiagnostics.Mark("settings.section-host.end");
            StartupDiagnostics.Mark("settings.first-navigation.begin");
            NavigateSection(AppearancePage, false);
            StartupDiagnostics.Mark("settings.first-navigation.end");

            Title = "RimePPT 设置";
            // WinUI 一体化标题栏：内容贯通顶条，Mica 直达窗口上缘
            ExtendsContentIntoTitleBar = true;
            StartupDiagnostics.Mark("settings.titlebar.begin");
            // 搜索框不放入标题栏拖动宿主，避免鼠标选择文字被系统识别为窗口拖动。
            SetTitleBar(AppTitleBar);
            StartupDiagnostics.Mark("settings.titlebar.end");
            SettingsSearch.ItemsSource = SearchItems.Select(x => x.Name).ToArray();
            StartupDiagnostics.Mark("settings.layout.begin");
            InitializeLayoutKeys();
            WindowRoot.SizeChanged += (_, _) => AdaptLayout();
            Nav.Loaded += (_, _) => AdaptLayout();
            Nav.PaneOpened += (_, _) => AdaptLayout(); Nav.PaneClosed += (_, _) => AdaptLayout();
            StartupDiagnostics.Mark("settings.layout.end");
            AppSettings.SettingsChanged += SettingsUpdated;
            Nav.ActualThemeChanged += (_, _) =>
            {
                ApplyTitleBarButtonsTheme();
                UpdateDevLogo();
                RefreshWhatsNewTheme();
            };
            ApplyTitleBarButtonsTheme();

            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
            var workArea = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;
            AppWindow.Resize(new SizeInt32(Math.Min(1000, workArea.Width - 48), Math.Min(720, workArea.Height - 48)));
            CenterOnPrimary();

            LoadValues();
            Activated += (_, args) => { if (args.WindowActivationState != WindowActivationState.Deactivated) _ = RefreshStartupAsync(); };
            _ = RefreshStartupAsync();
            WindowRoot.Loaded += (_, _) =>
            {
                if (_deferredInitialized) return;
                _deferredInitialized = true;
                StartupDiagnostics.Mark("settings.loaded");
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_closed) return;
                    bool previous = _suppress; _suppress = true;
                    try
                    {
                        StartupDiagnostics.Mark("settings.optional.begin");
                        LoadImages();
                        VersionText.Text = "版本 " + GitHubUpdateService.InstalledVersion;
                        InitializeStoreUpdates();
                        InitializeGitHubUpdates();
                        ShowHighlights(false);
                    }
                    catch (Exception ex) { CrashReporter.Report(ex, "settings-deferred-init"); }
                    finally { _suppress = previous; StartupDiagnostics.Mark("settings.optional.end"); }
                });
            };

            Closed += (_, _) =>
            {
                _closed = true;
                feedbackLifetime.Cancel();
                CloseHighlights();
                _storeCancellation?.Cancel();
                _githubCancellation?.Cancel();
                // 由本窗口启动的预览随窗口关闭自动结束，避免浮窗残留
                if (_previewing)
                {
                    _previewing = false;
                    App.Debug.RaiseShowEnded();
                }
                AppSettings.SettingsChanged -= SettingsUpdated;
                _instance = null;
            };
            _suppress = false;
            StartupDiagnostics.Mark("settings.constructor.end");
        }

        private void ApplyTitleBarButtonsTheme()
        {
            bool dark = Nav.ActualTheme == ElementTheme.Dark;
            var bar = AppWindow.TitleBar;
            bar.ButtonForegroundColor = dark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
            bar.ButtonInactiveForegroundColor = dark ? Color.FromArgb(0xFF, 0x88, 0x88, 0x88) : Color.FromArgb(0xFF, 0x99, 0x99, 0x99);
            bar.ButtonBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            bar.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
        }

        private void LoadImages()
        {
            string baseDir = AppContext.BaseDirectory;
            PaneLogo.Source = new BitmapImage(new Uri(System.IO.Path.Combine(baseDir, "Assets", "icon44.png")));
            AboutLogo.Source = new SvgImageSource(new Uri(System.IO.Path.Combine(baseDir, "Assets", "RimePPT-Logo.svg")));
            UpdateDevLogo();
        }

        /// <summary>开发者 Logo：暗色主题用白色版，浅色主题用黑色版。</summary>
        private void UpdateDevLogo()
        {
            string file = ThemeHelper.IsDarkTheme() ? "MYXMJY-white.png" : "MYXMJY-black.png";
            DevLogo.Source = new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", file)));
        }

        // ———— 标题/窗格拖动 ————

        private void OnPaneHeaderPressed(object sender, PointerRoutedEventArgs e)
        {
            WindowPlumbing.StartMoveDrag(this);
        }

        private void OnHeaderPressed(object sender, PointerRoutedEventArgs e)
        {
            WindowPlumbing.StartMoveDrag(this);
        }

        private void CenterOnPrimary()
        {
            var bounds = Microsoft.UI.Windowing.DisplayArea.Primary.OuterBounds;
            var size = AppWindow.Size;
            AppWindow.Move(new PointInt32(
                bounds.X + Math.Max(0, (bounds.Width - size.Width) / 2),
                bounds.Y + Math.Max(0, (bounds.Height - size.Height) / 2)));
        }

        private void SettingsUpdated(object? sender, EventArgs e)
        {
            // Save raises this synchronously: do not rewrite a control in its own input event.
            if (_closed || _savingInkAnimation || _settingsRefreshQueued) return;
            _settingsRefreshQueued = true;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                _settingsRefreshQueued = false;
                if (_closed) return;
                bool previous = _suppress;
                _suppress = true;
                try
                {
                    if (_toolbarPreview.IsLoaded) RenderToolbarPreview();
                    int backend = (int)AppSettings.Instance.InkBackend;
                    if (BackendCombo.SelectedIndex != backend) BackendCombo.SelectedIndex = backend;
                    LoadInkAnimationValues();
                    SyncToolbarMaterialControls();
                    if (WindowRoot.RequestedTheme != App.ToolbarTheme) WindowRoot.RequestedTheme = App.ToolbarTheme;
                    string description = App.InkBackendStatus + "。原生墨迹由 PowerPoint 管理；自研模式支持多指、尺寸调节和逐页撤销。";
                    if (BackendRow.Description != description) BackendRow.Description = description;
                }
                catch (Exception ex) { CrashReporter.Report(ex, "settings-window-sync"); }
                finally { _suppress = previous; }
            })) _settingsRefreshQueued = false;
        }
        private void OnBackendChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || BackendCombo.SelectedIndex < 0) return;
            AppSettings.Instance.InkBackend = (InkBackend)BackendCombo.SelectedIndex; AppSettings.Instance.Save();
        }
        private void AdaptLayout()
        {
            double scale = WindowRoot.XamlRoot?.RasterizationScale ?? 1;
            double available = Math.Max(240, Nav.ActualWidth - (Nav.IsPaneOpen ? Nav.OpenPaneLength : 48));
            double contentWidth = Math.Min(1248, Math.Max(200, available - (available > 900 ? 96 : 48)));
            SectionHeader.Width = contentWidth;
            SectionHeader.HorizontalAlignment = HorizontalAlignment.Center;
            SectionHeader.Margin = new Thickness(0, 28, 0, 24);
            foreach (var section in new[] { AppearancePage, InkPage, ToolbarPage, FeedbackPage, OfficePage, StoreUpdatePage, DebugPage, AboutPage })
            {
                section.Padding = new Thickness(0, 0, 0, 32);
                if (section.Content is FrameworkElement content)
                { content.MaxWidth = 1248; content.Width = contentWidth; content.HorizontalAlignment = HorizontalAlignment.Center; }
            }
            AppTitleBar.Padding = new Thickness(16, 0, Math.Max(144, AppWindow.TitleBar.RightInset / scale), 0);
            UpdatePickerBounds();
            UpdateWhatsNewBounds();
            void Walk(DependencyObject node)
            {
                if (node is Grid grid && grid.ColumnDefinitions.Count == 2 && grid.Children.Count > 1 && grid.Children[0] is StackPanel)
                {
                    bool narrow = Nav.ActualWidth - (Nav.IsPaneOpen ? Nav.OpenPaneLength : 48) < 500;
                    if (grid.RowDefinitions.Count == 0) { grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); }
                    foreach (var child in grid.Children)
                        if (child is FrameworkElement element && element is not StackPanel)
                        { Grid.SetRow(element, narrow ? 1 : 0); Grid.SetColumn(element, narrow ? 0 : 1); element.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right; element.Margin = narrow ? new Thickness(0,8,0,0) : new Thickness(12,0,0,0); }
                }
                // Walk our logical setting rows only, never NavigationView/control templates.
                if (node is Panel panel) foreach (var child in panel.Children) Walk(child);
                else if (node is Border border && border.Child is not null) Walk(border.Child);
                else if (node is ScrollViewer scroll && scroll.Content is DependencyObject content) Walk(content);
            }
            Walk(AppearancePage); Walk(InkPage); Walk(ToolbarPage); Walk(DebugPage); Walk(AboutPage);
        }

        // ———— 初始化 ————

        private void LoadValues()
        {
            var settings = AppSettings.Instance;
            BackendCombo.SelectedIndex = (int)settings.InkBackend;
            LoadInkAnimationValues();
            WindowRoot.RequestedTheme = App.ToolbarTheme;
            ToolbarOpacitySlider.Value = settings.ToolbarBackgroundOpacity;
            SyncToolbarMaterialControls();
            ToolInteractionCombo.SelectedIndex = settings.UseSelectionArrow ? 1 : 0;
            ThemeCombo.SelectedIndex = settings.Theme switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0,
            };
            TouchTrayToggle.IsOn = settings.TouchFriendlyTrayMenu;
            ShowTextToggle.IsOn = settings.ShowToolbarText;
            EntranceOrderCombo.SelectedIndex = (int)settings.EntranceOrder;
            BottomCollapseScopeCombo.SelectedIndex = settings.CollapseAllBottomToolbars ? 0 : 1;
            MarginBox.Value = settings.EdgeMargin;
            AutoShowToggle.IsOn = settings.AutoShowOverlay;
            StartupToggle.IsEnabled = false;
            LoadToolbarToggles();
        }

        private void LoadToolbarToggles()
        {
            var settings = AppSettings.Instance;
            RenderToolbarPreview();
            UpdateLayoutWarning();
        }

        // ———— 导航 ————

        private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItemContainer is null)
            {
                return;
            }

            if (args.SelectedItemContainer.Tag is not string tag) return;
            CloseEnlarged();
            ClosePicker();
            if (tag == "office") ThirdPartyConnectionsNav.IsExpanded = true;
            PageTitle.Text = tag switch { "ink" => "笔迹", "toolbar" => "工具栏", "feedback" => "意见反馈", "office" => "Office COM", "updates" => "更新", "debug" => "调试", "about" => "关于", _ => "外观" };
            PageDescription.Text = tag switch
            {
                "ink" => "调整书写、智能图形、板书导出与翻页动画。",
                "feedback" => "报告问题、分享建议或导出诊断日志。",
                "office" => "查看和管理 PowerPoint 的放映事件加载项。",
                "updates" => "查看 Microsoft Store 更新与发布状态。",
                "toolbar" => "选择浮动工具栏的位置、布局与常用操作。",
                "debug" => "模拟放映、验证工具栏，或重置使用引导。",
                "about" => "了解 RimePPT、开发者与软件技术。",
                _ => "选择书写模式，调整主题与启动行为。"
            };
            NavigateSection(tag switch { "ink" => InkPage, "toolbar" => ToolbarPage, "feedback" => FeedbackPage, "office" => OfficePage, "updates" => StoreUpdatePage, "debug" => DebugPage, "about" => AboutPage, _ => AppearancePage }, true);
            if (tag == "feedback" && FeedbackBody.Children.Count == 0) FeedbackHome();
            if (tag == "office") OnRefreshOfficeAddin(this, new RoutedEventArgs());
            if (tag == "debug") ShowDeveloperNotice();
            AdaptLayout();
        }

        private void OnSettingsSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            string q = sender.Text.Trim();
            sender.ItemsSource = SearchItems.Where(x => string.IsNullOrWhiteSpace(q) || x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Keywords.Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase))).Select(x => x.Name).ToArray();
        }
        private void OnSettingsSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            string q = (args.ChosenSuggestion as string ?? args.QueryText ?? string.Empty).Trim(); if (q.Length == 0) return;
            string tag = SearchItems.FirstOrDefault(x => x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Keywords.Any(k => q.Contains(k, StringComparison.OrdinalIgnoreCase)))?.Tag ?? string.Empty;
            if (string.IsNullOrEmpty(tag)) tag = q.Contains("工具栏") || q.Contains("屏幕") || q.Contains("按钮") ? "toolbar" : q.Contains("板书") || q.Contains("图形") ? "ink" : q.Contains("更新") || q.Contains("GitHub") ? "updates" : q.Contains("调试") ? "debug" : "appearance";
            Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().Concat(Nav.FooterMenuItems.OfType<NavigationViewItem>()).FirstOrDefault(i => i.Tag as string == tag);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ContentFrame.Content is FrameworkElement root)
                {
                    var target = FindTextElement(root, q) ?? root;
                    target.StartBringIntoView();
                    target.Focus(FocusState.Programmatic);
                }
            });
        }

        private static FrameworkElement? FindTextElement(DependencyObject root, string query)
        {
            if (root is TextBlock text && text.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return text;
            if (root is ContentControl control && control.Content is string content && content.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return control;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var match = FindTextElement(VisualTreeHelper.GetChild(root, i), query);
                if (match is not null) return match;
            }
            return null;
        }

        private void NavigateSection(ScrollViewer section, bool animate)
        {
            if (ContentFrame.Content is SettingsSectionPage previous)
            {
                if (ReferenceEquals(previous.Content, section)) return;
                // The settings window reuses each section across Frame pages.
                previous.Content = null;
            }
            if (ReferenceEquals(section, AboutPage))
            {
                ContentFrame.Navigate(typeof(AboutSettingsPage), new Action(EnableDeveloperMode), animate ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo());
                ContentFrame.BackStack.Clear();
                return;
            }
            bool enabled = animate && new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
            // WinUI 的 XAML Page 容器必须使用自身已编译的 x:Class 进行 Frame 导航；
            // 独立页面类型保留作后续迁移边界，当前统一容器可确保原有命名控件安全重挂载。
            ContentFrame.Navigate(typeof(SettingsSectionPage), section, enabled ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo());
            ContentFrame.BackStack.Clear();
        }

        // ———— 外观 ————

        private bool EditingNextAnimation => InkAnimationDirectionCombo.SelectedIndex == 1;

        private void LoadInkAnimationValues()
        {
            bool enabled = AppSettings.Instance.SmartShapesEnabled;
            if (SmartShapesToggle.IsOn != enabled) SmartShapesToggle.IsOn = enabled;
            RefreshAnimationEditors();
        }

        private void OnInkAnimationDirectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_closed || _suppress) return;
            try { RefreshAnimationEditors(); }
            catch (Exception ex) { CrashReporter.Report(ex, "ink-animation-direction"); }
        }

        private void RefreshAnimationEditors()
        {
            bool previous = _suppress;
            _suppress = true;
            try
            {
                if (InkAnimationDirectionCombo.SelectedIndex < 0) InkAnimationDirectionCombo.SelectedIndex = 1;
                var settings = AppSettings.Instance;
                bool next = EditingNextAnimation;
                if (_animationOptionsForNext != next)
                {
                    // Preserve the shared choices; only the next-page direction supports retract.
                    if (_animationOptionsForNext is null)
                        foreach (string label in new[] { "关闭动画", "渐隐渐显", "按书写顺序重播" })
                            InkAnimationCombo.Items.Add(new ComboBoxItem { Content = label });
                    if (next) InkAnimationCombo.Items.Add(new ComboBoxItem { Content = "倒放收回" });
                    else if (InkAnimationCombo.Items.Count > 3) InkAnimationCombo.Items.RemoveAt(3);
                    _animationOptionsForNext = next;
                }
                int mode = (int)(next ? settings.InkNextPageAnimation : settings.InkPageAnimation);
                if (InkAnimationCombo.SelectedIndex != mode) InkAnimationCombo.SelectedIndex = mode;
                double fade = next ? settings.InkNextFadeDurationMs : settings.InkFadeDurationMs;
                double replay = next ? settings.InkNextReplayDurationMs : settings.InkReplayDurationMs;
                if (InkFadeDurationBox.Value != fade) InkFadeDurationBox.Value = fade;
                if (InkReplayDurationBox.Value != replay) InkReplayDurationBox.Value = replay;
                RefreshAnimationAvailability();
            }
            finally { _suppress = previous; }
        }

        private void OnInkAnimationChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_closed || _suppress || InkAnimationCombo.SelectedIndex < 0) return;
            try
            {
                var settings = AppSettings.Instance;
                var mode = (InkPageAnimationMode)InkAnimationCombo.SelectedIndex;
                if (EditingNextAnimation) settings.InkNextPageAnimation = mode;
                else settings.InkPageAnimation = mode;
                RefreshAnimationAvailability();
                SaveInkAnimationSettings("style");
            }
            catch (Exception ex) { CrashReporter.Report(ex, "ink-animation-style"); }
        }

        private void SaveInkAnimationSettings(string control)
        {
            bool previous = _savingInkAnimation;
            _savingInkAnimation = true;
            try
            {
                var settings = AppSettings.Instance;
                bool next = EditingNextAnimation;
                CrashReporter.Log($"ink-animation settings: control={control}; direction={(next ? "next" : "previous")}; " +
                    $"mode={(next ? settings.InkNextPageAnimation : settings.InkPageAnimation)}; " +
                    $"fade={(next ? settings.InkNextFadeDurationMs : settings.InkFadeDurationMs)}; " +
                    $"replay={(next ? settings.InkNextReplayDurationMs : settings.InkReplayDurationMs)}");
                settings.Save();
            }
            finally { _savingInkAnimation = previous; }
        }

        private void RefreshAnimationAvailability()
        {
            var settings = AppSettings.Instance;
            var mode = EditingNextAnimation ? settings.InkNextPageAnimation : settings.InkPageAnimation;
            InkFadeDurationBox.IsEnabled = mode is InkPageAnimationMode.Fade or InkPageAnimationMode.Replay or InkPageAnimationMode.Retract;
            InkReplayDurationBox.IsEnabled = mode is InkPageAnimationMode.Replay or InkPageAnimationMode.Retract;
            InkFadeRow.Title = mode == InkPageAnimationMode.Retract ? "新页淡入时长" : mode == InkPageAnimationMode.Replay ? "旧页淡出时长" : "淡入淡出时长";
            InkFadeRow.Description = mode == InkPageAnimationMode.Retract ? "100–1000 毫秒；旧页倒放收回后，新页笔迹平滑淡入。" : mode == InkPageAnimationMode.Replay ? "100–1000 毫秒；旧页先淡出，再重播新页笔迹。" : "100–1000 毫秒；分别用于旧页淡出、新页淡入。";
            InkReplayRow.Title = mode == InkPageAnimationMode.Retract ? "倒放收回时长" : "书写重播时长";
            InkReplayRow.Description = mode == InkPageAnimationMode.Retract ? "300–4000 毫秒；旧页从最后一笔退回起点，完成后淡入新页笔迹。" : "300–4000 毫秒；控制新页面全部笔迹的重播速度。";
        }

        private void OnSmartShapesToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            AppSettings.Instance.SmartShapesEnabled = SmartShapesToggle.IsOn;
            AppSettings.Instance.Save();
        }

        private async void OnExportBoard(object sender, RoutedEventArgs e) => await App.ExportBoardAsync(this);

        private void InitializeStoreUpdates()
        {
            var package = StoreUpdateService.GetInstalledPackage();
            _supportsStoreUpdates = StoreUpdateService.SupportsUpdates(package);
            if (package is not null)
            {
                var version = package.Id.Version;
                StoreInstalledVersion.Text = $"已安装版本：{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
            }
            else StoreInstalledVersion.Text = "当前运行：便携版";
            DownloadSourceOptions.IsEnabled = !_supportsStoreUpdates;
            StoreUpdateCard.Visibility = _supportsStoreUpdates ? Visibility.Visible : Visibility.Collapsed;
            GitHubUpdateCard.Visibility = _supportsStoreUpdates ? Visibility.Collapsed : Visibility.Visible;
            UpdateVersionText.Text = "已安装版本：" + GitHubUpdateService.InstalledVersion;
            StoreCheckButton.IsEnabled = _supportsStoreUpdates;
            StoreUpdateSummary.Text = _supportsStoreUpdates
                ? "检查由 Microsoft Store 提供的 RimePPT 更新。"
                : "请从 Microsoft Store 安装 RimePPT，以使用商店更新。";
            StoreChannelText.Text = _supportsStoreUpdates
                ? "更新由 Microsoft Store 下载和安装。安装可能关闭应用，请先保存批注并结束放映。"
                : package is null ? "便携版无法使用商店更新，请使用 GitHub 更新。"
                : "当前为非商店安装包，无法直接使用商店更新。请打开商店安装商店版。";
        }

        private void SetStoreBusy(bool busy)
        {
            _storeBusy = busy;
            StoreCheckButton.IsEnabled = !busy && _supportsStoreUpdates;
            StoreInstallButton.IsEnabled = !busy;
        }

        private void ShowStoreResult(InfoBarSeverity severity, string title, string message)
        {
            StoreUpdateInfo.Severity = severity;
            StoreUpdateInfo.Title = title;
            StoreUpdateInfo.Message = message;
            StoreUpdateInfo.IsOpen = true;
            StoreUpdateHeading.Text = title;
        }

        private async void OnCheckStoreUpdates(object sender, RoutedEventArgs e)
        {
            if (_closed || _storeBusy || !_supportsStoreUpdates) return;
            SetStoreBusy(true);
            _availableUpdates = Array.Empty<StorePackageUpdate>();
            StoreInstallButton.Visibility = Visibility.Collapsed;
            StoreUpdateInfo.IsOpen = false;
            StoreUpdateHeading.Text = "正在检查更新…";
            StoreProgress.Visibility = Visibility.Visible;
            StoreProgress.IsIndeterminate = true;
            StoreProgressText.Visibility = Visibility.Collapsed;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _storeCancellation = cancellation;
            try
            {
                _storeUpdates ??= new StoreUpdateService(WinRT.Interop.WindowNative.GetWindowHandle(this));
                var updates = await _storeUpdates.CheckAsync(cancellation.Token);
                if (_closed) return;
                _availableUpdates = updates;
                StoreLastChecked.Text = $"上次成功检查：{DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                if (updates.Count == 0)
                    ShowStoreResult(InfoBarSeverity.Success, "当前没有可用更新", "Microsoft Store 暂未提供适用于此安装版本的更新。");
                else
                {
                    ShowStoreResult(InfoBarSeverity.Informational, "发现可用更新", "请先保存批注并结束放映，再下载和安装更新。");
                    StoreInstallButton.Visibility = Visibility.Visible;
                }
            }
            catch (OperationCanceledException)
            {
                if (!_closed) ShowStoreResult(InfoBarSeverity.Warning, "检查更新超时", "请检查网络连接后重试，或在 Microsoft Store 中检查更新。");
            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "store-update-check");
                if (!_closed) ShowStoreResult(InfoBarSeverity.Error, "无法检查更新", $"请检查网络连接和 Microsoft Store 是否可用后重试。错误代码：0x{ex.HResult:X8}");
            }
            finally
            {
                _storeCancellation = null;
                if (!_closed) { StoreProgress.Visibility = Visibility.Collapsed; SetStoreBusy(false); }
            }
        }

        private async void OnInstallStoreUpdates(object sender, RoutedEventArgs e)
        {
            if (_closed || _storeBusy || _availableUpdates.Count == 0 || _storeUpdates is null) return;
            if (App.ActiveToolbars.Count > 0)
            {
                ShowStoreResult(InfoBarSeverity.Warning, "请先结束放映", "为避免中断课堂和丢失未保存批注，请结束放映后再安装更新。");
                return;
            }
            SetStoreBusy(true);
            using var cancellation = new CancellationTokenSource();
            _storeCancellation = cancellation;
            UpdateProgressWindow? installWindow = null;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = WindowRoot.XamlRoot,
                    Title = "下载并安装更新？",
                    Content = "更新可能关闭 RimePPT，请先保存批注。下载和安装将由 Microsoft Store 完成。",
                    PrimaryButtonText = "下载并安装", CloseButtonText = "暂不更新",
                    DefaultButton = ContentDialogButton.Close,
                    RequestedTheme = WindowRoot.ActualTheme
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed) return;
                if (App.ActiveToolbars.Count > 0)
                {
                    ShowStoreResult(InfoBarSeverity.Warning, "请先结束放映", "放映正在进行，请结束后再安装更新。");
                    return;
                }
                installWindow = new UpdateProgressWindow(); installWindow.Activate();
                installWindow.ShowStatus("正在下载和安装", "正在等待 Microsoft Store…");
                StoreUpdateHeading.Text = "正在下载和安装…";
                StoreUpdateInfo.IsOpen = false;
                StoreProgress.Visibility = Visibility.Visible;
                StoreProgress.IsIndeterminate = true;
                StoreProgressText.Visibility = Visibility.Visible;
                StoreProgressText.Text = "正在等待 Microsoft Store…";
                var result = await _storeUpdates.InstallAsync(_availableUpdates, status =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        installWindow.ShowStatus("Microsoft Store · " + status.PackageUpdateState, $"下载进度：{status.TotalDownloadProgress * 100:0}%", status.PackageUpdateState == StorePackageUpdateState.Downloading ? status.TotalDownloadProgress * 100 : null);
                        if (_closed) return;
                        StoreProgress.IsIndeterminate = status.PackageUpdateState != StorePackageUpdateState.Downloading;
                        StoreProgress.Value = Math.Clamp(status.TotalDownloadProgress * 100, 0, 100);
                        StoreProgressText.Text = $"下载进度：{StoreProgress.Value:0}%";

                    });
                }, cancellation.Token);
                installWindow?.ShowStatus(result.OverallState == StorePackageUpdateState.Completed ? "更新已完成" : "更新未完成", "Microsoft Store 状态：" + result.OverallState, result.OverallState == StorePackageUpdateState.Completed ? 100 : null, true, succeeded: result.OverallState == StorePackageUpdateState.Completed);
                UpdateHistory.Write(GitHubUpdateService.InstalledVersion.ToString(), "Microsoft Store", result.OverallState.ToString(), "Microsoft Store 返回安装结果。", installWindow?.LogPath ?? "");
                if (_closed) return;
                switch (result.OverallState)
                {
                    case StorePackageUpdateState.Completed:
                        _availableUpdates = Array.Empty<StorePackageUpdate>();
                        StoreInstallButton.Visibility = Visibility.Collapsed;
                        ShowStoreResult(InfoBarSeverity.Success, "更新已完成", "如果应用尚未重启，请关闭后重新打开 RimePPT。");
                        break;
                    case StorePackageUpdateState.Canceled:
                        ShowStoreResult(InfoBarSeverity.Informational, "已取消更新", "你可以稍后重新下载和安装。");
                        break;
                    default:
                        ShowStoreResult(InfoBarSeverity.Warning, "更新未完成", $"请检查网络、电量和商店状态，稍后重试。状态：{result.OverallState}");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                installWindow?.ShowStatus("已取消更新", "可以稍后重新安装。", finished: true);
                if (!_closed) ShowStoreResult(InfoBarSeverity.Informational, "已取消更新", "你可以稍后重新检查更新。");
            }
            catch (Exception ex)
            {
                installWindow?.ShowStatus("无法安装更新", ex.ToString(), finished: true);
                UpdateHistory.Write(GitHubUpdateService.InstalledVersion.ToString(), "Microsoft Store", "error", ex.Message, installWindow?.LogPath ?? "");
                CrashReporter.Report(ex, "store-update-install");
                if (!_closed) ShowStoreResult(InfoBarSeverity.Error, "无法安装更新", $"请在 Microsoft Store 中重试。错误代码：0x{ex.HResult:X8}");
            }
            finally
            {
                _storeCancellation = null;
                if (!_closed)
                {
                    StoreProgress.Visibility = Visibility.Collapsed;
                    StoreProgressText.Visibility = Visibility.Collapsed;
                    SetStoreBusy(false);
                }
            }
        }

        private async void OnOpenMicrosoftStore(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!await global::Windows.System.Launcher.LaunchUriAsync(new Uri($"ms-windows-store://pdp/?productid={StoreUpdateService.StoreId}")) && !_closed)
                    ShowStoreResult(InfoBarSeverity.Warning, "无法打开 Microsoft Store", $"可在浏览器中访问 https://apps.microsoft.com/detail/{StoreUpdateService.StoreId}");
            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "store-open");
                if (!_closed) ShowStoreResult(InfoBarSeverity.Error, "无法打开 Microsoft Store", $"可在浏览器中访问 https://apps.microsoft.com/detail/{StoreUpdateService.StoreId}");
            }
        }

        private void OnInkDurationChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_closed || _suppress || !double.IsFinite(args.NewValue)) return;
            try
            {
                var settings = AppSettings.Instance;
                bool fade = ReferenceEquals(sender, InkFadeDurationBox);
                if (!fade && !ReferenceEquals(sender, InkReplayDurationBox)) return;
                int value = (int)Math.Round(Math.Clamp(args.NewValue, sender.Minimum, sender.Maximum));
                if (EditingNextAnimation)
                {
                    if (fade) settings.InkNextFadeDurationMs = value;
                    else settings.InkNextReplayDurationMs = value;
                }
                else
                {
                    if (fade) settings.InkFadeDurationMs = value;
                    else settings.InkReplayDurationMs = value;
                }
                SaveInkAnimationSettings(fade ? "fade-duration" : "replay-duration");
            }
            catch (Exception ex) { CrashReporter.Report(ex, $"ink-animation-duration: value={args.NewValue}"); }
        }

        private void SyncToolbarMaterialControls()
        {
            var settings = AppSettings.Instance;
            bool experimentActive = settings.DeveloperModeEnabled && settings.ToolbarMaterialExperimentEnabled;
            bool usesSystemMaterial = experimentActive && settings.EffectiveToolbarMaterial != ToolbarMaterial.Solid;
            ToolbarMaterialRow.Visibility = experimentActive ? Visibility.Visible : Visibility.Collapsed;
            ToolbarMaterialTransitionRow.Visibility = experimentActive ? Visibility.Visible : Visibility.Collapsed;
            ToolbarMaterialIntensityRow.Visibility = usesSystemMaterial ? Visibility.Visible : Visibility.Collapsed;
            int materialIndex = (int)settings.ToolbarMaterial;
            if (ToolbarMaterialCombo.SelectedIndex != materialIndex) ToolbarMaterialCombo.SelectedIndex = materialIndex;
            if (Math.Abs(ToolbarMaterialIntensitySlider.Value - settings.ToolbarMaterialIntensity) > 0.1)
                ToolbarMaterialIntensitySlider.Value = settings.ToolbarMaterialIntensity;
            if (ToolbarMaterialTransitionToggle.IsOn != settings.ToolbarMaterialTransitionEnabled)
                ToolbarMaterialTransitionToggle.IsOn = settings.ToolbarMaterialTransitionEnabled;
            if (ToolbarMaterialExperimentToggle.IsOn != settings.ToolbarMaterialExperimentEnabled)
                ToolbarMaterialExperimentToggle.IsOn = settings.ToolbarMaterialExperimentEnabled;
            ToolbarOpacitySlider.IsEnabled = true;
            ToolbarOpacityRow.Description = usesSystemMaterial ? "调整系统材质的着色不透明度（拖动时实时生效）。" : "";
        }

        private void OnToolbarMaterialExperimentToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress || ToolbarMaterialExperimentToggle is null) return;
            AppSettings.Instance.ToolbarMaterialExperimentEnabled = ToolbarMaterialExperimentToggle.IsOn;
            SyncToolbarMaterialControls();
            AppSettings.Instance.Save();
        }

        private void OnToolbarMaterialChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || ToolbarMaterialCombo is null || ToolbarMaterialCombo.SelectedIndex < 0) return;
            AppSettings.Instance.ToolbarMaterial = (ToolbarMaterial)ToolbarMaterialCombo.SelectedIndex;
            SyncToolbarMaterialControls();
            AppSettings.Instance.Save();
        }

        private void OnToolbarMaterialIntensityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppress || ToolbarMaterialIntensitySlider is null) return;
            AppSettings.Instance.ToolbarMaterialIntensity = (int)e.NewValue;
            AppSettings.Instance.Save();
        }

        private void OnToolbarMaterialTransitionToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress || ToolbarMaterialTransitionToggle is null) return;
            AppSettings.Instance.ToolbarMaterialTransitionEnabled = ToolbarMaterialTransitionToggle.IsOn;
            AppSettings.Instance.Save();
        }

        private void OnToolbarOpacityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppress || ToolbarOpacitySlider is null) return;
            AppSettings.Instance.ToolbarBackgroundOpacity = (int)e.NewValue;
            AppSettings.Instance.Save();
        }

        private void OnToolInteractionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || ToolInteractionCombo is null || ToolInteractionCombo.SelectedIndex < 0) return;
            AppSettings.Instance.UseSelectionArrow = ToolInteractionCombo.SelectedIndex == 1;
            AppSettings.Instance.Save();
        }

        private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress)
            {
                return;
            }
            AppSettings.Instance.Theme = ThemeCombo.SelectedIndex switch
            {
                1 => "light",
                2 => "dark",
                _ => "auto",
            };
            AppSettings.Instance.Save();
        }

        private void OnTouchTrayToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            AppSettings.Instance.TouchFriendlyTrayMenu = TouchTrayToggle.IsOn;
            AppSettings.Instance.Save();
        }

        private void OnShowTextToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress)
            {
                return;
            }
            AppSettings.Instance.ShowToolbarText = ShowTextToggle.IsOn;
            AppSettings.Instance.Save();
        }

        private void OnMarginChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_suppress)
            {
                return;
            }
            AppSettings.Instance.EdgeMargin = (int)Math.Clamp(MarginBox.Value, 0, 60);
            AppSettings.Instance.Save();
        }

        private void OnAutoShowToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress)
            {
                return;
            }
            AppSettings.Instance.AutoShowOverlay = AutoShowToggle.IsOn;
            AppSettings.Instance.Save();
        }


        // ———— 工具栏 ————

        private void OnBottomCollapseScopeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || BottomCollapseScopeCombo is null || BottomCollapseScopeCombo.SelectedIndex < 0) return;
            AppSettings.Instance.CollapseAllBottomToolbars = BottomCollapseScopeCombo.SelectedIndex == 0;
            AppSettings.Instance.Save();
        }

        private void OnEntranceOrderChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || EntranceOrderCombo.SelectedIndex < 0) return;
            AppSettings.Instance.EntranceOrder = (ToolbarEntranceOrder)EntranceOrderCombo.SelectedIndex;
            AppSettings.Instance.Save();
        }

        private void OnZoneToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress)
            {
                return;
            }
            if (sender is not Microsoft.UI.Xaml.Controls.Button toggle || toggle.Tag is not string tag)
            {
                return;
            }

            var settings = AppSettings.Instance;
            bool isOn = !Array.Exists(settings.GetEnabledToolbarLayouts(), layout => layout.ToString() == tag);
            switch (tag)
            {
                case "LeftRail": settings.ShowLeftRail = isOn; break;
                case "RightRail": settings.ShowRightRail = isOn; break;
                case "BottomLeft": settings.ShowBottomLeft = isOn; break;
                case "BottomCenter": settings.ShowBottomCenter = isOn; break;
                case "BottomRight": settings.ShowBottomRight = isOn; break;
            }
            settings.Save();
            RenderToolbarPreview();
            UpdateLayoutWarning();

            // 预览进行中：带新选择重建浮窗（OnShowStartedCore 自带关闭重建）
            if (_previewing)
            {
                App.Debug.DebugLayouts = settings.GetEnabledToolbarLayouts();
                App.Debug.RaiseShowStarted();
            }
        }

        private void UpdateLayoutWarning()
        {
            var settings = AppSettings.Instance;
            bool none = !settings.ShowLeftRail && !settings.ShowRightRail &&
                        !settings.ShowBottomLeft && !settings.ShowBottomCenter && !settings.ShowBottomRight;
            LayoutWarning.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnPreviewToggled(object sender, RoutedEventArgs e)
        {
            if (_previewing)
            {
                _previewing = false;
                App.Debug.RaiseShowEnded();
                PreviewButton.Content = "启动预览";
                return;
            }

            App.Debug.DebugLayouts = AppSettings.Instance.GetEnabledToolbarLayouts();
            App.Debug.RaiseShowStarted();
            _previewing = true;
            PreviewButton.Content = "结束预览";
        }

        // ———— 调试 ————

        private async void OnOpenGuide(object sender, RoutedEventArgs e)
        {
            try { await App.ShowToolbarGuideAsync((sender as FrameworkElement)?.Tag as string == "complete"); }
            catch (Exception ex) { CrashReporter.Report(ex, "settings-guide"); }
        }

        private void OnResetOnboarding(object sender, RoutedEventArgs e)
        {
            bool reset = App.ResetToolbarOnboarding();
            OnboardingResetInfo.Severity = reset ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            OnboardingResetInfo.Title = reset ? "引导记录已重置" : "无法重置引导会话";
            OnboardingResetInfo.Message = reset
                ? (App.ActiveToolbars.Count > 0 ? "正在从第一个工具栏按钮重新开始引导。" : "下次工具栏出现时开始引导，也可以在下方启动模拟放映。")
                : "无法保存引导记录，请检查本地数据目录的写入权限后重试。";
            OnboardingResetInfo.IsOpen = true;
        }

        private void OnDebugSide(object sender, RoutedEventArgs e)
        {
            App.Debug.DebugLayouts = new[] { ToolbarLayout.LeftRail, ToolbarLayout.RightRail };
            App.Debug.RaiseShowStarted();
        }

        private void OnDebugBottom(object sender, RoutedEventArgs e)
        {
            App.Debug.DebugLayouts = new[] { ToolbarLayout.BottomLeft, ToolbarLayout.BottomCenter, ToolbarLayout.BottomRight };
            App.Debug.RaiseShowStarted();
        }

        private void OnDebugStop(object sender, RoutedEventArgs e)
        {
            App.Debug.RaiseShowEnded();
        }
    }
}
