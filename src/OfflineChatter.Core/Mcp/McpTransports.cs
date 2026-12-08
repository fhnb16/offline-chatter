using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Mcp;

/// <summary>Транспорт JSON-RPC сообщений MCP.</summary>
public interface IMcpTransport : IDisposable
{
    Task StartAsync(CancellationToken ct);
    Task SendAsync(JObject message, CancellationToken ct);
    event EventHandler<JObject>? MessageReceived;
    event EventHandler<string>? Closed;
}

/// <summary>stdio: процесс сервера, сообщения — JSON по строке в stdin/stdout, stderr — в журнал.</summary>
public sealed class StdioTransport : IMcpTransport
{
    private readonly McpServerConfig _cfg;
    private readonly object _lifetime = new();
    private Process? _p;
    private ProcessJob? _job;
    private bool _disposed;
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>Сколько сервер получает на выход после закрытия stdin, прежде чем его убьют вместе с потомками.</summary>
    internal TimeSpan GracePeriod { get; set; } = TimeSpan.FromMilliseconds(1500);

    public StdioTransport(McpServerConfig cfg) => _cfg = cfg;
    internal string? WorkingDirectory => _cfg.Cwd;
    internal int? ProcessId
    {
        get
        {
            lock (_lifetime) return _p?.Id;
        }
    }

    public event EventHandler<JObject>? MessageReceived;
    public event EventHandler<string>? Closed;

