using System;
using System.Collections.Generic;
using System.Linq;
using OfflineChatter.Core.Images;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Models;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;

namespace OfflineChatter;

/// <summary>
/// Общие сервисы приложения (простая композиция без DI-контейнера — ради веса и предсказуемости).
/// </summary>
public sealed class AppServices : IDisposable
{
    public AppServices(AppPaths paths, SettingsStore settings)
    {
        Paths = paths;
        Settings = settings;
        Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

        Roots = new TrustedRoots(paths.Certs);
        Http = new HttpService(settings.Current.Network, Roots, Version);
        Downloads = new DownloadManager(Http, settings.Current.Network, System.IO.Path.Combine(paths.Cache, "downloads.json"));
        Releases = new GitHubReleases(Http);
        Engine = new EngineManager(paths, settings.Current.Engine, settings.Save);
        EngineInstaller = new EngineInstaller(paths, Downloads, Releases);
        Hf = new HfClient(Http, () => Secrets.UnprotectOrEmpty(settings.Current.Models.HfTokenProtected));
        Downloads.AuthHeaderProvider = Hf.AuthHeaders; // токен не пишется в очередь загрузок на диске
        Models = new ModelRegistry(paths.ModelsFile);
        Downloads.RestoredGroupCompleted += OnRestoredModelGroupCompleted;
        Profiles = new ProfileStore(paths.Profiles);
        Chats = new ChatStore(paths.Chats);
        Providers = new ProviderStore(paths.ProvidersFile);
        ChatGpt = new ChatGptAuth(Http, SaveChatGptSessionAsync);
        Tools = new Core.Tools.ToolRegistry(settings.Current.Tools, Http, change => settings.Update(s => change(s.Tools), save: false));
        Mcp = new Core.Mcp.McpConfigStore(paths.McpFile);
        if (Mcp.SeedBuiltin(settings.Current.Tools)) settings.Save();
        Prompts = new PromptPresetStore(paths.PromptsFile);
        Prompts.SeedIfEmpty(Localization.L.IsRussian);
        LocalHttp = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

        // Вывод llama-server — в отдельный журнал engine.jsonl
        var log = settings.Current.Logging;
        EngineLog = new JsonlLogger(paths.Logs, "engine", log.MaxFileSizeMb * 1024L * 1024L, log.MaxFiles, LogLevel.Info);
        Engine.Server.OutputLine += (_, line) => EngineLog.Write(LogLevel.Info, "llama-server", line);
        Engine.Server.StateChanged += (_, _) => UpdateLoopbackForwarder();

        // stable-diffusion.cpp: свои сборки, модели, процесс и журнал
        ImageEngines = new SdEngineRegistry(paths.ImageEngine, settings.Current.Images);
        ImageInstaller = new SdEngineInstaller(paths, Downloads, Releases);
        ImageModels = new Core.Images.ImageModelRegistry(paths.ImageModelsFile);
        EngineProcess.KillOrphan(paths.ImageEngine);
        ImageServer = new ImageServer(paths.ImageEngine);
        ImageLog = new JsonlLogger(paths.Logs, "image-engine", log.MaxFileSizeMb * 1024L * 1024L, log.MaxFiles, LogLevel.Info);
        ImageServer.OutputLine += (_, line) => ImageLog.Write(LogLevel.Info, "sd-server", line);
        Webp = new Core.Images.WebpPlugin(System.IO.Path.Combine(paths.Plugins, "webp"));
    }

