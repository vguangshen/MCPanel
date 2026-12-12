using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace MCPanel;

/// <summary>
/// Draws a QR code as a frozen vector image (dark modules on white, with the
/// standard 4-module quiet zone), generated locally: the text never leaves
/// this machine.
/// </summary>
internal static class QrCodeRenderer
{
    public static ImageSource Create(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        var size = matrix.Count;

        var modules = new StreamGeometry();
        using (var context = modules.Open())
        {
            for (var y = 0; y < size; y++)
            {
                var row = matrix[y];
                var x = 0;
                while (x < size)
                {
                    if (!row[x])
                    {
                        x++;
                        continue;
                    }

                    // One rectangle per run of dark modules keeps the geometry small.
                    var start = x;
                    while (x < size && row[x]) x++;
                    context.BeginFigure(new Point(start, y), isFilled: true, isClosed: true);
                    context.PolyLineTo(new[] { new Point(x, y), new Point(x, y + 1), new Point(start, y + 1) }, isStroked: false, isSmoothJoin: false);
                }
            }
        }

        modules.Freeze();
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, modules));
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    /// <summary>The same QR code as a bitmap of about <paramref name="pixels"/> pixels square, for pasting into chat apps.</summary>
    public static BitmapSource CreateBitmap(string text, int pixels)
    {
        var image = Create(text);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, pixels, pixels));
            context.DrawImage(image, new Rect(0, 0, pixels, pixels));
        }

        RenderOptions.SetEdgeMode(visual, EdgeMode.Aliased);
        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