    public Task StartAsync(CancellationToken ct) => Task.Run(() =>
    {
        var psi = CreateStartInfo(_cfg);
        lock (_lifetime)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) throw new ObjectDisposedException(nameof(StdioTransport));

            var process = new Process { StartInfo = psi };
            _p = process;
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    var reason = "stdout closed";
                    try { if (process.HasExited) reason = $"process exited with code {process.ExitCode}"; }
                    catch (InvalidOperationException) { }
                    Closed?.Invoke(this, reason);
                    return;
                }
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                JObject message;
                try { message = JObject.Parse(e.Data); }
                catch (JsonException)
                {
                    // Сервер печатает в stdout обычные логи: пропускаем строку, читатель не должен падать
                    Log.Debug("MCP", $"[{_cfg.Name}] non-JSON stdout line skipped ({e.Data.Length} chars)");
                    return;
                }
                try { MessageReceived?.Invoke(this, message); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Исключение в обработчике на потоке чтения процесса иначе завершило бы программу
                    Log.Warn("MCP", $"[{_cfg.Name}] message handler failed", ex);
                }
            };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log.Debug("MCP", $"[{_cfg.Name}] {e.Data}"); };
            process.Start();
            // Job: сервер и его потомки (npx → node) умирают вместе с программой. Без Job (вложенные Job на Win7) —
            // запасной taskkill /T при остановке.
            var job = new ProcessJob(null, "MCP");
            job.Attach(process);
            _job = job;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
    }, ct);

    internal static ProcessStartInfo CreateStartInfo(McpServerConfig cfg)
    {
        var command = cfg.Command?.Trim();
        if (string.IsNullOrEmpty(command)) throw new InvalidOperationException("MCP command is empty");
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = string.IsNullOrWhiteSpace(cfg.Cwd) ? AppDomain.CurrentDomain.BaseDirectory : cfg.Cwd!,
        };
        if (!Path.IsPathRooted(psi.WorkingDirectory) || !Directory.Exists(psi.WorkingDirectory))
            throw new DirectoryNotFoundException("MCP working directory must be an existing absolute path: " + psi.WorkingDirectory);
        if (cfg.Env != null)
            foreach (var kv in cfg.Env) psi.EnvironmentVariables[kv.Key] = kv.Value;

        var executable = FindCommand(command!, psi.WorkingDirectory, psi.EnvironmentVariables["PATH"]);
        var args = cfg.Args ?? new List<string>();
        if (Path.GetExtension(executable).ToLowerInvariant() is ".cmd" or ".bat")
        {
            var words = new[] { executable }.Concat(args);
            if (words.Any(word => word.IndexOfAny(new[] { '"', '%', '\r', '\n', '\0' }) >= 0))
                throw new ArgumentException("Batch commands do not support quotes, percent signs or line breaks inside arguments; use the executable directly");
            // cmd /s removes the outer quotes. Quote each word to protect shell metacharacters.
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = "/d /v:off /s /c \"" + string.Join(" ", words.Select(word => "\"" + word + "\"")) + "\"";
        }
        else
        {
            psi.FileName = executable;
            psi.Arguments = Engine.ServerLaunchOptions.JoinCommandLine(args);
        }
        return psi;
    }

    private static string FindCommand(string command, string cwd, string? path)
    {
        var hasDirectory = command.IndexOfAny(new[] { '\\', '/', ':' }) >= 0;
        var dirs = hasDirectory ? new[] { cwd } : (path ?? string.Empty).Split(';');
        var extensions = Path.HasExtension(command) ? new[] { "" } : new[] { ".exe", ".com", ".cmd", ".bat", "" };
        foreach (var dir in dirs)
        {
            var root = dir.Trim().Trim('"');
            if (!Path.IsPathRooted(root)) continue;
            foreach (var extension in extensions)
            {
                var file = Path.Combine(root, command + extension);
                if (File.Exists(file)) return Path.GetFullPath(file);
            }
        }
        throw new FileNotFoundException("MCP command not found. Add it to PATH or specify its full path: " + command);
    }

    public async Task SendAsync(JObject message, CancellationToken ct)
    {
        var line = message.ToString(Formatting.None);
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var process = _p ?? throw new IOException("MCP server process is not running");
            // UTF-8 без BOM: пишем байты напрямую (StandardInput по умолчанию в кодировке консоли)
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            var pipe = process.StandardInput.BaseStream;
            await pipe.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public void Dispose()
    {
        Process? process;
        ProcessJob? job;
        lock (_lifetime)
        {
            _disposed = true;
            process = _p;
            _p = null;
            job = _job;
            _job = null;
        }
        if (process == null)
        {
            job?.Dispose();
            return;
        }
        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    var pid = process.Id;
                    // По спецификации MCP stdio: закрыть stdin и дать серверу время выйти самому
                    try { process.StandardInput.BaseStream.Close(); }
                    finally
                    {
                        // Без Job остаётся только taskkill /T
                        if (!process.WaitForExit((int)GracePeriod.TotalMilliseconds) && job is not { IsAssigned: true }) KillTree(pid);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            finally
            {
                // Закрытие Job убивает сервер, если он не вышел, и потомков, пережившие его (npx → node)
                job?.Dispose();
            }
        }
    }

    private static void KillTree(int pid)
    {
        try
        {
            using var kill = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), $"/T /F /PID {pid}")
                { CreateNoWindow = true, UseShellExecute = false });
            kill?.WaitForExit(3000);
        }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

/// <summary>
/// Streamable HTTP (MCP 2025-03+): каждое сообщение — POST; ответ — JSON или SSE-поток сообщений.
/// Mcp-Session-Id из ответа на initialize передаётся во всех следующих запросах.
/// </summary>
public sealed class StreamableHttpTransport : IMcpTransport
{
    private readonly McpServerConfig _cfg;
    private readonly HttpService _http;
    private string? _session;

    public StreamableHttpTransport(McpServerConfig cfg, HttpService http)
    {
        _cfg = cfg;
        _http = http;
    }