    /// <summary>
    /// Модель, докачанная после перезапуска: код, который ждал загрузку, уже не существует, поэтому регистрируем её здесь
    /// (то же, что ModelsViewModel.DownloadAsync). Вызывается из фонового потока.
    /// </summary>
    private void OnRestoredModelGroupCompleted(object? sender, RestoredGroupCompletedEventArgs e)
    {
        const string prefix = "model:";
        if (!e.Group.StartsWith(prefix, StringComparison.Ordinal)) return;
        var repo = e.Group.Substring(prefix.Length);
        try
        {
            static string Name(string p) => System.IO.Path.GetFileName(p);
            static bool IsMmproj(string p) => Name(p).IndexOf("mmproj", StringComparison.OrdinalIgnoreCase) >= 0;
            var ggufs = e.CompletedPaths.Where(p => p.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToList();
            var weights = ggufs.Where(p => !IsMmproj(p) && !ModularCatalog.IsAuxiliary(p)).ToList();
            weights.AddRange(e.CompletedPaths.Where(p => Name(p) is "consolidated-00001-of-00004.safetensors" or "Ling-3.2-Air-SQ-96.strata.part-aa"));
            var primary = weights.FirstOrDefault(p => Name(p).IndexOf("-00001-of-", StringComparison.OrdinalIgnoreCase) >= 0)
                          ?? weights.OrderBy(Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (primary == null) return;

            var model = ModelRegistry.Describe(primary, ModelSource.HuggingFace, repo);
            model.MmprojPath = ggufs.FirstOrDefault(IsMmproj);
            model = Models.AddOrUpdate(model);
            if (Settings.Current.Models.ActiveModelId == null || Models.Find(Settings.Current.Models.ActiveModelId) == null)
                Settings.Update(s => s.Models.ActiveModelId = model.Id);
            Log.Info("Download", "Registered resumed model " + repo, new { primary });
        }
        catch (Exception ex)
        {
            Log.Error("Download", "Cannot register resumed model " + repo, ex);
        }
    }

    // =====================================================================
    // Изображения (stable-diffusion.cpp)
    // =====================================================================

    public SdEngineRegistry ImageEngines { get; }
    public SdEngineInstaller ImageInstaller { get; }
    public Core.Images.ImageModelRegistry ImageModels { get; }
    public ImageServer ImageServer { get; }
    public JsonlLogger ImageLog { get; }

    /// <summary>Необязательный модуль сохранения в WebP (cwebp.exe в plugins/webp).</summary>
    public Core.Images.WebpPlugin Webp { get; }

    /// <summary>Сборки или модели изображений добавлены, удалены или сменилась активная.</summary>
    public event EventHandler? ImageSetupChanged;

    public ChatGptAuth ChatGpt { get; }

    public ChatClient CreateProviderClient(ProviderConfig provider) => provider.IsChatGpt
        ? ChatClient.ForChatGpt(Http.WithRoute(provider.NetworkRoute, allowRedirects: false),
            ct => ChatGpt.GetAccessTokenAsync(provider, ct), provider.Name)
        : ChatClient.ForHttpService(Http.WithRoute(provider.NetworkRoute, allowRedirects: !provider.IsChatGptLmq), provider.BaseUrl,
            Secrets.UnprotectOrEmpty(provider.ApiKeyProtected), provider.EffectiveQuirks, provider.Name);

    private async Task SaveChatGptSessionAsync(ProviderConfig provider, ChatGptSession session)
    {
        var protectedValue = ChatGptAuth.Protect(session);
        void Save()
        {
            var old = provider.ChatGptSessionProtected;
            provider.ChatGptSessionProtected = protectedValue;
            try { Providers.Save(); }
            catch { provider.ChatGptSessionProtected = old; throw; }
        }
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            await dispatcher.InvokeAsync(Save).Task.ConfigureAwait(false);
        else Save();
    }

    public void NotifyImageSetupChanged()
    {
        // Сборку могли переустановить в ту же папку — справку перечитаем
        _imageFlags.Clear();
        Settings.Save();
        ImageSetupChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Идёт генерация — генератор нельзя останавливать ради llama-server.</summary>
    private volatile bool _imageBusy;
    public bool ImageBusy { get => _imageBusy; set => _imageBusy = value; }

    public Core.Images.ImageModel? ActiveImageModel =>
        ImageModels.Find(Settings.Current.Images.ActiveModelId) ?? ImageModels.Models.FirstOrDefault(m => m.IsReady);

    /// <summary>Папка для сгенерированных картинок.</summary>
    public string ImagesFolder =>
        string.IsNullOrWhiteSpace(Settings.Current.Images.OutputFolder) ? Paths.Images : Settings.Current.Images.OutputFolder!;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FlagCatalog?> _imageFlags = new();

    /// <summary>Флаги этой сборки sd-server (--help, кэш help.txt рядом со сборкой или в cache/engine-help).</summary>
    public async System.Threading.Tasks.Task<FlagCatalog?> GetImageFlagsAsync(SdEngineInstall e)
    {
        if (_imageFlags.TryGetValue(e.Id, out var cached)) return cached;
        var helpFile = e.IsExternal
            ? System.IO.Path.Combine(Paths.Cache, "engine-help", "sd-help-" + Math.Abs(e.Id.GetHashCode()).ToString("x", System.Globalization.CultureInfo.InvariantCulture) + ".txt")
            : System.IO.Path.Combine(e.Directory, "help.txt");
        string? help = null;
        try
        {
            if (System.IO.File.Exists(helpFile) && System.IO.File.GetLastWriteTimeUtc(helpFile) >= System.IO.File.GetLastWriteTimeUtc(e.ServerExe))
                help = System.IO.File.ReadAllText(helpFile);
        }
        catch (System.IO.IOException) { }
        if (help == null)
        {
            var smoke = await SdEngineInstaller.SmokeTestAsync(e.ServerExe).ConfigureAwait(false);
            if (smoke.Ok)
            {
                help = smoke.Output;
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(helpFile)!);
                    System.IO.File.WriteAllText(helpFile, help, System.Text.Encoding.UTF8);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            }
        }
        var catalog = SdHelp.Parse(help);
        _imageFlags[e.Id] = catalog;
        return catalog;
    }

    private string? _imageSignature;
    private string? _imageRamRecoveryModelId;
    private readonly SemaphoreSlim _imageGate = new(1, 1);
    private readonly object _imageStartupLock = new();
    private CancellationTokenSource? _imageStartup;

    /// <summary>Ошибка последнего запуска генератора (или почему его нельзя запустить) — для UI.</summary>
    public string? ImageServerError { get; private set; }

    /// <summary>
    /// Убедиться, что sd-server запущен с этой моделью и параметрами; иначе (пере)запустить.
    /// При общей видеопамяти сначала останавливается llama-server (если его не держит публичный API).
    /// </summary>
    public async Task<bool> EnsureImageServerAsync(ImageModel model, CancellationToken ct, bool forGeneration = false, bool restart = false, ImageTrial? trial = null)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _imageGate.WaitAsync(ct).ConfigureAwait(false);
        lock (_imageStartupLock) _imageStartup = startup;
        try
        {
            if (!forGeneration && ImageBusy)
            {
                ImageServerError = Localization.L.Get("Img_EngineBusy");
                return false;
            }
            var engine = ImageEngines.Active;
            if (engine == null)
            {
                ImageServerError = Localization.L.Get("Img_NoEngine");
                return false;
            }
            if (!model.IsReady)
            {
                ImageServerError = Localization.L.F("Img_ModelIncomplete", string.Join(", ", model.Missing().Select(c => Localization.L.Get("Enum_ImageComponent_" + c))));
                return false;
            }
            var flags = await GetImageFlagsAsync(engine).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested();
            var memory = HardwareProbe.Memory();
            var options = ResolveImageLaunch(model, flags, memory.total);
            trial?.Apply(options);
            var signature = engine.Id + "|" + Newtonsoft.Json.JsonConvert.SerializeObject(options) + "|" + model.Family;
            if (!restart && ImageServer.State == ServerState.Ready && signature == _imageSignature)
            {
                if (!forGeneration || !NeedsImageMemoryRelease()) return true;
                Log.Info("Images", "Releasing sd-server memory before generation");
                if (!await StopImageServerCoreAsync().ConfigureAwait(false)) return false;
            }

            var s = Settings.Current;
            if (s.Images.ShareVram && !s.Engine.ExposeApi && Engine.Server.State != ServerState.Stopped)
            {
                Log.Info("Images", "Stopping llama-server to free video memory");
                // Без _startGate: EnsureServerAsync держит его и ждёт _imageGate — иначе взаимная блокировка
                await Engine.Server.StopAsync().ConfigureAwait(false);
            }
            await ImageServer.StartAsync(engine, model, options, flags, startup.Token).ConfigureAwait(false);
            var ok = ImageServer.State == ServerState.Ready;
            _imageSignature = ok ? signature : null;
            ImageServerError = ok ? null : ImageServer.LastError ?? Localization.L.Get("Error_NoDetails");
            return ok;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && startup.IsCancellationRequested)
        {
            ImageServerError = Localization.L.Get("Img_Canceled");
            return false;
        }
        finally
        {
            lock (_imageStartupLock) _imageStartup = null;
            _imageGate.Release();
        }
    }

    private ImageServerOptions ResolveImageLaunch(ImageModel model, FlagCatalog? flags, long totalRam)
    {
        var settings = Settings.Current.Images;
        var options = ImageServerOptions.Resolve(model, settings.Launch);
        ImageMemoryPolicy.Configure(options, settings.Launch, flags, settings.ExposeApi, totalRam, _imageRamRecoveryModelId == model.Id);
        return options;
    }

    private bool NeedsImageMemoryRelease()
    {
        if (Settings.Current.Images.ExposeApi) return false;
        var (total, available) = HardwareProbe.Memory();
        return ImageMemoryPolicy.ShouldRelease(total, available, ImageServer.PrivateMemoryBytes() ?? 0);
    }

    /// <summary>
    /// Сколько видеопамяти достанется генератору (только NVIDIA: NVML). Учитывает, что при общей видеопамяти llama-server
    /// остановят перед генерацией, а выгружаемые веса работающего генератора вернутся в бюджет. null — замерить нельзя.
    /// Не из UI-потока: NVML и счётчики GPU читаются десятки миллисекунд.
    /// </summary>
    public ImageVramStatus? ProbeImageVram(bool listProcesses = false)
    {
        var gpu = Core.Diagnostics.GpuMemory.QueryNvidia();
        if (gpu == null) return null;
        var s = Settings.Current;
        var exclude = new List<int>();
        long released = 0;
        if (s.Images.ShareVram && !s.Engine.ExposeApi && Engine.Server.Pid is { } llamaPid)
        {
            released = Core.Diagnostics.GpuMemory.ProcessBytes(llamaPid) ?? 0;
            exclude.Add(llamaPid);
        }
        long? server = null;
        if (ImageServer.IsRunning && ImageServer.Pid is { } sdPid)
        {
            server = Core.Diagnostics.GpuMemory.ProcessBytes(sdPid);
            exclude.Add(sdPid);
        }
        var budget = ImageServer.Options?.MaxVram ?? s.Images.Launch.MaxVram;
        var available = ImageVram.AvailableMb(gpu.Free, released, server, budget);
        var others = listProcesses ? Core.Diagnostics.GpuMemory.TopProcesses(3, exclude) : Array.Empty<Core.Diagnostics.GpuProcessUsage>();
        return new ImageVramStatus(available, gpu.Total / (double)(1 << 20), others, DateTime.UtcNow);
    }

    /// <summary>Запомнить уточнённый коэффициент памяти внимания для семейства и сборки.</summary>
    public void SaveVramCalibration(ImageFamily family, double coefficient, string? engineId)
    {
        var key = ImageVram.CalibrationKey(engineId, family);
        var map = Settings.Current.Images.VramCalibration;
        if (map.TryGetValue(key, out var old) && Math.Abs(old - coefficient) < 0.5) return;
        Settings.Update(s => s.Images.VramCalibration[key] = Math.Round(coefficient, 1), save: false);
        _ = Task.Run(Settings.Save);
        Log.Info("Images", "VRAM model calibrated", new { family, coefficient = map[key], previous = old });
    }

    public async Task<bool> ReclaimImageMemoryAsync(DateTime session, ImageFailureKind failure, bool cancelled, CancellationToken ct)
    {
        await _imageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ImageServer.StartedAt != session || (Settings.Current.Images.ExposeApi && !cancelled && failure == ImageFailureKind.Unknown)) return false;
            if (failure == ImageFailureKind.RamExhausted) _imageRamRecoveryModelId = ImageServer.Model?.Id;
            if (!ImageServer.IsRunning || (!cancelled && failure == ImageFailureKind.Unknown && !NeedsImageMemoryRelease())) return false;

            var availableMb = HardwareProbe.Memory().available >> 20;
            var serverPrivateMb = ImageServer.PrivateMemoryBytes() >> 20;
            var stopped = await StopImageServerCoreAsync().ConfigureAwait(false);
            Log.Info("Images", "Releasing sd-server memory after generation", new
            {
                failure, cancelled, availableMb, serverPrivateMb, stopped,
                availableAfterMb = HardwareProbe.Memory().available >> 20,
            });
            return stopped;
        }
        finally
        {
            _imageGate.Release();
        }
    }

    public async Task<bool> StopImageServerAsync(CancellationToken ct, bool onlyIfIdle = false)
    {
        if (!onlyIfIdle) CancelImageStartup();
        await _imageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (onlyIfIdle && (Settings.Current.Images.ExposeApi || ImageBusy)) return true;
            return await StopImageServerCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _imageGate.Release();
        }
    }

    private void CancelImageStartup()
    {
        lock (_imageStartupLock) _imageStartup?.Cancel();
    }

    private async Task<bool> StopImageServerCoreAsync()
    {
        _imageSignature = null;
        var stopped = await ImageServer.StopAsync().ConfigureAwait(false);
        ImageServerError = stopped ? null : ImageServer.LastError;
        return stopped;
    }

    /// <summary>Превью командной строки sd-server для модели (порт условный).</summary>
    public async System.Threading.Tasks.Task<(string? command, IReadOnlyList<string> skipped)> PreviewImageLaunchAsync(Core.Images.ImageModel? model)
    {
        var engine = ImageEngines.Active;
        if (engine == null || model == null) return (null, Array.Empty<string>());
        var flags = await GetImageFlagsAsync(engine).ConfigureAwait(false);
        var skipped = new List<string>();
        var args = ResolveImageLaunch(model, flags, HardwareProbe.Memory().total).BuildArgs("127.0.0.1", 8081, flags, skipped);
        return ("sd-server.exe " + ServerLaunchOptions.JoinCommandLine(args), skipped);
    }

    /// <summary>Публичному API изображений нужен постоянный ключ (как и у llama-server).</summary>
    public void EnsureImageApiKey()
    {
        var i = Settings.Current.Images;
        if (!i.ExposeApi || Secrets.UnprotectOrEmpty(i.ApiKeyProtected).Length > 0) return;
        i.ApiKeyProtected = Secrets.Protect(EngineProcess.NewKey());
        Settings.Save();
        Log.Info("Images", "Image API key generated");
    }

    /// <summary>Поднять генератор с моделью по умолчанию (публичный API — при запуске программы и по кнопке).</summary>
    public async System.Threading.Tasks.Task<string?> StartImageApiAsync(System.Threading.CancellationToken ct)
    {
        EnsureImageApiKey();
        var model = ActiveImageModel;
        if (model == null) return Localization.L.Get("Img_NoModel");
        if ((Settings.Current.Images.ExposeApi && ImageBusy) || await EnsureImageServerAsync(model, ct).ConfigureAwait(false))
        {
            UpdateImageProxy();
            return ImageProxyError;
        }
        return ImageServerError ?? Localization.L.Get("Error_NoDetails");
    }

    private readonly CancellationTokenSource _webLifetime = new();
    internal CancellationToken WebLifetime => _webLifetime.Token;
    public Core.Images.ImageWebHost? ImageWeb { get; set; }
    private AuthProxy? _imageProxy;
    internal Func<string, string, string, byte[], CancellationToken, Task<System.Net.Http.HttpResponseMessage>>? ImageApiHandler { get; set; }
    private readonly object _imageProxyLock = new();
    private ProviderRelay? _providerRelay;
    private readonly object _relayLock = new();

    public string? ApplyProviderRelay()
    {
        lock (_relayLock)
        {
            _providerRelay?.Dispose();
            _providerRelay = null;
            var settings = Settings.Current.ProviderRelay;
            if (!settings.Enabled) return null;
            var provider = Providers.Find(settings.ProviderId);
            if (provider == null || !provider.Enabled) return Localization.L.Get("Api_RelayChooseProvider");
            if (settings.Port is < 1 or > 65535) return Localization.L.Get("Api_RelayBadPort");
            if (string.IsNullOrEmpty(Secrets.UnprotectOrEmpty(settings.KeyProtected)))
            {
                var key = Secrets.Protect(EngineProcess.NewKey());
                Settings.Update(s => s.ProviderRelay.KeyProtected = key);
            }
            var relay = new ProviderRelay(settings.Port, () => Secrets.UnprotectOrEmpty(Settings.Current.ProviderRelay.KeyProtected), Http, ChatGpt, provider);
            var error = relay.Start();
            if (error == null) _providerRelay = relay;
            else relay.Dispose();
            return error;
        }
    }

    /// <summary>Почему публичный API изображений не слушает порт (занят и т. п.).</summary>
    public string? ImageProxyError { get; private set; }

    public bool IsImageApiListening => _imageProxy?.IsRunning == true;

    public event EventHandler? ImageApiChanged;

    /// <summary>
    /// Публичный API изображений: прокси с проверкой ключа на выбранном адресе и порту → sd-server на петле.
    /// Порт клиентов не зависит от перезапусков sd-server и смены модели.
    /// </summary>
    public void UpdateImageProxy()
    {
        lock (_imageProxyLock) UpdateImageProxyLocked();
    }

    private void UpdateImageProxyLocked()
    {
        var i = Settings.Current.Images;
        var wanted = i.ExposeApi && ImageApiHandler != null;
        if (wanted && _imageProxy != null && _imageProxy.Port == i.Port && _imageProxy.ListenAddress == i.ListenAddress)
            return;
        _imageProxy?.Dispose();
        _imageProxy = null;
        ImageProxyError = null;
        if (wanted)
        {
            EnsureImageApiKey();
            var proxy = new AuthProxy(i.ListenAddress, i.Port, () => Secrets.UnprotectOrEmpty(Settings.Current.Images.ApiKeyProtected), ImageApiHandler!);
            ImageProxyError = proxy.Start();
            if (ImageProxyError == null) _imageProxy = proxy;
        }
        ImageApiChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Version { get; }
    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public TrustedRoots Roots { get; }
    public HttpService Http { get; }
    public DownloadManager Downloads { get; }
    public GitHubReleases Releases { get; }
    public EngineManager Engine { get; }
    public EngineInstaller EngineInstaller { get; }
    public HfClient Hf { get; }
    public ModelRegistry Models { get; }
    public ProfileStore Profiles { get; }
    public ChatStore Chats { get; }
    public ProviderStore Providers { get; }
    public Core.Tools.ToolRegistry Tools { get; }
    public Core.Mcp.McpConfigStore Mcp { get; }
    public PromptPresetStore Prompts { get; }

    /// <summary>Есть доступная к установке новая версия (проверка при запуске).</summary>
    public UpdateInfo? PendingUpdate { get; set; }

    public event EventHandler? UpdateFound;

    /// <summary>Проверка обновлений при запуске: тихо, без сообщений об ошибках.</summary>
    public async System.Threading.Tasks.Task CheckUpdatesInBackgroundAsync()
    {
        var s = Settings.Current;
        if (!s.Network.CheckUpdates || s.Network.OfflineMode) return;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            var info = await UpdateChecker.CheckAsync(Http, CurrentVersion, cts.Token).ConfigureAwait(false);
            if (!info.Available) return;
            PendingUpdate = info;
            Log.Info("Update", "Update available", new { info.LatestTag });
            UpdateFound?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.IOException or Newtonsoft.Json.JsonException or InvalidCastException)
        {
            Log.Info("Update", "Update check failed: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Новая сборка llama.cpp для активного движка (проверка при запуске).</summary>
    public EngineUpdate? PendingEngineUpdate { get; private set; }

    public event EventHandler? EngineUpdateChanged;

    public void SetEngineUpdate(EngineUpdate? update)
    {
        PendingEngineUpdate = update;
        EngineUpdateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Есть ли новая сборка llama.cpp того же бэкенда, что у активного движка.
    /// Сборки Win7-compat проверяются по исходному репозиторию, свои папки не проверяются.
    /// </summary>
    public async System.Threading.Tasks.Task<EngineUpdate?> CheckEngineUpdateAsync(bool respectIgnored, System.Threading.CancellationToken ct)
    {
        var s = Settings.Current;
        var active = Engine.Registry.Active;
        if (s.Network.OfflineMode || active == null || active.IsExternal) return null;
        // Обновления — из того же источника, откуда скачана сборка
        var repo = active.Manifest.SourceRepo ?? (EngineUpdates.IsCompatBuild(active) ? UpdateChecker.Repo : null);
        var releases = await Releases.ListAsync(10, ct, repo, onlyLlamaTags: repo == UpdateChecker.Repo).ConfigureAwait(false);
        var ignored = respectIgnored ? s.Engine.IgnoredUpdateTag : null;
        EngineUpdate? update = null;
        if (active.Modular)
        {
            foreach (var release in releases)
            {
                if (active.Name + "/" + release.Tag == ignored || release.Tag == active.Manifest.Tag) break;
                var expanded = await Releases.ResolvePackagesAsync(release, ct).ConfigureAwait(false);
                update = EngineUpdates.Find(active, new[] { expanded });
                if (update != null) break;
            }
        }
        else update = EngineUpdates.Find(active, releases, ignored);
        if (Engine.Registry.Active?.Id != active.Id) return null;
        SetEngineUpdate(update);
        if (update != null) Log.Info("Engine", "Engine update available", new { current = active.Manifest.Tag, update.Tag, variant = update.Variant.Key });
        return update;
    }

    public async System.Threading.Tasks.Task CheckEngineUpdateInBackgroundAsync()
    {
        if (!Settings.Current.Engine.CheckUpdates) return;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            await CheckEngineUpdateAsync(respectIgnored: true, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.IOException or System.IO.InvalidDataException or Newtonsoft.Json.JsonException or InvalidCastException or FormatException or OverflowException)
        {
            Log.Info("Engine", "Engine update check failed: " + ex.GetBaseException().Message);
        }
    }

    public static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    /// <summary>Подпись настроек публичного API: при их смене сервер перезапускается.</summary>
    private string ApiSignature
    {
        get
        {
            var e = Settings.Current.Engine;
            return e.ExposeApi ? $"api:{e.Port}:{e.ListenAddress}:{e.ApiKeyProtected.GetHashCode()}" : "api:off";
        }
    }

    /// <summary>Публичный API включён — поднять сервер с активной моделью (при запуске программы и по кнопке).</summary>
    /// <summary>
    /// Публичному API нужен постоянный ключ: без него сервер получал бы случайный ключ при каждом запуске,
    /// и сторонний клиент не смог бы подключиться. Если ключа нет (включили правкой файла, очистили поле) — создаём.
    /// </summary>
    public void EnsureApiKey()
    {
        var e = Settings.Current.Engine;
        if (!e.ExposeApi || Secrets.UnprotectOrEmpty(e.ApiKeyProtected).Length > 0) return;
        e.ApiKeyProtected = Secrets.Protect(EngineProcess.NewKey());
        Settings.Save();
        Log.Info("Engine", "Public API key generated");
    }

    public async System.Threading.Tasks.Task<string?> StartPublicApiAsync(System.Threading.CancellationToken ct)
    {
        EnsureApiKey();
        var model = ActiveModel;
        if (model == null) return Localization.L.Get("Chat_NoModel");
        if (Engine.Registry.Active == null) return Localization.L.Get("Chat_NoEngine");
        return await EnsureServerAsync(model, ct).ConfigureAwait(false) ? null : ServerErrorOrHint;
    }

    private System.Threading.Tasks.Task<OfflineChatter.Core.Diagnostics.SysmemFallbackInfo?>? _sysmemFallback;

    /// <summary>
    /// Политика «CUDA - Sysmem Fallback Policy» драйвера NVIDIA (профиль llama-server.exe или глобальный).
    /// null — видеокарты NVIDIA нет. Читается один раз; <paramref name="refresh"/> — перечитать (после смены в панели NVIDIA).
    /// </summary>
    public System.Threading.Tasks.Task<OfflineChatter.Core.Diagnostics.SysmemFallbackInfo?> GetSysmemFallbackAsync(bool refresh = false)
    {
        if (refresh || _sysmemFallback == null)
            _sysmemFallback = System.Threading.Tasks.Task.Run(async () =>
            {
                var hw = await Engine.GetHardwareAsync().ConfigureAwait(false);
                if (!hw.Gpus.Any(g => g.Vendor == GpuVendor.Nvidia)) return (OfflineChatter.Core.Diagnostics.SysmemFallbackInfo?)null;
                var info = OfflineChatter.Core.Diagnostics.NvidiaDriverSettings.ReadSysmemFallback("llama-server.exe", hw.NvidiaDriver);
                Log.Info("Engine", "NVIDIA sysmem fallback policy", new { policy = info.Policy.ToString(), forApp = info.ForApp, raw = info.RawValue, info.Detail, driver = hw.NvidiaDriver });
                return info;
            });
        return _sysmemFallback;
    }

    /// <summary>
    /// Слот llama-server для запроса чата (<paramref name="side"/>=false) или служебного (название): null — сервер
    /// запущен без служебного слота и выбирает сам.
    /// </summary>
    public int? LocalSlot(bool side) => Engine.Server.Options?.SideSlotActive == true
        ? side ? ServerLaunchOptions.SideSlot : ServerLaunchOptions.ChatSlot
        : null;

    /// <summary>Ошибка запуска для показа: без текста от сервера — подсказка, где искать причину (вместо «?»).</summary>
    public string ServerErrorOrHint => ServerErrorText ?? Localization.L.Get("Error_NoDetails");

    internal static string IncompatibleMessage(EngineInstall engine, string reason) =>
        reason == "qwen35" ? Localization.L.F("Runner_Artemis", engine.Name)
            : Localization.L.F("Runner_Incompatible", engine.Name, reason);

    /// <summary>Ошибка последнего запуска сервера; известные причины — своим текстом на языке интерфейса.</summary>
    public string? ServerErrorText
    {
        get
        {
            var srv = Engine.Server;
            if (srv.LastErrorCode == "UnsupportedModel") return IncompatibleMessage(srv.Engine!, srv.LastError!);
            if (srv.LastErrorCode == "InvalidProfile") return Localization.L.F("Runner_Invalid", srv.LastError);
            if (srv.LastErrorCode is "Damaged" or "Memory" or "Disk" or "Missing" or "Family")
                return Localization.L.Get("Runner_Error" + srv.LastErrorCode);
            if (srv.LastErrorCode != "StrictGpu") return srv.LastError;
            var f = srv.Facts;
            return Localization.L.F("Ins_StrictFailed",
                f.OffloadedLayers?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?",
                f.TotalLayers?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?");
        }
    }

    /// <summary>Последние ошибки подключения MCP по имени сервера (для UI).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> McpErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Подключить включённые серверы MCP в фоне (при старте и по кнопке «Перечитать»).</summary>
    public void ConnectMcpServers()
    {
        foreach (var cfg in Mcp.Servers.Where(s => !s.Disabled && (!Settings.Current.Network.OfflineMode || s.Transport == "stdio")))
        {
            if (Tools.Clients.TryGetValue(cfg.Name, out var client) && client.LastError == null) continue;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                using var cts = new System.Threading.CancellationTokenSource(cfg.RequestTimeout);
                try
                {
                    await Tools.ConnectAsync(cfg, cts.Token).ConfigureAwait(false);
                    McpErrors.TryRemove(cfg.Name, out _);
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    McpErrors[cfg.Name] = ex.GetBaseException().Message;
                    Core.Diagnostics.Log.Warn("MCP", "Cannot connect " + cfg.Name, ex);
                    Tools.NotifyChanged();
                }
            });
        }
    }

    /// <summary>HTTP к локальному llama-server: без прокси и без общего таймаута (генерация бывает долгой).</summary>
    public System.Net.Http.HttpClient LocalHttp { get; }

    /// <summary>Клиент чата для ссылки на модель: "local:{id}" или "provider:{pid}:{model}".</summary>
    public async System.Threading.Tasks.Task<(ChatClient? client, string? model, string? error)> ResolveChatClientAsync(string? modelRef, Action<string>? status, System.Threading.CancellationToken ct)
    {
        if (modelRef != null && modelRef.StartsWith("provider:", StringComparison.Ordinal))
        {
            var parts = modelRef.Split(new[] { ':' }, 3);
            var p = Providers.Find(parts.Length > 1 ? parts[1] : null);
            if (p == null) return (null, null, Localization.L.Get("Chat_ProviderMissing"));
            return (CreateProviderClient(p), parts.Length > 2 ? parts[2] : null, null);
        }

        var id = modelRef != null && modelRef.StartsWith("local:", StringComparison.Ordinal) ? modelRef.Substring(6) : null;
        var model = Models.Find(id) ?? ActiveModel;
        if (model == null) return (null, null, Localization.L.Get("Chat_NoModel"));
        if (!model.Exists) return (null, null, Localization.L.F("Chat_ModelMissing", model.Path));
        if (Engine.Registry.Active == null) return (null, null, Localization.L.Get("Chat_NoEngine"));

        if (!(Engine.Server.State == ServerState.Ready && Engine.Server.Options?.ModelPath == model.Path))
            status?.Invoke(Localization.L.F("Chat_StartingModel", model.DisplayName));
        if (!await EnsureServerAsync(model, ct).ConfigureAwait(false))
            return (null, null, Localization.L.F("Chat_ServerFailed", ServerErrorOrHint));
        return (ChatClient.ForLocal(LocalHttp, Engine.Server.BaseUrl + "/v1", Engine.Server.ApiKey, Engine.Server.Engine?.Name ?? "llama.cpp",
            modular: Engine.Server.Engine?.Modular == true), Engine.Server.Options?.Alias, null);
    }
    private string? _runningSignature;
    private readonly System.Threading.SemaphoreSlim _startGate = new(1, 1);

    public LaunchProfile ProfileFor(LocalModel model) =>
        Profiles.Get(model.ProfileId ?? Settings.Current.Models.DefaultProfileId);

    /// <summary>Разрешить профиль для модели на текущем движке и железе (для превью, проверки памяти и запуска).</summary>
    public async System.Threading.Tasks.Task<ResolvedLaunch?> ResolveLaunchAsync(LocalModel model, LaunchProfile profile)
    {
        var engine = Engine.Registry.Active;
        if (engine == null || !model.Exists) return null;
        var hw = await Engine.GetHardwareAsync().ConfigureAwait(false);
        var flags = await Engine.GetFlagsAsync(engine).ConfigureAwait(false);
        var info = await System.Threading.Tasks.Task.Run(() =>
        {
            try { return model.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? GgufReader.ReadFile(model.Path) : null; }
            catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException) { return null; }
        }).ConfigureAwait(false);
        return ProfileResolver.Resolve(profile, model, info, hw, engine, flags);
    }

    /// <summary>
    /// Убедиться, что llama-server запущен с этой моделью и профилем; иначе (пере)запустить.
    /// Возвращает false, если запуск не удался (подробности — в Engine.Server.LastError).
    /// </summary>
    public async System.Threading.Tasks.Task<bool> EnsureServerAsync(LocalModel model, System.Threading.CancellationToken ct)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var profile = ProfileFor(model);
            var signature = model.Path + "|" + model.MmprojPath + "|" + Newtonsoft.Json.JsonConvert.SerializeObject(profile) + "|" + Engine.Registry.Active?.Id + "|" + ApiSignature;
            if (Engine.Server.State == ServerState.Ready && signature == _runningSignature) return true;

            var resolved = await ResolveLaunchAsync(model, profile).ConfigureAwait(false);
            if (resolved == null) return false;
            var images = Settings.Current.Images;
            if (images.ShareVram && !images.ExposeApi && ImageServer.IsRunning && !ImageBusy)
            {
                // Генератор и llama-server на одной видеокарте часто не помещаются вместе
                Log.Info("Images", "Stopping sd-server to free video memory");
                if (!await StopImageServerAsync(ct, onlyIfIdle: true).ConfigureAwait(false)) return false;
            }
            await Engine.StartAsync(resolved.Options, ct).ConfigureAwait(false);
            _runningSignature = Engine.Server.State == ServerState.Ready ? signature : null;
            return Engine.Server.State == ServerState.Ready;
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// Остановить llama-server, не блокируя UI. Сначала прерывает идущий запуск (иначе он держит _startGate
    /// до 10 минут загрузки), затем под тем же замком, что и <see cref="EnsureServerAsync"/>, добивается Stopped.
    /// </summary>
    public async System.Threading.Tasks.Task StopServerAsync()
    {
        await Engine.Server.StopAsync().ConfigureAwait(false);
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _runningSignature = null;
            await Engine.Server.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Папка для скачанных моделей (настраивается, может быть на другом диске).</summary>
    public string ModelsFolder =>
        string.IsNullOrWhiteSpace(Settings.Current.Models.DownloadFolder) ? Paths.Models : Settings.Current.Models.DownloadFolder!;

    public LocalModel? ActiveModel
    {
        get
        {
            var m = Models.Find(Settings.Current.Models.ActiveModelId);
            return m ?? Models.Models.FirstOrDefault(x => x.Exists);
        }
    }
    public JsonlLogger EngineLog { get; }

    /// <summary>Перешифровать все сохранённые секреты в текущем режиме (DPAPI ↔ мастер-пароль).</summary>
    public void ReprotectAllSecrets()
    {
        var s = Settings.Current;
        s.Network.ProxyPasswordProtected = Secrets.Reprotect(s.Network.ProxyPasswordProtected);
        s.Models.HfTokenProtected = Secrets.Reprotect(s.Models.HfTokenProtected);
        s.Engine.ApiKeyProtected = Secrets.Reprotect(s.Engine.ApiKeyProtected);
        s.Images.WebPasswordProtected = Secrets.Reprotect(s.Images.WebPasswordProtected);
        s.Images.ApiKeyProtected = Secrets.Reprotect(s.Images.ApiKeyProtected);
        s.ProviderRelay.KeyProtected = Secrets.Reprotect(s.ProviderRelay.KeyProtected);
        foreach (var p in Providers.Items)
        {
            p.ApiKeyProtected = Secrets.Reprotect(p.ApiKeyProtected);
            if (p.IsChatGpt) p.ChatGptSessionProtected = Secrets.Reprotect(p.ChatGptSessionProtected);
            if (p.IsChatGptLmq && p.LmqAdminTokenProtected != null)
                p.LmqAdminTokenProtected = Secrets.Reprotect(p.LmqAdminTokenProtected);
        }
        Providers.Save();
        Settings.Save();
    }

    private string? _templateFor;
    private string? _chatTemplate;

    /// <summary>
    /// Шаблон чата загруженной модели (/props llama-server) — по нему точнее всего видно, как модель включает
    /// размышления. Кэшируется до перезапуска сервера; null — сервер не запущен или старая версия без поля.
    /// </summary>
    public async System.Threading.Tasks.Task<string?> GetLocalChatTemplateAsync(System.Threading.CancellationToken ct)
    {
        var srv = Engine.Server;
        if (srv.State != ServerState.Ready || srv.Engine?.Modular == true) return null;
        var key = srv.BaseUrl + "|" + srv.StartedAt?.Ticks;
        if (_templateFor == key) return _chatTemplate;
        try
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, srv.BaseUrl + "/props");
            if (!string.IsNullOrEmpty(srv.ApiKey)) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", srv.ApiKey);
            using var resp = await LocalHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var json = Newtonsoft.Json.Linq.JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            _chatTemplate = (string?)json["chat_template"];
            _templateFor = key;
            return _chatTemplate;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or Newtonsoft.Json.JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private LoopbackForwarder? _forwarder;

    /// <summary>
    /// Публичный API на 127.0.0.1: дополнительно слушаем [::1] и пересылаем на сервер — «localhost» в Windows
    /// разрешается сначала в IPv6, и клиенты, которые не пробуют IPv4, иначе получают «ошибку сети».
    /// </summary>
    private void UpdateLoopbackForwarder()
    {
        var srv = Engine.Server;
        var wanted = Settings.Current.Engine.ExposeApi && srv.State == ServerState.Ready && srv.Host == EngineSettings.Loopback;
        if (wanted && _forwarder != null && _forwarderPort == srv.Port) return;
        _forwarder?.Dispose();
        _forwarder = null;
        if (!wanted) return;
        var f = new LoopbackForwarder(srv.Port);
        if (f.Start())
        {
            _forwarder = f;
            _forwarderPort = srv.Port;
        }
    }

    private int _forwarderPort;

    public bool ShuttingDown { get; private set; }

    public void Dispose()
    {
        ShuttingDown = true;
        // MCP-серверы получают свой срок на выход параллельно друг с другом и с остановкой движков, а не по очереди
        var mcpStop = Task.Run(() => Core.Mcp.McpClient.DisposeAll(Tools.Clients.Values.ToArray(), TimeSpan.FromSeconds(3)));
        _webLifetime.Cancel();
        ImageWeb?.Dispose();
        _forwarder?.Dispose();
        _imageProxy?.Dispose();
        CancelImageStartup();
        ImageServer.Dispose();
        Downloads.Flush();
        lock (_relayLock) _providerRelay?.Dispose();
        mcpStop.Wait(TimeSpan.FromSeconds(4));
        Tools.Dispose();
        Engine.Dispose();
        Http.Dispose();
        EngineLog.Dispose();
        ImageLog.Dispose();
    }
}
