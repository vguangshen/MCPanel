using System.Linq;
using System.Windows;

namespace MCPanel;

internal static class PanelDialogService
{
    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage image)
    {
        var dialog = new PanelMessageDialog(message, caption, buttons, image);
        if (owner is not null)
        {
            dialog.Owner = owner;
        }

        if (FindThemeOwner(owner) is { } main)
        {
            dialog.ApplyTheme(main.IsDarkThemeActive);
        }
        dialog.ShowDialog();
        return dialog.Result;
    }

    internal static MainWindow? FindThemeOwner(Window? owner)
    {
        for (var window = owner; window is not null; window = window.Owner)
        {
            if (window is MainWindow main) return main;
        }

        return Application.Current?.MainWindow as MainWindow;
    }

    public static void ShowWarning(Window? owner, string caption, string message) =>
        Show(owner ?? FindOwner(), message, caption, MessageBoxButton.OK, MessageBoxImage.Warning);

    public static bool Confirm(Window? owner, string caption, string message) =>
        Show(owner ?? FindOwner(), message, caption, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    public static Window? FindOwner()
    {
        return Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
            ?? Application.Current?.MainWindow;
    }
}

internal static class MessageBox
{
    public static MessageBoxResult Show(string message) =>
        PanelDialogService.Show(PanelDialogService.FindOwner(), message, "MCGoPanel", MessageBoxButton.OK, MessageBoxImage.Information);

    public static MessageBoxResult Show(string message, string caption) =>
        PanelDialogService.Show(PanelDialogService.FindOwner(), message, caption, MessageBoxButton.OK, MessageBoxImage.Information);

    public static MessageBoxResult Show(
        string message,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage image) =>
        PanelDialogService.Show(PanelDialogService.FindOwner(), message, caption, buttons, image);

    public static MessageBoxResult Show(
        Window owner,
        string message,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage image) =>
        PanelDialogService.Show(owner, message, caption, buttons, image);
}
