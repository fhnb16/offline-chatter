using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

/// <summary>
/// Видеопамять на странице «Изображения»: оценка до запуска (<see cref="ImageVram"/>), «Финал» в наибольшем размере, который
/// поместится, и уточнение модели по ответу сервера. Без этого 2K на 8 ГБ три минуты разбирает промпт и падает на первом шаге.
/// </summary>
public sealed partial class ImagesViewModel
{
    private ImageVramStatus? _vram;
    private bool _probingVram;
    private static readonly TimeSpan VramStale = TimeSpan.FromSeconds(20);

    /// <summary>«Видеопамять: около 1,6 из 6,2 ГБ» — или null, если оценки нет (не NVIDIA, другое семейство).</summary>
    [ObservableProperty] private string? _vramText;

    /// <summary>Текущий размер не поместится в видеопамять.</summary>
    [ObservableProperty] private bool _vramShort;

    /// <summary>Пояснение к нехватке: сколько нужно, сколько есть, какой размер поместится.</summary>
    [ObservableProperty] private string? _vramShortText;

    /// <summary>Наибольший помещающийся размер с теми же пропорциями — для кнопки «Уменьшить до …».</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVramFix))]
    [NotifyCanExecuteChangedFor(nameof(ApplyVramFixCommand))]
    private string? _vramFixText;

    private (int width, int height)? _vramFix;

    public bool HasVramFix => VramFixText != null;

    [ObservableProperty] private string _final2KText = L.Get("Img_Final2K");
    [ObservableProperty] private string _final2KHint = L.Get("Img_Final2KHint");

    /// <summary>Генерация остановлена проверкой памяти — можно запустить всё равно.</summary>
    [ObservableProperty] private bool _canForceRun;

    private Generation? _blockedJob;

    private ImageVramModel? VramModel() =>
        Preset is { } p ? ImageVram.ModelFor(p.Family, _s.Settings.Current.Images.VramCalibration, _activeEngine?.Id) : null;

    private int VramMultiple() => Preset?.RoundTo ?? 64;

    private static string Gb(double mb) => (mb / 1024).ToString("0.0", CultureInfo.CurrentCulture);

    /// <summary>Замерить видеопамять в фоне и пересчитать подсказки.</summary>
    private async Task RefreshVramAsync()
    {
        if (_probingVram || VramModel() == null) return;
        _probingVram = true;
        try
        {
            _vram = await Task.Run(() => _s.ProbeImageVram());
        }
        finally
        {
            _probingVram = false;
        }
        UpdateVramFit();
    }

    /// <summary>Референсы, которые уйдут с запросом в текущем режиме (размеры до уменьшения).</summary>
    private IReadOnlyList<(int width, int height)> CurrentRefSizes() =>
        ShowRefs ? RefImages.Select(r => (r.Image.Width, r.Image.Height)).ToList() : Array.Empty<(int, int)>();

    private static IReadOnlyCollection<(int width, int height)> SentSizes(IEnumerable<(int width, int height)> refs, int limit, int multiple) =>
        refs.Select(r =>
        {
            var (w, h, _) = ImageInputPolicy.FitWithin(r.width, r.height, limit, multiple);
            return (w, h);
        }).ToList();

    /// <summary>Пересчёт строки видеопамяти, кнопки «Уменьшить до …» и надписи на кнопке финала. Без замера — без оценки.</summary>
    private void UpdateVramFit()
    {
        var model = VramModel();
        if (_vram is { } stale && DateTime.UtcNow - stale.MeasuredAt > VramStale && !IsGenerating) _ = RefreshVramAsync();
        if (model == null || _vram == null || Width <= 0 || Height <= 0)
        {
            VramText = null;
            VramShort = false;
            VramShortText = null;
            SetVramFix(null);
            Final2KText = L.Get("Img_Final2K");
            Final2KHint = L.Get("Img_Final2KHint");
            return;
        }
        var avail = _vram.AvailableMb;
        var refs = CurrentRefSizes();
        var limit = LimitInputSize ? RefLimit() : 0;
        var multiple = VramMultiple();
        var need = ImageVram.NeedMb(model, Width, Height, SentSizes(refs, limit, InputMultiple()));
        VramText = L.F("Img_VramUse", Gb(need), Gb(avail));
        VramShort = need > avail * ImageVram.Headroom;
        if (VramShort)
        {
            var plan = ImageVram.Plan(model, avail, Width, Height, multiple, refs, limit, LimitInputSize);
            SetVramFix(plan.Fits && plan.Reduced ? (plan.Width, plan.Height) : null);
            VramShortText = plan.Fits && plan.Reduced
                ? L.F("Img_VramShort", Gb(need), Gb(avail), plan.Width, plan.Height)
                : plan.Fits ? L.F("Img_VramShortRefs", Gb(need), Gb(avail), plan.RefLimit)
                : L.F("Img_VramShortNoFit", Gb(need), Gb(avail));
        }
        else
        {
            VramShortText = null;
            SetVramFix(null);
        }

        // Финал: 2K с теми же пропорциями или наибольшее, что поместится
        if (Preset is { NativeEditSide: { } side } p)
        {
            var (tw, th) = ImageInputPolicy.SizeForSource(Width, Height, side / FinalScale, p.RoundTo);
            var refsCount = refs.Count;
            var final = ImageVram.Plan(model, avail, tw, th, multiple, refs,
                LimitInputSize ? ImageInputPolicy.RefMaxSide(refsCount, nativeSize: !AutoUpscale) : 0, LimitInputSize);
            if (final.Reduced && final.Fits)
            {
                Final2KText = L.F("Img_FinalAt", final.Width * FinalScale, final.Height * FinalScale);
                Final2KHint = L.F("Img_FinalReducedHint", Gb(ImageVram.NeedMb(model, tw, th, SentSizes(refs, final.RefLimit, InputMultiple()))), Gb(avail));
            }
            else
            {
                Final2KText = L.Get("Img_Final2K");
                Final2KHint = L.Get("Img_Final2KHint");
            }
        }
    }

