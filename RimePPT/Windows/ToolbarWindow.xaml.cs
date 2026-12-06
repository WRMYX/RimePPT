using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using RimePPT.Controls;
using RimePPT.Core;
using RimePPT.Services;
using Windows.Graphics;
using Windows.UI;

namespace RimePPT.Windows
{
    /// <summary>
    /// 放映浮动的原生 Fluent 工具条窗口：置顶、无边框、不进 Alt-Tab、不抢放映焦点。
    /// 每个窗口只承载一张卡片，窗口与卡片同尺寸（内部无透明区域，避免玻璃底片外露）。
    /// 主题通过 ApplyTheme() 直接换刷子实现（不得改 RequestedTheme，见 XAML 注释）。
    /// </summary>
    public sealed partial class ToolbarWindow : Window
    {

        private static readonly Dictionary<ToolbarCommand, (string Glyph, string Label)> ButtonInfo = new()
        {
            [ToolbarCommand.Prev] = ("\uE76B", "上一页"),
            [ToolbarCommand.Next] = ("\uE76C", "下一页"),
            [ToolbarCommand.Annotate] = ("\uE70F", "批注"),
            [ToolbarCommand.Eraser] = ("\uE75C", "橡皮"),
            [ToolbarCommand.Tools] = ("\uE90F", "工具"),
            [ToolbarCommand.Pages] = ("\uE8A5", "页面导航"),
            [ToolbarCommand.Undo] = ("\uE7A7", "撤销"),
            [ToolbarCommand.Redo] = ("\uE7A6", "重做"),
            [ToolbarCommand.ExitShow] = ("\uE711", "退出"),
            [ToolbarCommand.Spotlight] = ("\uE7B3", "聚光"),
            [ToolbarCommand.Blackout] = ("\uE708", "黑屏"),
            [ToolbarCommand.Timer] = ("\uE916", "计时器"),
            [ToolbarCommand.Export] = ("\uE896", "导出"),
            [ToolbarCommand.NewBoardPage] = ("\uE710", "新增页"),
            [ToolbarCommand.Whiteboard] = ("\uE70F", "画板"),
            [ToolbarCommand.QuickLaunch] = ("\uE8A7", "启动"),
            [ToolbarCommand.CollapseToolbar] = ("\uE70D", "收起"),
        };


        // 点击反馈：亮色 #005FB8（内容白），暗色 #60CDFF（内容黑）——在 ToolbarButton 内实现

