using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class ProviderModelItem : ObservableObject
{
    public ProviderModelItem(string id, bool pinned, string? title = null)
    {
        Id = id;
        Title = title ?? id;
        _pinned = pinned;
    }

    public string Id { get; }
    public string Title { get; }
    [ObservableProperty] private bool _pinned;
}

public sealed record ProviderRouteOption(string? Id, string Title);

public sealed partial class ProviderItemViewModel : ObservableObject
{
    private readonly ProvidersViewModel _owner;

    public ProviderItemViewModel(ProviderConfig config, ProvidersViewModel owner)
    {
        Config = config;
        _owner = owner;
        _name = config.Name;
        _baseUrl = config.BaseUrl;
        _lmqAdminUrl = config.LmqAdminUrl ?? LmqQuotaClient.DefaultAdminUrl;
        _enabled = config.Enabled;
        var q = config.EffectiveQuirks;
        _maxTokensField = q.MaxTokensField;
        _supportsVision = q.SupportsVision;
        _supportsTools = q.SupportsTools;
        _isLlamaCpp = q.IsLlamaCpp;
        _routes = GetRoutes();
        _selectedRoute = _routes.First(option => option.Id == config.NetworkRoute);
        FilteredModels = CollectionViewSource.GetDefaultView(Models);
        FilteredModels.Filter = item => item is ProviderModelItem model && (!SelectedOnly || model.Pinned) &&
            (model.Id.IndexOf(ModelFilter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0 ||
             model.Title.IndexOf(ModelFilter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
        LoadModels();
    }

    public ProviderConfig Config { get; }
    public ProviderPreset Preset => ProviderPresets.Get(Config.PresetId);
    public bool IsChatGpt => Config.IsChatGpt;
    public bool IsChatGptLmq => Config.IsChatGptLmq;
    public string LmqAdminTokenState => L.Get(string.IsNullOrEmpty(Config.LmqAdminTokenProtected)
        ? "Providers_LmqTokenMissing" : "Providers_KeySaved");
    public bool ChatGptConnected => ChatGptAuth.Read(Config)?.IdToken != null;
    public string ChatGptAccount
    {
        get
        {
            var session = ChatGptAuth.Read(Config);
            if (session?.IdToken == null) return L.Get("Providers_ChatGptDisconnected");
            return L.F(session.CanUsePlan ? "Providers_ChatGptConnected" : "Providers_ChatGptIdentityOnly", session.Email ?? Name);
        }
    }
    public bool HasKeyUrl => Preset.KeyUrl != null;
    public bool HasKey => !string.IsNullOrEmpty(Config.ApiKeyProtected);
    public string KeyState => HasKey ? L.Get("Providers_KeySaved") : (Preset.NeedsKey ? L.Get("Providers_KeyMissing") : L.Get("Providers_KeyOptional"));
    public IReadOnlyList<string> MaxTokensFields { get; } = new[] { "max_tokens", "max_completion_tokens" };

    public ObservableCollection<ProviderModelItem> Models { get; } = new();
    public ICollectionView FilteredModels { get; }
    public string ModelSelectionText => L.F("Providers_Selection", Models.Count(m => m.Pinned), Models.Count);

    [ObservableProperty] private ProviderRouteOption? _selectedRoute;
    [ObservableProperty] private IReadOnlyList<ProviderRouteOption> _routes;
    [ObservableProperty] private string _modelFilter = string.Empty;
    [ObservableProperty] private bool _selectedOnly;
    [ObservableProperty] private string _manualModel = string.Empty;

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _baseUrl;
    [ObservableProperty] private string _lmqAdminUrl;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _maxTokensField;
    [ObservableProperty] private bool _supportsVision;
    [ObservableProperty] private bool _supportsTools;
    [ObservableProperty] private bool _isLlamaCpp;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _statusOk;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(SignOutCommand), nameof(RemoveCommand))]
    private bool _isTesting;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(SignOutCommand), nameof(TestCommand), nameof(RemoveCommand))]
    private bool _isAuthorizing;

    private void LoadModels()
    {
        Models.Clear();
        var selected = new HashSet<string>(Config.GetChatModels(), StringComparer.Ordinal);
        foreach (var m in Config.Models.Concat(Config.PinnedModels).Distinct(StringComparer.Ordinal))
            Models.Add(new ProviderModelItem(m, selected.Contains(m), Config.ModelName(m)));
        foreach (var m in Models) m.PropertyChanged += (_, _) => SavePins();
        OnPropertyChanged(nameof(ModelSelectionText));
    }

    private void SavePins()
    {
        Config.PinnedModels = Models.Where(m => m.Pinned).Select(m => m.Id).ToList();
        Config.HasModelSelection = true;
        _owner.Save();
        FilteredModels.Refresh();
        OnPropertyChanged(nameof(ModelSelectionText));
    }

    partial void OnModelFilterChanged(string value) => FilteredModels.Refresh();
    partial void OnSelectedOnlyChanged(bool value) => FilteredModels.Refresh();
    partial void OnSelectedRouteChanged(ProviderRouteOption? value)
    {
        if (value == null) return;
        Config.NetworkRoute = value.Id;
        _owner.Save();
    }

    private IReadOnlyList<ProviderRouteOption> GetRoutes()
    {
        var routes = new List<ProviderRouteOption> { new(null, L.Get("Providers_RouteGlobal")), new(string.Empty, L.Get("Providers_RouteDirect")) };
        routes.AddRange(NetworkRoute.ListAdapters().Where(x => x.IPv4 != null).Select(x => new ProviderRouteOption(x.Id, x.Title)));
        if (!routes.Any(option => option.Id == Config.NetworkRoute))
            routes.Add(new ProviderRouteOption(Config.NetworkRoute, L.F("Net_InterfaceMissing", Config.NetworkRoute)));
        return routes;
    }

    [RelayCommand]
    private void RefreshRoutes()
    {
        Routes = GetRoutes();
        SelectedRoute = Routes.First(option => option.Id == Config.NetworkRoute);
    }

    [RelayCommand]
    private void AddModel()
    {
        var id = ManualModel.Trim();
        if (id.Length == 0) return;
        var existing = Models.FirstOrDefault(model => model.Id == id);
        if (existing != null) existing.Pinned = true;
        else
        {
            var item = new ProviderModelItem(id, true);
            Models.Insert(0, item);
            item.PropertyChanged += (_, _) => SavePins();
            SavePins();
        }
        ManualModel = string.Empty;
    }

    partial void OnNameChanged(string value) { Config.Name = value.Trim(); _owner.Save(); }
    partial void OnBaseUrlChanged(string value) { Config.BaseUrl = value.Trim().TrimEnd('/'); _owner.Save(); }
    partial void OnLmqAdminUrlChanged(string value) { Config.LmqAdminUrl = value.Trim().TrimEnd('/'); _owner.Save(); }
    partial void OnEnabledChanged(bool value) { Config.Enabled = value; _owner.Save(); }
    partial void OnMaxTokensFieldChanged(string value) => SaveQuirks();
    partial void OnSupportsVisionChanged(bool value) => SaveQuirks();
    partial void OnSupportsToolsChanged(bool value) => SaveQuirks();
    partial void OnIsLlamaCppChanged(bool value) => SaveQuirks();

    private void SaveQuirks()
    {
        var q = Newtonsoft.Json.JsonConvert.DeserializeObject<ProviderQuirks>(Newtonsoft.Json.JsonConvert.SerializeObject(Preset.Quirks))!;
        q.MaxTokensField = MaxTokensField;
        q.SupportsVision = SupportsVision;
        q.SupportsTools = SupportsTools;
        q.IsLlamaCpp = IsLlamaCpp;
        Config.Quirks = q;
        _owner.Save();
    }

    public void SetKey(string key)
    {
        Config.ApiKeyProtected = Secrets.Protect(key.Trim());
        _owner.Save();
        OnPropertyChanged(nameof(HasKey));
        OnPropertyChanged(nameof(KeyState));
    }

    public void SetLmqAdminToken(string token)
    {
        Config.LmqAdminTokenProtected = Secrets.Protect(token.Trim());
        _owner.Save();
        OnPropertyChanged(nameof(LmqAdminTokenState));
    }

    [RelayCommand]
    private void OpenLmqPanel()
    {
        if (LmqQuotaClient.TryGetAdminRoot(LmqAdminUrl, out var root))
            EngineViewModel.OpenUrl(new Uri(root, "ui/").AbsoluteUri);
        else
            Status = L.Get("Providers_LmqAdminAddressInvalid");
    }

    private bool CanTest() => !IsAuthorizing && !IsTesting;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        IsTesting = true;
        Status = L.Get("Providers_Testing");
        try
        {
            var client = _owner.Services.CreateProviderClient(Config);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var models = await client.ListModelsAsync(cts.Token);
            Config.Models = models;
            Config.ModelNames = client.ModelNames;
            // Если ничего не выбрано — закрепим первые несколько, чтобы модели сразу появились в чате
            if (!Config.HasModelSelection && Config.PinnedModels.Count == 0) Config.PinnedModels = models.Take(5).ToList();
            _owner.Save();
            LoadModels();
            Status = L.F("Providers_TestOk", models.Count);
            StatusOk = true;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.IOException or Newtonsoft.Json.JsonException)
        {
            Status = ex is HttpStatusException hs ? $"HTTP {(int)hs.Status}: {hs.Body}" : ex.GetBaseException().Message;
            StatusOk = false;
        }
        finally
        {
            IsTesting = false;
        }
    }

    private bool CanSignIn() => !IsAuthorizing && !IsTesting;
    private bool CanSignOut() => ChatGptConnected && CanSignIn();

    [RelayCommand(CanExecute = nameof(CanSignIn), IncludeCancelCommand = true)]
    private async Task SignInAsync(CancellationToken ct)
    {
        IsAuthorizing = true;
        StatusOk = false;
        Status = L.Get("Providers_ChatGptOpenBrowser");
        try
        {
            var store = _owner.Services.Settings;
            if (string.IsNullOrEmpty(store.Current.ChatGptHostId))
            {
                store.Current.ChatGptHostId = "urn:uuid:" + Guid.NewGuid().ToString("D");
                await Task.Run(store.Save, ct);
            }
            var session = await _owner.Services.ChatGpt.SignInAsync(Config, store.Current.ChatGptHostId!, OpenBrowser,
                L.Get("Providers_ChatGptBrowserDone"), ct);
            Status = null;
            IsAuthorizing = false;
            if (session.CanUsePlan) await TestAsync();
        }
        catch (OperationCanceledException) { Status = L.Get("Providers_ChatGptCanceled"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Newtonsoft.Json.JsonException
                                       or FormatException or System.Net.Sockets.SocketException or UnauthorizedAccessException
                                       or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            Status = ex.Message;
        }
        finally { RefreshChatGpt(); }
    }

    private static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Win32Exception) { throw new IOException(L.Get("Providers_ChatGptBrowserError")); }
    }

    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private async Task SignOutAsync()
    {
        IsAuthorizing = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var revoked = await _owner.Services.ChatGpt.SignOutAsync(Config, cts.Token);
            Status = revoked ? null : L.Get("Providers_ChatGptRevocation");
            StatusOk = false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Status = ex.Message;
            StatusOk = false;
        }
        finally { RefreshChatGpt(); }
    }

    private void RefreshChatGpt()
    {
        IsAuthorizing = false;
        OnPropertyChanged(nameof(ChatGptConnected));
        OnPropertyChanged(nameof(ChatGptAccount));
        SignOutCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenUsage() => EngineViewModel.OpenUrl(ChatGptAuth.UsageSettings);

    [RelayCommand]
    private void OpenKeyPage()
    {
        if (Preset.KeyUrl != null) EngineViewModel.OpenUrl(Preset.KeyUrl);
    }

    private bool CanRemove() => !IsAuthorizing && !IsTesting;
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (ChatGptConnected)
        {
            await SignOutAsync();
            if (ChatGptConnected || Status != null) return;
        }
        _owner.Remove(this);
    }
}

