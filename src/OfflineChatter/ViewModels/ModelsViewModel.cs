using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Models;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using OfflineChatter.Core.Text;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class LocalModelItem : ObservableObject
{
    public LocalModelItem(LocalModel model, bool active)
    {
        Model = model;
        _isActive = active;
    }

    public LocalModel Model { get; }
    public string Title => Model.DisplayName;
    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Model.Parameters is { } p) parts.Add(HfClient.FormatParams(p));
            if (Model.Quant != null) parts.Add(Model.Quant);
            parts.Add(Units.FormatBytes(Model.SizeBytes));
            if (Model.ContextLength is { } c) parts.Add(L.F("Models_Ctx", c / 1024 + "K"));
            if (Model.HfRepo != null) parts.Add(Model.HfRepo);
            return string.Join(" · ", parts);
        }
    }
    public string Path => Model.Path;
    public bool Exists => Model.Exists;
    public bool HasVision => Model.HasVision;

    [ObservableProperty] private bool _isActive;
}

public sealed class QuantItem
{
    public QuantItem(HfQuantGroup group, string estimate, FitVerdict verdict, bool recommended, string? recommendedHint = null)
    {
        Group = group;
        Estimate = estimate;
        Verdict = verdict;
        Recommended = recommended;
        RecommendedHint = recommendedHint;
    }

    /// <summary>Почему этот квант предложен: помещается в N памяти с запасом на контекст.</summary>
    public string? RecommendedHint { get; }

    public HfQuantGroup Group { get; }
    public string Name => Group.Quant?.Name ?? (Group.Key is "Nano" or "SQ-96" ? Group.Key : System.IO.Path.GetFileName(Group.Primary.Path));
    public string Size => Units.FormatBytes(Group.Size) + (Group.IsSharded ? " · " + L.F("Models_Shards", Group.Files.Count) : string.Empty);
    public string Tier => Group.Quant != null ? L.Get("Quant_Tier_" + Group.Quant.Tier) : string.Empty;
    public string Estimate { get; }
    public FitVerdict Verdict { get; }
    public bool Recommended { get; }
}

/// <summary>Раздел «Модели»: свои модели (любые пути), поиск на Hugging Face, выбор кванта, загрузка.</summary>
public sealed partial class ModelsViewModel : PageViewModel
{
    private const int EstimateContext = 8192;
    private readonly AppServices _s;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _detailsCts;
    private HardwareInfo? _hw;