        private readonly ToolbarLayout _layout;
        private readonly List<ToolbarButton> _buttons = new();
        private IReadOnlyList<ToolbarCommand> _configuredCommands = Array.Empty<ToolbarCommand>();
        private ToolbarWindow? _detachedExit;
        private ToolbarWindow? _placementOwner;
        private readonly bool _exitOnly;
        private bool _collapsed;
        private bool _changingVisibility;
        private ToolArrowWindow? _expandArrow;
        private ToolbarWindow[]? _collapseGroup;
        private bool _restoreCompanions;
        private readonly Border _backgroundLayer;
        internal void SetWhiteboardContent(bool enabled)
        {
            _detachedExit?.Dismiss(); _detachedExit = null;
            SideList.Items.Clear(); BottomList.Items.Clear(); _buttons.Clear();
            _toolArrow?.Dismiss(); _toolArrow = null; _arrowCommand = null;
            IReadOnlyList<ToolbarCommand> commands = !enabled ? _configuredCommands : _layout switch
            {
                ToolbarLayout.LeftRail or ToolbarLayout.RightRail => new[] { ToolbarCommand.Prev, ToolbarCommand.Next,
                    ToolbarCommand.Annotate, ToolbarCommand.Eraser, ToolbarCommand.Tools, ToolbarCommand.ExitShow },
                ToolbarLayout.BottomLeft => new[] { ToolbarCommand.Prev, ToolbarCommand.Pages, ToolbarCommand.Next },
                ToolbarLayout.BottomRight => new[] { ToolbarCommand.NewBoardPage, ToolbarCommand.Export },
                _ => new[] { ToolbarCommand.Annotate, ToolbarCommand.Eraser, ToolbarCommand.Undo,
                    ToolbarCommand.Redo, ToolbarCommand.Tools, ToolbarCommand.ExitShow }
            };
            var list = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail ? SideList : BottomList;
            if (enabled && _configuredCommands.Contains(ToolbarCommand.CollapseToolbar))
            {
                var boardCommands = commands.ToList();
                boardCommands.Insert(boardCommands.IndexOf(ToolbarCommand.ExitShow), ToolbarCommand.CollapseToolbar);
                commands = boardCommands;
            }
            FillList(list, commands, enabled);
            if (!enabled) AddPinnedLaunchers(list);
            UpdateInteractionControls();
            if (enabled && _buttons.FirstOrDefault(x => x.Command == ToolbarCommand.ExitShow) is { } exit) { exit.Label = "返回"; ToolTipService.SetToolTip(exit, "返回 PPT"); }
            ApplySettings();
            if (!enabled && !_collapsed && !_changingVisibility && _detachedExit is not null && _targetArea is not null)
            {
                _detachedExit._firstPlacement = false; _detachedExit.ShowOn(_targetArea); PositionDetachedExit();
            }
        }
        private ElementTheme _theme = ElementTheme.Default;
        private DisplayArea? _targetArea;
        private bool _firstPlacement = true;
        private PointInt32 _entranceTarget;
        private EventHandler<object>? _frameHandler;
        private bool _warming;
        private bool _prewarmed;
        public event EventHandler? FirstFrameVisible;
        public void BeginEntrance()
        {
            if (!_firstPlacement || _closing || _targetArea is null) return;
            _firstPlacement = false;
            ToolbarEntranceAnimator.Start(this, _layout, _targetArea.OuterBounds, _entranceTarget);
            _detachedExit?.BeginEntrance();
        }
        private bool _closing;
        private ToolArrowWindow? _toolArrow;
        private ToolbarCommand? _arrowCommand;

        public event EventHandler<ToolbarCommand>? ToolbarClicked;
        public event EventHandler<ToolbarCommand>? ToolSettingsRequested;