/// <summary>Раздел «API-провайдеры»: облачные и локальные OpenAI-совместимые серверы.</summary>
public sealed partial class ProvidersViewModel : PageViewModel
{
    public ProvidersViewModel(AppServices services)
    {
        Services = services;
        foreach (var p in services.Providers.Items) Items.Add(new ProviderItemViewModel(p, this));
        _selectedPreset = ProviderPresets.All[0];
    }

    public AppServices Services { get; }

    public override PageKind Kind => PageKind.Providers;

    public IReadOnlyList<ProviderPreset> Presets => ProviderPresets.All;

    public ObservableCollection<ProviderItemViewModel> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    [ObservableProperty] private ProviderPreset _selectedPreset;

    [RelayCommand]
    private void Add()
    {
        var preset = SelectedPreset;
        var config = new ProviderConfig { PresetId = preset.Id, Name = preset.Name, BaseUrl = preset.BaseUrl };
        Services.Providers.Items.Add(config);
        Save();
        Items.Insert(0, new ProviderItemViewModel(config, this));
        OnPropertyChanged(nameof(HasItems));
    }

    public void Remove(ProviderItemViewModel item)
    {
        item.Config.Enabled = false;
        Services.Providers.Items.Remove(item.Config);
        Items.Remove(item);
        Save();
        OnPropertyChanged(nameof(HasItems));
    }

    public void Save() => Services.Providers.Save();
}
