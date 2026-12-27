using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Text;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

/// <summary>Модель изображений в списке выбора и в «Моделях».</summary>
public sealed partial class ImageModelItem : ObservableObject
{
    public ImageModelItem(ImageModel model, bool active)
    {
        Model = model;
        _isActive = active;
        Inspection = InspectAsync();
    }

    public ImageModel Model { get; }
    public string Title => Model.DisplayName;
    public string FamilyTitle => L.Get("Enum_ImageFamily_" + Model.Preset.Family);
    private long _size;
    private HashSet<ImageComponent> _present = new();
    private IReadOnlyList<ImageComponent> _missing = Array.Empty<ImageComponent>();
    public Task Inspection { get; private set; }
    public bool IsReady { get; private set; }
    public bool NeedsVision { get; private set; }
    public bool Has(ImageComponent component) => _present.Contains(component);

    private int _revision;
    private async Task InspectAsync()
    {
        var version = ++_revision;
        var model = new ImageModel { Family = Model.Family, Files = new Dictionary<ImageComponent, string>(Model.Files) };
        var snapshot = await Task.Run(() =>
        {
            long bytes = 0;
            try { bytes = model.SizeBytes; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var present = new HashSet<ImageComponent>(model.Files.Keys.Where(model.HasFile));
            return (missing: model.Missing(), model.NeedsVisionForEdit, bytes, present);
        });
        if (version != _revision) return;
        _present = snapshot.present;
        _missing = snapshot.missing;
        _size = snapshot.bytes;
        NeedsVision = snapshot.NeedsVisionForEdit;
        IsReady = model.MainFile != null && _missing.Count == 0;
        NotifyInspection();
    }
    public bool SupportsEdit => Model.Preset.SupportsRefImages;

    public string Details
    {
        get
        {
            var parts = new List<string> { FamilyTitle };
            var size = _size;
            if (size > 0) parts.Add(Units.FormatBytes(size));
            if (Model.HfRepo != null) parts.Add(Model.HfRepo);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>«Не хватает: VAE, LLM» — или null, если всё на месте.</summary>
    public string? MissingText
    {
        get
        {
            var missing = _missing;
            return missing.Count == 0 ? null : L.F("Img_Missing", string.Join(", ", missing.Select(c => L.Get("Enum_ImageComponent_" + c))));
        }
    }

    public IReadOnlyList<ImageComponentRow> Components => Model.Preset.AllComponents.Concat(Model.Files.Keys).Distinct()
        .Select(c => new ImageComponentRow(this, c)).ToList();

    [ObservableProperty] private bool _isActive;

    public IReadOnlyList<ImageFamily> Families { get; } = ImagePresets.All.Select(p => p.Family).ToList();

    /// <summary>Семейство: от него зависят нужные файлы, шаги и CFG.</summary>
    public ImageFamily Family
    {
        get => Model.Preset.Family;
        set
        {
            if (Model.Preset.Family == value) return;
            Model.Family = value.ToString();
            Refresh();
            FamilyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? FamilyChanged;

    public void Refresh() => Inspection = InspectAsync();

    private void NotifyInspection()
    {
        OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(MissingText));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(Components));
        OnPropertyChanged(nameof(FamilyTitle));
        OnPropertyChanged(nameof(SupportsEdit));
    }
}

/// <summary>Строка «роль — файл» в карточке модели изображений.</summary>
public sealed class ImageComponentRow
{
    public ImageComponentRow(ImageModelItem owner, ImageComponent role)
    {
        Owner = owner;
        Role = role;
    }

    public ImageModelItem Owner { get; }
    public ImageComponent Role { get; }
    public string Title => L.Get("Enum_ImageComponent_" + Role);
    public string Hint => L.Get("ImgComp_Hint_" + Role);
    public string Flag => ImageServerOptions.Flag(Role);
    public bool IsRequired => Owner.Model.Preset.Required.Contains(Role);
    public string? Path => Owner.Model.Files.TryGetValue(Role, out var p) ? p : null;
    public bool Exists => Owner.Has(Role);
    public string PathText => Path ?? L.Get(IsRequired ? "Img_FileNotSet" : "Img_FileOptional");
}

/// <summary>Картинка-референс или исходник: исходные байты без сжатия, размер, номер для тега &lt;image:N&gt;.</summary>
public sealed partial class RefImageItem : ObservableObject
{
    public RefImageItem(GenImage image, string name, BitmapSource? thumb, string? sourceImageName = null)
    {
        Image = image;
        Name = name;
        SourceImageName = sourceImageName ?? name;
        Thumb = thumb;
    }

    public GenImage Image { get; }
    public byte[] Data => Image.Data;
    public string Name { get; }
    public string SourceImageName { get; }
    public BitmapSource? Thumb { get; }
    public string SizeText => $"{Image.Width} × {Image.Height}";
    public string Tooltip => Name + " · " + SizeText + (Image.HasAlpha ? " · RGBA" : string.Empty);

    /// <summary>Номер в списке (с 1) — он же ID для &lt;image:N&gt; в промпте.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tag), nameof(IndexText))]
    private int _index;

    public string IndexText => Index.ToString(CultureInfo.InvariantCulture);
    public string Tag => PromptImageTags.Tag(IndexText);

    /// <summary>«→ 1536 × 1152», если картинка будет уменьшена перед отправкой.</summary>
    [ObservableProperty] private string? _sentText;

    public static RefImageItem Create(GenImage image, string name, string? sourceImageName = null) =>
        new(image, name, ImagePrep.Thumbnail(image.Data, 176), sourceImageName);
}

/// <summary>Готовая картинка в галерее (файл на диске + параметры из .json или из самой картинки).</summary>
public sealed class GalleryItem
{
    public GalleryItem(string path, BitmapSource? thumb, ImageGenParams? p, string? caption, string? sourceImageName = null)
    {
        Path = path;
        Thumb = thumb;
        Params = p;
        Caption = caption ?? System.IO.Path.GetFileNameWithoutExtension(path);
        SourceImageName = sourceImageName;
    }

    public string Path { get; }
    internal string? JobKey { get; set; }
    public string WebId => _webId ??= ImageGalleryIndex.Key(Path);
    private string? _webId;
    public BitmapSource? Thumb { get; }
    public ImageGenParams? Params { get; }
    public string Caption { get; }
    public string? SourceImageName { get; }
    public string Tooltip => Params?.Prompt is { Length: > 0 } prompt ? prompt : Caption;

    /// <summary>Что было до правки (исходник или первый референс) — для сравнения «до / после»; только для картинок этого сеанса.</summary>
    public BitmapSource? Before { get; set; }
}

/// <summary>
/// Режим размера: соотношение с размером пресета, «по картинке», «свой размер» (обе стороны вручную)
/// или «по длинной стороне» (вводится длинная сторона, короткая — по пропорциям картинки).
/// </summary>
public sealed record AspectOption(string Label, int Width, int Height, bool IsSource = false, bool IsCustom = false, int RatioW = 0, int RatioH = 0, bool IsLongSide = false)
{
    public string Tip => IsSource || IsCustom || IsLongSide ? string.Empty : $"{Width} × {Height}";

    public bool IsRatio => RatioW > 0 && RatioH > 0;
}

/// <summary>Кнопка готовой длинной стороны: «Авто» (Value = null) или число пикселей; IsSelected — совпадает с текущим вводом.</summary>
public sealed partial class LongSideOption : ObservableObject
{
    public LongSideOption(int? value, string label)
    {
        Value = value;
        Label = label;
    }

    public int? Value { get; }
    public string Label { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>Значение со своим названием для списков (кэш шагов, превью, LoRA).</summary>
public sealed record ValueOption(string Value, string Title);

/// <summary>Сохранённая генерация: параметры + что было на самом деле (модель, время, эндпоинт, параметры сервера).</summary>
public sealed class ImageSidecar
{
    public ImageGenParams Params { get; set; } = new();
    public string? Model { get; set; }
    public double Seconds { get; set; }
    public string? Endpoint { get; set; }
    public int RefImages { get; set; }
    public bool Mask { get; set; }
    public double? ConditioningSeconds { get; set; }
    public double? SecondsPerStep { get; set; }
    /// <summary>Имя первого исходного референса/картинки, только для предложения имени при экспорте.</summary>
    public string? SourceImageName { get; set; }
    /// <summary>Фактическая программа генерации от sd-server (с итоговым зерном).</summary>
    public string? GenerationInfo { get; set; }
}

/// <summary>
/// Раздел «Изображения»: правка по референсам (с картинками в промпте), перерисовка с маской, генерация из текста — на одной
/// загруженной модели, без перезапуска генератора между режимами. Живое превью по шагам, отмена на сервере, сравнение
/// «до / после», галерея с параметрами внутри PNG. Генератор (sd-server) запускается сам при первой генерации
/// и перезапускается только при смене модели или параметров запуска.
/// </summary>
public sealed partial class ImagesViewModel : PageViewModel
{
    private const int GalleryLimit = 80;
    private readonly AppServices _s;
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _clock;
    private readonly ConditioningCacheTracker _condCache = new();
    private DateTime? _lastConditioningUse;
    private CancellationTokenSource? _cts;
    private bool _resetGeneration;
    private DateTime _startedAt;
    private bool _loading;
    private bool _nativeProgress;
    private readonly ImageGalleryIndex _index = new();
    private bool _loadingGallery;
    private bool _galleryLoaded;
    private string? _cursor;
    [ObservableProperty] private bool _hasEarlier;
    private int _galleryLimit = GalleryLimit;
    private CancellationTokenSource? _previewLoad;

    public ImagesViewModel(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        _ = CheckUpscalerAsync();
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clock.Tick += (_, _) => UpdateElapsed();
        _s.ImageModels.Changed += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshModels));
        _s.ImageSetupChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            _ = RefreshEngineAsync();
            RefreshLoras();
        }));
        _s.ImageServer.StateChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshSetup));
        _s.ImageServer.ProgressChanged += (_, p) => Application.Current?.Dispatcher.BeginInvoke(new Action(() => OnProgress(p)));
        _retryTimer.Tick += (_, _) => _ = PumpAsync();
        RefImages.CollectionChanged += (_, _) => OnRefsChanged();

        var settings = _s.Settings.Current.Images;
        _galleryRows = settings.GalleryRows;
        _savePending = settings.SavePendingJobs;
        _retentionDays = RetentionChoices.Contains(settings.PendingDays) ? settings.PendingDays : 7;
        _ = LoadInterruptedAsync();
        _previewMode = settings.PreviewMode;
        _limitInputSize = settings.LimitInputSize;
        _keepAspect = settings.KeepAspect;

        _loading = true;
        var last = settings.LastParams;
        if (last != null) LoadParams(last);
        _loading = false;
        foreach (var o in LongSideOptions) o.IsSelected = o.Value == LongSide;
        RefreshModels();
        RefreshLoras();
        UpdateSizeSummary();
        _s.ImageApiHandler = HandleApiAsync;
        if (settings.ExposeApi) _ = Task.Run(services.UpdateImageProxy);
    }

    public override PageKind Kind => PageKind.Images;

    public MainViewModel Main => _main;

    // ---------------- Модель ----------------

    public ObservableCollection<ImageModelItem> Models { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preset), nameof(ShowNegative), nameof(Modes), nameof(ShowFlowShift), nameof(PresetHint), nameof(CanEdit),
        nameof(ShowTransparent), nameof(CanFinal2K), nameof(ShowPromptTags), nameof(VisionMissing), nameof(ShowRefs))]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(QueueRetryCommand), nameof(Final2KCommand))]
    private ImageModelItem? _selectedModel;

    public ImagePreset? Preset => SelectedModel?.Model.Preset;

    /// <summary>Пояснение к семейству: сколько шагов и какой CFG обычно нужен.</summary>
    public string? PresetHint => Preset is { } p ? L.Get("ImgFamily_Hint_" + p.Family) : null;

    public bool HasModels => Models.Count > 0;

    private int _modelRevision;
    private void RefreshModels()
    {
        _ = RefreshEngineAsync();
        _ = RefreshModelsAsync();
    }

    private SdEngineInstall? _activeEngine;
    private int _engineRevision;
    private async Task RefreshEngineAsync()
    {
        var revision = ++_engineRevision;
        SdEngineInstall? active;
        try { active = await Task.Run(() => _s.ImageEngines.Active); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn("Images", "Cannot inspect installed engines", ex);
            active = null;
        }
        if (revision != _engineRevision) return;
        _activeEngine = active;
        RefreshSetup();
        UpdateVramFit();
    }

    private async Task RefreshModelsAsync()
    {
        var revision = ++_modelRevision;
        var items = _s.ImageModels.Models.OrderByDescending(m => m.AddedAt).Select(m => new ImageModelItem(m, false)).ToList();
        await Task.WhenAll(items.Select(m => m.Inspection));
        if (revision != _modelRevision) return;
        var activeId = _s.Settings.Current.Images.ActiveModelId ?? items.FirstOrDefault(m => m.IsReady)?.Model.Id;
        var keep = SelectedModel?.Model.Id ?? activeId;
        _loading = true;
        Models.Clear();
        foreach (var item in items)
        {
            item.IsActive = item.Model.Id == activeId;
            Models.Add(item);
        }
        SelectedModel = Models.FirstOrDefault(m => m.Model.Id == keep) ?? Models.FirstOrDefault(m => m.IsReady) ?? Models.FirstOrDefault();
        _loading = false;
        OnPropertyChanged(nameof(HasModels));
        RebuildAspects();
        RefreshSetup();
    }

    partial void OnSelectedModelChanged(ImageModelItem? value)
    {
        RebuildAspects();
        RefreshSetup();
        if (value == null) return;
        if (_s.Settings.Current.Images.ActiveModelId != value.Model.Id && !_loading)
        {
            _s.Settings.Current.Images.ActiveModelId = value.Model.Id;
            // «Движок» и «Модели» показывают модель по умолчанию — пусть обновятся
            _s.NotifyImageSetupChanged();
        }
        // Своё семейство — свои шаги, CFG, сигмы и размер; промпт и картинки остаются
        var lastFamily = _s.Settings.Current.Images.LastParams?.Family;
        if (!_loading || lastFamily != value.Model.Family) ResetToPreset();
        if (!Modes.Contains(Mode)) Mode = ImageMode.TextToImage;
        UpdateRefInfo();
        UpdateWarnings();
        _ = RefreshVramAsync();
    }

    // ---------------- Состояние: движок, модель, сервер ----------------

    public bool HasEngine => _activeEngine != null;
    public bool HasReadyModel => SelectedModel?.IsReady == true;
    public bool IsSetupNeeded => !IsUpscale && (!HasEngine || !HasReadyModel);

    public string ServerStateText
    {
        get
        {
            var srv = _s.ImageServer;
            var state = L.Get("Enum_ServerState_" + srv.State);
            return srv.State == ServerState.Ready && srv.Model != null ? state + " · " + srv.Model.DisplayName : state;
        }
    }

    public ServerState ServerState => _s.ImageServer.State;
    public bool IsServerRunning => _s.ImageServer.IsRunning;
    public string? ServerError => _s.ImageServer.State == ServerState.Failed ? _s.ImageServerError ?? _s.ImageServer.LastError : null;

    private void RefreshSetup()
    {
        OnPropertyChanged(nameof(HasEngine));
        OnPropertyChanged(nameof(HasReadyModel));
        OnPropertyChanged(nameof(IsSetupNeeded));
        OnPropertyChanged(nameof(ServerStateText));
        OnPropertyChanged(nameof(ServerState));
        OnPropertyChanged(nameof(IsServerRunning));
        OnPropertyChanged(nameof(ServerError));
        OnPropertyChanged(nameof(VisionMissing));
        GenerateCommand.NotifyCanExecuteChanged();
        QueueRetryCommand.NotifyCanExecuteChanged();
        Final2KCommand.NotifyCanExecuteChanged();
        StopServerCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenEngine()
    {
        _main.GetPage<EngineViewModel>()?.ShowTab(EngineTab.Images);
        _main.Navigate(PageKind.Engine);
    }

    [RelayCommand]
    private void OpenModels()
    {
        _main.GetPage<ModelsViewModel>()?.ShowImageModels();
        _main.Navigate(PageKind.Models);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopServerCommand), nameof(GenerateCommand), nameof(QueueRetryCommand), nameof(Final2KCommand), nameof(CancelCommand))]
    private bool _isReleasingMemory;

    private bool CanStopServer() => _s.ImageServer.IsRunning && !IsReleasingMemory;

    [RelayCommand(CanExecute = nameof(CanStopServer))]
    private async Task StopServerAsync()
    {
        IsReleasingMemory = true;
        Status = L.Get("Img_ReleasingMemory");
        CancelPendingJobs();
        _resetGeneration = _cts != null;
        _cts?.Cancel();
        try
        {
            if (await Task.Run(() => _s.StopImageServerAsync(CancellationToken.None)))
            {
                _condCache.Clear();
                ConditioningText = null;
                Status = L.Get("Img_MemoryReleased");
            }
            else Status = null;
        }
        finally
        {
            IsReleasingMemory = false;
            RefreshSetup();
        }
    }

    // ---------------- Параметры ----------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PromptTagsText))]
    private string _prompt = string.Empty;

    [ObservableProperty] private string _negativePrompt = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditMode), nameof(IsImg2ImgMode), nameof(ModeHint), nameof(ShowSizeFromRef), nameof(ShowRefs), nameof(ShowPromptTags))]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(QueueRetryCommand))]
    private ImageMode _mode = ImageMode.TextToImage;

    [ObservableProperty] private int _width = 1024;
    [ObservableProperty] private int _height = 1024;
    [ObservableProperty] private int _steps = 20;
    [ObservableProperty] private double _cfg = 1.0;
    [ObservableProperty] private string _sampler = "euler";
    [ObservableProperty] private string _scheduler = string.Empty;
    /// <summary>Пусто — по умолчанию модели.</summary>
    [ObservableProperty] private string _flowShift = string.Empty;
    /// <summary>Пусто — случайное.</summary>
    [ObservableProperty] private string _seed = string.Empty;
    [ObservableProperty] private int _batchCount = 1;
    [ObservableProperty] private double _strength = 0.75;
    [ObservableProperty] private string _clipSkip = string.Empty;
    /// <summary>Свои сигмы через запятую; пусто — расписание сэмплера.</summary>
    [ObservableProperty] private string _sigmas = string.Empty;
    [ObservableProperty] private string _cacheMode = string.Empty;
    [ObservableProperty] private bool _transparent;

    public IReadOnlyList<string> Samplers => ImagePresets.Samplers;
    public IReadOnlyList<string> Schedulers => ImagePresets.Schedulers;
    public IReadOnlyList<int> BatchOptions { get; } = new[] { 1, 2, 3, 4 };

    public IReadOnlyList<ValueOption> CacheModes { get; } = new[] { string.Empty, "easycache", "dbcache", "taylorseer", "cache-dit", "ucache", "spectrum" }
        .Select(v => new ValueOption(v, v.Length == 0 ? L.Get("Img_CacheOff") : v)).ToList();

    public IReadOnlyList<ImageMode> Modes
    {
        get
        {
            // Порядок вкладок: правка (главное у моделей с референсами), перерисовка, из текста
            var list = new List<ImageMode>();
            if (Preset?.SupportsRefImages == true) list.Add(ImageMode.Edit);
            if (Preset?.SupportsImg2Img != false) list.Add(ImageMode.ImageToImage);
            list.Add(ImageMode.TextToImage);
            return list;
        }
    }

    public bool IsEditMode => Mode == ImageMode.Edit;
    public bool IsImg2ImgMode => Mode == ImageMode.ImageToImage;
    public bool CanEdit => Preset?.SupportsRefImages == true;
    public string ModeHint => L.Get("Img_ModeHint_" + Mode);
    public bool ShowNegative => Preset?.UsesNegativePrompt != false;
    public bool ShowFlowShift => Preset?.FlowShift != null || !string.IsNullOrEmpty(FlowShift);
    public bool ShowTransparent => Preset?.SupportsAlpha == true;

    /// <summary>Кодировщику со зрением можно вставлять картинки прямо в промпт.</summary>
    public bool ShowPromptTags => Preset?.SupportsPromptImages == true && Mode != ImageMode.TextToImage;

    /// <summary>Правка без mmproj у GGUF-кодировщика: sd.cpp откажет — предупреждаем заранее.</summary>
    public bool VisionMissing => Mode == ImageMode.Edit && SelectedModel?.NeedsVision == true;

    public string SizeText => $"{Width} × {Height}";

    // ----- Замок пропорций между полями ширины и высоты -----

    /// <summary>Правка одного поля пересчитывает другое; пропорции запоминаются при любой смене размера не из полей.</summary>
    [ObservableProperty] private bool _keepAspect;

    /// <summary>Высота к ширине, запомненная до правки поля: пересчёт от выровненных сторон уводил бы пропорции.</summary>
    private double _lockedRatio = 1;

    private bool _editingSize;

    partial void OnKeepAspectChanged(bool value)
    {
        _s.Settings.Current.Images.KeepAspect = value;
        _s.Settings.Save();
        RememberRatio();
    }

    private void RememberRatio()
    {
        if (!_editingSize && Width > 0 && Height > 0) _lockedRatio = Height / (double)Width;
    }

    private string _widthText = "1024";
    private string _heightText = "1024";

    /// <summary>Поле, ввод из которого сейчас применяется: его текст не перезаписываем (пользователь ещё печатает).</summary>
    private bool? _typingWidth;

    /// <summary>
    /// Ширина в поле ввода. Применяется на каждый символ: при замке высота пересчитывается сразу. Недописанное
    /// («6» по пути к 640), отрицательное, ноль и не число не применяются — под полями пояснение (<see cref="SizeInputError"/>).
    /// </summary>
    public string WidthText
    {
        get => _widthText;
        set => OnSizeTyped(value, widthEdited: true);
    }

    /// <summary>Высота в поле ввода; как <see cref="WidthText"/>.</summary>
    public string HeightText
    {
        get => _heightText;
        set => OnSizeTyped(value, widthEdited: false);
    }

    /// <summary>Что не так с вводом ширины или высоты; null — всё в порядке.</summary>
    [ObservableProperty] private string? _sizeInputError;

    private void OnSizeTyped(string? value, bool widthEdited)
    {
        value ??= string.Empty;
        if ((widthEdited ? _widthText : _heightText) == value) return;
        if (widthEdited) _widthText = value;
        else _heightText = value;
        OnPropertyChanged(widthEdited ? nameof(WidthText) : nameof(HeightText));

        // По длинной стороне поле задаёт длинную сторону (её пределы), вторая сторона пересчитывается сразу
        var (min, max) = IsLongSideMode
            ? (ImageInputPolicy.MinLongSide, ImageInputPolicy.MaxLongSide)
            : (ImageInputPolicy.MinSide, ImageInputPolicy.MaxSide);
        var input = ImageInputPolicy.ParsePixels(value, min, max);
        SizeInputError = PixelInputError(input, min, max, emptyIsError: true);
        if (!input.CanApply) return;
        _typingWidth = widthEdited;
        try
        {
            if (IsLongSideMode) LongSide = input.Value;
            else EditSize(widthEdited ? input.Value : Width, widthEdited ? Height : input.Value, widthEdited);
        }
        finally
        {
            _typingWidth = null;
        }
    }

    /// <summary>Уход с поля или Enter: в полях — действующий размер, пояснение об ошибке убирается.</summary>
    [RelayCommand]
    private void CommitSize()
    {
        SetSizeText(width: true);
        SetSizeText(width: false);
        SizeInputError = null;
    }

    private void SetSizeText(bool width)
    {
        var text = (width ? Width : Height).ToString(CultureInfo.InvariantCulture);
        if ((width ? _widthText : _heightText) == text) return;
        if (width) _widthText = text;
        else _heightText = text;
        OnPropertyChanged(width ? nameof(WidthText) : nameof(HeightText));
    }

    /// <summary>Пояснение к вводу размера в пикселях; null — ошибки нет.</summary>
    private static string? PixelInputError(PixelInput input, int min, int max, bool emptyIsError) => input.State switch
    {
        PixelInputState.Valid => null,
        PixelInputState.Empty => emptyIsError ? L.F("Img_InputRange", min, max) : null,
        PixelInputState.TooSmall => L.F("Img_InputMin", min),
        PixelInputState.TooLarge => L.F("Img_InputMax", max),
        _ => L.F("Img_InputInvalid", min, max),
    };

    private void EditSize(int width, int height, bool widthEdited)
    {
        if (width <= 0 || height <= 0)
        {
            // Ноль в поле — вернуть прежнее значение, а не оставлять его висеть
            SetSizeText(widthEdited);
            return;
        }
        _editingSize = true;
        try
        {
            var multiple = Preset?.RoundTo ?? 64;
            if (KeepAspect && widthEdited) height = ImageInputPolicy.LinkedSide(width, _lockedRatio, multiple) is > 0 and var h ? h : height;
            else if (KeepAspect) width = ImageInputPolicy.LinkedSide(height, 1 / _lockedRatio, multiple) is > 0 and var w ? w : width;
            SizeFromRef = false;
            _longSideRatio = null;
            Width = width;
            Height = height;
        }
        finally
        {
            _editingSize = false;
        }
    }

    partial void OnWidthChanged(int value)
    {
        if (_typingWidth != true) SetSizeText(width: true);
        RememberRatio();
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(AutoUpscaleSummary));
        UpdateRefInfo();
        UpdateWarnings();
        SyncAspect();
        UpdateSizeSummary();
    }

    partial void OnHeightChanged(int value)
    {
        if (_typingWidth != false) SetSizeText(width: false);
        RememberRatio();
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(AutoUpscaleSummary));
        UpdateRefInfo();
        UpdateWarnings();
        SyncAspect();
        UpdateSizeSummary();
    }

    partial void OnModeChanged(ImageMode value)
    {
        GenerateCommand.NotifyCanExecuteChanged();
        QueueRetryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(VisionMissing));
        ApplySizeFromSource();
        RebuildAspects();
        UpdateRefInfo();
        UpdateWarnings();
    }

    partial void OnCfgChanged(double value) => UpdateWarnings();
    partial void OnStepsChanged(int value) => UpdateWarnings();
    partial void OnSigmasChanged(string value) => UpdateWarnings();
    partial void OnCacheModeChanged(string value) => UpdateWarnings();

    public ObservableCollection<AspectOption> Aspects { get; } = new();

    private static readonly (int w, int h)[] Ratios = { (1, 1), (4, 3), (3, 4), (3, 2), (2, 3), (16, 9), (9, 16) };

    private void RebuildAspects()
    {
        _syncingAspect = true;
        try
        {
            Aspects.Clear();
            var p = Preset ?? ImagePresets.Get(ImageFamily.Custom);
            if (ShowSizeFromRef) Aspects.Add(new AspectOption(L.Get("Img_SizeFromRef"), 0, 0, IsSource: true));
            foreach (var (w, h) in Ratios)
            {
                var (pw, ph) = ImagePresets.SizeFor(p, w, h);
                Aspects.Add(new AspectOption($"{w}:{h}", pw, ph, RatioW: w, RatioH: h));
            }
            Aspects.Add(new AspectOption(L.Get("Img_SizeCustom"), 0, 0, IsCustom: true));
            Aspects.Add(new AspectOption(L.Get("Img_SizeLongSide"), 0, 0, IsLongSide: true));
        }
        finally
        {
            _syncingAspect = false;
        }
        SyncAspect();
    }

    [RelayCommand]
    private void SetAspect(AspectOption? a)
    {
        if (a == null) return;
        IsLongSideMode = false;
        SizeFromRef = false;
        // Пропорция запоминается точно (16:9, а не выровненные 1344×768) — для перехода в «по длинной стороне»
        if (a.IsRatio) _longSideRatio = (a.RatioW, a.RatioH);
        Width = a.Width;
        Height = a.Height;
    }

    [RelayCommand]
    private void SwapSize()
    {
        if (IsLongSideMode)
        {
            // Без картинки ориентацию задаёт запомненная пропорция: поворачиваем её, длинная сторона та же
            var (rw, rh) = LongSideRatio();
            _longSideRatio = (rh, rw);
            ApplyLongSide();
            return;
        }
        (Width, Height) = (Height, Width);
    }

    // ----- Размер по исходной картинке и длинная сторона -----

    [ObservableProperty] private bool _sizeFromRef = true;

    public bool ShowSizeFromRef => Mode != ImageMode.TextToImage;

    partial void OnSizeFromRefChanged(bool value)
    {
        ApplySizeFromSource();
        SyncAspect();
        UpdateSizeSummary();
    }

    /// <summary>Длинная сторона в пикселях для режима «по длинной стороне»; в остальных режимах не используется.</summary>
    [ObservableProperty] private int? _longSide;

    /// <summary>Режим «по длинной стороне»: поле длинной стороны активно, короткая сторона вычисляется по пропорциям.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSizeFields), nameof(WidthEditable), nameof(HeightEditable), nameof(ShowSwap))]
    private bool _isLongSideMode;

    /// <summary>Пропорция без картинки (последняя выбранная или текущий размер); null — взять из текущего размера.</summary>
    private (int w, int h)? _longSideRatio;

    /// <summary>1024 … 2048 — кнопки под списком; подсвечена та, что совпадает с длинной стороной.</summary>
    public IReadOnlyList<LongSideOption> LongSideOptions { get; } =
        ImageInputPolicy.LongSidePresets.Select(v => new LongSideOption(v, v.ToString(CultureInfo.InvariantCulture))).ToArray();

    [RelayCommand]
    private void PickLongSide(LongSideOption? option)
    {
        if (option?.Value is { } v) LongSide = v;
    }

    partial void OnLongSideChanged(int? value)
    {
        foreach (var o in LongSideOptions) o.IsSelected = o.Value == value;
        if (_loading) return;
        ApplyLongSide();
        UpdateRefInfo();
        UpdateSizeSummary();
    }

    /// <summary>Войти в режим «по длинной стороне»: длинная сторона — текущая, пропорции — картинки или текущие.</summary>
    private void EnterLongSideMode()
    {
        IsLongSideMode = true;
        SizeFromRef = false;
        _longSideRatio ??= (Width, Height);
        var side = Math.Max(ImageInputPolicy.MinLongSide, Math.Min(ImageInputPolicy.MaxLongSide, LongSide ?? Math.Max(Width, Height)));
        if (LongSide == side) ApplyLongSide();
        else LongSide = side;
    }

    /// <summary>Пропорции режима «по длинной стороне»: первый референс (исходник в перерисовке), иначе запомненные.</summary>
    private (int w, int h) LongSideRatio() =>
        SizeSource() is { } src ? (src.Width, src.Height) : _longSideRatio ?? (Width, Height);

    /// <summary>Пересчитать обе стороны по длинной стороне и пропорциям — сразу, при любом изменении.</summary>
    private void ApplyLongSide()
    {
        if (!IsLongSideMode || _loading || LongSide is not { } side) return;
        var (rw, rh) = LongSideRatio();
        // Картинку убрали — пропорции остаются её, а не прежние из списка
        _longSideRatio = (rw, rh);
        var (w, h) = ImageInputPolicy.SizeForLongSide(rw, rh, side, Preset?.RoundTo ?? 64);
        Width = w;
        Height = h;
        UpdateSizeSummary();
    }
    private GenImage? SizeSource() => Mode switch
    {
        ImageMode.Edit => RefImages.FirstOrDefault()?.Image,
        ImageMode.ImageToImage => InitImage?.Image,
        _ => null,
    };

    /// <summary>
    /// Размер от картинки: при добавлении, удалении, замене первого референса или исходника, смене режима и модели.
    /// «По картинке» — площадь пресета с пропорциями картинки; «по длинной стороне» — заданная длинная сторона.
    /// </summary>
    private void ApplySizeFromSource()
    {
        if (IsLongSideMode)
        {
            ApplyLongSide();
            return;
        }
        if (!SizeFromRef || _loading || SizeSource() is not { } src || Preset is not { } p) return;
        var (w, h) = ImageInputPolicy.SizeForSource(src.Width, src.Height, (int)Math.Round(Math.Sqrt(p.BaseArea)), p.RoundTo);
        _longSideRatio = (src.Width, src.Height);
        Width = w;
        Height = h;
    }

    // ----- Строка-результат под выбором размера: миниатюра пропорций, размер, откуда он взят -----

    /// <summary>Сторона рамки-миниатюры пропорций (длинная сторона рамки).</summary>
    private const double PreviewBox = 20;

    public double SizePreviewWidth => Width >= Height ? PreviewBox : Math.Max(4, PreviewBox * Width / Math.Max(1, Height));
    public double SizePreviewHeight => Height >= Width ? PreviewBox : Math.Max(4, PreviewBox * Height / Math.Max(1, Width));

    /// <summary>«альбомная · по первому референсу 16:9 · округлено до шага 64».</summary>
    [ObservableProperty] private string _sizeSummary = string.Empty;

    /// <summary>Поля ширины и высоты: в своём размере и по длинной стороне.</summary>
    public bool ShowSizeFields => IsCustomSize || IsLongSideMode;

    /// <summary>По длинной стороне активна одна сторона — длинная (у квадрата — ширина); вторая вычисляется.</summary>
    public bool WidthEditable => !IsLongSideMode || Width >= Height;
    public bool HeightEditable => !IsLongSideMode || Height > Width;

    /// <summary>Повернуть: в своём размере — всегда; по длинной стороне — если ориентацию не задаёт картинка.</summary>
    public bool ShowSwap => IsCustomSize || IsLongSideMode && SizeSource() == null;

    private void UpdateSizeSummary()
    {
        OnPropertyChanged(nameof(SizePreviewWidth));
        OnPropertyChanged(nameof(SizePreviewHeight));
        OnPropertyChanged(nameof(WidthEditable));
        OnPropertyChanged(nameof(HeightEditable));
        OnPropertyChanged(nameof(ShowSwap));
        if (Width <= 0 || Height <= 0)
        {
            SizeSummary = string.Empty;
            return;
        }
        var parts = new List<string>
        {
            L.Get(Width == Height ? "Img_OrientSquare" : Width > Height ? "Img_OrientLandscape" : "Img_OrientPortrait"),
        };
        var fromImage = (SizeFromRef || IsLongSideMode) && ShowSizeFromRef ? SizeSource() : null;
        if (fromImage is { } src)
            parts.Add(L.F(Mode == ImageMode.ImageToImage ? "Img_SizeFromSourceAt" : "Img_SizeFromFirstRef", ImageInputPolicy.RatioText(src.Width, src.Height)));
        else if (IsLongSideMode)
        {
            var (rw, rh) = LongSideRatio();
            parts.Add(L.F("Img_SizeRatio", ImageInputPolicy.RatioText(rw, rh)));
        }
        else if (!IsCustomSize)
            parts.Add(L.Get("Img_LongSideAutoNote"));
        if (IsLongSideMode && LongSide is { } side && Math.Max(Width, Height) != side && Preset is { } p)
            parts.Add(L.F("Img_LongSideAligned", p.RoundTo));
        SizeSummary = string.Join(" · ", parts);
    }

    /// <summary>Вернуть шаги, CFG, сэмплер, сигмы и размер, рекомендованные для семейства модели.</summary>
    [RelayCommand]
    private void ResetToPreset()
    {
        if (Preset is not { } p) return;
        var g = CurrentParams();
        g.ApplyPreset(p);
        LoadParams(g, keepPrompt: true);
        // По длинной стороне она остаётся, пропорции — от картинки или прежние; иначе размер пресета
        ApplySizeFromSource();
    }

    [RelayCommand]
    private void RandomSeed() => Seed = string.Empty;

    private void LoadParams(ImageGenParams g, bool keepPrompt = false)
    {
        var wasLoading = _loading;
        _loading = true;
        if (!keepPrompt)
        {
            Prompt = g.Prompt;
            NegativePrompt = g.NegativePrompt;
        }
        Mode = g.Mode;
        Width = g.Width;
        Height = g.Height;
        Steps = g.Steps;
        Cfg = g.Cfg;
        Sampler = g.Sampler;
        Scheduler = g.Scheduler;
        FlowShift = g.FlowShift?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;
        BatchCount = Math.Max(1, g.BatchCount);
        Strength = g.Strength;
        ClipSkip = g.ClipSkip?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        Sigmas = g.Sigmas ?? string.Empty;
        CacheMode = g.CacheMode ?? string.Empty;
        Transparent = g.Transparent;
        InitFit = g.InitFit;
        InitCanny = g.InitCanny;
        MaskInvert = g.MaskInvert;
        // Старые параметры знали только 1K/2K: 2K превращается в длинную сторону сохранённого размера
        LongSide = g.LongSide ?? (g.SizeScale >= 2 ? Math.Max(g.Width, g.Height) : null);
        // Длинная сторона сохраняется только в своём режиме; «по картинке» важнее (сохранённое ранее сочетание)
        IsLongSideMode = LongSide != null && !g.SizeFromRef;
        SizeFromRef = g.SizeFromRef;
        _longSideRatio = (g.Width, g.Height);
        var lora = g.Loras.FirstOrDefault();
        SelectedLora = lora?.Path ?? string.Empty;
        LoraStrength = lora?.Multiplier ?? 1.0;
        _loading = wasLoading;
        RebuildAspects();
        OnPropertyChanged(nameof(ShowFlowShift));
        UpdateWarnings();
    }

    private ImageGenParams CurrentParams()
    {
        static double? D(string s) => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        var multiple = Preset?.SizeMultiple ?? 8;
        var p = new ImageGenParams
        {
            Prompt = Prompt.Trim(),
            NegativePrompt = ShowNegative ? NegativePrompt.Trim() : string.Empty,
            Mode = Mode,
            Width = ImageInputPolicy.AlignDown(Math.Max(64, Width), multiple),
            Height = ImageInputPolicy.AlignDown(Math.Max(64, Height), multiple),
            Steps = Math.Max(1, Steps),
            Cfg = Cfg,
            Sampler = Sampler,
            Scheduler = Scheduler ?? string.Empty,
            FlowShift = D(FlowShift),
            Seed = long.TryParse(Seed.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seed) && seed >= 0 ? seed : -1,
            BatchCount = Math.Max(1, BatchCount),
            Strength = Strength,
            ClipSkip = int.TryParse(ClipSkip.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cs) && cs > 0 ? cs : null,
            Sigmas = ImageSigmas.Parse(Sigmas) is { } sig ? ImageSigmas.Format(sig) : string.Empty,
            CacheMode = CacheMode ?? string.Empty,
            Transparent = ShowTransparent && Transparent,
            InitFit = InitFit,
            InitCanny = InitCanny,
            MaskInvert = MaskInvert,
            SizeFromRef = SizeFromRef,
            LongSide = IsLongSideMode ? LongSide : null,
            SizeScale = Math.Max(Width, Height) >= 1536 ? 2 : 1,
            ModelName = SelectedModel?.Title,
            Family = Preset?.Id,
        };
        if (HasLoraDir && !string.IsNullOrEmpty(SelectedLora)) p.Loras.Add(new ImageLora { Path = SelectedLora, Multiplier = LoraStrength });
        return p;
    }

    // ---------------- Предупреждения о сочетании параметров ----------------

    public ObservableCollection<string> Warnings { get; } = new();

    public bool HasWarnings => Warnings.Count > 0;

    private void UpdateWarnings()
    {
        if (_loading) return;
        Warnings.Clear();
        if (Preset is { } preset)
        {
            var p = new ImageGenParams { Mode = Mode, Cfg = Cfg, Steps = Steps, Sigmas = Sigmas, CacheMode = CacheMode, Width = Width, Height = Height };
            // Про mmproj предупреждает строка у референсов — здесь не дублируем
            foreach (var w in ImageParamChecks.Check(preset, p))
                Warnings.Add(L.Get("ImgWarn_" + w));
        }
        if (ImageSigmas.Parse(Sigmas) == null && !string.IsNullOrWhiteSpace(Sigmas)) Warnings.Add(L.Get("ImgWarn_BadSigmas"));
        OnPropertyChanged(nameof(HasWarnings));
    }

    // ---------------- LoRA ----------------

    public ObservableCollection<ValueOption> Loras { get; } = new();

    [ObservableProperty] private string _selectedLora = string.Empty;
    [ObservableProperty] private double _loraStrength = 1.0;

    public bool HasLoraDir => !string.IsNullOrWhiteSpace(_s.Settings.Current.Images.Launch.LoraDir);

    /// <summary>Файлы LoRA из папки сервера (--lora-model-dir): относительный путь с прямыми слешами — так их называет sd-server.</summary>
    private int _loraRevision;
    private Task _loraScan = Task.CompletedTask;
    private void RefreshLoras() => _loraScan = RefreshLorasAsync();

    private async Task RefreshLorasAsync()
    {
        var dir = _s.Settings.Current.Images.Launch.LoraDir;
        var revision = ++_loraRevision;
        var names = await Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(dir)) return Array.Empty<string>();
            try
            {
                var root = Path.GetFullPath(dir!).TrimEnd('\\') + "\\";
                if (!Directory.Exists(root)) return Array.Empty<string>();
                return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                    .TakeWhile(_ => revision == Volatile.Read(ref _loraRevision))
                    .Where(ImagePresets.IsWeightFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(500)
                    .Select(f => f.Substring(root.Length).Replace('\\', '/')).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Warn("Images", "Cannot list LoRA folder", ex);
                return Array.Empty<string>();
            }
        });
        if (revision != _loraRevision) return;
        var keep = SelectedLora;
        Loras.Clear();
        Loras.Add(new ValueOption(string.Empty, L.Get("Img_LoraNone")));
        foreach (var name in names) Loras.Add(new ValueOption(name, name));
        SelectedLora = Loras.Any(l => l.Value == keep) ? keep : string.Empty;
        OnPropertyChanged(nameof(HasLoraDir));
    }

    // ---------------- Превью и входные картинки: настройки ----------------

    public IReadOnlyList<ValueOption> PreviewModes { get; } = new[] { "auto", "tae", "proj", "vae", "none" }
        .Select(v => new ValueOption(v, L.Get("Img_Preview_" + v))).ToList();

    [ObservableProperty] private string _previewMode;

    partial void OnPreviewModeChanged(string value)
    {
        _s.Settings.Current.Images.PreviewMode = string.IsNullOrEmpty(value) ? "auto" : value;
        _s.Settings.Save();
    }

    /// <summary>Уменьшать крупные референсы перед отправкой (защита видеопамяти); выключено — «отправить как есть».</summary>
    [ObservableProperty] private bool _limitInputSize;

    partial void OnLimitInputSizeChanged(bool value)
    {
        _s.Settings.Current.Images.LimitInputSize = value;
        _s.Settings.Save();
        UpdateRefInfo();
    }

    /// <summary>Режим превью для запроса: «авто» — TAE, если сервер запущен с ним, иначе проекция латентов (бесплатно по скорости).</summary>
    private string ResolvePreview(string preview)
    {
        var mode = string.IsNullOrEmpty(preview) ? "auto" : preview;
        if (mode != "auto") return mode;
        var files = _s.ImageServer.Options?.Files;
        return files != null && files.ContainsKey(ImageComponent.Tae) ? "tae" : "proj";
    }

    // ---------------- Генерация ----------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(QueueRetryCommand), nameof(CancelCommand), nameof(StopServerCommand), nameof(Final2KCommand))]
    [NotifyPropertyChangedFor(nameof(ShowLivePreview), nameof(ShowCompare), nameof(ShowSingle), nameof(ShowResultTools),
        nameof(ShowPreviewPlaceholder), nameof(PreviewPlaceholderText))]
    private bool _isGenerating;

    [ObservableProperty] private string? _status;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _progressIndeterminate;
    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private string? _lastStats;

    /// <summary>Сколько кодировался промпт с картинками — или что он взят из кэша (зерно и сила меняются за секунды).</summary>
    [ObservableProperty] private string? _conditioningText;

    /// <summary>Шаг слишком медленный для этого размера: подсказка про системную память драйвера NVIDIA или число референсов.</summary>
    [ObservableProperty] private string? _slowHint;

    /// <summary>Свежий кадр превью во время генерации.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLivePreview), nameof(ShowCompare), nameof(ShowSingle), nameof(ShowResultTools), nameof(ShowPreviewPlaceholder))]
    private BitmapSource? _livePreview;

    public bool ShowLivePreview => IsGenerating && LivePreview != null;

    /// <summary>Сервер будет присылать кадры превью в текущей генерации.</summary>
    private bool _livePreviewOn = true;

    /// <summary>Область превью пуста: ни кадра генерации, ни выбранной картинки.</summary>
    public bool ShowPreviewPlaceholder => !ShowLivePreview && !ShowCompare && !ShowSingle;

    public string PreviewPlaceholderText =>
        IsGenerating ? L.Get(_livePreviewOn ? "Img_PreviewWaiting" : "Img_PreviewOff")
            : L.Get(HasSelectedImage ? "Img_ResultPreviewUnavailable" : "Img_NoResults");

    // ----- Проверка необязательных чисел (сид, CLIP skip, сдвиг потока): пояснение сразу при вводе -----

    public string? SeedError => ImageInputPolicy.IsValidSeed(Seed) ? null : L.Get("Img_SeedInvalid");
    public string? ClipSkipError => ImageInputPolicy.IsValidClipSkip(ClipSkip) ? null : L.Get("Img_ClipSkipInvalid");
    public string? FlowShiftError => ImageInputPolicy.IsValidFlowShift(FlowShift) ? null : L.Get("Img_FlowShiftInvalid");

    /// <summary>Есть ошибка в необязательных числах: генерация с ними молча взяла бы значения по умолчанию.</summary>
    public bool HasParamErrors => SeedError != null || ClipSkipError != null || FlowShiftError != null;

    partial void OnSeedChanged(string value) => OnParamTextChanged(nameof(SeedError));
    partial void OnClipSkipChanged(string value) => OnParamTextChanged(nameof(ClipSkipError));
    partial void OnFlowShiftChanged(string value) => OnParamTextChanged(nameof(FlowShiftError));

    private void OnParamTextChanged(string errorProperty)
    {
        OnPropertyChanged(errorProperty);
        OnPropertyChanged(nameof(HasParamErrors));
        GenerateCommand.NotifyCanExecuteChanged();
        QueueRetryCommand.NotifyCanExecuteChanged();
    }

    private bool CanGenerate() =>
        !IsReleasingMemory && !HasParamErrors && SelectedModel?.IsReady == true && HasEngine &&
        (Mode != ImageMode.Edit || RefImages.Count > 0) && (Mode != ImageMode.ImageToImage || InitImage != null);

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private void Generate() => QueueGeneration(null);

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private void QueueRetry() => QueueGeneration(null, retry: true);

    public bool CanFinal2K => Preset?.NativeEditSide != null;

    private bool CanRunFinal2K() => CanFinal2K && CanGenerate();

    /// <summary>
    /// «Финал»: то же зерно и промпт, размер с теми же пропорциями при площади 2048² — или наибольший, который поместится
    /// в видеопамять. Подбирать правку быстрее в 1K, а родной размер правки Qwen-Image 2.1 — 2K; плитки VAE включатся сами.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunFinal2K))]
    private void Final2K()
    {
        if (Preset is not { } p) return;
        var seed = SelectedImage?.Params?.Seed is { } s and >= 0 ? s : long.TryParse(Seed, out var cur) ? cur : -1;
        var (w, h) = ImageInputPolicy.SizeForSource(Width, Height, (p.NativeEditSide ?? 2048) / FinalScale, p.RoundTo);
        QueueGeneration(g =>
        {
            g.Width = w;
            g.Height = h;
            g.SizeScale = AutoUpscale ? 1 : 2;
            g.LongSide = null;
            g.SizeFromRef = false;
            if (seed >= 0) g.Seed = seed;
        }, fitToVram: true);
    }

    private void QueueGeneration(Action<ImageGenParams>? adjust, bool fitToVram = false, bool retry = false)
    {
        if (SelectedModel == null) return;
        if (string.IsNullOrWhiteSpace(Prompt))
        {
            Error = L.Get("Img_EmptyPrompt");
            return;
        }
        var model = SelectedModel.Model;
        var p = CurrentParams();
        adjust?.Invoke(p);
        // Случайное зерно выбираем сами — чтобы его можно было сохранить и повторить картинку
        if (p.Seed < 0) p.Seed = _seeds.Next();
        if (CheckPromptTags() is { } tagError)
        {
            Error = tagError;
            return;
        }
        var settings = _s.Settings.Current.Images;
        var upscale = AutoUpscale ? SelectedUpscale : null;
        if (upscale != null && !CheckUpscale(upscale, p.Width, p.Height)) return;
        if (!Enqueue(new Generation(model, p, SnapshotInputs(p), settings.PreviewMode, Math.Max(1, settings.PreviewInterval), fitToVram, Upscale: upscale), retry))
        {
            Error = L.Get("Img_QueueFull");
            return;
        }
        settings.LastParams = p.Clone();
        _ = Task.Run(_s.Settings.Save);
    }

    private async Task<AttemptResult> RunGenerationAsync(Generation job, CancellationTokenSource cts)
    {
        var model = job.Model;
        var p = job.Parameters.Clone();
        var inputs = job.Inputs;
        CanForceRun = false;
        _blockedJob = null;
        _resetGeneration = false;
        _livePreviewOn = ResolvePreview(job.Preview) != "none";
        IsGenerating = true;
        _s.ImageBusy = true;
        _nativeProgress = false;
        Status = null;
        Error = null;
        LastStats = null;
        ConditioningText = null;
        SlowHint = null;
        LivePreview = null;
        ProgressValue = 0;
        ProgressIndeterminate = true;
        ProgressText = null;
        _startedAt = DateTime.Now;
        UpdateElapsed();
        _clock.Start();
        long outputMark = -1;
        DateTime? sessionStarted = null;
        var failure = ImageFailureKind.Unknown;
        ImageRequest? request = null;
        ImageVramStatus? vram = null;
        try
        {
            if (job.Api == null) await RememberPromptAsync(p, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // Память — до запуска генератора: иначе 2K на 8 ГБ минуты разбирает промпт и падает на первом шаге
            var (fits, checkedInputs, measured) = job.Api == null ? await PreflightVramAsync(p, inputs, job) : (true, inputs, null);
            vram = measured;
            cts.Token.ThrowIfCancellationRequested();
            if (!fits) return new(Error);
            inputs = checkedInputs;
            var preflightStatus = Status;

            var previousSession = _s.ImageServer.StartedAt;
            if (!(_s.ImageServer.State == ServerState.Ready && _s.ImageServer.Model?.Id == model.Id))
                Status = L.F("Img_LoadingModel", model.DisplayName);
            var ok = await Task.Run(() => _s.EnsureImageServerAsync(model, cts.Token, forGeneration: true, restart: job.Benchmark != null, trial: job.Benchmark), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ok)
            {
                if (_s.ImageServer.State == ServerState.Failed && _s.ImageServer.StartedAt != previousSession)
                {
                    sessionStarted = _s.ImageServer.StartedAt;
                    failure = ImageFailures.Classify(_s.ImageServer.TailSince(0));
                }
                Status = null;
                Error = L.F("Img_ServerFailed", _s.ImageServerError ?? "?") + FailureHint(new ImageFailureReport(failure));
                return new(Error, failure == ImageFailureKind.Unknown && sessionStarted != null);
            }
            sessionStarted = _s.ImageServer.StartedAt;
            Status = preflightStatus ?? L.Get("Img_Preparing");
            _s.ImageServer.ResetProgress();
            _startedAt = DateTime.Now;

            var vaeThreshold = ImageInputPolicy.VaeThreshold(model.Preset.Family, vram?.TotalMb);
            request = await Task.Run(() => BuildRequest(p, inputs, vaeThreshold), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            request.Preview = ResolvePreview(job.Preview);
            request.PreviewInterval = job.Interval;

            // Кэш кондиционирования: тот же промпт и те же байты картинок для той же модели не кодируются заново
            _condCache.Capacity = _s.ImageServer.Options?.ConditioningCacheSize ?? 4;
            if (_s.ImageServer.Options?.WeightResidencyTtl is { } ttl && _lastConditioningUse is { } used
                && DateTime.UtcNow - used >= TimeSpan.FromSeconds(ttl))
                _condCache.Clear();
            var session = $"{_s.ImageServer.Port}|{_s.ImageServer.StartedAt?.Ticks}|{model.Id}";
            var condKey = ConditioningCacheTracker.Key(session, ImageClient.EffectivePrompt(p), ImageClient.EffectiveNegativePrompt(p),
                request.RefImages.Concat(request.PromptImages.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value)));
            var expectCached = _condCache.Contains(condKey);

            Status = L.Get("Img_Generating");
            var client = new ImageClient(_s.LocalHttp, _s.ImageServer.BaseUrl);
            var progress = new Progress<ImageJobProgress>(j =>
            {
                if (_cts == cts && !cts.IsCancellationRequested) OnJobProgress(j, p);
            });
            outputMark = _s.ImageServer.LineMark;
            var result = await Task.Run(() => job.Api == null
                ? client.GenerateAsync(request, cts.Token, progress)
                : job.Api.RunAsync(_s.LocalHttp, _s.ImageServer.BaseUrl, progress, cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            if (job.Api != null)
            {
                // Keep the original API response unchanged. Only PNGs belong to the desktop gallery.
                var png = result.Images.Where(b => b.Length >= 8 && b[0] == 137 && b[1] == 80 && b[2] == 78 && b[3] == 71).ToList();
                if (png.Count == 0) return new(null);
                result = result with { Images = png };
                if (PngMeta.ReadSize(png[0]) is { } size) (p.Width, p.Height) = size;
            }
            else _condCache.Touch(condKey);
            _lastConditioningUse = DateTime.UtcNow;

            var protectedId = _saving.ContainsKey(job.Key) ? job.Key : null;
            var (saved, before) = await Task.Run(() =>
            {
                var items = Save(result, p, model, request, inputs.SourceImageName, protectedId);
                return (items, ComparisonPreview(request, inputs));
            });
            PublishResults(saved, before, job.Key);
            LastStats = L.F("Img_Stats", result.Images.Count, result.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture),
                p.Seed.ToString(CultureInfo.InvariantCulture), result.Endpoint);
            ConditioningText = DescribeConditioning(result, expectCached, request);
            if (result.SecondsPerStep is { } spi && ImageInputPolicy.IsSlowStep(spi, p.Width, p.Height)) SlowHint = SlowStepText();
            // «2K не помещается — финал в …», «референсы уменьшены …» остаются видны после генерации
            if (!_resetGeneration) Status = preflightStatus;
            if (job.Api == null && job.Benchmark == null) LearnFromSuccess(vram, request, model.Preset);
            Log.Info("Images", "Generated", new
            {
                count = result.Images.Count, ms = (long)result.Elapsed.TotalMilliseconds, result.Endpoint, family = model.Family, mode = p.Mode, w = p.Width, h = p.Height,
                refs = request.RefImages.Count, promptImages = request.PromptImages.Count, mask = request.MaskImage != null, tiling = request.VaeTiling,
                condMs = (long?)result.ConditioningTime?.TotalMilliseconds, spi = result.SecondsPerStep,
            });
            if (job.Upscale != null) return await RunUpscaleAsync(job, p, result.Images, cts);
            return new(null, SecondsPerStep: result.SecondsPerStep);
        }
        catch (OperationCanceledException)
        {
            if (!_resetGeneration) Status = L.Get("Img_Canceled");
            return new(null, Cancelled: true);
        }
        catch (Exception ex) when (ex is ImageApiException or System.Net.Http.HttpRequestException or IOException or TimeoutException or JsonException
                                       or NotSupportedException or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            if (cts.IsCancellationRequested)
            {
                if (!_resetGeneration) Status = L.Get("Img_Canceled");
                return new(null, Cancelled: true);
            }
            else
            {
                var report = ex is OutOfMemoryException ? new ImageFailureReport(ImageFailureKind.RamExhausted)
                    : ImageFailures.Analyze(outputMark >= 0 ? _s.ImageServer.TailSince(outputMark) : Array.Empty<string>(), ex.GetBaseException().Message);
                failure = report.Kind;
                if (job.Api == null && job.Benchmark == null) LearnFromFailure(report, request, model.Preset);
                var hint = FailureHint(report).Trim();
                var detail = L.F("Img_Failed", ex.GetBaseException().Message);
                Error = hint.Length == 0 ? detail : hint + Environment.NewLine + detail;
                Status = null;
                var commit = HardwareProbe.CommitMemory();
                Log.Warn("Images", "Generation failed", ex, new
                {
                    kind = failure, needMb = report.NeedMb, availableMb = report.AvailableMb, report.PartialAllocation, w = p.Width, h = p.Height,
                    freeRamMb = HardwareProbe.Memory().available >> 20, commitLimitMb = commit.limit >> 20, freeCommitMb = commit.available >> 20
                });
                var retry = failure == ImageFailureKind.Unknown &&
                    (ex is System.Net.Http.HttpRequestException or TimeoutException ||
                     ex is ImageApiException api && (int)api.Status is 200 or 408 or 429 or >= 500);
                return new(Error, retry, Failure: report);
            }
        }
        finally
        {
            _clock.Stop();
            ElapsedText = null;
            LivePreview = null;
            if (sessionStarted is { } started && !_resetGeneration)
            {
                var reclaimed = await Task.Run(() => _s.ReclaimImageMemoryAsync(started, failure, cts.IsCancellationRequested, CancellationToken.None));
                if (reclaimed)
                {
                    _condCache.Clear();
                    if (!_resetGeneration && !cts.IsCancellationRequested)
                        Status = L.Get(failure == ImageFailureKind.RamExhausted ? "Img_MemoryRecoveryReady" : "Img_MemoryReleased");
                }
            }
            IsGenerating = false;
            _s.ImageBusy = false;
            ProgressIndeterminate = false;
            ProgressValue = 0;
            ProgressText = null;
            RefreshSetup();
            _ = RefreshVramAsync();
        }
    }

    private string? DescribeConditioning(ImageResult result, bool expectCached, ImageRequest request)
    {
        if (result.Endpoint != "/sdcpp/v1/img_gen") return null;
        var hasImages = request.RefImages.Count + request.PromptImages.Count > 0;
        if (result.ConditioningTime is { } t && t.TotalSeconds >= 0.3)
            return L.F(hasImages ? "Img_CondTimeImages" : "Img_CondTime", t.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture));
        return expectCached || result.ConditioningTime == null ? L.Get(hasImages ? "Img_CondCachedImages" : "Img_CondCached") : null;
    }

    private string SlowStepText() =>
        L.Get(_activeEngine?.Manifest.Backend == EngineBackend.Cuda ? "Img_SlowStepCuda" : "Img_SlowStep");

    /// <summary>Что делать, если серверу не хватило памяти: сам он сообщает лишь «prompt encoding failed».</summary>
    private string FailureHint(ImageFailureReport report)
    {
        switch (report.Kind)
        {
            case ImageFailureKind.RamExhausted:
                var free = HardwareProbe.Memory().available / (double)(1L << 30);
                return Environment.NewLine + L.F("Img_FailRam", free.ToString("0.0", CultureInfo.CurrentCulture));
            case ImageFailureKind.VramExhausted:
                return Environment.NewLine + L.Get("Img_FailVram") + OthersText(_vram);
            case ImageFailureKind.TextEncoderVramExhausted:
                var message = report is { NeedMb: { } need, AvailableMb: { } avail } && need > avail
                    ? L.F("Img_EncoderShort", Math.Ceiling(need - avail))
                    : L.Get("Img_FailTextEncoderVram");
                return Environment.NewLine + message + OthersText(_vram);
            case ImageFailureKind.DiffusionVramExhausted:
                return VramFailureHint(report);
            case ImageFailureKind.DiffusionOutputFailed:
                return Environment.NewLine + L.Get("Img_FailDiffusionOutput");
            default:
                return string.Empty;
        }
    }

    private bool CanCancel() => IsGenerating && !IsReleasingMemory;

    /// <summary>Отмена: родной API прерывает генерацию на сервере на ближайшем шаге; у старых сборок ответ просто перестаём ждать.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
        Status = L.Get("Img_Canceling");
    }

    /// <summary>Ход по выводу сервера — только для старых сборок без /sdcpp (у родного API своя, более точная стадия).</summary>
    private void OnProgress(ImageProgress p)
    {
        if (!IsGenerating || _nativeProgress || _cts?.IsCancellationRequested == true) return;
        ProgressIndeterminate = false;
        ProgressValue = 100.0 * p.Step / p.Total;
        var eta = p.SecondsPerStep is { } spi ? TimeSpan.FromSeconds(spi * (p.Total - p.Step)) : (TimeSpan?)null;
        ProgressText = L.F("Img_Progress", p.Step, p.Total,
            p.SecondsPerStep?.ToString("0.00", CultureInfo.CurrentCulture) ?? "?",
            eta is { } e ? Math.Ceiling(e.TotalSeconds).ToString("0", CultureInfo.CurrentCulture) : "?");
        Status = L.Get("Img_Generating");
    }

    private void OnJobProgress(ImageJobProgress j, ImageGenParams p)
    {
        if (!IsGenerating) return;
        _nativeProgress = true;
        if (j.Preview != null) LivePreview = ImagePrep.Thumbnail(j.Preview, 768) ?? LivePreview;
        if (_cts?.IsCancellationRequested == true) return;

        var stage = L.TryGet("ImgStage_" + j.Stage) ?? j.Stage;
        if (j.Status == "queued" && j.QueuePosition > 0)
        {
            Status = L.F("Img_Queued", j.QueuePosition);
            ProgressIndeterminate = true;
            return;
        }
        Status = stage.Length > 0 ? stage : L.Get("Img_Generating");
        if (j.Stage == "sampling" && j.Total is > 0 && j.Completed is { } done)
        {
            ProgressIndeterminate = false;
            ProgressValue = 100.0 * done / j.Total.Value;
            var spi = done > 0 ? j.StageElapsedMs / 1000.0 / done : (double?)null;
            var eta = spi is { } v ? v * (j.Total.Value - done) : (double?)null;
            ProgressText = L.F("Img_Progress", done, j.Total.Value,
                spi?.ToString("0.00", CultureInfo.CurrentCulture) ?? "?",
                eta is { } e ? Math.Ceiling(e).ToString("0", CultureInfo.CurrentCulture) : "?")
                + (j.Pass > 1 ? " · " + L.F("Img_Pass", j.Pass) : string.Empty);
            if (spi is { } s && done >= 2 && SlowHint == null && ImageInputPolicy.IsSlowStep(s, p.Width, p.Height)) SlowHint = SlowStepText();
        }
        else
        {
            ProgressIndeterminate = true;
            ProgressText = j.StageElapsedMs >= 1000 ? L.F("Img_StageElapsed", stage, (j.StageElapsedMs / 1000.0).ToString("0", CultureInfo.CurrentCulture)) : null;
        }
    }

    [ObservableProperty] private string? _elapsedText;

    private void UpdateElapsed()
    {
        if (!IsGenerating) return;
        ElapsedText = L.F("Img_Elapsed", (DateTime.Now - _startedAt).TotalSeconds.ToString("0", CultureInfo.CurrentCulture));
    }

    /// <summary>
    /// PNG + .json с параметрами: images/гггг-мм-дд/ччммсс-зерно-N.png. Те же параметры пишутся и внутрь PNG (tEXt):
    /// перетащите картинку обратно — они восстановятся, даже без .json рядом.
    /// </summary>
    private List<GalleryItem> Save(ImageResult result, ImageGenParams p, ImageModel model, ImageRequest request, string? sourceImageName, string? protectedId)
    {
        var dir = System.IO.Path.Combine(_s.ImagesFolder, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        var list = new List<GalleryItem>();
        var stamp = DateTime.Now.ToString("HHmmssfff", CultureInfo.InvariantCulture);
        for (var i = 0; i < result.Images.Count; i++)
        {
            var path = System.IO.Path.Combine(dir, $"{stamp}-{p.Seed}-{i + 1}.png");
            var meta = new ImageSidecar
            {
                Params = p,
                Model = model.DisplayName,
                Seconds = result.Elapsed.TotalSeconds,
                Endpoint = result.Endpoint,
                RefImages = request.RefImages.Count,
                Mask = request.MaskImage != null,
                ConditioningSeconds = result.ConditioningTime?.TotalSeconds,
                SecondsPerStep = result.SecondsPerStep,
                SourceImageName = sourceImageName == null ? null : System.IO.Path.GetFileName(sourceImageName),
                GenerationInfo = i < result.GenerationInfo.Count ? result.GenerationInfo[i] : null,
            };
            var bytes = result.Images[i];
            try
            {
                var json = JsonConvert.SerializeObject(new ImageSidecar { Params = p, Model = meta.Model }, new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii });
                bytes = PngMeta.WithText(bytes, json);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                Log.Warn("Images", "Cannot embed parameters", ex);
            }
            if (i == 0 && protectedId != null) Recovery.MarkOutput(protectedId, path);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temp, bytes); File.Move(temp, path); }
            finally { File.Delete(temp); }
            Core.Storage.JsonFile.WriteAtomic(System.IO.Path.ChangeExtension(path, ".json"), meta);
            _index.Invalidate(path);
            list.Add(new GalleryItem(path, GalleryThumb(path), p, null, meta.SourceImageName));
        }
        return list;
    }

    // ---------------- Галерея ----------------

    public ObservableCollection<GalleryItem> Gallery { get; } = new();
    public int[] GalleryRowChoices { get; } = { 1, 2, 3 };
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GalleryHeight), nameof(GalleryMaxHeight))]
    private int _galleryRows;
    public GridLength GalleryHeight => new(GalleryRows, GridUnitType.Star);
    public double GalleryMaxHeight => 8 + 92 * GalleryRows;

    partial void OnGalleryRowsChanged(int value)
    {
        _s.Settings.Current.Images.GalleryRows = value;
        _ = Task.Run(_s.Settings.Save);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedImage), nameof(CanCompare), nameof(ShowCompare), nameof(ShowSingle), nameof(ShowResultTools),
        nameof(ShowPreviewPlaceholder), nameof(PreviewPlaceholderText))]
    private GalleryItem? _selectedImage;

    public bool HasSelectedImage => SelectedImage != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCompare), nameof(ShowSingle), nameof(ShowPreviewPlaceholder))]
    private BitmapSource? _selectedPreview;

    public bool HasGallery => Gallery.Count > 0;

    /// <summary>Сравнение «до / после» доступно для правок этого сеанса.</summary>
    public bool CanCompare => SelectedImage?.Before != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCompare), nameof(ShowSingle), nameof(ShowPreviewPlaceholder))]
    private bool _isComparing;

    public bool ShowCompare => SelectedPreview != null && ComparingActive && !ShowLivePreview;
    public bool ShowSingle => SelectedPreview != null && !ComparingActive && !ShowLivePreview;
    public bool ShowResultTools => HasSelectedImage && !ShowLivePreview;
    private bool ComparingActive => IsComparing && CanCompare;

    [RelayCommand]
    private void RefreshLibrary()
    {
        RefreshModels();
        RefreshLoras();
    }

    public override void OnNavigatedTo()
    {
        RefreshModels();
        RefreshLoras();
        _ = EnsurePromptHistoryLoadedAsync();
        if (!_galleryLoaded && !_loadingGallery) _ = LoadGalleryAsync();
        if (!IsGenerating) _ = RefreshVramAsync();
    }

    [RelayCommand]
    private Task LoadEarlierAsync() => LoadGalleryAsync();

    private async Task LoadGalleryAsync()
    {
        if (_loadingGallery) return;
        _loadingGallery = true;
        try
        {
            var folder = _s.ImagesFolder;
            var cursor = _galleryLoaded ? _cursor : null;
            var page = await Task.Run(() => _index.Page(folder, cursor, GalleryLimit, false, CancellationToken.None));
            var paths = new HashSet<string>(Gallery.Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
            if (cursor != null) _galleryLimit += GalleryLimit;
            var prompts = new List<ImagePromptEntry?>();
            for (var offset = 0; offset < page.Items.Count; offset += 8)
            {
                var chunk = page.Items.Skip(offset).Take(8).ToList();
                var items = await Task.Run(() => chunk.Select(file =>
                {
                    var sidecar = ReadSidecar(file.Path);
                    return new GalleryItem(file.Path, GalleryThumb(file.Path), sidecar?.Params, null, sidecar?.SourceImageName);
                }).ToList());
                foreach (var item in items)
                {
                    if (item.Thumb == null || !paths.Add(item.Path) || Gallery.Any(g => g.Path == item.Path)) continue;
                    Gallery.Add(item);
                    prompts.Add(ImagePromptEntry.FromParams(item.Params));
                }
                OnPropertyChanged(nameof(HasGallery));
                if (cursor == null && SelectedImage == null && Gallery.Count > 0) SelectedImage = Gallery[0];
            }
            _cursor = page.Items.LastOrDefault()?.Id;
            HasEarlier = page.HasMore;
            _galleryLoaded = true;
            await EnsurePromptHistoryLoadedAsync();
            PromptHistory = ImagePromptHistory.Recent(PromptHistory.Concat(prompts));
        }
        catch (FileNotFoundException) { _cursor = null; HasEarlier = true; Error = L.Get("ImgWeb_Gone"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error = ex.Message; }
        finally { _loadingGallery = false; }
    }

    private BitmapSource? GalleryThumb(string path)
    {
        try
        {
            var file = ImageGalleryIndex.Thumbnail(_s.Paths.Cache, path);
            if (File.Exists(file) && LoadThumb(file, 0) is { } cached) return cached;
            var image = LoadThumb(path, 144);
            if (image == null) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, ImagePrep.EncodePng(image));
                if (!File.Exists(file)) File.Move(temp, file);
            }
            finally { File.Delete(temp); }
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return LoadThumb(path, 144); }
    }

    /// <summary>Метаданные из соседнего .json; если его нет, параметры PNG читаются из tEXt.</summary>
    private static ImageSidecar? ReadSidecar(string imagePath)
    {
        try
        {
            var json = System.IO.Path.ChangeExtension(imagePath, ".json");
            if (File.Exists(json) && (File.GetAttributes(json) & FileAttributes.ReparsePoint) == 0)
                return Core.Storage.JsonFile.Read<ImageSidecar>(json);
            if (!imagePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
            using var fs = File.OpenRead(imagePath);
            var head = new byte[Math.Min(fs.Length, 4L << 20)];
            var read = fs.Read(head, 0, head.Length);
            var text = PngMeta.ReadText(read == head.Length ? head : head.Take(read).ToArray());
            return text == null ? null : JsonConvert.DeserializeObject<ImageSidecar>(text);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static BitmapSource? LoadThumb(string path, int width = 256)
    {
        try
        {
            var bmp = new BitmapImage();
            using (var fs = File.OpenRead(path))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = width;
                bmp.StreamSource = fs;
                bmp.EndInit();
            }
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException
                                       or FileFormatException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null;
        }
    }

    [RelayCommand]
    private void OpenImage(GalleryItem? item)
    {
        if (item == null || !File.Exists(item.Path)) return;
        Views.ImagePreviewWindow.Show(new ChatAttachment
        {
            Kind = AttachmentKind.Image,
            Name = System.IO.Path.GetFileName(item.Path),
            MimeType = "image/png",
            Data = Convert.ToBase64String(File.ReadAllBytes(item.Path)),
        });
    }

    [RelayCommand]
    private void CopyImage(GalleryItem? item)
    {
        if (item == null || LoadThumb(item.Path, 0) is not { } full) return;
        try
        {
            Clipboard.SetImage(full);
            Status = L.Get("Chat_Copied");
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    [RelayCommand]
    private async Task SaveImageAsAsync(GalleryItem? item)
    {
        if (item == null) return;
        // WebP — только если пользователь включил модуль в «Настройки → Общие → Модули»
        var webp = _s.Webp.IsInstalled;
        var filters = new List<string> { "PNG|*.png", "JPEG|*.jpg;*.jpeg", "BMP|*.bmp", "TIFF|*.tif;*.tiff", "GIF|*.gif" };
        var filterExtensions = new List<string> { ".png", ".jpg", ".bmp", ".tif", ".gif" };
        if (webp)
        {
            filters.Add("WebP|*.webp");
            filterExtensions.Add(".webp");
        }
        var sourceExtension = ImageExport.SourceExtension(item.SourceImageName);
        var sourceFilterExtension = sourceExtension switch { ".jpeg" => ".jpg", ".tiff" => ".tif", _ => sourceExtension };
        var sourceFilterIndex = filterExtensions.FindIndex(e => string.Equals(e, sourceFilterExtension, StringComparison.OrdinalIgnoreCase));
        var defaultExtension = sourceExtension == ".webp" && !webp ? ".png" : sourceExtension ?? ".png";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = ImageExport.SuggestName(item.SourceImageName, item.Path),
            Filter = string.Join("|", filters),
            FilterIndex = sourceFilterIndex >= 0 ? sourceFilterIndex + 1 : 1,
            AddExtension = true,
            DefaultExt = defaultExtension,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var target = ImageExport.EnsureExtension(dlg.FileName, filterExtensions[dlg.FilterIndex - 1]);
            if (webp && string.Equals(System.IO.Path.GetExtension(target), ".webp", StringComparison.OrdinalIgnoreCase))
            {
                var tmp = target + ".tmp";
                try
                {
                    await _s.Webp.EncodeAsync(item.Path, tmp, 90, CancellationToken.None);
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(tmp, target);
                }
                finally
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
            }
            else ExportImage(item.Path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException
                                       or TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Error = ex.Message;
        }
    }

    /// <summary>
    /// Сохранить PNG из галереи в формате по расширению: PNG — копия файла, остальные — встроенные кодировщики WPF
    /// (есть на Win7, без зависимостей). У JPEG и BMP нет прозрачности: прозрачные места заливаются белым.
    /// </summary>
    private static void ExportImage(string source, string target)
    {
        var ext = System.IO.Path.GetExtension(target).ToLowerInvariant();
        if (ext == ".png")
        {
            File.Copy(source, target, overwrite: true);
            return;
        }
        BitmapSource frame;
        using (var input = File.OpenRead(source))
            frame = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (ext is ".jpg" or ".jpeg" or ".bmp") frame = FlattenOnWhite(frame);
        BitmapEncoder encoder = ext switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
            ".bmp" => new BmpBitmapEncoder(),
            ".tif" or ".tiff" => new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw },
            ".gif" => new GifBitmapEncoder(),
            _ => throw new NotSupportedException(ext),
        };
        encoder.Frames.Add(BitmapFrame.Create(frame));
        // Через временный файл: прерванная запись не оставит битый файл на месте прежнего
        var tmp = target + ".tmp";
        using (var output = File.Create(tmp)) encoder.Save(output);
        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
    }

    private static BitmapSource FlattenOnWhite(BitmapSource src)
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, src.PixelWidth, src.PixelHeight);
            dc.DrawRectangle(System.Windows.Media.Brushes.White, null, rect);
            dc.DrawImage(src, rect);
        }
        var rtb = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(visual);
        return new FormatConvertedBitmap(rtb, System.Windows.Media.PixelFormats.Bgr24, null, 0);
    }

    [RelayCommand]
    private async Task DeleteImageAsync(GalleryItem? item)
    {
        if (item == null) return;
        try
        {
            await Task.Run(() =>
            {
                try { File.Delete(ImageGalleryIndex.Thumbnail(_s.Paths.Cache, item.Path)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                File.Delete(item.Path);
                File.Delete(Path.ChangeExtension(item.Path, ".json"));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return;
        }
        _index.Invalidate(item.Path);
        Gallery.Remove(item);
        _cursor = Gallery.LastOrDefault()?.WebId;
        if (ReferenceEquals(SelectedImage, item)) SelectedImage = Gallery.FirstOrDefault();
        OnPropertyChanged(nameof(HasGallery));
    }

    /// <summary>Продолжить правку: готовая картинка становится референсом (или исходником, если модель правку не умеет).</summary>
    [RelayCommand]
    private void UseAsRef(GalleryItem? item)
    {
        if (item == null) return;
        Workspace = ImageWorkspace.Generate;
        if (CanEdit)
        {
            Mode = ImageMode.Edit;
            RefImages.Clear();
        }
        else if (Modes.Contains(ImageMode.ImageToImage))
        {
            Mode = ImageMode.ImageToImage;
        }
        _ = AddFilesAsync(new[] { item.Path }, restoreParams: false);
    }

    /// <summary>Повторить: промпт, размер, шаги и зерно этой картинки.</summary>
    [RelayCommand]
    private void ReuseParams(GalleryItem? item)
    {
        if (item?.Params is not { } p) return;
        Workspace = ImageWorkspace.Generate;
        LoadParams(p);
        Seed = p.Seed >= 0 ? p.Seed.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    [RelayCommand]
    private void OpenFolder() => SettingsViewModel.OpenFolder(Directory.Exists(_s.ImagesFolder) ? _s.ImagesFolder : _s.Paths.Root);

    [RelayCommand]
    private void ShowInFolder(GalleryItem? item)
    {
        if (item == null) return;
        try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + item.Path + "\""); }
        catch (System.ComponentModel.Win32Exception ex) { Log.Warn("Images", "Cannot open explorer", ex); }
    }

    partial void OnSelectedImageChanged(GalleryItem? value)
    {
        _previewLoad?.Cancel();
        _previewLoad = null;
        SelectedPreview = null;
        OnPropertyChanged(nameof(HasGallery));
        if (value != null) _ = LoadSelectedPreviewAsync(value);
    }

    private async Task LoadSelectedPreviewAsync(GalleryItem item)
    {
        using var load = new CancellationTokenSource();
        _previewLoad = load;
        try
        {
            var preview = await Task.Run(() => LoadThumb(item.Path, 1024), load.Token);
            if (!load.IsCancellationRequested) SelectedPreview = preview ?? item.Thumb;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        finally
        {
            if (_previewLoad == load) _previewLoad = null;
        }
    }

    // ---------------- Параметры из перетащенной картинки ----------------

    /// <summary>Параметры, найденные в перетащенном PNG (внутри или в .json рядом) — можно восстановить одной кнопкой.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDroppedParams))]
    private ImageGenParams? _droppedParams;

    public bool HasDroppedParams => !IsUpscale && DroppedParams != null;

    [RelayCommand]
    private void RestoreDroppedParams()
    {
        if (DroppedParams is not { } p) return;
        LoadParams(p);
        Seed = p.Seed >= 0 ? p.Seed.ToString(CultureInfo.InvariantCulture) : string.Empty;
        DroppedParams = null;
        Status = L.Get("Img_ParamsRestored");
    }

    [RelayCommand]
    private void DismissDroppedParams() => DroppedParams = null;
}
