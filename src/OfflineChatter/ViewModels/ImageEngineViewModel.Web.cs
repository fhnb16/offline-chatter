using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using OfflineChatter.Localization;
using OfflineChatter.Theming;

namespace OfflineChatter.ViewModels;

public sealed partial class ImageEngineViewModel
{
    [ObservableProperty] private string _webPort = "";
    [ObservableProperty] private string _webDomain = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowWebHttpWarning))] private string _webCertificate = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowWebHttpWarning))] private ListenOption _webAddress = null!;
    public bool ShowWebHttpWarning => WebAddress?.Address != EngineSettings.Loopback && string.IsNullOrWhiteSpace(WebCertificate);
    [ObservableProperty] private bool _webOpen;
    [ObservableProperty] private bool _webCaddy;
    [ObservableProperty] private string? _webMessage;
    [ObservableProperty] private string? _webUrl;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStopWeb))] private bool _webEditable = true;
    public bool CanStopWeb => !WebEditable || _i.WebEnabled;
    private CancellationTokenSource? _webOperation;
    private bool _passwordError;
    public bool SupportsCaddy => OsInfo.IsWin10OrNewer && Environment.Is64BitOperatingSystem;
    public IReadOnlyList<ListenOption> WebAddresses { get; }
    public string PasswordHint => L.Get(string.IsNullOrEmpty(_i.WebPasswordProtected) ? "ImgWeb_NewPassword" : "ImgWeb_SavedPassword");
    private CaddyPlugin Caddy => new(_s.Paths.Plugins);
    [ObservableProperty] private bool _caddyInstalled;
    [ObservableProperty] private string? _caddyStatus;
    public string CaddyHint => L.F("Plugin_CaddyHint", CaddyPlugin.Version);
    internal async Task CheckCaddyAsync() => CaddyInstalled = await Task.Run(() => File.Exists(Caddy.Exe));

    [RelayCommand]
    private async Task RemoveCaddyAsync()
    {
        if (DownloadCaddyCommand.IsRunning || WebCaddy && (!WebEditable || _i.WebEnabled))
        {
            CaddyStatus = L.Get("Plugin_CaddyBusy");
            return;
        }
        CaddyStatus = null;
        try
        {
            await Task.Run(() => File.Delete(Caddy.Exe));
            CaddyInstalled = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { CaddyStatus = L.F("Data_Failed", ex.Message); }
    }

    partial void OnWebAddressChanged(ListenOption value) => SaveWebChoices();
    partial void OnWebOpenChanged(bool value) => SaveWebChoices();
    partial void OnWebCaddyChanged(bool value) => SaveWebChoices();

    private void SaveWebChoices()
    {
        if (!WebEditable || WebAddress == null) return;
        // After a failed automatic start, never expose a changed address or access mode without a new start.
        _i.WebEnabled = false;
        _i.WebListenAddress = WebAddress.Address;
        _i.WebOpen = WebOpen;
        _i.WebCaddy = WebCaddy;
        OnPropertyChanged(nameof(CanStopWeb));
        _ = Task.Run(_s.Settings.Save);
    }

    // PasswordBox has no bindable Password property.
    public void SetWebPassword(string password)
    {
        if (password.Length == 0) return;
        try { _i.WebPasswordProtected = Secrets.Protect(password); }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            WebMessage = ex.Message;
            _passwordError = true;
            return;
        }
        _passwordError = false;
        OnPropertyChanged(nameof(PasswordHint));
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task DownloadCaddyAsync(CancellationToken ct)
    {
        if (!SupportsCaddy || RemoveCaddyCommand.IsRunning || WebCaddy && !WebEditable)
        {
            CaddyStatus = L.Get("Plugin_CaddyBusy");
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            CaddyStatus = L.Get("ImgWeb_Downloading");
            await Task.Run(() => Caddy.InstallAsync(_s.Http, cts.Token), cts.Token);
            CaddyInstalled = true;
            CaddyStatus = L.Get("ImgWeb_Installed");
        }
        catch (OperationCanceledException) { CaddyStatus = L.Get("Img_Canceled"); }
        catch (Exception ex) { CaddyStatus = ex.GetBaseException().Message; }
    }

    [RelayCommand]
    private void StopWeb()
    {
        _webOperation?.Cancel();
        _s.ImageWeb?.Dispose();
        _s.ImageWeb = null;
        WebUrl = null;
        WebMessage = null;
        WebEditable = _webOperation == null;
        if (_i.WebEnabled)
        {
            _i.WebEnabled = false;
            OnPropertyChanged(nameof(CanStopWeb));
            _ = Task.Run(_s.Settings.Save);
        }
    }

    private static string ConnectionStatus(ImageWebHost host, int port, bool ready)
    {
        if (host.Stage == CertificateStage.Port) return L.F("Api_PortBusy", port);
        if (!ready && host.PolicyErrors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch)) return L.Get("ImgWeb_Name");
        if (!ready && host.PolicyErrors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors)) return L.Get("ImgWeb_Chain");
        var text = ready && host.Expires is { } expiry ? L.F("ImgWeb_Expiry", expiry.ToString("g")) : "";
        if (host.Renewed is { } renewed) text += " " + L.F("ImgWeb_Renewed", renewed.ToString("g"));
        if (host.Stage is not (CertificateStage.None or CertificateStage.Ready))
            text += " " + L.Get("Enum_CertificateStage_" + host.Stage);
        return string.IsNullOrWhiteSpace(text) && !ready ? L.Get(host.UsesCaddy ? "ImgWeb_Wait" : "ImgWeb_CertHint") : text.Trim();
    }

    [RelayCommand]
    private async Task StartWebAsync()
    {
        if (_webOperation != null || _s.ShuttingDown) return;
        if (WebCaddy && (DownloadCaddyCommand.IsRunning || RemoveCaddyCommand.IsRunning))
        { WebMessage = L.Get("Plugin_Installing"); return; }
        var domain = WebDomain.Trim().ToLowerInvariant();
        var savedThumb = WebCertificate.Trim();
        var thumb = WebCaddy ? "" : savedThumb;
        var address = WebCaddy ? EngineSettings.Loopback : WebAddress.Address;
        var open = WebOpen;
        var credential = _i.WebPasswordProtected;
        var password = open ? "" : Secrets.UnprotectOrEmpty(credential);
        if (!int.TryParse(WebPort, out var port) || port is < 1 or > 65535)
        { WebMessage = L.Get("Api_RelayBadPort"); return; }
        if (!open && (_passwordError || string.IsNullOrWhiteSpace(password)))
        { WebMessage = L.Get("ImgWeb_NewPassword"); return; }
        if (WebCaddy && (!SupportsCaddy || !CaddyPlugin.ValidDomain(domain) || _s.Settings.Current.Network.OfflineMode))
        { WebMessage = L.Get("ImgWeb_DomainHint"); return; }
        if (thumb.Length == 0 && (!System.Net.IPAddress.TryParse(address, out var ip) || !AuthProxy.AllowsWebHttp(ip)))
        { WebMessage = L.Get("ImgWeb_LocalOnly"); return; }

        WebEditable = false;
        WebMessage = L.Get("ImgWeb_Starting");
        using var cts = _webOperation = CancellationTokenSource.CreateLinkedTokenSource(_s.WebLifetime);
        var ct = cts.Token;
        ImageWebHost? host = null;
        CancellationTokenRegistration pending = default;
        try
        {
            var plugin = WebCaddy ? Caddy : null;
            var images = _main.Images;
            IProgress<System.Net.Sockets.SocketError> waiting = new Progress<System.Net.Sockets.SocketError>(error =>
            {
                if (_webOperation != cts || ct.IsCancellationRequested || WebUrl != null) return;
                WebMessage = error == System.Net.Sockets.SocketError.AddressNotAvailable
                    ? L.F("ImgWeb_WaitAddress", address) : L.F("ImgWeb_WaitPort", port);
            });
            await Task.Run(async () =>
            {
                if (plugin != null && !File.Exists(plugin.Exe)) throw new FileNotFoundException(L.Get("ImgWeb_Download"));
                ct.ThrowIfCancellationRequested();
                host = new ImageWebHost(address, plugin == null ? port : EngineProcess.FreePort(),
                    thumb, password, open, ImagesViewModel.WebAsset, images.HandleWebAsync, _s.Paths.ImageWebSessionsFile, credential);
                await host.StartAsync(plugin, domain, port, waiting.Report, ct);
                // Shutdown may stop the dispatcher before ownership reaches AppServices.
                pending = ct.Register(host.Dispose);
            }, ct);
            ct.ThrowIfCancellationRequested();
            _s.ImageWeb = host;
            images.EnsureWebGallery();
            var checks = 0;
            while (host!.Running)
            {
                if (plugin != null && _s.Settings.Current.Network.OfflineMode) break;
                if (WebUrl == null || checks % 30 == 0)
                {
                    var ok = !host.Url.StartsWith("https", StringComparison.Ordinal) || await host.CheckTlsAsync(port, ct);
                    ct.ThrowIfCancellationRequested();
                    var note = ConnectionStatus(host, port, ok);
                    WebMessage = ok ? (L.Get(open ? "ImgWeb_OpenHint" : "ImgWeb_Private") + " " + note).Trim() : note;
                    if (!ok && plugin == null) return;
                    if (checks == 0 && (!_i.WebEnabled || _i.WebPort != port || _i.WebDomain != domain || _i.WebCertificate != savedThumb))
                    {
                        _i.WebPort = port;
                        _i.WebDomain = domain;
                        _i.WebCertificate = savedThumb;
                        _i.WebEnabled = true;
                        await Task.Run(_s.Settings.Save);
                        ct.ThrowIfCancellationRequested();
                    }
                    WebUrl = ok ? host.Url : null;
                }
                checks++;
                await Task.Delay(3000, ct);
            }
            WebMessage = host.Stage == CertificateStage.None ? L.Get("ImgWeb_Stopped") : ConnectionStatus(host, port, false);
        }
        catch (OperationCanceledException) { WebMessage = null; }
        catch (IOException ex) { WebMessage = L.F("ImgWeb_Bind", port, ex.Message); }
        catch (Exception ex) { WebMessage = ex.GetBaseException().Message; }
        finally
        {
            pending.Dispose();
            host?.Dispose();
            _webOperation = null;
            _s.ImageWeb = null;
            WebUrl = null;
            WebEditable = true;
        }
    }
}