        public ToolbarWindow(ToolbarLayout layout, IReadOnlyList<ToolbarCommand> commands, bool exitOnly = false)
        {
            _layout = layout;
            _exitOnly = exitOnly;
            InitializeComponent();
            new TransparentBackdrop().Attach(this);
            BuildContent(commands);

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = false;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
            }
            AppWindow.IsShownInSwitchers = false;
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));

            // 先缩到极小，内容完成布局后由 UpdatePlacement 撑到真实尺寸，避免白板闪现
            AppWindow.Resize(new SizeInt32(1, 1));

            HostCard().SizeChanged += (_, _) =>
            {
                if (_warming) return;
                UpdatePlacement();
                if (_placementOwner is { } owner) owner.RootGrid.DispatcherQueue.TryEnqueue(owner.UpdatePlacement);
            };

            var card = HostCard();
            _backgroundLayer = new Border { CornerRadius = card.CornerRadius, IsHitTestVisible = false };
            RootGrid.Children.Insert(0, _backgroundLayer);
            ThemeResources.Attach(this, RootGrid, card, _backgroundLayer);
            ApplyTheme();
            Closed += (_, _) => { CancelFirstFrameNotification(); _expandArrow?.Dismiss(); _toolArrow?.Dismiss(); _toolArrow = null; _detachedExit?.Dismiss(); _detachedExit = null; };
        }

        /// <summary>工具条布局（供 App 定位批注箭头窗）。</summary>
        public ToolbarLayout Layout => _layout;
        internal void SetGuidePreview(bool enabled)
        {
            foreach (var button in _buttons) button.SetGuidePreview(enabled);
        }
        internal void PreviewGuideCommand(ToolbarCommand command)
        {
            foreach (var button in _buttons)
                if (button.Command is ToolbarCommand.Annotate or ToolbarCommand.Eraser or ToolbarCommand.Tools)
                    button.SetGuideSelected(button.Command == command);
        }
        internal TeachingTip CreateGuideTip()
        {
            var tip = new TeachingTip
            {
                ShouldConstrainToRootBounds = false,
                IsLightDismissEnabled = false,
                CloseButtonContent = "跳过",
                ActionButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            RootGrid.Children.Add(tip);
            return tip;
        }
        internal void RemoveGuideTip(TeachingTip tip) => RootGrid.Children.Remove(tip);

        /// <summary>
        /// 指定命令按钮外侧中点的屏幕物理坐标（弹窗锚点）：
        /// 左侧栏在按钮右侧，右侧栏镜像在左侧。
        /// 点击时布局早已完成，TransformToVisual 量测可靠。
        /// </summary>
        public (global::Windows.Foundation.Point Anchor, bool PointRight) GetButtonAnchor(ToolbarCommand command)
        {
            ToolbarButton? target = null;
            foreach (var b in _buttons)
            {
                if (b.Command == command) { target = b; break; }
            }
            if (target is null)
            {
                return (default(global::Windows.Foundation.Point), _layout == ToolbarLayout.LeftRail);
            }

            bool pointRight = _layout == ToolbarLayout.LeftRail;
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;

            double centerY;
            try
            {
                var transform = target.TransformToVisual(RootGrid);
                var pt = transform.TransformPoint(new global::Windows.Foundation.Point(0, 0));
                centerY = pt.Y + target.ActualHeight / 2;
            }
            catch
            {
                // 量测异常时退回工具条垂直中心
                centerY = AppWindow.Size.Height / scale / 2;
            }

            int anchorX = pointRight ? AppWindow.Position.X + AppWindow.Size.Width + 4 : AppWindow.Position.X - 4;
            int anchorY = AppWindow.Position.Y + (int)Math.Round(centerY * scale);
            return (new global::Windows.Foundation.Point(anchorX, anchorY), pointRight);
        }

        /// <summary>笔按钮锚点（箭头窗用）。</summary>
        public (global::Windows.Foundation.Point Anchor, bool PointRight) GetPenAnchor()
        {
            return GetButtonAnchor(ToolbarCommand.Annotate);
        }

        internal int GetButtonCenterX(ToolbarCommand command)
        {
            var button = _buttons.First(b => b.Command == command);
            var point = button.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
            return AppWindow.Position.X + (int)Math.Round((point.X + button.ActualWidth / 2) * scale);
        }

        public FrameworkElement? GetCommandTarget(ToolbarCommand command) => _buttons.FirstOrDefault(b => b.Command == command);
        private int _lastCurrent = -1, _lastTotal = -1;
        public void UpdatePresentation(int current, int total, bool canUndo, bool canRedo)
        {
            bool pageChanged = current != _lastCurrent || total != _lastTotal;
            foreach (var button in _buttons)
            {
                if (pageChanged && button.Command == ToolbarCommand.Pages) button.SetPageNumber(current, total);
                if (button.Command == ToolbarCommand.Undo) button.SetEnabled(canUndo);
                if (button.Command == ToolbarCommand.Redo) button.SetEnabled(canRedo);
            }
            if (pageChanged) { _lastCurrent = current; _lastTotal = total; UpdatePlacement(); }
        }
        public async void Dismiss(bool restoreCompanions = false)
        {
            if (_closing) return;
            _closing = true; RootGrid.IsHitTestVisible = false;
            _restoreCompanions = restoreCompanions;
            if (restoreCompanions && _collapsed) _ = ExpandGroupAsync();
            _expandArrow?.Dismiss(); _expandArrow = null;
            _toolArrow?.Dismiss(); _toolArrow = null;
            try { if (_targetArea is not null && AppWindow.IsVisible) await ToolbarEntranceAnimator.ExitAsync(this, _layout, _targetArea.OuterBounds); }
            catch (Exception ex) { CrashReporter.Log($"toolbar exit: {ex.Message}"); }
            finally { Close(); }
        }
        public void RaiseArrow()
        {
            _toolArrow?.Raise();
            _expandArrow?.Raise();
            if (_detachedExit is { AppWindow.IsVisible: true } exit) WindowPlumbing.RaiseToTopmost(exit);
        }
        public FrameworkElement? GetToolSettingsTarget(ToolbarCommand command)
            => AppSettings.Instance.UseSelectionArrow ? GetCommandTarget(command)
                : _arrowCommand == command ? _toolArrow?.SettingsTarget : null;
        public (global::Windows.Foundation.Point Anchor, bool PointRight) GetSettingsAnchor(ToolbarCommand command)
            => _arrowCommand == command && _toolArrow is not null ? _toolArrow.SettingsAnchor() : GetButtonAnchor(command);

        /// <summary>应用用户设置（主题/按钮文字/边距），并重新定位。</summary>
        public void ApplySettings()
        {
            var settings = AppSettings.Instance;
            _theme = settings.Theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
            ApplyTheme();
            foreach (var button in _buttons)
            {
                button.SetShowText(settings.ShowToolbarText);
                button.UpdatePenColor();
            }
            UpdatePlacement();
            _detachedExit?.ApplySettings();
        }

        /// <summary>覆盖工具条主题：Default 跟随系统，Light/Dark 强制对应模式。</summary>
        public void SetTheme(ElementTheme theme)
        {
            _theme = theme;
            ApplyTheme();
            _detachedExit?.SetTheme(theme);
        }

        /// <summary>显示在指定显示器上：侧栏垂直贴左右缘内缩 12px 居中，底栏贴底缘内缩 12px。</summary>
        public void ShowOn(DisplayArea area)
        {
            if (SideList.Items.Count == 0 && BottomList.Items.Count == 0) return;
            _targetArea = area;
            WindowPlumbing.ApplyPointerNoActivate(this);
            WindowPlumbing.EnableTransparency(this, enableBlur: false);
            WindowPlumbing.RemoveWindowBorder(this);
            WindowPlumbing.RemoveResizableFrame(this);
            _firstPlacement = true;
            UpdatePlacement();
            WindowPlumbing.SetOpacity(this, 0);
            ArmFirstFrameNotification();
            AppWindow.Show(false);
            ApplyTheme();
            if (_detachedExit is not null) { _detachedExit.ShowOn(area); PositionDetachedExit(); }
        }

        internal bool IsWarming => _warming;
        internal bool IsClosing => _closing;
        internal System.Threading.Tasks.Task WaitForEntranceAsync() => System.Threading.Tasks.Task.WhenAll(
            ToolbarEntranceAnimator.WaitForEntranceAsync(this), _detachedExit is null
                ? System.Threading.Tasks.Task.CompletedTask : ToolbarEntranceAnimator.WaitForEntranceAsync(_detachedExit));
        internal async System.Threading.Tasks.Task PrewarmAsync()
        {
            if (_closing || _prewarmed) return;
            _warming = true;
            try
            {
                WindowPlumbing.ApplyPointerNoActivate(this);
                WindowPlumbing.SetClickThrough(this, true);
                WindowPlumbing.SetOpacity(this, 0);
                HostCard().Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                var desired = HostCard().DesiredSize;
                AppWindow.Resize(new SizeInt32(Math.Max(1, (int)Math.Ceiling(desired.Width)), Math.Max(1, (int)Math.Ceiling(desired.Height))));
                AppWindow.Move(new PointInt32(-32000, -32000));
                var complete = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<object>? frame = null;
                frame = (_, _) =>
                {
                    if (!RootGrid.IsLoaded || RootGrid.ActualWidth <= 0) return;
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= frame;
                    complete.TrySetResult(true);
                };
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += frame;
                try
                {
                    AppWindow.Show(false);
                    await complete.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    if (!_closing) _prewarmed = true;
                }
                finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= frame; if (!_closing) AppWindow.Hide(); }
                if (_detachedExit is not null) await _detachedExit.PrewarmAsync();
            }
            finally
            {
                _warming = false;
                if (!_closing) { AppWindow.Hide(); WindowPlumbing.SetClickThrough(this, false); }
            }
        }

        private void CancelFirstFrameNotification()
        {
            if (_frameHandler is not null) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _frameHandler;
            _frameHandler = null;
        }
        private void ArmFirstFrameNotification()
        {
            CancelFirstFrameNotification();
            int frames = 0;
            _frameHandler = (_, _) =>
            {
                if (!RootGrid.IsLoaded || RootGrid.ActualWidth <= 0 || ++frames < 2) return;
                CancelFirstFrameNotification();
                if (!_closing)
                {
                    WindowPlumbing.SetOpacity(this, 255);
                    FirstFrameVisible?.Invoke(this, EventArgs.Empty);
                }
            };
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += _frameHandler;
        }

        /// <summary>同步某命令按钮的选中态（批注/橡皮开关样态）。</summary>
        public void SetCommandChecked(ToolbarCommand command, bool isChecked)
        {
            if (_closing) return;
            foreach (var button in _buttons)
            {
                if (button.Command == command)
                {
                    button.SetChecked(isChecked);
                }
            }
            if (!_buttons.Any(b => b.Command == command))
            {
                if (_arrowCommand == command) { _toolArrow?.Hide(); _arrowCommand = null; }
                return;
            }
            if (AppSettings.Instance.UseSelectionArrow || _collapsed)
            {
                _toolArrow?.Hide(); _arrowCommand = null;
                return;
            }
            if (isChecked)
            {
                _arrowCommand = command;
                GetOrCreateArrow().ShowFor(command);
            }
            else if (!isChecked && _arrowCommand == command)
            {
                _toolArrow?.Hide(); _arrowCommand = null;
            }
        }

        private ToolArrowWindow GetOrCreateArrow() => _toolArrow ??= new ToolArrowWindow(this,
            command => ToolSettingsRequested?.Invoke(this, command));

        internal System.Threading.Tasks.Task PrewarmToolArrowAsync()
        {
            if (_closing || !_buttons.Any(b => b.Command is ToolbarCommand.Annotate or ToolbarCommand.Eraser))
                return System.Threading.Tasks.Task.CompletedTask;
            return GetOrCreateArrow().PrewarmAsync();
        }

        internal IReadOnlyList<ToolbarCommand> OrderedCommands => _configuredCommands;

        private void BuildContent(IReadOnlyList<ToolbarCommand> commands)
        {
            _configuredCommands = commands.ToArray();
            bool vertical = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
            (vertical ? SideCard : BottomCard).Visibility = Visibility.Visible;
            FillList(vertical ? SideList : BottomList, commands);
            AddPinnedLaunchers(vertical ? SideList : BottomList);
            UpdateInteractionControls();
        }

        private bool IsBottom => _layout is ToolbarLayout.BottomLeft or ToolbarLayout.BottomCenter or ToolbarLayout.BottomRight;

        private void FillList(Microsoft.UI.Xaml.Controls.ItemsControl list, IReadOnlyList<ToolbarCommand> commands, bool whiteboard = false)
        {
            foreach (var command in commands)
            {
                var settings = AppSettings.Instance;
                if (!_exitOnly && command == ToolbarCommand.ExitShow && settings.DeveloperModeEnabled && settings.SeparateExitToolbarEnabled && !whiteboard && commands.Count > 1)
                {
                    _detachedExit = new ToolbarWindow(_layout, new[] { ToolbarCommand.ExitShow }, true);
                    _detachedExit._placementOwner = this;
                    _detachedExit.ToolbarClicked += (_, c) => ToolbarClicked?.Invoke(this, c);
                    continue;
                }
                if (!_exitOnly && command == ToolbarCommand.ExitShow && settings.DeveloperModeEnabled && settings.ExitSeparatorEnabled && list.Items.Count > 0)
                {
                    bool vertical = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
                    list.Items.Add(new Border { Height = vertical ? 1 : double.NaN, Width = vertical ? double.NaN : 1,
                        MinHeight = vertical ? 1 : 28, Margin = new Thickness(6),
                        Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] });
                }
                var (glyph, label) = ButtonInfo[command];
                if (command == ToolbarCommand.CollapseToolbar)
                    glyph = _layout == ToolbarLayout.LeftRail ? "\uE76B"
                        : _layout == ToolbarLayout.RightRail ? "\uE76C" : glyph;
                var button = new ToolbarButton { Icon = glyph, Label = label, Command = command };
                if (IsBottom) button.SetSquareSize();
                button.Clicked += OnButtonClicked;
                _buttons.Add(button);
                list.Items.Add(button);
            }
        }

        internal void UpdateInteractionControls()
        {
            if (_exitOnly || _closing) return;
            var list = IsBottom ? BottomList : SideList;
            var pointer = _buttons.FirstOrDefault(button => button.Command == ToolbarCommand.SelectPointer);
            bool showPointer = AppSettings.Instance.UseSelectionArrow &&
                _buttons.Any(button => button.Command is ToolbarCommand.Annotate or ToolbarCommand.Eraser);
            if (showPointer == (pointer is not null)) return;
            if (pointer is not null)
            {
                list.Items.Remove(pointer);
                _buttons.Remove(pointer);
                return;
            }

            pointer = new ToolbarButton { Label = "鼠标", Command = ToolbarCommand.SelectPointer };
            if (IsBottom) pointer.SetSquareSize();
            pointer.Clicked += OnButtonClicked;
            _buttons.Add(pointer);
            list.Items.Insert(0, pointer);
        }

        private async Task CollapseAsync()
        {
            if (_closing || _collapsed || _changingVisibility || _targetArea is not { } area) return;
            App.CloseToolbarMenus();
            _restoreCompanions = false;
            _collapseGroup = _layout == ToolbarLayout.BottomCenter && AppSettings.Instance.CollapseAllBottomToolbars
                ? App.ActiveToolbars.Where(toolbar => toolbar.IsBottom).ToArray()
                : new[] { this };
            await Task.WhenAll(_collapseGroup.Select(toolbar => toolbar.HideForCollapseAsync()));
            if (_closing || !_collapsed || _restoreCompanions)
            {
                if (!_closing || _restoreCompanions) await ExpandGroupAsync();
                return;
            }
            try
            {
                _expandArrow ??= new ToolArrowWindow(this, async _ => await ExpandGroupAsync(), expandArea: area);
                _expandArrow.ShowFor(ToolbarCommand.CollapseToolbar);
            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "toolbar-expand-arrow");
                await ExpandGroupAsync();
            }
        }

        internal void RestoreOnLayoutChange()
        {
            if (_collapseGroup is null) return;
            _restoreCompanions = true;
            if (_collapsed) _ = ExpandGroupAsync();
        }

        private async Task ExpandGroupAsync()
        {
            if (_collapseGroup is not { } group) return;
            _collapseGroup = null;
            _expandArrow?.Hide();
            await Task.WhenAll(group.Select(toolbar => toolbar.ExpandAsync()));
            if (!_closing) App.RefreshToolbarToolSelection();
        }

        private async Task HideForCollapseAsync()
        {
            if (_closing || _collapsed || _changingVisibility || !AppWindow.IsVisible || _targetArea is not { } area) return;
            _changingVisibility = true;
            RootGrid.IsHitTestVisible = false;
            var exit = _detachedExit;
            if (exit is not null) exit.RootGrid.IsHitTestVisible = false;
            try
            {
                _toolArrow?.Hide(); _arrowCommand = null;
                var motion = ToolbarEntranceAnimator.ExitAsync(this, _layout, area.OuterBounds, reverseEntrance: true);
                if (exit is { AppWindow.IsVisible: true })
                    await Task.WhenAll(motion, ToolbarEntranceAnimator.ExitAsync(exit, _layout, area.OuterBounds, reverseEntrance: true));
                else
                    await motion;
                if (_closing) return;
                _collapsed = true;
                AppWindow.Hide();
                _detachedExit?.AppWindow.Hide();

            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "toolbar-collapse");
                if (!_closing)
                {
                    _collapsed = false;
                    ShowOn(area);
                    BeginEntrance();
                }
            }
            finally
            {
                _changingVisibility = false;
                if (!_closing)
                {
                    RootGrid.IsHitTestVisible = true;
                    if (_detachedExit is not null) _detachedExit.RootGrid.IsHitTestVisible = true;
                }
            }
        }

        private async Task ExpandAsync()
        {
            if (_closing || !_collapsed || _changingVisibility || _targetArea is not { } area) return;
            _changingVisibility = true;
            RootGrid.IsHitTestVisible = false;
            try
            {
                _collapsed = false;
                ShowOn(area);
                BeginEntrance();
                await WaitForEntranceAsync();
            }
            catch (Exception ex)
            {
                CrashReporter.Report(ex, "toolbar-expand");
                if (!_closing && !AppWindow.IsVisible)
                {
                    UpdatePlacement();
                    AppWindow.Show(false);
                }
            }
            finally
            {
                _changingVisibility = false;
                if (!_closing) RootGrid.IsHitTestVisible = true;
            }
        }

        private Microsoft.UI.Xaml.Controls.Border HostCard()
        {
            return _layout == ToolbarLayout.LeftRail || _layout == ToolbarLayout.RightRail ? SideCard : BottomCard;
        }

        private async void OnButtonClicked(object? sender, ToolbarCommand command)
        {
            if (_changingVisibility) return;
            if (command == ToolbarCommand.CollapseToolbar) await CollapseAsync();
            else ToolbarClicked?.Invoke(this, command);
        }

        private void ApplyTheme()
        {
            RootGrid.RequestedTheme = _theme;
            HostCard().BorderThickness = new Thickness(1);
            _backgroundLayer.Opacity = AppSettings.Instance.ToolbarBackgroundOpacity / 100d;
        }

        private void UpdatePlacement()
        {
            if (_targetArea is null || _closing || _collapsed)
            {
                return;
            }

            // 用期望尺寸（而非受窗口约束的实际尺寸）决定窗口大小，
            // 否则初始 1x1 窗口会把内容压扁并互相锁死
            var card = HostCard();
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            if (_placementOwner is { } sizingOwner)
            {
                bool side = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
                if (side) card.Width = sizingOwner.AppWindow.Size.Width / scale;
                else card.Height = sizingOwner.AppWindow.Size.Height / scale;
                var sample = sizingOwner._buttons.FirstOrDefault(x => x.Command != ToolbarCommand.Pages);
                if (sample is not null && !IsBottom)
                {
                    sample.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    var ownerCard = sizingOwner.HostCard();
                    double insetX = ownerCard.Padding.Left + ownerCard.Padding.Right + ownerCard.BorderThickness.Left + ownerCard.BorderThickness.Right;
                    double insetY = ownerCard.Padding.Top + ownerCard.Padding.Bottom + ownerCard.BorderThickness.Top + ownerCard.BorderThickness.Bottom;
                    foreach (var button in _buttons) button.MatchSize(
                        side ? Math.Max(44, card.Width - insetX) : sample.DesiredSize.Width,
                        side ? sample.DesiredSize.Height : Math.Max(44, card.Height - insetY));
                }
            }
            var bounds = _targetArea.OuterBounds;
            double margin = AppSettings.Instance.EdgeMargin * scale;
            bool rail = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
            double reservedHeight = _detachedExit is not null && rail ? _detachedExit.AppWindow.Size.Height + 8 * scale : 0;
            double reservedWidth = _detachedExit is not null && !rail ? _detachedExit.AppWindow.Size.Width + 8 * scale : 0;
            double sideLimit = Math.Max(44, (bounds.Height - 2 * margin - reservedHeight) / scale - 6);
            double bottomLimit = Math.Max(44, (bounds.Width - 2 * margin - reservedWidth) / scale - 6);
            ConfigureWrapPanel(SideList, sideLimit);
            ConfigureWrapPanel(BottomList, bottomLimit);
            SideList.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            BottomList.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            card.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            int width = (int)Math.Ceiling(card.DesiredSize.Width * scale);
            int height = (int)Math.Ceiling(card.DesiredSize.Height * scale);
            if (width <= 0 || height <= 0)
            {
                return;
            }

            bool sizeChanged = AppWindow.Size.Width != width || AppWindow.Size.Height != height;
            if (sizeChanged) AppWindow.Resize(new SizeInt32(width, height));
            if (sizeChanged && _detachedExit is not null) _detachedExit.UpdatePlacement();
            if (_placementOwner is { } owner)
            {
                owner.PositionDetachedExit();
                return;
            }

            // 以整块屏幕（OuterBounds）为基准，而不是扣除任务栏的工作区，
            // 边距来自用户设置
            int x;
            int y;
            bool vertical = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
            int gap = (int)Math.Ceiling(8 * scale);
            int groupWidth = width + (_detachedExit is not null && !vertical ? _detachedExit.AppWindow.Size.Width + gap : 0);
            int groupHeight = height + (_detachedExit is not null && vertical ? _detachedExit.AppWindow.Size.Height + gap : 0);
            switch (_layout)
            {
                case ToolbarLayout.LeftRail:
                    x = bounds.X + (int)margin;
                    y = bounds.Y + (bounds.Height - groupHeight) / 2;
                    break;
                case ToolbarLayout.RightRail:
                    x = bounds.X + bounds.Width - width - (int)margin;
                    y = bounds.Y + (bounds.Height - groupHeight) / 2;
                    break;
                case ToolbarLayout.BottomLeft:
                    x = bounds.X + (int)margin;
                    y = bounds.Y + bounds.Height - height - (int)margin;
                    break;
                case ToolbarLayout.BottomCenter:
                    x = bounds.X + (bounds.Width - groupWidth) / 2;
                    y = bounds.Y + bounds.Height - height - (int)margin;
                    break;
                default: // BottomRight
                    x = bounds.X + bounds.Width - groupWidth - (int)margin;
                    y = bounds.Y + bounds.Height - height - (int)margin;
                    break;
            }

            var target = new PointInt32(x,y);
            _entranceTarget = target;
            if (_firstPlacement)
            {
                _entranceTarget = target;
                AppWindow.Move(_layout switch
                {
                    ToolbarLayout.LeftRail => new PointInt32(bounds.X - width, y),
                    ToolbarLayout.RightRail => new PointInt32(bounds.X + bounds.Width, y),
                    _ => new PointInt32(x, bounds.Y + bounds.Height)
                });
            }
            else if (!ToolbarEntranceAnimator.Retarget(this, target)) AppWindow.Move(target);
            WindowPlumbing.RemoveWindowBorder(this);
            PositionDetachedExit();
        }
        private void PositionDetachedExit()
        {
            if (_detachedExit is null || _targetArea is null) return;
            var p = _entranceTarget; var size = AppWindow.Size; var child = _detachedExit.AppWindow.Size;
            bool vertical = _layout is ToolbarLayout.LeftRail or ToolbarLayout.RightRail;
            var bounds = _targetArea.OuterBounds;
            int gap = (int)Math.Ceiling(8 * (RootGrid.XamlRoot?.RasterizationScale ?? 1));
            int x = vertical ? p.X + (size.Width - child.Width) / 2 : p.X + size.Width + gap;
            int y = vertical ? p.Y + size.Height + gap : p.Y + size.Height - child.Height;
            x = Math.Clamp(x, bounds.X, Math.Max(bounds.X, bounds.X + bounds.Width - child.Width));
            y = Math.Clamp(y, bounds.Y, Math.Max(bounds.Y, bounds.Y + bounds.Height - child.Height));
            var target = new PointInt32(x, y);
            _detachedExit._entranceTarget = target;
            if (_detachedExit._firstPlacement)
                _detachedExit.AppWindow.Move(vertical
                    ? new PointInt32(_layout == ToolbarLayout.LeftRail ? bounds.X - child.Width : bounds.X + bounds.Width, y)
                    : new PointInt32(x, bounds.Y + bounds.Height));
            else if (!ToolbarEntranceAnimator.Retarget(_detachedExit, target)) _detachedExit.AppWindow.Move(target);
        }

        private static void ConfigureWrapPanel(DependencyObject node, double limit)
        {
            if (node is RimePPT.Controls.ToolbarWrapPanel panel) { panel.PrimaryLimit = limit; return; }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                ConfigureWrapPanel(VisualTreeHelper.GetChild(node, i), limit);
        }
    }
}
