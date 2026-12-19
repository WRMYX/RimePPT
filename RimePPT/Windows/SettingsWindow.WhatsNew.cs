using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using RimePPT.Core;
using RimePPT.Services;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace RimePPT.Windows;

public sealed partial class SettingsWindow
{
    private sealed record HighlightSlide(string? Title, string? Text, string? Glyph, string? Caption, string? Media);
    private sealed record Highlight(string Title, string Text, string Glyph, string Caption, string Media, HighlightSlide[]? Slides = null);
    private sealed record ResolvedSlide(string Title, string Text, string Glyph, string Caption, string Media);

    private sealed class SlideSlot
    {
        public required ResolvedSlide Data { get; init; }
        public required Border Frame { get; init; }
        public required UIElement Illustration { get; set; }
    }

    private sealed class WhatsNewPageView
    {
        public required Grid Root { get; init; }
        public required Border MediaContainer { get; init; }
        public required SlideSlot[] Slides { get; init; }
        public FlipView? SlideFlip { get; init; }
        public PipsPager? SlidePips { get; init; }
        public required TextBlock TitleBlock { get; init; }
        public required TextBlock BodyBlock { get; init; }
        public required StackPanel TextStack { get; init; }
        public required ScrollViewer TextScroll { get; init; }
        public int ActiveSlideIndex { get; set; }
    }

    private sealed class CapsuleIndicator
    {
        private const float ActiveWidth = 22f;
        private const float InactiveWidth = 6f;
        private const float PillHeight = 6f;
        private const float Spacing = 7f;
        private const float Corner = 3f;

        private readonly Compositor _compositor;
        private readonly ShapeVisual _visual;
        private readonly CompositionRoundedRectangleGeometry[] _geometries;
        private readonly CompositionSpriteShape[] _shapes;
        private readonly CompositionColorBrush[] _brushes;
        private int _activeIndex;

        public Border Host { get; }

        public CapsuleIndicator(int count, Visual hostAnchor, bool dark)
        {
            _compositor = hostAnchor.Compositor;
            float totalWidth = count <= 1 ? 0 : (count - 1) * (InactiveWidth + Spacing) + ActiveWidth;
            Host = new Border
            {
                Width = totalWidth,
                Height = PillHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                IsHitTestVisible = false,
                Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed,
            };
            AutomationProperties.SetAccessibilityView(Host, AccessibilityView.Raw);

            _visual = _compositor.CreateShapeVisual();
            _visual.Size = new Vector2(totalWidth, PillHeight);
            _geometries = new CompositionRoundedRectangleGeometry[count];
            _shapes = new CompositionSpriteShape[count];
            _brushes = new CompositionColorBrush[count];

            var activeColor = ResolveActiveColor(dark);
            var inactiveColor = ResolveInactiveColor(dark);
            for (int i = 0; i < count; i++)
            {
                var geom = _compositor.CreateRoundedRectangleGeometry();
                geom.CornerRadius = new Vector2(Corner, Corner);
                var brush = _compositor.CreateColorBrush(i == 0 ? activeColor : inactiveColor);
                var shape = _compositor.CreateSpriteShape(geom);
                shape.FillBrush = brush;
                _visual.Shapes.Add(shape);
                _geometries[i] = geom;
                _shapes[i] = shape;
                _brushes[i] = brush;
            }
            ElementCompositionPreview.SetElementChildVisual(Host, _visual);
            Apply(0, dark, animate: false, durationMs: 0);
        }

        public void Apply(int activeIndex, bool dark, bool animate, int durationMs)
        {
            _activeIndex = activeIndex;
            if (_shapes.Length <= 1) return;
            var activeColor = ResolveActiveColor(dark);
            var inactiveColor = ResolveInactiveColor(dark);
            var ease = animate
                ? _compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.80f), new Vector2(0.20f, 1.00f))
                : null;
            var duration = TimeSpan.FromMilliseconds(durationMs);

