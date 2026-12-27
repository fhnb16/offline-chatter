using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OfflineChatter.ViewModels;

namespace OfflineChatter.Views;

public sealed class GalleryCellSize : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] is double height && height > 0 && values[1] is int rows && rows > 0
            ? Math.Max(1, Math.Min(92, Math.Floor(height / rows))) : 92;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Страница генерации: перетаскивание картинок, Ctrl+V с изображением, открытие просмотра (чисто визуальная логика).</summary>
public partial class ImagesView : UserControl
{
    private const double MinLivePreviewZoom = 0.2;
    private const double MaxLivePreviewZoom = 8;
    private ImagesViewModel? _observedVm;
    private Point _liveDragStart;
    private Vector _liveDragOffset;
    private bool _liveDragging;

    public ImagesView()
    {
        InitializeComponent();
        SetLivePreviewZoom(1);
        DataContextChanged += OnDataContextChanged;
        // Ушли с полей ширины и высоты — в них действующий размер (значение уже применено при вводе)
        WidthBox.LostKeyboardFocus += OnSizeBoxLostFocus;
        HeightBox.LostKeyboardFocus += OnSizeBoxLostFocus;
    }

    private ImagesViewModel? Vm => DataContext as ImagesViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedVm != null) _observedVm.PropertyChanged -= OnViewModelPropertyChanged;
        _observedVm = e.NewValue as ImagesViewModel;
        if (_observedVm != null) _observedVm.PropertyChanged += OnViewModelPropertyChanged;
        ResetLivePreviewZoom();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImagesViewModel.IsGenerating) && _observedVm?.IsGenerating == false)
            ResetLivePreviewZoom();
    }

    private void SetLivePreviewZoom(double zoom)
    {
        zoom = System.Math.Max(MinLivePreviewZoom, System.Math.Min(MaxLivePreviewZoom, zoom));
        LivePreviewScale.ScaleX = LivePreviewScale.ScaleY = zoom;
        LivePreviewZoomText.Text = $"{System.Math.Round(zoom * 100):0} %";
    }

    private void ZoomLivePreview(double factor, Point? anchor = null)
    {
        var oldZoom = LivePreviewScale.ScaleX;
        SetLivePreviewZoom(oldZoom * factor);
        if (anchor is not { } point) return;

        // Compensate for scaling around RenderTransformOrigin so the image point stays under the cursor.
        var origin = LivePreviewImage.RenderTransformOrigin;
        var size = LivePreviewImage.RenderSize;
        var pivot = new Point(size.Width * origin.X, size.Height * origin.Y);
        var shift = (point - pivot) * (oldZoom - LivePreviewScale.ScaleX);
        LivePreviewOffset.X += shift.X;
        LivePreviewOffset.Y += shift.Y;
        if (_liveDragging) _liveDragOffset += shift;
    }

    private void ResetLivePreviewZoom()
    {
        SetLivePreviewZoom(1);
        LivePreviewOffset.X = 0;
        LivePreviewOffset.Y = 0;
        _liveDragging = false;
        if (LivePreviewImage.IsMouseCaptured) LivePreviewImage.ReleaseMouseCapture();
    }

    private void OnLivePreviewZoomIn(object sender, RoutedEventArgs e) => ZoomLivePreview(1.25);
    private void OnLivePreviewZoomOut(object sender, RoutedEventArgs e) => ZoomLivePreview(0.8);
    private void OnLivePreviewZoomReset(object sender, RoutedEventArgs e) => ResetLivePreviewZoom();

    private void OnLivePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ZoomLivePreview(e.Delta > 0 ? 1.15 : 1 / 1.15, e.GetPosition(LivePreviewImage));
        e.Handled = true;
    }

    private void OnLivePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Vm?.ShowLivePreview != true) return;
        _liveDragStart = e.GetPosition(LivePreviewHost);
        _liveDragOffset = new Vector(LivePreviewOffset.X, LivePreviewOffset.Y);
        _liveDragging = LivePreviewImage.CaptureMouse();
        e.Handled = _liveDragging;
    }

    private void OnLivePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_liveDragging) return;
        var delta = e.GetPosition(LivePreviewHost) - _liveDragStart;
        LivePreviewOffset.X = _liveDragOffset.X + delta.X;
        LivePreviewOffset.Y = _liveDragOffset.Y + delta.Y;
        e.Handled = true;
    }

    private void OnLivePreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_liveDragging) return;
        _liveDragging = false;
        LivePreviewImage.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnSizeBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Переход между шириной и высотой — не нормализуем: пользователь продолжает вводить размер
        if (e.NewFocus == WidthBox || e.NewFocus == HeightBox) return;
        Vm?.CommitSizeCommand.Execute(null);
    }

    /// <summary>Поля пикселей и сида: печатаются только цифры (вставка проверяется моделью и поясняется под полем).</summary>
    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(c => c is >= '0' and <= '9');

    /// <summary>Дробное поле: цифры и один разделитель (точка или запятая).</summary>
    private void OnDecimalOnly(object sender, TextCompositionEventArgs e)
    {
        var box = (TextBox)sender;
        var hasSeparator = box.Text.Remove(box.SelectionStart, box.SelectionLength).IndexOfAny(new[] { '.', ',' }) >= 0;
        e.Handled = !e.Text.All(c => c is >= '0' and <= '9' || (c is '.' or ',' && !hasSeparator));
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (Vm == null || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        _ = Vm.AddFilesAsync(files.Where(f => f.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) || f.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) || f.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase)));
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl+Enter запускает генерацию (поле промпта само съело бы Enter как перевод строки);
    /// Ctrl+V с картинкой в буфере добавляет референс, текст вставляется в поле как обычно.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm == null || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.Enter)
        {
            var command = Vm.IsUpscale ? Vm.QueueUpscaleCommand : Vm.GenerateCommand;
            if (command.CanExecute(null)) command.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.V) e.Handled = Vm.TryPasteImage(allowFilesWithText: false);
    }

    private void OnGalleryDoubleClick(object sender, MouseButtonEventArgs e) => Vm?.OpenImageCommand.Execute(Vm.SelectedImage);

    private void OnPreviewClick(object sender, MouseButtonEventArgs e) => Vm?.OpenImageCommand.Execute(Vm.SelectedImage);
}
