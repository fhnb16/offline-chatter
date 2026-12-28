using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Images;

public enum CertificateStage { None, Obtaining, Validating, Renewing, Dns, Port, Route, RateLimit, Failed, Ready }

public sealed class CaddyPlugin
{
    public const string Version = "2.11.9";
    private const string Url = "https://github.com/caddyserver/caddy/releases/download/v" + Version + "/caddy_" + Version + "_windows_amd64.zip";
    private const string Digest = "ad93112d335ee687100c4c9f11bced16ca590377976b7fe7883882b9e797e472";
    public CaddyPlugin(string plugins) => Folder = Path.Combine(plugins, "caddy", Version);
    public string Folder { get; }
    public string Exe => Path.Combine(Folder, "caddy.exe");

    public async Task InstallAsync(HttpService http, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var zip = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Url),
                       HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using var src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var dst = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
            }
            if (!WebpPlugin.HashMatches(zip, Digest)) throw new InvalidDataException("Caddy SHA-256 mismatch");
            using var archive = ZipFile.OpenRead(zip);
            var entry = archive.GetEntry("caddy.exe") ?? throw new InvalidDataException("Missing caddy.exe");
            ct.ThrowIfCancellationRequested();
            entry.ExtractToFile(zip + ".exe");
            if (File.Exists(Exe)) File.Replace(zip + ".exe", Exe, null);
            else File.Move(zip + ".exe", Exe);
        }
        finally
        {
            File.Delete(zip);
            File.Delete(zip + ".exe");
        }
    }

    // Never expose arbitrary stderr or ACME account fields to the UI.
    public static CertificateStage Stage(string? line)
    {
        if (string.IsNullOrEmpty(line)) return CertificateStage.None;
        var text = line!.ToLowerInvariant();
        if (text.Contains("address already in use") || text.Contains("bind:") || text.Contains("listen tcp")) return CertificateStage.Port;
        if (text.Contains("nxdomain") || text.Contains("dns problem") || text.Contains("no valid a records") || text.Contains("acme:error:dns")) return CertificateStage.Dns;
        if (text.Contains("rate limit") || text.Contains("ratelimited")) return CertificateStage.RateLimit;
        if (text.Contains("acme:error:connection") || text.Contains("timeout during connect") || text.Contains("connection refused") || text.Contains("acme:error:tls")) return CertificateStage.Route;
        if (text.Contains("certificate renewed successfully") || text.Contains("certificate obtained successfully")) return CertificateStage.Ready;
        if (text.Contains("renewing certificate")) return CertificateStage.Renewing;
        if (text.Contains("trying to solve challenge")) return CertificateStage.Validating;
        if (text.Contains("obtaining certificate")) return CertificateStage.Obtaining;
        if (text.Contains("could not get certificate") || text.Contains("challenge failed")) return CertificateStage.Failed;
        return CertificateStage.None;
    }

    public static bool ValidDomain(string name) =>
        name.Length <= 253 && Regex.IsMatch(name, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z") &&
        !new[] { ".local", ".localhost", ".internal", ".invalid", ".test", ".example", ".home.arpa" }
            .Any(s => name.EndsWith(s, StringComparison.Ordinal));

    public static string Config(string domain, int port, int backend)
    {
        if (!ValidDomain(domain) || port is < 1 or > 65535 || backend is < 1 or > 65535 || port == backend)
            throw new ArgumentException("Invalid domain or port");
        // Only external TCP 443 is needed. No admin API, HTTP redirect listener or local issuer.
        return $@"{{
    admin off
    persist_config off
    auto_https disable_redirects
    https_port {port}
}}
https://{domain}:{port} {{
    tls {{
        issuer acme {{
            disable_http_challenge
        }}
    }}
    reverse_proxy 127.0.0.1:{backend} {{
        header_up Host 127.0.0.1:{backend}
    }}
}}";
    }
}

public sealed class ImageWebHost : IDisposable
{
    private readonly AuthProxy _listener;
    private readonly bool _open;
    private readonly string? _sessionsFile;
    private readonly string _credentialId;
    private readonly ProcessJob _job = new(logSource: "ImageWeb");
    private readonly X509Certificate2? _certificate;
    private Process? _process;
    private int _disposed;
    private volatile bool _ready;
    private volatile CertificateStage _stage;
    private string? _thumbprint;
    public CertificateStage Stage => _stage;
    public DateTime? Expires { get; private set; }
    public DateTime? Renewed { get; private set; }
    public SslPolicyErrors PolicyErrors { get; private set; }
    public bool UsesCaddy => _process != null;
    public bool Running => _disposed == 0 && (_process == null || !_process.HasExited);
    public string Url { get; private set; } = string.Empty;