    private void SetVramFix((int width, int height)? fix)
    {
        _vramFix = fix;
        VramFixText = fix is { } f ? L.F("Img_VramFit", f.width, f.height) : null;
    }

    /// <summary>Уменьшить размер до наибольшего помещающегося (пропорции те же).</summary>
    [RelayCommand(CanExecute = nameof(HasVramFix))]
    private void ApplyVramFix()
    {
        if (_vramFix is not { } f) return;
        if (IsLongSideMode) LongSide = Math.Max(f.width, f.height); // пропорции те же — уменьшаем длинную сторону
        else
        {
            SizeFromRef = false;
            Width = f.width;
            Height = f.height;
        }
        if (CanForceRun)
        {
            CanForceRun = false;
            Error = null;
        }
    }

    /// <summary>Запустить, хотя по оценке не поместится: оценка могла устареть (новая сборка движка, закрыли программы).</summary>
    [RelayCommand]
    private void ForceRun()
    {
        CanForceRun = false;
        if (_blockedJob != null && !Enqueue(_blockedJob with { Force = true }, false)) Error = L.Get("Img_QueueFull");
    }

    /// <summary>
    /// Проверка до запуска. Возвращает false, если генерацию лучше не начинать (Error заполнен); для финала уменьшает
    /// размер сам. Референсы при нехватке уменьшаются до 1536/1024 молча — это дешевле, чем уменьшать выход.
    /// </summary>
    private async Task<(bool ok, InputSnapshot inputs, ImageVramStatus? vram)> PreflightVramAsync(ImageGenParams p, InputSnapshot inputs,
        Generation job)
    {
        var model = JobVramModel(job.Model.Preset);
        if (model == null) return (true, inputs, null);
        var vram = await Task.Run(() => _s.ProbeImageVram(listProcesses: true));
        _vram = vram;
        if (vram == null) return (true, inputs, null);

        var refs = inputs.Refs.Select(r => (r.Width, r.Height)).ToList();
        var limit = inputs.LimitSize ? inputs.RefLimit : 0;
        var plan = ImageVram.Plan(model, vram.AvailableMb, p.Width, p.Height, job.Model.Preset.RoundTo, refs, limit, inputs.LimitSize);
        if (job.Force || (plan.Fits && !plan.Reduced && (job.Benchmark == null || !plan.RefsReduced)))
        {
            if (!job.Force && plan.RefsReduced)
            {
                inputs = inputs with { RefLimit = plan.RefLimit };
                Status = L.F("Img_RefsReducedForVram", plan.RefLimit);
            }
            return (true, inputs, vram);
        }
        if (job.FitToVram && plan.Fits)
        {
            p.Width = plan.Width;
            p.Height = plan.Height;
            inputs = inputs with { RefLimit = plan.RefLimit };
            Status = L.F("Img_FinalReducedStatus", plan.Width, plan.Height);
            return (true, inputs, vram);
        }

        var need = ImageVram.NeedMb(model, p.Width, p.Height, SentSizes(refs, limit, inputs.Multiple));
        Error = L.F("Img_VramBlocked", Gb(need), Gb(vram.AvailableMb)) + OthersText(vram);
        UpdateVramFit();
        _blockedJob = job;
        CanForceRun = true;
        return (false, inputs, vram);
    }

