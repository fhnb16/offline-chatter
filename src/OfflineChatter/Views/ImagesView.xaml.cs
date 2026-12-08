using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OfflineChatter.ViewModels;

namespace OfflineChatter.Views;

/// <summary>Страница генерации: перетаскивание картинок, Ctrl+V с изображением, открытие просмотра (чисто визуальная логика).</summary>
public partial class ImagesView : UserControl
{
    public ImagesView()
    {
        InitializeComponent();
        // Ушли с поля длинной стороны — недописанное «19» заменяется действующим значением
        LongSideBox.LostKeyboardFocus += (_, _) => Vm?.CommitLongSideCommand.Execute(null);
        // Ушли с полей ширины и высоты — в них действующий размер (значение уже применено при вводе)
        WidthBox.LostKeyboardFocus += OnSizeBoxLostFocus;
        HeightBox.LostKeyboardFocus += OnSizeBoxLostFocus;
    }

    private ImagesViewModel? Vm => DataContext as ImagesViewModel;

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
            if (Vm.GenerateCommand.CanExecute(null)) Vm.GenerateCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.V) e.Handled = Vm.TryPasteImage(allowFilesWithText: false);
    }

    private void OnGalleryDoubleClick(object sender, MouseButtonEventArgs e) => Vm?.OpenImageCommand.Execute(Vm.SelectedImage);

    private void OnPreviewClick(object sender, MouseButtonEventArgs e) => Vm?.OpenImageCommand.Execute(Vm.SelectedImage);
}
