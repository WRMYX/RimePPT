using System;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using RimePPT.Core;
using RimePPT.Services;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace RimePPT.Windows;

/// <summary>
/// 面向无焦点工具栏浮窗（WS_EX_NOACTIVATE）的系统材质背景：
/// 使用独立的 SystemBackdropConfiguration 并固定 IsInputActive = true，
/// 避免点击工具栏或焦点变化时 WinUI 将共享配置回退为非激活纯色，同时支持实时调节不透明度与材质强度。
/// </summary>
internal sealed class ToolbarMaterialBackdrop : SystemBackdrop
{
    private static readonly UISettings UiSettings = new();
    private static readonly AccessibilitySettings AccessSettings = new();

    private ISystemBackdropControllerWithTargets? _controller;
    private SystemBackdropConfiguration? _configuration;
    private ElementTheme _requestedTheme = ElementTheme.Default;
    private ElementTheme _actualTheme = ElementTheme.Default;
    private int _opacityPercent = 100;
    private int _intensityPercent = 80;

    public ToolbarMaterial Material { get; }

    public ToolbarMaterialBackdrop(ToolbarMaterial material, ElementTheme requestedTheme, ElementTheme actualTheme, int opacityPercent, int intensityPercent)
    {
        Material = material;
        _requestedTheme = requestedTheme;
        _actualTheme = actualTheme;
        _opacityPercent = Math.Clamp(opacityPercent, 0, 100);
        _intensityPercent = Math.Clamp(intensityPercent, 0, 100);
    }

    public static bool IsSupported(ToolbarMaterial material)
    {
        if (material == ToolbarMaterial.Solid) return false;
        try
        {
            if (!UiSettings.AdvancedEffectsEnabled || AccessSettings.HighContrast) return false;
            return material switch
            {
                ToolbarMaterial.Acrylic => DesktopAcrylicController.IsSupported(),
                ToolbarMaterial.Mica or ToolbarMaterial.MicaAlt => MicaController.IsSupported(),
                _ => false,
            };
        }
        catch (Exception ex)
        {
            CrashReporter.Log($"toolbar material support check: {ex.Message}");
            return false;
        }
    }

    public void UpdateAppearance(ElementTheme requestedTheme, ElementTheme actualTheme, int opacityPercent, int intensityPercent)
    {
        _requestedTheme = requestedTheme;
        _actualTheme = actualTheme;
        _opacityPercent = Math.Clamp(opacityPercent, 0, 100);
        _intensityPercent = Math.Clamp(intensityPercent, 0, 100);
        ApplyConfigurationAndParameters();
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (_controller is not null)
        {
            _controller.Dispose();
            _controller = null;
        }

        var defaults = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        if (xamlRoot.Content is FrameworkElement root) _actualTheme = root.ActualTheme;

        // 必须创建独立的配置对象，不能复用 WinUI 托管的默认实例，否则点击/失焦会被 WinUI 改回 IsInputActive = false。
        _configuration = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            IsHighContrast = defaults.IsHighContrast,
            HighContrastBackgroundColor = defaults.HighContrastBackgroundColor,
            Theme = ToBackdropTheme(_requestedTheme, _actualTheme),
        };

        _controller = Material switch
        {
            ToolbarMaterial.Acrylic => new DesktopAcrylicController(),
            ToolbarMaterial.Mica => new MicaController { Kind = MicaKind.Base },
            ToolbarMaterial.MicaAlt => new MicaController { Kind = MicaKind.BaseAlt },
            _ => null,
        };

        if (_controller is null) return;
        ApplyControllerProperties();
        _controller.SetSystemBackdropConfiguration(_configuration);
        _controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop connectedTarget)
    {
        if (_controller is not null)
        {
            try
            {
                _controller.RemoveSystemBackdropTarget(connectedTarget);
                _controller.Dispose();
            }
            catch (Exception ex)
            {
                CrashReporter.Log($"toolbar material disconnect: {ex.Message}");
            }
            _controller = null;
        }
        _configuration = null;
        base.OnTargetDisconnected(connectedTarget);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        if (_configuration is null) return;
        var defaults = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        if (xamlRoot.Content is FrameworkElement root) _actualTheme = root.ActualTheme;
        _configuration.IsInputActive = true;
        _configuration.IsHighContrast = defaults.IsHighContrast;
        _configuration.HighContrastBackgroundColor = defaults.HighContrastBackgroundColor;
        ApplyConfigurationAndParameters();
    }

    private void ApplyConfigurationAndParameters()
    {
        if (_configuration is not null)
        {
            _configuration.IsInputActive = true;
            _configuration.Theme = ToBackdropTheme(_requestedTheme, _actualTheme);
        }
        ApplyControllerProperties();
    }

    private void ApplyControllerProperties()
    {
        if (_controller is null) return;
        bool dark = ResolveIsDark(_requestedTheme, _actualTheme);
        float luminosity = _intensityPercent / 100f;

        if (_controller is DesktopAcrylicController acrylic)
        {
            // 100% 映射为 0.78，确保默认不透明度下依然呈现清晰的亚克力透视模糊，调低时更通透。
            acrylic.TintColor = dark ? Color.FromArgb(255, 44, 44, 44) : Color.FromArgb(255, 252, 252, 252);
            acrylic.FallbackColor = dark ? Color.FromArgb(255, 44, 44, 44) : Color.FromArgb(255, 249, 249, 249);
            acrylic.TintOpacity = (_opacityPercent / 100f) * 0.78f;
            acrylic.LuminosityOpacity = luminosity;
        }
        else if (_controller is MicaController mica)
        {
            // 100% 映射为 0.85，保留 Mica / Mica Alt 的桌面壁纸纹理透出。
            bool alt = Material == ToolbarMaterial.MicaAlt;
            Color tint = alt
                ? (dark ? Color.FromArgb(255, 10, 10, 10) : Color.FromArgb(255, 218, 218, 218))
                : (dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243));
            mica.TintColor = tint;
            mica.FallbackColor = tint;
            mica.TintOpacity = (_opacityPercent / 100f) * 0.85f;
            mica.LuminosityOpacity = luminosity;
        }
    }

    private static bool ResolveIsDark(ElementTheme requested, ElementTheme actual)
    {
        var effective = requested == ElementTheme.Default ? actual : requested;
        return effective switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => ThemeHelper.IsDarkTheme(),
        };
    }

    private static SystemBackdropTheme ToBackdropTheme(ElementTheme requested, ElementTheme actual)
    {
        var effective = requested == ElementTheme.Default ? actual : requested;
        return effective switch
        {
            ElementTheme.Light => SystemBackdropTheme.Light,
            ElementTheme.Dark => SystemBackdropTheme.Dark,
            _ => SystemBackdropTheme.Default,
        };
    }
}
