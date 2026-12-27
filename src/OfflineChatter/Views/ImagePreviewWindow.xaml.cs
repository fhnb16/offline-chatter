using System;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using OfflineChatter.ViewModels;
using OfflineChatter.Core.Chat;
using OfflineChatter.Theming;

namespace OfflineChatter.Views;

/// <summary>Просмотр изображения из вложения: масштаб, сдвиг, копирование и сохранение.</summary>
public partial class ImagePreviewWindow : Window
{
    private const double MinZoom = 0.05, MaxZoom = 16;
    private readonly ImagePreviewViewModel _model;
    private Point _dragStart;
    private Point _scrollStart;
    private bool _dragging;

    public ImagePreviewWindow(ChatAttachment attachment) : this(new ImagePreviewViewModel(attachment)) { }

    internal ImagePreviewWindow(ImagePreviewViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        ThemeManager.Attach(this);
        Loaded += async (_, _) => await model.LoadAsync();
        Closed += (_, _) => model.Dispose();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Image) && model.Image != null)
                Dispatcher.BeginInvoke(new Action(() => { Scroller.ScrollToHome(); Fit(); }), DispatcherPriority.Loaded);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (model.IsGallery && e.Key is Key.Left or Key.Right && Keyboard.Modifiers == ModifierKeys.None)
            {
                var command = e.Key == Key.Left ? model.PreviousCommand : model.NextCommand;
                if (command.CanExecute(null)) command.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) _model.CopyCommand.Execute(null);
            else if (e.Key is Key.OemPlus or Key.Add) Zoom(1.25, null);
            else if (e.Key is Key.OemMinus or Key.Subtract) Zoom(0.8, null);
            else if (e.Key is Key.D0 or Key.NumPad0) Fit();
        };
        ContentRendered += (_, _) => Fit();
    }

    /// <summary>Открыть просмотр поверх главного окна.</summary>
    public static void Show(ChatAttachment attachment)
    {
        if (attachment.Kind != AttachmentKind.Image || string.IsNullOrEmpty(attachment.Data)) return;
        var w = new ImagePreviewWindow(attachment) { Owner = Application.Current?.MainWindow };
        w.Show();
    }

    public static void Show(ImagesViewModel images, GalleryItem item)
    {
        var window = new ImagePreviewWindow(new ImagePreviewViewModel(images, item)) { Owner = Application.Current?.MainWindow };
        window.Show();
    }

    private double CurrentZoom => Scale.ScaleX;

    private void SetZoom(double zoom)
    {
        zoom = Math.Max(MinZoom, Math.Min(MaxZoom, zoom));
        Scale.ScaleX = Scale.ScaleY = zoom;
        ZoomText.Text = Math.Round(zoom * 100) + " %";
    }

    /// <summary>Масштаб с сохранением точки под курсором (или центра).</summary>
    private void Zoom(double factor, Point? anchor)
    {
        var a = anchor ?? new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);
        var contentX = (Scroller.HorizontalOffset + a.X) / CurrentZoom;
        var contentY = (Scroller.VerticalOffset + a.Y) / CurrentZoom;
        SetZoom(CurrentZoom * factor);
        Scroller.UpdateLayout();
        Scroller.ScrollToHorizontalOffset(contentX * CurrentZoom - a.X);
        Scroller.ScrollToVerticalOffset(contentY * CurrentZoom - a.Y);
    }

    /// <summary>Вписать в окно (без увеличения маленьких картинок).</summary>
    private void Fit()
    {
        if (_model.Image is not { } img || Scroller.ViewportWidth <= 0) return;
        var k = Math.Min(Scroller.ViewportWidth / img.Width, Scroller.ViewportHeight / img.Height);
        SetZoom(Math.Min(1, k * 0.98));
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        Zoom(e.Delta > 0 ? 1.15 : 1 / 1.15, e.GetPosition(Scroller));
        e.Handled = true;
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => Zoom(1.25, null);
    private void OnZoomOut(object sender, RoutedEventArgs e) => Zoom(0.8, null);
    private void OnFit(object sender, RoutedEventArgs e) => Fit();
    private void OnActualSize(object sender, RoutedEventArgs e) => SetZoom(1);

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.Primitives.ScrollBar || IsInsideScrollBar(e.OriginalSource as DependencyObject)) return;
        _dragging = true;
        _dragStart = e.GetPosition(Scroller);
        _scrollStart = new Point(Scroller.HorizontalOffset, Scroller.VerticalOffset);
        Scroller.CaptureMouse();
        e.Handled = true;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Scroller);
        Scroller.ScrollToHorizontalOffset(_scrollStart.X - (p.X - _dragStart.X));
        Scroller.ScrollToVerticalOffset(_scrollStart.Y - (p.Y - _dragStart.Y));
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Scroller.ReleaseMouseCapture();
    }

    private static bool IsInsideScrollBar(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ScrollBar) return true;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return false;
    }

}
