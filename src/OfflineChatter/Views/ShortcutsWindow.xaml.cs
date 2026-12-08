using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using OfflineChatter.Localization;
using OfflineChatter.Theming;

namespace OfflineChatter.Views;

/// <summary>Список горячих клавиш (F1 или палитра команд). Закрывается Esc, F1 или уходом фокуса.</summary>
public partial class ShortcutsWindow : Window
{
    public sealed record Shortcut(string Keys, string Action);

    private bool _closing;

    public ShortcutsWindow()
    {
        InitializeComponent();
        ThemeManager.Attach(this);
        var window = App.Settings.Current.Window;
        // Отправка зависит от настройки «Ctrl+Enter»: показываем ту комбинацию, что действует сейчас
        var ctrlSend = window.SendWithCtrlEnter;
        var list = new List<Shortcut>
        {
            new("Ctrl+K", L.Get("Shortcuts_Palette")),
            new("Ctrl+N", L.Get("Chat_New")),
            new("Ctrl+F", L.Get("Shortcuts_Search")),
            new("F2", L.Get("Chat_RenameCurrent")),
            new(ctrlSend ? "Ctrl+Enter" : "Enter", L.Get("Shortcuts_Send")),
            new(ctrlSend ? "Enter" : "Shift+Enter", L.Get("Shortcuts_NewLine")),
            new("↑", L.Get("Shortcuts_EditLast")),
            new("Esc", L.Get("Shortcuts_Stop")),
            new("Ctrl+V", L.Get("Shortcuts_Paste")),
            new("Ctrl+B", L.Get("Shortcuts_Sidebar")),
            new("Ctrl+Shift+M", L.Get("Shortcuts_Compact")),
        };
        if (window.QuickAskHotkey) list.Add(new("Ctrl+Alt+Space", L.Get("Shortcuts_QuickAsk")));
        list.Add(new("F1", L.Get("Shortcuts_Title")));
        ShortcutList.ItemsSource = list;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F1)
        {
            SafeClose();
            e.Handled = true;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => SafeClose();

    private void OnDeactivated(object? sender, EventArgs e) => SafeClose();

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }
}
