using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using OfflineChatter.Core.Text;
using OfflineChatter.Localization;
using OfflineChatter.ViewModels;

namespace OfflineChatter.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SearchInput.Focus();
                SearchInput.SelectAll();
                e.Handled = true;
            }
        };
    }

    private void OnSetMasterPassword(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.SetMasterPassword(MasterPwd.Password, MasterPwd2.Password);
        MasterPwd.Clear();
        MasterPwd2.Clear();
    }

    /// <summary>PasswordBox не поддерживает привязку — передаём пароль явно и сразу шифруем.</summary>
    private void OnWebPasswordLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box && box.DataContext is ImageEngineViewModel vm)
        {
            vm.SetWebPassword(box.Password);
            box.Clear();
        }
    }

    private void OnProxyPasswordLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm && ProxyPassword.Password.Length > 0)
        {
            vm.Network.SetProxyPassword(ProxyPassword.Password);
            ProxyPassword.Clear();
        }
    }

    // ===== Поиск по настройкам =====
    // Пока в поле есть текст, вкладки скрыты, а все разделы показываются сразу: в каждом остаются только карточки, чей текст
    // (подписи и пояснения) содержит все слова запроса. Заголовок группы подходит — показывается вся группа.
    // Видимость элементов меняем локальным значением и запоминаем прежнее (привязку или значение), чтобы вернуть после очистки.

    private static readonly DependencyProperty VisibilityProp = UIElement.VisibilityProperty;

    private sealed class SavedVisibility
    {
        public SavedVisibility(BindingBase? binding, object? local)
        {
            Binding = binding;
            Local = local;
        }

        public BindingBase? Binding { get; }
        public object? Local { get; }
    }

    private readonly Dictionary<UIElement, SavedVisibility> _saved = new();
    private readonly List<(Panel Panel, UIElement Label)> _labels = new();

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplySearch(SearchInput.Text);

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || SearchInput.Text.Length == 0) return;
        SearchInput.Clear();
        e.Handled = true;
    }

    private void ApplySearch(string? raw)
    {
        RestoreAll();
        var query = raw?.Trim() ?? string.Empty;
        var searching = query.Length > 0;
        SectionTabs.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        NoResults.Visibility = Visibility.Collapsed;
        if (!searching) return;

        var any = false;
        foreach (var section in SectionsHost.Children.OfType<Panel>().ToList())
        {
            var key = (BindingOperations.GetBindingBase(section, VisibilityProp) as Binding)?.ConverterParameter as string;
            var has = FilterContainer(section, query, false);
            SetVisibility(section, has ? Visibility.Visible : Visibility.Collapsed);
            if (!has) continue;
            any = true;
            if (key != null)
            {
                // Подпись раздела: результаты из разных вкладок идут подряд, без неё не ясно, где что искать
                var label = new TextBlock { Text = L.Get("Enum_SettingsSection_" + key), Style = (Style)FindResource("SectionHeaderText") };
                section.Children.Insert(0, label);
                _labels.Add((section, label));
            }
        }
        NoResults.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        PageScroll.ScrollToTop();
    }

    /// <summary>Скрывает в контейнере всё, что не подходит под запрос; возвращает true, если что-то осталось.</summary>
    private bool FilterContainer(Panel panel, string query, bool all)
    {
        var shownAny = false;
        var group = new List<UIElement>(); // заголовок и вводные строки текущей группы
        var groupShown = false;
        var allInGroup = all;

        void CloseGroup()
        {
            if (!groupShown)
                foreach (var g in group) SetVisibility(g, Visibility.Collapsed);
            shownAny |= groupShown;
            group.Clear();
            groupShown = false;
        }

        foreach (var child in panel.Children.OfType<UIElement>().ToList())
        {
            if (child is TextBlock tb)
            {
                if (IsTitle(tb))
                {
                    CloseGroup();
                    allInGroup = all || SettingsSearch.Matches(tb.Text, query);
                }
                group.Add(tb);
            }
            else if (child is DockPanel row && IsTitleRow(row))
            {
                CloseGroup();
                allInGroup = all || SettingsSearch.Matches(CollectText(row), query);
                group.Add(row);
            }
            else if (child is Panel sub && HasCards(sub))
            {
                if (FilterContainer(sub, query, allInGroup))
                {
                    groupShown = true;
                    // Раздел или подстраница могут быть скрыты привязкой (вкладка, переключатель) — при поиске открываем
                    if (BindingOperations.IsDataBound(sub, VisibilityProp)) SetVisibility(sub, Visibility.Visible);
                }
                else
                {
                    SetVisibility(sub, Visibility.Collapsed);
                }
            }
            else if (allInGroup || (child is not TabControl && SettingsSearch.Matches(CollectText(child), query)))
            {
                groupShown = true;
            }
            else
            {
                SetVisibility(child, Visibility.Collapsed);
            }
        }
        CloseGroup();
        return shownAny;
    }

    private void RestoreAll()
    {
        foreach (var (panel, label) in _labels) panel.Children.Remove(label);
        _labels.Clear();
        foreach (var pair in _saved)
        {
            pair.Key.ClearValue(VisibilityProp);
            if (pair.Value.Binding != null) BindingOperations.SetBinding(pair.Key, VisibilityProp, pair.Value.Binding);
            else if (pair.Value.Local is System.Windows.Visibility v) pair.Key.Visibility = v;
        }
        _saved.Clear();
    }

    private void SetVisibility(UIElement element, Visibility value)
    {
        if (!_saved.ContainsKey(element))
        {
            var binding = BindingOperations.GetBindingBase(element, VisibilityProp);
            var local = element.ReadLocalValue(VisibilityProp);
            // Значение из DynamicResource (UiHint/UiAdvanced) не восстановить — такой элемент не трогаем
            if (binding == null && local != DependencyProperty.UnsetValue && local is not System.Windows.Visibility) return;
            _saved[element] = new SavedVisibility(binding, binding == null ? local : null);
        }
        BindingOperations.ClearBinding(element, VisibilityProp);
        element.Visibility = value;
    }

    private bool IsTitleStyle(Style? style) =>
        style != null && (ReferenceEquals(style, FindResource("GroupTitle")) || ReferenceEquals(style, FindResource("SubtitleText"))
                          || ReferenceEquals(style, FindResource("SectionHeaderText")));

    private bool IsTitle(TextBlock tb) => IsTitleStyle(tb.Style);

    /// <summary>Строка заголовка с кнопкой («Шрифты» и «Сбросить»): в ней есть заголовок и нет карточек.</summary>
    private bool IsTitleRow(DockPanel row) => !HasCards(row) && row.Children.OfType<TextBlock>().Any(IsTitle);

    private bool IsCard(Border b) =>
        b.Style != null && (ReferenceEquals(b.Style, FindResource("SettingCard")) || ReferenceEquals(b.Style, FindResource("NoticeCard"))
                            || ReferenceEquals(b.Style, FindResource("Card")));

    private bool HasCards(Panel panel) =>
        panel.Children.OfType<UIElement>().Any(c => c is Border b ? IsCard(b) : c is Panel p && HasCards(p));

    /// <summary>Весь видимый текст элемента: подписи, пояснения, заголовки. Поля ввода и списки не читаем.</summary>
    private static string CollectText(DependencyObject root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();
    }

    private static void Collect(object node, StringBuilder sb)
    {
        switch (node)
        {
            case string s:
                sb.Append(s).Append(' ');
                return;
            case TextBlock tb:
                sb.Append(tb.Text).Append(' ');
                return;
            case TextBoxBase or PasswordBox or ItemsControl:
                return;
        }
        if (node is DependencyObject d)
            foreach (var child in LogicalTreeHelper.GetChildren(d)) Collect(child, sb);
    }
}
