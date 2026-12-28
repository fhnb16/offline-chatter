using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Models;
using OfflineChatter.Core.Text;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

/// <summary>Сколько слоёв модели держать в видеопамяти.</summary>
public enum GpuOffloadMode
{
    /// <summary>llama.cpp подбирает сам (--fit) или по оценке программы.</summary>
    Auto,
    /// <summary>Все слои на GPU (-ngl all / 999).</summary>
    All,
    /// <summary>Часть слоёв на GPU, остальные на CPU.</summary>
    Partial,
    /// <summary>Только CPU (-ngl 0).</summary>
    CpuOnly,
}

public sealed record GpuRatioOption(int Percent)
{
    public string Title => Percent.ToString(CultureInfo.CurrentCulture) + " %";
}

/// <summary>Кнопка быстрого значения: «16K» и под ней пояснение (видеопамять или примерный объём текста).</summary>
public sealed record TokenPresetOption(int Value, string Label, string? Detail, bool IsCurrent);

/// <summary>Редактор профилей запуска: параметры, превью командной строки, оценка памяти, сравнение, запуск.</summary>
public sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly DispatcherTimer _previewTimer;
    private bool _loading;

    public ProfilesViewModel(AppServices services)
    {
        _s = services;
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _previewTimer.Tick += async (_, _) =>
        {
            _previewTimer.Stop();
            await UpdatePreviewAsync();
        };
        Reload();
        RebuildTokenOptions();
        _s.Engine.Server.StateChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(() => StartCommand.NotifyCanExecuteChanged()));
    }

    public ObservableCollection<LaunchProfile> Profiles { get; } = new();
    public ObservableCollection<ProfileDifference> Differences { get; } = new();

    public IReadOnlyList<string> FlashAttentionOptions { get; } = new[] { "auto", "on", "off" };
    public IReadOnlyList<string> CacheTypes { get; } = new[] { "", "f16", "q8_0", "q5_1", "q5_0", "q4_1", "q4_0", "f32" };
    public IReadOnlyList<string> ReasoningFormats { get; } = new[] { "deepseek", "none", "auto" };
    /// <summary>Быстрые значения контекста; пояснение — видеопамять при этом размере (если модель и движок известны).</summary>
    public IReadOnlyList<TokenPresetOption> ContextOptions { get; private set; } = Array.Empty<TokenPresetOption>();

    /// <summary>Быстрые значения лимита ответа; пояснение — примерный объём текста.</summary>
    public IReadOnlyList<TokenPresetOption> MaxTokensOptions { get; private set; } = Array.Empty<TokenPresetOption>();

    private Dictionary<int, string> _contextVram = new();
    private int? _resolvedContext;
    private int? _trainedContext;

    private int? ParsedContext => int.TryParse(ContextSize.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    /// <summary>Крупная строка карточки контекста: «16K токенов» или «Авто · сейчас 16K».</summary>
    public string ContextValueText => ParsedContext is { } c
        ? L.F("Tokens_Value", TokenBudget.Short(c))
        : _resolvedContext is { } r ? L.F("Tokens_AutoNow", TokenBudget.Short(r)) : L.Get("Tokens_Auto");

    /// <summary>«≈ 12 000 слов · ≈ 25 страниц истории беседы».</summary>
    public string ContextAmountText
    {
        get
        {
            var c = ParsedContext ?? _resolvedContext;
            return c is { } v ? L.F("Tokens_ContextAmount", TokenBudget.ApproxWords(v).ToString("N0", CultureInfo.CurrentCulture), Pages(v)) : L.Get("Tokens_ContextAutoHint");
        }
    }

    public string MaxTokensValueText => MaxTokens > 0 ? L.F("Tokens_Value", TokenBudget.Short(MaxTokens)) : L.Get("Tokens_Unlimited");

    public string MaxTokensAmountText => MaxTokens > 0
        ? L.F("Tokens_AnswerAmount", TokenBudget.ApproxWords(MaxTokens).ToString("N0", CultureInfo.CurrentCulture), Pages(MaxTokens))
        : L.Get("Tokens_UnlimitedHint");

    private static string Pages(int tokens) => TokenBudget.ApproxPages(tokens).ToString("0.#", CultureInfo.CurrentCulture);

    /// <summary>Предупреждение о сочетании контекста и лимита ответа; null — всё в порядке.</summary>
    public string? BudgetWarning
    {
        get
        {
            var w = TokenBudget.Check(ParsedContext ?? _resolvedContext ?? 0, MaxTokens, _trainedContext);
            return w == TokenBudgetWarning.None ? null : L.F("Tokens_Warn_" + w,
                TokenBudget.Short(ParsedContext ?? _resolvedContext ?? 0), TokenBudget.Short(Math.Max(0, MaxTokens)), _trainedContext is { } t ? TokenBudget.Short(t) : "?");
        }
    }

    private void RebuildTokenOptions()
    {
        var ctx = ParsedContext;
        ContextOptions = TokenBudget.ContextPresets.Select(v => new TokenPresetOption(v,
            v == 0 ? L.Get("Tokens_AutoShort") : TokenBudget.Short(v),
            v == 0 ? L.Get("Tokens_AutoDetail") : _contextVram.TryGetValue(v, out var vram) ? vram : L.F("Tokens_WordsDetail", TokenBudget.ApproxWords(v).ToString("N0", CultureInfo.CurrentCulture)),
            v == 0 ? ctx == null : ctx == v)).ToList();
        MaxTokensOptions = TokenBudget.MaxTokensPresets.Select(v => new TokenPresetOption(v,
            v < 0 ? L.Get("Tokens_UnlimitedShort") : TokenBudget.Short(v),
            v < 0 ? L.Get("Tokens_UnlimitedDetail") : L.F("Tokens_WordsDetail", TokenBudget.ApproxWords(v).ToString("N0", CultureInfo.CurrentCulture)),
            v < 0 ? MaxTokens <= 0 : MaxTokens == v)).ToList();
        OnPropertyChanged(nameof(ContextOptions));
        OnPropertyChanged(nameof(MaxTokensOptions));
        OnPropertyChanged(nameof(ContextValueText));
        OnPropertyChanged(nameof(ContextAmountText));
        OnPropertyChanged(nameof(MaxTokensValueText));
        OnPropertyChanged(nameof(MaxTokensAmountText));
        OnPropertyChanged(nameof(BudgetWarning));
    }

    partial void OnContextSizeChanged(string value) => RebuildTokenOptions();
    partial void OnMaxTokensChanged(int value) => RebuildTokenOptions();

    [RelayCommand]
    private void SetMaxTokens(int value) => MaxTokens = value <= 0 ? -1 : value;

    [ObservableProperty] private LaunchProfile? _selected;
    [ObservableProperty] private LaunchProfile? _compareWith;

    // ----- редактируемые поля (строки: пусто = «авто») -----
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _contextSize = string.Empty;
    [ObservableProperty] private string _gpuLayers = string.Empty;
    [ObservableProperty] private string _threads = string.Empty;
    [ObservableProperty] private string _batchSize = string.Empty;
    [ObservableProperty] private string _uBatchSize = string.Empty;
    [ObservableProperty] private string _parallel = "1";
    [ObservableProperty] private string _flashAttention = "auto";
    [ObservableProperty] private string _cacheTypeK = string.Empty;
    [ObservableProperty] private string _cacheTypeV = string.Empty;
    [ObservableProperty] private bool _mlock;
    [ObservableProperty] private bool _noMmap;
    [ObservableProperty] private bool _useFit = true;
    [ObservableProperty] private string _reasoningFormat = "deepseek";
    [ObservableProperty] private string _draftModelPath = string.Empty;
    [ObservableProperty] private string _extraArgs = string.Empty;
    [ObservableProperty] private double _temperature = 0.7;
    [ObservableProperty] private double _topP = 0.95;
    [ObservableProperty] private int _topK = 40;
    [ObservableProperty] private double _minP = 0.05;
    [ObservableProperty] private double _repeatPenalty = 1.0;
    [ObservableProperty] private int _maxTokens = -1;

    [ObservableProperty] private string? _preview;
    [ObservableProperty] private string? _estimateText;
    [ObservableProperty] private string? _contextInfoText;
    [ObservableProperty] private FitVerdict _verdict = FitVerdict.Fits;
    [ObservableProperty] private string? _skippedText;
    [ObservableProperty] private bool _isDefaultForAll;

    public string ActiveModelName => _s.ActiveModel?.DisplayName ?? L.Get("Model_NotSelected");

    // ----- GPU: слои в видеопамяти -----
    private HardwareInfo? _hw;
    private int? _blockCount;
    private long _modelSize;

    public IReadOnlyList<GpuOffloadMode> GpuModes { get; } = Enum.GetValues(typeof(GpuOffloadMode)).Cast<GpuOffloadMode>().ToList();
    public IReadOnlyList<GpuRatioOption> GpuRatios { get; } = new[] { new GpuRatioOption(25), new GpuRatioOption(50), new GpuRatioOption(75) };

    [ObservableProperty] private GpuOffloadMode _gpuMode;
    [ObservableProperty] private bool _strictGpu;

    public bool IsGpuEngine => _s.Engine.Registry.Active is not { Manifest.Backend: EngineBackend.Cpu };
    public bool IsAutoMode => GpuMode == GpuOffloadMode.Auto;
    public bool IsAllMode => GpuMode == GpuOffloadMode.All;
    public bool IsPartialMode => GpuMode == GpuOffloadMode.Partial;

    /// <summary>Слоёв, которые llama.cpp может выгрузить: блоки модели + выходной слой.</summary>
    public int LayerCount => _blockCount is { } b ? b + 1 : Math.Max(ParsedGpuLayers ?? 0, 100);
    public bool HasLayerCount => _blockCount != null;

    private int? ParsedGpuLayers => int.TryParse(GpuLayers.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    public double GpuLayersSlider
    {
        get => ParsedGpuLayers is { } n and > 0 ? n : 1;
        set => GpuLayers = Math.Max(1, (int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
    }

    public string GpuLayersText
    {
        get
        {
            var n = ParsedGpuLayers is { } v and > 0 ? v : 1;
            if (!HasLayerCount) return L.F("Profiles_GpuLayersN", n);
            var pct = (int)Math.Round(100.0 * Math.Min(n, LayerCount) / LayerCount);
            return L.F("Profiles_GpuLayersOf", n, LayerCount, pct);
        }
    }

    public string GpuModeHint
    {
        get
        {
            if (!IsGpuEngine) return L.Get("Profiles_GpuHint_CpuEngine");
            var hint = L.Get("Profiles_GpuHint_" + GpuMode);
            if (GpuMode == GpuOffloadMode.Partial && _blockCount is { } b && b > 0 && _modelSize > 0)
                hint += " " + L.F("Profiles_GpuPerLayer", Units.FormatBytes(_modelSize / (b + 1)));
            return hint;
        }
    }

    public bool ShowStrictHint => IsAllMode && StrictGpu;

    // ----- драйвер NVIDIA: перенос видеопамяти в ОЗУ -----
    private Core.Diagnostics.SysmemFallbackInfo? _sysmem;

    /// <summary>«Sysmem fallback: разрешён (по умолчанию драйвера)»; null — видеокарты NVIDIA нет.</summary>
    public string? SysmemText => _sysmem is { } s
        ? L.F("Profiles_Sysmem", ServerInsightViewModel.SysmemText(s, _s.Engine.Registry.Active?.Manifest.Backend))
        : null;

    /// <summary>Перенос разрешён, а сборка CUDA — при нехватке видеопамяти скорость молча упадёт.</summary>
    public bool SysmemWarn => _sysmem?.FallbackAllowed == true && _s.Engine.Registry.Active?.Manifest.Backend == EngineBackend.Cuda;

    [RelayCommand]
    private async Task RefreshSysmemAsync()
    {
        _sysmem = await _s.GetSysmemFallbackAsync(refresh: true);
        OnPropertyChanged(nameof(SysmemText));
        OnPropertyChanged(nameof(SysmemWarn));
    }

    partial void OnGpuModeChanged(GpuOffloadMode value)
    {
        OnPropertyChanged(nameof(IsAutoMode));
        OnPropertyChanged(nameof(IsAllMode));
        OnPropertyChanged(nameof(IsPartialMode));
        OnPropertyChanged(nameof(GpuModeHint));
        OnPropertyChanged(nameof(ShowStrictHint));
        if (_loading) return;
        GpuLayers = value switch
        {
            GpuOffloadMode.Auto => string.Empty,
            GpuOffloadMode.All => "-1",
            GpuOffloadMode.CpuOnly => "0",
            _ => ParsedGpuLayers is { } n and > 0 && n < LayerCount ? GpuLayers : Math.Max(1, LayerCount / 2).ToString(CultureInfo.InvariantCulture),
        };
    }

    partial void OnStrictGpuChanged(bool value) => OnPropertyChanged(nameof(ShowStrictHint));

    partial void OnGpuLayersChanged(string value)
    {
        OnPropertyChanged(nameof(GpuLayersSlider));
        OnPropertyChanged(nameof(GpuLayersText));
    }

    [RelayCommand]
    private void SetGpuRatio(GpuRatioOption? ratio)
    {
        if (ratio == null) return;
        GpuMode = GpuOffloadMode.Partial;
        var n = (int)Math.Round(LayerCount * ratio.Percent / 100.0);
        GpuLayers = Math.Max(1, Math.Min(LayerCount - 1, n)).ToString(CultureInfo.InvariantCulture);
    }

    private static GpuOffloadMode ModeOf(int? ngl) => ngl switch
    {
        null => GpuOffloadMode.Auto,
        < 0 or >= 99 => GpuOffloadMode.All,
        0 => GpuOffloadMode.CpuOnly,
        _ => GpuOffloadMode.Partial,
    };

    // ----- CPU: потоки -----
    public int MaxThreads => _hw is { LogicalCores: > 0 } h ? h.LogicalCores : Environment.ProcessorCount;
    public int PhysicalCores => _hw is { PhysicalCores: > 0 } h ? h.PhysicalCores : MaxThreads;

    private int? ParsedThreads => int.TryParse(Threads.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    /// <summary>0 — авто (по числу физических ядер).</summary>
    public double ThreadsSlider
    {
        get => ParsedThreads ?? 0;
        set => Threads = value < 0.5 ? string.Empty : ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
    }

    public string ThreadsText => ParsedThreads is { } n ? L.F("Profiles_ThreadsOf", n, MaxThreads) : L.F("Profiles_ThreadsAuto", PhysicalCores);

    public string? ThreadsWarning => ParsedThreads is { } n && n > PhysicalCores ? L.F("Profiles_ThreadsOverPhysical", PhysicalCores) : null;

    partial void OnThreadsChanged(string value)
    {
        OnPropertyChanged(nameof(ThreadsSlider));
        OnPropertyChanged(nameof(ThreadsText));
        OnPropertyChanged(nameof(ThreadsWarning));
    }

    /// <summary>Свойства только для показа: их изменение не сохраняет профиль.</summary>
    private static readonly HashSet<string> DisplayOnly = new(StringComparer.Ordinal)
    {
        nameof(Runner), nameof(IsModular), nameof(Topology), nameof(Preview), nameof(EstimateText), nameof(ContextInfoText), nameof(ContextOptions), nameof(Verdict), nameof(SkippedText), nameof(Selected), nameof(CompareWith),
        nameof(IsDefaultForAll), nameof(ActiveModelName), nameof(IsGpuEngine), nameof(IsAutoMode), nameof(IsAllMode),
        nameof(IsPartialMode), nameof(LayerCount), nameof(HasLayerCount), nameof(GpuLayersSlider), nameof(GpuLayersText),
        nameof(GpuModeHint), nameof(ShowStrictHint), nameof(MaxThreads), nameof(PhysicalCores), nameof(ThreadsSlider),
        nameof(ThreadsText), nameof(ThreadsWarning), nameof(GpuMode), nameof(SysmemText), nameof(SysmemWarn),
        nameof(MaxTokensOptions), nameof(ContextValueText), nameof(ContextAmountText), nameof(MaxTokensValueText),
        nameof(MaxTokensAmountText), nameof(BudgetWarning),
    };

    public ModularProfileEditor? Runner { get; private set; }
    public bool IsModular => Runner != null;
    [ObservableProperty] private string? _topology;
    private Task<string?>? _topologyTask;

    private async Task RefreshTopologyAsync()
    {
        _topologyTask ??= Task.Run(() => GpuTopology.ReadAsync(CancellationToken.None));
        var result = await _topologyTask;
        if (_s.Engine.Registry.Active?.Manifest.Backend == EngineBackend.Cuda) Topology = result;
    }
    private (string? engine, LaunchProfile? profile) _editor;

    private void RefreshEditor()
    {
        var engine = _s.Engine.Registry.Active;
        if (_editor == (engine?.Id, Selected)) return;
        _editor = (engine?.Id, Selected);
        Runner = engine?.Modular == true && Selected != null ? new ModularProfileEditor(engine, Selected, SaveModular) : null;
        Topology = null;
        if (IsModular && engine?.Manifest.Backend == EngineBackend.Cuda) _ = RefreshTopologyAsync();
        OnPropertyChanged(nameof(Runner));
        OnPropertyChanged(nameof(IsModular));
        StartCommand.NotifyCanExecuteChanged();
    }

    private void SaveModular()
    {
        if (_loading || Selected == null) return;
        _s.Profiles.Save(Selected);
        RefreshDiff();
        SchedulePreview();
    }

    private void Reload(string? selectId = null)
    {
        Profiles.Clear();
        foreach (var p in _s.Profiles.List()) Profiles.Add(p);
        Selected = Profiles.FirstOrDefault(p => p.Id == (selectId ?? _s.Settings.Current.Models.DefaultProfileId)) ?? Profiles.FirstOrDefault();
    }

    partial void OnSelectedChanged(LaunchProfile? value)
    {
        RefreshEditor();
        if (value == null) return;
        _loading = true;
        string S(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        Name = value.Name;
        ContextSize = S(value.ContextSize);
        GpuMode = ModeOf(value.GpuLayers);
        // Старые профили с 99 / 999 — это «все слои»
        GpuLayers = GpuMode == GpuOffloadMode.All ? "-1" : S(value.GpuLayers);
        StrictGpu = value.StrictGpu;
        Threads = S(value.Threads);
        BatchSize = S(value.BatchSize);
        UBatchSize = S(value.UBatchSize);
        Parallel = S(value.Parallel);
        FlashAttention = value.FlashAttention;
        CacheTypeK = value.CacheTypeK ?? string.Empty;
        CacheTypeV = value.CacheTypeV ?? string.Empty;
        Mlock = value.Mlock;
        NoMmap = value.NoMmap;
        UseFit = value.UseFit;
        ReasoningFormat = value.ReasoningFormat ?? "none";
        DraftModelPath = value.DraftModelPath ?? string.Empty;
        ExtraArgs = value.ExtraArgs ?? string.Empty;
        Temperature = value.Sampling.Temperature;
        TopP = value.Sampling.TopP;
        TopK = value.Sampling.TopK;
        MinP = value.Sampling.MinP;
        RepeatPenalty = value.Sampling.RepeatPenalty;
        MaxTokens = value.Sampling.MaxTokens;
        IsDefaultForAll = _s.Settings.Current.Models.DefaultProfileId == value.Id;
        _loading = false;
        RefreshDiff();
        SchedulePreview();
    }

    partial void OnCompareWithChanged(LaunchProfile? value) => RefreshDiff();

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading || Selected == null) return;
        if (e.PropertyName == null || DisplayOnly.Contains(e.PropertyName)) return;
        Apply(Selected);
        _s.Profiles.Save(Selected);
        RefreshDiff();
        SchedulePreview();
    }

    partial void OnIsDefaultForAllChanged(bool value)
    {
        if (_loading || Selected == null || !value) return;
        _s.Settings.Current.Models.DefaultProfileId = Selected.Id;
        _s.Settings.Save();
    }

    private void Apply(LaunchProfile p)
    {
        static int? I(string s) => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        p.Name = string.IsNullOrWhiteSpace(Name) ? p.Name : Name.Trim();
        p.ContextSize = I(ContextSize);
        p.GpuLayers = I(GpuLayers);
        p.StrictGpu = StrictGpu && GpuMode == GpuOffloadMode.All;
        p.Threads = I(Threads);
        p.BatchSize = I(BatchSize);
        p.UBatchSize = I(UBatchSize);
        p.Parallel = I(Parallel);
        p.FlashAttention = FlashAttention;
        p.CacheTypeK = string.IsNullOrEmpty(CacheTypeK) ? null : CacheTypeK;
        p.CacheTypeV = string.IsNullOrEmpty(CacheTypeV) ? null : CacheTypeV;
        p.Mlock = Mlock;
        p.NoMmap = NoMmap;
        p.UseFit = UseFit;
        p.ReasoningFormat = ReasoningFormat == "none" ? null : ReasoningFormat;
        p.DraftModelPath = string.IsNullOrWhiteSpace(DraftModelPath) ? null : DraftModelPath.Trim();
        p.ExtraArgs = string.IsNullOrWhiteSpace(ExtraArgs) ? null : ExtraArgs.Trim();
        p.Sampling.Temperature = Temperature;
        p.Sampling.TopP = TopP;
        p.Sampling.TopK = TopK;
        p.Sampling.MinP = MinP;
        p.Sampling.RepeatPenalty = RepeatPenalty;
        p.Sampling.MaxTokens = MaxTokens;
    }

    private void RefreshDiff()
    {
        Differences.Clear();
        if (Selected == null || CompareWith == null || CompareWith.Id == Selected.Id) return;
        foreach (var d in ProfileDiff.Compare(Selected, CompareWith)) Differences.Add(d);
    }

    private void SchedulePreview()
    {
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    public async Task UpdatePreviewAsync()
    {
        RefreshEditor();
        OnPropertyChanged(nameof(ActiveModelName));
        if (_hw == null)
        {
            _hw = await _s.Engine.GetHardwareAsync();
            OnPropertyChanged(nameof(MaxThreads));
            OnPropertyChanged(nameof(PhysicalCores));
            OnThreadsChanged(Threads);
        }
        OnPropertyChanged(nameof(IsGpuEngine));
        OnPropertyChanged(nameof(GpuModeHint));
        _sysmem ??= await _s.GetSysmemFallbackAsync();
        OnPropertyChanged(nameof(SysmemText));
        OnPropertyChanged(nameof(SysmemWarn));
        var model = _s.ActiveModel;
        if (Selected == null || model == null || _s.Engine.Registry.Active == null)
        {
            Preview = L.Get(model == null ? "Profiles_NoModel" : "Profiles_NoEngine");
            EstimateText = null;
            ContextInfoText = null;
            _contextVram = new Dictionary<int, string>();
            _resolvedContext = null;
            _trainedContext = model?.ContextLength;
            RebuildTokenOptions();
            SkippedText = null;
            return;
        }
        var resolved = await _s.ResolveLaunchAsync(model, Selected);
        if (resolved == null)
        {
            Preview = L.Get("Profiles_NoModel");
            ContextInfoText = null;
            _contextVram = new Dictionary<int, string>();
            _resolvedContext = null;
            RebuildTokenOptions();
            return;
        }
        if (_blockCount != resolved.Info?.BlockCount || _modelSize != model.SizeBytes)
        {
            _blockCount = resolved.Info?.BlockCount;
            _modelSize = model.SizeBytes;
            OnPropertyChanged(nameof(LayerCount));
            OnPropertyChanged(nameof(HasLayerCount));
            OnPropertyChanged(nameof(GpuModeHint));
            OnGpuLayersChanged(GpuLayers);
        }
        var engine = _s.Engine.Registry.Active;
        if (engine == null) return;
        if (engine.Modular)
        {
            _contextVram = new Dictionary<int, string>();
            _resolvedContext = resolved.Options.ContextSize;
            _trainedContext = model.ContextLength;
            RebuildTokenOptions();
            EstimateText = null;
            ContextInfoText = null;
            SkippedText = resolved.Options.IncompatibleModel is { } reason ? AppServices.IncompatibleMessage(engine, reason) : null;
            try { Preview = ModularLaunch.Create(engine, resolved.Options, "127.0.0.1", 8080).Preview; }
            catch (System.IO.InvalidDataException ex) { Preview = null; SkippedText = L.F("Runner_Invalid", ex.Message); }
            return;
        }
        var flags = await _s.Engine.GetFlagsAsync(engine);
        var skipped = new List<string>();
        var args = resolved.Options.BuildArgs("127.0.0.1", 8080, null, flags, skipped);
        Preview = "llama-server.exe " + ServerLaunchOptions.JoinCommandLine(args);
        SkippedText = skipped.Count > 0 ? L.F("Profiles_Skipped", string.Join(", ", skipped)) : null;
        var e = resolved.Estimate;
        Verdict = resolved.Verdict;
        var gpuLayers = resolved.Options.GpuLayers ?? -1;
        var maxContext = resolved.Info?.ContextLength is > 0 and var trainedContext ? trainedContext : (int?)null;
        var vram = _hw?.BestGpu?.DedicatedMemory ?? 0;
        // Под каждой кнопкой контекста — сколько видеопамяти займут слои и KV-кэш при этом размере
        _contextVram = new Dictionary<int, string>();
        foreach (var context in TokenBudget.ContextPresets.Where(c => c > 0))
        {
            var estimate = MemoryEstimator.Estimate(resolved.Info, model.SizeBytes, context, CacheTypeK, CacheTypeV,
                gpuLayers, e.Mmproj, resolved.Options.Parallel ?? 1);
            var amount = estimate.Vram > 0 ? L.F("Tokens_VramDetail", Units.FormatBytes(estimate.Vram)) : L.F("Tokens_RamDetail", Units.FormatBytes(estimate.Total));
            if (maxContext is { } mc && context > mc) amount += " · " + L.Get("Tokens_AboveTrained");
            _contextVram[context] = amount;
        }
        _resolvedContext = resolved.Options.ContextSize;
        _trainedContext = maxContext;
        RebuildTokenOptions();
        var currentContext = resolved.Options.ContextSize ?? 0;
        var extraCacheTokens = EstimateAdditionalCacheTokens(resolved.Info, model.SizeBytes, currentContext, maxContext,
            vram, e.Vram, gpuLayers, CacheTypeK, CacheTypeV, e.Mmproj, resolved.Options.Parallel ?? 1);
        ContextInfoText = L.F("Profiles_ContextInfo",
            maxContext?.ToString("N0", CultureInfo.CurrentCulture) ?? L.Get("Profiles_ContextUnknown"),
            e.Vram > 0 ? Units.FormatBytes(e.Vram) : L.Get("Profiles_ContextVramUnknown"),
            extraCacheTokens is { } tokens ? tokens.ToString("N0", CultureInfo.CurrentCulture) : L.Get("Profiles_ContextRoomUnknown"));
        EstimateText = L.F("Profiles_Estimate", Units.FormatBytes(e.Total), Units.FormatBytes(e.Weights), Units.FormatBytes(e.KvCache),
                           Units.FormatBytes(e.Vram), resolved.Options.ContextSize ?? 0) +
                       " · " + L.Get("Enum_FitVerdict_" + resolved.Verdict) +
                       (resolved.Notes.Count > 0 ? " (" + string.Join("; ", resolved.Notes) + ")" : string.Empty);
    }

    private static long? EstimateAdditionalCacheTokens(GgufInfo? info, long modelBytes, int context, int? trainedContext,
        long totalVram, long usedVram, int gpuLayers, string? cacheTypeK, string? cacheTypeV, long mmprojBytes, int parallel)
    {
        if (totalVram <= 0 || usedVram <= 0 || context <= 0) return null;
        var next = MemoryEstimator.Estimate(info, modelBytes, context + 1024, cacheTypeK, cacheTypeV, gpuLayers, mmprojBytes, parallel);
        var current = MemoryEstimator.Estimate(info, modelBytes, context, cacheTypeK, cacheTypeV, gpuLayers, mmprojBytes, parallel);
        var per1024 = next.Vram - current.Vram;
        if (per1024 <= 0) return null;
        var available = Math.Max(0, totalVram - usedVram);
        var tokens = (long)(available * (1024.0 / per1024));
        return trainedContext is { } limit ? Math.Min(tokens, Math.Max(0, limit - context)) : tokens;
    }

    [RelayCommand]
    private void SetContextPreset(int contextSize) =>
        ContextSize = contextSize <= 0 ? string.Empty : contextSize.ToString(CultureInfo.InvariantCulture);

    [RelayCommand]
    private void CopyAsBat()
    {
        var engine = _s.Engine.Registry.Active;
        if (Preview == null || engine == null || !Preview.StartsWith("llama-server", StringComparison.Ordinal)) return;
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("rem Offline Chatter — " + (Selected?.Name ?? string.Empty));
        sb.AppendLine("cd /d " + ServerLaunchOptions.Quote(engine.Directory));
        sb.AppendLine(Preview);
        sb.AppendLine("pause");
        Clipboard.SetText(sb.ToString());
    }

    [RelayCommand]
    private void SaveAsNew()
    {
        if (Selected == null) return;
        var copy = Selected.Clone();
        copy.Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        copy.BuiltIn = false;
        copy.Name = Selected.Name + " (" + L.Get("Profiles_Copy") + ")";
        _s.Profiles.Save(copy);
        Reload(copy.Id);
    }

    [RelayCommand]
    private void ResetOrDelete()
    {
        if (Selected == null) return;
        if (Selected.BuiltIn)
        {
            _s.Profiles.Reset(Selected.Id);
            Reload(Selected.Id);
        }
        else
        {
            _s.Profiles.Delete(Selected);
            Reload();
        }
    }

    private bool CanStart() => _s.ActiveModel != null && _s.Engine.Registry.Active != null &&
                               _s.Engine.Server.State is not (ServerState.Starting or ServerState.Loading);

    /// <summary>Запуск или перезапуск сервера с активной моделью и этим профилем.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var model = _s.ActiveModel;
        if (model == null || Selected == null) return;
        model.ProfileId = Selected.Id;
        _s.Models.AddOrUpdate(model);
        await _s.StopServerAsync();
        await _s.EnsureServerAsync(model, CancellationToken.None);
    }
}
