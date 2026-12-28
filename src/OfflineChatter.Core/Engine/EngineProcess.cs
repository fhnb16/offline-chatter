using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Diagnostics;

namespace OfflineChatter.Core.Engine;

public enum ServerState
{
    Stopped,
    Starting,
    Loading,
    Ready,
    Failed,
}

/// <summary>Ответ /health: порт не слушается, модель грузится (503) или сервер готов.</summary>
internal enum HealthStatus
{
    NotListening,
    Loading,
    Ready,
}

internal enum WaitOutcome
{
    Ready,
    ProcessExited,
    TimedOut,
}

/// <summary>Итог одной попытки запуска. PortInUse — порт занят, можно повторить на другом.</summary>
internal enum StartOutcome
{
    Started,
    Failed,
    PortInUse,
    Stopped,
}

/// <summary>
/// Процесс llama-server: Job Object (сервер умирает вместе с оболочкой), запасной PID-файл для Win7
/// (вложенные Job там не работают), автопорт, случайный API-ключ, ожидание готовности по /health.
/// Состояние и подмена процесса защищены одним замком: события Exited, цикл ожидания и UI приходят из разных потоков.
/// </summary>
public sealed class EngineProcess : IDisposable
{
    private const string PidFileName = ProcessJob.DefaultPidFileName;