    public ImageWebHost(string address, int port, string thumbprint, string password, bool open,
        Func<string, HttpResponseMessage?> asset,
        Func<string, string, byte[], CancellationToken, Task<HttpResponseMessage>> handler,
        string? sessionsFile = null, string credentialId = "")
    {
        _open = open;
        _sessionsFile = sessionsFile;
        _credentialId = credentialId;
        if (!open && sessionsFile != null && string.IsNullOrEmpty(credentialId)) throw new ArgumentException(nameof(credentialId));
        if (!open && string.IsNullOrEmpty(password)) throw new ArgumentException(nameof(password));
        if (thumbprint.Length > 0)
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            _certificate = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, true)
                .OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey)
                ?? throw new InvalidOperationException("CurrentUser\\My: SSL certificate");
        }
        _listener = new AuthProxy(address, port, () => Convert.ToBase64String(Encoding.UTF8.GetBytes(password)),
            _certificate, asset, (method, path, body, ct) => _ready
                ? handler(method, path, body, ct)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), open);
    }

    public void Start(CaddyPlugin? plugin, string domain, int port)
    {
        ConfigureSessions(plugin, domain, port);
        if (_listener.Start() is { } error) throw new IOException(error);
        StartFrontend(plugin, domain, port);
    }

    private void ConfigureSessions(CaddyPlugin? plugin, string domain, int port)
    {
        _ready = plugin == null && _certificate == null;
        if (!_open)
        {
            var scope = _credentialId + "\n" + (plugin != null ? domain : _listener.ListenAddress);
            var secure = !_ready;
            _listener.Sessions = new Lazy<ImageWebSessions>(() => new ImageWebSessions(_sessionsFile, scope, port, secure));
        }
    }

    public async Task StartAsync(CaddyPlugin? plugin, string domain, int port, Action<SocketError>? waiting, CancellationToken ct)
    {
        try
        {
            ConfigureSessions(plugin, domain, port);
            await _listener.StartWebAsync(waiting, TimeSpan.FromMinutes(4), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            StartFrontend(plugin, domain, port);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void StartFrontend(CaddyPlugin? plugin, string domain, int port)
    {
        if (plugin == null)
        {
            Url = $"{(_certificate == null ? "http" : "https")}://{_listener.ListenAddress}:{port}/";
            return;
        }
        var config = CaddyPlugin.Config(domain, port, _listener.Port);
        var info = new ProcessStartInfo(plugin.Exe, "run --config - --adapter caddyfile")
        {
            WorkingDirectory = plugin.Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        _process = Process.Start(info) ?? throw new InvalidOperationException("Caddy");
        if (!_job.Attach(_process))
        {
            _process.Kill();
            throw new InvalidOperationException("Caddy process job");
        }
        _process.ErrorDataReceived += (_, e) =>
        {
            var stage = CaddyPlugin.Stage(e.Data);
            if (stage == CertificateStage.None ||
                stage == CertificateStage.Failed && _stage is CertificateStage.Dns or CertificateStage.Port or CertificateStage.Route or CertificateStage.RateLimit) return;
            _stage = stage;
        };
        _process.BeginErrorReadLine();
        _process.BeginOutputReadLine();
        using (var input = _process.StandardInput) input.Write(config);
        Url = $"https://{domain}/";
    }

    // Validate the name and chain locally even on routers without NAT loopback.
    public async Task<bool> CheckTlsAsync(int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        using var abort = timeout.Token.Register(client.Close);
        try
        {
            await client.ConnectAsync(_process == null ? _listener.ListenAddress : "127.0.0.1", port).ConfigureAwait(false);
            using var stream = new SslStream(client.GetStream(), false, (_, _, _, errors) =>
            {
                PolicyErrors = errors;
                return errors == SslPolicyErrors.None;
            });
            await stream.AuthenticateAsClientAsync(new Uri(Url).Host).ConfigureAwait(false);
            if (!stream.IsAuthenticated || stream.RemoteCertificate == null || !Running) return _ready = false;
            using var certificate = new X509Certificate2(stream.RemoteCertificate);
            Expires = certificate.NotAfter;
            if (_thumbprint != null && _thumbprint != certificate.Thumbprint) Renewed = DateTime.Now;
            _thumbprint = certificate.Thumbprint;
            if (_stage == CertificateStage.Ready) _stage = CertificateStage.None;
            return _ready = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        { return _ready = false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _listener.Dispose();
        _job.Dispose();
        _process?.Dispose();
        _certificate?.Dispose();
    }
}
