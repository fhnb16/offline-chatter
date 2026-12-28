using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Interop;

namespace OfflineChatter.Core.Net;

/// <summary>
/// Обратный прокси с проверкой ключа для серверов без собственной авторизации (sd-server).
/// Слушает публичный адрес и порт, принимает «Authorization: Bearer &lt;ключ&gt;» (или x-api-key / api-key),
/// пересылает запрос на 127.0.0.1:upstream. Каждое соединение — один запрос («Connection: close»): прокси разбирает
/// только заголовки, тело и ответ (в том числе потоковые) идут насквозь. Добавляет CORS-заголовки для браузерных клиентов.
/// </summary>
public sealed class AuthProxy : IDisposable
{
    private const int MaxHead = 64 * 1024;
    private readonly string _listen;
    private readonly int _port;
    private readonly int _upstreamPort;
    private readonly Func<string> _key;
    private readonly Func<RequestHead, byte[], CancellationToken, Task<HttpResponseMessage>>? _relay;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpListener> _listeners = new();

    public AuthProxy(string listenAddress, int port, int upstreamPort, Func<string> key)
    {
        _listen = string.IsNullOrWhiteSpace(listenAddress) ? "127.0.0.1" : listenAddress;
        _port = port;
        _upstreamPort = upstreamPort;
        _key = key;
    }

    internal AuthProxy(int port, Func<string> key, Func<RequestHead, byte[], CancellationToken, Task<HttpResponseMessage>> relay)
        : this("127.0.0.1", port, 0, key) => _relay = relay;

    public AuthProxy(string address, int port, Func<string> key,
        Func<string, string, string, byte[], CancellationToken, Task<HttpResponseMessage>> imageApi)
        : this(address, port, 0, key)
    {
        _relay = (request, body, ct) => imageApi(request.Method, request.Target,
            request.Headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value
                ?? "application/json", body, ct);
        _imageApi = true;
    }

    private readonly bool _imageApi;
    private readonly SemaphoreSlim _imageSlots = new(40);
    private readonly Func<string, HttpResponseMessage?>? _asset;
    private readonly X509Certificate2? _certificate;
    private readonly bool _openWeb;
    internal Lazy<ImageWebSessions>? Sessions { get; set; }
    private readonly SemaphoreSlim _webSlots = new(12);
    private readonly SemaphoreSlim _webUploads = new(1);

    /// <summary>Separate image web listener. Only explicitly embedded static files bypass authentication.</summary>
    public AuthProxy(string address, int port, Func<string> key, X509Certificate2? certificate,
        Func<string, HttpResponseMessage?> asset,
        Func<string, string, byte[], CancellationToken, Task<HttpResponseMessage>> api, bool openWeb = false)
        : this(address, port, 0, key)
    {
        if (certificate == null && !AllowsWebHttp(IPAddress.Parse(_listen)))
            throw new ArgumentException("HTTP requires a local address", nameof(address));
        _certificate = certificate;
        _asset = asset;
        _openWeb = openWeb;
        _relay = (request, body, ct) => api(request.Method, request.Target, body, ct);
    }

