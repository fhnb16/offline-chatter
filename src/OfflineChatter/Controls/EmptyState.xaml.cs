using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OfflineChatter.Controls;

/// <summary>Пустое состояние списка: значок, заголовок, пояснение и необязательная кнопка. Показывается, пока в коллекции ничего нет.</summary>
public partial class EmptyState : UserControl
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(EmptyState));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(EmptyState));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(EmptyState));

    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(
        nameof(ActionContent), typeof(UIElement), typeof(EmptyState), new PropertyMetadata(null, OnActionChanged));

    public EmptyState() => InitializeComponent();

    public Geometry? Icon
    {
        get => (Geometry?)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Главное следующее действие (обычно кнопка); без него блок остаётся только пояснением.</summary>
    public UIElement? ActionContent
    {
        get => (UIElement?)GetValue(ActionContentProperty);
        set => SetValue(ActionContentProperty, value);
    }

    // Кнопка кладётся в настоящий дочерний элемент: так она входит в логическое дерево и получает DataContext страницы
    private static void OnActionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var host = ((EmptyState)d).ActionHost;
        host.Child = e.NewValue as UIElement;
        host.Visibility = host.Child == null ? Visibility.Collapsed : Visibility.Visible;
    }
}