    public event EventHandler<JObject>? MessageReceived;
#pragma warning disable CS0067 // у HTTP нет постоянного соединения — событие закрытия не используется
    public event EventHandler<string>? Closed;
#pragma warning restore CS0067

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task SendAsync(JObject message, CancellationToken ct)
    {
        var body = message.ToString(Formatting.None);
        using var resp = await _http.SendAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Post, _cfg.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (_session != null) r.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
            r.Headers.TryAddWithoutValidation("MCP-Protocol-Version", McpClient.ProtocolVersion);
            if (_cfg.Headers != null) foreach (var h in _cfg.Headers) r.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return r;
        }, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var ids)) foreach (var id in ids) _session = id;
        if ((int)resp.StatusCode == 202) return; // уведомление принято
        if (!resp.IsSuccessStatusCode)
            throw new HttpStatusException(resp.StatusCode, _cfg.Url ?? "", await resp.Content.ReadAsStringAsync().ConfigureAwait(false));

        var type = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (type.Contains("event-stream"))
        {
            using var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var sse = new SseReader(s);
            while (await sse.ReadAsync(ct).ConfigureAwait(false) is { } ev)
                Dispatch(ev.Data);
        }
        else
        {
            Dispatch(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }

    private void Dispatch(string json)
    {
        foreach (var m in ParseMessages(json, _cfg.Name)) MessageReceived?.Invoke(this, m);
    }

    /// <summary>JSON-RPC сообщение или пакет из ответа. Не JSON (страница ошибки прокси, мусор) — в журнал и пропуск.</summary>
    internal static IReadOnlyList<JObject> ParseMessages(string json, string? serverName)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<JObject>();
        JToken token;
        try { token = JToken.Parse(json); }
        catch (JsonException)
        {
            Log.Debug("MCP", $"[{serverName}] non-JSON response skipped ({json.Length} chars)");
            return Array.Empty<JObject>();
        }
        if (token is JArray batch) return batch.OfType<JObject>().ToList();
        return token is JObject o ? new[] { o } : Array.Empty<JObject>();
    }

    public void Dispose() { }
}

/// <summary>Старый HTTP+SSE (MCP 2024-11): GET открывает поток, первое событие endpoint — адрес для POST.</summary>
public sealed class LegacySseTransport : IMcpTransport
{
    private readonly McpServerConfig _cfg;
    private readonly HttpService _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<string> _endpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LegacySseTransport(McpServerConfig cfg, HttpService http)
    {
        _cfg = cfg;
        _http = http;
    }

    public event EventHandler<JObject>? MessageReceived;
    public event EventHandler<string>? Closed;

    public async Task StartAsync(CancellationToken ct)
    {
        _ = Task.Run(() => ListenAsync(_cts.Token));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        using (linked.Token.Register(() => _endpoint.TrySetCanceled()))
            await _endpoint.Task.ConfigureAwait(false);
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.SendAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Get, _cfg.Url);
                r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (_cfg.Headers != null) foreach (var h in _cfg.Headers) r.Headers.TryAddWithoutValidation(h.Key, h.Value);
                return r;
            }, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var sse = new SseReader(s);
            while (await sse.ReadAsync(ct).ConfigureAwait(false) is { } ev)
            {
                if (ev.Event == "endpoint")
                {
                    _endpoint.TrySetResult(new Uri(new Uri(_cfg.Url!), ev.Data.Trim()).ToString());
                    continue;
                }
                foreach (var m in StreamableHttpTransport.ParseMessages(ev.Data, _cfg.Name)) MessageReceived?.Invoke(this, m);
            }
            _endpoint.TrySetException(new IOException("SSE stream ended before the endpoint event"));
            Closed?.Invoke(this, "stream ended");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
        {
            _endpoint.TrySetException(ex);
            if (!ct.IsCancellationRequested) Closed?.Invoke(this, ex.Message);
        }
    }

    public async Task SendAsync(JObject message, CancellationToken ct)
    {
        var endpoint = await WaitEndpointAsync(ct).ConfigureAwait(false);
        var body = message.ToString(Formatting.None);
        using var resp = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 202)
            throw new HttpStatusException(resp.StatusCode, endpoint, await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>Адрес для POST: ждёт событие endpoint, но не дольше отмены вызывающего.</summary>
    private async Task<string> WaitEndpointAsync(CancellationToken ct)
    {
        if (_endpoint.Task.IsCompleted || !ct.CanBeCanceled) return await _endpoint.Task.ConfigureAwait(false);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => cancelled.TrySetCanceled(ct)))
        {
            if (await Task.WhenAny(_endpoint.Task, cancelled.Task).ConfigureAwait(false) == cancelled.Task)
                await cancelled.Task.ConfigureAwait(false); // бросит OperationCanceledException
            return await _endpoint.Task.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _endpoint.TrySetCanceled();
    }
}