    /// <summary>«Видеопамять также занимают: chrome 1,2 ГБ, Discord 0,4 ГБ».</summary>
    private static string OthersText(ImageVramStatus? vram)
    {
        if (vram == null || vram.Others.Count == 0) return string.Empty;
        var list = string.Join(", ", vram.Others.Select(o => L.F("Img_VramProcess", o.Name, Gb(o.Bytes / (double)(1 << 20)))));
        return Environment.NewLine + L.F("Img_VramOthers", list);
    }

    /// <summary>Число токенов задания — для уточнения модели памяти по его исходу.</summary>
    private static int JobTokens(ImageVramModel model, ImageRequest request)
    {
        var refs = request.RefImages.Select(PngMeta.ReadSize).Where(s => s != null).Select(s => s!.Value).ToList();
        return ImageVram.Tokens(model, request.Params.Width, request.Params.Height, refs);
    }

    private ImageVramModel? JobVramModel(ImagePreset preset) =>
        ImageVram.ModelFor(preset.Family, _s.Settings.Current.Images.VramCalibration, _activeEngine?.Id);

    /// <summary>Сервер назвал, сколько просил блок: модель уточняется, подсказки пересчитываются.</summary>
    private void LearnFromFailure(ImageFailureReport report, ImageRequest? request, ImagePreset preset)
    {
        if (request == null || JobVramModel(preset) is not { } model) return;
        var k = ImageVram.AfterFailure(model, report, JobTokens(model, request));
        if (k <= model.MbPerKiloToken2) return;
        _s.SaveVramCalibration(preset.Family, k, _activeEngine?.Id);
        UpdateVramFit();
    }

    /// <summary>Большая генерация удалась — значит, модель, возможно, преувеличивает; уточняем вниз.</summary>
    private void LearnFromSuccess(ImageVramStatus? vram, ImageRequest request, ImagePreset preset)
    {
        if (vram == null || JobVramModel(preset) is not { } model) return;
        var k = ImageVram.CalibrateFromSuccess(model.MbPerKiloToken2, vram.AvailableMb, JobTokens(model, request));
        if (k < model.MbPerKiloToken2 - 0.5) _s.SaveVramCalibration(preset.Family, k, _activeEngine?.Id);
    }

    /// <summary>Подсказка к ошибке памяти: числа сервера, что поместится, кто ещё занимает видеопамять.</summary>
    private string VramFailureHint(ImageFailureReport report)
    {
        var text = report is { NeedMb: { } need, AvailableMb: { } avail }
            ? L.F("Img_FailDiffusionVram", Math.Ceiling(need), Math.Floor(avail))
            : L.Get("Img_FailDiffusionVramNoNumbers");
        return Environment.NewLine + text + OthersText(_vram);
    }

    // ---------------- Пропорции и масштаб: два списка вместо ряда кнопок ----------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomSize), nameof(ShowSizeFields), nameof(WidthEditable), nameof(HeightEditable), nameof(ShowSwap))]
    private AspectOption? _selectedAspect;

    private bool _syncingAspect;

    /// <summary>Пользователь сам выбрал «Свой размер»: поля ширины и высоты остаются на виду, даже если размер совпал с пропорцией.</summary>
    private bool _customPicked;

    /// <summary>Поля ширины и высоты показываются только для своего размера — остальным хватает списка пропорций.</summary>
    public bool IsCustomSize => SelectedAspect?.IsCustom == true;

    partial void OnSelectedAspectChanged(AspectOption? value)
    {
        if (_syncingAspect || value == null) return;
        _customPicked = value.IsCustom;
        if (value.IsLongSide) EnterLongSideMode();
        else if (value.IsSource)
        {
            IsLongSideMode = false;
            SizeFromRef = true;
            ApplySizeFromSource();
        }
        else if (value.IsCustom)
        {
            IsLongSideMode = false;
            SizeFromRef = false;
        }
        else SetAspect(value);
        SyncAspect();
        UpdateSizeSummary();
    }

    /// <summary>Выбрать в списке пропорций то, что соответствует текущему размеру.</summary>
    private void SyncAspect()
    {
        _syncingAspect = true;
        try
        {
            var custom = Aspects.FirstOrDefault(a => a.IsCustom);
            SelectedAspect = IsLongSideMode ? Aspects.FirstOrDefault(a => a.IsLongSide)
                : SizeFromRef && ShowSizeFromRef && SizeSource() != null ? Aspects.FirstOrDefault(a => a.IsSource)
                : _customPicked ? custom
                : Aspects.FirstOrDefault(a => !a.IsSource && !a.IsCustom && a.Width == Width && a.Height == Height) ?? custom;
        }
        finally
        {
            _syncingAspect = false;
        }
    }

}
