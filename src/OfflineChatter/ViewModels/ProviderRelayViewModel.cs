using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Storage;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class ProviderRelayViewModel : ObservableObject
{
    private readonly AppServices _services;
    public ProviderRelayViewModel(AppServices services)
    {
        _services = services;
        var settings = services.Settings.Current.ProviderRelay;
        _enabled = settings.Enabled;
        _port = settings.Port.ToString(CultureInfo.InvariantCulture);
        _provider = services.Providers.Find(settings.ProviderId);
        services.Providers.Changed += (_, _) => OnPropertyChanged(nameof(Providers));
    }

    public IReadOnlyList<ProviderConfig> Providers => _services.Providers.Items.Where(p => p.Enabled).ToList();
    public string Url => "http://127.0.0.1:" + _services.Settings.Current.ProviderRelay.Port.ToString(CultureInfo.InvariantCulture) + "/v1";
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _port;
    [ObservableProperty] private ProviderConfig? _provider;
    [ObservableProperty] private string? _status;

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            Status = L.Get("Api_RelayBadPort");
            return;
        }
        if (Enabled && (Provider == null || !Providers.Contains(Provider)))
        {
            Status = L.Get("Api_RelayChooseProvider");
            return;
        }
        var settings = _services.Settings.Current.ProviderRelay;
        settings.Enabled = Enabled;
        settings.Port = port;
        settings.ProviderId = Provider?.Id;
        try
        {
            var error = await Task.Run(() =>
            {
                _services.Settings.Save();
                return _services.ApplyProviderRelay();
            });
            OnPropertyChanged(nameof(Url));
            Status = error ?? L.Get(Enabled ? "Api_RelayRunning" : "Api_RelayStopped");
        }
        catch (System.Security.Cryptography.CryptographicException) { Status = L.Get("Api_RelayKeyError"); }
    }

    [RelayCommand]
    private void CopyKey() => Copy(Secrets.UnprotectOrEmpty(_services.Settings.Current.ProviderRelay.KeyProtected));

    [RelayCommand]
    private void CopyUrl() => Copy(Url);

    private static void Copy(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        try { Clipboard.SetText(value); }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
