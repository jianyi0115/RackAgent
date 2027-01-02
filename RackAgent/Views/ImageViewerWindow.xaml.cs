using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace RackAgent.Views;

public partial class ImageViewerWindow : Window
{
    private const double MinScale = 0.1;
    private const double MaxScale = 8.0;
    private const double ZoomStep = 1.25;

    private readonly string _filePath;
    private readonly BitmapSource _source;
    private readonly DispatcherTimer _statusTimer;

    private double _scale = 1.0;
    private int _rotation;
    private bool _fitToWindow = true;

    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartHorizontalOffset;
    private double _dragStartVerticalOffset;

    public ImageViewerWindow(string imagePath)
    {
        _filePath = imagePath;
        _source = LoadBitmap(imagePath);

        InitializeComponent();

        FileNameText.Text = $"{Path.GetFileName(imagePath)}  ·  {_source.PixelWidth} × {_source.PixelHeight}";
        ImageView.Source = _source;
        UpdateTransform();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusText.Text = string.Empty;
        };

        Loaded += (_, _) => FitToWindow();
    }

    private static BitmapSource LoadBitmap(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private int NormalizedRotation => ((_rotation % 360) + 360) % 360;

    private void UpdateTransform()
    {
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(_scale, _scale));
        transform.Children.Add(new RotateTransform(_rotation));
        ImageView.LayoutTransform = transform;
        ZoomText.Text = $"{Math.Round(_scale * 100)}%";
    }

    private void FitToWindow()
    {
        var availableWidth = Math.Max(1, ImageScroll.ViewportWidth - 48);
        var availableHeight = Math.Max(1, ImageScroll.ViewportHeight - 48);
        if (double.IsNaN(availableWidth) || availableWidth <= 1)
        {
            availableWidth = Math.Max(1, ActualWidth - 48);
        }

        if (double.IsNaN(availableHeight) || availableHeight <= 1)
        {
            availableHeight = Math.Max(1, ActualHeight - 120);
        }

        var rotated = NormalizedRotation is 90 or 270;
        var imageWidth = rotated ? _source.PixelHeight : _source.PixelWidth;
        var imageHeight = rotated ? _source.PixelWidth : _source.PixelHeight;

        _scale = Math.Clamp(Math.Min(availableWidth / imageWidth, availableHeight / imageHeight), MinScale, MaxScale);
        _fitToWindow = true;
        UpdateTransform();

        Dispatcher.BeginInvoke(new Action(() =>
        {
            ImageScroll.ScrollToHome();
        }), DispatcherPriority.Loaded);
    }

    private void SetScale(double scale, bool fitToWindow = false)
    {
        _scale = Math.Clamp(scale, MinScale, MaxScale);
        _fitToWindow = fitToWindow;
        UpdateTransform();
    }

    private void ZoomBy(double factor)
    {
        var ratioX = ImageScroll.ExtentWidth > 0
            ? (ImageScroll.HorizontalOffset + ImageScroll.ViewportWidth / 2) / ImageScroll.ExtentWidth
            : 0.5;
        var ratioY = ImageScroll.ExtentHeight > 0
            ? (ImageScroll.VerticalOffset + ImageScroll.ViewportHeight / 2) / ImageScroll.ExtentHeight
            : 0.5;

        SetScale(_scale * factor);
        RestoreScrollRatio(ratioX, ratioY);
    }

    private void RestoreScrollRatio(double ratioX, double ratioY)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ImageScroll.ScrollToHorizontalOffset(ratioX * ImageScroll.ExtentWidth - ImageScroll.ViewportWidth / 2);
            ImageScroll.ScrollToVerticalOffset(ratioY * ImageScroll.ExtentHeight - ImageScroll.ViewportHeight / 2);
        }), DispatcherPriority.Loaded);
    }

    private void Rotate(int delta)
    {
        var ratioX = ImageScroll.ExtentWidth > 0
            ? (ImageScroll.HorizontalOffset + ImageScroll.ViewportWidth / 2) / ImageScroll.ExtentWidth
            : 0.5;
        var ratioY = ImageScroll.ExtentHeight > 0
            ? (ImageScroll.VerticalOffset + ImageScroll.ViewportHeight / 2) / ImageScroll.ExtentHeight
            : 0.5;

        _rotation = ((_rotation + delta) % 360 + 360) % 360;
        if (_fitToWindow)
        {
            FitToWindow();
        }
        else
        {
            UpdateTransform();
            RestoreScrollRatio(ratioX, ratioY);
        }
    }

    private BitmapSource GetCurrentBitmap()
    {
        var rotation = NormalizedRotation;
        BitmapSource result = _source;
        if (rotation != 0)
        {
            result = new TransformedBitmap(_source, new RotateTransform(rotation));
        }

        if (result.CanFreeze)
        {
            result.Freeze();
        }

        return result;
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(ZoomStep);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(1.0 / ZoomStep);

    private void FitToWindow_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private void ActualSize_Click(object sender, RoutedEventArgs e)
    {
        SetScale(1.0);
        RestoreScrollRatio(0.5, 0.5);
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => Rotate(-90);

    private void RotateRight_Click(object sender, RoutedEventArgs e) => Rotate(90);

    private void CopyImage_Click(object sender, RoutedEventArgs e) => CopyImage();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void CopyImage()
    {
        try
        {
            Clipboard.SetImage(GetCurrentBitmap());
            ShowStatus("已复制到剪贴板");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"复制图片失败：{ex.Message}", "图片查看", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAs();

    private void SaveAs()
    {
        var dialog = new SaveFileDialog
        {
            Title = "另存图片",
            FileName = Path.GetFileNameWithoutExtension(_filePath) + (NormalizedRotation == 0 ? string.Empty : "_rotated"),
            Filter = "PNG 图片|*.png|JPEG 图片|*.jpg|BMP 图片|*.bmp",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            BitmapEncoder encoder = Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
                ".bmp" => new BmpBitmapEncoder(),
                _ => new PngBitmapEncoder(),
            };

            encoder.Frames.Add(BitmapFrame.Create(GetCurrentBitmap()));
            using var stream = File.Create(dialog.FileName);
            encoder.Save(stream);
            ShowStatus("已保存");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"保存图片失败：{ex.Message}", "图片查看", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        if (key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (modifiers.HasFlag(ModifierKeys.Control) && key == Key.C)
        {
            CopyImage();
            e.Handled = true;
            return;
        }

        if (modifiers.HasFlag(ModifierKeys.Control) && key == Key.S)
        {
            SaveAs();
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.OemPlus:
            case Key.Add:
                ZoomBy(ZoomStep);
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                ZoomBy(1.0 / ZoomStep);
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                FitToWindow();
                e.Handled = true;
                break;
            case Key.D1:
            case Key.NumPad1:
                SetScale(1.0);
                RestoreScrollRatio(0.5, 0.5);
                e.Handled = true;
                break;
            case Key.R:
                Rotate(modifiers.HasFlag(ModifierKeys.Shift) ? -90 : 90);
                e.Handled = true;
                break;
        }
    }

    private void ImageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ZoomBy(e.Delta > 0 ? ZoomStep : 1.0 / ZoomStep);
    }

    private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideScrollBar(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            if (_fitToWindow)
            {
                SetScale(1.0);
                RestoreScrollRatio(0.5, 0.5);
            }
            else
            {
                FitToWindow();
            }

            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        _isDragging = true;
        _dragStartPoint = e.GetPosition(ImageScroll);
        _dragStartHorizontalOffset = ImageScroll.HorizontalOffset;
        _dragStartVerticalOffset = ImageScroll.VerticalOffset;
        ImageScroll.CaptureMouse();
        ImageScroll.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var position = e.GetPosition(ImageScroll);
        ImageScroll.ScrollToHorizontalOffset(_dragStartHorizontalOffset - (position.X - _dragStartPoint.X));
        ImageScroll.ScrollToVerticalOffset(_dragStartVerticalOffset - (position.Y - _dragStartPoint.Y));
        e.Handled = true;
    }

    private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag();
        e.Handled = true;
    }

    private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndDrag();
    }

    private void EndDrag()
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        if (ImageScroll.IsMouseCaptured)
        {
            ImageScroll.ReleaseMouseCapture();
        }

        ImageScroll.Cursor = Cursors.Arrow;
    }

    private void ImageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitToWindow && IsLoaded)
        {
            FitToWindow();
        }
    }

    private static bool IsInsideScrollBar(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ScrollBar)
            {
                return true;
            }

            if (source is not Visual)
            {
                return false;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }
}