    public ModelsViewModel(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        main.Downloads.Updated += (_, _) =>
        {
            RefreshSelectedDownload();
            RefreshKitDownloads();
        };
        _s.Models.Changed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshLocal));
        _s.ImageModels.Changed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshImageModels));
        _s.ImageSetupChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshImageModels));
        RefreshLocal();
        InitImages();
    }

    public MainViewModel Main => _main;

    public override PageKind Kind => PageKind.Models;

    public DownloadsViewModel Downloads => _main.Downloads;

    // ---------- Загрузка выбранной модели (полоса прямо под кнопкой «Скачать») ----------

    private string? SelectedGroup => SelectedResult == null ? null : (IsImageResult ? "image-model:" : "model:") + SelectedResult.Id;

    [ObservableProperty] private DownloadSummary? _selectedDownload;

    public bool IsSelectedDownloading => SelectedDownload is { Active: true };

    partial void OnSelectedDownloadChanged(DownloadSummary? value)
    {
        OnPropertyChanged(nameof(IsSelectedDownloading));
        DownloadCommand.NotifyCanExecuteChanged();
        DownloadImageCommand.NotifyCanExecuteChanged();
    }

    private void RefreshSelectedDownload() => SelectedDownload = SelectedGroup is { } g ? Downloads.Summarize(g) : null;

    [RelayCommand]
    private void CancelSelectedDownload()
    {
        if (SelectedGroup is { } g) Downloads.CancelGroup(g);
        RefreshSelectedDownload();
    }

    [RelayCommand]
    private void PauseSelectedDownload()
    {
        if (SelectedGroup is { } g) Downloads.PauseOrResumeGroup(g);
        RefreshSelectedDownload();
    }

    public ObservableCollection<LocalModelItem> LocalModels { get; } = new();
    public ObservableCollection<HfModelSummary> Results { get; } = new();
    public ObservableCollection<QuantItem> Quants { get; } = new();

    public IReadOnlyList<HfSort> SortOptions { get; } = Enum.GetValues(typeof(HfSort)).Cast<HfSort>().ToList();

    public string DefaultRepo => HfClient.DefaultModelRepo;
    public bool HasLocalModels => LocalModels.Count > 0;
    public string DownloadFolder => _s.ModelsFolder;
    public bool HasHfToken => !string.IsNullOrEmpty(_s.Settings.Current.Models.HfTokenProtected);

    /// <summary>Вкладка страницы: 0 — мои модели, 1 — поиск, 2 — изображения.</summary>
    [ObservableProperty] private int _selectedTabIndex;

    [ObservableProperty] private string _searchText = string.Empty;

    /// <summary>Задачи для фильтра поиска (pipeline_tag на Hugging Face).</summary>
    public IReadOnlyList<HfTask> Tasks { get; } = Enum.GetValues(typeof(HfTask)).Cast<HfTask>().ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TaskHint), nameof(TaskRuntime), nameof(IsImageTask), nameof(IsUnsupportedTask))]
    private HfTask _searchTask = HfTask.Chat;

    /// <summary>Только репозитории с GGUF. Для изображений по умолчанию выключено: stable-diffusion.cpp читает и safetensors.</summary>
    [ObservableProperty] private bool _ggufOnly = true;

    public HfRuntime TaskRuntime => HfTasks.RuntimeFor(SearchTask);
    public bool IsImageTask => TaskRuntime == HfRuntime.StableDiffusion;
    public bool IsUnsupportedTask => TaskRuntime == HfRuntime.None;
    public string TaskHint => L.Get("Models_TaskHint_" + SearchTask);

    [ObservableProperty] private bool _fitsOnly = true;
    [ObservableProperty] private HfSort _sort = HfSort.Downloads;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string? _searchError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private HfModelSummary? _selectedResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand))]
    private QuantItem? _selectedQuant;

    [ObservableProperty] private bool _isLoadingDetails;
    [ObservableProperty] private string? _detailsError;
    [ObservableProperty] private string? _readme;
    [ObservableProperty] private string? _mmprojInfo;
    [ObservableProperty] private bool _includeMmproj = true;
    [ObservableProperty] private string? _scanStatus;

    private HfRepoFiles? _files;

    public bool HasSelection => SelectedResult != null;
    public bool HasMmproj => _files?.PreferredMmproj != null;

    public override void OnNavigatedTo()
    {
        RefreshLocal();
        var engine = _s.Engine.Registry.Active;
        var changed = engine?.Id != _lastEngine;
        if (changed) UseEngine(engine);
        if (changed || (Results.Count == 0 && !IsSearching)) _ = SearchAsync();
    }

    private void RefreshLocal()
    {
        var active = _s.ActiveModel;
        var engine = _s.Engine.Registry.Active;
        LocalWarning = engine?.Modular == true
            ? active != null && ModularCatalog.Incompatibility(engine, active) is { } reason ? AppServices.IncompatibleMessage(engine, reason)
                : L.F("Catalog_Active", engine.DisplayName)
            : null;
        LocalModels.Clear();
        foreach (var m in _s.Models.Models.OrderByDescending(m => m.AddedAt))
            LocalModels.Add(new LocalModelItem(m, active?.Id == m.Id));
        OnPropertyChanged(nameof(HasLocalModels));
        _main.Chat.RefreshModels();
    }

    // ---------------- Свои модели ----------------

    /// <summary>Выбрать GGUF-файл на любом диске — он не копируется, в models.json сохраняется путь.</summary>
    [RelayCommand]
    private async Task AddLocalAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.Get("Models_PickFile"),
            Filter = _s.Engine.Registry.Active?.Modular == true
                ? "GGUF, Strata, SafeTensors, JSON|*.gguf;*.strata;consolidated*.safetensors;*.json" : "GGUF (*.gguf)|*.gguf",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FileNames.Where(f => !QuantCatalog.IsMmproj(f) && !ModularCatalog.IsAuxiliary(f)))
        {
            var model = await Task.Run(() => ModelRegistry.Describe(f, ModelSource.LocalFile));
            model = _s.Models.AddOrUpdate(model);
            if (_s.Settings.Current.Models.ActiveModelId == null) SetActiveModel(model);
        }
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        ScanStatus = L.Get("Models_Scanning");
        var roots = LocalScanner.DefaultRoots(_s.ModelsFolder).Concat(_s.Settings.Current.Models.ScanFolders).ToList();
        var found = await Task.Run(() => LocalScanner.Scan(roots));
        var added = 0;
        foreach (var f in found)
        {
            if (_s.Models.FindByPath(f) != null) continue;
            var model = await Task.Run(() => ModelRegistry.Describe(f, ModelSource.Scanned));
            _s.Models.AddOrUpdate(model);
            added++;
        }
        ScanStatus = L.F("Models_ScanDone", found.Count, added);
    }

    [RelayCommand]
    private void AddScanFolder()
    {
        var dir = Dialogs.PickFolder(L.Get("Models_PickScanFolder"));
        if (dir == null) return;
        if (!_s.Settings.Current.Models.ScanFolders.Contains(dir, StringComparer.OrdinalIgnoreCase))
        {
            _s.Settings.Current.Models.ScanFolders.Add(dir);
            _s.Settings.Save();
        }
        _ = ScanAsync();
    }

    [RelayCommand]
    private void UseModel(LocalModelItem item)
    {
        SetActiveModel(item.Model);
        _main.Navigate(PageKind.Chat);
    }

    private void SetActiveModel(LocalModel m)
    {
        _s.Settings.Current.Models.ActiveModelId = m.Id;
        _s.Settings.Save();
        RefreshLocal();
    }

    [RelayCommand]
    private async Task RemoveModel(LocalModelItem item)
    {
        var res = MessageBox.Show(L.F("Models_ConfirmRemove", item.Title, item.Path), "Offline Chatter",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (res == MessageBoxResult.Cancel) return;
        // «Да» — удалить файлы, «Нет» — только убрать из списка
        if (_s.Engine.Server.Options?.ModelPath == item.Model.Path) await _s.StopServerAsync();
        _s.Models.Remove(item.Model, deleteFiles: res == MessageBoxResult.Yes);
    }

    [RelayCommand]
    private void OpenModelFolder(LocalModelItem item)
    {
        var dir = System.IO.Path.GetDirectoryName(item.Path);
        if (dir != null && Directory.Exists(dir)) SettingsViewModel.OpenFolder(dir);
    }

    [RelayCommand]
    private void ChangeDownloadFolder()
    {
        var dir = Dialogs.PickFolder(L.Get("Models_PickDownloadFolder"), _s.ModelsFolder);
        if (dir == null) return;
        _s.Settings.Current.Models.DownloadFolder = dir;
        _s.Settings.Save();
        OnPropertyChanged(nameof(DownloadFolder));
    }

    public void SetHfToken(string token)
    {
        _s.Settings.Current.Models.HfTokenProtected = Secrets.Protect(token.Trim());
        _s.Settings.Save();
        OnPropertyChanged(nameof(HasHfToken));
    }

    // ---------------- Hugging Face ----------------

    private bool _taskSwitching;

    partial void OnSearchTaskChanged(HfTask value)
    {
        // Смена задачи задаёт разумное «только GGUF»; один поиск вместо двух
        _taskSwitching = true;
        GgufOnly = HfTasks.GgufByDefault(value);
        _taskSwitching = false;
        if (!_changingEngine) _ = SearchAsync();
    }

    partial void OnGgufOnlyChanged(bool value)
    {
        if (!_taskSwitching) _ = SearchAsync();
    }

    partial void OnFitsOnlyChanged(bool value) => _ = SearchAsync();
    partial void OnSortChanged(HfSort value) => _ = SearchAsync();
    partial void OnSelectedResultChanged(HfModelSummary? value)
    {
        RefreshSelectedDownload();
        _ = LoadDetailsAsync(value);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        IsSearching = true;
        SearchError = null;
        SelectedResult = null;
        Results.Clear();
        try
        {
            if (IsCatalog) { ShowCatalog(); return; }
            _hw ??= await _s.Engine.GetHardwareAsync();
            // «Чат» — как раньше: GGUF любой задачи, затем отбор чат-моделей (у многих GGUF-репозиториев тега нет вовсе)
            var apiTask = SearchTask == HfTask.Chat ? HfTask.All : SearchTask;
            var list = await _s.Hf.SearchAsync(SearchText, apiTask, GgufOnly, Sort, 50, cts.Token);
            if (cts.IsCancellationRequested) return;
            var budget = _hw.TotalRam + _hw.TotalVram;
            foreach (var m in list)
            {
                if (FitsOnly && m.TotalFileSize is { } size && size > budget * 0.8) continue;
                if (SearchTask == HfTask.Chat && HfTasks.RuntimeFor(m.PipelineTag) != HfRuntime.Llama) continue;
                Results.Add(m);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or Newtonsoft.Json.JsonException)
        {
            SearchError = L.F("Models_SearchError", ex.GetBaseException().Message);
        }
        finally
        {
            if (ReferenceEquals(cts, _searchCts)) IsSearching = false;
        }
    }

    [RelayCommand]
    private async Task ShowDefaultAsync()
    {
        try
        {
            var m = await _s.Hf.GetModelAsync(HfClient.DefaultModelRepo, CancellationToken.None);
            if (!Results.Any(r => r.Id == m.Id)) Results.Insert(0, m);
            SelectedResult = Results.First(r => r.Id == m.Id);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or Newtonsoft.Json.JsonException)
        {
            SearchError = L.F("Models_SearchError", ex.GetBaseException().Message);
        }
    }

    private async Task LoadDetailsAsync(HfModelSummary? model)
    {
        _detailsCts?.Cancel();
        _bundle = null;
        SelectedQuant = null;
        IsLoadingDetails = false;
        Quants.Clear();
        ImageFiles.Clear();
        OnImageResultChanged();
        Readme = null;
        MmprojInfo = null;
        DetailsError = null;
        _files = null;
        OnPropertyChanged(nameof(HasMmproj));
        if (model == null) return;

        var cts = _detailsCts = new CancellationTokenSource();
        IsLoadingDetails = true;
        try
        {
            _hw ??= await _s.Engine.GetHardwareAsync();
            if (cts.IsCancellationRequested) return;
            if (IsCatalog)
            {
                var entry = ModularCatalog.Models.First(m => m.Engine == SearchEngine && m.Repo == model.Id);
                var tree = await _s.Hf.GetTreeFilesAsync(model.Id, cts.Token);
                if (cts.IsCancellationRequested) return;
                _bundle = ModularCatalog.Select(entry, tree);
                _files = _bundle.Weights;
                OnPropertyChanged(nameof(HasMmproj));
                if (_files.PreferredMmproj is { } projector)
                    MmprojInfo = L.F("Models_MmprojInfo", Path.GetFileName(projector.Path), Units.FormatBytes(projector.Size));
                foreach (var group in _files.Quants.OrderBy(g => g.Size))
                    Quants.Add(new QuantItem(group, Path.GetFileName(group.Primary.Path), FitVerdict.Fits, false));
                SelectedQuant = Quants.FirstOrDefault();
                if (SelectedQuant == null) DetailsError = L.Get("Catalog_Incomplete");
                else if (SearchEngine == EngineFamily.Strata && _s.Engine.Registry.Active is { } engine
                    && engine.Manifest.Family == SearchEngine && engine.Manifest.Shape != entry.Shape)
                    DetailsError = L.F("Catalog_Component", entry.Title);
                return;
            }
            if (IsImageResult)
            {
                // Модель изображений: все файлы весов с ролями (основная модель, VAE, кодировщики)
                var weights = await _s.Hf.GetWeightFilesAsync(model.Id, cts.Token);
                if (cts.IsCancellationRequested) return;
                FillImageFiles(model, weights);
                Readme = StripFrontMatter(await _s.Hf.GetReadmeAsync(model.Id, cts.Token));
                return;
            }
            var files = await _s.Hf.GetFilesAsync(model.Id, cts.Token);
            if (cts.IsCancellationRequested) return;
            _files = files;
            OnPropertyChanged(nameof(HasMmproj));
            if (files.PreferredMmproj is { } mm) MmprojInfo = L.F("Models_MmprojInfo", System.IO.Path.GetFileName(mm.Path), Units.FormatBytes(mm.Size));

            // Метаданные (слои, головы) для точной оценки KV — по первому кванту; у всех квантов они одинаковые
            GgufInfo? info = null;
            if (files.Quants.Count > 0)
            {
                try { info = await _s.Hf.ReadRemoteGgufAsync(model.Id, files.Quants[0].Primary.Path, cts.Token); }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException)
                {
                    Log.Warn("Models", "Remote GGUF header unavailable", ex);
                }
            }
            if (cts.IsCancellationRequested) return;
            FillQuants(files, info);

            Readme = StripFrontMatter(await _s.Hf.GetReadmeAsync(model.Id, cts.Token));
        }
        catch (OperationCanceledException) { }
        catch (HttpStatusException ex) when ((int)ex.Status is 401 or 403)
        {
            DetailsError = L.Get("Models_Gated");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or Newtonsoft.Json.JsonException)
        {
            DetailsError = ex.GetBaseException().Message;
        }
        finally
        {
            if (ReferenceEquals(cts, _detailsCts)) IsLoadingDetails = false;
        }
    }

    private void FillQuants(HfRepoFiles files, GgufInfo? info)
    {
        var hw = _hw!;
        var mmSize = files.PreferredMmproj?.Size ?? 0;
        var vram = hw.BestGpu?.DedicatedMemory ?? 0;
        var ram = hw.AvailableRam > 0 ? hw.AvailableRam : hw.TotalRam;

        // Рекомендация (Core): лучший по качеству квант, который помещается с запасом, но не выше Q8
        var rec = QuantCatalog.Recommend(files.Quants, info, ram, vram, EstimateContext, mmSize);
        QuantItem? best = null;
        foreach (var g in files.Quants)
        {
            var fit = QuantCatalog.Assess(g, info, ram, vram, EstimateContext, mmSize);
            var text = L.F(fit.OnGpu ? "Models_EstimateGpu" : "Models_EstimateCpu", Units.FormatBytes(fit.NeededBytes), fit.Context / 1024 + "K");
            var isPick = rec != null && ReferenceEquals(rec.Group, g);
            var badge = isPick && rec!.ShowBadge;
            var item = new QuantItem(g, text, fit.Verdict, badge, badge ? RecommendedHint(rec!) : null);
            Quants.Add(item);
            if (isPick) best = item;
        }
        SelectedQuant = best ?? Quants.FirstOrDefault();
    }

    private static string RecommendedHint(QuantRecommendation rec) => rec.Kind switch
    {
        QuantRecommendationKind.FitsGpu => L.F("Models_RecommendedGpu", Units.FormatBytes(rec.Fit!.AvailableBytes)),
        QuantRecommendationKind.FitsMemory => L.F("Models_RecommendedRam", Units.FormatBytes(rec.Fit!.AvailableBytes)),
        _ => L.Get("Models_RecommendedUnknown"),
    };

    private bool CanDownload() => SelectedQuant != null && !IsSelectedDownloading;

    /// <summary>Скачать выбранный квант (все шарды) и mmproj в папку моделей: models/автор/репозиторий/.</summary>
    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAsync()
    {
        if (SelectedResult == null || SelectedQuant == null) return;
        var repo = SelectedResult.Id;
        var folder = System.IO.Path.Combine(_s.ModelsFolder, repo.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var headers = _s.Hf.AuthHeaders();
        var bundle = _bundle;
        if (bundle != null && !ModularCatalog.SafePath(repo)) return;
        DetailsError = null;
        var selectedFiles = SelectedQuant.Group.Files.Concat(Companions()).ToArray();
        var projector = IncludeMmproj ? _files?.PreferredMmproj : null;
        if (bundle != null)
        {
            var required = selectedFiles.Sum(f => f.Size) + (projector?.Size ?? 0);
            var available = await Task.Run(() =>
            {
                try { return new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace; }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return long.MaxValue; }
            });
            if (available < required + 200L * 1024 * 1024)
            {
                if (ReferenceEquals(bundle, _bundle)) DetailsError = L.F("Catalog_NoSpace", Units.FormatBytes(required), Units.FormatBytes(available));
                return;
            }
        }

        DownloadJob Enqueue(HfFile f) => _s.Downloads.Enqueue(Apply(new DownloadJob(_s.Hf.FileUrl(repo, f.Path),
            System.IO.Path.Combine(folder, bundle == null ? System.IO.Path.GetFileName(f.Path) : f.Path.Replace('/', Path.DirectorySeparatorChar)), System.IO.Path.GetFileName(f.Path))
        {
            ExpectedSize = f.Size > 0 ? f.Size : null,
            ExpectedSha256 = f.Sha256,
            Group = "model:" + repo,
            Resumable = true,
        }, headers));

        var jobs = selectedFiles.Select(Enqueue).ToList();
        RefreshSelectedDownload();
        DownloadJob? mmJob = projector != null ? Enqueue(projector) : null;
        var primaryPath = jobs[0].TargetPath;

        var results = await Task.WhenAll(jobs.Select(j => j.WhenFinished));
        var mmOk = mmJob == null || await mmJob.WhenFinished;
        if (!results.All(r => r)) return;

        var model = await Task.Run(() => ModelRegistry.Describe(primaryPath, ModelSource.HuggingFace, repo));
        if (mmJob != null && mmOk) model.MmprojPath = mmJob.TargetPath;
        model = _s.Models.AddOrUpdate(model);
        if (_s.Settings.Current.Models.ActiveModelId == null || _s.Models.Find(_s.Settings.Current.Models.ActiveModelId) == null)
            SetActiveModel(model);
    }

    private static DownloadJob Apply(DownloadJob job, IDictionary<string, string> headers)
    {
        foreach (var h in headers) job.Headers[h.Key] = h.Value;
        return job;
    }

    [RelayCommand]
    private void OpenOnHf()
    {
        if (SelectedResult != null) EngineViewModel.OpenUrl(_s.Hf.RepoPageUrl(SelectedResult.Id));
    }

    /// <summary>README на HF начинается с YAML-метаданных (license, tags…) — в карточке они не нужны.</summary>
    internal static string? StripFrontMatter(string? readme)
    {
        if (readme == null || !readme.StartsWith("---", StringComparison.Ordinal)) return readme;
        var end = readme.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return readme;
        var next = readme.IndexOf('\n', end + 4);
        return next < 0 ? string.Empty : readme.Substring(next + 1).TrimStart();
    }
}