using System.Windows;
using System.Windows.Controls;

namespace MCPanel;

/// <summary>
/// Shared page header content: a 40px icon badge, a <c>PageTitle</c> and a
/// <c>PageSubtitle</c>. Pages place it inside a <c>PageHeaderCard</c> border so
/// every page header has the same type scale, padding and spacing.
/// </summary>
public partial class PageHeading : UserControl
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(string), typeof(PageHeading), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(PageHeading), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(PageHeading),
        new PropertyMetadata(string.Empty, (d, _) => ((PageHeading)d).UpdateSubtitleVisibility()));

    public static readonly DependencyProperty SubtitleToolTipProperty = DependencyProperty.Register(
        nameof(SubtitleToolTip), typeof(object), typeof(PageHeading), new PropertyMetadata(null));

    public PageHeading()
    {
        InitializeComponent();
        UpdateSubtitleVisibility();
    }

    public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    /// <summary>Optional longer text; defaults to nothing so short subtitles show no tooltip.</summary>
    public object? SubtitleToolTip { get => GetValue(SubtitleToolTipProperty); set => SetValue(SubtitleToolTipProperty, value); }

    private void UpdateSubtitleVisibility()
    {
        if (SubtitleBlock is not null)
        {
            SubtitleBlock.Visibility = string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
