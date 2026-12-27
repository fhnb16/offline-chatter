using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Net;
using OfflineChatter.Localization;
using OfflineChatter.Theming;

namespace OfflineChatter.ViewModels;

public sealed record LanguageOption(string Code, string Title);

public sealed record SizeOption(int Value, string Title);

/// <summary>Вкладки страницы настроек.</summary>
public enum SettingsSection
{
    General,
    Appearance,
    Chat,
    Network,
    LocalApi,
    Privacy,
    Data,
    About,
}

/// <summary>Пункт боковой панели в настройках: показать/скрыть и открыть раздел.</summary>
public sealed partial class NavToggle : ObservableObject
{
    private readonly MainViewModel _main;

    public NavToggle(MainViewModel main, NavItem item)
    {
        _main = main;
        Item = item;
        _isVisible = main.IsPageVisible(item.Kind);
    }

    public NavItem Item { get; }
    public string Title => Item.Title;
    public string IconKey => Item.IconKey;

    [ObservableProperty] private bool _isVisible;

    partial void OnIsVisibleChanged(bool value) => _main.SetPageVisible(Item.Kind, value);

    [RelayCommand]
    private void Open() => _main.Navigate(Item.Kind);
}

/// <summary>Страница «Настройки»: вкладки «Общие», «Оформление», «Чат», «Сеть», «Локальный API», «Приватность», «Данные», «О программе».</summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly string _initialLanguage;

    /// <summary>Оболочка: вариант интерфейса (подробность пояснений) хранится и меняется там.</summary>
    public MainViewModel Main => _main;

    public SettingsViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        Appearance = new AppearanceViewModel(services.Settings);
        Fonts = new FontsViewModel(services.Settings);
        Network =new NetworkSettingsViewModel(services);
        Network.OfflineChanged += (_, _) =>
        {
            main.NotifyOfflineChanged();
            // В офлайн-режиме веб-инструменты не предлагаются модели — набор чата и его цена меняются
            services.Tools.NotifyChanged();
        };
        Api = new LocalApiViewModel(services);
        Relay = new ProviderRelayViewModel(services);
        Prompts = new PromptPresetsViewModel(services);
        Data = new DataViewModel(services, () => main.Chat);
        _initialLanguage = services.Settings.Current.Language;
        _language = _initialLanguage;
        _logMessageContent = services.Settings.Current.Logging.LogMessageContent;

        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsCompact) or nameof(MainViewModel.IsSidebarCollapsed)) OnPropertyChanged(e.PropertyName);
        };
        SidebarItems = main.AllNavItems.Where(n => n.Kind != PageKind.Settings).Select(n => new NavToggle(main, n)).ToList();

        var a = services.Settings.Current.Attachments;
        _imageMaxSide = ImageSizeOptions.FirstOrDefault(o => o.Value == a.ImageMaxSide) ?? ImageSizeOptions[2];
        _imageQuality = a.ImageQuality;
        _keepPngWithAlpha = a.KeepPngWithAlpha;

        OsName = OsInfo.DisplayName;
        RuntimeInfo = L.F("Settings_Runtime", Environment.Version, Environment.Is64BitProcess ? "x64" : "x86");
        if (services.PendingUpdate is { } u) ApplyUpdateInfo(u);
        services.UpdateFound += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (services.PendingUpdate is { } info) ApplyUpdateInfo(info);
        }));
    }

    public override PageKind Kind => PageKind.Settings;

    public IReadOnlyList<SettingsSection> Sections { get; } = Enum.GetValues(typeof(SettingsSection)).Cast<SettingsSection>().ToList();

    [ObservableProperty] private SettingsSection _selectedSection = SettingsSection.General;

    // Список шрифтов системы читается только когда открыта вкладка оформления
    partial void OnSelectedSectionChanged(SettingsSection value)
    {
        if (value == SettingsSection.Appearance) Fonts.EnsureFamilies();
    }

    /// <summary>Шрифты интерфейса, сообщений и кода (вкладка «Оформление»).</summary>
    public FontsViewModel Fonts { get; }

    /// <summary>Открыть настройки на нужной вкладке (из других разделов и палитры команд).</summary>
    public void Show(SettingsSection section)
    {
        SelectedSection = section;
        _main.Navigate(PageKind.Settings);
    }

    public AppearanceViewModel Appearance { get; }
    public NetworkSettingsViewModel Network { get; }
    public LocalApiViewModel Api { get; }
    [ObservableProperty] private int _localApiIndex;
    internal void ShowImageApi()
    {
        LocalApiIndex = 1;
        Show(SettingsSection.LocalApi);
    }
    public ProviderRelayViewModel Relay { get; }
    public ImageEngineViewModel? ImageApi => _main.GetPage<EngineViewModel>()?.ImageEngine;
    public PromptPresetsViewModel Prompts { get; }
    public DataViewModel Data { get; }

    // ---------- Общие ----------
    public IReadOnlyList<LanguageOption> Languages { get; } = new[]
    {
        new LanguageOption("auto", L.Get("Settings_LanguageAuto")),
        new LanguageOption("ru", "Русский"),
        new LanguageOption("en", "English"),
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RestartRequired))]
    private string _language;

    public bool RestartRequired => !string.Equals(Language, _initialLanguage, StringComparison.OrdinalIgnoreCase);

    partial void OnLanguageChanged(string value)
    {
        _services.Settings.Current.Language = value;
        _services.Settings.Save();
    }

    [RelayCommand]
    private async Task RestartNowAsync()
    {
        if (!await _main.Chat.PrepareForShutdownAsync(cancelGeneration: true)) return;
        if (!App.Restart("--page Settings")) _main.Chat.PreparingForShutdown = false;
    }

    public IReadOnlyList<NavToggle> SidebarItems { get; }

    /// <summary>Блоки правой панели чата (тот же список, что в самой панели и в мастере первого запуска).</summary>
    public InspectorLayoutViewModel InspectorLayout => _main.InspectorLayout;

    public bool CloseToTray
    {
        get => _services.Settings.Current.Window.CloseToTray;
        set { _services.Settings.Current.Window.CloseToTray = value; _services.Settings.Save(); OnPropertyChanged(); }
    }

    public bool QuickAskHotkey
    {
        get => _services.Settings.Current.Window.QuickAskHotkey;
        set { _services.Settings.Current.Window.QuickAskHotkey = value; _services.Settings.Save(); OnPropertyChanged(); }
    }

    public string QuickAskHint => string.IsNullOrEmpty(App.QuickAskHotkeyText) ? L.Get("Settings_QuickAskHint") : L.F("Settings_QuickAskActive", App.QuickAskHotkeyText);

    /// <summary>Название чата — коротким запросом к модели после первого ответа (иначе первые слова вопроса).</summary>
    public bool AutoTitle
    {
        get => _services.Settings.Current.Window.AutoTitle;
        set { _services.Settings.Current.Window.AutoTitle = value; _services.Settings.Save(); OnPropertyChanged(); }
    }

    public bool SendWithCtrlEnter
    {
        get => _services.Settings.Current.Window.SendWithCtrlEnter;
        set { _services.Settings.Current.Window.SendWithCtrlEnter = value; _services.Settings.Save(); OnPropertyChanged(); }
    }

    [RelayCommand]
    private void RunWizard() => _main.Navigate(PageKind.Welcome);

    public override void OnNavigatedTo()
    {
        _ = _main.Images.CheckUpscalerAsync();
        if (ImageApi != null) _ = ImageApi.CheckCaddyAsync();
    }

    // ---------- Модули ----------
    public bool WebpSupported => Core.Images.WebpPlugin.IsSupported;
    public bool WebpInstalled => _services.Webp.IsInstalled;
    public string WebpHint => L.F("Plugin_WebpHint", Core.Images.WebpPlugin.Version, Core.Images.WebpPlugin.DownloadBytes / (1024.0 * 1024.0));
    [ObservableProperty] private string? _webpStatus;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task InstallWebpAsync(System.Threading.CancellationToken ct)
    {
        WebpStatus = L.Get("Plugin_Installing");
        try
        {
            await _services.Webp.InstallAsync(_services.Http, ct);
            WebpStatus = null;
        }
        catch (OperationCanceledException) { WebpStatus = null; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Core.Diagnostics.Log.Warn("Images", "WebP plugin install failed", ex);
            WebpStatus = L.F("Plugin_Failed", Core.Diagnostics.ExpectedErrors.Describe(ex));
        }
        OnPropertyChanged(nameof(WebpInstalled));
    }

    [RelayCommand]
    private void RemoveWebp()
    {
        try { _services.Webp.Remove(); WebpStatus = null; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { WebpStatus = L.F("Plugin_Failed", ex.Message); }
        OnPropertyChanged(nameof(WebpInstalled));
    }

    public bool IsCompact
    {
        get => _main.IsCompact;
        set => _main.IsCompact = value;
    }

    public bool IsSidebarCollapsed
    {
        get => _main.IsSidebarCollapsed;
        set => _main.IsSidebarCollapsed = value;
    }

    // ---------- Чат: вложения ----------
    public IReadOnlyList<SizeOption> ImageSizeOptions { get; } = new[]
    {
        new SizeOption(768, "768 px"),
        new SizeOption(1024, "1024 px"),
        new SizeOption(1536, "1536 px"),
        new SizeOption(2048, "2048 px"),
        new SizeOption(0, L.Get("Settings_ImageOriginal")),
    };

    public IReadOnlyList<int> QualityOptions { get; } = new[] { 60, 75, 85, 95 };

    [ObservableProperty] private SizeOption _imageMaxSide;
    [ObservableProperty] private int _imageQuality;
    [ObservableProperty] private bool _keepPngWithAlpha;

    partial void OnImageMaxSideChanged(SizeOption value) => SaveAttachments();
    partial void OnImageQualityChanged(int value) => SaveAttachments();
    partial void OnKeepPngWithAlphaChanged(bool value) => SaveAttachments();

    private void SaveAttachments()
    {
        var a = _services.Settings.Current.Attachments;
        a.ImageMaxSide = ImageMaxSide?.Value ?? 1536;
        a.ImageQuality = ImageQuality;
        a.KeepPngWithAlpha = KeepPngWithAlpha;
        _services.Settings.Save();
    }

    public bool ToolsByDefault
    {
        get => _services.Settings.Current.Tools.EnabledByDefault;
        set { _services.Settings.Current.Tools.EnabledByDefault = value; _services.Settings.Save(); OnPropertyChanged(); }
    }

    // ---------- Приватность и безопасность ----------
    [ObservableProperty] private bool _logMessageContent;

    partial void OnLogMessageContentChanged(bool value)
    {
        _services.Settings.Current.Logging.LogMessageContent = value;
        _services.Settings.Save();
    }

    public bool IsMasterPassword => Core.Storage.Secrets.Mode == Core.Storage.SecretsMode.MasterPassword;
    public string SecurityState => L.Get(IsMasterPassword ? "Security_ModeMaster" : "Security_ModeDpapi");
    [ObservableProperty] private string? _securityStatus;

    /// <summary>Включить/сменить мастер-пароль (вызывается из code-behind с паролями из PasswordBox).</summary>
    public void SetMasterPassword(string password, string confirm)
    {
        if (password.Length < 6)
        {
            SecurityStatus = L.Get("Security_TooShort");
            return;
        }
        if (password != confirm)
        {
            SecurityStatus = L.Get("Security_Mismatch");
            return;
        }
        // Сначала расшифровываем старым способом (DPAPI или старым паролем), затем шифруем новым
        var s = _services.Settings.Current;
        var proxy = Core.Storage.Secrets.UnprotectOrEmpty(s.Network.ProxyPasswordProtected);
        var hf = Core.Storage.Secrets.UnprotectOrEmpty(s.Models.HfTokenProtected);
        var api = Core.Storage.Secrets.UnprotectOrEmpty(s.Engine.ApiKeyProtected);
        var webPassword = Core.Storage.Secrets.UnprotectOrEmpty(s.Images.WebPasswordProtected);
        var imageKey = Core.Storage.Secrets.UnprotectOrEmpty(s.Images.ApiKeyProtected);
        var keys = _services.Providers.Items.Select(p => Core.Storage.Secrets.UnprotectOrEmpty(p.ApiKeyProtected)).ToList();
        Core.Storage.Secrets.EnableMasterPassword(password);
        s.Network.ProxyPasswordProtected = Core.Storage.Secrets.Protect(proxy);
        s.Models.HfTokenProtected = Core.Storage.Secrets.Protect(hf);
        s.Engine.ApiKeyProtected = api.Length == 0 ? string.Empty : Core.Storage.Secrets.Protect(api);
        s.Images.WebPasswordProtected = Core.Storage.Secrets.Protect(webPassword);
        s.Images.ApiKeyProtected = Core.Storage.Secrets.Protect(imageKey);
        for (var i = 0; i < keys.Count; i++) _services.Providers.Items[i].ApiKeyProtected = Core.Storage.Secrets.Protect(keys[i]);
        _services.Providers.Save();
        _services.Settings.Save();
        SecurityStatus = L.Get("Security_Enabled");
        OnPropertyChanged(nameof(IsMasterPassword));
        OnPropertyChanged(nameof(SecurityState));
    }

    [RelayCommand]
    private void DisableMasterPassword()
    {
        Core.Storage.Secrets.DisableMasterPassword();
        _services.ReprotectAllSecrets();
        SecurityStatus = L.Get("Security_Disabled");
        OnPropertyChanged(nameof(IsMasterPassword));
        OnPropertyChanged(nameof(SecurityState));
    }

    // ---------- О программе и обновления ----------
    public string AppVersion => "Offline Chatter " + _services.Version;

    /// <summary>Подпись работающего exe: кем подписан или «не подписан».</summary>
    public string SignatureText
    {
        get
        {
            var s = Shell.Authenticode.Inspect(App.ExePath);
            return s.State switch
            {
                SignatureState.Valid => L.F("Signature_Valid", Shell.Authenticode.Publisher(s)),
                SignatureState.UntrustedRoot => L.F("Signature_SelfSigned", Shell.Authenticode.Publisher(s)),
                SignatureState.Invalid => L.Get("Signature_Invalid"),
                _ => L.Get("Signature_Unsigned"),
            };
        }
    }
    public string OsName { get; }
    public string RuntimeInfo { get; }

    /// <summary>Источник релизов — только для показа: он зашит в программу и не меняется.</summary>
    public string ReleasesSource => "github.com/" + UpdateChecker.Repo;

    [ObservableProperty] private string? _updateStatus;
    [ObservableProperty] private string? _updateNotes;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenUpdatePageCommand), nameof(InstallUpdateCommand))]
    private UpdateInfo? _update;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdatesCommand), nameof(InstallUpdateCommand))]
    private bool _isUpdating;

    private void ApplyUpdateInfo(UpdateInfo info)
    {
        Update = info;
        UpdateStatus = info.Available ? L.F("Update_Available", info.LatestTag) : L.F("Update_Latest", _services.Version);
        UpdateNotes = info.Available && !string.IsNullOrWhiteSpace(info.Notes) ? info.Notes!.Trim() : null;
    }

    private bool CanCheckUpdates() => !IsUpdating;

    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    private async Task CheckUpdatesAsync()
    {
        UpdateStatus = L.Get("Update_Checking");
        IsUpdating = true;
        try
        {
            var info = await UpdateChecker.CheckAsync(_services.Http, AppServices.CurrentVersion, CancellationToken.None);
            ApplyUpdateInfo(info);
            if (info.Available) _services.PendingUpdate = info;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.IOException or Newtonsoft.Json.JsonException or InvalidCastException)
        {
            UpdateStatus = ex.GetBaseException().Message;
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private bool CanOpenUpdate() => Update != null;

    [RelayCommand(CanExecute = nameof(CanOpenUpdate))]
    private void OpenUpdatePage() => EngineViewModel.OpenUrl(Update!.PageUrl);

    private bool CanInstall() => Update is { CanInstall: true } && !IsUpdating;

    /// <summary>Скачать новую версию (с проверкой SHA-256), подменить exe и перезапуститься.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallUpdateAsync()
    {
        if (Update is not { } update) return;

        // Программа стоит в Program Files (или другой защищённой папке): либо права администратора, либо вручную
        var exeDir = System.IO.Path.GetDirectoryName(App.ExePath)!;
        var elevate = false;
        if (!Core.Storage.InstallLocation.CanWriteTo(exeDir))
        {
            var answer = System.Windows.MessageBox.Show(L.F("Update_NoWriteAccess", exeDir, update.LatestTag), "Offline Chatter",
                System.Windows.MessageBoxButton.YesNoCancel, System.Windows.MessageBoxImage.Question);
            if (answer == System.Windows.MessageBoxResult.Cancel) return;
            if (answer == System.Windows.MessageBoxResult.No)
            {
                EngineViewModel.OpenUrl(update.PageUrl);
                UpdateStatus = L.Get("Update_ManualHint");
                return;
            }
            elevate = true;
        }

        IsUpdating = true;
        UpdateStatus = L.F("Update_Downloading", update.LatestTag);
        var prepared = false;
        var restarting = false;
        System.Windows.Window? disabledWindow = null;
        try
        {
            var (exe, config) = await UpdateChecker.DownloadAsync(_services.Downloads, update, _services.Paths.Cache, _services.Releases.MirrorUrl);
            UpdateStatus = L.Get("Update_VerifyingSignature");
            // Подпись Authenticode: повреждённая — отказ; нет подписи или ей не доверяет Windows — по согласию пользователя
            var (approved, (verdict, reason, candidate)) = await Task.Run(() =>
            {
                using var executable = System.IO.File.OpenRead(exe);
                var hashes = UpdateFileHashes.Read(exe, config, CancellationToken.None);
                return (hashes, Shell.Authenticode.CheckUpdate(App.ExePath, exe));
            });
            if (verdict == Core.Net.UpdateSignatureVerdict.Reject)
            {
                UpdateStatus = L.Get("Update_SignatureRejected_" + reason);
                return;
            }
            if (verdict == Core.Net.UpdateSignatureVerdict.Ask)
            {
                var answer = System.Windows.MessageBox.Show(Shell.Authenticode.ConsentText(reason, candidate, update.LatestTag), "Offline Chatter",
                    System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No);
                if (answer != System.Windows.MessageBoxResult.Yes)
                {
                    Core.Diagnostics.Log.Info("Update", "Unsigned update declined by user", new { reason });
                    UpdateStatus = L.Get("Update_SignatureDeclined");
                    return;
                }
                Core.Diagnostics.Log.Info("Update", "Unsigned update accepted by user", new { reason });
            }
            UpdateStatus = L.Get("Update_WaitingForChat");
            prepared = await _main.Chat.PrepareForShutdownAsync(cancelGeneration: false);
            if (!prepared)
            {
                UpdateStatus = L.Get("Update_ChatSaveFailed");
                return;
            }
            await App.UpdateCleanup;
            if (System.Windows.Application.Current.MainWindow is { IsEnabled: true } window)
            {
                disabledWindow = window;
                window.IsEnabled = false;
            }
            if (!await _main.Chat.FlushChangesAsync())
            {
                UpdateStatus = L.Get("Update_ChatSaveFailed");
                return;
            }
            UpdateStatus = L.Get("Update_Applying");
            if (elevate)
            {
                _services.Settings.Save();
                if (Shell.ElevatedUpdate.TryStart(App.ExePath, exe, config, approved, consented: verdict == UpdateSignatureVerdict.Ask))
                {
                    restarting = true;
                    App.ExitAfterPrepared();
                    return;
                }
                UpdateStatus = L.Get("Update_ElevationCancelled");
                return;
            }
            var installation = await Task.Run(() => UpdateChecker.Swap(App.ExePath, exe, config, approved));
            if (!await _main.Chat.FlushChangesAsync())
            {
                await Task.Run(installation.Rollback);
                UpdateStatus = L.Get("Update_ChatSaveFailed");
                return;
            }
            restarting = App.Restart("--page Settings");
            if (!restarting)
            {
                await Task.Run(installation.Rollback);
                UpdateStatus = L.Get("Update_RestartFailed");
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.Net.Http.HttpRequestException or System.IO.InvalidDataException)
        {
            // Нет прав на запись в папку программы (Program Files) — предлагаем скачать вручную
            UpdateStatus = L.F("Update_Failed", ex.GetBaseException().Message);
            Core.Diagnostics.Log.Warn("Update", "Install failed", ex);
        }
        finally
        {
            if (!restarting)
            {
                if (prepared) _main.Chat.PreparingForShutdown = false;
                if (disabledWindow != null) disabledWindow.IsEnabled = true;
            }
            IsUpdating = false;
        }
    }

    internal static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Core.Diagnostics.Log.Warn("UI", "Cannot open folder " + path, ex);
        }
    }
}