            float x = 0f;
            for (int i = 0; i < _shapes.Length; i++)
            {
                bool active = i == activeIndex;
                float width = active ? ActiveWidth : InactiveWidth;
                var targetSize = new Vector2(width, PillHeight);
                var targetOffset = new Vector2(x, 0f);
                var targetColor = active ? activeColor : inactiveColor;
                x += width + Spacing;

                if (!animate || ease is null)
                {
                    _geometries[i].StopAnimation("Size");
                    _shapes[i].StopAnimation("Offset");
                    _brushes[i].StopAnimation("Color");
                    _geometries[i].Size = targetSize;
                    _shapes[i].Offset = targetOffset;
                    _brushes[i].Color = targetColor;
                }
                else
                {
                    var sizeAnim = _compositor.CreateVector2KeyFrameAnimation();
                    sizeAnim.Duration = duration;
                    sizeAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    sizeAnim.InsertKeyFrame(1f, targetSize, ease);
                    _geometries[i].StartAnimation("Size", sizeAnim);

                    var offsetAnim = _compositor.CreateVector2KeyFrameAnimation();
                    offsetAnim.Duration = duration;
                    offsetAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    offsetAnim.InsertKeyFrame(1f, targetOffset, ease);
                    _shapes[i].StartAnimation("Offset", offsetAnim);

                    var colorAnim = _compositor.CreateColorKeyFrameAnimation();
                    colorAnim.Duration = duration;
                    colorAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    colorAnim.InsertKeyFrame(1f, targetColor, ease);
                    _brushes[i].StartAnimation("Color", colorAnim);
                }
            }
        }

        public void RefreshTheme(bool dark) => Apply(_activeIndex, dark, animate: false, durationMs: 0);

        public void Stop()
        {
            for (int i = 0; i < _shapes.Length; i++)
            {
                _geometries[i].StopAnimation("Size");
                _shapes[i].StopAnimation("Offset");
                _brushes[i].StopAnimation("Color");
            }
            ElementCompositionPreview.SetElementChildVisual(Host, null);
        }

        private static Color ResolveActiveColor(bool dark)
        {
            string key = dark ? "SystemAccentColorLight2" : "SystemAccentColorDark1";
            if (Application.Current.Resources.TryGetValue(key, out object? value) && value is Color c) return c;
            if (Application.Current.Resources.TryGetValue("SystemAccentColor", out object? fallback) && fallback is Color fc) return fc;
            return dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 103, 192);
        }

        private static Color ResolveInactiveColor(bool dark) =>
            dark ? Color.FromArgb(92, 255, 255, 255) : Color.FromArgb(88, 0, 0, 0);
    }

    private sealed class WhatsNewSession
    {
        public required bool Manual { get; init; }
        public required WhatsNewPageView[] Pages { get; init; }
        public required Grid StageGrid { get; init; }
        public required CapsuleIndicator Indicator { get; init; }
        public required ColumnDefinition FirstSpacer { get; init; }
        public required ColumnDefinition MiddleColumn { get; init; }
        public required Button SkipButton { get; init; }
        public required Button PreviousButton { get; init; }
        public required Button PrimaryButton { get; init; }
        public required TextBlock PrimaryLabel { get; init; }
        public required DispatcherTimer WatchTimer { get; init; }
        public int CurrentIndex { get; set; }
        public bool Transitioning { get; set; }
        public CompositionScopedBatch? ActiveBatch { get; set; }
        public CancellationTokenSource? MediaCts { get; set; }
        public MediaPlayer? Player { get; set; }
        public MediaPlayerElement? MediaElement { get; set; }
    }

    private WhatsNewSession? _whatsNew;

    private bool WhatsNewAllowsHorizontalArrows =>
        _whatsNew is { } session &&
        session.CurrentIndex >= 0 && session.CurrentIndex < session.Pages.Length &&
        session.Pages[session.CurrentIndex].Slides.Length > 1;

    static string HighlightsRoot => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(AppLog.Root)!, "WhatsNew");
    static string SeenFile => System.IO.Path.Combine(HighlightsRoot, GitHubUpdateService.InstalledVersion + ".seen");

    internal static void MarkInitialHighlights()
    {
        try
        {
            Directory.CreateDirectory(HighlightsRoot);
            File.WriteAllText(SeenFile, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex) { CrashReporter.Report(ex, "highlights-seen"); }
    }

    private void OnWhatsNew(object sender, RoutedEventArgs e) => ShowHighlights(true);

    private void ShowHighlights(bool manual)
    {
        if (_closed || _whatsNew is not null || (!manual && (UpdateBlocked || File.Exists(SeenFile)))) return;
        try
        {
            Highlight[]? pages = LoadHighlightsManifest();
            if (pages is null || pages.Length == 0)
            {
                WhatsNewButton.Visibility = Visibility.Collapsed;
                return;
            }
            if (UpdateBlocked) return;

            ClosePicker();
            bool dark = WindowRoot.ActualTheme == ElementTheme.Dark;

            var contentRoot = new Grid { RowSpacing = 12 };
            contentRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            contentRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Clipped page stage
            contentRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Outer topic indicator

            string titleText = GitHubUpdateService.FormatWhatsNewTitle(
                GitHubUpdateService.InstalledVersion, GitHubUpdateService.IsReleaseBuild);
            var header = new TextBlock
            {
                Text = titleText,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetRow(header, 0);
            contentRoot.Children.Add(header);

            var stageGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            stageGrid.SizeChanged += (_, _) => UpdateStageClip(stageGrid);
            Grid.SetRow(stageGrid, 1);
            contentRoot.Children.Add(stageGrid);

            var anchorVisual = ElementCompositionPreview.GetElementVisual(WindowRoot);
            var indicator = new CapsuleIndicator(pages.Length, anchorVisual, dark);
            indicator.Host.Margin = new Thickness(0, 4, 0, 0);
            Grid.SetRow(indicator.Host, 2);
            contentRoot.Children.Add(indicator.Host);

            // Official WinUI 3 ContentDialog CommandSpace grid:
            // Equal-width * columns, 8 DIP ContentDialogButtonSpacing, 32 DIP ContentDialogButtonHeight.
            var commandGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            var col0 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            var firstSpacer = new ColumnDefinition { Width = new GridLength(0) };
            var middleColumn = new ColumnDefinition { Width = new GridLength(0) };
            var secondSpacer = new ColumnDefinition { Width = new GridLength(8) };
            var col4 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            commandGrid.ColumnDefinitions.Add(col0);
            commandGrid.ColumnDefinitions.Add(firstSpacer);
            commandGrid.ColumnDefinitions.Add(middleColumn);
            commandGrid.ColumnDefinitions.Add(secondSpacer);
            commandGrid.ColumnDefinitions.Add(col4);

            var skipButton = new Button
            {
                Content = "跳过",
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var previousButton = new Button
            {
                Content = "上一项",
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var primaryLabel = new TextBlock
            {
                Text = pages.Length > 1 ? "下一项" : "完成",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var primaryButton = new Button
            {
                Content = primaryLabel,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            Grid.SetColumn(skipButton, 0);
            Grid.SetColumn(previousButton, 2);
            Grid.SetColumn(primaryButton, 4);

            commandGrid.Children.Add(skipButton);
            commandGrid.Children.Add(previousButton);
            commandGrid.Children.Add(primaryButton);

            var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            var pageViews = new WhatsNewPageView[pages.Length];
            var session = new WhatsNewSession
            {
                Manual = manual,
                Pages = pageViews,
                StageGrid = stageGrid,
                Indicator = indicator,
                FirstSpacer = firstSpacer,
                MiddleColumn = middleColumn,
                SkipButton = skipButton,
                PreviousButton = previousButton,
                PrimaryButton = primaryButton,
                PrimaryLabel = primaryLabel,
                WatchTimer = watch,
            };

            for (int i = 0; i < pages.Length; i++)
            {
                int pageIndex = i;
                var view = BuildPageView(session, pageIndex, pages[i], dark);
                view.Root.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
                stageGrid.Children.Add(view.Root);
                pageViews[i] = view;
            }

            _whatsNew = session;

            skipButton.Click += (_, _) =>
            {
                if (!ReferenceEquals(_whatsNew, session)) return;
                CloseHighlights(recordSeen: true);
            };
            previousButton.Click += (_, _) => OnWhatsNewPreviousClicked(session);
            primaryButton.Click += (_, _) => OnWhatsNewPrimaryClicked(session);
            watch.Tick += (_, _) => { if (UpdateBlocked) CloseHighlights(); };

            WhatsNewContentHost.Child = contentRoot;
            WhatsNewCommandHost.Child = commandGrid;
            ElementCompositionPreview.SetIsTranslationEnabled(WhatsNewCard, true);
            UpdateCommandButtons(session, animate: false);
            UpdateWhatsNewBounds();
            WhatsNewOverlay.Visibility = Visibility.Visible;
            PlayOverlayEntrance();

            if (!manual) MarkInitialHighlights();

            watch.Start();
            LoadSlideMediaAsync(session, 0, 0);
            primaryButton.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            CrashReporter.Report(ex, "whats-new");
            CloseHighlights();
        }
    }

    private WhatsNewPageView BuildPageView(WhatsNewSession session, int pageIndex, Highlight page, bool dark)
    {
        var resolvedSlides = ResolveSlides(page);
        bool multiSlide = resolvedSlides.Length > 1;

        var pageGrid = new Grid { RowSpacing = 12 };
        pageGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Media (+ optional sub-slide PipsPager)
        pageGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Title + body text
        ElementCompositionPreview.SetIsTranslationEnabled(pageGrid, true);

        var slots = new SlideSlot[resolvedSlides.Length];
        for (int s = 0; s < resolvedSlides.Length; s++)
        {
            var slideData = resolvedSlides[s];
            var illustration = BuildOfflineIllustration(slideData, dark);
            var frame = new Border
            {
                Background = BuildMediaBackdrop(dark),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = illustration,
            };
            slots[s] = new SlideSlot
            {
                Data = slideData,
                Frame = frame,
                Illustration = illustration,
            };
        }

        FlipView? slideFlip = null;
        PipsPager? slidePips = null;
        UIElement mediaChild;
        if (multiSlide)
        {
            // Native WinUI 3 FlipView provides genuine Windows 11 16x38 left/right navigation arrows
            // and smooth intra-topic multi-image / multi-slide browsing.
            slideFlip = new FlipView
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            foreach (var slot in slots) slideFlip.Items.Add(slot.Frame);
            mediaChild = slideFlip;

            slidePips = new PipsPager
            {
                NumberOfPages = resolvedSlides.Length,
                SelectedPageIndex = 0,
                PreviousButtonVisibility = PipsPagerButtonVisibility.Collapsed,
                NextButtonVisibility = PipsPagerButtonVisibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }
        else
        {
            mediaChild = slots[0].Frame;
        }

        var mediaContainer = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = BuildMediaBackdrop(dark),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = mediaChild,
        };
        if (slidePips is not null)
        {
            var mediaBlock = new StackPanel { Spacing = 6 };
            mediaBlock.Children.Add(mediaContainer);
            mediaBlock.Children.Add(slidePips);
            Grid.SetRow(mediaBlock, 0);
            pageGrid.Children.Add(mediaBlock);
        }
        else
        {
            Grid.SetRow(mediaContainer, 0);
            pageGrid.Children.Add(mediaContainer);
        }

        var firstSlide = resolvedSlides[0];
        var titleBlock = new TextBlock
        {
            Text = firstSlide.Title,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var bodyBlock = new TextBlock
        {
            Text = firstSlide.Text,
            FontSize = 14,
            LineHeight = 22,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        var textStack = new StackPanel { Spacing = 6 };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(bodyBlock);

        var textScroll = new ScrollViewer
        {
            Content = textStack,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        Grid.SetRow(textScroll, 1);
        pageGrid.Children.Add(textScroll);

        var pageView = new WhatsNewPageView
        {
            Root = pageGrid,
            MediaContainer = mediaContainer,
            Slides = slots,
            SlideFlip = slideFlip,
            SlidePips = slidePips,
            TitleBlock = titleBlock,
            BodyBlock = bodyBlock,
            TextStack = textStack,
            TextScroll = textScroll,
        };

        if (slideFlip is not null && slidePips is not null)
        {
            bool syncing = false;
            slideFlip.SelectionChanged += (_, _) =>
            {
                if (syncing || _closed || !ReferenceEquals(_whatsNew, session)) return;
                int nextSlide = slideFlip.SelectedIndex;
                if (nextSlide < 0 || nextSlide >= pageView.Slides.Length) return;
                syncing = true;
                try
                {
                    if (slidePips.SelectedPageIndex != nextSlide) slidePips.SelectedPageIndex = nextSlide;
                }
                finally { syncing = false; }
                ApplyActiveSlide(session, pageIndex, pageView, nextSlide);
            };
            slidePips.SelectedIndexChanged += (_, _) =>
            {
                if (syncing || _closed || !ReferenceEquals(_whatsNew, session)) return;
                int nextSlide = slidePips.SelectedPageIndex;
                if (nextSlide < 0 || nextSlide >= pageView.Slides.Length) return;
                syncing = true;
                try
                {
                    if (slideFlip.SelectedIndex != nextSlide) slideFlip.SelectedIndex = nextSlide;
                }
                finally { syncing = false; }
                ApplyActiveSlide(session, pageIndex, pageView, nextSlide);
            };
        }

        return pageView;
    }

    private void ApplyActiveSlide(WhatsNewSession session, int pageIndex, WhatsNewPageView pageView, int slideIndex)
    {
        if (slideIndex < 0 || slideIndex >= pageView.Slides.Length) return;
        bool changed = slideIndex != pageView.ActiveSlideIndex;
        pageView.ActiveSlideIndex = slideIndex;
        var data = pageView.Slides[slideIndex].Data;

        bool textChanged = !string.Equals(pageView.TitleBlock.Text, data.Title, StringComparison.Ordinal) ||
                           !string.Equals(pageView.BodyBlock.Text, data.Text, StringComparison.Ordinal);
        if (textChanged)
        {
            pageView.TitleBlock.Text = data.Title;
            pageView.BodyBlock.Text = data.Text;
            pageView.TextScroll.ChangeView(null, 0, null, disableAnimation: true);
            if (changed && new UISettings().AnimationsEnabled)
            {
                var visual = ElementCompositionPreview.GetElementVisual(pageView.TextStack);
                var compositor = visual.Compositor;
                var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.80f), new Vector2(0.20f, 1.00f));
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.Duration = TimeSpan.FromMilliseconds(150);
                fade.InsertKeyFrame(0f, 0.25f);
                fade.InsertKeyFrame(1f, 1f, ease);
                visual.StartAnimation("Opacity", fade);
            }
        }

        if (session.CurrentIndex == pageIndex)
            LoadSlideMediaAsync(session, pageIndex, slideIndex);
    }

    private static ResolvedSlide[] ResolveSlides(Highlight page)
    {
        string baseTitle = page.Title ?? string.Empty;
        string baseText = page.Text ?? string.Empty;
        string baseGlyph = page.Glyph ?? string.Empty;
        string baseCaption = page.Caption ?? string.Empty;
        string baseMedia = page.Media ?? string.Empty;

        if (page.Slides is not { Length: > 0 } slides)
            return new[] { new ResolvedSlide(baseTitle, baseText, baseGlyph, baseCaption, baseMedia) };

        return slides.Select(s => new ResolvedSlide(
            string.IsNullOrWhiteSpace(s.Title) ? baseTitle : s.Title,
            string.IsNullOrWhiteSpace(s.Text) ? baseText : s.Text,
            string.IsNullOrWhiteSpace(s.Glyph) ? baseGlyph : s.Glyph,
            string.IsNullOrWhiteSpace(s.Caption) ? baseCaption : s.Caption,
            s.Media ?? string.Empty)).ToArray();
    }

    private static Highlight[]? LoadHighlightsManifest()
    {
        try
        {
            using var stream = typeof(SettingsWindow).Assembly.GetManifestResourceStream("RimePPT.WhatsNew.json");
            if (stream is null) return null;
            var pages = JsonSerializer.Deserialize<Highlight[]>(stream);
            return pages is { Length: > 0 } ? pages : null;
        }
        catch (Exception ex)
        {
            CrashReporter.Report(ex, "whats-new-manifest");
            return null;
        }
    }

    private void OnWhatsNewPreviousClicked(WhatsNewSession session)
    {
        if (_closed || !ReferenceEquals(_whatsNew, session) || session.Transitioning) return;
        if (session.CurrentIndex <= 0) return;
        NavigateHighlightsPage(session, session.CurrentIndex - 1);
    }

    private void OnWhatsNewPrimaryClicked(WhatsNewSession session)
    {
        if (_closed || !ReferenceEquals(_whatsNew, session) || session.Transitioning) return;
        if (session.CurrentIndex >= session.Pages.Length - 1)
        {
            CloseHighlights(recordSeen: true);
            return;
        }
        NavigateHighlightsPage(session, session.CurrentIndex + 1);
    }

    private void NavigateHighlightsPage(WhatsNewSession session, int nextIndex)
    {
        int prevIndex = session.CurrentIndex;
        if (nextIndex == prevIndex || nextIndex < 0 || nextIndex >= session.Pages.Length) return;

        bool forward = nextIndex > prevIndex;
        StopWhatsNewMedia(session);
        session.CurrentIndex = nextIndex;
        bool dark = WindowRoot.ActualTheme == ElementTheme.Dark;
        bool animationsEnabled = new UISettings().AnimationsEnabled;

        var prevPage = session.Pages[prevIndex];
        var nextPage = session.Pages[nextIndex];
        int activeSlide = Math.Clamp(nextPage.ActiveSlideIndex, 0, nextPage.Slides.Length - 1);
        nextPage.Slides[activeSlide].Frame.Child = nextPage.Slides[activeSlide].Illustration;
        nextPage.TextScroll.ChangeView(null, 0, null, disableAnimation: true);

        UpdateCommandButtons(session, animationsEnabled);

        if (!animationsEnabled)
        {
            prevPage.Root.Visibility = Visibility.Collapsed;
            nextPage.Root.Visibility = Visibility.Visible;
            ResetPageVisual(prevPage.Root);
            ResetPageVisual(nextPage.Root);
            session.Indicator.Apply(nextIndex, dark, animate: false, durationMs: 0);
            LoadSlideMediaAsync(session, nextIndex, activeSlide);
            return;
        }

        session.Transitioning = true;
        nextPage.Root.Visibility = Visibility.Visible;

        var prevVisual = ElementCompositionPreview.GetElementVisual(prevPage.Root);
        var nextVisual = ElementCompositionPreview.GetElementVisual(nextPage.Root);
        var compositor = nextVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.80f), new Vector2(0.20f, 1.00f));

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        session.ActiveBatch = batch;

        var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.Duration = TimeSpan.FromMilliseconds(100);
        fadeOut.InsertKeyFrame(0f, 1f);
        fadeOut.InsertKeyFrame(1f, 0f, ease);
        prevVisual.StartAnimation("Opacity", fadeOut);

        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.Duration = TimeSpan.FromMilliseconds(180);
        fadeIn.InsertKeyFrame(0f, 0f);
        fadeIn.InsertKeyFrame(1f, 1f, ease);
        nextVisual.StartAnimation("Opacity", fadeIn);

        var slideIn = compositor.CreateVector3KeyFrameAnimation();
        slideIn.Duration = TimeSpan.FromMilliseconds(200);
        slideIn.InsertKeyFrame(0f, new Vector3(forward ? 28f : -28f, 0f, 0f));
        slideIn.InsertKeyFrame(1f, Vector3.Zero, ease);
        nextVisual.StartAnimation("Translation", slideIn);

        session.Indicator.Apply(nextIndex, dark, animate: true, durationMs: 180);

        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !ReferenceEquals(_whatsNew, session) || !ReferenceEquals(session.ActiveBatch, batch)) return;
            session.ActiveBatch = null;
            prevPage.Root.Visibility = Visibility.Collapsed;
            ResetPageVisual(prevPage.Root);
            ResetPageVisual(nextPage.Root);
            session.Transitioning = false;
            LoadSlideMediaAsync(session, nextIndex, activeSlide);
        });
        batch.End();
    }

    private static void UpdateCommandButtons(WhatsNewSession session, bool animate)
    {
        int count = session.Pages.Length;
        int index = session.CurrentIndex;
        bool isSingle = count <= 1;
        bool isFirst = index <= 0;
        bool isLast = index >= count - 1;

        // Follows WinUI 3 ContentDialog ButtonsVisibilityStates:
        // - Single page: right-aligned 50% PrimaryButton ("完成")
        // - First page: 50%/50% [跳过] | [下一项]
        // - Middle pages: 50%/50% [上一项] | [下一项]
        // - Last page: 50%/50% [上一项] | [完成]
        session.FirstSpacer.Width = new GridLength(0);
        session.MiddleColumn.Width = new GridLength(0);
        if (isSingle)
        {
            session.SkipButton.Visibility = Visibility.Collapsed;
            session.PreviousButton.Visibility = Visibility.Collapsed;
            Grid.SetColumn(session.PrimaryButton, 4);
        }
        else if (isFirst)
        {
            session.SkipButton.Visibility = Visibility.Visible;
            Grid.SetColumn(session.SkipButton, 0);
            session.PreviousButton.Visibility = Visibility.Collapsed;
            Grid.SetColumn(session.PrimaryButton, 4);
        }
        else // Middle or last page of multi-page
        {
            session.SkipButton.Visibility = Visibility.Collapsed;
            session.PreviousButton.Visibility = Visibility.Visible;
            Grid.SetColumn(session.PreviousButton, 0);
            Grid.SetColumn(session.PrimaryButton, 4);
        }

        string targetText = isLast ? "完成" : "下一项";
        bool textChanged = !string.Equals(session.PrimaryLabel.Text, targetText, StringComparison.Ordinal);
        session.PrimaryLabel.Text = targetText;
        if (textChanged && animate)
        {
            var visual = ElementCompositionPreview.GetElementVisual(session.PrimaryLabel);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.80f), new Vector2(0.20f, 1.00f));
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromMilliseconds(120);
            fade.InsertKeyFrame(0f, 0.15f);
            fade.InsertKeyFrame(1f, 1f, ease);
            visual.StartAnimation("Opacity", fade);
        }
    }

    private void PlayOverlayEntrance()
    {
        if (!new UISettings().AnimationsEnabled) return;
        var overlayVisual = ElementCompositionPreview.GetElementVisual(WhatsNewOverlay);
        var cardVisual = ElementCompositionPreview.GetElementVisual(WhatsNewCard);
        var compositor = overlayVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.80f), new Vector2(0.20f, 1.00f));

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = TimeSpan.FromMilliseconds(160);
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, ease);
        overlayVisual.StartAnimation("Opacity", fade);

        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(200);
        slide.InsertKeyFrame(0f, new Vector3(0f, 12f, 0f));
        slide.InsertKeyFrame(1f, Vector3.Zero, ease);
        cardVisual.StartAnimation("Translation", slide);
    }

    private static void ResetPageVisual(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.Opacity = 1f;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private async void LoadSlideMediaAsync(WhatsNewSession session, int pageIndex, int slideIndex)
    {
        try
        {
            if (_closed || !ReferenceEquals(_whatsNew, session) || session.CurrentIndex != pageIndex) return;
            var pageView = session.Pages[pageIndex];
            if (slideIndex < 0 || slideIndex >= pageView.Slides.Length || pageView.ActiveSlideIndex != slideIndex) return;

            StopWhatsNewMedia(session);
            for (int i = 0; i < pageView.Slides.Length; i++)
            {
                if (i != slideIndex && !ReferenceEquals(pageView.Slides[i].Frame.Child, pageView.Slides[i].Illustration))
                    pageView.Slides[i].Frame.Child = pageView.Slides[i].Illustration;
            }

            var slot = pageView.Slides[slideIndex];
            string media = slot.Data.Media;
            if (string.IsNullOrWhiteSpace(media) || UpdateBlocked) return;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(feedbackLifetime.Token);
            session.MediaCts = cts;
            var ct = cts.Token;

            string path = await Task.Run(() => CacheMedia(media, ct), ct);
            if (ct.IsCancellationRequested || _closed || UpdateBlocked ||
                !ReferenceEquals(_whatsNew, session) || session.CurrentIndex != pageIndex || pageView.ActiveSlideIndex != slideIndex)
                return;

            if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                if (ct.IsCancellationRequested || _closed || UpdateBlocked ||
                    !ReferenceEquals(_whatsNew, session) || session.CurrentIndex != pageIndex || pageView.ActiveSlideIndex != slideIndex)
                    return;

                var player = new MediaPlayer
                {
                    IsMuted = true,
                    AutoPlay = true,
                    IsLoopingEnabled = true,
                };
                var element = new MediaPlayerElement
                {
                    AreTransportControlsEnabled = true,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                };
                player.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed || !ReferenceEquals(_whatsNew, session) || !ReferenceEquals(session.Player, player)) return;
                    StopWhatsNewMedia(session);
                    slot.Frame.Child = slot.Illustration;
                });
                element.SetMediaPlayer(player);
                session.Player = player;
                session.MediaElement = element;
                slot.Frame.Child = element;
                player.Source = MediaSource.CreateFromStorageFile(file);
            }
            else
            {
                var bitmap = new BitmapImage { DecodePixelWidth = 960 };
                var view = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                view.ImageFailed += (_, _) =>
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_whatsNew, session))
                        slot.Frame.Child = slot.Illustration;
                };
                slot.Frame.Child = view;
                bitmap.UriSource = new Uri(path);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { CrashReporter.Report(ex, "highlights-media"); }
    }

    private static void StopWhatsNewMedia(WhatsNewSession session)
    {
        if (session.MediaCts is { } cts)
        {
            session.MediaCts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (session.MediaElement is { } element)
        {
            session.MediaElement = null;
            try { element.SetMediaPlayer(null); } catch { }
        }
        if (session.Player is { } player)
        {
            session.Player = null;
            try { player.Pause(); } catch { }
            try { player.Source = null; } catch { }
            try { player.Dispose(); } catch { }
        }
    }

    private void CloseHighlights(bool recordSeen = false)
    {
        var session = _whatsNew;
        if (session is null) return;
        _whatsNew = null;

        session.WatchTimer.Stop();
        session.ActiveBatch = null;
        session.Transitioning = false;
        StopWhatsNewMedia(session);

        foreach (var pageView in session.Pages) ResetPageVisual(pageView.Root);
        session.Indicator.Stop();

        var overlayVisual = ElementCompositionPreview.GetElementVisual(WhatsNewOverlay);
        overlayVisual.StopAnimation("Opacity");
        overlayVisual.Opacity = 1f;
        var cardVisual = ElementCompositionPreview.GetElementVisual(WhatsNewCard);
        cardVisual.StopAnimation("Translation");
        cardVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        WhatsNewOverlay.Visibility = Visibility.Collapsed;
        WhatsNewContentHost.Child = null;
        WhatsNewCommandHost.Child = null;

        if (recordSeen && !session.Manual) MarkInitialHighlights();
    }

    private void UpdateWhatsNewBounds()
    {
        var session = _whatsNew;
        if (session is null) return;
        double windowW = WindowRoot.ActualWidth > 0 ? WindowRoot.ActualWidth : 960;
        double windowH = WindowRoot.ActualHeight > 0 ? WindowRoot.ActualHeight : 680;

        // Follows WinUI 3 ContentDialog MinWidth (320) .. MaxWidth (548) targeting 500 DIP.
        double cardW = Math.Clamp(windowW - 48, 320, 500);
        double maxH = Math.Max(320, windowH - 48);
        WhatsNewCard.Width = cardW;
        WhatsNewCard.MaxHeight = maxH;

        double innerW = Math.Max(240, cardW - 48);
        double idealMediaH = Math.Round(innerW * 9.0 / 16.0);
        // Keep the media preview balanced (~196 DIP max) so title, full body text, and page indicator never clip.
        double mediaCap = Math.Min(196, Math.Max(120, maxH - 292));
        double mediaH = Math.Clamp(idealMediaH, 120, mediaCap);
        double maxTextH = Math.Max(96, maxH - mediaH - 188);

        foreach (var pageView in session.Pages)
        {
            pageView.MediaContainer.Height = mediaH;
            pageView.TextScroll.MaxHeight = maxTextH;
        }
    }

    private void RefreshWhatsNewTheme()
    {
        var session = _whatsNew;
        if (session is null) return;
        bool dark = WindowRoot.ActualTheme == ElementTheme.Dark;
        session.Indicator.RefreshTheme(dark);
        foreach (var pageView in session.Pages)
        {
            pageView.MediaContainer.Background = BuildMediaBackdrop(dark);
            foreach (var slot in pageView.Slides)
            {
                bool showingIllustration = ReferenceEquals(slot.Frame.Child, slot.Illustration);
                slot.Frame.Background = BuildMediaBackdrop(dark);
                slot.Illustration = BuildOfflineIllustration(slot.Data, dark);
                if (showingIllustration) slot.Frame.Child = slot.Illustration;
            }
        }
    }

    private static void UpdateStageClip(Grid stageGrid)
    {
        if (stageGrid.ActualWidth <= 0 || stageGrid.ActualHeight <= 0) return;
        stageGrid.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, stageGrid.ActualWidth, stageGrid.ActualHeight),
        };
    }

    private static Brush BuildMediaBackdrop(bool dark)
        => new SolidColorBrush(dark ? Color.FromArgb(255, 38, 38, 41) : Color.FromArgb(255, 243, 243, 245));

    private static UIElement BuildOfflineIllustration(ResolvedSlide page, bool dark)
    {
        var canvas = new Grid { IsHitTestVisible = false, Padding = new Thickness(18, 14, 18, 12) };
        var accent = ResolveIllustrationAccent(dark);

        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        bool isFeedback = string.Equals(page.Glyph, "\uE939", StringComparison.Ordinal) ||
                          (page.Title.Contains("报告问题", StringComparison.Ordinal)) ||
                          (page.Caption.Contains("意见反馈", StringComparison.Ordinal));
        bool isLogs = string.Equals(page.Glyph, "\uE8B7", StringComparison.Ordinal) ||
                      (page.Title.Contains("诊断日志", StringComparison.Ordinal)) ||
                      (page.Caption.Contains("日志", StringComparison.Ordinal));

        FrameworkElement hero = isFeedback
            ? BuildFeedbackIllustrationCard(dark, accent)
            : isLogs
                ? BuildDiagnosticsIllustrationCard(dark, accent)
                : BuildGenericIllustrationCard(page, dark, accent);
        Grid.SetRow(hero, 0);
        layout.Children.Add(hero);

        if (!string.IsNullOrWhiteSpace(page.Caption))
        {
            var pathPill = BuildCaptionPill(page.Caption, dark);
            Grid.SetRow(pathPill, 1);
            layout.Children.Add(pathPill);
        }

        canvas.Children.Add(new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            Child = layout,
        });
        return canvas;
    }

    private static FrameworkElement BuildFeedbackIllustrationCard(bool dark, Color accent)
    {
        var cardBg = new SolidColorBrush(dark ? Color.FromArgb(228, 32, 37, 48) : Color.FromArgb(242, 255, 255, 255));
        var cardStroke = new SolidColorBrush(dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(26, 15, 23, 42));
        var subtleSurface = new SolidColorBrush(dark ? Color.FromArgb(255, 45, 52, 66) : Color.FromArgb(255, 241, 245, 251));
        var lineStrong = new SolidColorBrush(dark ? Color.FromArgb(230, 238, 242, 249) : Color.FromArgb(230, 26, 34, 48));
        var lineMuted = new SolidColorBrush(dark ? Color.FromArgb(140, 203, 213, 225) : Color.FromArgb(145, 71, 85, 105));
        var barBrush = new SolidColorBrush(dark ? Color.FromArgb(72, 203, 213, 225) : Color.FromArgb(62, 100, 116, 139));
        var accentBrush = new SolidColorBrush(accent);
        var accentSoft = new SolidColorBrush(Color.FromArgb(dark ? (byte)54 : (byte)32, accent.R, accent.G, accent.B));

        var content = new StackPanel { Spacing = 8 };

        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        topRow.Children.Add(new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = accentSoft,
            Child = new FontIcon { Glyph = "\uE939", FontSize = 13, Foreground = accentBrush },
        });
        var titleText = new TextBlock
        {
            Text = "报告问题",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = lineStrong,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 1);
        topRow.Children.Add(titleText);

        var previewChip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Background = subtleSurface,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "可预览公开内容", FontSize = 10, Foreground = lineMuted },
        };
        Grid.SetColumn(previewChip, 2);
        topRow.Children.Add(previewChip);
        content.Children.Add(topRow);

        content.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = subtleSurface,
            Padding = new Thickness(10, 7, 10, 7),
            Child = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new Border { Height = 5, Width = 112, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2.5), Background = barBrush },
                    new Border { Height = 4, Width = 178, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2), Background = barBrush, Opacity = 0.65 },
                },
            },
        });

        var bottomRow = new Grid { ColumnSpacing = 8 };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bottomRow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4, 8, 4),
            Background = subtleSurface,
            Child = new TextBlock { Text = "导出本地", FontSize = 10.5, Foreground = lineMuted },
        });
        var submitPill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 4, 10, 4),
            Background = accentBrush,
            Child = new TextBlock
            {
                Text = "提交反馈",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 16, 22, 32) : Microsoft.UI.Colors.White),
            },
        };
        Grid.SetColumn(submitPill, 2);
        bottomRow.Children.Add(submitPill);
        content.Children.Add(bottomRow);

        return new Border
        {
            Width = 288,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 11, 13, 11),
            Background = cardBg,
            BorderBrush = cardStroke,
            Child = content,
        };
    }

    private static FrameworkElement BuildDiagnosticsIllustrationCard(bool dark, Color accent)
    {
        var cardBg = new SolidColorBrush(dark ? Color.FromArgb(228, 32, 37, 48) : Color.FromArgb(242, 255, 255, 255));
        var cardStroke = new SolidColorBrush(dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(26, 15, 23, 42));
        var subtleSurface = new SolidColorBrush(dark ? Color.FromArgb(255, 45, 52, 66) : Color.FromArgb(255, 241, 245, 251));
        var lineStrong = new SolidColorBrush(dark ? Color.FromArgb(230, 238, 242, 249) : Color.FromArgb(230, 26, 34, 48));
        var lineMuted = new SolidColorBrush(dark ? Color.FromArgb(148, 203, 213, 225) : Color.FromArgb(152, 71, 85, 105));
        var accentBrush = new SolidColorBrush(accent);
        var accentSoft = new SolidColorBrush(Color.FromArgb(dark ? (byte)54 : (byte)32, accent.R, accent.G, accent.B));

        var content = new StackPanel { Spacing = 7 };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = accentSoft,
            Child = new FontIcon { Glyph = "\uE8B7", FontSize = 13, Foreground = accentBrush },
        });
        var title = new TextBlock
        {
            Text = "日志与诊断",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = lineStrong,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var shield = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Background = subtleSurface,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "已脱敏", FontSize = 10, Foreground = lineMuted },
        };
        Grid.SetColumn(shield, 2);
        header.Children.Add(shield);
        content.Children.Add(header);

        UIElement LogRow(string name, string size)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 11, Foreground = lineMuted, VerticalAlignment = VerticalAlignment.Center });
            var fileText = new TextBlock { Text = name, FontSize = 11, Foreground = lineStrong, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(fileText, 1);
            row.Children.Add(fileText);
            var sizeText = new TextBlock { Text = size, FontSize = 10.5, Foreground = lineMuted, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(sizeText, 2);
            row.Children.Add(sizeText);
            return new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = subtleSurface,
                Padding = new Thickness(9, 4.5, 9, 4.5),
                Child = row,
            };
        }
        content.Children.Add(LogRow("app.log", "128 KB"));
        content.Children.Add(LogRow("diagnostics.zip", "42 KB"));

        var actions = new Grid { ColumnSpacing = 8 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        actions.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4, 8, 4),
            Background = subtleSurface,
            Child = new TextBlock { Text = "打开目录", FontSize = 10.5, Foreground = lineMuted },
        });
        var zipPill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 4, 10, 4),
            Background = accentBrush,
            Child = new TextBlock
            {
                Text = "导出 ZIP",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(dark ? Color.FromArgb(255, 16, 22, 32) : Microsoft.UI.Colors.White),
            },
        };
        Grid.SetColumn(zipPill, 2);
        actions.Children.Add(zipPill);
        content.Children.Add(actions);

        return new Border
        {
            Width = 288,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 10, 13, 10),
            Background = cardBg,
            BorderBrush = cardStroke,
            Child = content,
        };
    }

    private static FrameworkElement BuildGenericIllustrationCard(ResolvedSlide page, bool dark, Color accent)
    {
        var cardBg = new SolidColorBrush(dark ? Color.FromArgb(220, 32, 37, 48) : Color.FromArgb(238, 255, 255, 255));
        var cardStroke = new SolidColorBrush(dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(26, 15, 23, 42));
        var accentBrush = new SolidColorBrush(accent);
        var accentSoft = new SolidColorBrush(Color.FromArgb(dark ? (byte)54 : (byte)32, accent.R, accent.G, accent.B));

        var badge = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(14),
            Background = accentSoft,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = string.IsNullOrWhiteSpace(page.Glyph) ? "\uE945" : page.Glyph,
                FontSize = 26,
                Foreground = accentBrush,
            },
        };
        return new Border
        {
            Width = 112,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Background = cardBg,
            BorderBrush = cardStroke,
            Child = badge,
        };
    }

    private static FrameworkElement BuildCaptionPill(string caption, bool dark)
    {
        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 4, 12, 4),
            Background = new SolidColorBrush(dark ? Color.FromArgb(150, 20, 25, 34) : Color.FromArgb(190, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(24, 15, 23, 42)),
            Child = new TextBlock
            {
                Text = caption,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(dark ? Color.FromArgb(225, 232, 238, 248) : Color.FromArgb(215, 35, 46, 64)),
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
    }

    private static Color ResolveIllustrationAccent(bool dark)
    {
        string key = dark ? "SystemAccentColorLight2" : "SystemAccentColorDark1";
        if (Application.Current.Resources.TryGetValue(key, out object? value) && value is Color c) return c;
        if (Application.Current.Resources.TryGetValue("SystemAccentColor", out object? fallback) && fallback is Color fc) return fc;
        return dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 103, 192);
    }

    static async Task<string> CacheMedia(string media, CancellationToken ct)
    {
        if (!Uri.TryCreate(media, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "rimeppt.myxmjy.top" ||
            !uri.IsDefaultPort || !uri.AbsolutePath.StartsWith("/whats-new/", StringComparison.Ordinal))
            throw new InvalidDataException();
        string ext = System.IO.Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".webp" or ".gif" or ".mp4")) throw new InvalidDataException();
        var dir = Directory.CreateDirectory(System.IO.Path.Combine(HighlightsRoot, "Cache"));
        string target = System.IO.Path.Combine(dir.FullName, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(media))) + ext);
        if (File.Exists(target)) return target;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var res = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        res.EnsureSuccessStatusCode();
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var input = await res.Content.ReadAsStreamAsync(deadline.Token))
            await using (var output = File.Create(tmp))
            {
                byte[] buffer = new byte[65536];
                int n;
                while ((n = await input.ReadAsync(buffer, deadline.Token)) > 0)
                {
                    if (output.Length + n > 25 * 1048576) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, n), deadline.Token);
                }
            }
            long used = new FileInfo(tmp).Length;
            foreach (var f in dir.GetFiles().Where(x => x.FullName != tmp).OrderByDescending(x => x.LastWriteTimeUtc))
            {
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30) || used + f.Length > 50 * 1048576) f.Delete();
                else used += f.Length;
            }
            File.Move(tmp, target, true);
            return target;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
