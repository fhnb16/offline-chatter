using System.Windows;
using System.Windows.Controls;

namespace OfflineChatter.Views;

public partial class CompareView : UserControl
{
    /// <summary>Ширина страницы, меньше которой колонки ответов идут друг под другом.</summary>
    private const double StackBelow = 640;

    private bool? _stacked;

    public CompareView() => InitializeComponent();

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var stacked = Host.ActualWidth < StackBelow;
        if (_stacked == stacked) return;
        _stacked = stacked;

        // В узком режиме колонки в строках по содержимому, и вся область прокручивается; в широком — две колонки на всю высоту,
        // каждая прокручивает свой ответ
        Host.VerticalScrollBarVisibility = stacked ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        Col1.Width = stacked ? new GridLength(0) : new GridLength(12);
        Col2.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Row0.Height = stacked ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(RightSide, stacked ? 1 : 0);
        Grid.SetColumn(RightSide, stacked ? 0 : 2);
        RightSide.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness();
    }
}