    public static bool AllowsWebHttp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
               b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
    }

    public int Port => _port;
    public int UpstreamPort => _upstreamPort;
    public string ListenAddress => _listen;
    public bool IsRunning { get { lock (_listeners) return _listeners.Count > 0; } }

    /// <summary>Начать слушать. Ошибка (порт занят, адрес не найден) — текстом.</summary>
    public string? Start()
    {
        var error = TryBind();
        if (error == null) return null;
        Dispose();
        Log.Warn("Net", "Auth proxy not started", error);
        return error.Message;
    }

    // A previous connection may outlive the process, and the saved LAN adapter may still be starting.
    // Always retry the exact endpoint. SO_REUSEADDR can steal a live listener on Windows.
    internal async Task StartWebAsync(Action<SocketError>? waiting, TimeSpan timeout, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var delay = 200;
        SocketError? last = null;
        while (true)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            var error = TryBind();
            if (error == null) return;
            if (error is not SocketException socket || elapsed.Elapsed >= timeout ||
                socket.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable))
            {
                Log.Warn("ImageWeb", $"Cannot bind {_listen}:{_port}", error);
                throw new IOException(error.Message, error);
            }
            if (last != socket.SocketErrorCode)
            {
                last = socket.SocketErrorCode;
                Log.Info("ImageWeb", $"Waiting for {_listen}:{_port} ({last})");
                waiting?.Invoke(socket.SocketErrorCode);
            }
            await Task.Delay(delay, lifetime.Token).ConfigureAwait(false);
            delay = Math.Min(3000, delay * 2);
        }
    }

    private Exception? TryBind()
    {
        lock (_listeners)
        {
            _cts.Token.ThrowIfCancellationRequested();
            if (_listeners.Count > 0) return null;
            return BindListeners();
        }
    }

    private Exception? BindListeners()
    {
        TcpListener? main = null;
        try
        {
            var ip = IPAddress.Parse(_listen);
            main = new TcpListener(ip, _port);
            NativeMethods.PreventInheritance(main.Server);
            main.Start();
            _listeners.Add(main);
            // На петле — ещё и [::1]: «localhost» в Windows сначала разрешается в IPv6
            if (IPAddress.IsLoopback(ip) && Socket.OSSupportsIPv6)
            {
                TcpListener? v6 = null;
                try
                {
                    v6 = new TcpListener(IPAddress.IPv6Loopback, _port);
                    NativeMethods.PreventInheritance(v6.Server);
                    v6.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                    v6.Start();
                    _listeners.Add(v6);
                }
                catch (SocketException) { v6?.Stop(); }
            }
            foreach (var l in _listeners) _ = Task.Run(() => AcceptLoopAsync(l));
            Log.Info("Net", "Auth proxy started", new { listen = _listen, port = _port, upstream = _upstreamPort });
            return null;
        }
        catch (Exception ex) when (ex is SocketException or FormatException)
        {
            main?.Stop();
            _listeners.Clear();
            return ex;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException) { return; }
            try { NativeMethods.PreventInheritance(client.Client); }
            catch (SocketException) { client.Dispose(); continue; }
            var slots = _imageApi ? _imageSlots : _asset != null ? _webSlots : null;
            if (slots != null && !slots.Wait(0)) { client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(client).ConfigureAwait(false); }
                finally { slots?.Release(); }
            });
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                if (_asset != null && _certificate == null &&
                    (client.Client.RemoteEndPoint is not IPEndPoint remote || !AllowsWebHttp(remote.Address))) return;
                client.NoDelay = true;
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                if (_asset != null) lifetime.CancelAfter(TimeSpan.FromSeconds(60));
                using var abort = lifetime.Token.Register(client.Close);
                using var tls = _certificate == null ? null : new SslStream(client.GetStream());
                if (tls != null)
                    await tls.AuthenticateAsServerAsync(_certificate!, false, SslProtocols.Tls12, false).ConfigureAwait(false);
                Stream cs = (Stream?)tls ?? client.GetStream();
                var (head, rest) = await ReadHeadAsync(cs, _cts.Token).ConfigureAwait(false);
                if (head == null) return;
                var req = ParseHead(head);
                if (req == null)
                {
                    await WriteSimpleAsync(cs, 400, "Bad Request", "{\"error\":{\"message\":\"Bad request\"}}").ConfigureAwait(false);
                    return;
                }
                if (_asset != null && !HasLocalHost(req))
                {
                    await WriteSimpleAsync(cs, 400, "Bad Request", null).ConfigureAwait(false);
                    return;
                }
                if (_asset != null && req.Method == "GET")
                {
                    using var file = _asset(req.Target);
                    if (file != null)
                    {
                        await WriteRelayAsync(cs, req, file).ConfigureAwait(false);
                        return;
                    }
                }
                if (_asset == null && req.Method == "OPTIONS")
                {
                    await WriteSimpleAsync(cs, 204, "No Content", null).ConfigureAwait(false);
                    return;
                }
                // An explicit custom header requires a preflight for cross-origin browser requests.
                if (_asset != null && !req.Headers.Any(h => h.Key.Equals("X-Image-Web", StringComparison.OrdinalIgnoreCase) && h.Value == "1"))
                {
                    await WriteSimpleAsync(cs, 403, "Forbidden", null).ConfigureAwait(false);
                    return;
                }
                // Load saved tickets only after binding. The previous host can still revoke them while we wait.
                var sessions = Sessions?.Value;
                var login = sessions != null && req.Method == "POST" && req.Target == "/api/session";
                var logout = sessions != null && req.Method == "POST" && req.Target == "/api/logout";
                if (!_openWeb && !logout && (login || sessions?.Accepts(req, DateTime.UtcNow) != true) && !IsAuthorized(req.Headers, _key()))
                {
                    if (_asset != null) await Task.Delay(750, lifetime.Token).ConfigureAwait(false);
                    await WriteSimpleAsync(cs, 401, "Unauthorized",
                        "{\"error\":{\"message\":\"Invalid API key\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}").ConfigureAwait(false);
                    return;
                }

                if (login || logout)
                {
                    var remember = req.Headers.Any(h => h.Key.Equals("X-Image-Remember", StringComparison.OrdinalIgnoreCase) && h.Value == "1");
                    string cookie;
                    try { cookie = sessions!.Change(req, login, remember, DateTime.UtcNow); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warn("ImageWeb", "Cannot save browser sessions", ex);
                        await WriteSimpleAsync(cs, 503, "Service Unavailable", null).ConfigureAwait(false);
                        return;
                    }
                    await WriteSimpleAsync(cs, 204, "No Content", null, cookie).ConfigureAwait(false);
                    return;
                }
                if (_relay != null)
                {
                    var upload = _asset != null && req.Method == "POST" && req.Target == "/api/jobs";
                    if (upload && !_webUploads.Wait(0))
                    {
                        await WriteSimpleAsync(cs, 429, "Too Many Requests", null).ConfigureAwait(false);
                        return;
                    }
                    try { await HandleRelayAsync(cs, req, rest).ConfigureAwait(false); }
                    finally { if (upload) _webUploads.Release(); }
                    return;
                }

                using var upstream = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await upstream.ConnectAsync(IPAddress.Loopback, _upstreamPort).ConfigureAwait(false);
                var us = upstream.GetStream();
                var outHead = Encoding.ASCII.GetBytes(RewriteRequest(req, _upstreamPort));
                await us.WriteAsync(outHead, 0, outHead.Length, _cts.Token).ConfigureAwait(false);
                if (rest.Length > 0) await us.WriteAsync(rest, 0, rest.Length, _cts.Token).ConfigureAwait(false);

                var toServer = CopyAsync(cs, us);
                var toClient = CopyResponseAsync(us, cs);
                if (await Task.WhenAny(toServer, toClient).ConfigureAwait(false) == toServer)
                {
                    try { upstream.Client.Shutdown(SocketShutdown.Send); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                    await toClient.ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is AuthenticationException or SocketException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                // клиент отключился или сервер перезапускается
            }
        }
    }

    private bool HasLocalHost(RequestHead req)
    {
        var hosts = req.Headers.Where(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).ToList();
        if (hosts.Count != 1) return false;
        var host = hosts[0].Value;
        var port = ":" + _port.ToString(CultureInfo.InvariantCulture);
        if (host.EndsWith(port, StringComparison.Ordinal)) host = host.Substring(0, host.Length - port.Length);
        return host == _listen || (IPAddress.IsLoopback(IPAddress.Parse(_listen)) &&
            (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "[::1]"));
    }

    private long _relayBytes;

    private async Task HandleRelayAsync(Stream client, RequestHead request, byte[] rest)
    {
        var maxBody = _asset == null || request.Method == "POST" && request.Target == "/api/jobs"
            ? 32 * 1024 * 1024 : 1024;
        var lengths = request.Headers.Where(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).ToArray();
        var length = 0;
        if (lengths.Length > 1 || (lengths.Length == 1 && !int.TryParse(lengths[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out length)) ||
            length < 0 || length > maxBody || rest.Length > length ||
            request.Headers.Any(h => h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)))
        {
            await WriteSimpleAsync(client, 400, "Bad Request", "{\"error\":{\"message\":\"Invalid or unsupported request length\"}}").ConfigureAwait(false);
            return;
        }
        var reserved = Interlocked.Add(ref _relayBytes, length);
        try
        {
            if (length > 0 && reserved > 192L * 1024 * 1024)
            {
                await WriteSimpleAsync(client, 429, "Too Many Requests", "{\"error\":{\"message\":\"Upload budget exhausted\"}}").ConfigureAwait(false);
                return;
            }
            await RelayBodyAsync(client, request, rest, length).ConfigureAwait(false);
        }
        finally { Interlocked.Add(ref _relayBytes, -length); }
    }

    private async Task RelayBodyAsync(Stream client, RequestHead request, byte[] rest, int length)
    {
        if (_imageApi && request.Headers.Any(h => h.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase) && h.Value == "100-continue"))
        {
            var proceed = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await client.WriteAsync(proceed, 0, proceed.Length, _cts.Token).ConfigureAwait(false);
        }
        var body = new byte[length];
        rest.CopyTo(body, 0);
        using (var upload = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            upload.CancelAfter(TimeSpan.FromSeconds(30));
            for (var offset = rest.Length; offset < length;)
            {
                var read = await client.ReadAsync(body, offset, length - offset, upload.Token).ConfigureAwait(false);
                if (read == 0) return;
                offset += read;
            }
        }
        using var response = await _relay!(request, body, _cts.Token).ConfigureAwait(false);
        await WriteRelayAsync(client, request, response).ConfigureAwait(false);
    }

    private async Task WriteRelayAsync(Stream client, RequestHead request, HttpResponseMessage response)
    {
        var mime = response.Content?.Headers.ContentType?.ToString() ?? "application/json";
        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        var contentLength = response.Content == null ? 0 : response.Content.Headers.ContentLength;
        var chunked = contentLength == null && request.Version == "HTTP/1.1";
        var framing = contentLength is { } size ? $"Content-Length: {size}\r\n"
            : chunked ? "Transfer-Encoding: chunked\r\n" : string.Empty;
        var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " Response\r\nContent-Type: " + mime +
            "\r\n" + framing + (_asset == null ? CorsHeaders : WebHeaders) + "Connection: close\r\n\r\n");
        await client.WriteAsync(header, 0, header.Length, _cts.Token).ConfigureAwait(false);
        if (response.Content == null) return;
        using var content = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var close = _cts.Token.Register(() => { try { content.Dispose(); } catch (IOException) { } });
        if (!chunked)
        {
            await CopyAsync(content, client).ConfigureAwait(false);
            return;
        }
        var buffer = new byte[32 * 1024];
        var crlf = Encoding.ASCII.GetBytes("\r\n");
        int count;
        while ((count = await content.ReadAsync(buffer, 0, buffer.Length, _cts.Token).ConfigureAwait(false)) > 0)
        {
            var chunk = Encoding.ASCII.GetBytes(count.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
            await client.WriteAsync(chunk, 0, chunk.Length, _cts.Token).ConfigureAwait(false);
            await client.WriteAsync(buffer, 0, count, _cts.Token).ConfigureAwait(false);
            await client.WriteAsync(crlf, 0, crlf.Length, _cts.Token).ConfigureAwait(false);
        }
        var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
        await client.WriteAsync(end, 0, end.Length, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>Ответ сервера: в заголовки добавляется CORS, остальное — как есть.</summary>
    private async Task CopyResponseAsync(Stream from, Stream to)
    {
        try
        {
            var (head, rest) = await ReadHeadAsync(from, _cts.Token).ConfigureAwait(false);
            if (head == null) return;
            var bytes = Encoding.ASCII.GetBytes(AddCors(head));
            await to.WriteAsync(bytes, 0, bytes.Length, _cts.Token).ConfigureAwait(false);
            if (rest.Length > 0) await to.WriteAsync(rest, 0, rest.Length, _cts.Token).ConfigureAwait(false);
            await CopyAsync(from, to).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    private async Task CopyAsync(Stream from, Stream to)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, 0, buffer.Length, _cts.Token).ConfigureAwait(false)) > 0)
            {
                await to.WriteAsync(buffer, 0, n, _cts.Token).ConfigureAwait(false);
                await to.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    /// <summary>Чтение до пустой строки; возвращает заголовки и уже прочитанную часть тела.</summary>
    internal static async Task<(string? head, byte[] rest)> ReadHeadAsync(Stream s, CancellationToken ct)
    {
        var buf = new byte[8192];
        var ms = new MemoryStream();
        while (ms.Length < MaxHead)
        {
            var n = await s.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n <= 0) return (null, Array.Empty<byte>());
            ms.Write(buf, 0, n);
            var data = ms.GetBuffer();
            var len = (int)ms.Length;
            for (var i = Math.Max(0, len - n - 3); i + 3 < len; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    var head = Encoding.ASCII.GetString(data, 0, i + 4);
                    var rest = new byte[len - i - 4];
                    Array.Copy(data, i + 4, rest, 0, rest.Length);
                    return (head, rest);
                }
            }
        }
        return (null, Array.Empty<byte>());
    }

    internal sealed record RequestHead(string Method, string Target, string Version, List<KeyValuePair<string, string>> Headers);

    internal static RequestHead? ParseHead(string head)
    {
        var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/", StringComparison.Ordinal)) return null;
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var l in lines.Skip(1))
        {
            if (l.Length == 0) break;
            var colon = l.IndexOf(':');
            if (colon <= 0) return null;
            headers.Add(new KeyValuePair<string, string>(l.Substring(0, colon).Trim(), l.Substring(colon + 1).Trim()));
        }
        return new RequestHead(first[0].ToUpperInvariant(), first[1], first[2], headers);
    }

    /// <summary>Ключ: Bearer в Authorization, либо x-api-key / api-key. Сравнение без утечки по времени.</summary>
    internal static bool IsAuthorized(IEnumerable<KeyValuePair<string, string>> headers, string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        foreach (var h in headers)
        {
            string? candidate = null;
            if (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && h.Value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                candidate = h.Value.Substring(7).Trim();
            else if (h.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("api-key", StringComparison.OrdinalIgnoreCase))
                candidate = h.Value.Trim();
            if (candidate != null && FixedTimeEquals(candidate, key)) return true;
        }
        return false;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        var diff = x.Length ^ y.Length;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
            diff |= (i < x.Length ? x[i] : 0) ^ (i < y.Length ? y[i] : 0);
        return diff == 0;
    }

    /// <summary>Заголовки для сервера: без ключа и keep-alive, Host — на петлю, «Connection: close».</summary>
    internal static string RewriteRequest(RequestHead r, int upstreamPort)
    {
        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Connection", "Keep-Alive", "Proxy-Connection", "Authorization", "x-api-key", "api-key", "Cookie", "Host" };
        var sb = new StringBuilder();
        sb.Append(r.Method).Append(' ').Append(r.Target).Append(' ').Append(r.Version).Append("\r\n");
        sb.Append("Host: 127.0.0.1:").Append(upstreamPort).Append("\r\n");
        foreach (var h in r.Headers.Where(h => !drop.Contains(h.Key)))
            sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return sb.ToString();
    }

    private const string WebHeaders =
        "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
        "Content-Security-Policy: default-src 'self'; img-src 'self' blob: data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n";

    private const string CorsHeaders =
        "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Authorization, Content-Type, x-api-key, api-key\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\n";

    internal static string AddCors(string responseHead)
    {
        var end = responseHead.IndexOf("\r\n", StringComparison.Ordinal);
        if (end < 0 || responseHead.IndexOf("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase) >= 0) return responseHead;
        return responseHead.Substring(0, end + 2) + CorsHeaders + responseHead.Substring(end + 2);
    }

    private async Task WriteSimpleAsync(Stream s, int code, string reason, string? json, string? cookie = null)
    {
        var body = json == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
        var head = $"HTTP/1.1 {code} {reason}\r\n" + (_asset == null ? CorsHeaders : WebHeaders) +
                   (cookie != null ? "Set-Cookie: " + cookie + "\r\n" : string.Empty) +
                   (json != null ? "Content-Type: application/json\r\n" : string.Empty) +
                   $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        var h = Encoding.ASCII.GetBytes(head);
        await s.WriteAsync(h, 0, h.Length).ConfigureAwait(false);
        if (body.Length > 0) await s.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        await s.FlushAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_listeners)
        {
            foreach (var l in _listeners)
            {
                try { l.Stop(); } catch (SocketException) { }
            }
            _listeners.Clear();
        }
    }
}
