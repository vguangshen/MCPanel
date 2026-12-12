using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MCPanel;

public partial class MainWindow
{
    private const double ResponsiveLayoutEpsilon = 0.5d;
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
        ApplyResponsiveLayout(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if ((e.Property == WidthProperty || e.Property == HeightProperty) &&
            IsInitialized &&
            !_applyingResponsiveLayout)
        {
            // Maximized, Width/Height hold the restore size, not what is on screen.
            if (WindowState != WindowState.Normal)
            {
                ApplyResponsiveLayout();
                return;
            }

            var requestedWidth = e.Property == WidthProperty && e.NewValue is double width
                ? width
                : Width;
            var requestedHeight = e.Property == HeightProperty && e.NewValue is double height
                ? height
                : Height;

            ApplyResponsiveLayout(requestedWidth, requestedHeight);
        }
    }

    private void ApplyResponsiveLayout(double requestedWidth = double.NaN, double requestedHeight = double.NaN)
    {
        if (_applyingResponsiveLayout || MainViewbox is null || DesignSurface is null)
        {
            return;
        }

        _applyingResponsiveLayout = true;
        try
        {
            MainViewbox.Stretch = Stretch.None;
            MainViewbox.StretchDirection = StretchDirection.Both;
            MainViewbox.HorizontalAlignment = HorizontalAlignment.Stretch;
            MainViewbox.VerticalAlignment = VerticalAlignment.Stretch;

            var viewportWidth = IsUsableDimension(requestedWidth)
                ? requestedWidth
                : MainViewbox.ActualWidth > 1d
                    ? MainViewbox.ActualWidth
                    : Math.Max(1d, ActualWidth);
            var viewportHeight = IsUsableDimension(requestedHeight)
                ? requestedHeight
                : MainViewbox.ActualHeight > 1d
                    ? MainViewbox.ActualHeight
                    : Math.Max(1d, ActualHeight);

            // The design surface is laid out at the logical size and drawn
            // UiScale times larger by its LayoutTransform, filling the window.
            var logicalWidth = viewportWidth / _uiScale;
            var logicalHeight = viewportHeight / _uiScale;
            if (IsUsableDimension(logicalWidth) &&
                Math.Abs(DesignSurface.Width - logicalWidth) > ResponsiveLayoutEpsilon)
            {
                DesignSurface.Width = logicalWidth;
            }

            if (IsUsableDimension(logicalHeight) &&
                Math.Abs(DesignSurface.Height - logicalHeight) > ResponsiveLayoutEpsilon)
            {
                DesignSurface.Height = logicalHeight;
            }

            DesignSurface.MinWidth = 0d;
            DesignSurface.MinHeight = 0d;

            ConfigureNativeTextRendering();
            ConfigureRenderingPerformancePolicy();

            var useActualSize = WindowState != WindowState.Normal;
            var responsiveWidth = IsUsableDimension(requestedWidth)
                ? requestedWidth
                : !useActualSize && IsUsableDimension(Width)
                    ? Width
                    : viewportWidth;
            var responsiveHeight = IsUsableDimension(requestedHeight)
                ? requestedHeight
                : !useActualSize && IsUsableDimension(Height)
                    ? Height
                    : viewportHeight;

            responsiveWidth /= _uiScale;
            responsiveHeight /= _uiScale;

            var compactWidth = responsiveWidth < CompactShellBreakpoint;
            var compactShell = compactWidth || responsiveHeight < CompactShellHeightBreakpoint;
            ApplyShellDensity(compactShell);
            ApplyProductsHeaderDensity(responsiveWidth);
            ApplyResponsivePageDensity(responsiveWidth, responsiveHeight);
        }
        finally
        {
            _applyingResponsiveLayout = false;
        }
    }

    private static bool IsUsableDimension(double value) =>
        value > 1d && !double.IsNaN(value) && !double.IsInfinity(value);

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
