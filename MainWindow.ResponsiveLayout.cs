using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MCPanel;

public partial class MainWindow
{
    private const double CompactShellBreakpoint = 1180d;
    /// <summary>Below this width the products toolbar hides its status text.</summary>
    private const double ProductsStatusTextBreakpoint = 1000d;
    private const double CompactShellHeightBreakpoint = 760d;
    private const double HeaderHeight = 72d;
    private const double HeaderHeightCompact = 64d;

    private static readonly object LowTierShadowHandlerLock = new();
    private static bool _lowTierShadowHandlerRegistered;

    private bool _applyingResponsiveLayout;
    private bool _nativeTextRenderingConfigured;
    private bool _renderingPerformanceConfigured;

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        ApplyResponsiveLayout();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        if (_applyingResponsiveLayout || MainViewbox is null || DesignSurface is null)
        {
            return;
        }

        _applyingResponsiveLayout = true;
        try
        {
            if (_fitSmallScreen) MainViewbox.Stretch = Stretch.Uniform;
            else MainViewbox.Stretch = Stretch.None;
            MainViewbox.StretchDirection = StretchDirection.Both;
            MainViewbox.HorizontalAlignment = HorizontalAlignment.Stretch;
            MainViewbox.VerticalAlignment = VerticalAlignment.Stretch;

            var design = ResponsiveWindowSizing.DefaultWindowSize;
            DesignSurface.Width = design.Width;
            DesignSurface.Height = design.Height;
            DesignSurface.MinWidth = 0d;
            DesignSurface.MinHeight = 0d;
            ConfigureNativeTextRendering();
            ConfigureRenderingPerformancePolicy();

            var compactWidth = design.Width < CompactShellBreakpoint;
            var compactShell = compactWidth || design.Height < CompactShellHeightBreakpoint;
            ApplyShellDensity(compactShell);
            ApplyProductsHeaderDensity(design.Width);
            ApplyResponsivePageDensity(design.Width, design.Height);
        }
        finally
        {
            _applyingResponsiveLayout = false;
        }
    }

    private void ConfigureNativeTextRendering()
    {
        if (_nativeTextRenderingConfigured)
        {
            return;
        }

        _nativeTextRenderingConfigured = true;
        TextOptions.SetTextFormattingMode(DesignSurface, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(DesignSurface, TextRenderingMode.ClearType);
        TextOptions.SetTextHintingMode(DesignSurface, TextHintingMode.Fixed);
        RenderOptions.SetClearTypeHint(DesignSurface, ClearTypeHint.Enabled);
    }

    private void ConfigureRenderingPerformancePolicy()
    {
        if (_renderingPerformanceConfigured)
        {
            return;
        }

        _renderingPerformanceConfigured = true;
        var renderingTier = RenderCapability.Tier >> 16;
        var lowTierOrRemoteSession = renderingTier < 2 ||
                                     System.Windows.Forms.SystemInformation.TerminalServerSession;
        if (!lowTierOrRemoteSession)
        {
            return;
        }

        // WPF DropShadowEffect is disproportionately expensive when the desktop is
        // rendered through RDP/cloud-PC software composition. Remove decorative
        // shadows in that environment while keeping borders, spacing and colors.
        foreach (var border in FindVisualChildren<Border>(DesignSurface))
        {
            if (border.Effect is DropShadowEffect)
            {
                border.Effect = null;
            }
        }

        lock (LowTierShadowHandlerLock)
        {
            if (_lowTierShadowHandlerRegistered)
            {
                return;
            }

            EventManager.RegisterClassHandler(
                typeof(Border),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler(RemoveLowTierDropShadowOnLoaded));
            _lowTierShadowHandlerRegistered = true;
        }
    }

    private static void RemoveLowTierDropShadowOnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border { Effect: DropShadowEffect } border)
        {
            border.Effect = null;
        }
    }

    private void ApplyShellDensity(bool compactShell)
    {
        if (DesignSurface.RowDefinitions.Count >= 3)
        {
            DesignSurface.RowDefinitions[0].Height = new GridLength(compactShell ? HeaderHeightCompact : HeaderHeight);
            DesignSurface.RowDefinitions[2].Height = new GridLength(compactShell ? 30d : 32d);
        }

        if (PageFocusSentinel.Parent is Grid contentHost)
        {
            contentHost.Margin = compactShell ? new Thickness(16d) : new Thickness(24d);
        }
    }

    /// <summary>
    /// The products and sites toolbars keep their search boxes usable on
    /// narrow windows: the products toolbar drops the store status text (the
    /// refresh button's tool tip still shows it) and the "› 产品管理" crumb of
    /// its back button; the sites toolbar drops the 产品管理 button's chevron.
    /// </summary>
    private void ApplyProductsHeaderDensity(double width)
    {
        var narrow = width < ProductsStatusTextBreakpoint;
        ProductStoreStatusText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        ProductsBackCrumb.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        OpenProductsChevron.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }
}
