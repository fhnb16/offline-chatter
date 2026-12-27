using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OfflineChatter.ViewModels;

/// <summary>Оболочка: навигация между страницами и общий список чатов в боковой панели.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly Dictionary<PageKind, PageViewModel> _pages = new();
    private bool _syncingSelection;

    public MainViewModel(AppServices services)
    {
        Services = services;
        AllNavItems = new List<NavItem>
        {
            new(PageKind.Images, "IconImage"),
            new(PageKind.Models, "IconCube"),
            new(PageKind.Engine, "IconChip"),
            new(PageKind.Providers, "IconCloud"),
            new(PageKind.Mcp, "IconPlug"),
            new(PageKind.Compare, "IconBranch"),
            new(PageKind.Benchmarks, "IconGauge"),
            new(PageKind.Logs, "IconList"),
            new(PageKind.Settings, "IconSettings"),
        };
        RebuildNav();
        Downloads = new DownloadsViewModel(services.Downloads);
        InspectorLayout = new InspectorLayoutViewModel(services.Settings);
        Server = new ServerInsightViewModel(services, InspectorLayout);
        Chat = new ChatPageViewModel(services, Server, InspectorLayout);
        Register(Chat);
        Register(new SettingsViewModel(services, this));
        var engine = new EngineViewModel(services, this);
        Register(engine);
        Register(new ModelsViewModel(services, this));
        Register(new ProvidersViewModel(services));
        Register(new BenchmarksViewModel(services, this));
        Register(new LogsViewModel(services));
        Register(new McpViewModel(services));
        Register(new WelcomeViewModel(services, this));
        Register(new CompareViewModel(services, this));
        Images = new ImagesViewModel(services, this);
        Register(Images);

        services.UpdateFound += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(UpdateBadge))));
        services.EngineUpdateChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(EngineUpdateBadge))));

        Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatPageViewModel.SelectedChat) && Chat.SelectedChat != null && !_syncingSelection
                && !ReferenceEquals(CurrentPage, Chat))
                Navigate(PageKind.Chat);
        };

        _currentPage = Chat;
        Chat.IsCompact = IsCompact;
        Chat.Endpoint.Active = true;

        // Web requests need the shared queue and gallery even when the app opens in chat.
        if (services.Settings.Current.Images.WebEnabled)
            engine.ImageEngine.StartWebCommand.Execute(null);
    }

    public AppServices Services { get; }

    /// <summary>Общий список загрузок (показывается в разделах «Модели» и «Движок», прогресс — в панели задач).</summary>
    public DownloadsViewModel Downloads { get; }

    public ChatPageViewModel Chat { get; }

    public ImagesViewModel Images { get; }

    /// <summary>Состояние llama-server, активная сборка и модель (боковая панель, чат, раздел «Движок»).</summary>
    public ServerInsightViewModel Server { get; }

    [RelayCommand]
    private void OpenEngine() => Navigate(PageKind.Engine);

    /// <summary>Щелчок по состоянию подключения: локальная модель — «Движок», модель API — «API-провайдеры».</summary>
    [RelayCommand]
    private void OpenEndpoint() => Navigate(Chat.Endpoint.IsApi ? PageKind.Providers : PageKind.Engine);

    /// <summary>Какие блоки показывает правая панель чата (правится из панели, настроек и мастера первого запуска).</summary>
    public InspectorLayoutViewModel InspectorLayout { get; }

    /// <summary>Все разделы (для настройки боковой панели).</summary>
    public IReadOnlyList<NavItem> AllNavItems { get; }

    /// <summary>Разделы, видимые в боковой панели.</summary>
    public System.Collections.ObjectModel.ObservableCollection<NavItem> NavItems { get; } = new();

    /// <summary>Текст значка «есть обновление» в боковой панели.</summary>
    public string? UpdateBadge => Services.PendingUpdate is { } u ? Localization.L.F("Update_Available", u.LatestTag) : null;

    /// <summary>Текст значка «есть новая сборка llama.cpp».</summary>
    public string? EngineUpdateBadge => Services.PendingEngineUpdate is { } u ? Localization.L.F("Engine_UpdateBadge", u.Tag) : null;

    [RelayCommand]
    private void OpenEngineUpdate() => Navigate(PageKind.Engine);

    /// <summary>Загрузки показываются наверху раздела «Модели».</summary>
    [RelayCommand]
    private void OpenDownloads() => Navigate(PageKind.Models);

    // ---------- Вариант интерфейса ----------

    public IReadOnlyList<Core.Storage.UiDetail> DetailLevels { get; } =
        Enum.GetValues(typeof(Core.Storage.UiDetail)).Cast<Core.Storage.UiDetail>().ToList();

    /// <summary>Подробность пояснений на страницах движков, моделей и изображений (переключается и в настройках, и на самих страницах).</summary>
    public Core.Storage.UiDetail Detail
    {
        get => Services.Settings.Current.Window.Detail;
        set
        {
            if (Services.Settings.Current.Window.Detail == value) return;
            Services.Settings.Current.Window.Detail = value;
            Services.Settings.Save();
            Theming.UiDetailResources.Apply(value);
            OnPropertyChanged();
        }
    }

    // ---------- Боковая панель ----------

    /// <summary>Боковая панель свёрнута до колонки иконок (подписи — во всплывающих подсказках).</summary>
    public bool IsSidebarCollapsed
    {
        get => Services.Settings.Current.Window.SidebarCollapsed;
        set
        {
            if (Services.Settings.Current.Window.SidebarCollapsed == value) return;
            Services.Settings.Current.Window.SidebarCollapsed = value;
            Services.Settings.Save();
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    private bool _isImageFocus;

    public bool IsImageFocus
    {
        get => _isImageFocus;
        private set => SetProperty(ref _isImageFocus, value);
    }

    // ---------- Компактный режим ----------

    /// <summary>Только чат и кнопка настроек: боковая панель, правая панель и лишние кнопки скрыты.</summary>
    public bool IsCompact
    {
        get => Services.Settings.Current.Window.CompactMode;
        set
        {
            if (Services.Settings.Current.Window.CompactMode == value) return;
            Services.Settings.Current.Window.CompactMode = value;
            Services.Settings.Save();
            Chat.IsCompact = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowBackToChat));
        }
    }

    /// <summary>В компактном режиме на страницах кроме чата нужна дорога обратно.</summary>
    public bool ShowBackToChat => IsCompact && CurrentPage is not ChatPageViewModel;

    partial void OnCurrentPageChanged(PageViewModel value) => OnPropertyChanged(nameof(ShowBackToChat));

    [RelayCommand]
    private void ToggleCompact() => IsCompact = !IsCompact;

    [RelayCommand]
    private void OpenSettings() => Navigate(PageKind.Settings);

    [RelayCommand]
    private void BackToChat() => Navigate(PageKind.Chat);

    public bool IsOffline => Services.Settings.Current.Network.OfflineMode;

    public void NotifyOfflineChanged() => OnPropertyChanged(nameof(IsOffline));

    [RelayCommand]
    private void OpenPrivacy() => GetPage<SettingsViewModel>()?.Show(SettingsSection.Privacy);

    [RelayCommand]
    private void OpenUpdates() => GetPage<SettingsViewModel>()?.Show(SettingsSection.About);

    /// <summary>Раздел «Изображения» убран из списка разделов — в режиме изображений нужна своя кнопка возврата к нему.</summary>
    public bool ShowImagesShortcut => !IsPageVisible(PageKind.Images);

    public bool IsPageVisible(PageKind kind) =>
        kind == PageKind.Settings || !Services.Settings.Current.Window.HiddenPages.Contains(kind.ToString(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Показать или убрать раздел из боковой панели. «Настройки» убрать нельзя — иначе до них не добраться.</summary>
    public void SetPageVisible(PageKind kind, bool visible)
    {
        if (kind == PageKind.Settings) return;
        var hidden = Services.Settings.Current.Window.HiddenPages;
        hidden.RemoveAll(h => string.Equals(h, kind.ToString(), StringComparison.OrdinalIgnoreCase));
        if (!visible) hidden.Add(kind.ToString());
        Services.Settings.Save();
        RebuildNav();
    }

    private void RebuildNav()
    {
        var selected = SelectedNav?.Kind;
        NavItems.Clear();
        foreach (var n in AllNavItems.Where(n => IsPageVisible(n.Kind))) NavItems.Add(n);
        OnPropertyChanged(nameof(ShowImagesShortcut));
        if (selected != null)
        {
            _syncingSelection = true;
            SelectedNav = NavItems.FirstOrDefault(n => n.Kind == selected);
            _syncingSelection = false;
        }
    }

    [ObservableProperty] private PageViewModel _currentPage;

    [ObservableProperty] private NavItem? _selectedNav;

    public void Register(PageViewModel page) => _pages[page.Kind] = page;

    public T? GetPage<T>() where T : PageViewModel => _pages.Values.OfType<T>().FirstOrDefault();

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value != null && !_syncingSelection) Navigate(value.Kind);
    }

    [RelayCommand]
    public void Navigate(PageKind kind)
    {
        if (!_pages.TryGetValue(kind, out var page))
            page = _pages[kind] = new PlaceholderPageViewModel(kind);

        _syncingSelection = true;
        try
        {
            if (kind == PageKind.Chat)
            {
                SelectedNav = null;
            }
            else
            {
                SelectedNav = NavItems.FirstOrDefault(n => n.Kind == kind);
                Chat.SelectedChat = null;
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        if (kind is PageKind.Chat or PageKind.Images) IsImageFocus = kind == PageKind.Images;
        CurrentPage = page;
        // Связь с API-провайдером проверяется по таймеру, только пока открыт чат
        Chat.Endpoint.Active = kind == PageKind.Chat;
        page.OnNavigatedTo();
        // Модель по умолчанию могли сменить в «Моделях» или мастере — строка состояния должна это показать
        Server.OnActiveModelChanged();
    }

    [RelayCommand]
    private void NewChat()
    {
        Chat.NewChatCommand.Execute(null);
        Navigate(PageKind.Chat);
    }
}

/// <summary>Временная заглушка для разделов, которые ещё не реализованы.</summary>
public sealed class PlaceholderPageViewModel : PageViewModel
{
    public PlaceholderPageViewModel(PageKind kind) => Kind = kind;

    public override PageKind Kind { get; }
}
