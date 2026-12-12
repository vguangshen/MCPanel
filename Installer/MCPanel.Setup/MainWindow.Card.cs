using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MCPanel.Setup
{
    public partial class MainWindow
    {
        // Two tapered fans of curves share the same silhouette at every DPI.
        private void DrawFlow()
        {
            foreach (var right in new[] { false, true })
            {
                var ink = new LinearGradientBrush(
                    right ? Color.FromArgb(158, 251, 124, 49) : Color.FromArgb(155, 245, 103, 55),
                    Color.FromArgb(0, 255, 164, 79), new Point(0, 0), new Point(.87, 0));
                ink.Freeze();
                var side = new Canvas { Width = 220, Height = 276 };
                if (right) side.RenderTransform = new MatrixTransform(-1, 0, 0, 1, 560, 0);
                Flow.Children.Add(side);
                for (int i = 0; i < 30; i++)
                {
                    double t = i / 29d;
                    var curve = new StreamGeometry();
                    using (var pen = curve.Open())
                    {
                        pen.BeginFigure(new Point(-5, (right ? 78 : 51) + t * 166), false, false);
                        pen.BezierTo(new Point(54, (right ? 184 : 64) + t * 90),
                            new Point(85 + t * 50, (right ? 44 : 231) - t * 32),
                            new Point(209, (right ? 108 : 145) + t * 104), true, true);
                    }
                    curve.Freeze();
                    side.Children.Add(new Path { Data = curve, Stroke = ink, StrokeThickness = .85 });
                }
            }
        }

        private void ToggleDetails(object sender, RoutedEventArgs e) =>
            SetDetails(Drawer.Visibility != Visibility.Visible);

        private void SetDetails(bool expand)
        {
            var progress = _currentPage == ProgressPage;
            var result = _currentPage == ResultPage;
            var label = ShowingUninstall ? "卸载详情" : "安装详情";
            DetailsLabel.Text = expand ? "收起详情" : label;
            System.Windows.Automation.AutomationProperties.SetName(DetailsButton, DetailsLabel.Text);
            Chevron.RenderTransform = new RotateTransform(expand ? 180 : 0);

            // Keep the compact actions in place. On short screens only the details scroll.
            var work = SystemParameters.WorkArea;
            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
                work = Rect.Transform(new Rect(area.X, area.Y, area.Width, area.Height),
                    source.CompositionTarget.TransformFromDevice);
            }
            double baseHeight = _currentPage == ConfirmPage ? 490 : _currentPage == FailurePage ? 390 : 330;
            double desired = result ? (ResultWarning.Visibility == Visibility.Visible ? 180 : 124)
                : progress ? (ShowingUninstall ? 210 : 306) : 282;
            Drawer.Height = Math.Min(desired, Math.Max(115, work.Height - baseHeight - 24));
            Drawer.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            Root.Height = baseHeight + (expand ? Drawer.Height : 0);
            CardClip.Rect = new Rect(0, 0, Root.Width, Root.Height);
            double scale = Math.Min(1, Math.Min((work.Width - 24) / Root.Width, (work.Height - 24) / Root.Height));
            Width = Root.Width * scale + 24;
            Height = Root.Height * scale + 24;
            if (_previewDirectory == null && !double.IsNaN(Top))
                Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
            if (!expand) return;
            DrawerScroll.ScrollToTop();
            Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        }
    }
}
