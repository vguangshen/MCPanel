using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MCPanel;

public partial class MainWindow
{
    /// <summary>Width of one tile when the top navigation shows icons only (labels move to tool tips).</summary>
    private const double IconOnlyNavigationItemWidth = 40d;
    private const double WindowButtonWidth = 40d;
    private const double CompactWindowButtonWidth = 34d;
    /// <summary>Labelled navigation width, measured once while the labels are shown.</summary>
    private double _labeledNavigationWidth;
    private const double ShortViewportBreakpoint = 760d;
    private const double NarrowHomeContentBreakpoint = 620d;

    private readonly Dictionary<RadioButton, object?> _navigationLabels = new();

    /// <summary>
    /// Derives the density flags and column counts from the window size. The
    /// pages and templates react to <see cref="ResponsiveDensity"/> in XAML.
    /// </summary>
    private void ApplyResponsivePageDensity(double width, double height)
    {
        var (iconOnlyNavigation, showBrandText) = ChooseHeaderLayout(width);
        var compactPageDensity = width < CompactShellBreakpoint || height < ShortViewportBreakpoint;

        HeaderBrandText.Visibility = showBrandText ? Visibility.Visible : Visibility.Collapsed;
        ApplyIconOnlyNavigation(iconOnlyNavigation);
        ApplyCompactHeaderRight(iconOnlyNavigation);
        // Navigation lives in the header, so pages get the full window width.
        var contentWidth = width - (width < CompactShellBreakpoint ? 32d : 48d);
        _model.SetProductColumnCount(contentWidth >= 850d ? 3 : contentWidth >= 580d ? 2 : 1);
        _model.SetEnvironmentColumnCount(contentWidth >= 740d ? 3 : contentWidth >= 560d ? 2 : 1);
        // Two account fields side by side need about 300 DIP inside a card.
        _model.SetEnvironmentCredentialColumnCount(contentWidth / _model.EnvironmentColumnCount - 40d >= 300d ? 2 : 1);
        _model.SetHomeServiceColumnCount(contentWidth >= 850d ? 3 : contentWidth >= 620d ? 2 : 1);
        // Disk bars sit beside the 240 DIP gauges; two columns once each bar keeps ~400 DIP.
        _model.SetHomeDriveColumnCount(contentWidth >= 1100d ? 2 : 1);

        ResponsiveDensity.SetIsCompact(this, compactPageDensity);
        ResponsiveDensity.SetIsNarrow(this, contentWidth < NarrowHomeContentBreakpoint);

        AccountApiPageControl.MinHeight = 0d;
        AccountApiPageControl.VerticalAlignment = VerticalAlignment.Stretch;
        AccountApiPageControl.HorizontalAlignment = HorizontalAlignment.Stretch;
        RustDeskPageControl.MinHeight = 0d;
        RustDeskPageControl.VerticalAlignment = VerticalAlignment.Stretch;
        RustDeskPageControl.HorizontalAlignment = HorizontalAlignment.Stretch;
        LogViewerPageControl.MinHeight = 0d;
        LogViewerPageControl.VerticalAlignment = VerticalAlignment.Stretch;
        LogViewerPageControl.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>
    /// The page tiles are centred on the whole window, so each side column
    /// gets half of what the tiles leave over. Keep the brand text and the
    /// tile labels only while both sides still hold their content; otherwise
    /// drop the brand text first, then the labels (the switch point is
    /// measured from the real widths, not a fixed breakpoint).
    /// </summary>
    private (bool IconOnly, bool BrandText) ChooseHeaderLayout(double width)
    {
        var labeledWidth = MeasureLabeledNavigationWidth();
        // Measure the right side at its full size; it only tightens once the
        // tiles have dropped to icons.
        ApplyCompactHeaderRight(false);

        HeaderRightArea.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var buttonsWidth = HeaderRightArea.DesiredSize.Width;
        var brandMargin = HeaderBrand.Margin.Left + HeaderBrand.Margin.Right;
        HeaderBrandMark.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var brandIconWidth = HeaderBrandMark.DesiredSize.Width + brandMargin;
        HeaderBrandText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var brandFullWidth = brandIconWidth + HeaderBrandText.DesiredSize.Width + HeaderBrandText.Margin.Left + HeaderBrandText.Margin.Right;

        bool Fits(double navigation, double brand) => width >= navigation + 2d * Math.Max(brand, buttonsWidth);
        if (Fits(labeledWidth, brandFullWidth)) return (false, true);
        if (Fits(labeledWidth, brandIconWidth)) return (false, false);
        // Icon-only tiles pair with the short "MCGo" mark alone, as in the narrowest layout.
        return (true, false);
    }

    private double MeasureLabeledNavigationWidth()
    {
        var labeled = NavItemsPanel.Children.OfType<RadioButton>().All(button => button.ToolTip is null);
        if (labeled)
        {
            NavItemsPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (NavItemsPanel.DesiredSize.Width > 1d) _labeledNavigationWidth = NavItemsPanel.DesiredSize.Width;
        }

        // Before the first measure, assume a typical width for seven labelled tiles.
        return _labeledNavigationWidth > 1d ? _labeledNavigationWidth : 520d;
    }

    /// <summary>
    /// With icon-only tiles the window is narrow, so the header's right side
    /// gives back some width: the divider goes and the tool and window buttons
    /// narrow together, so they stay one even row.
    /// </summary>
    private void ApplyCompactHeaderRight(bool compact)
    {
        HeaderToolDivider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (var button in HeaderToolButtons.Children.OfType<Button>())
        {
            button.Width = compact ? CompactWindowButtonWidth : WindowButtonWidth;
        }
        foreach (var button in HeaderWindowButtons.Children.OfType<Button>())
        {
            button.Width = compact ? CompactWindowButtonWidth : WindowButtonWidth;
        }
    }

    private void ApplyIconOnlyNavigation(bool iconOnly)
    {
        foreach (var button in NavItemsPanel.Children.OfType<RadioButton>())
        {
            if (!_navigationLabels.TryGetValue(button, out var originalContent))
            {
                originalContent = button.Content;
                _navigationLabels[button] = originalContent;
            }

            var label = originalContent?.ToString() ?? string.Empty;
            AutomationProperties.SetName(button, label);

            if (iconOnly)
            {
                button.Content = string.Empty;
                button.ToolTip = label;
                button.MinWidth = IconOnlyNavigationItemWidth;
                button.Padding = new Thickness(6d, 0d, 6d, 0d);
            }
            else
            {
                button.Content = originalContent;
                button.ToolTip = null;
                button.ClearValue(MinWidthProperty);
                button.ClearValue(PaddingProperty);
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }
}