    /// <summary>Сколько ждать /health у живого процесса: модель в десятки ГБ с HDD грузится минутами.</summary>
    public static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Сколько раз пробуем случайный порт, прежде чем сдаться.</summary>
    private const int MaxPortAttempts = 3;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private static readonly Regex BindFailure = new(
        @"couldn'?t bind|failed to bind|could not bind|address already in use|only one usage of each socket address|WSAEADDRINUSE|bind(\(\))? failed",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string _pidFile;
    private readonly HttpClient _local;
    private readonly object _sync = new();
    private readonly LinkedList<string> _tail = new();
    private ServerLogFacts _facts = new();
    private ServerState _state = ServerState.Stopped;
    private Process? _process;
    private ProcessJob? _job;
    private CancellationTokenSource? _watchCts;
    private bool _starting;

    public EngineProcess(string engineRoot)
    {
        _pidFile = Path.Combine(engineRoot, PidFileName);
        _local = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public ServerState State
    {
        get { lock (_sync) return _state; }
    }

    private string ProcessName => Engine?.Modular == true ? Engine.Name : "llama-server";
    public string? LastError { get; private set; }
    /// <summary>Причина ошибки, которую UI показывает своим текстом: StrictGpu или null.</summary>
    public string? LastErrorCode { get; private set; }
    public int Port { get; private set; }
    public string Host { get; private set; } = "127.0.0.1";
    public string? ApiKey { get; private set; }
    public EngineInstall? Engine { get; private set; }
    public ServerLaunchOptions? Options { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public TimeSpan? LoadTime { get; private set; }

    public int? Pid
    {
        get
        {
            Process? p;
            lock (_sync) p = _process;
            try { return p is { HasExited: false } ? p.Id : null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    /// <summary>Аргументы последнего запуска (ключ замаскирован) — для превью и отчётов.</summary>
    public string? CommandLine { get; private set; }

    public string BaseUrl => $"http://{(Host == "0.0.0.0" ? "127.0.0.1" : Host)}:{Port}";

    /// <summary>Аргументы, пропущенные из-за отсутствия в этой версии llama-server.</summary>
    public IReadOnlyList<string> SkippedFlags { get; private set; } = Array.Empty<string>();

    public event EventHandler? StateChanged;
    public event EventHandler<string>? OutputLine;

    /// <summary>Предел ожидания /health у живого процесса (меняется только в тестах).</summary>
    internal TimeSpan StartupTimeout { get; set; } = DefaultStartupTimeout;

    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Подмена проверки /health в тестах.</summary>
    internal Func<CancellationToken, Task<HealthStatus>>? HealthProbe { get; set; }

    /// <summary>Последние строки вывода сервера (для диагностики ошибок запуска).</summary>
    public string Tail
    {
        get { lock (_tail) return string.Join(Environment.NewLine, _tail); }
    }

    /// <summary>Сведения из вывода текущего запуска (копия: можно читать из любого потока).</summary>
    public ServerLogFacts Facts
    {
        get { lock (_tail) return _facts.Clone(); }
    }

    /// <param name="fixedKey">Постоянный ключ (публичный API) или null — случайный на каждый запуск.</param>
    /// <param name="host">Адрес прослушивания: 127.0.0.1, 0.0.0.0 или IPv4 адаптера.</param>
    /// <param name="port">Постоянный порт или 0 — случайный (тогда при занятом порту пробуем ещё до трёх раз).</param>
    /// <exception cref="OperationCanceledException">
    /// Запуск отменён: процесс убит, состояние Stopped (видеопамять освобождена).
    /// </exception>
    public async Task StartAsync(EngineInstall engine, ServerLaunchOptions options, FlagCatalog? flags, string host, int port, CancellationToken ct, string? fixedKey = null)
    {
        await StopAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Engine = engine;
        Options = options;
        LastError = null;
        LastErrorCode = null;
        CommandLine = null;
        if (options.IncompatibleModel is { } incompatible)
        {
            Fail(incompatible, "UnsupportedModel");
            return;
        }
        Host = string.IsNullOrWhiteSpace(host) ? EngineSettings.Loopback : host;
        ApiKey = string.IsNullOrEmpty(fixedKey) ? NewKey() : fixedKey;
        var randomPort = port <= 0;

        for (var attempt = 1; ; attempt++)
        {
            lock (_tail)
            {
                _tail.Clear();
                _facts = new ServerLogFacts();
            }
            Port = randomPort ? FreePort() : port;

            var skipped = new List<string>();
            ModularLaunch? modular;
            try { modular = engine.Modular ? ModularLaunch.Create(engine, options, Host, Port) : null; }
            catch (InvalidDataException ex) { Fail(ex.Message, "InvalidProfile"); return; }
            var cmd = modular != null ? ModularLaunch.HostArguments() :
                ServerLaunchOptions.JoinCommandLine(options.BuildArgs(Host, Port, ApiKey, flags, skipped));
            SkippedFlags = skipped;
            CommandLine = modular?.Preview ?? cmd.Replace(ApiKey, "***");
            Log.Info("Engine", "Starting " + engine.Name, new { engine = engine.Directory, args = CommandLine, skipped, attempt });

            var psi = new ProcessStartInfo(engine.ServerExe, cmd)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = engine.Directory,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (modular != null)
            {
                try { modular.Configure(psi, ApiKey!); }
                catch (InvalidDataException ex) { Fail(ex.Message); return; }
            }
            else psi.EnvironmentVariables["LLAMA_LOG_COLORS"] = "0";

            var outcome = await RunAsync(psi, ct).ConfigureAwait(false);
            if (outcome != StartOutcome.PortInUse) return;

            if (!randomPort)
            {
                Fail($"Port {Port} is already in use by another program. Choose a different port in the local API settings or close the program that uses it.");
                return;
            }
            if (attempt >= MaxPortAttempts)
            {
                Fail($"Could not find a free port for {ProcessName} after {MaxPortAttempts} attempts (last port {Port}).");
                return;
            }
            Log.Warn("Engine", "Port was taken before llama-server could bind it; retrying with a new port", null, new { port = Port, attempt });
        }
    }

    /// <summary>
    /// Запуск процесса и ожидание готовности. Отдельным методом, чтобы тест мог подставить любой процесс
    /// (ping вместо llama-server) и проверку /health.
    /// </summary>
    internal async Task<StartOutcome> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => OnLine(e.Data);
        p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        p.Exited += (_, _) => OnExited(p);
        var job = new ProcessJob(_pidFile, "Engine");
        var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);

        lock (_sync) _starting = true;
        SetState(ServerState.Starting);
        try
        {
            try
            {
                p.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                p.Dispose();
                job.Dispose();
                Fail("Cannot start " + ProcessName + ": " + ex.Message);
                return StartOutcome.Failed;
            }

            lock (_sync)
            {
                _process = p;
                _job = job;
                _watchCts = watch;
            }
            StartedAt = DateTime.Now;
            LoadTime = null;
            job.Attach(p);
            job.WritePidFile(p, psi.FileName);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            return await WaitAndSettleAsync(p, ct, watch.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _starting = false;
                if (ReferenceEquals(_watchCts, watch)) _watchCts = null;
            }
            watch.Dispose();
        }
    }

    private async Task<StartOutcome> WaitAndSettleAsync(Process p, CancellationToken ct, CancellationToken watch)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var deadline = Engine?.Modular == true && StartupTimeout == DefaultStartupTimeout ? TimeSpan.FromMinutes(45) : StartupTimeout;
            var outcome = await WaitUntilReadyAsync(
                ProbeHealthAsync, () => HasExited(p), deadline, PollInterval,
                () => SetStateIf(ServerState.Starting, ServerState.Loading), watch).ConfigureAwait(false);

            if (!IsCurrent(p)) return StartOutcome.Stopped; // Stop() вызвали во время ожидания

            switch (outcome)
            {
                case WaitOutcome.Ready:
                    LoadTime = sw.Elapsed;
                    if (Options?.RequireFullOffload == true && Facts is { FullyOffloaded: false } f)
                    {
                        // Строго на GPU: часть слоёв осталась на CPU — останавливаем, чтобы не работать медленно молча
                        var msg = $"Strict GPU mode: only {f.OffloadedLayers}/{f.TotalLayers} layers fit in video memory, the rest would run on the CPU. " +
                                  "Reduce the context size, use a smaller quantization or turn off strict GPU mode.";
                        KillAfterFailure(p);
                        Fail(msg, "StrictGpu");
                        return StartOutcome.Failed;
                    }
                    Log.Info("Engine", ProcessName + " ready", new { port = Port, loadMs = (long)sw.Elapsed.TotalMilliseconds });
                    SetState(ServerState.Ready);
                    lock (_sync) _starting = false;
                    // Процесс мог завершиться, пока событие Exited игнорировалось из-за _starting
                    if (HasExited(p)) OnExited(p);
                    return StartOutcome.Started;

                case WaitOutcome.ProcessExited:
                {
                    await DrainOutputAsync(p).ConfigureAwait(false);
                    if (!IsCurrent(p)) return StartOutcome.Stopped;
                    var tail = Tail;
                    var code = ExitCodeOf(p);
                    KillAfterFailure(p);
                    if (IsBindFailure(tail)) return StartOutcome.PortInUse;
                    Fail($"{ProcessName} exited with code {code} (0x{code:X8})" + LastLines(15),
                        Engine?.Modular == true ? ModularLaunch.ErrorCode(tail) : null);
                    return StartOutcome.Failed;
                }

                default:
                {
                    var minutes = deadline.TotalMinutes;
                    var lines = LastLines(15);
                    KillAfterFailure(p);
                    var limit = minutes >= 1
                        ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} minutes", minutes)
                        : string.Format(CultureInfo.InvariantCulture, "{0:0.#} seconds", deadline.TotalSeconds);
                    Fail($"{ProcessName} is running but did not become ready within {limit}. The model may be too large for this disk or memory; the process was stopped." + lines);
                    return StartOutcome.Failed;
                }
            }
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested)
        {
            if (!ct.IsCancellationRequested) return StartOutcome.Stopped; // Stop() отменил ожидание
            // Отмена вызывающим: убить сервер, иначе он продолжит грузить модель и держать видеопамять
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Опрос готовности. Бросает OperationCanceledException при отмене; иначе возвращает причину выхода из ожидания.
    /// </summary>
    internal static async Task<WaitOutcome> WaitUntilReadyAsync(
        Func<CancellationToken, Task<HealthStatus>> probe, Func<bool> hasExited,
        TimeSpan timeout, TimeSpan poll, Action? onLoading, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (hasExited()) return WaitOutcome.ProcessExited;

            var status = HealthStatus.NotListening;
            try
            {
                status = await probe(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                // сервер ещё не слушает порт или не успел ответить за таймаут клиента
            }

            if (status == HealthStatus.Ready) return WaitOutcome.Ready;
            if (status == HealthStatus.Loading) onLoading?.Invoke();
            if (sw.Elapsed >= timeout) return WaitOutcome.TimedOut;
            await Task.Delay(poll, ct).ConfigureAwait(false);
        }
    }

    private async Task<HealthStatus> ProbeHealthAsync(CancellationToken ct)
    {
        if (HealthProbe is { } probe) return await probe(ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/health");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var resp = await _local.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode)
        {
            if (Engine?.Modular == true)
            {
                try
                {
                    var status = Newtonsoft.Json.Linq.JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if ((bool?)status["api_key"] != true || (string?)status["status"] != "ok") return HealthStatus.NotListening;
                    if ((bool?)status["loaded"] == false) return HealthStatus.Loading;
                }
                catch (Newtonsoft.Json.JsonException) { return HealthStatus.NotListening; }
            }
            return HealthStatus.Ready;
        }
        return resp.StatusCode == HttpStatusCode.ServiceUnavailable ? HealthStatus.Loading : HealthStatus.NotListening;
    }

    /// <summary>Сервер не смог занять порт: по тексту его вывода.</summary>
    internal static bool IsBindFailure(string output) => !string.IsNullOrEmpty(output) && BindFailure.IsMatch(output);

    private void OnLine(string? line)
    {
        if (line == null) return;
        if (ApiKey is { Length: > 0 } key) line = line.Replace(key, "***");
        lock (_tail)
        {
            _tail.AddLast(line);
            while (_tail.Count > 400) _tail.RemoveFirst();
            _facts.Feed(line);
        }
        OutputLine?.Invoke(this, line);
    }

    private void OnExited(Process p)
    {
        lock (_sync)
        {
            // Во время запуска исход разбирает цикл ожидания: ему нужен весь вывод и решение «повторить на другом порту»
            if (!ReferenceEquals(p, _process) || _starting) return;
            if (_state is ServerState.Stopped or ServerState.Failed) return;
        }
        var code = ExitCodeOf(p);
        DeletePidFile();
        Fail($"{ProcessName} exited with code {code} (0x{code:X8})" + LastLines(15));
    }

    private void Fail(string message, string? code = null)
    {
        LastError = message;
        LastErrorCode = code;
        Log.Error("Engine", message);
        SetState(ServerState.Failed);
    }

    /// <summary>Завершить процесс без перехода в Stopped: состояние станет Failed с объяснением.</summary>
    private void KillAfterFailure(Process p)
    {
        ProcessJob? job;
        lock (_sync)
        {
            if (!ReferenceEquals(p, _process)) return;
            _process = null;
            job = _job;
            _job = null;
        }
        var exited = KillAndWait(p, job);
        if (exited) DeletePidFile();
        job?.Dispose();
        p.Dispose();
    }

    /// <summary>Убить процесс и его Job; ждать выхода до <see cref="StopTimeout"/>. true — процесс завершился.</summary>
    private static bool KillAndWait(Process p, ProcessJob? job)
    {
        var exited = false;
        try
        {
            if (!p.HasExited) p.Kill();
            // Закрытие Job добивает потомков, если Kill() достался только оболочке
            job?.Dispose();
            exited = p.HasExited || p.WaitForExit((int)StopTimeout.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warn("Engine", "Error while stopping llama-server", ex);
            exited = true; // процесса уже нет или дескриптор недействителен
        }
        return exited;
    }

    /// <summary>Остановить сервер. Идемпотентно; блокирует поток до 5 секунд — для завершения программы, иначе <see cref="StopAsync"/>.</summary>
    public void Stop()
    {
        var (p, job, cts) = Detach();
        CancelQuietly(cts);
        if (p != null)
        {
            SetState(ServerState.Stopped);
            var exited = KillAndWait(p, job);
            FinishStop(p, exited);
        }
        else
        {
            job?.Dispose();
        }
        if (State != ServerState.Stopped) SetState(ServerState.Stopped);
    }

    /// <summary>То же, что <see cref="Stop"/>, но ожидание выхода процесса не занимает поток.</summary>
    public async Task StopAsync()
    {
        var (p, job, cts) = Detach();
        CancelQuietly(cts);
        if (p != null)
        {
            SetState(ServerState.Stopped);
            var exitedTask = WaitExitAsync(p);
            var exited = false;
            try
            {
                if (!p.HasExited) p.Kill();
                job?.Dispose();
                exited = await Task.WhenAny(exitedTask, Task.Delay(StopTimeout)).ConfigureAwait(false) == exitedTask;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Warn("Engine", "Error while stopping llama-server", ex);
                exited = true;
            }
            FinishStop(p, exited);
        }
        else
        {
            job?.Dispose();
        }
        if (State != ServerState.Stopped) SetState(ServerState.Stopped);
    }

    private (Process? p, ProcessJob? job, CancellationTokenSource? cts) Detach()
    {
        lock (_sync)
        {
            var r = (_process, _job, _watchCts);
            _process = null;
            _job = null;
            _watchCts = null;
            return r;
        }
    }

    private void FinishStop(Process p, bool exited)
    {
        p.Dispose();
        if (exited)
        {
            DeletePidFile();
            Log.Info("Engine", "llama-server stopped");
        }
        else
        {
            // PID-файл остаётся: следующий запуск программы добьёт «сироту»
            Log.Warn("Engine", "llama-server did not exit within the stop timeout");
        }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static Task WaitExitAsync(Process p)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => tcs.TrySetResult(true);
            if (p.HasExited) tcs.TrySetResult(true); // событие уже могло отработать до подписки
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetResult(true);
        }
        return tcs.Task;
    }

    private void SetState(ServerState s)
    {
        lock (_sync) _state = s;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetStateIf(ServerState from, ServerState to)
    {
        lock (_sync)
        {
            if (_state != from) return;
            _state = to;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsCurrent(Process p)
    {
        lock (_sync) return ReferenceEquals(p, _process);
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static int ExitCodeOf(Process p)
    {
        try { return p.ExitCode; }
        catch (InvalidOperationException) { return -1; }
    }

    /// <summary>Без параметров WaitForExit дожидается конца потоков вывода: иначе последние строки (причина) ещё не в хвосте.</summary>
    private static async Task DrainOutputAsync(Process p)
    {
        try { await Task.WhenAny(Task.Run(() => p.WaitForExit()), Task.Delay(3000)).ConfigureAwait(false); }
        catch (InvalidOperationException) { }
    }

    private string LastLines(int count)
    {
        string lines;
        lock (_tail) lines = string.Join(Environment.NewLine, _tail.Skip(Math.Max(0, _tail.Count - count)));
        return lines.Length > 0 ? Environment.NewLine + lines : string.Empty;
    }

    private void DeletePidFile()
    {
        try { File.Delete(_pidFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Убить llama-server, оставшийся от прошлого запуска (оболочка упала, Job не сработал).</summary>
    public static void KillOrphan(string engineRoot) => ProcessJob.KillLeftover(Path.Combine(engineRoot, PidFileName), "Engine");

    // ---------------- Утилиты ----------------

    /// <summary>
    /// Свободный порт. Сокет закрывается до запуска сервера, поэтому порт могут занять между проверкой и bind:
    /// <see cref="StartAsync"/> в этом случае повторяет запуск.
    /// </summary>
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static string NewKey()
    {
        var bytes = new byte[24];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return "oc-" + BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    public void Dispose()
    {
        Stop();
        _local.Dispose();
    }
}
