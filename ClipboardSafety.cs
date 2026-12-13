using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MCPanel;

internal static class ClipboardSafety
{
    private static readonly TimeSpan DefaultClearDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Copies text, retrying while another program holds the clipboard open
    /// (CLIPBRD_E_CANT_OPEN). Remote sessions and clipboard managers sync the
    /// clipboard and often hold it for a moment, which made a single attempt fail.
    /// </summary>
    public static void SetText(string text) => Retry(() => Clipboard.SetDataObject(text, true));

    /// <summary><see cref="SetText"/> that reports failure instead of throwing, for copies that are a convenience.</summary>
    public static bool TrySetText(string text, bool sensitive = false)
    {
        try
        {
            SetText(text);
            if (sensitive) ScheduleClear(text);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    internal static void Retry(Action copy, int attempts = 10, int delayMilliseconds = 60)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                copy();
                return;
            }
            catch (ExternalException) when (attempt < attempts) // COMException derives from it.
            {
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    public static void ScheduleClear(string value, TimeSpan? delay = null)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        _ = ClearIfUnchangedAsync(value, delay ?? DefaultClearDelay);
    }

    private static async Task ClearIfUnchangedAsync(string value, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay);
            if (Clipboard.ContainsText() && string.Equals(Clipboard.GetText(), value, StringComparison.Ordinal))
            {
                Clipboard.Clear();
            }
        }
        catch
        {
            // Clipboard ownership can change while MCPanel is closing.
        }
    }
}
