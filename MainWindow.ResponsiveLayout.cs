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
    /// <summary>Below this width the settings cards stack in one column.</summary>
    private const double CompactSettingsBreakpoint = 700d;
    private const double SettingsCardGap = 12d;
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
            ApplySettingsResponsiveColumns(responsiveWidth < CompactSettingsBreakpoint);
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
    /// The products toolbar keeps its search box usable on narrow windows by
    /// dropping the store status text there (the refresh button's tool tip
    /// still shows it).
    /// </summary>
    private void ApplyProductsHeaderDensity(double width)
    {
        ProductStoreStatusText.Visibility = width < ProductsStatusTextBreakpoint ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Settings use two columns, like the other pages. Left: 系统信息, 存储与目录,
    /// 外观主题; right: 数据库工具 (spanning the first two rows) and 开机自启动.
    /// The grid keeps both columns' bottoms level. Narrow windows stack the
    /// five cards in one column.
    /// </summary>
    private void ApplySettingsResponsiveColumns(bool singleColumn)
    {
        if (SettingsCardsGrid is null || SettingsCardsGrid.ColumnDefinitions.Count < 2)
        {
            return;
        }

        SettingsCardsGrid.ColumnDefinitions[1].Width = singleColumn
            ? new GridLength(0d)
            : new GridLength(1d, GridUnitType.Star);

        // (card, two-column row, column, row span, single-column row)
        var placements = new (FrameworkElement Card, int Row, int Column, int Span, int StackedRow)[]
        {
            (SystemInfoSettingsCard, 0, 0, 1, 0),
            (StorageSettingsCard, 1, 0, 1, 1),
            (GeneralSettingsCard, 0, 1, 2, 2),
            (AppearanceSettingsCard, 2, 0, 1, 3),
            (StartupSettingsCard, 2, 1, 1, 4),
        };

        foreach (var (card, row, column, span, stackedRow) in placements)
        {
            var actualRow = singleColumn ? stackedRow : row;
            Grid.SetRow(card, actualRow);
            Grid.SetColumn(card, singleColumn ? 0 : column);
            Grid.SetRowSpan(card, singleColumn ? 1 : span);
            var top = actualRow == 0 ? 0d : SettingsCardGap;
            card.Margin = singleColumn
                ? new Thickness(0d, top, 0d, 0d)
                : new Thickness(column == 0 ? 0d : SettingsCardGap / 2d, top, column == 0 ? SettingsCardGap / 2d : 0d, 0d);
        }
    }
}
